using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kite.Host.Features;
using Kite.Identity;
using Kite.Persistence;
using Kite.Platform;
using Npgsql;

namespace Kite.Host.Infrastructure;

// ------------------------------------------------------------------------------------------------ wire format (7.1)
/// <summary>An outbox event as it travels. The payload goes as the exact text that was hashed and signed.</summary>
public sealed record SyncEventDto(Guid EventId, string EventType, int SchemaVersion, string AggregateType, Guid AggregateId, int AggregateVersion,
    Guid BusinessId, Guid? OriginBranchId, Guid OriginServerId, Guid? OriginDeviceId, Guid? ActorUserId, long OriginSeq,
    DateTimeOffset OccurredAt, DateTimeOffset RecordedAt, string Payload, string PayloadSha256, Guid[]? TargetBranches = null, Guid? RelayOriginServerId = null);

/// <summary>
/// Branch to head office (7.3). The batch id is the idempotency key; the signature is the sending server's.
/// CompleteBefore and Remaining (Phase 13) say how complete head office is once it holds the batch: every event the branch recorded
/// before CompleteBefore is in it or was sent before, and Remaining events are still to come. Older servers leave them out.
/// </summary>
public sealed record SyncBatchDto(Guid BatchId, long FromSeq, long ToSeq, string Protocol, string AppVersion, int DbSchema, List<SyncEventDto> Events, string Signature,
    DateTimeOffset? CompleteBefore = null, long? Remaining = null);
public sealed record SyncBatchAck(long AckedSeq, string Result, long? Expected = null, string? Message = null);

/// <summary>Head office to a branch (7.4): the events after a position, the position to ask from next, and how far head office has stored the branch's own events.</summary>
public sealed record SyncChangesDto(Guid BatchId, long After, long NextAfter, long LatestSeq, long UpAcked, string Protocol, List<SyncEventDto> Events, string Signature);
public sealed record SyncAckRequest(long Seq);
public sealed record SyncSnapshotDto(long Seq, JsonObject Tables);

/// <summary>A .kitesync file's contents (7.7): a branch's events for head office, or head office's changes for a branch.</summary>
public sealed record SyncFileContent(string Kind, SyncBatchDto? Batch, SyncChangesDto? Changes);

public static class SyncWire
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static byte[] Digest(Guid batchId, long from, long to, IEnumerable<SyncEventDto> events) =>
        SyncCrypto.BatchDigest(batchId, from, to, events.Select(e => (e.EventId, e.OriginSeq, e.PayloadSha256)));
}

// ------------------------------------------------------------------------------------------------ secrets in rows
/// <summary>
/// Columns encrypted with one server's own key (V0021 secret_columns: a user's two-step secret). The sender decrypts them
/// for the journey (mutual TLS, or an encrypted .kitesync file); the receiver encrypts them again with its own key before
/// it stores the event. Nothing else is decrypted.
/// </summary>
public static class SyncSecrets
{
    private const string Plain = "kite-plain:";
    private static Dictionary<string, string[]>? _columns;

    public static async Task LoadAsync(DbTx t)
    {
        if (_columns is not null) return;
        var rows = await t.RowsAsync("SELECT table_name, secret_columns FROM sync.table_rule WHERE cardinality(secret_columns) > 0");
        _columns = rows.ToDictionary(r => (string)r["table_name"]!, r => (string[])r["secret_columns"]!, StringComparer.Ordinal);
    }

    private static bool Touches(string payload) => _columns is { Count: > 0 } c && c.Values.SelectMany(x => x).Any(col => payload.Contains('"' + col + '"', StringComparison.Ordinal));

    /// <summary>Decrypts secret columns for sending. Returns the payload unchanged when it has none.</summary>
    public static string ForSending(string payload, ISecretProtector secrets) => Transform(payload, v =>
        v.StartsWith("\\x", StringComparison.Ordinal) ? Plain + Convert.ToBase64String(secrets.Unprotect(Convert.FromHexString(v[2..]))) : v);

    /// <summary>Encrypts received secret columns with this server's key, for storing.</summary>
    public static string ForStoring(string payload, ISecretProtector secrets) => Transform(payload, v =>
        v.StartsWith(Plain, StringComparison.Ordinal) ? "\\x" + Convert.ToHexStringLower(secrets.Protect(Convert.FromBase64String(v[Plain.Length..]))) : v);

    private static string Transform(string payload, Func<string, string> f)
    {
        if (!Touches(payload)) return payload;
        var doc = JsonNode.Parse(payload) as JsonObject;
        if (doc?["rows"] is not JsonArray rows) return payload;
        foreach (var r in rows.OfType<JsonObject>())
        {
            if (r["t"]?.GetValue<string>() is not { } table || !_columns!.TryGetValue(table, out var cols) || r["r"] is not JsonObject row) continue;
            foreach (var c in cols)
                if (row[c] is JsonValue jv && jv.TryGetValue<string>(out var s)) row[c] = f(s);
        }
        return doc.ToJsonString();
    }
}

