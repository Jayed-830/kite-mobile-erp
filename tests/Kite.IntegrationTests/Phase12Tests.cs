using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Kite.Host.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;
using static Kite.IntegrationTests.NodeOps;

namespace Kite.IntegrationTests;

/// <summary>
/// Phase 12 (blueprint 7, 8, 16.4) with real servers: head office and branch servers, each with its own database, joined
/// the way an installer joins them, talking through a network the test can cut.
/// </summary>
public sealed class Phase12Tests(ITestOutputHelper output)
{
    private static string? Pg => Environment.GetEnvironmentVariable("KITE_TEST_PG");

    /// <summary>Sums of a branch's own journal lines by account, as the branch sees them and as head office's copy does.</summary>
    public static Task<List<Dictionary<string, object?>>> BooksAsync(SyncNode node, Guid branchId) => node.RowsAsync($"""
        SELECT a.code, sum(l.debit) AS debit, sum(l.credit) AS credit FROM acct.journal_line l JOIN acct.account a ON a.id = l.account_id
          JOIN acct.journal j ON j.id = l.journal_id
         WHERE l.branch_id = '{branchId}' AND j.origin_server_id IS DISTINCT FROM (SELECT id FROM core.server WHERE role IN ('combined','main'))
         GROUP BY a.code ORDER BY a.code
        """);

