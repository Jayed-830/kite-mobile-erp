using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;
using Kite.Host.Features;
using Kite.Identity;
using Kite.Persistence;
using Kite.Platform;

namespace Kite.Host.Infrastructure;

/// <summary>
/// A branch server's sync agent (blueprint 4.2, 7.3–7.5): pushes its outbox to head office in signed batches, in sequence
/// order, and marks events acknowledged only when head office says they are stored; pulls head office's changes, stores
/// them and acknowledges them. Transport failures back off (5 s … 15 min, with jitter) and never discard an event.
/// </summary>
public sealed class SyncAgent(KiteDb db, ServerContext server, BranchLinkService link, ISecretProtector secrets, SyncSignal signal, KiteOptions opts,
    IClock clock, ILogger<SyncAgent> log) : BackgroundService
{
    public DateTimeOffset? LastPushOkAt { get; private set; }
    public DateTimeOffset? LastPullOkAt { get; private set; }
    public string? LastError { get; private set; }
    public int Failures { get; private set; }
    public DateTimeOffset? NextAttemptAt { get; private set; }
    public bool Behind { get; private set; }
    private readonly SemaphoreSlim _gate = new(1, 1);

    public sealed record RunResult(int Pushed, int Pulled, long Acked, long DownstreamAt);

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        var lastPull = DateTimeOffset.MinValue;
        while (!stop.IsCancellationRequested)
        {
            var delay = TimeSpan.FromSeconds(Math.Max(1, opts.Sync.PushIdleSeconds));
            try
            {
                if (opts.Sync.Background && server.IsWorking && !server.MoveUnfinished && server.Role == "branch" && !link.Revoked && !Behind)
                {
                    var pushed = await PushOnceAsync(stop);
                    if (pushed > 0 || clock.UtcNow - lastPull >= TimeSpan.FromSeconds(Math.Max(1, opts.Sync.PullSeconds)))
                    {
                        await PullOnceAsync(stop);
                        lastPull = clock.UtcNow;
                    }
                    Succeeded();
                    if (pushed >= SyncRules.BatchMaxEvents) delay = TimeSpan.Zero;   // more waiting: send it straight away
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
            catch (Exception e)
            {
                delay = Failed(e);
                log.LogWarning("Sync with head office failed ({Failures} in a row, next try in {Delay}): {Error}", Failures, delay, e.Message);
            }
            try { await Task.Delay(delay, stop); }
            catch (OperationCanceledException) { break; }
        }
    }

    private void Succeeded() { Failures = 0; LastError = null; NextAttemptAt = null; }

    private TimeSpan Failed(Exception e)
    {
        Failures++;
        LastError = e.Message;
        var delay = SyncRules.Backoff(Failures, Random.Shared.Next(0, 1001));
        NextAttemptAt = clock.UtcNow + delay;
        return delay;
    }

    /// <summary>Sends everything waiting and fetches everything head office has, now ("Sync now", and the tests).</summary>
    public async Task<RunResult> SyncNowAsync(CancellationToken ct)
    {
        int pushed = 0, pulled = 0;
        try
        {
            for (var i = 0; i < 1000; i++) { var n = await PushOnceAsync(ct); pushed += Math.Max(0, n); if (n <= 0) break; }
            for (var i = 0; i < 1000; i++) { var n = await PullOnceAsync(ct); pulled += n.Stored; if (!n.More) break; }
            Succeeded();
        }
        catch (Exception e) when (e is not OperationCanceledException) { Failed(e); throw; }
        var main = await link.MainServerIdAsync(ct) ?? Guid.Empty;
        var (acked, down) = await db.InTransactionAsync(AccessScope.System, ActorContext.System, async t =>
            (await SyncStore.CursorAsync(t, main, "out"), await SyncStore.CursorAsync(t, main, "in")), ct);
        return new RunResult(pushed, pulled, acked, down);
    }

    /// <summary>One batch up. Returns how many events head office took (0 when nothing waits).</summary>
    public async Task<int> PushOnceAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var main = await link.MainServerIdAsync(ct) ?? throw new InvalidOperationException("This server has not joined head office.");
            var (own, acked, localMax) = await db.InTransactionAsync(AccessScope.System, ActorContext.System, async t =>
            {
                var a = await SyncStore.CursorAsync(t, main, "out");
                return (await SyncStore.OwnBatchAsync(t, a + 1, secrets), a,
                        await t.ExecuteScalarAsync<long>("SELECT coalesce(max(origin_seq), 0) FROM sync.outbox WHERE origin_server_id = @s", new { s = server.ServerId }));
            }, ct);
            var events = own.Events;
            if (events.Count == 0) return 0;
            var batchId = Guid.NewGuid();
            using var key = link.OwnKey() ?? throw new InvalidOperationException("The branch certificate key is missing from the data folder.");
            var batch = new SyncBatchDto(batchId, events[0].OriginSeq, events[^1].OriginSeq, SyncRules.Protocol, AppInfo.Version,
                await AppInfo.SchemaVersionAsync(db, ct), events,
                Convert.ToBase64String(SyncCrypto.Sign(key, SyncWire.Digest(batchId, events[0].OriginSeq, events[^1].OriginSeq, events))), own.CompleteBefore, own.Remaining);
            var started = DateTime.UtcNow;
            var c = await link.MainClientAsync(TimeSpan.FromSeconds(120), ct) ?? throw new InvalidOperationException("Not registered with head office.");
            SyncBatchAck ack;
            using (var http = c.Http)
            {
                var res = await http.PostAsJsonAsync(c.SyncUrl + "/sync/v1/batches", batch, SyncWire.Json, ct);
                if (res.StatusCode is not (HttpStatusCode.OK or HttpStatusCode.Conflict))
                    throw new HttpRequestException($"head office refused the batch ({(int)res.StatusCode}): {await res.Content.ReadAsStringAsync(ct)}");
                ack = await res.Content.ReadFromJsonAsync<SyncBatchAck>(SyncWire.Json, ct) ?? throw new HttpRequestException("empty answer");
            }
            var ms = (long)(DateTime.UtcNow - started).TotalMilliseconds;
            var bytes = events.Sum(e => (long)e.Payload.Length);
            // Head office holds other events under our numbers, or more of them than we have: this server was restored from a
            // backup (7.7). Trading on would reuse numbers head office already holds, so sending stops and the owner is told.
            if (ack.Result == "behind" || ack.AckedSeq > localMax)
            {
                Behind = true;
                await db.InTransactionAsync(AccessScope.System, ActorContext.System, async t =>
                {
                    await SyncStore.OpenConflictAsync(t, "sequence", server.BranchId, null, main, "server", server.ServerId, null,
                        new { headOfficeHas = ack.AckedSeq, weHave = localMax, reason = ack.Message }, "owner");
                    await SyncStore.LogAsync(t, batchId, main, "up_sent", batch.FromSeq, batch.ToSeq, events.Count, bytes, "refused", ack.Message ?? $"head office has up to {ack.AckedSeq}", ms);
                }, ct);
                throw new KiteException(ErrorCodes.SyncBehind, "Head office already holds this server's events under these numbers. This server was probably restored from an older backup: contact Nextdab before trading.", 409);
            }
            if (ack.Result == "gap" && ack.Expected is { } expected)
            {
                // Head office has fewer of our events than we thought (it was restored from a backup): send again from what it expects.
                await db.InTransactionAsync(AccessScope.System, ActorContext.System, async t =>
                {
                    await SyncStore.ResetCursorAsync(t, main, "out", expected - 1);
                    await SyncStore.LogAsync(t, batchId, main, "up_sent", batch.FromSeq, batch.ToSeq, events.Count, bytes, "gap", $"head office expects {expected}", ms);
                }, ct);
                return 1;   // something to resend
            }
            await db.InTransactionAsync(AccessScope.System, ActorContext.System, async t =>
            {
                await MarkOwnAckedAsync(t, main, ack.AckedSeq);
                await SyncStore.LogAsync(t, batchId, main, "up_sent", batch.FromSeq, batch.ToSeq, events.Count, bytes, ack.Result == "duplicate" ? "duplicate" : "ok", null, ms);
            }, ct);
            LastPushOkAt = clock.UtcNow;
            return Math.Max(1, (int)(ack.AckedSeq - acked));
        }
        finally { _gate.Release(); }
    }

    /// <summary>Head office has stored this server's events up to <paramref name="seq"/>: they are acknowledged here (kept 90 days, then archived after a verified backup).</summary>
    public static async Task MarkOwnAckedAsync(DbTx t, Guid main, long seq)
    {
        await t.ExecuteAsync("UPDATE sync.outbox SET status = 'acked', acked_at = now() WHERE status = 'pending' AND origin_seq <= @seq", new { seq });
        await SyncStore.SetCursorAsync(t, main, "out", seq);
    }

    /// <summary>One page of head office's changes: stored, then acknowledged. Returns how many were stored and whether more wait.</summary>
    public async Task<(int Stored, bool More)> PullOnceAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var main = await link.MainServerIdAsync(ct) ?? throw new InvalidOperationException("This server has not joined head office.");
            var after = await db.InTransactionAsync(AccessScope.System, ActorContext.System, t => SyncStore.CursorAsync(t, main, "in"), ct);
            var started = DateTime.UtcNow;
            var c = await link.MainClientAsync(TimeSpan.FromSeconds(120), ct) ?? throw new InvalidOperationException("Not registered with head office.");
            SyncChangesDto changes;
            using (var http = c.Http)
            {
                var res = await http.GetAsync($"{c.SyncUrl}/sync/v1/changes?after={after}&limit={SyncRules.BatchMaxEvents}", ct);
                if (!res.IsSuccessStatusCode) throw new HttpRequestException($"head office answered {(int)res.StatusCode}: {await res.Content.ReadAsStringAsync(ct)}");
                changes = await res.Content.ReadFromJsonAsync<SyncChangesDto>(SyncWire.Json, ct) ?? throw new HttpRequestException("empty answer");
            }
            var stored = await StoreChangesAsync(changes, main, "online", started, ct);
            using (var http = (await link.MainClientAsync(TimeSpan.FromSeconds(30), ct))!.Value.Http)
            {
                var res = await http.PostAsJsonAsync(c.SyncUrl + "/sync/v1/acks", new SyncAckRequest(changes.NextAfter), SyncWire.Json, ct);
                if (!res.IsSuccessStatusCode) throw new HttpRequestException($"head office did not take the acknowledgement ({(int)res.StatusCode})");
            }
            LastPullOkAt = clock.UtcNow;
            return (stored, changes.NextAfter < changes.LatestSeq);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Checks head office's signature and stores its events; also takes head office's word for how far it has our events.</summary>
    public async Task<int> StoreChangesAsync(SyncChangesDto changes, Guid main, string via, DateTime started, CancellationToken ct)
    {
        var stored = await db.InTransactionAsync(AccessScope.System, ActorContext.System, async t =>
        {
            var caPem = await t.ExecuteScalarAsync<string>("SELECT cert_pem FROM pki.authority WHERE status = 'active'");
            if (!SyncCrypto.Verify(BusinessCa.FromPem(caPem), SyncWire.Digest(changes.BatchId, changes.After, changes.NextAfter, changes.Events), SyncHub.Base64(changes.Signature)))
                throw new KiteException(ErrorCodes.SyncSignature, "Head office's changes are not signed by the business's authority.", 400);
            foreach (var e in changes.Events)
            {
                if (e.OriginServerId != main) throw new KiteException(ErrorCodes.SyncOriginMismatch, "Head office sent an event that is not its own.", 400);
                if (!string.Equals(SyncCrypto.Sha256Hex(e.Payload), e.PayloadSha256, StringComparison.OrdinalIgnoreCase))
                    throw new KiteException(ErrorCodes.SyncSignature, $"Event {e.EventId}'s payload does not match its hash.", 400);
            }
            var current = await SyncStore.CursorAsync(t, main, "in");
            if (changes.After > current)
                throw new KiteException(ErrorCodes.SyncSequenceGap, $"These changes start after head office event {changes.After}, but this server has only up to {current}. Bring the earlier file, or make a new one at head office.", 409);
            var n = await SyncStore.StoreAsync(t, changes.Events, via, changes.BatchId, secrets);
            await SyncStore.SetCursorAsync(t, main, "in", changes.NextAfter);
            if (changes.UpAcked > 0) await MarkOwnAckedAsync(t, main, changes.UpAcked);
            await SyncStore.LogAsync(t, changes.BatchId, main, via == "file" ? "file_import" : "down_received", changes.After, changes.NextAfter, changes.Events.Count,
                changes.Events.Sum(e => (long)e.Payload.Length), "ok", null, (long)(DateTime.UtcNow - started).TotalMilliseconds);
            return n;
        }, ct);
        signal.Poke();
        return stored;
    }
}