// ------------------------------------------------------------------------------------------------ store and apply
public static class SyncStore
{
    public const string OutboxSelect = """
        SELECT event_id AS EventId, event_type AS EventType, schema_version AS SchemaVersion, aggregate_type AS AggregateType, aggregate_id AS AggregateId,
               aggregate_version AS AggregateVersion, business_id AS BusinessId, origin_branch_id AS OriginBranchId, origin_server_id AS OriginServerId,
               origin_device_id AS OriginDeviceId, actor_user_id AS ActorUserId, origin_seq AS OriginSeq, occurred_at AS OccurredAt, recorded_at AS RecordedAt,
               payload::text AS Payload, encode(payload_sha256, 'hex') AS PayloadSha256, target_branches AS TargetBranches,
               relay_origin_server_id AS RelayOriginServerId, length(payload::text) AS Size
          FROM sync.outbox
        """;

    public sealed class OutboxRow
    {
        public Guid EventId { get; set; }
        public string EventType { get; set; } = "";
        public int SchemaVersion { get; set; }
        public string AggregateType { get; set; } = "";
        public Guid AggregateId { get; set; }
        public int AggregateVersion { get; set; }
        public Guid BusinessId { get; set; }
        public Guid? OriginBranchId { get; set; }
        public Guid OriginServerId { get; set; }
        public Guid? OriginDeviceId { get; set; }
        public Guid? ActorUserId { get; set; }
        public long OriginSeq { get; set; }
        public DateTime OccurredAt { get; set; }
        public DateTime RecordedAt { get; set; }
        public string Payload { get; set; } = "";
        public string PayloadSha256 { get; set; } = "";
        public Guid[]? TargetBranches { get; set; }
        public Guid? RelayOriginServerId { get; set; }
        public long Size { get; set; }

        public SyncEventDto ToDto(string? payload = null) => new(EventId, EventType, SchemaVersion, AggregateType, AggregateId, AggregateVersion, BusinessId,
            OriginBranchId, OriginServerId, OriginDeviceId, ActorUserId, OriginSeq, Utc(OccurredAt), Utc(RecordedAt), payload ?? Payload,
            payload is null ? PayloadSha256 : SyncCrypto.Sha256Hex(payload), TargetBranches, RelayOriginServerId);
    }

    public static DateTimeOffset Utc(DateTime d) => new(DateTime.SpecifyKind(d, DateTimeKind.Utc));

    /// <summary>This server's own events from <paramref name="fromSeq"/> on, cut to one batch (7.3). Acknowledged events are read too: a head office restored from a backup asks for them again.</summary>
    public static async Task<List<SyncEventDto>> OwnEventsAsync(DbTx t, long fromSeq, ISecretProtector secrets, int maxEvents = SyncRules.BatchMaxEvents, long maxBytes = SyncRules.BatchMaxBytes)
    {
        var rows = (await t.QueryAsync<OutboxRow>(OutboxSelect + " WHERE origin_seq >= @fromSeq AND origin_server_id = @self ORDER BY origin_seq LIMIT @n",
            new { fromSeq, self = t.Server.ServerId, n = maxEvents })).ToList();
        var take = SyncRules.Cut(rows.Select(r => r.Size).ToList(), maxEvents, maxBytes);
        await SyncSecrets.LoadAsync(t);
        return rows.Take(take).Select(r => { var p = SyncSecrets.ForSending(r.Payload, secrets); return r.ToDto(p == r.Payload ? null : p); }).ToList();
    }

    /// <summary>
    /// The moment before which every event this server records is already committed: now, or the start of the oldest transaction still
    /// open (an event carries its transaction's start time, so one committing later is never older than this). Read it before reading events.
    /// </summary>
    public static Task<DateTime> SafePointAsync(DbTx t) => t.ExecuteScalarAsync<DateTime>("""
        SELECT least(clock_timestamp(), coalesce((SELECT min(xact_start) FROM pg_stat_activity
                                                   WHERE datname = current_database() AND pid <> pg_backend_pid() AND xact_start IS NOT NULL), clock_timestamp()))
        """);

    /// <summary>
    /// One batch of this server's own events from <paramref name="fromSeq"/>, with how complete head office will be once it holds them (Phase 13):
    /// every event recorded before CompleteBefore is in the batch or was acknowledged before it, and Remaining are still to come.
    /// </summary>
    public static async Task<(List<SyncEventDto> Events, DateTimeOffset CompleteBefore, long Remaining)> OwnBatchAsync(DbTx t, long fromSeq, ISecretProtector secrets,
        int maxEvents = SyncRules.BatchMaxEvents, long maxBytes = SyncRules.BatchMaxBytes)
    {
        var safe = await SafePointAsync(t);
        var events = await OwnEventsAsync(t, fromSeq, secrets, maxEvents, maxBytes);
        var last = events.Count > 0 ? events[^1].OriginSeq : fromSeq - 1;
        var rest = await t.QuerySingleOrDefaultAsync<(long Count, DateTime? Oldest)>(
            "SELECT count(*), min(occurred_at) FROM sync.outbox WHERE origin_server_id = @self AND origin_seq > @last", new { self = t.Server.ServerId, last });
        return (events, Utc(rest.Oldest is { } o && o < safe ? o : safe), rest.Count);
    }