    [PgFact]
    public async Task A_branch_server_joins_with_head_office_data_sends_its_operations_up_and_takes_head_office_changes_down()
    {
        await using var main = await SyncNode.StartAsync("HO", Pg!);
        await main.SetUpHeadOfficeAsync();
        using var hoOwner = await main.OwnerAsync();
        var cable = await ProductAsync(hoOwner, "USB-C cable", 5.000m);

        await using var b2 = await SyncNode.StartAsync("B02", Pg!);
        await b2.JoinAsync(main, "B02", "Sohar");
        // Head office's data arrived with the join, with head office's ids.
        Assert.Equal(1, await b2.ScalarAsync<long>($"SELECT count(*) FROM catalog.variant WHERE id = '{cable.VariantId}'"));
        Assert.Equal(await main.ScalarAsync<long>("SELECT count(*) FROM acct.posting_rule"), await b2.ScalarAsync<long>("SELECT count(*) FROM acct.posting_rule"));
        Assert.Equal(await main.ScalarAsync<string>("SELECT id::text FROM catalog.price_list WHERE is_default"), await b2.ScalarAsync<string>("SELECT id::text FROM catalog.price_list WHERE is_default"));

        // Head office's data is not changed on the branch server.
        using var b2Owner = await b2.OwnerAsync();
        var refused = await b2Owner.PostAsJsonAsync("/api/v1/catalog/brands", new { nameEn = "Local", nameAr = "محلي" });
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains("SYN-005", await refused.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        // A new item at head office reaches the branch with the next sync.
        var charger = await ProductAsync(hoOwner, "Charger", 7.500m);
        await b2.SyncAsync(main);
        Assert.Equal(1, await b2.ScalarAsync<long>($"SELECT count(*) FROM catalog.variant WHERE id = '{charger.VariantId}'"));

        // The branch trades; its documents, stock and books reach head office.
        await OpeningAsync(b2Owner, b2.BranchId, cable, 50, 2.000m);
        var till = await TillAsync(b2, b2Owner);
        for (var i = 0; i < 5; i++) await SellAsync(till.Pos, cable, 2, 10.000m);
        await b2.SyncAsync(main);
        var stored = await main.ScalarAsync<long>($"SELECT count(*) FROM sync.inbox WHERE origin_server_id = '{b2.ServerId}'");
        var sent = await b2.ScalarAsync<long>($"SELECT count(*) FROM sync.outbox WHERE origin_server_id = '{b2.ServerId}'");
        output.WriteLine($"B02 sent {sent} events; head office stored {stored}");
        Assert.Equal(sent, stored);
        Assert.Equal(0, await main.ScalarAsync<long>("SELECT count(*) FROM sync.inbox WHERE status <> 'applied'"));
        Assert.Equal(0, await b2.ScalarAsync<long>("SELECT count(*) FROM sync.outbox WHERE status = 'pending'"));
        Assert.Equal(5, await main.ScalarAsync<long>($"SELECT count(*) FROM sales.sale WHERE branch_id = '{b2.BranchId}'"));
        Assert.Equal(await b2.ScalarAsync<decimal>($"SELECT qty FROM inv.stock_balance WHERE branch_id = '{b2.BranchId}' AND variant_id = '{cable.VariantId}'"),
                     await main.ScalarAsync<decimal>($"SELECT qty FROM inv.stock_balance WHERE branch_id = '{b2.BranchId}' AND variant_id = '{cable.VariantId}'"));
        Assert.Equal(JsonSerializer.Serialize(await BooksAsync(b2, b2.BranchId)), JsonSerializer.Serialize(await BooksAsync(main, b2.BranchId)));
    }

    public static async Task<decimal> BalanceAsync(SyncNode node, Guid branchId, string code, bool ownOnly = false) =>
        await node.ScalarAsync<decimal>($"""
            SELECT coalesce(sum(l.debit - l.credit), 0) FROM acct.journal_line l JOIN acct.account a ON a.id = l.account_id JOIN acct.journal j ON j.id = l.journal_id
             WHERE l.branch_id = '{branchId}' AND a.code = '{code}'
            """);

    [PgFact]
    public async Task A_transfer_between_branch_servers_goes_through_head_office_and_short_goods_are_written_off_by_the_branch_that_bears_them()
    {
        await using var main = await SyncNode.StartAsync("HO", Pg!);
        await main.SetUpHeadOfficeAsync();
        using var hoOwner = await main.OwnerAsync();
        var cable = await ProductAsync(hoOwner, "USB-C cable", 5.000m);
        var phone = await ProductAsync(hoOwner, "Galaxy A55", 199.000m, "device", "imei");
        await using var b2 = await SyncNode.StartAsync("B02", Pg!);
        await b2.JoinAsync(main, "B02", "Sohar");
        await using var b3 = await SyncNode.StartAsync("B03", Pg!);
        await b3.JoinAsync(main, "B03", "Nizwa");
        await b2.SyncAsync(main);
        using var o2 = await b2.OwnerAsync();
        using var o3 = await b3.OwnerAsync();
        await OpeningAsync(o2, b2.BranchId, cable, 20, 2.000m);
        var imeis = await PhonesAsync(o2, b2.BranchId, phone, 150.000m, 2);
        await b2.Link.HeartbeatOnceAsync(CancellationToken.None);

        // Sohar sends 10 cables and the two phones to Nizwa.
        var tid = Guid.CreateVersion7();
        var sent = await Ok(await o2.PostAsJsonAsync("/api/v1/transfers", new { id = tid, toBranchId = b3.BranchId, lines = new[] { new { variantId = cable.VariantId, qty = 10m } }, scans = imeis }));
        Assert.Equal(320.000m, sent.GetProperty("transfer").GetProperty("totalCost").GetDecimal());
        Assert.Equal(320.000m, await BalanceAsync(b2, b2.BranchId, "1450"));
        Assert.Equal("in_transit", await b2.ScalarAsync<string>($"SELECT status FROM device.device_unit WHERE id = (SELECT device_unit_id FROM device.imei_registry WHERE value = '{imeis[0]}')"));
        // Again with the same id: the same transfer, nothing twice.
        await Ok(await o2.PostAsJsonAsync("/api/v1/transfers", new { id = tid, toBranchId = b3.BranchId, lines = new[] { new { variantId = cable.VariantId, qty = 10m } } }));
        Assert.Equal(1, await b2.ScalarAsync<long>("SELECT count(*) FROM inv.transfer"));

        // Through head office to Nizwa.
        await b2.SyncAsync(main);
        await b3.SyncAsync(main);
        var incoming = await o3.GetFromJsonAsync<JsonElement>("/api/v1/transfers?direction=in");
        Assert.Equal("in_transit", incoming.EnumerateArray().Single().GetProperty("stage").GetString());
        var detail = await Ok(await o3.GetAsync($"/api/v1/transfers/{tid}"));
        Assert.True(detail.GetProperty("canReceive").GetBoolean());
        var cableLine = detail.GetProperty("lines").EnumerateArray().Single(l => l.GetProperty("deviceUnitId").ValueKind == JsonValueKind.Null).GetProperty("id").GetGuid();
        var phoneLine2 = detail.GetProperty("lines").EnumerateArray().Single(l => (l.GetProperty("identifiers").GetString() ?? "").Contains(imeis[1])).GetProperty("id").GetGuid();

        // Nizwa receives 8 cables and one phone, and says nothing more is coming.
        await Ok(await o3.PostAsJsonAsync($"/api/v1/transfers/{tid}/receive", new { id = Guid.CreateVersion7(), lines = new[] { new { lineId = cableLine, qty = 8m } }, scans = new[] { imeis[0] }, final = true }));
        Assert.Equal(166.000m, await BalanceAsync(b3, b3.BranchId, "1400") + await BalanceAsync(b3, b3.BranchId, "1420"));
        Assert.Equal(-166.000m, await BalanceAsync(b3, b3.BranchId, "2500"));
        Assert.Equal("in_stock", await b3.ScalarAsync<string>($"SELECT status FROM device.device_unit WHERE id = (SELECT device_unit_id FROM device.imei_registry WHERE value = '{imeis[0]}')"));
        Assert.Equal(0, await b3.ScalarAsync<long>("SELECT count(*) FROM device.check_units()"));
        Assert.Equal("received,transferred_out,transferred_in", await b3.ScalarAsync<string>(
            $"SELECT string_agg(event_type, ',' ORDER BY seq) FROM device.device_event WHERE device_unit_id = (SELECT device_unit_id FROM device.imei_registry WHERE value = '{imeis[0]}')"));
        // Nizwa's phone takes its IMEI over at head office: a move, not a duplicate.
        await b3.Link.HeartbeatOnceAsync(CancellationToken.None);
        Assert.Equal(0, await main.ScalarAsync<long>("SELECT count(*) FROM device.imei_conflict"));
        Assert.Equal(b3.ServerId.ToString(), await main.ScalarAsync<string>($"SELECT server_id::text FROM device.central_registry WHERE value = '{imeis[0]}' AND status = 'active'"));

        // Sohar sees the receipt and closes what Nizwa took.
        await b3.SyncAsync(main);
        await b2.SyncAsync(main);
        Assert.Equal(166.000m, await BalanceAsync(b2, b2.BranchId, "1310"));
        Assert.Equal(154.000m, await BalanceAsync(b2, b2.BranchId, "1450"));
        var list2 = await o2.GetFromJsonAsync<JsonElement>("/api/v1/transfers?direction=out");
        Assert.Equal("short", list2.EnumerateArray().Single().GetProperty("stage").GetString());

        // The missing phone is Sohar's (lost in the van); the two missing cables Nizwa broke.
        await Ok(await o2.PostAsJsonAsync($"/api/v1/transfers/{tid}/write-off", new { id = Guid.CreateVersion7(), lineId = phoneLine2, qty = 1m, side = "sender", reason = "Lost in the van" }));
        var badSide = await o3.PostAsJsonAsync($"/api/v1/transfers/{tid}/write-off", new { id = Guid.CreateVersion7(), lineId = phoneLine2, qty = 1m, side = "receiver", reason = "x" });
        Assert.Equal(HttpStatusCode.Conflict, badSide.StatusCode);
        await Ok(await o3.PostAsJsonAsync($"/api/v1/transfers/{tid}/write-off", new { id = Guid.CreateVersion7(), lineId = cableLine, qty = 2m, side = "receiver", reason = "Broken at Nizwa" }));
        await b3.SyncAsync(main);
        await b2.SyncAsync(main);
        await b3.SyncAsync(main);

        // Everything is settled: Sohar's goods in transit are back to zero, what Nizwa owes Sohar equals what Sohar is owed.
        Assert.Equal(0m, await BalanceAsync(b2, b2.BranchId, "1450"));
        Assert.Equal(170.000m, await BalanceAsync(b2, b2.BranchId, "1310"));
        Assert.Equal(150.000m, await BalanceAsync(b2, b2.BranchId, "6700"));
        Assert.Equal(-170.000m, await BalanceAsync(b3, b3.BranchId, "2500"));
        Assert.Equal(4.000m, await BalanceAsync(b3, b3.BranchId, "6700"));
        Assert.Equal("closed", await b2.ScalarAsync<string>($"SELECT status FROM inv.transfer WHERE id = '{tid}'"));
        Assert.Equal("closed", await b3.ScalarAsync<string>($"SELECT status FROM inv.transfer WHERE id = '{tid}'"));
        Assert.Equal("written_off", await b2.ScalarAsync<string>($"SELECT status FROM device.device_unit WHERE id = (SELECT device_unit_id FROM device.imei_registry WHERE value = '{imeis[1]}')"));
        // Head office has both branches' books as they have them, and the interbranch accounts eliminate.
        Assert.Equal(JsonSerializer.Serialize(await BooksAsync(b2, b2.BranchId)), JsonSerializer.Serialize(await BooksAsync(main, b2.BranchId)));
        Assert.Equal(JsonSerializer.Serialize(await BooksAsync(b3, b3.BranchId)), JsonSerializer.Serialize(await BooksAsync(main, b3.BranchId)));
        Assert.Equal(0m, await main.ScalarAsync<decimal>("""
            SELECT coalesce(sum(l.debit - l.credit), 0) FROM acct.journal_line l JOIN acct.account a ON a.id = l.account_id WHERE a.code IN ('1310','2500')
            """));
        Assert.Equal(0, await main.ScalarAsync<long>("SELECT count(*) FROM sync.inbox WHERE status <> 'applied'"));
        Assert.Equal(0, await b2.ScalarAsync<long>("SELECT count(*) FROM sync.inbox WHERE status <> 'applied'"));
        Assert.Equal(0, await b3.ScalarAsync<long>("SELECT count(*) FROM sync.inbox WHERE status <> 'applied'"));
    }

    /// <summary>Signs a batch of a branch server's own events with its key, as its agent does.</summary>
    private static async Task<SyncBatchDto> BatchAsync(SyncNode node, long fromSeq, int count, Func<SyncEventDto, SyncEventDto>? change = null)
    {
        var db = node.Services.GetRequiredService<Kite.Persistence.KiteDb>();
        var secrets = node.Services.GetRequiredService<Kite.Identity.ISecretProtector>();
        var events = await db.InTransactionAsync(Kite.Platform.AccessScope.System, Kite.Persistence.ActorContext.System,
            t => SyncStore.OwnEventsAsync(t, fromSeq, secrets, count));
        if (change is not null) events = events.Select(change).ToList();
        var id = Guid.NewGuid();
        using var key = node.Link.OwnKey()!;
        var sig = Convert.ToBase64String(Kite.Identity.SyncCrypto.Sign(key, SyncWire.Digest(id, events[0].OriginSeq, events[^1].OriginSeq, events)));
        return new SyncBatchDto(id, events[0].OriginSeq, events[^1].OriginSeq, Kite.Platform.SyncRules.Protocol, "0.12.0", 21, events, sig);
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> SendAsync(SyncNode node, SyncBatchDto batch)
    {
        var c = (await node.Link.MainClientAsync(TimeSpan.FromSeconds(30), CancellationToken.None))!.Value;
        using var http = c.Http;
        var r = await http.PostAsJsonAsync(c.SyncUrl + "/sync/v1/batches", batch, SyncWire.Json);
        var text = await r.Content.ReadAsStringAsync();
        return (r.StatusCode, text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone());
    }

    [PgFact]
    public async Task Repeats_gaps_and_late_batches_are_absorbed_a_branch_claiming_another_is_refused_and_newer_event_shapes_stop_at_the_gate()
    {
        await using var main = await SyncNode.StartAsync("HO", Pg!);
        await main.SetUpHeadOfficeAsync();
        using var hoOwner = await main.OwnerAsync();
        var cable = await ProductAsync(hoOwner, "USB-C cable", 5.000m);
        await using var b2 = await SyncNode.StartAsync("B02", Pg!);
        await b2.JoinAsync(main, "B02", "Sohar");
        await using var b3 = await SyncNode.StartAsync("B03", Pg!);
        await b3.JoinAsync(main, "B03", "Nizwa");
        using var o2 = await b2.OwnerAsync();
        await OpeningAsync(o2, b2.BranchId, cable, 100, 2.000m);
        var till = await TillAsync(b2, o2);
        for (var i = 0; i < 6; i++) await SellAsync(till.Pos, cable, 1, 5.000m);
        var total = await b2.ScalarAsync<long>("SELECT max(origin_seq) FROM sync.outbox");
        Assert.True(total >= 8, $"B02 has {total} events");

        // Out of order: the second half arrives first and is answered with the sequence head office expects; nothing is stored.
        var half = (int)(total / 2);
        var late = await BatchAsync(b2, half + 1, (int)total - half);
        var early = await BatchAsync(b2, 1, half);
        var (s1, a1) = await SendAsync(b2, late);
        Assert.Equal(HttpStatusCode.Conflict, s1);
        Assert.Equal("gap", a1.GetProperty("result").GetString());
        Assert.Equal(1, a1.GetProperty("expected").GetInt64());
        Assert.Equal(0, await main.ScalarAsync<long>($"SELECT count(*) FROM sync.inbox WHERE origin_server_id = '{b2.ServerId}'"));
        var (s2, a2) = await SendAsync(b2, early);
        Assert.Equal(HttpStatusCode.OK, s2);
        Assert.Equal(half, a2.GetProperty("ackedSeq").GetInt64());
        var (s3, _) = await SendAsync(b2, late);
        Assert.Equal(HttpStatusCode.OK, s3);
        // The same batch again, and a batch overlapping what is stored: acknowledged, stored once.
        var (s4, a4) = await SendAsync(b2, early);
        Assert.Equal("duplicate", a4.GetProperty("result").GetString());
        var (_, a5) = await SendAsync(b2, await BatchAsync(b2, 2, (int)total - 1));
        Assert.Equal("duplicate", a5.GetProperty("result").GetString());
        // Overlapping what is stored with one new event at the end: only the new one is added.
        await SellAsync(till.Pos, cable, 1, 5.000m);
        var grown = await b2.ScalarAsync<long>("SELECT max(origin_seq) FROM sync.outbox");
        var (_, a6) = await SendAsync(b2, await BatchAsync(b2, 2, (int)grown - 1));
        Assert.Equal("ok", a6.GetProperty("result").GetString());
        Assert.Equal(grown, a6.GetProperty("ackedSeq").GetInt64());
        Assert.Equal(grown, await main.ScalarAsync<long>($"SELECT count(*) FROM sync.inbox WHERE origin_server_id = '{b2.ServerId}'"));
        // The network delivers the agent's next batch twice: still once.
        for (var i = 0; i < 2; i++) await SellAsync(till.Pos, cable, 1, 5.000m);
        b2.Network.DuplicateNextBatches = 1;
        await b2.SyncAsync(main);
        Assert.Equal(await b2.ScalarAsync<long>("SELECT count(*) FROM sync.outbox"), await main.ScalarAsync<long>($"SELECT count(*) FROM sync.inbox WHERE origin_server_id = '{b2.ServerId}'"));
        Assert.True(await main.ScalarAsync<long>($"SELECT count(*) FROM sync.batch_log WHERE peer_server_id = '{b2.ServerId}' AND result = 'duplicate'") >= 2);
        Assert.Equal(9, await main.ScalarAsync<long>($"SELECT count(*) FROM sales.sale WHERE branch_id = '{b2.BranchId}'"));

        // Sohar's certificate sending an event that claims to be Nizwa's: refused, and head office is alerted.
        await SellAsync(till.Pos, cable, 1, 5.000m);
        var next = await main.ScalarAsync<long>($"SELECT max(origin_seq) FROM sync.inbox WHERE origin_server_id = '{b2.ServerId}'") + 1;
        var forged = await BatchAsync(b2, next, 1, e => e with { OriginBranchId = b3.BranchId });
        var (s6, _) = await SendAsync(b2, forged);
        Assert.Equal(HttpStatusCode.Forbidden, s6);
        Assert.Equal(1, await main.ScalarAsync<long>("SELECT count(*) FROM sync.conflict WHERE kind = 'security' AND status = 'open'"));
        // A batch whose payload was changed on the way fails its signature.
        var tampered = await BatchAsync(b2, next, 1);
        tampered = tampered with { Events = [tampered.Events[0] with { Payload = tampered.Events[0].Payload.Replace("5.000", "0.500"), PayloadSha256 = Kite.Identity.SyncCrypto.Sha256Hex(tampered.Events[0].Payload.Replace("5.000", "0.500")) }] };
        var (s7, b7) = await SendAsync(b2, tampered);
        Assert.Equal(HttpStatusCode.BadRequest, s7);
        Assert.Contains("SYN-003", b7.ToString(), StringComparison.Ordinal);

        // An event one shape older (a branch on the previous version) is converted and applied.
        // (A sale can be more than one transaction, so everything from here on is sent.)
        var last = await b2.ScalarAsync<long>("SELECT max(origin_seq) FROM sync.outbox");
        var older = await BatchAsync(b2, next, (int)(last - next + 1), e => e with { SchemaVersion = Kite.Platform.SyncRules.EventSchema - 1 });
        var (s8, _) = await SendAsync(b2, older);
        Assert.Equal(HttpStatusCode.OK, s8);
        await main.Applier.ApplyAllAsync(CancellationToken.None);
        Assert.Equal(0, await main.ScalarAsync<long>("SELECT count(*) FROM sync.inbox WHERE status <> 'applied'"));
        Assert.Equal(10, await main.ScalarAsync<long>($"SELECT count(*) FROM sales.sale WHERE branch_id = '{b2.BranchId}'"));

        // Head office on a newer shape than Sohar: Sohar stops applying at that event, keeps receiving, and says it needs an upgrade.
        // Its own sales still go up.
        await main.ExecAsync($$"""
            INSERT INTO sync.outbox (event_id, event_type, schema_version, aggregate_type, aggregate_id, aggregate_version, business_id, origin_server_id, occurred_at, payload, target_branches)
            VALUES (gen_random_uuid(), 'sync.changes', {{Kite.Platform.SyncRules.EventSchema + 1}}, 'transaction', gen_random_uuid(), 1, (SELECT id FROM core.business),
                    (SELECT id FROM core.server WHERE is_self), now(),
                    '{"rows":[{"t":"catalog.future_table","o":"i","r":{"id":"{{Guid.NewGuid()}}"},"c":["id"],"s":"1"}]}', ARRAY['{{b2.BranchId}}'::uuid])
            """);
        var later = await ProductAsync(hoOwner, "After the gate", 1.000m);
        await SellAsync(till.Pos, cable, 1, 5.000m);
        await b2.SyncAsync(main);
        Assert.Equal(0, await b2.ScalarAsync<long>($"SELECT count(*) FROM catalog.variant WHERE id = '{later.VariantId}'"));
        Assert.Equal(1, await b2.ScalarAsync<long>("SELECT count(*) FROM sync.conflict WHERE kind = 'version_gate' AND status = 'open'"));
        Assert.True(await b2.ScalarAsync<long>("SELECT count(*) FROM sync.inbox WHERE status = 'received'") >= 2, "later events are kept, waiting");
        Assert.Equal(11, await main.ScalarAsync<long>($"SELECT count(*) FROM sales.sale WHERE branch_id = '{b2.BranchId}'"));
        var status = await Ok(await o2.GetAsync("/api/v1/sync/status"));
        Assert.True(status.GetProperty("down").GetProperty("gateSeq").GetInt64() > 0);
    }

    [PgFact]
    public async Task A_head_office_restored_from_a_backup_gets_the_branch_events_again_and_a_branch_restored_from_a_backup_is_stopped_before_numbers_are_reused()
    {
        await using var main = await SyncNode.StartAsync("HO", Pg!);
        await main.SetUpHeadOfficeAsync();
        using var hoOwner = await main.OwnerAsync();
        var cable = await ProductAsync(hoOwner, "USB-C cable", 5.000m);
        await using var b2 = await SyncNode.StartAsync("B02", Pg!);
        await b2.JoinAsync(main, "B02", "Sohar");
        using var o2 = await b2.OwnerAsync();
        await OpeningAsync(o2, b2.BranchId, cable, 50, 2.000m);
        var till = await TillAsync(b2, o2);
        for (var i = 0; i < 4; i++) await SellAsync(till.Pos, cable, 1, 5.000m);
        await b2.SyncAsync(main);
        var all = await b2.ScalarAsync<long>("SELECT count(*) FROM sync.outbox");
        Assert.Equal(4, await main.ScalarAsync<long>($"SELECT count(*) FROM sales.sale WHERE branch_id = '{b2.BranchId}'"));

        // Two more sales reach head office, and then head office is restored from a backup taken before them: Sohar is told what
        // head office expects with its next batch, sends again from there, and nothing is doubled.
        var keep = all;
        for (var i = 0; i < 2; i++) await SellAsync(till.Pos, cable, 1, 5.000m);
        Assert.True(await b2.Agent.PushOnceAsync(CancellationToken.None) > 0);
        await main.ExecAsync($"""
            SET session_replication_role = replica;
            DELETE FROM sync.inbox WHERE origin_server_id = '{b2.ServerId}' AND origin_seq > {keep};
            UPDATE sync.peer_cursor SET last_acked_seq = {keep} WHERE peer_server_id = '{b2.ServerId}' AND direction = 'in';
            """);
        await SellAsync(till.Pos, cable, 1, 5.000m);
        await b2.SyncAsync(main);
        Assert.Equal(await b2.ScalarAsync<long>("SELECT count(*) FROM sync.outbox"), await main.ScalarAsync<long>($"SELECT count(*) FROM sync.inbox WHERE origin_server_id = '{b2.ServerId}'"));
        Assert.Equal(0, await main.ScalarAsync<long>("SELECT count(*) FROM sync.inbox WHERE status <> 'applied'"));
        Assert.Equal(7, await main.ScalarAsync<long>($"SELECT count(*) FROM sales.sale WHERE branch_id = '{b2.BranchId}'"));
        Assert.True(await main.ScalarAsync<long>($"SELECT count(*) FROM sync.batch_log WHERE peer_server_id = '{b2.ServerId}' AND result = 'gap'") >= 1);

        // Sohar is restored from an older backup and numbers its events again: head office holds other events under those
        // numbers, takes nothing, and both servers record it for the owner. Sohar stops sending rather than lose its sales.
        await b2.ExecAsync("UPDATE sync.peer_cursor SET last_acked_seq = 0 WHERE direction = 'out'");
        await main.ExecAsync($"""
            SET session_replication_role = replica;
            UPDATE sync.inbox SET event_id = gen_random_uuid() WHERE origin_server_id = '{b2.ServerId}' AND origin_seq = 1;
            """);
        var before = await main.ScalarAsync<long>($"SELECT count(*) FROM sync.inbox WHERE origin_server_id = '{b2.ServerId}'");
        var stopped = await Assert.ThrowsAnyAsync<Exception>(() => b2.Agent.SyncNowAsync(CancellationToken.None));
        Assert.Contains("restored from an older backup", stopped.Message, StringComparison.Ordinal);
        Assert.True(b2.Agent.Behind);
        Assert.Equal(1, await b2.ScalarAsync<long>("SELECT count(*) FROM sync.conflict WHERE kind = 'sequence' AND status = 'open'"));
        Assert.Equal(1, await main.ScalarAsync<long>($"SELECT count(*) FROM sync.conflict WHERE kind = 'sequence' AND status = 'open' AND origin_server_id = '{b2.ServerId}'"));
        Assert.Equal(before, await main.ScalarAsync<long>($"SELECT count(*) FROM sync.inbox WHERE origin_server_id = '{b2.ServerId}'"));
        var st = await Ok(await o2.GetAsync("/api/v1/sync/status"));
        Assert.True(st.GetProperty("link").GetProperty("behind").GetBoolean());
    }

    [PgFact]
    public async Task With_the_network_cut_a_branch_and_head_office_exchange_kitesync_files_with_the_same_checks_as_online()
    {
        await using var main = await SyncNode.StartAsync("HO", Pg!);
        await main.SetUpHeadOfficeAsync();
        using var hoOwner = await main.OwnerAsync();
        var cable = await ProductAsync(hoOwner, "USB-C cable", 5.000m);
        await using var b2 = await SyncNode.StartAsync("B02", Pg!);
        await b2.JoinAsync(main, "B02", "Sohar");
        using var o2 = await b2.OwnerAsync();
        await OpeningAsync(o2, b2.BranchId, cable, 100, 2.000m);
        var till = await TillAsync(b2, o2);
        await b2.SyncAsync(main);

        b2.Network.Cut = true;
        for (var i = 0; i < 4; i++) await SellAsync(till.Pos, cable, 1, 5.000m);
        var newItem = await ProductAsync(hoOwner, "Made while cut", 3.000m);
        await Assert.ThrowsAnyAsync<Exception>(() => b2.Agent.SyncNowAsync(CancellationToken.None));
        Assert.True(b2.Agent.Failures > 0);

        // The branch's file for head office.
        var up = await o2.PostAsync("/api/v1/sync/file/export", null);
        Assert.Equal(HttpStatusCode.OK, up.StatusCode);
        var upFile = await up.Content.ReadAsByteArrayAsync();
        Assert.Contains("to-head-office", up.Content.Headers.ContentDisposition?.FileName ?? "", StringComparison.Ordinal);
        // Not for this server.
        var wrong = await o2.PostAsync("/api/v1/sync/file/import", new ByteArrayContent(upFile));
        Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
        var imported = await Ok(await hoOwner.PostAsync("/api/v1/sync/file/import", new ByteArrayContent(upFile)));
        Assert.Equal("ok", imported.GetProperty("result").GetString());
        var again = await Ok(await hoOwner.PostAsync("/api/v1/sync/file/import", new ByteArrayContent(upFile)));
        Assert.Equal("duplicate", again.GetProperty("result").GetString());
        await main.Applier.ApplyAllAsync(CancellationToken.None);
        Assert.Equal(4, await main.ScalarAsync<long>($"SELECT count(*) FROM sales.sale WHERE branch_id = '{b2.BranchId}'"));
        // A file changed after it was made is refused.
        var bad = (byte[])upFile.Clone();
        bad[bad.Length / 2] ^= 0x20;
        var badRes = await hoOwner.PostAsync("/api/v1/sync/file/import", new ByteArrayContent(bad));
        Assert.Equal(HttpStatusCode.BadRequest, badRes.StatusCode);

        // Head office's file for the branch: its new item, and word that the branch's events are stored.
        var down = await hoOwner.PostAsync($"/api/v1/sync/file/export?serverId={b2.ServerId}", null);
        Assert.Equal(HttpStatusCode.OK, down.StatusCode);
        var downFile = await down.Content.ReadAsByteArrayAsync();
        await Ok(await o2.PostAsync("/api/v1/sync/file/import", new ByteArrayContent(downFile)));
        await b2.Applier.ApplyAllAsync(CancellationToken.None);
        Assert.Equal(1, await b2.ScalarAsync<long>($"SELECT count(*) FROM catalog.variant WHERE id = '{newItem.VariantId}'"));
        Assert.Equal(0, await b2.ScalarAsync<long>("SELECT count(*) FROM sync.outbox WHERE status = 'pending'"));

        // Back online, nothing is sent twice.
        b2.Network.Cut = false;
        await b2.SyncAsync(main);
        Assert.Equal(await b2.ScalarAsync<long>("SELECT count(*) FROM sync.outbox"), await main.ScalarAsync<long>($"SELECT count(*) FROM sync.inbox WHERE origin_server_id = '{b2.ServerId}'"));
        Assert.Equal(0, await main.ScalarAsync<long>("SELECT count(*) FROM sync.inbox WHERE status <> 'applied'"));
    }

    [PgFact]
    public async Task Concurrent_edits_merge_field_by_field_duplicate_customers_go_to_a_manager_failed_events_wait_for_a_retry_and_a_rebaseline_repairs_a_branch()
    {
        await using var main = await SyncNode.StartAsync("HO", Pg!);
        await main.SetUpHeadOfficeAsync();
        using var hoOwner = await main.OwnerAsync();
        var cable = await ProductAsync(hoOwner, "USB-C cable", 5.000m);
        await using var b2 = await SyncNode.StartAsync("B02", Pg!);
        await b2.JoinAsync(main, "B02", "Sohar");
        await using var b3 = await SyncNode.StartAsync("B03", Pg!);
        await b3.JoinAsync(main, "B03", "Nizwa");
        using var o2 = await b2.OwnerAsync();
        using var o3 = await b3.OwnerAsync();

        // The owner changes their password at Sohar while head office renames them: after sync both changes stand everywhere.
        var users = await Ok(await hoOwner.GetAsync("/api/v1/users"));
        var me = users.EnumerateArray().First(u => u.GetProperty("username").GetString() == KiteServerFixture.OwnerUsername);
        var meId = me.GetProperty("id").GetGuid();
        Assert.Equal(HttpStatusCode.NoContent, (await o2.PostAsJsonAsync("/api/v1/auth/password",
            new { currentPassword = KiteServerFixture.OwnerPassword, newPassword = "Sohar-Souq-2027!" })).StatusCode);
        await Ok(await hoOwner.PutAsJsonAsync($"/api/v1/users/{meId}", new
        {
            displayNameEn = "Owner (Head office)", displayNameAr = me.GetProperty("displayNameAr").GetString(), email = (string?)null, phone = (string?)null,
            preferredLanguage = "en", defaultBranchId = (Guid?)null, status = "active",
            roles = me.GetProperty("roles").EnumerateArray().Select(r => new { roleId = r.GetProperty("roleId").GetGuid(), branchId = r.GetProperty("branchId").ValueKind == JsonValueKind.Null ? (Guid?)null : r.GetProperty("branchId").GetGuid() }).ToList(),
            version = me.GetProperty("version").GetInt32(),
        }));
        await b2.SyncAsync(main);
        await b3.SyncAsync(main);
        await b2.SyncAsync(main);
        foreach (var node in new[] { main, b2, b3 })
        {
            Assert.Equal("Owner (Head office)", await node.ScalarAsync<string>($"SELECT display_name_en FROM iam.\"user\" WHERE id = '{meId}'"));
            Assert.NotNull(await node.TokenAsync(KiteServerFixture.OwnerUsername, "Sohar-Souq-2027!"));
        }
        // Sign-in details go only where a user works (18.x): Sohar's cashier is known at Sohar, not at Nizwa, until given a role there.
        var roles = await Ok(await hoOwner.GetAsync("/api/v1/roles"));
        var cashierRole = roles.EnumerateArray().First(r => r.GetProperty("code").GetString() == "cashier").GetProperty("id").GetGuid();
        var cashier = await Ok(await hoOwner.PostAsJsonAsync("/api/v1/users", new
        {
            username = "sohar.cashier", displayNameEn = "Sohar cashier", displayNameAr = "أمين صندوق صحار", temporaryPassword = "Sohar-Till-2027!", preferredLanguage = "en",
            defaultBranchId = b2.BranchId, roles = new[] { new { roleId = cashierRole, branchId = (Guid?)b2.BranchId } },
        }), HttpStatusCode.Created);
        var cashierId = cashier.GetProperty("id").GetGuid();
        await b2.SyncAsync(main);
        await b3.SyncAsync(main);
        Assert.Equal(1, await b2.ScalarAsync<long>($"SELECT count(*) FROM iam.\"user\" WHERE id = '{cashierId}'"));
        Assert.NotNull(await b2.TokenAsync("sohar.cashier", "Sohar-Till-2027!"));
        Assert.Equal(0, await b3.ScalarAsync<long>($"SELECT count(*) FROM iam.\"user\" WHERE id = '{cashierId}'"));
        var c1 = await Ok(await hoOwner.GetAsync("/api/v1/users"));
        var cu = c1.EnumerateArray().First(u => u.GetProperty("id").GetGuid() == cashierId);
        await Ok(await hoOwner.PutAsJsonAsync($"/api/v1/users/{cashierId}", new
        {
            displayNameEn = "Sohar cashier", displayNameAr = "أمين صندوق صحار", email = (string?)null, phone = (string?)null, preferredLanguage = "en", defaultBranchId = b2.BranchId,
            status = "active", roles = new[] { new { roleId = cashierRole, branchId = (Guid?)b2.BranchId }, new { roleId = cashierRole, branchId = (Guid?)b3.BranchId } },
            version = cu.GetProperty("version").GetInt32(),
        }));
        await b3.SyncAsync(main);
        Assert.Equal(1, await b3.ScalarAsync<long>($"SELECT count(*) FROM iam.\"user\" WHERE id = '{cashierId}'"));
        Assert.NotNull(await b3.TokenAsync("sohar.cashier", "Sohar-Till-2027!"));
        Assert.Equal(0, await main.ScalarAsync<long>("""
            SELECT count(*) FROM sync.outbox o, jsonb_array_elements(o.payload->'rows') x
             WHERE o.event_type = 'sync.changes' AND x->>'t' = 'iam.user' AND x::text ILIKE '%argon2%' AND x->'g' IS NULL
            """));

        // Head office's guard: a branch server does not edit head-office data.
        var guarded = await o2.PutAsJsonAsync($"/api/v1/users/{meId}", new { displayNameEn = "x" });
        Assert.Equal(HttpStatusCode.Conflict, guarded.StatusCode);
        Assert.Contains("SYN-005", await guarded.Content.ReadAsStringAsync(), StringComparison.Ordinal);

        // The same person registered at two branches while apart: head office proposes a merge and a manager decides.
        var c2 = await Ok(await o2.PostAsJsonAsync("/api/v1/customers", new { nameEn = "Salim Al Harthy", phone = "+96891234567" }), HttpStatusCode.Created);
        var c3 = await Ok(await o3.PostAsJsonAsync("/api/v1/customers", new { nameEn = "Salim Alharthi", phone = "+96891234567" }), HttpStatusCode.Created);
        Assert.StartsWith("C-B02-", c2.GetProperty("number").GetString(), StringComparison.Ordinal);
        Assert.StartsWith("C-B03-", c3.GetProperty("number").GetString(), StringComparison.Ordinal);
        await b2.SyncAsync(main);
        await b3.SyncAsync(main);
        var conflicts = await Ok(await hoOwner.GetAsync("/api/v1/sync/conflicts?status=open&kind=customer_duplicate"));
        var dup = Assert.Single(conflicts.EnumerateArray());
        Assert.Equal(c3.GetProperty("id").GetGuid(), dup.GetProperty("subjectId").GetGuid());
        await Ok(await hoOwner.PostAsJsonAsync($"/api/v1/sync/conflicts/{dup.GetProperty("id").GetGuid()}/resolve", new { action = "merge", note = "Same civil ID" }));
        var settled = await hoOwner.PostAsJsonAsync($"/api/v1/sync/conflicts/{dup.GetProperty("id").GetGuid()}/resolve", new { action = "merge" });
        Assert.Equal(HttpStatusCode.Conflict, settled.StatusCode);
        await b3.SyncAsync(main);
        Assert.Equal("merged", await b3.ScalarAsync<string>($"SELECT status FROM crm.customer WHERE id = '{c3.GetProperty("id").GetGuid()}'"));
        Assert.Equal(c2.GetProperty("id").GetGuid(), await b3.ScalarAsync<Guid>($"SELECT merged_into_id FROM crm.customer WHERE id = '{c3.GetProperty("id").GetGuid()}'"));

        // An event head office cannot apply is set aside, the rest of the stream goes on, and a retry fills it in.
        await OpeningAsync(o2, b2.BranchId, cable, 50, 2.000m);
        var till = await TillAsync(b2, o2, "Sohar-Souq-2027!");
        await b2.SyncAsync(main);
        await main.ExecAsync($"ALTER TABLE sales.sale ADD CONSTRAINT test_refuse_b02 CHECK (branch_id <> '{b2.BranchId}') NOT VALID");
        var sale = await SellAsync(till.Pos, cable, 1, 5.000m);
        var later = await Ok(await o2.PostAsJsonAsync("/api/v1/customers", new { nameEn = "After the failure", phone = "+96899887766" }), HttpStatusCode.Created);
        await b2.SyncAsync(main);
        Assert.Equal(1, await main.ScalarAsync<long>($"SELECT count(*) FROM crm.customer WHERE id = '{later.GetProperty("id").GetGuid()}'"));
        Assert.Equal(0, await main.ScalarAsync<long>($"SELECT count(*) FROM sales.sale WHERE branch_id = '{b2.BranchId}'"));
        var failed = Assert.Single((await Ok(await hoOwner.GetAsync("/api/v1/sync/conflicts?status=open&kind=failed_event"))).EnumerateArray());
        Assert.Contains("test_refuse_b02", failed.GetProperty("eventError").GetString(), StringComparison.Ordinal);
        Assert.Single((await Ok(await hoOwner.GetAsync("/api/v1/sync/events?status=failed"))).EnumerateArray());
        await main.ExecAsync("ALTER TABLE sales.sale DROP CONSTRAINT test_refuse_b02");
        await Ok(await hoOwner.PostAsJsonAsync($"/api/v1/sync/conflicts/{failed.GetProperty("id").GetGuid()}/resolve", new { action = "retry" }));
        await main.Applier.ApplyAllAsync(CancellationToken.None);
        Assert.Equal(1, await main.ScalarAsync<long>($"SELECT count(*) FROM sales.sale WHERE branch_id = '{b2.BranchId}'"));
        Assert.Equal(0, await main.ScalarAsync<long>("SELECT count(*) FROM sync.inbox WHERE status <> 'applied'"));
        Assert.Equal(await b2.ScalarAsync<decimal>($"SELECT sum(value) FROM inv.stock_movement WHERE branch_id = '{b2.BranchId}'"),
                     await main.ScalarAsync<decimal>($"SELECT sum(value) FROM inv.stock_movement WHERE branch_id = '{b2.BranchId}'"));
        Assert.Equal(sale.GetProperty("id").GetGuid(), await main.ScalarAsync<Guid>($"SELECT id FROM sales.sale WHERE branch_id = '{b2.BranchId}'"));

        // A branch whose head-office data was damaged by hand takes a fresh copy: missing rows come back, stray rows go.
        var before = await main.ScalarAsync<long>("SELECT count(*) FROM iam.role_permission");
        await b2.ExecAsync("DELETE FROM iam.role_permission WHERE ctid IN (SELECT ctid FROM iam.role_permission LIMIT 3)");
        await b2.ExecAsync("""
            INSERT INTO iam.role_permission (role_id, permission_code)
            SELECT r.id, p.code FROM iam.role r CROSS JOIN iam.permission p
             WHERE NOT EXISTS (SELECT 1 FROM iam.role_permission x WHERE x.role_id = r.id AND x.permission_code = p.code) LIMIT 1
            """);
        Assert.NotEqual(before, await b2.ScalarAsync<long>("SELECT count(*) FROM iam.role_permission"));
        using var o2b = b2.Client(await b2.TokenAsync(KiteServerFixture.OwnerUsername, "Sohar-Souq-2027!"));
        var rebased = await Ok(await o2b.PostAsync("/api/v1/sync/rebaseline", null));
        output.WriteLine($"re-baseline: {rebased}");
        Assert.True(rebased.GetProperty("tables").GetInt32() > 20);
        Assert.Equal(before, await b2.ScalarAsync<long>("SELECT count(*) FROM iam.role_permission"));
        Assert.Equal(0, await b2.ScalarAsync<long>("""
            SELECT count(*) FROM iam.role_permission x WHERE NOT EXISTS (SELECT 1 FROM iam.role_permission y WHERE y.role_id = x.role_id AND y.permission_code = x.permission_code)
            """));
        // Its own sales and customers are untouched.
        Assert.Equal(1, await b2.ScalarAsync<long>($"SELECT count(*) FROM sales.sale WHERE branch_id = '{b2.BranchId}'"));
        Assert.Equal(0, await b2.ScalarAsync<long>("SELECT count(*) FROM device.check_units()"));
        Assert.Equal(0, await b2.ScalarAsync<long>("SELECT count(*) FROM inv.check_balances()"));
    }
}
