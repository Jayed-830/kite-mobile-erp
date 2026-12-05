using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;
using Xunit.Abstractions;
using static Kite.IntegrationTests.NodeOps;

namespace Kite.IntegrationTests;

/// <summary>
/// Phase 12 exit gate (blueprint 25, row 12): "All sync and conflict scenarios in 23.2 pass". Test table (23.2) rows covered here, with
/// real servers each on its own database, talking over the branch link with their own certificates:
///  - Multi-branch: three branch servers and head office trade at once and transfer stock in a ring; head office's consolidated figures
///    are the sum of the branches'.
///  - Offline sales / branch internet outage: the link is cut, every branch keeps selling, receiving and sending transfers; when it is
///    restored everything reaches head office once: nothing duplicated, nothing lost.
///  - IMEI duplication: the same IMEI received at two branches while both are offline: after reconnecting both units are on hold and
///    a conflict is open at head office.
///  - Accounting reconciliation: every server's daily ledger check is clean after all of it, each branch's books at head office are the
///    branch's own, and interbranch receivables equal payables across the business.
/// The other synchronisation rows (repeats, gaps, out of order, one version behind, version gate, file transport, a branch claiming
/// another, failed events, re-baseline) are in <see cref="Phase12Tests"/>.
/// Volume: KITE_P12_SALES sales per branch while offline (default 30). KITE_P12_REPORT: path for a JSON report.
/// </summary>
public sealed class Phase12ExitGateTests(ITestOutputHelper output)
{
    private static string? Pg => Environment.GetEnvironmentVariable("KITE_TEST_PG");

    private sealed record Shop(SyncNode Node, HttpClient Owner, Till Till, string[] Phones);