/// <summary>
/// Applies stored events on every server (7.3 step 8, 7.4), pokes included, and once an hour archives the outbox and trims
/// the batch history.
/// </summary>
public sealed class SyncApplier(KiteDb db, ServerContext server, SyncSignal signal, KiteOptions opts, ILogger<SyncApplier> log) : BackgroundService
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private DateTime _lastHousekeeping = DateTime.MinValue;

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try { await signal.WaitAsync(TimeSpan.FromSeconds(2), stop); }
            catch (OperationCanceledException) { break; }
            if (!opts.Sync.Background || !server.IsWorking) continue;
            try
            {
                await ApplyAllAsync(stop);
                if (DateTime.UtcNow - _lastHousekeeping > TimeSpan.FromHours(1)) { await HousekeepingAsync(stop); _lastHousekeeping = DateTime.UtcNow; }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
            catch (Exception e) { log.LogWarning("Applying sync events failed: {Error}", e.Message); }
        }
    }

    public sealed record ApplyResult(int Applied, int Failed, bool Gated);

    public async Task<ApplyResult> ApplyAllAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            int applied = 0, failed = 0;
            var gated = false;
            var origins = await db.InTransactionAsync(AccessScope.System, ActorContext.System,
                t => t.QueryAsync<Guid>("SELECT DISTINCT origin_server_id FROM sync.inbox WHERE status = 'received'"), ct);
            foreach (var origin in origins)
                for (var round = 0; round < 10000; round++)
                {
                    var o = await db.InTransactionAsync(AccessScope.System, ActorContext.System, t => SyncApply.ApplyOriginAsync(t, origin, 200), ct);
                    applied += o.Applied;
                    failed += o.Failed;
                    if (o.Gated) { gated = true; break; }
                    if (o.Applied + o.Failed == 0) break;
                }
            return new ApplyResult(applied, failed, gated);
        }
        finally { _gate.Release(); }
    }

    /// <summary>Archives acknowledged outbox events older than the retention and than the last verified backup (19.6); keeps 30 days of batch history.</summary>
    public async Task<int> HousekeepingAsync(CancellationToken ct) =>
        await db.InTransactionAsync(AccessScope.System, ActorContext.System, async t =>
        {
            if (server.IsHeadOffice) await SyncHub.MarkAckedAsync(t);
            var verified = await t.ExecuteScalarAsync<DateTime?>("""
                SELECT max(b.started_at) FROM ops.backup_run b
                 WHERE b.kind IN ('logical','base') AND b.status = 'succeeded'
                   AND EXISTS (SELECT 1 FROM ops.backup_run v WHERE v.kind = 'verify' AND v.status = 'succeeded' AND v.source_run_id = b.id)
                """);
            var archived = await t.ExecuteScalarAsync<int>("SELECT sync.archive_outbox(make_interval(days => @days), @verified)",
                new { days = Math.Max(1, opts.Sync.OutboxRetentionDays), verified });
            await t.ExecuteAsync("DELETE FROM sync.batch_log WHERE created_at < now() - interval '30 days'");
            return archived;
        }, ct);
}