    /// <summary>
    /// Head office holds every event a branch server recorded before <paramref name="before"/> (Phase 13 "data as of"). Only moves forward,
    /// and never past head office's own clock.
    /// </summary>
    public static Task CompleteUntilAsync(DbTx t, Guid peer, DateTimeOffset before) =>
        t.ExecuteAsync("""
            UPDATE sync.peer_cursor SET complete_until = greatest(complete_until, least(@before::timestamptz, now()) - interval '1 microsecond')
             WHERE peer_server_id = @peer AND direction = 'in'
            """, new { peer, before = before.UtcDateTime });

    public static async Task<int> StoreAsync(DbTx t, IEnumerable<SyncEventDto> events, string via, Guid? batchId, ISecretProtector secrets)
    {
        await SyncSecrets.LoadAsync(t);
        var n = 0;
        foreach (var e in events)
        {
            var payload = SyncSecrets.ForStoring(e.Payload, secrets);
            n += await t.ExecuteAsync("""
                INSERT INTO sync.inbox (event_id, origin_server_id, origin_seq, origin_branch_id, event_type, schema_version, aggregate_type, aggregate_id,
                                        aggregate_version, business_id, origin_device_id, actor_user_id, occurred_at, recorded_at, payload, payload_sha256,
                                        target_branches, relay_origin_server_id, via, batch_id)
                VALUES (@EventId, @OriginServerId, @OriginSeq, @OriginBranchId, @EventType, @SchemaVersion, @AggregateType, @AggregateId,
                        @AggregateVersion, @BusinessId, @OriginDeviceId, @ActorUserId, @OccurredAt, @RecordedAt, @payload::jsonb,
                        sha256(convert_to(@payload::jsonb::text, 'UTF8')), @TargetBranches, @RelayOriginServerId, @via, @batchId)
                ON CONFLICT DO NOTHING
                """, new
            {
                e.EventId, e.OriginServerId, e.OriginSeq, e.OriginBranchId, e.EventType, e.SchemaVersion, e.AggregateType, e.AggregateId, e.AggregateVersion,
                e.BusinessId, e.OriginDeviceId, e.ActorUserId, OccurredAt = e.OccurredAt.UtcDateTime, RecordedAt = e.RecordedAt.UtcDateTime, payload,
                e.TargetBranches, e.RelayOriginServerId, via, batchId,
            });
        }
        return n;
    }

    public static async Task<long> CursorAsync(DbTx t, Guid peer, string direction) =>
        await t.ExecuteScalarAsync<long?>("SELECT last_acked_seq FROM sync.peer_cursor WHERE peer_server_id = @peer AND direction = @direction",
            new { peer, direction }) ?? 0;

    public static Task SetCursorAsync(DbTx t, Guid peer, string direction, long ackedSeq, string? appVersion = null, int? schema = null, string? protocol = null) =>
        t.ExecuteAsync("""
            INSERT INTO sync.peer_cursor (peer_server_id, direction, last_acked_seq, last_contact_at, peer_app_version, peer_schema_version, peer_protocol)
            VALUES (@peer, @direction, @ackedSeq, now(), @appVersion, @schema, @protocol)
            ON CONFLICT (peer_server_id, direction) DO UPDATE SET last_acked_seq = greatest(sync.peer_cursor.last_acked_seq, EXCLUDED.last_acked_seq),
                   last_contact_at = now(), peer_app_version = coalesce(EXCLUDED.peer_app_version, sync.peer_cursor.peer_app_version),
                   peer_schema_version = coalesce(EXCLUDED.peer_schema_version, sync.peer_cursor.peer_schema_version),
                   peer_protocol = coalesce(EXCLUDED.peer_protocol, sync.peer_cursor.peer_protocol), last_error = NULL, updated_at = now()
            """, new { peer, direction, ackedSeq, appVersion, schema, protocol });

    /// <summary>Sets a cursor to exactly <paramref name="seq"/> (a gap answer moves the sender back to what the receiver expects).</summary>
    public static Task ResetCursorAsync(DbTx t, Guid peer, string direction, long seq) =>
        t.ExecuteAsync("""
            INSERT INTO sync.peer_cursor (peer_server_id, direction, last_acked_seq) VALUES (@peer, @direction, @seq)
            ON CONFLICT (peer_server_id, direction) DO UPDATE SET last_acked_seq = @seq, updated_at = now()
            """, new { peer, direction, seq });

    public static Task LogAsync(DbTx t, Guid? batchId, Guid? peer, string direction, long? from, long? to, int count, long bytes, string result, string? error, long ms) =>
        t.ExecuteAsync("""
            INSERT INTO sync.batch_log (id, batch_id, peer_server_id, direction, from_seq, to_seq, count, bytes, result, error, duration_ms)
            VALUES (@id, @batchId, @peer, @direction, @from, @to, @count, @bytes, @result, @error, @ms)
            """, new { id = t.NewId(), batchId, peer, direction, from, to, count, bytes, result, error = error is { Length: > 900 } ? error[..900] : error, ms = (int)Math.Min(ms, int.MaxValue) });

