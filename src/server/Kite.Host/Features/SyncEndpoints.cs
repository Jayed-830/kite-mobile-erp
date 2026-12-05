using System.Text.Json;
using Kite.Identity;
using Microsoft.AspNetCore.Mvc;
using Kite.Host.Infrastructure;
using Kite.Persistence;
using Kite.Platform;

namespace Kite.Host.Features;

public sealed record SyncResolveRequest(string Action, string? Note);

/// <summary>
/// Phase 12 endpoints. On the sync port (mutual TLS, head office): branch batches up, head office's changes down,
/// acknowledgements and snapshots (blueprint 7.3, 7.4, 7.7). On the API: the sync dashboard, failed events and conflicts
/// (8.3), "sync now", a re-baseline and .kitesync files.
/// </summary>
public static class SyncEndpoints
{
    public static void Map(WebApplication app)
    {
        var sync = app.MapGroup("/sync/v1").AddEndpointFilter(async (ctx, next) =>
        {
            if (!ctx.HttpContext.Request.IsHttps)
                throw new KiteException(ErrorCodes.NotFound, "Sync requests are accepted only on the TLS sync port.", 404);
            return await next(ctx);
        });

        sync.MapPost("/batches", async (SyncBatchDto batch, HttpContext http, PkiService pki, SyncHub hub, ServerContext server, CancellationToken ct) =>
        {
            if (!server.IsHeadOffice) throw new KiteException(ErrorCodes.NotHeadOffice, "This is not a main server.", 404);
            var who = await pki.AuthenticateAsync(http.Connection.ClientCertificate ?? await http.Connection.GetClientCertificateAsync(ct), ct);
            var ack = await hub.ReceiveAsync(who, batch, "online", ct);
            return ack.Result == "gap" ? Results.Json(ack, SyncWire.Json, statusCode: 409) : Results.Json(ack, SyncWire.Json);
        }).AllowEveryone().WithMetadata(new DisableRequestSizeLimitAttribute());

        sync.MapGet("/changes", async (long? after, int? limit, HttpContext http, PkiService pki, SyncHub hub, ServerContext server, CancellationToken ct) =>
        {
            if (!server.IsHeadOffice) throw new KiteException(ErrorCodes.NotHeadOffice, "This is not a main server.", 404);
            var who = await pki.AuthenticateAsync(http.Connection.ClientCertificate ?? await http.Connection.GetClientCertificateAsync(ct), ct);
            return Results.Json(await hub.ChangesForAsync(who.ServerId, who.BranchId, Math.Max(0, after ?? 0), limit ?? SyncRules.BatchMaxEvents, ct), SyncWire.Json);
        }).AllowEveryone();

        sync.MapPost("/acks", async (SyncAckRequest req, HttpContext http, PkiService pki, SyncHub hub, ServerContext server, CancellationToken ct) =>
        {
            if (!server.IsHeadOffice) throw new KiteException(ErrorCodes.NotHeadOffice, "This is not a main server.", 404);
            var who = await pki.AuthenticateAsync(http.Connection.ClientCertificate ?? await http.Connection.GetClientCertificateAsync(ct), ct);
            await hub.AckAsync(who.ServerId, Math.Max(0, req.Seq), ct);
            return Results.NoContent();
        }).AllowEveryone();

        sync.MapGet("/snapshot", async (HttpContext http, PkiService pki, SyncHub hub, ServerContext server, CancellationToken ct) =>
        {
            if (!server.IsHeadOffice) throw new KiteException(ErrorCodes.NotHeadOffice, "This is not a main server.", 404);
            var who = await pki.AuthenticateAsync(http.Connection.ClientCertificate ?? await http.Connection.GetClientCertificateAsync(ct), ct);
            return Results.Json(await hub.SnapshotForAsync(who.BranchId, ct), SyncWire.Json);
        }).AllowEveryone();

        // ---- API ----
        var g = app.MapGroup("/api/v1/sync");

        g.MapGet("/status", async (KiteDb db, ServerContext server, SyncAgent agent, BranchLinkService link, CancellationToken ct) =>
            Results.Ok(await StatusAsync(db, server, agent, link, ct))).RequirePermission(Permissions.SyncView);

        g.MapGet("/conflicts", async (string? status, string? kind, HttpContext http, KiteDb db, CancellationToken ct) =>
            Results.Ok(await db.InTransactionAsync(AccessScope.System, http.ActorOf(), t => t.RowsAsync("""
                SELECT c.id, c.kind, c.status, c.branch_id AS "branchId", b.code AS "branchCode", b.name_en AS "branchNameEn", b.name_ar AS "branchNameAr",
                       c.event_id AS "eventId", c.origin_server_id AS "originServerId", s.name AS "originServerName", c.subject_type AS "subjectType",
                       c.subject_id AS "subjectId", c.other_id AS "otherId", c.details, c.assignee_role AS "assigneeRole", c.opened_at AS "openedAt",
                       c.resolved_at AS "resolvedAt", c.resolution, c.resolution_note AS "resolutionNote", u.display_name_en AS "resolvedByEn", u.display_name_ar AS "resolvedByAr",
                       i.origin_seq AS "originSeq", i.status AS "eventStatus", i.error AS "eventError"
                  FROM sync.conflict c LEFT JOIN core.branch b ON b.id = c.branch_id LEFT JOIN core.server s ON s.id = c.origin_server_id
                  LEFT JOIN iam."user" u ON u.id = c.resolved_by LEFT JOIN sync.inbox i ON i.event_id = c.event_id
                 WHERE (@status::text IS NULL OR c.status = @status) AND (@kind::text IS NULL OR c.kind = @kind)
                 ORDER BY c.status = 'open' DESC, c.opened_at DESC LIMIT 300
                """, new { status = string.IsNullOrWhiteSpace(status) ? null : status, kind = string.IsNullOrWhiteSpace(kind) ? null : kind }), ct)))
            .RequirePermission(Permissions.SyncView);

        g.MapPost("/conflicts/{id:guid}/resolve", async (Guid id, SyncResolveRequest req, HttpContext http, KiteDb db, SyncSignal signal, CancellationToken ct) =>
        {
            var result = await db.InTransactionAsync(AccessScope.System, http.ActorOf(), async t =>
            {
                var c = await t.QuerySingleOrDefaultAsync<(string Kind, string Status, Guid? EventId, Guid? SubjectId, Guid? OtherId)>(
                    "SELECT kind, status, event_id, subject_id, other_id FROM sync.conflict WHERE id = @id FOR UPDATE", new { id });
                if (c.Kind is null) throw new KiteException(ErrorCodes.NotFound, "Conflict not found.", 404);
                if (c.Status != "open") throw new KiteException(ErrorCodes.SyncConflictState, "This conflict is already settled.", 409);
                var note = string.IsNullOrWhiteSpace(req.Note) ? null : req.Note.Trim();
                var uid = http.User.UserIdOf();
                string resolution;
                switch (c.Kind, req.Action)
                {
                    case ("failed_event", "retry"):
                        http.User.Demand(Permissions.SyncManage, null);
                        // Back into the apply queue; as a retry it fills in what is missing and never overwrites a later change.
                        await t.ExecuteAsync("UPDATE sync.inbox SET status = 'received', error = NULL WHERE event_id = @EventId AND status = 'failed'", new { c.EventId });
                        resolution = "retried";
                        break;
                    case ("failed_event", "dismiss"):
                        http.User.Demand(Permissions.SyncConflicts, null);
                        if (note is null) throw new KiteException(ErrorCodes.Validation, "Say why this event is set aside: it stays on record.", 400, "note");
                        await t.ExecuteAsync("UPDATE sync.inbox SET status = 'skipped' WHERE event_id = @EventId AND status = 'failed'", new { c.EventId });
                        resolution = "set_aside";
                        break;
                    case ("customer_duplicate", "merge"):
                        http.User.Demand(Permissions.SyncConflicts, null);
                        if (!t.Server.IsHeadOffice) throw new KiteException(ErrorCodes.NotHeadOffice, "Customers are merged at head office.", 409);
                        var survivor = await t.QuerySingleOrDefaultAsync<(string Status, Guid? MergedInto)>("SELECT status, merged_into_id FROM crm.customer WHERE id = @OtherId", new { c.OtherId });
                        if (survivor.Status != "active") throw new KiteException(ErrorCodes.SyncConflictState, "The customer to keep is no longer active.", 409);
                        // The duplicate points at the customer kept; its documents keep their own customer (8.2). The change reaches its branch by sync.
                        await t.ExecuteAsync("UPDATE crm.customer SET status = 'merged', merged_into_id = @OtherId, updated_by = @uid WHERE id = @SubjectId AND status = 'active'",
                            new { c.OtherId, c.SubjectId, uid });
                        await t.AuditAsync(new AuditEntry("crm.customer_merged", "customer", c.SubjectId, After: Json.Obj(new { into = c.OtherId, conflict = id, note })));
                        resolution = "merged";
                        break;
                    case ("customer_duplicate", "keep"):
                        http.User.Demand(Permissions.SyncConflicts, null);
                        resolution = "kept_both";
                        break;
                    case ("version_gate" or "security" or "sequence", "acknowledge"):
                        http.User.Demand(Permissions.SyncConflicts, null);
                        if (note is null) throw new KiteException(ErrorCodes.Validation, "Note what was done about it.", 400, "note");
                        resolution = "acknowledged";
                        break;
                    default:
                        throw new KiteException(ErrorCodes.Validation, $"'{req.Action}' is not a way to settle a {c.Kind.Replace('_', ' ')}.", 400, "action");
                }
                await t.ExecuteAsync("""
                    UPDATE sync.conflict SET status = CASE WHEN @resolution = 'set_aside' THEN 'dismissed' ELSE 'resolved' END, resolved_at = now(), resolved_by = @uid,
                           resolution = @resolution, resolution_note = @note WHERE id = @id
                    """, new { id, uid, resolution, note });
                await t.AuditAsync(new AuditEntry("sync.conflict_resolved", "sync_conflict", id, After: Json.Obj(new { c.Kind, resolution, note })));
                return resolution;
            }, ct);
            if (result == "retried") signal.Poke();
            return Results.Ok(new { resolution = result });
        }).RequireSignedIn();

        g.MapGet("/events", async (string? status, HttpContext http, KiteDb db, CancellationToken ct) =>
            Results.Ok(await db.InTransactionAsync(AccessScope.System, http.ActorOf(), t => t.RowsAsync("""
                SELECT i.event_id AS "eventId", i.origin_server_id AS "originServerId", s.name AS "originServerName", b.code AS "branchCode", i.origin_seq AS "originSeq",
                       i.event_type AS "eventType", i.status, i.attempts, i.error, i.received_at AS "receivedAt", i.applied_at AS "appliedAt", i.via,
                       jsonb_array_length(coalesce(i.payload->'rows', '[]')) AS "rows",
                       (SELECT string_agg(DISTINCT x->>'t', ', ') FROM jsonb_array_elements(coalesce(i.payload->'rows', '[]')) x) AS "tables"
                  FROM sync.inbox i LEFT JOIN core.server s ON s.id = i.origin_server_id LEFT JOIN core.branch b ON b.id = s.branch_id
                 WHERE i.status = coalesce(@status, 'failed') ORDER BY i.received_at DESC LIMIT 200
                """, new { status = string.IsNullOrWhiteSpace(status) ? null : status }), ct)))
            .RequirePermission(Permissions.SyncView);

        g.MapPost("/now", async (ServerContext server, SyncAgent agent, SyncApplier applier, CancellationToken ct) =>
        {
            SyncAgent.RunResult? run = null;
            if (server.Role == "branch") run = await agent.SyncNowAsync(ct);
            var applied = await applier.ApplyAllAsync(ct);
            return Results.Ok(new { run, applied });
        }).RequirePermission(Permissions.SyncManage);

        g.MapPost("/rebaseline", async (HttpContext http, KiteDb db, ServerContext server, BranchLinkService link, ISecretProtector secrets, CancellationToken ct) =>
        {
            if (server.Role != "branch") throw new KiteException(ErrorCodes.NotHeadOffice, "A re-baseline is for branch servers: head office is the source of its own data.", 409);
            var main = await link.MainServerIdAsync(ct) ?? throw new KiteException(ErrorCodes.NotHeadOffice, "This server has not joined head office.", 409);
            var c = await link.MainClientAsync(TimeSpan.FromMinutes(5), ct) ?? throw new KiteException(ErrorCodes.HeadOfficeUnreachable, "Not registered with head office.", 409);
            SyncSnapshotDto snapshot;
            using (var client = c.Http)
            {
                var res = await client.GetAsync(c.SyncUrl + "/sync/v1/snapshot", ct);
                if (!res.IsSuccessStatusCode) throw new KiteException(ErrorCodes.HeadOfficeUnreachable, $"Head office answered {(int)res.StatusCode}.", 502);
                snapshot = await res.Content.ReadFromJsonAsync<SyncSnapshotDto>(SyncWire.Json, ct) ?? throw new KiteException(ErrorCodes.HeadOfficeUnreachable, "Empty answer.", 502);
            }
            var started = DateTime.UtcNow;
            await db.InTransactionAsync(AccessScope.System, http.ActorOf(), async t =>
            {
                await SyncSnapshot.ImportAsync(t, snapshot, main, server.BranchId!.Value, secrets, removeMissing: true);
                await SyncStore.LogAsync(t, null, main, "snapshot", null, snapshot.Seq, snapshot.Tables.Count, 0, "ok", null, (long)(DateTime.UtcNow - started).TotalMilliseconds);
                await t.AuditAsync(new AuditEntry("sync.rebaselined", "server", server.ServerId, After: Json.Obj(new { headOfficeSeq = snapshot.Seq })));
            }, ct);
            return Results.Ok(new { seq = snapshot.Seq, tables = snapshot.Tables.Count });
        }).RequirePermission(Permissions.SyncManage);

        g.MapPost("/file/export", async (Guid? serverId, HttpContext http, SyncFiles files, KiteDb db, CancellationToken ct) =>
        {
            var (file, name) = await files.ExportAsync(serverId, ct);
            await db.InTransactionAsync(AccessScope.System, http.ActorOf(), t => t.AuditAsync(new AuditEntry("sync.file_exported", "server", serverId, After: Json.Obj(new { name, bytes = file.Length }))), ct);
            return Results.File(file, "application/octet-stream", name);
        }).RequirePermission(Permissions.SyncManage);

        g.MapPost("/file/import", async (HttpRequest request, HttpContext http, SyncFiles files, KiteDb db, CancellationToken ct) =>
        {
            using var ms = new MemoryStream();
            await request.Body.CopyToAsync(ms, ct);
            if (ms.Length == 0) throw new KiteException(ErrorCodes.SyncFile, "Choose the .kitesync file.", 400, "file");
            var result = await files.ImportAsync(ms.ToArray(), ct);
            await db.InTransactionAsync(AccessScope.System, http.ActorOf(), t => t.AuditAsync(new AuditEntry("sync.file_imported", "server", null, After: Json.Obj(result))), ct);
            return Results.Ok(result);
        }).RequirePermission(Permissions.SyncManage).WithMetadata(new DisableRequestSizeLimitAttribute());
    }