/// <summary>
/// .kitesync files (7.7): when the internet is down for long, a branch's events go to head office on a USB stick, and head
/// office's changes come back the same way, with the same signatures, sequence checks and duplicate barrier as online.
/// A file is encrypted for the one server that may open it.
/// </summary>
public sealed class SyncFiles(KiteDb db, ServerContext server, PkiService pki, BranchLinkService link, SyncHub hub, SyncAgent agent, ISecretProtector secrets)
{
    public const int MaxFileEvents = 200_000;

    public async Task<(byte[] File, string Name)> ExportAsync(Guid? forServerId, CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        if (server.Role == "branch")
        {
            var main = await link.MainServerIdAsync(ct) ?? throw new KiteException(ErrorCodes.NotHeadOffice, "This server has not joined head office.", 409);
            var (events, caPem, code) = await db.InTransactionAsync(AccessScope.System, ActorContext.System, async t =>
            {
                var acked = await SyncStore.CursorAsync(t, main, "out");
                return (await SyncStore.OwnBatchAsync(t, acked + 1, secrets, MaxFileEvents, long.MaxValue),
                        await t.ExecuteScalarAsync<string>("SELECT cert_pem FROM pki.authority WHERE status = 'active'"),
                        await t.ExecuteScalarAsync<string>("SELECT code FROM core.branch WHERE id = @b", new { b = server.BranchId }));
            }, ct);
            if (events.Events.Count == 0) throw new KiteException(ErrorCodes.SyncFile, "Head office already has everything from this server: there is nothing to put in a file.", 409);
            using var key = link.OwnKey() ?? throw new KiteException(ErrorCodes.SyncFile, "The branch certificate key is missing from the data folder.", 409);
            var batchId = Guid.NewGuid();
            var ev = events.Events;
            var batch = new SyncBatchDto(batchId, ev[0].OriginSeq, ev[^1].OriginSeq, SyncRules.Protocol, AppInfo.Version, await AppInfo.SchemaVersionAsync(db, ct),
                ev, Convert.ToBase64String(SyncCrypto.Sign(key, SyncWire.Digest(batchId, ev[0].OriginSeq, ev[^1].OriginSeq, ev))), events.CompleteBefore, events.Remaining);
            var plain = JsonSerializer.SerializeToUtf8Bytes(new SyncFileContent("up", batch, null), SyncWire.Json);
            var file = SyncCrypto.SealFile(new SyncCrypto.FileHeader("up", server.BusinessId!.Value, server.ServerId!.Value, main, now), plain, BusinessCa.FromPem(caPem), key);
            await LogAsync(batchId, main, "file_export", batch.FromSeq, batch.ToSeq, ev.Count, file.Length, ct);
            return (file, $"KITE-{code}-to-head-office-{now:yyyyMMdd-HHmm}.kitesync");
        }
        if (!server.IsHeadOffice) throw new KiteException(ErrorCodes.NotHeadOffice, "Not a head office server.", 409);
        if (forServerId is not { } target) throw new KiteException(ErrorCodes.Validation, "Choose the branch server the file is for.", 400, "serverId");
        var (branchId, branchCode, certPem, after) = await db.InTransactionAsync(AccessScope.System, ActorContext.System, async t =>
        {
            var row = await t.QuerySingleOrDefaultAsync<(Guid BranchId, string Code, string? CertPem)>("""
                SELECT s.branch_id, b.code, (SELECT cert_pem FROM pki.certificate c WHERE c.server_id = s.id AND c.kind = 'branch_server' AND c.revoked_at IS NULL ORDER BY issued_at DESC LIMIT 1)
                  FROM core.server s JOIN core.branch b ON b.id = s.branch_id WHERE s.id = @target AND s.role = 'branch' AND s.status = 'active'
                """, new { target });
            if (row.CertPem is null) throw new KiteException(ErrorCodes.NotFound, "No active branch server with that id.", 404, "serverId");
            return (row.BranchId, row.Code, row.CertPem, await SyncStore.CursorAsync(t, target, "out"));
        }, ct);
        var all = new List<SyncEventDto>();
        var from = after;
        SyncChangesDto page;
        do
        {
            page = await hub.ChangesForAsync(target, branchId, from, SyncRules.BatchMaxEvents, ct);
            all.AddRange(page.Events);
            if (page.NextAfter <= from) break;
            from = page.NextAfter;
        } while (page.NextAfter < page.LatestSeq && all.Count < MaxFileEvents);
        var batch2 = Guid.NewGuid();
        var changes = new SyncChangesDto(batch2, after, from, page.LatestSeq, page.UpAcked, SyncRules.Protocol, all, hub.Sign(SyncWire.Digest(batch2, after, from, all)));
        var content = JsonSerializer.SerializeToUtf8Bytes(new SyncFileContent("down", null, changes), SyncWire.Json);
        using var ca = pki.Authority.GetECDsaPrivateKey() ?? throw new KiteException(ErrorCodes.AuthorityNotReady, "The authority's key is not available.", 503);
        var sealedFile = SyncCrypto.SealFile(new SyncCrypto.FileHeader("down", server.BusinessId!.Value, server.ServerId!.Value, target, now), content, BusinessCa.FromPem(certPem), ca);
        await LogAsync(batch2, target, "file_export", after, from, all.Count, sealedFile.Length, ct);
        return (sealedFile, $"KITE-head-office-to-{branchCode}-{now:yyyyMMdd-HHmm}.kitesync");
    }