    public static Task<Guid> OpenConflictAsync(DbTx t, string kind, Guid? branchId, Guid? eventId, Guid? originServer, string? subjectType, Guid? subjectId,
        Guid? otherId, object details, string assignee) =>
        t.ExecuteScalarAsync<Guid>("""
            INSERT INTO sync.conflict (id, business_id, branch_id, kind, event_id, origin_server_id, subject_type, subject_id, other_id, details, assignee_role)
            VALUES (@id, (SELECT id FROM core.business LIMIT 1), @branchId, @kind, @eventId, @originServer, @subjectType, @subjectId, @otherId, @details::jsonb, @assignee)
            ON CONFLICT DO NOTHING
            RETURNING id
            """, new { id = t.NewId(), branchId, kind, eventId, originServer, subjectType, subjectId, otherId, details = JsonSerializer.Serialize(details, SyncWire.Json), assignee });

    /// <summary>Branches this server keeps itself: on a branch server its own; on head office every branch without its own server.</summary>
    public static async Task<Guid[]> LocalBranchesAsync(DbTx t) =>
        t.Server.Role == "branch"
            ? (t.Server.BranchId is { } b ? [b] : [])
            : (await t.QueryAsync<Guid>("SELECT id FROM core.branch WHERE NOT (id = ANY (sync.remote_branches()))")).ToArray();
}

/// <summary>
/// Applies received events in order, per sending server (7.3, 7.4). An event that fails is set aside as a failed event for
/// review (never retried for ever, never dropped) and the stream goes on; an event of a newer shape stops that stream
/// until this server is upgraded (the version gate). A retried event fills in what is missing and never overwrites a
/// later change.
/// </summary>
public static class SyncApply
{
    public sealed record Outcome(int Applied, int Failed, bool Gated);

    private sealed record Pending(Guid EventId, long OriginSeq, string EventType, int SchemaVersion, Guid? OriginBranchId, string Payload, int Attempts);

    public static async Task<Outcome> ApplyOriginAsync(DbTx t, Guid origin, int max)
    {
        var events = (await t.QueryAsync<Pending>("""
            SELECT event_id AS EventId, origin_seq AS OriginSeq, event_type AS EventType, schema_version AS SchemaVersion, origin_branch_id AS OriginBranchId,
                   payload::text AS Payload, attempts AS Attempts
              FROM sync.inbox WHERE origin_server_id = @origin AND status = 'received' ORDER BY origin_seq LIMIT @max FOR UPDATE
            """, new { origin, max })).ToList();
        int applied = 0, failed = 0;
        long lastSeq = 0;
        var gated = false;
        var touchedTransfers = false;
        var newCustomers = new List<Guid>();
        // The branch the events come from: a branch server's own branch (rows passed on are never sent back to it).
        var originBranch = await t.ExecuteScalarAsync<Guid?>("SELECT branch_id FROM core.server WHERE id = @origin AND role = 'branch'", new { origin });
        foreach (var e in events)
        {
            var verdict = SyncRules.Schema(e.SchemaVersion);
            if (verdict == SyncRules.SchemaVerdict.Gate)
            {
                await t.ExecuteAsync("""
                    INSERT INTO sync.peer_cursor (peer_server_id, direction, gate_seq, gate_schema) VALUES (@origin, 'in', @OriginSeq, @SchemaVersion)
                    ON CONFLICT (peer_server_id, direction) DO UPDATE SET gate_seq = @OriginSeq, gate_schema = @SchemaVersion, updated_at = now()
                    """, new { origin, e.OriginSeq, e.SchemaVersion });
                await SyncStore.OpenConflictAsync(t, "version_gate", t.Server.BranchId, e.EventId, origin, null, null, null,
                    new { e.OriginSeq, eventSchema = e.SchemaVersion, ourSchema = SyncRules.EventSchema }, "owner");
                gated = true;
                break;
            }
            lastSeq = e.OriginSeq;
            if (verdict == SyncRules.SchemaVerdict.Refuse)
            {
                await FailAsync(t, origin, e.EventId, originBranch, $"The event's shape ({e.SchemaVersion}) is too old for this server ({SyncRules.EventSchema}).");
                failed++;
                continue;
            }
            if (e.EventType != "sync.changes")
            {
                await t.ExecuteAsync("UPDATE sync.inbox SET status = 'applied', applied_at = now() WHERE event_id = @EventId", new { e.EventId });
                applied++;
                continue;
            }
            var payload = JsonNode.Parse(Upcast(e.Payload, e.SchemaVersion)) as JsonObject;
            var rows = payload?["rows"] as JsonArray ?? [];
            await t.ExecuteAsync("SAVEPOINT sync_event");
            try
            {
                await t.ExecuteAsync("SELECT sync.apply_changes(@rows::jsonb, @origin, @branch, false, @fill)",
                    new { rows = rows.ToJsonString(), origin, branch = originBranch ?? e.OriginBranchId, fill = e.Attempts > 0 });
                await t.ExecuteAsync("RELEASE SAVEPOINT sync_event");
                await t.ExecuteAsync("UPDATE sync.inbox SET status = 'applied', applied_at = now(), error = NULL WHERE event_id = @EventId", new { e.EventId });
                applied++;
                foreach (var r in rows.OfType<JsonObject>())
                {
                    var table = r["t"]?.GetValue<string>();
                    if (table is not null && table.StartsWith("inv.transfer", StringComparison.Ordinal)) touchedTransfers = true;
                    if (table == "crm.customer" && r["o"]?.GetValue<string>() == "i" && r["r"]?["id"]?.GetValue<string>() is { } cid) newCustomers.Add(Guid.Parse(cid));
                }
            }
            catch (PostgresException ex)
            {
                await t.ExecuteAsync("ROLLBACK TO SAVEPOINT sync_event");
                await FailAsync(t, origin, e.EventId, originBranch, ex.MessageText + (ex.Detail is { } d ? " " + d : ""));
                failed++;
            }
        }
        if (lastSeq > 0)
            await t.ExecuteAsync("""
                INSERT INTO sync.peer_cursor (peer_server_id, direction, last_applied_seq) VALUES (@origin, 'in', @lastSeq)
                ON CONFLICT (peer_server_id, direction) DO UPDATE SET last_applied_seq = greatest(sync.peer_cursor.last_applied_seq, @lastSeq), updated_at = now()
                """, new { origin, lastSeq });
        if (!gated && events.Count > 0)
            await t.ExecuteAsync("UPDATE sync.peer_cursor SET gate_seq = NULL, gate_schema = NULL WHERE peer_server_id = @origin AND direction = 'in' AND gate_seq IS NOT NULL",
                new { origin });
        if (newCustomers.Count > 0 && t.Server.IsHeadOffice) await CustomerDuplicates.FindAsync(t, newCustomers);
        if (touchedTransfers) await TransferCore.CloseReceivedAsync(t);
        return new Outcome(applied, failed, gated);
    }