    private static async Task<object> StatusAsync(KiteDb db, ServerContext server, SyncAgent agent, BranchLinkService link, CancellationToken ct) =>
        await db.InTransactionAsync(AccessScope.System, ActorContext.System, async t =>
        {
            var conflicts = await t.RowsAsync("""SELECT kind, count(*) AS "count" FROM sync.conflict WHERE status = 'open' GROUP BY kind ORDER BY kind""");
            var recent = await t.RowsAsync("""
                SELECT l.created_at AS "at", l.direction, l.result, l.count, l.bytes, l.from_seq AS "fromSeq", l.to_seq AS "toSeq", l.duration_ms AS "ms", l.error,
                       s.name AS "peerName", b.code AS "branchCode"
                  FROM sync.batch_log l LEFT JOIN core.server s ON s.id = l.peer_server_id LEFT JOIN core.branch b ON b.id = s.branch_id
                 ORDER BY l.created_at DESC LIMIT 25
                """);
            var failed = await t.ExecuteScalarAsync<long>("SELECT count(*) FROM sync.inbox WHERE status = 'failed'");
            var outbox = await t.QuerySingleOrDefaultAsync<(long Latest, long Pending, DateTime? Oldest)>("""
                SELECT coalesce(max(origin_seq), 0), count(*) FILTER (WHERE status = 'pending'), min(recorded_at) FILTER (WHERE status = 'pending')
                  FROM sync.outbox WHERE origin_server_id = @s
                """, new { s = server.ServerId });
            var common = new { role = server.Role, serverId = server.ServerId, protocol = SyncRules.Protocol, eventSchema = SyncRules.EventSchema, failed, conflicts, recent };
            if (server.Role == "branch")
            {
                var main = await t.ExecuteScalarAsync<Guid?>("SELECT id FROM core.server WHERE role IN ('combined','main') AND NOT is_self LIMIT 1");
                var inCur = await t.QuerySingleOrDefaultAsync<(long Acked, long Applied, long? GateSeq, int? GateSchema)>(
                    "SELECT last_acked_seq, last_applied_seq, gate_seq, gate_schema FROM sync.peer_cursor WHERE peer_server_id = @main AND direction = 'in'", new { main });
                var outCur = await t.ExecuteScalarAsync<long?>("SELECT last_acked_seq FROM sync.peer_cursor WHERE peer_server_id = @main AND direction = 'out'", new { main }) ?? 0;
                var waiting = await t.ExecuteScalarAsync<long>("SELECT count(*) FROM sync.inbox WHERE origin_server_id = @main AND status = 'received'", new { main });
                return (object)new
                {
                    common.role, common.serverId, common.protocol, common.eventSchema, common.failed, common.conflicts, common.recent,
                    link = new
                    {
                        mainUrl = link.MainUrl, heartbeatOkAt = link.LastOkAt, heartbeatError = link.LastError, pushOkAt = agent.LastPushOkAt, pullOkAt = agent.LastPullOkAt,
                        error = agent.LastError, failures = agent.Failures, nextAttemptAt = agent.NextAttemptAt, behind = agent.Behind, revoked = link.Revoked,
                    },
                    up = new { latestSeq = outbox.Latest, ackedSeq = outCur, pending = outbox.Pending, oldestPendingAt = outbox.Oldest is { } o ? SyncStore.Utc(o) : (DateTimeOffset?)null },
                    down = new { storedSeq = inCur.Acked, appliedSeq = inCur.Applied, waiting, gateSeq = inCur.GateSeq, gateSchema = inCur.GateSchema },
                };
            }
            var branches = await t.RowsAsync("""
                SELECT s.id AS "serverId", s.name AS "serverName", s.status, s.app_version AS "appVersion", s.last_seen_at AS "lastSeenAt",
                       (s.last_seen_at > now() - interval '90 seconds') AS "online",
                       b.id AS "branchId", b.code AS "branchCode", b.name_en AS "branchNameEn", b.name_ar AS "branchNameAr",
                       coalesce(ci.last_acked_seq, 0) AS "upStoredSeq", coalesce(ci.last_applied_seq, 0) AS "upAppliedSeq", ci.last_contact_at AS "upContactAt",
                       ci.peer_pending AS "pendingAtBranch", ci.peer_oldest_pending AS "oldestPendingAt", ci.peer_schema_version AS "schemaVersion",
                       ci.gate_seq AS "gateSeq", ci.gate_schema AS "gateSchema",
                       coalesce(co.last_acked_seq, 0) AS "downAckedSeq", co.last_contact_at AS "downContactAt",
                       (SELECT count(*) FROM sync.outbox o WHERE o.event_type = 'sync.changes' AND o.origin_seq > coalesce(co.last_acked_seq, 0)
                           AND o.relay_origin_server_id IS DISTINCT FROM s.id AND (o.target_branches IS NULL OR b.id = ANY (o.target_branches))) AS "downWaiting",
                       (SELECT count(*) FROM sync.inbox i WHERE i.origin_server_id = s.id AND i.status = 'failed') AS "failed",
                       (SELECT count(*) FROM sync.inbox i WHERE i.origin_server_id = s.id AND i.status = 'received') AS "toApply",
                       (SELECT count(*) FROM sync.conflict c WHERE c.status = 'open' AND (c.branch_id = b.id OR c.origin_server_id = s.id)) AS "openConflicts",
                       (SELECT coalesce(sum(l.count), 0) FROM sync.batch_log l WHERE l.peer_server_id = s.id AND l.created_at > now() - interval '1 hour' AND l.result = 'ok') AS "eventsLastHour",
                       (SELECT coalesce(sum(l.bytes), 0) FROM sync.batch_log l WHERE l.peer_server_id = s.id AND l.created_at > now() - interval '1 hour' AND l.result = 'ok') AS "bytesLastHour"
                  FROM core.server s JOIN core.branch b ON b.id = s.branch_id
                  LEFT JOIN sync.peer_cursor ci ON ci.peer_server_id = s.id AND ci.direction = 'in'
                  LEFT JOIN sync.peer_cursor co ON co.peer_server_id = s.id AND co.direction = 'out'
                 WHERE s.role = 'branch' AND NOT s.is_self
                 ORDER BY s.status = 'active' DESC, b.code
                """);
            return new
            {
                common.role, common.serverId, common.protocol, common.eventSchema, common.failed, common.conflicts, common.recent,
                outbox = new { latestSeq = outbox.Latest, pending = outbox.Pending },
                branches,
            };
        }, ct);
}

