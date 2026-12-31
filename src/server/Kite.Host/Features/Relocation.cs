using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kite.Host.Infrastructure;
using Kite.Identity;
using Kite.Persistence;
using Kite.Platform;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

namespace Kite.Host.Features;

// ------------------------------------------------------------------------------------------------ wire formats
public sealed record RekeyRequest(string CsrPem, string MachineName, string AppVersion);
public sealed record RekeyResponse(string CertPem);
public sealed record HeadOfficeAddressRequest(string MainUrl);

/// <summary>What a restore did, for the setup screen.</summary>
public sealed record RestoreResult(string Role, string? BusinessName, string? ServerName, string? BranchCode, DateTimeOffset BackupMadeAt, string FromMachine,
    string FromVersion, int KeysRestored, string LicenceState, DateOnly? LicensedUntil, string OldPc, bool? HeadOfficeReached, long? EventsRecovered,
    List<string> Notes);

/// <summary>This server's move record (ops.relocation).</summary>
public sealed class RelocationRow
{
    public DateTime? RestoredAt { get; set; }
    public DateTime? BackupMadeAt { get; set; }
    public string? FromMachine { get; set; }
    public string? FromAppVersion { get; set; }
    public string? NextdabNewKey { get; set; }
    public DateTime? NextdabMovedAt { get; set; }
    public bool RekeyPending { get; set; }
    public DateTime? RekeyedAt { get; set; }
    public long? RecoveredEvents { get; set; }
    public DateTime? RecoveredAt { get; set; }
    public string? FinishError { get; set; }
    public long? SeqJumpAfter { get; set; }
    public long? SeqJumpNext { get; set; }
    public DateTime? RetiredAt { get; set; }
    public string? RetiredReason { get; set; }
    public string? RetiredNote { get; set; }
}