    private static async Task FailAsync(DbTx t, Guid origin, Guid eventId, Guid? branch, string error)
    {
        await t.ExecuteAsync("UPDATE sync.inbox SET status = 'failed', attempts = attempts + 1, error = @error WHERE event_id = @eventId",
            new { eventId, error = error.Length > 1500 ? error[..1500] : error });
        await SyncStore.OpenConflictAsync(t, "failed_event", branch, eventId, origin, null, null, null, new { error }, "owner");
    }

    /// <summary>Converts an event one shape older to the current shape (7.6). Shape 0 and 1 rows are the same.</summary>
    public static string Upcast(string payload, int schema) => schema switch
    {
        SyncRules.EventSchema => payload,
        SyncRules.EventSchema - 1 => payload,
        _ => throw new InvalidOperationException($"No upcaster from shape {schema}."),
    };
}

/// <summary>The same person created at two branches (8.2): head office proposes a merge; a manager decides.</summary>
public static class CustomerDuplicates
{
    public static async Task FindAsync(DbTx t, IReadOnlyCollection<Guid> ids)
    {
        var rows = await t.QueryAsync<(Guid Id, Guid OtherId, Guid? Branch, string Name, string OtherName, string Number, string OtherNumber, string Phone)>("""
            SELECT c.id, o.id, c.origin_branch_id, c.name_en, o.name_en, c.number, o.number, c.phone_e164
              FROM crm.customer c JOIN crm.customer o ON o.phone_e164 = c.phone_e164 AND o.id <> c.id AND o.status = 'active' AND o.merged_into_id IS NULL
             WHERE c.id = ANY(@ids) AND c.status = 'active' AND c.phone_e164 IS NOT NULL
            """, new { ids = ids.ToArray() });
        foreach (var r in rows)
            await SyncStore.OpenConflictAsync(t, "customer_duplicate", r.Branch, null, null, "customer", r.Id, r.OtherId,
                new { customer = new { r.Id, r.Number, r.Name }, other = new { id = r.OtherId, number = r.OtherNumber, name = r.OtherName }, phone = r.Phone }, "branch_manager");
    }
}

// ------------------------------------------------------------------------------------------------ head office: the sync hub
public sealed class SyncHub(KiteDb db, ServerContext server, PkiService pki, ISecretProtector secrets, SyncSignal signal, ILogger<SyncHub> log)
{
    private async Task<X509Certificate2> BranchCertAsync(DbTx t, Guid serverId)
    {
        var pem = await t.ExecuteScalarAsync<string?>("""
            SELECT cert_pem FROM pki.certificate WHERE server_id = @serverId AND kind = 'branch_server' AND revoked_at IS NULL ORDER BY issued_at DESC LIMIT 1
            """, new { serverId }) ?? throw new KiteException(ErrorCodes.CertificateRejected, "This server's certificate is not on record.", 401);
        return BusinessCa.FromPem(pem);
    }