public static class TransferEndpoints
{
    public static void Map(WebApplication app)
    {
        var g = app.MapGroup("/api/v1/transfers");

        g.MapGet("", async (string? direction, string? status, Guid? branchId, HttpContext http, KiteDb db, CancellationToken ct) =>
            Results.Ok(await db.InTransactionAsync(http.User.ScopeOf(), http.ActorOf(), t => TransferCore.ListAsync(t,
                direction is "in" or "out" ? direction : null, string.IsNullOrWhiteSpace(status) ? null : status, branchId), ct)))
            .RequirePermission(Permissions.InvView);

        g.MapGet("/{id:guid}", async (Guid id, HttpContext http, KiteDb db, CancellationToken ct) =>
            Results.Ok(await db.InTransactionAsync(http.User.ScopeOf(), http.ActorOf(), t => TransferCore.DetailAsync(t, id), ct)))
            .RequirePermission(Permissions.InvView);

        // Where stock can be sent: every active branch of the business (a branch user sees only their own in the branch list).
        g.MapGet("/destinations", async (KiteDb db, CancellationToken ct) =>
            Results.Ok(await db.InTransactionAsync(AccessScope.System, ActorContext.System, t => t.RowsAsync("""
                SELECT id, code, name_en AS "nameEn", name_ar AS "nameAr", is_head_office AS "isHeadOffice" FROM core.branch WHERE status = 'active' ORDER BY code
                """), ct)))
            .RequirePermission(Permissions.InvTransfer);

        g.MapPost("", async (TransferInput req, HttpContext http, KiteDb db, ServerContext server, LicenceService licence, CancellationToken ct) =>
        {
            await licence.RequireTransactAsync(ct);
            var from = req.FromBranchId ?? (server.Role == "branch" ? server.BranchId : null);
            http.User.Demand(Permissions.InvTransfer, from);
            var id = await db.InTransactionAsync(http.User.ScopeOf(), http.ActorOf(), async t =>
            {
                var tid = await TransferCore.DispatchAsync(t, req with { FromBranchId = from }, http.User.UserIdOf(), from);
                return tid;
            }, ct);
            return Results.Ok(await db.InTransactionAsync(http.User.ScopeOf(), http.ActorOf(), t => TransferCore.DetailAsync(t, id), ct));
        }).RequireSignedIn();

        g.MapPost("/{id:guid}/receive", async (Guid id, TransferReceiveInput req, HttpContext http, KiteDb db, LicenceService licence, CancellationToken ct) =>
        {
            await licence.RequireTransactAsync(ct);
            await db.InTransactionAsync(http.User.ScopeOf(), http.ActorOf(), async t =>
            {
                var to = await t.ExecuteScalarAsync<Guid?>("SELECT to_branch_id FROM inv.transfer WHERE id = @id", new { id })
                    ?? throw new KiteException(ErrorCodes.NotFound, "Transfer not found. If it was just sent, wait for the next sync with head office.", 404);
                http.User.Demand(Permissions.InvTransfer, to);
                // The receiving branch writes rows the sender can read, and adopts the phones' history: all-branch scope for those rows only.
                await t.WithAllBranchesAsync(() => TransferCore.ReceiveAsync(t, id, req, http.User.UserIdOf()));
            }, ct);
            return Results.Ok(await db.InTransactionAsync(http.User.ScopeOf(), http.ActorOf(), t => TransferCore.DetailAsync(t, id), ct));
        }).RequireSignedIn();

        g.MapPost("/{id:guid}/write-off", async (Guid id, TransferWriteOffInput req, HttpContext http, KiteDb db, CancellationToken ct) =>
        {
            await db.InTransactionAsync(http.User.ScopeOf(), http.ActorOf(), async t =>
            {
                var tr = await t.QuerySingleOrDefaultAsync<(Guid From, Guid To)>("SELECT branch_id, to_branch_id FROM inv.transfer WHERE id = @id", new { id });
                if (tr.From == Guid.Empty) throw new KiteException(ErrorCodes.NotFound, "Transfer not found.", 404);
                http.User.Demand(Permissions.InvTransferWriteOff, req.Side == "sender" ? tr.From : tr.To);
                await t.WithAllBranchesAsync(() => TransferCore.WriteOffAsync(t, id, req, http.User.UserIdOf()));
            }, ct);
            return Results.Ok(await db.InTransactionAsync(http.User.ScopeOf(), http.ActorOf(), t => TransferCore.DetailAsync(t, id), ct));
        }).RequireSignedIn();
    }
}