    public sealed record ImportResult(string Kind, string From, int Events, long AckedSeq, string Result, string? Message);

    public async Task<ImportResult> ImportAsync(byte[] file, CancellationToken ct)
    {
        SyncCrypto.FileHeader header;
        try { header = SyncCrypto.ReadHeader(file); }
        catch (CryptographicException e) { throw new KiteException(ErrorCodes.SyncFile, e.Message, 400); }
        if (header.BusinessId != server.BusinessId) throw new KiteException(ErrorCodes.SyncFile, "This file is from another business.", 400);
        if (header.ToServerId != server.ServerId) throw new KiteException(ErrorCodes.SyncFile, "This file was made for another server.", 400);
        if (header.Kind == "up")
        {
            if (!server.IsHeadOffice) throw new KiteException(ErrorCodes.SyncFile, "Only head office opens a branch's file.", 400);
            var who = await db.InTransactionAsync(AccessScope.System, ActorContext.System, t => t.QuerySingleOrDefaultAsync<(Guid ServerId, Guid BranchId, string? CertPem, string Code)>("""
                SELECT s.id, s.branch_id, (SELECT cert_pem FROM pki.certificate c WHERE c.server_id = s.id AND c.kind = 'branch_server' AND c.revoked_at IS NULL ORDER BY issued_at DESC LIMIT 1), b.code
                  FROM core.server s JOIN core.branch b ON b.id = s.branch_id WHERE s.id = @id AND s.role = 'branch' AND s.status = 'active'
                """, new { id = header.FromServerId }), ct);
            if (who.CertPem is null) throw new KiteException(ErrorCodes.SyncFile, "The file is from a server head office does not know, or one that was revoked.", 400);
            SyncFileContent content;
            try
            {
                using var ca = pki.Authority.GetECDsaPrivateKey() ?? throw new CryptographicException("The authority's key is not available.");
                content = JsonSerializer.Deserialize<SyncFileContent>(SyncCrypto.OpenFile(file, BusinessCa.FromPem(who.CertPem), ca), SyncWire.Json)!;
            }
            catch (Exception e) when (e is CryptographicException or JsonException) { throw new KiteException(ErrorCodes.SyncFile, e.Message, 400); }
            if (content.Batch is null) throw new KiteException(ErrorCodes.SyncFile, "The file has no events.", 400);
            var ack = await hub.ReceiveAsync(new PkiService.BranchIdentity(who.ServerId, who.BranchId), content.Batch, "file", ct);
            return new ImportResult("up", who.Code, content.Batch.Events.Count, ack.AckedSeq, ack.Result,
                ack.Result == "gap" ? $"The file starts at event {content.Batch.FromSeq}, but head office expects {ack.Expected}: make a new file at the branch." : ack.Message);
        }
        if (header.Kind == "down")
        {
            if (server.Role != "branch") throw new KiteException(ErrorCodes.SyncFile, "Only a branch server opens head office's file.", 400);
            var caPem = await db.InTransactionAsync(AccessScope.System, ActorContext.System, t => t.ExecuteScalarAsync<string>("SELECT cert_pem FROM pki.authority WHERE status = 'active'"), ct);
            SyncFileContent content;
            try
            {
                using var key = link.OwnKey() ?? throw new CryptographicException("The branch certificate key is missing from the data folder.");
                content = JsonSerializer.Deserialize<SyncFileContent>(SyncCrypto.OpenFile(file, BusinessCa.FromPem(caPem), key), SyncWire.Json)!;
            }
            catch (Exception e) when (e is CryptographicException or JsonException) { throw new KiteException(ErrorCodes.SyncFile, e.Message, 400); }
            if (content.Changes is null) throw new KiteException(ErrorCodes.SyncFile, "The file has no changes.", 400);
            var stored = await agent.StoreChangesAsync(content.Changes, header.FromServerId, "file", DateTime.UtcNow, ct);
            return new ImportResult("down", "head office", stored, content.Changes.UpAcked, "ok", null);
        }
        throw new KiteException(ErrorCodes.SyncFile, "Unknown kind of sync file.", 400);
    }

    private Task LogAsync(Guid batchId, Guid peer, string direction, long from, long to, int count, long bytes, CancellationToken ct) =>
        db.InTransactionAsync(AccessScope.System, ActorContext.System, t => SyncStore.LogAsync(t, batchId, peer, direction, from, to, count, bytes, "ok", null, 0), ct);
}