/// <summary>
/// Moving KITE to a new PC (0.13.1, blueprint 19.5). The new PC restores a backup from its first screen and has everything
/// the old one had, the licence included. The old PC then stops working: a head office or single shop when Nextdab refuses
/// its device key (the new PC changed it at its first check-in), a branch server when head office refuses its certificate
/// (the new PC asked for a new one and head office revoked the old one as moved). A branch server restored from a backup that
/// is older than what head office holds from it takes those events back first, so nothing it sent is lost or numbered twice.
/// </summary>
public sealed class RelocationService(KiteDb db, ServerContext server, KeyStore keys, ISecretProtector secrets, IClock clock,
    IServiceProvider services, ILogger<RelocationService> log)
{
    /// <summary>How far a restored head office's event numbers jump: far above anything the old PC could have given out.</summary>
    public const long HeadOfficeJump = 1_000_000_000;
    private const string ClientKeyFile = "branch-client.key", NextClientKeyFile = "branch-client-next.key", ClientPurpose = "branch-client";
    private readonly SemaphoreSlim _finish = new(1, 1);

    public const string RowSelect = """
        SELECT restored_at AS RestoredAt, backup_made_at AS BackupMadeAt, from_machine AS FromMachine, from_app_version AS FromAppVersion,
               nextdab_new_key AS NextdabNewKey, nextdab_moved_at AS NextdabMovedAt, rekey_pending AS RekeyPending, rekeyed_at AS RekeyedAt,
               recovered_events AS RecoveredEvents, recovered_at AS RecoveredAt, finish_error AS FinishError, seq_jump_after AS SeqJumpAfter,
               seq_jump_next AS SeqJumpNext, retired_at AS RetiredAt, retired_reason AS RetiredReason, retired_note AS RetiredNote
          FROM ops.relocation
        """;

    public async Task<RelocationRow?> LoadAsync(CancellationToken ct) =>
        server.ServerId is null ? null : await db.InTransactionAsync(AccessScope.System, ActorContext.System,
            t => t.QuerySingleOrDefaultAsync<RelocationRow>(RowSelect + " WHERE server_id = @s", new { s = server.ServerId }), ct);

    // ------------------------------------------------------------------------------------------ the old PC stops
    /// <summary>KITE was moved to another PC: this one stops (it can only show where it went). Nobody stays signed in.</summary>
    public async Task RetireAsync(string reason, string note, CancellationToken ct)
    {
        if (server.IsRetired || server.ServerId is null) return;
        var now = clock.UtcNow;
        await db.InTransactionAsync(AccessScope.System, ActorContext.System, async t =>
        {
            await t.ExecuteAsync("""
                INSERT INTO ops.relocation (server_id, retired_at, retired_reason, retired_note) VALUES (@s, @now, @reason, @note)
                ON CONFLICT (server_id) DO UPDATE SET retired_at = @now, retired_reason = @reason, retired_note = @note, updated_at = now()
                """, new { s = server.ServerId, now, reason, note = note.Length > 500 ? note[..500] : note });
            await t.ExecuteAsync("UPDATE iam.session SET revoked_at = now(), revoked_reason = 'server_moved' WHERE revoked_at IS NULL");
            await t.AuditAsync(new AuditEntry("server.moved_away", "server", server.ServerId, After: Json.Obj(new { reason, note, machine = Environment.MachineName })));
        }, ct);
        server.MarkRetired(now, reason);
        services.GetRequiredService<WebAddressService>().Wake();
        log.LogWarning("KITE was moved to another PC ({Reason}): this PC stops working. {Note}", reason, note);
    }

    // ------------------------------------------------------------------------------------------ head office: Nextdab
    /// <summary>The device key Nextdab is to switch to, while a restored head office has not been confirmed by Nextdab yet.</summary>
    public async Task<(string? NewKey, string? FromMachine)> NextdabMoveAsync(CancellationToken ct)
    {
        var row = await LoadAsync(ct);
        return row?.NextdabNewKey is { } k && row.RetiredAt is null ? (k, row.FromMachine) : (null, null);
    }

    /// <summary>Nextdab now knows this PC by its new key (and refuses the old one): the old PC stops at its next check-in.</summary>
    public async Task NextdabConfirmedAsync(CancellationToken ct)
    {
        await db.InTransactionAsync(AccessScope.System, ActorContext.System, async t =>
        {
            var key = await t.ExecuteScalarAsync<string?>("SELECT nextdab_new_key FROM ops.relocation WHERE server_id = @s FOR UPDATE", new { s = server.ServerId });
            if (key is null) return;
            await t.ExecuteAsync("UPDATE lic.control_state SET checkin_key = @key, updated_at = now()", new { key });
            await t.ExecuteAsync("UPDATE ops.relocation SET nextdab_new_key = NULL, nextdab_moved_at = now(), updated_at = now() WHERE server_id = @s", new { s = server.ServerId });
            await t.AuditAsync(new AuditEntry("server.moved_at_nextdab", "server", server.ServerId, After: Json.Obj(new { machine = Environment.MachineName })));
        }, ct);
        log.LogInformation("Nextdab confirmed the move to this PC; the old PC is refused from its next check-in.");
    }

    // ------------------------------------------------------------------------------------------ branch server: finish the move
    /// <summary>
    /// A restored branch server's first contact with head office: a new certificate (head office revokes the old PC's), then its
    /// own events head office holds and the backup did not. Until this has worked the branch server does not trade. Returns true
    /// when the move is finished (or there was nothing to finish).
    /// </summary>
    public async Task<bool> TryFinishBranchMoveAsync(CancellationToken ct)
    {
        if (!server.MoveUnfinished || server.IsRetired || server.Role != "branch") return true;
        await _finish.WaitAsync(ct);
        try
        {
            if (!server.MoveUnfinished || server.IsRetired) return true;
            var link = services.GetRequiredService<BranchLinkService>();
            var main = await link.MainServerIdAsync(ct) ?? throw new InvalidOperationException("This server has not joined head office.");
            var row = await LoadAsync(ct);
            if (row?.RekeyedAt is null) await RekeyAsync(link, ct);
            else PromoteNextKey();
            var recovered = await RecoverOwnEventsAsync(link, main, ct);
            await db.InTransactionAsync(AccessScope.System, ActorContext.System, async t =>
            {
                await t.ExecuteAsync("""
                    UPDATE ops.relocation SET rekey_pending = false, finish_error = NULL, recovered_at = now(),
                           recovered_events = coalesce(recovered_events, 0) + @recovered, updated_at = now() WHERE server_id = @s
                    """, new { s = server.ServerId, recovered });
                await t.AuditAsync(new AuditEntry("server.move_finished", "server", server.ServerId, After: Json.Obj(new { recovered })));
            }, ct);
            server.MarkMoveUnfinished(false);
            log.LogInformation("The move to this PC is finished: new certificate from head office, {Count} of this server's events taken back.", recovered);
            return true;
        }
        catch (KiteException e) when (e.Code == ErrorCodes.BranchServerMoved)
        {
            // Another PC restored the same backup and reached head office first: that one is the branch server now.
            await RetireAsync("head_office", e.Message, CancellationToken.None);
            return false;
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            log.LogWarning("Finishing the move to this PC failed (tried again soon): {Error}", e.Message);
            await db.InTransactionAsync(AccessScope.System, ActorContext.System, t => t.ExecuteAsync(
                "UPDATE ops.relocation SET finish_error = @error, updated_at = now() WHERE server_id = @s",
                new { s = server.ServerId, error = e.Message.Length > 500 ? e.Message[..500] : e.Message }), CancellationToken.None);
            return false;
        }
        finally { _finish.Release(); }
    }

    private async Task RekeyAsync(BranchLinkService link, CancellationToken ct)
    {
        // The new key is kept before head office is asked, so a lost answer is asked again with the same key (head office then
        // answers with the certificate it already issued for it).
        var name = await db.InTransactionAsync(AccessScope.System, ActorContext.System, t => t.ExecuteScalarAsync<string>("SELECT name FROM core.server WHERE is_self"), ct);
        var key = keys.TryLoad(NextClientKeyFile, ClientPurpose);
        string csr;
        if (key is null) { (csr, key) = BusinessCa.CreateBranchRequest(name); keys.Save(NextClientKeyFile, ClientPurpose, key); }
        else csr = BusinessCa.CreateBranchRequest(name, key);
        var c = await link.MainClientAsync(TimeSpan.FromSeconds(60), ct) ?? throw new InvalidOperationException("Not registered with head office.");
        RekeyResponse answer;
        using (var http = c.Http)
        {
            HttpResponseMessage res;
            try { res = await http.PostAsJsonAsync(c.SyncUrl + "/sync/v1/rekey", new RekeyRequest(csr, Environment.MachineName, AppInfo.Version), ct); }
            catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
            { throw new KiteException(ErrorCodes.HeadOfficeUnreachable, $"Head office did not answer at {c.SyncUrl}: {e.Message}", 502); }
            if (!res.IsSuccessStatusCode)
            {
                var p = await ProblemAsync(res, ct);
                var code = p?["code"]?.GetValue<string>();
                var detail = p?["detail"]?.GetValue<string>() ?? $"Head office refused the new certificate (HTTP {(int)res.StatusCode}).";
                if (code is ErrorCodes.BranchServerMoved or ErrorCodes.ServerRevoked) throw new KiteException(ErrorCodes.BranchServerMoved, detail, 403);
                throw new KiteException(code ?? ErrorCodes.HeadOfficeUnreachable, detail, 502);
            }
            answer = await res.Content.ReadFromJsonAsync<RekeyResponse>(ct) ?? throw new KiteException(ErrorCodes.HeadOfficeUnreachable, "Empty answer from head office.", 502);
        }
        var caPem = await db.InTransactionAsync(AccessScope.System, ActorContext.System, t => t.ExecuteScalarAsync<string>("SELECT cert_pem FROM pki.authority WHERE status = 'active'"), ct);
        var cert = BusinessCa.WithPrivateKey(BusinessCa.FromPem(answer.CertPem), key);
        if (!BusinessCa.Chains(cert, BusinessCa.FromPem(caPem), clock.UtcNow, BusinessCa.ClientAuthOid, out var why)
            || cert.GetNameInfo(X509NameType.SimpleName, false) != "kite-server:" + server.ServerId!.Value.ToString("D"))
            throw new KiteException(ErrorCodes.CertificateRejected, "Head office returned a certificate that is not this server's: " + why, 502);
        await db.InTransactionAsync(AccessScope.System, ActorContext.System, async t =>
        {
            if (await t.ExecuteScalarAsync<long>("SELECT count(*) FROM pki.certificate WHERE serial = @s", new { s = BusinessCa.SerialHex(cert) }) == 0)
                await PkiService.InsertCertAsync(t, cert, "branch_server", server.ServerId, server.BranchId, null);
            await t.ExecuteAsync("""
                UPDATE pki.certificate SET revoked_at = now(), revoked_reason = 'moved'
                 WHERE server_id = @s AND kind = 'branch_server' AND serial <> @serial AND revoked_at IS NULL
                """, new { s = server.ServerId, serial = BusinessCa.SerialHex(cert) });
            await t.ExecuteAsync("UPDATE ops.relocation SET rekeyed_at = now(), updated_at = now() WHERE server_id = @s", new { s = server.ServerId });
            await t.AuditAsync(new AuditEntry("server.rekeyed", "server", server.ServerId,
                After: Json.Obj(new { certificate = BusinessCa.SerialHex(cert), machine = Environment.MachineName })));
        }, ct);
        PromoteNextKey();
    }

    /// <summary>The new certificate is on record: its key becomes the branch server's key.</summary>
    private void PromoteNextKey()
    {
        if (keys.TryLoad(NextClientKeyFile, ClientPurpose) is not { } key) return;
        keys.Save(ClientKeyFile, ClientPurpose, key);
        File.Delete(keys.PathOf(NextClientKeyFile));
    }

    private async Task<long> RecoverOwnEventsAsync(BranchLinkService link, Guid main, CancellationToken ct)
    {
        long recovered = 0;
        var self = server.ServerId!.Value;
        var caPem = await db.InTransactionAsync(AccessScope.System, ActorContext.System, t => t.ExecuteScalarAsync<string>("SELECT cert_pem FROM pki.authority WHERE status = 'active'"), ct);
        var ca = BusinessCa.FromPem(caPem);
        for (var page = 0; page < 100_000; page++)
        {
            var after = await db.InTransactionAsync(AccessScope.System, ActorContext.System,
                t => t.ExecuteScalarAsync<long>("SELECT coalesce(max(origin_seq), 0) FROM sync.outbox WHERE origin_server_id = @self", new { self }), ct);
            var c = await link.MainClientAsync(TimeSpan.FromSeconds(120), ct) ?? throw new InvalidOperationException("Not registered with head office.");
            SyncChangesDto own;
            using (var http = c.Http)
            {
                var res = await http.GetAsync($"{c.SyncUrl}/sync/v1/own?after={after}&limit=500", ct);
                if (!res.IsSuccessStatusCode)
                {
                    var p = await ProblemAsync(res, ct);
                    throw new KiteException(p?["code"]?.GetValue<string>() ?? ErrorCodes.HeadOfficeUnreachable,
                        p?["detail"]?.GetValue<string>() ?? $"Head office answered {(int)res.StatusCode} when asked for this server's events.", 502);
                }
                own = await res.Content.ReadFromJsonAsync<SyncChangesDto>(SyncWire.Json, ct) ?? throw new HttpRequestException("empty answer");
            }
            if (!SyncCrypto.Verify(ca, SyncWire.Digest(own.BatchId, own.After, own.NextAfter, own.Events), SyncHub.Base64(own.Signature)))
                throw new KiteException(ErrorCodes.SyncSignature, "Head office's answer is not signed by the business's authority.", 400);
            if (own.After != after) throw new KiteException(ErrorCodes.SyncSequenceGap, $"Head office answered from event {own.After}, not {after}.", 409);
            var expected = after + 1;
            foreach (var e in own.Events)
            {
                if (e.OriginServerId != self) throw new KiteException(ErrorCodes.SyncOriginMismatch, "Head office sent an event that is not this server's own.", 400);
                if (e.OriginSeq != expected++) throw new KiteException(ErrorCodes.SyncSequenceGap, $"Head office's copy of this server's events has a hole before event {e.OriginSeq}.", 409);
                if (!string.Equals(SyncCrypto.Sha256Hex(e.Payload), e.PayloadSha256, StringComparison.OrdinalIgnoreCase))
                    throw new KiteException(ErrorCodes.SyncSignature, $"Event {e.EventId}'s payload does not match its hash.", 400);
            }
            if (own.Events.Count == 0) break;
            var numbers = new HashSet<string>(StringComparer.Ordinal);
            foreach (var e in own.Events) CollectNumbers(JsonNode.Parse(e.Payload), numbers);
            await db.InTransactionAsync(AccessScope.System, ActorContext.System, async t =>
            {
                // Applied as received (from the inbox, by the apply worker below) and kept in the outbox, acknowledged, under their numbers.
                await SyncStore.StoreAsync(t, own.Events, "replay", own.BatchId, secrets);
                foreach (var e in own.Events)
                    await t.ExecuteAsync("""
                        SELECT sync.adopt_own_event(@EventId, @OriginSeq, @EventType, @SchemaVersion, @AggregateType, @AggregateId, @AggregateVersion, @BusinessId,
                                                    @OriginBranchId, @OriginServerId, @OriginDeviceId, @ActorUserId, @OccurredAt, @payload::jsonb, @TargetBranches)
                        """, new
                    {
                        e.EventId, e.OriginSeq, e.EventType, e.SchemaVersion, e.AggregateType, e.AggregateId, e.AggregateVersion, e.BusinessId, e.OriginBranchId,
                        e.OriginServerId, e.OriginDeviceId, e.ActorUserId, OccurredAt = e.OccurredAt.UtcDateTime, payload = SyncSecrets.ForStoring(e.Payload, secrets),
                        e.TargetBranches,
                    });
                await SyncStore.SetCursorAsync(t, main, "out", own.Events[^1].OriginSeq);
                if (numbers.Count > 0) await t.ExecuteAsync("SELECT core.number_series_catch_up(@values)", new { values = numbers.ToArray() });
                await SyncStore.LogAsync(t, own.BatchId, main, "down_received", own.After, own.NextAfter, own.Events.Count,
                    own.Events.Sum(x => (long)x.Payload.Length), "ok", "this server's own events, taken back after a restore", 0);
            }, ct);
            recovered += own.Events.Count;
            if (own.NextAfter >= own.LatestSeq) break;
        }
        if (recovered > 0) await services.GetRequiredService<SyncApplier>().ApplyAllAsync(ct);
        return recovered;
    }

    /// <summary>Strings that may be document numbers (a prefix ending in '-' and digits), to move the number series past them.</summary>
    public static void CollectNumbers(JsonNode? node, HashSet<string> into)
    {
        switch (node)
        {
            case JsonObject o: foreach (var (_, v) in o) CollectNumbers(v, into); break;
            case JsonArray a: foreach (var v in a) CollectNumbers(v, into); break;
            case JsonValue v when v.TryGetValue<string>(out var s) && s.Length is >= 3 and <= 80 && char.IsAsciiDigit(s[^1]) && s.Contains('-', StringComparison.Ordinal):
                into.Add(s);
                break;
        }
    }

    private static async Task<JsonObject?> ProblemAsync(HttpResponseMessage res, CancellationToken ct)
    {
        try { return JsonNode.Parse(await res.Content.ReadAsStringAsync(ct)) as JsonObject; }
        catch (JsonException) { return null; }
    }

    // ------------------------------------------------------------------------------------------ head office: a branch server moved
    /// <summary>
    /// Head office: a branch server restored on a new PC asks with its old certificate for a new one. The new certificate is
    /// issued for the same server and the old one revoked as moved, so the old PC is refused (and stops) at its next contact.
    /// Asking again with the same key gets the same certificate; any other request with a moved certificate is refused.
    /// </summary>
    public async Task<RekeyResponse> RekeyBranchAsync(X509Certificate2? presented, RekeyRequest req, string? ip, CancellationToken ct)
    {
        var pki = services.GetRequiredService<PkiService>();
        if (!server.IsHeadOffice) throw new KiteException(ErrorCodes.NotHeadOffice, "Branch servers ask head office for certificates.", 409);
        if (presented is null) throw new KiteException(ErrorCodes.CertificateRejected, "A branch server certificate is required.", 401);
        if (!BusinessCa.Chains(presented, pki.Authority, clock.UtcNow, BusinessCa.ClientAuthOid, out var why))
            throw new KiteException(ErrorCodes.CertificateRejected, "The certificate is not accepted: " + why, 401);
        var row = await db.InTransactionAsync(AccessScope.System, ActorContext.System,
            t => t.QuerySingleOrDefaultAsync<(Guid ServerId, Guid BranchId, string Serial, DateTime? RevokedAt, string? RevokedReason, string ServerStatus, string BranchStatus)>("""
                SELECT c.server_id, c.branch_id, c.serial, c.revoked_at, c.revoked_reason, s.status, b.status
                  FROM pki.certificate c JOIN core.server s ON s.id = c.server_id JOIN core.branch b ON b.id = c.branch_id
                 WHERE c.fingerprint_sha256 = @fp AND c.kind = 'branch_server'
                """, new { fp = BusinessCa.Fingerprint(presented) }), ct);
        if (row.ServerId == Guid.Empty) throw new KiteException(ErrorCodes.CertificateRejected, "This certificate is not on record at head office.", 401);
        if (row.ServerStatus != "active" || row.BranchStatus != "active" || (row.RevokedAt is not null && row.RevokedReason != "moved"))
            throw new KiteException(ErrorCodes.ServerRevoked, "This branch server's certificate was revoked by head office.", 403);
        if (row.RevokedAt is not null)
        {
            // Moved already: the same PC asking again (same key) gets its certificate; another PC with the same backup is refused.
            var current = await db.InTransactionAsync(AccessScope.System, ActorContext.System, t => t.ExecuteScalarAsync<string?>("""
                SELECT cert_pem FROM pki.certificate WHERE server_id = @s AND kind = 'branch_server' AND revoked_at IS NULL ORDER BY issued_at DESC LIMIT 1
                """, new { s = row.ServerId }), ct);
            if (current is not null && BusinessCa.SameKey(BusinessCa.FromPem(current), req.CsrPem ?? "")) return new RekeyResponse(current);
            throw new KiteException(ErrorCodes.BranchServerMoved,
                "This branch server was already moved to another PC (restored from a backup there). This PC no longer works for the branch.", 403);
        }
        X509Certificate2 issued;
        try { issued = BusinessCa.SignBranchRequest(pki.Authority, req.CsrPem ?? "", server.BusinessId!.Value, row.BranchId, row.ServerId, clock.UtcNow); }
        catch (CryptographicException e) { throw new KiteException(ErrorCodes.CertificateRejected, e.Message, 400, "csrPem"); }
        var machine = (req.MachineName ?? "").Trim();
        machine = machine.Length > 80 ? machine[..80] : machine;
        await db.InTransactionAsync(AccessScope.System, new ActorContext(null, null, null, ip), async t =>
        {
            await t.ExecuteAsync("SELECT 1 FROM core.server WHERE id = @s FOR UPDATE", new { s = row.ServerId });
            if (await t.ExecuteScalarAsync<DateTime?>("SELECT revoked_at FROM pki.certificate WHERE serial = @serial", new { serial = row.Serial }) is not null)
                throw new KiteException(ErrorCodes.BranchServerMoved, "This branch server was moved to another PC a moment ago.", 403);
            await PkiService.InsertCertAsync(t, issued, "branch_server", row.ServerId, row.BranchId, null);
            await t.ExecuteAsync("""
                UPDATE pki.certificate SET revoked_at = now(), revoked_reason = 'moved'
                 WHERE server_id = @s AND kind = 'branch_server' AND revoked_at IS NULL AND serial <> @serial
                """, new { s = row.ServerId, serial = BusinessCa.SerialHex(issued) });
            await t.ExecuteAsync("UPDATE core.server SET cert_fingerprint = @fp, last_ip = @ip, app_version = @app WHERE id = @s",
                new { s = row.ServerId, fp = BusinessCa.Fingerprint(issued), ip, app = req.AppVersion });
            await t.AuditAsync(new AuditEntry("server.moved", "server", row.ServerId,
                Before: Json.Obj(new { certificate = row.Serial }), After: Json.Obj(new { certificate = BusinessCa.SerialHex(issued), machine, ip })));
            await pki.PublishCrlAsync(t);
        }, ct);
        log.LogInformation("Branch server {Server} moved to another PC ({Machine}); its old certificate {Serial} is revoked", row.ServerId, machine, row.Serial);
        return new RekeyResponse(issued.ExportCertificatePem());
    }

    /// <summary>Head office: a branch server's own events it holds after a position (for a branch server restored from a backup). Signed.</summary>
    public async Task<SyncChangesDto> OwnEventsForAsync(PkiService.BranchIdentity who, long after, int limit, CancellationToken ct)
    {
        limit = Math.Clamp(limit, 1, SyncRules.BatchMaxEvents);
        var hub = services.GetRequiredService<SyncHub>();
        var (events, latest, upAcked) = await db.InTransactionAsync(AccessScope.System, ActorContext.System, async t =>
        {
            var rows = (await t.QueryAsync<SyncStore.OutboxRow>("""
                SELECT event_id AS EventId, event_type AS EventType, schema_version AS SchemaVersion, aggregate_type AS AggregateType, aggregate_id AS AggregateId,
                       aggregate_version AS AggregateVersion, business_id AS BusinessId, origin_branch_id AS OriginBranchId, origin_server_id AS OriginServerId,
                       origin_device_id AS OriginDeviceId, actor_user_id AS ActorUserId, origin_seq AS OriginSeq, occurred_at AS OccurredAt, recorded_at AS RecordedAt,
                       payload::text AS Payload, encode(payload_sha256, 'hex') AS PayloadSha256, target_branches AS TargetBranches,
                       relay_origin_server_id AS RelayOriginServerId, length(payload::text) AS Size
                  FROM sync.inbox WHERE origin_server_id = @s AND origin_seq > @after ORDER BY origin_seq LIMIT @limit
                """, new { s = who.ServerId, after, limit })).ToList();
            await SyncSecrets.LoadAsync(t);
            var list = rows.Select(r => { var p = SyncSecrets.ForSending(r.Payload, secrets); return r.ToDto(p); }).ToList();
            var max = await t.ExecuteScalarAsync<long>("SELECT coalesce(max(origin_seq), 0) FROM sync.inbox WHERE origin_server_id = @s", new { s = who.ServerId });
            return (list, max, await SyncStore.CursorAsync(t, who.ServerId, "in"));
        }, ct);
        var batchId = Guid.NewGuid();
        var next = events.Count > 0 ? events[^1].OriginSeq : Math.Max(after, latest);
        var sig = hub.Sign(SyncWire.Digest(batchId, after, next, events));
        return new SyncChangesDto(batchId, after, next, latest, upAcked, SyncRules.Protocol, events, sig);
    }

    // ------------------------------------------------------------------------------------------ branch server: head office moved
    /// <summary>
    /// A branch server: head office is now at another address (it moved to a new PC). The address must answer with this
    /// business's own authority and the same main server, so nothing else can be put in its place.
    /// </summary>
    public async Task<string> ChangeHeadOfficeAddressAsync(string mainUrl, ActorContext actor, CancellationToken ct)
    {
        if (server.Role != "branch") throw new KiteException(ErrorCodes.NotHeadOffice, "The head office address is changed on a branch server.", 409);
        var link = services.GetRequiredService<BranchLinkService>();
        var info = await link.InspectAsync(mainUrl, ct);
        var known = await db.InTransactionAsync(AccessScope.System, ActorContext.System, t => t.QuerySingleOrDefaultAsync<(string? Fingerprint, Guid MainId, string? Url)>("""
            SELECT (SELECT fingerprint_sha256 FROM pki.authority WHERE status = 'active'),
                   (SELECT id FROM core.server WHERE role IN ('combined','main') AND NOT is_self LIMIT 1),
                   (SELECT sync_url FROM core.server WHERE is_self)
            """), ct);
        if (!string.Equals(info.Fingerprint, known.Fingerprint, StringComparison.OrdinalIgnoreCase) || info.MainServerId != known.MainId)
            throw new KiteException(ErrorCodes.FingerprintMismatch, "That address is not this business's head office (its certificate authority or main server is different).", 409, "mainUrl");
        var url = new Uri(mainUrl.Contains("://", StringComparison.Ordinal) ? mainUrl.Trim() : "https://" + mainUrl.Trim()).GetLeftPart(UriPartial.Authority);
        await db.InTransactionAsync(AccessScope.System, actor, async t =>
        {
            await t.ExecuteAsync("UPDATE core.server SET sync_url = @url WHERE is_self", new { url });
            await t.AuditAsync(new AuditEntry("server.head_office_address_changed", "server", server.ServerId,
                Before: Json.Obj(new { url = known.Url }), After: Json.Obj(new { url })));
        }, ct);
        return url;
    }
}