    /// <summary>
    /// Takes a branch server's batch (7.3): checks that every event is that server's own and signed by it, absorbs repeats,
    /// answers a gap with the sequence it expects, stores the rest and acknowledges the highest contiguous sequence.
    /// The events are applied afterwards; a business conflict never blocks the transport.
    /// </summary>
    public async Task<SyncBatchAck> ReceiveAsync(PkiService.BranchIdentity who, SyncBatchDto batch, string via, CancellationToken ct)
    {
        var started = DateTime.UtcNow;
        if (SyncRules.ProtocolMajor(batch.Protocol) != SyncRules.ProtocolMajor(SyncRules.Protocol))
            throw new KiteException(ErrorCodes.SyncVersion, $"Head office speaks sync protocol {SyncRules.Protocol}; this server speaks {batch.Protocol}. Install the same KITE version.", 426);
        var events = batch.Events ?? [];
        var bytes = events.Sum(e => (long)e.Payload.Length);
        string? refusal = null;
        foreach (var e in events)
        {
            if (e.OriginServerId != who.ServerId || (e.OriginBranchId is { } b && b != who.BranchId) || e.BusinessId != server.BusinessId)
            {
                refusal = $"Event {e.EventId} claims server {e.OriginServerId} / branch {e.OriginBranchId}; the certificate is server {who.ServerId} of branch {who.BranchId}.";
                break;
            }
        }
        if (refusal is not null)
        {
            await db.InTransactionAsync(AccessScope.System, ActorContext.System, async t =>
            {
                await SyncStore.OpenConflictAsync(t, "security", who.BranchId, null, who.ServerId, "server", who.ServerId, null,
                    new { reason = refusal, batch.BatchId, via }, "owner");
                await t.AuditAsync(new AuditEntry("sync.batch_refused", "server", who.ServerId, After: Json.Obj(new { reason = refusal, batch.BatchId, via })));
                await SyncStore.LogAsync(t, batch.BatchId, who.ServerId, via == "file" ? "file_import" : "up_received", batch.FromSeq, batch.ToSeq, events.Count, bytes, "refused", refusal,
                    (long)(DateTime.UtcNow - started).TotalMilliseconds);
            }, ct);
            log.LogWarning("Refused a sync batch from server {Server}: {Reason}", who.ServerId, refusal);
            throw new KiteException(ErrorCodes.SyncOriginMismatch, "The batch has events that are not this server's own. It was refused and head office was alerted.", 403);
        }
        foreach (var e in events)
            if (!string.Equals(SyncCrypto.Sha256Hex(e.Payload), e.PayloadSha256, StringComparison.OrdinalIgnoreCase))
                throw new KiteException(ErrorCodes.SyncSignature, $"Event {e.EventId}'s payload does not match its hash.", 400);

        var result = await db.InTransactionAsync(AccessScope.System, ActorContext.System, async t =>
        {
            var cert = await BranchCertAsync(t, who.ServerId);
            if (!SyncCrypto.Verify(cert, SyncWire.Digest(batch.BatchId, batch.FromSeq, batch.ToSeq, events), Base64(batch.Signature)))
                throw new KiteException(ErrorCodes.SyncSignature, "The batch's signature does not match the server's certificate.", 400);
            await t.ExecuteAsync("SELECT pg_advisory_xact_lock(hashtextextended('kite:sync:in:' || @s, 0))", new { s = who.ServerId.ToString("D") });
            var acked = await SyncStore.CursorAsync(t, who.ServerId, "in");
            var (verdict, ack) = SyncRules.Judge(acked + 1, batch.FromSeq, batch.ToSeq, events.Select(e => e.OriginSeq).ToList());
            var direction = via == "file" ? "file_import" : "up_received";
            var ms = (long)(DateTime.UtcNow - started).TotalMilliseconds;
            if (verdict == SyncRules.BatchVerdict.Invalid)
                throw new KiteException(ErrorCodes.Validation, "The batch's sequence numbers do not run without a hole from its first to its last.", 400);
            // Numbers head office already holds must be the same events. Different ones mean the branch server was restored from an
            // older backup and is numbering again (7.7): nothing is taken, so nothing is lost or doubled, and the owner is told.
            var repeated = events.Where(e => e.OriginSeq <= acked).ToList();
            if (repeated.Count > 0)
            {
                var known = (await t.QueryAsync<(long Seq, Guid Id)>(
                    "SELECT origin_seq, event_id FROM sync.inbox WHERE origin_server_id = @s AND origin_seq = ANY(@seqs)",
                    new { s = who.ServerId, seqs = repeated.Select(e => e.OriginSeq).ToArray() })).ToDictionary(x => x.Seq, x => x.Id);
                if (repeated.FirstOrDefault(e => known.TryGetValue(e.OriginSeq, out var id) && id != e.EventId) is { } clash)
                {
                    var why = $"Event {clash.OriginSeq} from this server is already held here as a different event: the branch server was probably restored from an older backup.";
                    if (await t.ExecuteScalarAsync<long>("SELECT count(*) FROM sync.conflict WHERE kind = 'sequence' AND status = 'open' AND origin_server_id = @s", new { s = who.ServerId }) == 0)
                        await SyncStore.OpenConflictAsync(t, "sequence", who.BranchId, null, who.ServerId, "server", who.ServerId, null,
                            new { headOfficeHas = acked, clashAt = clash.OriginSeq, batch.BatchId, via }, "owner");
                    await SyncStore.LogAsync(t, batch.BatchId, who.ServerId, direction, batch.FromSeq, batch.ToSeq, events.Count, bytes, "refused", why, ms);
                    return new SyncBatchAck(acked, "behind", acked + 1, why);
                }
            }
            switch (verdict)
            {
                case SyncRules.BatchVerdict.Gap:
                    await SyncStore.LogAsync(t, batch.BatchId, who.ServerId, direction, batch.FromSeq, batch.ToSeq, events.Count, bytes, "gap", $"expected {acked + 1}", ms);
                    return new SyncBatchAck(acked, "gap", acked + 1, $"Head office expects event {acked + 1} next.");
                case SyncRules.BatchVerdict.Duplicate:
                    await SyncStore.SetCursorAsync(t, who.ServerId, "in", acked, batch.AppVersion, batch.DbSchema, batch.Protocol);
                    if (batch.CompleteBefore is { } cbd && acked >= batch.ToSeq) await SyncStore.CompleteUntilAsync(t, who.ServerId, cbd);
                    await SyncStore.LogAsync(t, batch.BatchId, who.ServerId, direction, batch.FromSeq, batch.ToSeq, events.Count, bytes, "duplicate", null, ms);
                    return new SyncBatchAck(acked, "duplicate");
            }
            await SyncStore.StoreAsync(t, events.Where(e => e.OriginSeq > acked), via, batch.BatchId, secrets);
            await SyncStore.SetCursorAsync(t, who.ServerId, "in", ack, batch.AppVersion, batch.DbSchema, batch.Protocol);
            if (batch.CompleteBefore is { } cb && ack >= batch.ToSeq) await SyncStore.CompleteUntilAsync(t, who.ServerId, cb);
            await SyncStore.LogAsync(t, batch.BatchId, who.ServerId, direction, batch.FromSeq, batch.ToSeq, events.Count, bytes, "ok", null, ms);
            return new SyncBatchAck(ack, "ok");
        }, ct);
        if (result.Result == "ok") signal.Poke();
        return result;
    }