    [PgFact]
    public async Task Three_branch_servers_trade_and_transfer_offline_and_after_reconnecting_head_office_holds_exactly_their_books()
    {
        var salesPer = int.TryParse(Environment.GetEnvironmentVariable("KITE_P12_SALES"), out var n) && n > 0 ? n : 30;
        var clock = Stopwatch.StartNew();
        var problems = new List<string>();

        await using var main = await SyncNode.StartAsync("HO", Pg!);
        await main.SetUpHeadOfficeAsync();
        using var hoOwner = await main.OwnerAsync();
        var cable = await ProductAsync(hoOwner, "USB-C cable", 5.000m);
        var case_ = await ProductAsync(hoOwner, "Phone case", 3.000m);
        var phone = await ProductAsync(hoOwner, "Galaxy A55", 199.000m, "device", "imei");
        await OpeningAsync(hoOwner, main.BranchId, cable, 100, 2.000m);
        var hoTill = await TillAsync(main, hoOwner);

        var shops = new List<Shop>();
        foreach (var (code, name) in new[] { ("B02", "Sohar"), ("B03", "Nizwa"), ("B04", "Sur") })
        {
            var node = await SyncNode.StartAsync(code, Pg!);
            await node.JoinAsync(main, code, name);
            var owner = await node.OwnerAsync();
            await OpeningAsync(owner, node.BranchId, cable, 300, 2.000m);
            await OpeningAsync(owner, node.BranchId, case_, 300, 1.000m);
            var phones = await PhonesAsync(owner, node.BranchId, phone, 150.000m, 3);
            shops.Add(new Shop(node, owner, await TillAsync(node, owner), phones));
        }
        try
        {
            foreach (var s in shops) { await s.Node.Link.HeartbeatOnceAsync(CancellationToken.None); await s.Node.SyncAsync(main); }
            var setUp = clock.Elapsed;

            // ---------------------------------------------------------------- the link is cut everywhere
            foreach (var s in shops) s.Node.Network.Cut = true;
            var dupImei = DeviceKit.Imei();
            var transfers = new List<(Guid Id, Shop From, Shop To, string Imei)>();
            var offlineStarted = clock.Elapsed;
            for (var i = 0; i < shops.Count; i++)
            {
                var s = shops[i];
                var to = shops[(i + 1) % shops.Count];
                for (var k = 0; k < salesPer; k++)
                {
                    var item = k % 2 == 0 ? cable : case_;
                    var qty = 1 + k % 3;
                    await SellAsync(s.Till.Pos, item, qty, qty * (item == cable ? 5.000m : 3.000m));
                }
                // Ten cables and a phone to the next branch in the ring.
                var tid = Guid.CreateVersion7();
                await Ok(await s.Owner.PostAsJsonAsync("/api/v1/transfers", new { id = tid, toBranchId = to.Node.BranchId, lines = new[] { new { variantId = cable.VariantId, qty = 10m } }, scans = new[] { s.Phones[0] } }));
                transfers.Add((tid, s, to, s.Phones[0]));
                await Assert.ThrowsAnyAsync<Exception>(() => s.Node.Agent.SyncNowAsync(CancellationToken.None));
            }
            // The same IMEI received at Sohar and at Nizwa while both are offline.
            await PhonesAsync(shops[0].Owner, shops[0].Node.BranchId, phone, 140.000m, 1, [dupImei]);
            await PhonesAsync(shops[1].Owner, shops[1].Node.BranchId, phone, 140.000m, 1, [dupImei]);
            // Head office keeps working too: its own sales and a new product.
            for (var k = 0; k < Math.Max(1, salesPer / 3); k++) await SellAsync(hoTill.Pos, cable, 1, 5.000m);
            var offlineItem = await ProductAsync(hoOwner, "Added while the branches were offline", 7.000m);
            var offlineTime = clock.Elapsed - offlineStarted;
            foreach (var s in shops)
                Assert.True(await s.Node.ScalarAsync<long>("SELECT count(*) FROM sync.outbox WHERE status = 'pending'") > salesPer, $"{s.Node.BranchCode} queued its work");

            // ---------------------------------------------------------------- the link is restored
            var reconnectStarted = clock.Elapsed;
            foreach (var s in shops) s.Node.Network.Cut = false;
            for (var round = 0; round < 2; round++)
                foreach (var s in shops) { await s.Node.SyncAsync(main); await s.Node.Link.HeartbeatOnceAsync(CancellationToken.None); }
            var catchUp = clock.Elapsed - reconnectStarted;

            // Each branch receives what was sent to it: nine of the ten cables arrived; the tenth was broken there.
            foreach (var (id, from, to, imei) in transfers)
            {
                var d = await Ok(await to.Owner.GetAsync($"/api/v1/transfers/{id}"));
                Assert.True(d.GetProperty("canReceive").GetBoolean(), $"{to.Node.BranchCode} can receive {from.Node.BranchCode}'s transfer");
                var cableLine = d.GetProperty("lines").EnumerateArray().Single(l => l.GetProperty("deviceUnitId").ValueKind == JsonValueKind.Null).GetProperty("id").GetGuid();
                await Ok(await to.Owner.PostAsJsonAsync($"/api/v1/transfers/{id}/receive", new { id = Guid.CreateVersion7(), lines = new[] { new { lineId = cableLine, qty = 9m } }, scans = new[] { imei }, final = true }));
                await Ok(await to.Owner.PostAsJsonAsync($"/api/v1/transfers/{id}/write-off", new { id = Guid.CreateVersion7(), lineId = cableLine, qty = 1m, side = "receiver", reason = "Broken on arrival" }));
            }
            for (var round = 0; round < 3; round++)
                foreach (var s in shops) { await s.Node.SyncAsync(main); await s.Node.Link.HeartbeatOnceAsync(CancellationToken.None); }
            await main.Applier.ApplyAllAsync(CancellationToken.None);

            // ---------------------------------------------------------------- nothing lost, nothing twice
            var report = new List<object>();
            foreach (var s in shops)
            {
                var b = s.Node;
                var sent = await b.ScalarAsync<long>("SELECT count(*) FROM sync.outbox");
                var stored = await main.ScalarAsync<long>($"SELECT count(*) FROM sync.inbox WHERE origin_server_id = '{b.ServerId}'");
                if (sent != stored) problems.Add($"{b.BranchCode}: sent {sent} events, head office stored {stored}");
                if (await b.ScalarAsync<long>("SELECT count(*) FROM sync.outbox WHERE status = 'pending'") != 0) problems.Add($"{b.BranchCode}: events still pending");
                if (await b.ScalarAsync<long>("SELECT count(*) FROM sync.inbox WHERE status <> 'applied'") != 0) problems.Add($"{b.BranchCode}: head office events not applied");
                var own = await b.ScalarAsync<long>($"SELECT count(*) FROM sales.sale WHERE branch_id = '{b.BranchId}'");
                var copies = await main.ScalarAsync<long>($"SELECT count(*) FROM sales.sale WHERE branch_id = '{b.BranchId}'");
                var distinct = await main.ScalarAsync<long>($"SELECT count(DISTINCT number) FROM sales.sale WHERE branch_id = '{b.BranchId}'");
                if (own != salesPer) problems.Add($"{b.BranchCode}: {own} sales, expected {salesPer}");
                if (copies != own || distinct != own) problems.Add($"{b.BranchCode}: head office has {copies} sales ({distinct} numbers), the branch {own}");
                var ownTotal = await b.ScalarAsync<decimal>($"SELECT coalesce(sum(gross_total), 0) FROM sales.sale WHERE branch_id = '{b.BranchId}'");
                var hoTotal = await main.ScalarAsync<decimal>($"SELECT coalesce(sum(gross_total), 0) FROM sales.sale WHERE branch_id = '{b.BranchId}'");
                if (ownTotal != hoTotal) problems.Add($"{b.BranchCode}: sales {ownTotal} at the branch, {hoTotal} at head office");
                var books = JsonSerializer.Serialize(await Phase12Tests.BooksAsync(b, b.BranchId));
                if (books != JsonSerializer.Serialize(await Phase12Tests.BooksAsync(main, b.BranchId))) problems.Add($"{b.BranchCode}: head office's copy of its books differs");
                var stockSql = $"SELECT variant_id, qty, value FROM inv.stock_balance WHERE branch_id = '{b.BranchId}' ORDER BY variant_id, warehouse_id";
                if (JsonSerializer.Serialize(await b.RowsAsync(stockSql)) != JsonSerializer.Serialize(await main.RowsAsync(stockSql))) problems.Add($"{b.BranchCode}: stock differs at head office");
                if (await b.ScalarAsync<long>("SELECT count(*) FROM device.check_units()") != 0) problems.Add($"{b.BranchCode}: device check");
                if (await b.ScalarAsync<long>("SELECT count(*) FROM inv.check_balances()") != 0) problems.Add($"{b.BranchCode}: stock check");
                if (await b.ScalarAsync<long>($"SELECT count(*) FROM catalog.variant WHERE id = '{offlineItem.VariantId}'") != 1) problems.Add($"{b.BranchCode}: missing head office's new item");
                foreach (var f in await PurchKit.ReconcileAsync(s.Owner)) problems.Add($"{b.BranchCode} ledger check: {f}");
                report.Add(new { branch = b.BranchCode, sales = own, salesTotal = ownTotal, eventsSent = sent, eventsStoredAtHeadOffice = stored });
            }
            if (await main.ScalarAsync<long>("SELECT count(*) FROM sync.inbox WHERE status <> 'applied'") != 0) problems.Add("head office: events not applied");
            if (await main.ScalarAsync<long>("SELECT count(*) FROM sync.conflict WHERE kind IN ('failed_event','security','sequence','version_gate')") != 0) problems.Add("head office: sync problems recorded");
            if (await main.ScalarAsync<long>("SELECT count(*) FROM device.check_units()") != 0) problems.Add("head office: device check");
            if (await main.ScalarAsync<long>("SELECT count(*) FROM inv.check_balances()") != 0) problems.Add("head office: stock check");
            foreach (var f in await PurchKit.ReconcileAsync(hoOwner)) problems.Add($"head office ledger check: {f}");

            // Transfers: closed at both ends, nothing left in transit, interbranch eliminates across the business.
            foreach (var (id, from, to, imei) in transfers)
            {
                foreach (var node in new[] { from.Node, to.Node, main })
                {
                    var st = await node.ScalarAsync<string>($"SELECT status FROM inv.transfer WHERE id = '{id}'");
                    if (st != "closed") problems.Add($"transfer {from.Node.BranchCode}→{to.Node.BranchCode} is {st ?? "missing"} at {node.BranchCode}");
                }
                var where = await to.Node.ScalarAsync<string>($"SELECT status FROM device.device_unit WHERE id = (SELECT device_unit_id FROM device.imei_registry WHERE value = '{imei}')");
                if (where != "in_stock") problems.Add($"phone {imei} is {where} at {to.Node.BranchCode}");
            }
            foreach (var s in shops)
                if (await Phase12Tests.BalanceAsync(main, s.Node.BranchId, "1450") != 0m) problems.Add($"{s.Node.BranchCode}: goods still in transit");
            var interbranch = await main.ScalarAsync<decimal>("""
                SELECT coalesce(sum(l.debit - l.credit), 0) FROM acct.journal_line l JOIN acct.account a ON a.id = l.account_id WHERE a.code IN ('1310','2500')
                """);
            if (interbranch != 0m) problems.Add($"interbranch does not eliminate: {interbranch}");

            // Consolidated = the sum of the branches: head office's figures for all branches equal each server's own.
            var consolidatedSales = await main.ScalarAsync<decimal>("SELECT coalesce(sum(gross_total), 0) FROM sales.sale");
            var sumOfBranches = await main.ScalarAsync<decimal>($"SELECT coalesce(sum(gross_total), 0) FROM sales.sale WHERE branch_id = '{main.BranchId}'");
            foreach (var s in shops) sumOfBranches += await s.Node.ScalarAsync<decimal>($"SELECT coalesce(sum(gross_total), 0) FROM sales.sale WHERE branch_id = '{s.Node.BranchId}'");
            if (consolidatedSales != sumOfBranches) problems.Add($"consolidated sales {consolidatedSales} ≠ sum of branches {sumOfBranches}");
            const string TbSql = """
                SELECT a.code, sum(l.debit) - sum(l.credit) AS net FROM acct.journal_line l JOIN acct.account a ON a.id = l.account_id {0} GROUP BY a.code ORDER BY a.code
                """;
            var consolidated = (await main.RowsAsync(string.Format(System.Globalization.CultureInfo.InvariantCulture, TbSql, ""))).ToDictionary(r => (string)r["code"]!, r => (decimal)r["net"]!);
            var summed = (await main.RowsAsync(string.Format(System.Globalization.CultureInfo.InvariantCulture, TbSql, $"WHERE l.branch_id = '{main.BranchId}' OR l.branch_id IS NULL"))).ToDictionary(r => (string)r["code"]!, r => (decimal)r["net"]!);
            foreach (var s in shops)
                foreach (var r in await s.Node.RowsAsync(string.Format(System.Globalization.CultureInfo.InvariantCulture, TbSql, $"WHERE l.branch_id = '{s.Node.BranchId}'")))
                    summed[(string)r["code"]!] = summed.GetValueOrDefault((string)r["code"]!) + (decimal)r["net"]!;
            foreach (var code in consolidated.Keys.Union(summed.Keys))
                if (consolidated.GetValueOrDefault(code) != summed.GetValueOrDefault(code))
                    problems.Add($"account {code}: consolidated {consolidated.GetValueOrDefault(code)} ≠ sum of branches {summed.GetValueOrDefault(code)}");
            if (consolidated.Values.Sum() != 0m) problems.Add($"consolidated trial balance is out by {consolidated.Values.Sum()}");

            // The duplicate IMEI: both phones on hold, one conflict at head office.
            var dupConflicts = await main.ScalarAsync<long>($"SELECT count(*) FROM device.imei_conflict WHERE value = '{dupImei}' AND status = 'open'");
            if (dupConflicts < 1) problems.Add($"no open IMEI conflict for {dupImei}");
            foreach (var s in shops.Take(2))
            {
                var st = await s.Node.ScalarAsync<string>($"SELECT status FROM device.device_unit WHERE id = (SELECT device_unit_id FROM device.imei_registry WHERE value = '{dupImei}')");
                if (st != "quarantined") problems.Add($"duplicate IMEI at {s.Node.BranchCode} is {st}");
            }

            var result = new
            {
                phase = 12, salesPerBranch = salesPer, branches = report, headOfficeSales = await main.ScalarAsync<long>($"SELECT count(*) FROM sales.sale WHERE branch_id = '{main.BranchId}'"),
                consolidatedSales, sumOfBranches, interbranch, transfers = transfers.Count, duplicateImeiConflicts = dupConflicts,
                seconds = new { setUp = Math.Round(setUp.TotalSeconds, 1), offlineTrading = Math.Round(offlineTime.TotalSeconds, 1), catchUp = Math.Round(catchUp.TotalSeconds, 1), total = Math.Round(clock.Elapsed.TotalSeconds, 1) },
                problems,
            };
            var json = JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true });
            output.WriteLine(json);
            if (Environment.GetEnvironmentVariable("KITE_P12_REPORT") is { Length: > 0 } path) await File.WriteAllTextAsync(path, json);
            Assert.True(problems.Count == 0, string.Join("\n", problems));
        }
        finally
        {
            foreach (var s in shops) { s.Owner.Dispose(); s.Till.Pos.Dispose(); await s.Node.DisposeAsync(); }
        }
    }
}