/// <summary>
/// Restores a backup on a new, not yet set up PC (0.13.1): the database replaced by the backup's, the server's keys put back
/// (protected for this PC), the server's identity and licence loaded, and the move marked so the old PC is stopped. When any
/// step fails, this PC is put back as it was: a new, empty KITE.
/// </summary>
public sealed class RestoreService(NpgsqlDataSource dataSource, KiteDb db, ServerContext server, KeyStore keys, ReloadableSecretProtector secrets,
    KiteOptions opts, IConfiguration config, IClock clock, IServiceProvider services, ILogger<RestoreService> log)
{
    private readonly SemaphoreSlim _one = new(1, 1);

    public async Task<RestoreResult> RestoreAsync(Stream upload, string? recoveryKey, string? ip, CancellationToken ct)
    {
        if (server.IsConfigured)
            throw new KiteException(ErrorCodes.SetupAlreadyDone, "This server is already set up. A backup is restored on a new PC, from its first screen.", 409);
        if (!await _one.WaitAsync(0, ct)) throw new KiteException(ErrorCodes.Restoring, "A backup is already being restored on this PC.", 409);
        var work = Path.Combine(keys.DataDir, "restore-work");
        try
        {
            var migratorCs = config.GetConnectionString("Migrator");
            if (string.IsNullOrWhiteSpace(migratorCs))
                throw new KiteException(ErrorCodes.RestoreRefused, "This PC has no ConnectionStrings:Migrator (the kite_migrator login), which a restore needs.", 409);
            byte[] key;
            try { key = BackupCrypto.ParseRecoveryKey(recoveryKey ?? ""); }
            catch (CryptographicException e) { throw new KiteException(ErrorCodes.RecoveryKeyWrong, e.Message, 400, "recoveryKey"); }
            if (Directory.Exists(work)) Directory.Delete(work, true);
            Directory.CreateDirectory(work);
            var file = Path.Combine(work, "backup.kbak");
            await using (var f = File.Create(file)) await upload.CopyToAsync(f, ct);
            string sha;
            await using (var f = File.OpenRead(file))
            {
                if (f.Length == 0) throw new KiteException(ErrorCodes.RestoreRefused, "Choose the backup file (.kbak) to restore.", 400, "file");
                sha = Convert.ToHexStringLower(await SHA256.HashDataAsync(f, ct));
            }
            OpenedBackup opened;
            try
            {
                await using var input = File.OpenRead(file);
                opened = await BackupBundle.OpenEncryptedAsync(input, key, Path.Combine(work, "open"), ct);
            }
            catch (CryptographicException e) when (e.Message.Contains("different backup key", StringComparison.Ordinal))
            { throw new KiteException(ErrorCodes.RecoveryKeyWrong, "This recovery key does not open this backup. Use the recovery key printed for the installation that made it.", 400, "recoveryKey"); }
            catch (CryptographicException e)
            { throw new KiteException(ErrorCodes.RestoreRefused, "This file is not a KITE backup, or it is damaged: " + e.Message, 400, "file"); }
            var m = Check(opened);
            return await RunAsync(migratorCs, opened, m, sha, ip, work, ct);
        }
        finally
        {
            try { if (Directory.Exists(work)) Directory.Delete(work, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            _one.Release();
        }
    }

    /// <summary>What can be restored here: a daily backup of format 2, from this KITE version or an older one, with its keys.</summary>
    public static BackupManifest Check(OpenedBackup opened)
    {
        if (opened.Kind != "logical")
            throw new KiteException(ErrorCodes.RestoreRefused, "This is a base backup (the \"base\" folder), which is for a support restore to a point in time. Choose a daily backup from the \"logical\" folder.", 400, "file");
        if (opened.Format < 2 || opened.Manifest is null)
            throw new KiteException(ErrorCodes.RestoreRefused, "This backup was made by KITE 0.13.0 or earlier, which did not keep the server's keys, so it cannot move the server to this PC. On the old PC, update KITE and make a new backup; if the old PC is lost, contact Nextdab.", 400, "file");
        var m = opened.Manifest;
        var latest = Migrator.LoadScripts().Count;
        if (m.SchemaVersion > latest)
            throw new KiteException(ErrorCodes.RestoreRefused, $"This backup was made by KITE {m.AppVersion}, which is newer than the KITE on this PC ({AppInfo.Version}). Install KITE {m.AppVersion} or later here first.", 400, "file");
        var have = opened.Keys.Select(k => k.File).ToHashSet(StringComparer.Ordinal);
        var need = new List<string> { "secrets.key", "backup.key" };
        if (m.Role is "main" or "combined") need.Add("business-ca.key");
        if (m.Role == "branch") need.Add("branch-client.key");
        if (need.FirstOrDefault(n => !have.Contains(n)) is { } missing)
            throw new KiteException(ErrorCodes.RestoreRefused, $"The backup does not hold the server's key {missing}; it cannot move the server. Make a new backup on the old PC.", 400, "file");
        if (opened.DatabaseFile is null) throw new KiteException(ErrorCodes.RestoreRefused, "The backup has no database.", 400, "file");
        return m;
    }

    private async Task<RestoreResult> RunAsync(string migratorCs, OpenedBackup opened, BackupManifest m, string sha, string? ip, string work, CancellationToken ct)
    {
        IReadOnlyList<string> added = [];
        server.Restoring = true;
        var started = clock.UtcNow;
        log.LogWarning("Restoring a backup of {Business} ({Role}) made {At:u} on {Machine} by KITE {Version}", m.BusinessName, m.Role, m.CreatedAt, m.MachineName, m.AppVersion);
        try
        {
            await ReplaceDatabaseAsync(migratorCs, opened.DatabaseFile!, work, ct);
            added = keys.ImportAll(opened.Keys);
            secrets.Reload(keys.LoadOrCreate("secrets.key", "secrets"));
            NpgsqlConnection.ClearAllPools();
            await server.LoadAsync(dataSource, ct);
            if (!server.IsConfigured || server.ServerId != m.ServerId)
                throw new InvalidOperationException("The restored database does not hold the server the backup was made on.");
            var headOffice = server.IsHeadOffice;
            await db.InTransactionAsync(AccessScope.System, new ActorContext(null, null, null, ip), async t =>
            {
                long? jumpAfter = null, jumpNext = null;
                if (headOffice && await t.ExecuteScalarAsync<long>("SELECT count(*) FROM core.server WHERE role = 'branch' AND status = 'active'") > 0)
                {
                    jumpNext = await t.ExecuteScalarAsync<long>("SELECT sync.jump_numbering(@by, @reason)",
                        new { by = RelocationService.HeadOfficeJump, reason = $"restored from a backup made {m.CreatedAt:u} on {m.MachineName}" });
                    jumpAfter = jumpNext - RelocationService.HeadOfficeJump;
                }
                await t.ExecuteAsync("""
                    INSERT INTO ops.relocation (server_id, restored_at, backup_made_at, backup_sha256, from_machine, from_app_version, nextdab_new_key,
                                                nextdab_moved_at, rekey_pending, rekeyed_at, recovered_events, recovered_at, finish_error, seq_jump_after, seq_jump_next,
                                                retired_at, retired_reason, retired_note)
                    VALUES (@s, now(), @made, @sha, @from, @ver, @newKey, NULL, @rekey, NULL, NULL, NULL, NULL, @jumpAfter, @jumpNext, NULL, NULL, NULL)
                    ON CONFLICT (server_id) DO UPDATE SET restored_at = now(), backup_made_at = @made, backup_sha256 = @sha, from_machine = @from,
                           from_app_version = @ver, nextdab_new_key = @newKey, nextdab_moved_at = NULL, rekey_pending = @rekey, rekeyed_at = NULL,
                           recovered_events = NULL, recovered_at = NULL, finish_error = NULL, seq_jump_after = @jumpAfter, seq_jump_next = @jumpNext,
                           retired_at = NULL, retired_reason = NULL, retired_note = NULL, updated_at = now()
                    """, new
                {
                    s = server.ServerId, made = m.CreatedAt.UtcDateTime, sha, from = m.MachineName, ver = m.AppVersion,
                    newKey = headOffice ? BranchLinkService.NewCheckinKey() : null, rekey = !headOffice, jumpAfter, jumpNext,
                });
                await t.ExecuteAsync("UPDATE iam.session SET revoked_at = now(), revoked_reason = 'restored_on_new_pc' WHERE revoked_at IS NULL");
                await t.AuditAsync(new AuditEntry("server.restored_from_backup", "server", server.ServerId, After: Json.Obj(new
                {
                    backupMadeAt = m.CreatedAt, fromMachine = m.MachineName, fromVersion = m.AppVersion, toMachine = Environment.MachineName, toVersion = AppInfo.Version,
                    backupSha256 = sha, keys = opened.Keys.Count, seqJumpTo = jumpNext,
                })));
            }, ct);
            keys.DropReplaced();
        }
        catch (Exception e)
        {
            log.LogError(e, "The restore failed; putting this PC back as a new, empty KITE");
            try
            {
                keys.PutBackReplaced(added);
                secrets.Reload(keys.LoadOrCreate("secrets.key", "secrets"));
                NpgsqlConnection.ClearAllPools();
                await DropSchemasAsync(migratorCs, CancellationToken.None);
                await new Migrator(migratorCs).MigrateAsync(CancellationToken.None);
                NpgsqlConnection.ClearAllPools();
            }
            catch (Exception undo) { log.LogCritical(undo, "Could not put this PC back after the failed restore: reinstall KITE's database before trying again."); }
            server.Reset();
            server.Restoring = false;
            if (e is KiteException) throw;
            throw new KiteException(ErrorCodes.RestoreFailed, "The restore stopped: " + e.Message + " This PC was put back as it was (a new, empty KITE); nothing changed on the old PC.", 422);
        }
        server.Restoring = false;

        // As at a start: the certificate authority, the defaults, the licence and the modules; then the old PC is told to stop.
        await Phase3Startup.RunAsync(services, log);
        await Phase4Startup.RunAsync(services, log);
        services.GetRequiredService<LicenceService>().Invalidate();
        services.GetRequiredService<ModuleStateCache>().Invalidate();
        services.GetRequiredService<SetupCodeStore>().Consume();
        services.GetRequiredService<WebAddressService>().Wake();
        var notes = new List<string> { "after_backup", "point_tills" };
        bool? reached = null;
        long? recovered = null;
        if (server.IsHeadOffice)
        {
            services.GetRequiredService<NextdabCheckinService>().CheckInSoon();
            if (await db.InTransactionAsync(AccessScope.System, ActorContext.System, t => t.ExecuteScalarAsync<long>(
                    "SELECT count(*) FROM core.server WHERE role = 'branch' AND status = 'active'"), ct) > 0)
                notes.Add("branch_servers_address");
        }
        else
        {
            var relocation = services.GetRequiredService<RelocationService>();
            reached = await relocation.TryFinishBranchMoveAsync(ct);
            recovered = (await relocation.LoadAsync(ct))?.RecoveredEvents;
            notes.Remove("after_backup");
            notes.Add(reached == true ? "own_events_back" : "head_office_needed");
        }
        var backups = services.GetRequiredService<BackupService>();
        if (backups.Configured && opts.Backup.Enabled) backups.Request("logical", null);
        else notes.Add("backups_not_configured");
        var status = await services.GetRequiredService<LicenceService>().StatusAsync(ct);
        var names = await db.InTransactionAsync(AccessScope.System, ActorContext.System, t => t.QuerySingleOrDefaultAsync<(string? Business, string? Server, string? Branch)>("""
            SELECT (SELECT legal_name_en FROM core.business LIMIT 1), s.name, b.code FROM core.server s LEFT JOIN core.branch b ON b.id = s.branch_id WHERE s.is_self
            """), ct);
        log.LogWarning("Restore finished in {Seconds:0} s: this PC is now {Role} \"{Name}\" of {Business}", (clock.UtcNow - started).TotalSeconds, server.Role, names.Server, names.Business);
        return new RestoreResult(server.Role, names.Business, names.Server, names.Branch, m.CreatedAt, m.MachineName, m.AppVersion, opened.Keys.Count,
            status.State.ToString().ToLowerInvariant(), status.Terms?.ValidUntil, server.IsHeadOffice ? "nextdab" : "head_office", reached, recovered, notes);
    }

    /// <summary>The backup's database in place of this PC's (which holds nothing yet), then the migrations of this KITE version.</summary>
    private async Task ReplaceDatabaseAsync(string migratorCs, string dump, string work, CancellationToken ct)
    {
        NpgsqlConnection.ClearAllPools();
        await DropSchemasAsync(migratorCs, ct);
        var report = await DumpRestore.RestoreAsync(opts, migratorCs, dump, Path.Combine(work, "restore"), singleTransaction: true, privileges: true, bootstrapped: true, ct);
        log.LogInformation("Backup restored: {ForeignKeys} foreign keys, {Unchecked} left unchecked for rows from other servers", report.ForeignKeys, report.LeftUnchecked);
        NpgsqlConnection.ClearAllPools();
        await new Migrator(migratorCs).MigrateAsync(ct);
    }

    /// <summary>Every schema the migrator owns (KITE's own), dropped: the database as the bootstrap left it.</summary>
    private static async Task DropSchemasAsync(string migratorCs, CancellationToken ct)
    {
        await using var conn = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(migratorCs) { Pooling = false }.ConnectionString);
        await conn.OpenAsync(ct);
        var schemas = new List<string>();
        await using (var cmd = new NpgsqlCommand("SELECT quote_ident(nspname) FROM pg_namespace WHERE nspowner = (SELECT oid FROM pg_roles WHERE rolname = current_user) ORDER BY 1", conn))
        await using (var rd = await cmd.ExecuteReaderAsync(ct))
            while (await rd.ReadAsync(ct)) schemas.Add(rd.GetString(0));
        if (schemas.Count == 0) return;
        await using var drop = new NpgsqlCommand($"SET lock_timeout = '60s'; DROP SCHEMA {string.Join(", ", schemas)} CASCADE", conn) { CommandTimeout = 600 };
        await drop.ExecuteNonQueryAsync(ct);
    }
}

/// <summary>
/// While a backup is restored nothing else runs; a PC KITE was moved away from answers only with where it went; a restored
/// branch server that has not reached head office yet does not trade (it would number its events again).
/// </summary>
public sealed class RelocationGate(RequestDelegate next)
{
    private static readonly string[] AlwaysOpen = ["/health", "/api/v1/setup/status", "/api/v1/relocation/status"];
    private static readonly string[] OpenWhileUnfinished =
        ["/api/v1/auth", "/api/v1/setup", "/api/v1/relocation", "/api/v1/servers/head-office-address", "/api/v1/licence", "/api/v1/backups"];

    public async Task InvokeAsync(HttpContext ctx, ServerContext server)
    {
        var path = ctx.Request.Path;
        var guarded = path.StartsWithSegments("/api") || path.StartsWithSegments("/sync") || path.StartsWithSegments("/wa");
        if (guarded && !AlwaysOpen.Any(a => path.StartsWithSegments(a)))
        {
            if (server.Restoring)
                throw new KiteException(ErrorCodes.Restoring, "A backup is being restored on this PC. Wait until it has finished.", 503);
            if (server.IsRetired)
                throw new KiteException(ErrorCodes.ServerMoved, "This KITE was moved to another PC (a backup of it was restored there). This PC no longer works: use the new PC.", 410);
            if (server.MoveUnfinished && !HttpMethods.IsGet(ctx.Request.Method) && !HttpMethods.IsHead(ctx.Request.Method)
                && !OpenWhileUnfinished.Any(a => path.StartsWithSegments(a)))
                throw new KiteException(ErrorCodes.MoveUnfinished, "This branch server was restored from a backup on this PC and must reach head office once before it works (Servers > Finish the move).", 503);
        }
        await next(ctx);
    }
}

public static class RelocationEndpoints
{
    public static void Map(WebApplication app)
    {
        // ---- first screen of a new PC: restore a backup ----
        // The body is the .kbak file itself (it can be large); the setup code and the recovery key come as headers.
        app.MapPost("/api/v1/setup/restore", async (HttpRequest request, ServerContext server, SetupCodeStore codes, RestoreService restore, CancellationToken ct) =>
        {
            if (server.IsConfigured) throw new KiteException(ErrorCodes.SetupAlreadyDone, "This server is already set up.", 409);
            if (!codes.Matches(request.Headers["X-Kite-Setup-Code"].ToString()))
                throw new KiteException(ErrorCodes.SetupCodeInvalid, "The setup code is not correct. It is shown on the server screen and in its data folder.", 403, "setupCode");
            var result = await restore.RestoreAsync(request.Body, request.Headers["X-Kite-Recovery-Key"].ToString(), request.HttpContext.Connection.RemoteIpAddress?.ToString(), ct);
            return Results.Ok(result);
        }).AllowEveryone().WithMetadata(new DisableRequestSizeLimitAttribute());

        // ---- anyone: has this PC been replaced? (the moved page) ----
        app.MapGet("/api/v1/relocation/status", (ServerContext server) => Results.Ok(new
        {
            moved = server.IsRetired ? new { at = server.RetiredAt, reason = server.RetiredReason } : null,
            restoring = server.Restoring,
            unfinished = server.MoveUnfinished,
        })).AllowEveryone();

        // ---- the owner: this server's move ----
        app.MapGet("/api/v1/relocation", async (RelocationService relocation, ServerContext server, CancellationToken ct) =>
        {
            var r = await relocation.LoadAsync(ct);
            return Results.Ok(new
            {
                role = server.Role,
                restoredAt = r?.RestoredAt, backupMadeAt = r?.BackupMadeAt, fromMachine = r?.FromMachine, fromVersion = r?.FromAppVersion,
                nextdab = server.IsHeadOffice && r?.RestoredAt is not null ? new { waiting = r.NextdabNewKey is not null, confirmedAt = r.NextdabMovedAt } : null,
                branch = server.Role == "branch" && r?.RestoredAt is not null
                    ? new { unfinished = r.RekeyPending, rekeyedAt = r.RekeyedAt, recoveredEvents = r.RecoveredEvents, recoveredAt = r.RecoveredAt, error = r.FinishError }
                    : null,
                numberingJump = r?.SeqJumpNext is null ? null : new { after = r.SeqJumpAfter, next = r.SeqJumpNext },
                machine = Environment.MachineName,
            });
        }).RequirePermission(Permissions.SettingsView);

        app.MapPost("/api/v1/relocation/finish", async (RelocationService relocation, ServerContext server, CancellationToken ct) =>
        {
            if (server.Role != "branch") throw new KiteException(ErrorCodes.Validation, "Only a branch server finishes a move with head office.", 409);
            var done = await relocation.TryFinishBranchMoveAsync(ct);
            var r = await relocation.LoadAsync(ct);
            return Results.Ok(new { finished = done && !server.MoveUnfinished, retired = server.IsRetired, error = r?.FinishError, recoveredEvents = r?.RecoveredEvents });
        }).RequirePermission(Permissions.ServersManage);

        // ---- a branch server: head office is at a new address ----
        app.MapPost("/api/v1/servers/head-office-address", async (HeadOfficeAddressRequest req, HttpContext http, RelocationService relocation, CancellationToken ct) =>
            Results.Ok(new { mainUrl = await relocation.ChangeHeadOfficeAddressAsync(req.MainUrl ?? "", http.ActorOf(), ct) }))
            .RequirePermission(Permissions.ServersManage);

        // ---- head office's sync port ----
        var sync = app.MapGroup("/sync/v1").AddEndpointFilter(async (ctx, next) =>
        {
            if (!ctx.HttpContext.Request.IsHttps)
                throw new KiteException(ErrorCodes.NotFound, "Sync requests are accepted only on the TLS sync port.", 404);
            return await next(ctx);
        });
        sync.MapPost("/rekey", async (RekeyRequest req, HttpContext http, RelocationService relocation, CancellationToken ct) =>
            Results.Ok(await relocation.RekeyBranchAsync(http.Connection.ClientCertificate ?? await http.Connection.GetClientCertificateAsync(ct), req,
                http.Connection.RemoteIpAddress?.ToString(), ct)))
            .AllowEveryone();   // authenticated by the client certificate
        sync.MapGet("/own", async (long? after, int? limit, HttpContext http, PkiService pki, RelocationService relocation, ServerContext server, CancellationToken ct) =>
        {
            if (!server.IsHeadOffice) throw new KiteException(ErrorCodes.NotHeadOffice, "This is not a main server.", 404);
            var who = await pki.AuthenticateAsync(http.Connection.ClientCertificate ?? await http.Connection.GetClientCertificateAsync(ct), ct);
            return Results.Json(await relocation.OwnEventsForAsync(who, Math.Max(0, after ?? 0), limit ?? SyncRules.BatchMaxEvents, ct), SyncWire.Json);
        }).AllowEveryone();
    }
}