    /// <summary>
    /// Head office's changes for one branch after a position (7.4): only events with rows for that branch, never rows that came
    /// from it, cut to <paramref name="limit"/> events; NextAfter says where to ask from next. Signed with the business CA.
    /// </summary>
    public async Task<SyncChangesDto> ChangesForAsync(Guid serverId, Guid branchId, long after, int limit, CancellationToken ct)
    {
        limit = Math.Clamp(limit, 1, SyncRules.BatchMaxEvents);
        var result = await db.InSnapshotAsync(async t =>
        {
            await SyncSecrets.LoadAsync(t);
            var latest = await t.ExecuteScalarAsync<long>("SELECT coalesce(max(origin_seq), 0) FROM sync.outbox");
            var rows = (await t.QueryAsync<SyncStore.OutboxRow>(SyncStore.OutboxSelect + """
                 WHERE origin_seq > @after AND event_type = 'sync.changes' AND relay_origin_server_id IS DISTINCT FROM @serverId
                   AND (target_branches IS NULL OR @branchId = ANY (target_branches))
                 ORDER BY origin_seq LIMIT @limit
                """, new { after, serverId, branchId, limit })).ToList();
            var events = new List<SyncEventDto>();
            long bytes = 0, examined = after;
            var full = false;
            foreach (var r in rows)
            {
                var doc = JsonNode.Parse(r.Payload) as JsonObject ?? [];
                var mine = SyncRules.RowsFor(doc["rows"] as JsonArray ?? [], branchId);
                examined = r.OriginSeq;
                if (mine.Count == 0) continue;
                var payload = SyncSecrets.ForSending(new JsonObject { ["rows"] = mine }.ToJsonString(), secrets);
                events.Add(r.ToDto(payload) with { TargetBranches = null });
                bytes += payload.Length;
                if (bytes > SyncRules.BatchMaxBytes) { full = true; break; }
            }
            // Fewer than asked and not cut by size: nothing more for this branch up to the latest event.
            var next = full || rows.Count == limit ? examined : Math.Max(after, latest);
            var upAcked = await SyncStore.CursorAsync(t, serverId, "in");
            return (events, next, latest, upAcked);
        }, ct);
        var batchId = Guid.NewGuid();
        var sig = Sign(SyncWire.Digest(batchId, after, result.next, result.events));
        return new SyncChangesDto(batchId, after, result.next, result.latest, result.upAcked, SyncRules.Protocol, result.events, sig);
    }

    /// <summary>A branch has stored head office's events up to <paramref name="seq"/>. Events every branch has stored count as acknowledged.</summary>
    public async Task AckAsync(Guid serverId, long seq, CancellationToken ct) =>
        await db.InTransactionAsync(AccessScope.System, ActorContext.System, async t =>
        {
            await SyncStore.SetCursorAsync(t, serverId, "out", seq);
            await MarkAckedAsync(t);
        }, ct);

    public static Task MarkAckedAsync(DbTx t) => t.ExecuteAsync("""
        UPDATE sync.outbox SET status = 'acked', acked_at = now()
         WHERE status = 'pending' AND origin_seq <= coalesce((
               SELECT min(coalesce(c.last_acked_seq, 0)) FROM core.server s
                 LEFT JOIN sync.peer_cursor c ON c.peer_server_id = s.id AND c.direction = 'out'
                WHERE s.role = 'branch' AND s.status = 'active' AND NOT s.is_self), (SELECT max(origin_seq) FROM sync.outbox))
        """);

    /// <summary>Head office's data as it is now, for one branch, and the outbox position it is taken at (7.7).</summary>
    public async Task<SyncSnapshotDto> SnapshotForAsync(Guid branchId, CancellationToken ct) =>
        await db.InSnapshotAsync(t => SyncSnapshot.BuildAsync(t, branchId, secrets), ct);

    public string Sign(byte[] digest)
    {
        using var key = pki.Authority.GetECDsaPrivateKey() ?? throw new CryptographicException("The authority's private key is not available.");
        return Convert.ToBase64String(SyncCrypto.Sign(key, digest));
    }

    public static byte[] Base64(string? s)
    {
        try { return string.IsNullOrEmpty(s) ? [] : Convert.FromBase64String(s); }
        catch (FormatException) { return []; }
    }
}

/// <summary>Pokes the apply worker after events are stored.</summary>
public sealed class SyncSignal
{
    private readonly SemaphoreSlim _sem = new(0);
    public void Poke() { if (_sem.CurrentCount == 0) _sem.Release(); }
    public Task<bool> WaitAsync(TimeSpan timeout, CancellationToken ct) => _sem.WaitAsync(timeout, ct);
}

// ------------------------------------------------------------------------------------------------ snapshots (7.7)
public static class SyncSnapshot
{
    private sealed class Rule
    {
        public string TableName { get; set; } = "";
        public string Target { get; set; } = "";
        public string[] LocalColumns { get; set; } = [];
        public string Flow { get; set; } = "";
    }

    /// <summary>Every head-office table's rows a branch keeps, without local columns, with secrets readable for the journey.</summary>
    public static async Task<SyncSnapshotDto> BuildAsync(DbTx t, Guid branchId, ISecretProtector secrets)
    {
        await SyncSecrets.LoadAsync(t);
        var seq = await t.ExecuteScalarAsync<long>("SELECT coalesce(max(origin_seq), 0) FROM sync.outbox");
        var rules = await t.QueryAsync<Rule>("""
            SELECT table_name AS TableName, target, local_columns AS LocalColumns, flow FROM sync.table_rule WHERE flow IN ('down','both') AND table_name <> 'crm.customer' ORDER BY ord
            """);
        var tables = new JsonObject();
        foreach (var r in rules)
        {
            var where = r.Target switch
            {
                "branch" => "x.branch_id IS NULL OR x.branch_id = @branchId",
                "setting" => "x.scope <> 'branch' OR x.scope_id = @branchId",
                // Sign-in details only for the users permitted at that branch (18.x).
                "user" => "x.id IN (SELECT user_id FROM iam.user_branch_role WHERE branch_id IS NULL OR branch_id = @branchId)",
                _ => "true",
            };
            var json = await t.ExecuteScalarAsync<string>(
                $"SELECT coalesce(jsonb_agg(to_jsonb(x) - @local), '[]')::text FROM {r.TableName} x WHERE {where}", new { branchId, local = r.LocalColumns });
            var rows = JsonNode.Parse(json) as JsonArray ?? [];
            var wrapped = new JsonObject { ["rows"] = new JsonArray(rows.Select(x => (JsonNode)new JsonObject { ["t"] = r.TableName, ["r"] = x!.DeepClone() }).ToArray()) };
            var text = SyncSecrets.ForSending(wrapped.ToJsonString(), secrets);
            tables[r.TableName] = new JsonArray(((JsonNode.Parse(text) as JsonObject)!["rows"] as JsonArray ?? []).Select(x => x!["r"]!.DeepClone()).ToArray());
        }
        return new SyncSnapshotDto(seq, tables);
    }

    /// <summary>
    /// Applies a snapshot on a branch server: every row as head office has it, rows head office no longer has removed where
    /// that is allowed, and the downstream position set to the snapshot's.
    /// </summary>
    public static async Task ImportAsync(DbTx t, SyncSnapshotDto snapshot, Guid mainServerId, Guid branchId, ISecretProtector secrets, bool removeMissing)
    {
        await SyncSecrets.LoadAsync(t);
        var rules = (await t.QueryAsync<(string Table, bool AllowDelete)>("SELECT table_name, allow_delete FROM sync.table_rule WHERE flow IN ('down','both') ORDER BY ord")).ToList();
        foreach (var (table, allowDelete) in rules)
        {
            if (snapshot.Tables[table] is not JsonArray rows) continue;
            var changes = new JsonObject { ["rows"] = new JsonArray(rows.Select(x => (JsonNode)new JsonObject { ["t"] = table, ["o"] = "i", ["r"] = x!.DeepClone() }).ToArray()) };
            var text = SyncSecrets.ForStoring(changes.ToJsonString(), secrets);
            var stored = (JsonNode.Parse(text) as JsonObject)!["rows"]!.ToJsonString();
            await t.ExecuteAsync("SELECT sync.apply_changes(@rows::jsonb, @main, NULL, true)", new { rows = stored, main = mainServerId });
            if (removeMissing && allowDelete)
                await t.ExecuteAsync("SELECT sync.remove_missing(@table, @keys::jsonb, @branchId)", new { table, keys = rows.ToJsonString(), branchId });
        }
        await SyncStore.ResetCursorAsync(t, mainServerId, "in", snapshot.Seq);
        await t.ExecuteAsync("""
            UPDATE sync.peer_cursor SET last_applied_seq = greatest(last_applied_seq, @seq), gate_seq = NULL, gate_schema = NULL WHERE peer_server_id = @main AND direction = 'in'
            """, new { seq = snapshot.Seq, main = mainServerId });
        // Head office's events up to the snapshot are in it already.
        await t.ExecuteAsync("UPDATE sync.inbox SET status = 'skipped' WHERE origin_server_id = @main AND origin_seq <= @seq AND status IN ('received','failed')",
            new { main = mainServerId, seq = snapshot.Seq });
    }
}
