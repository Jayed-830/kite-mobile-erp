using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using Xunit;
using Xunit.Abstractions;
using static Kite.IntegrationTests.NodeOps;

namespace Kite.IntegrationTests;

/// <summary>
/// Phase 13 exit gate (blueprint 25, row 13): "Consolidated reports equal sum of branches with as-of times". With real servers, each on its own
/// database: head office and three branch servers trade (accessories, new phones, a return, an expense) and sync. Then, for every report in
/// the catalogue:
///  - at head office, the totals over all branches equal the sum of each branch's totals (23.2 "consolidated figures equal the sum of branches");
///  - head office's report for each branch equals that branch server's own report;
///  - every report says per branch how current it is: live for head office's own branch, the sync position for the others.
/// Then one branch is cut off and keeps selling: head office's figures for it stay as they were, its "data as of" stays before the new sales,
/// and the branch's own report has them. When the link is back, head office has them too and the time moves on.
/// Volume: KITE_P13_SALES sales per branch (default 12). KITE_P13_REPORT: path for a JSON report.
/// </summary>
public sealed class Phase13ExitGateTests(ITestOutputHelper output)
{
    private static string? Pg => Environment.GetEnvironmentVariable("KITE_TEST_PG");

    private sealed record Shop(SyncNode Node, HttpClient Owner, Till Till);

    private static async Task<Dictionary<string, decimal>> TotalsAsync(HttpClient c, string id, string from, string to, Guid? branch = null) =>
        Phase13Tests.Totals(await Ok(await c.GetAsync(Phase13Tests.Query(id, from, to, branch))));

    private static async Task<List<JsonElement>> AsOfAsync(HttpClient c) =>
        (await Ok(await c.GetAsync("/api/v1/reports/as-of"))).EnumerateArray().ToList();

    private static async Task SyncAllAsync(SyncNode main, IEnumerable<Shop> shops)
    {
        for (var round = 0; round < 2; round++)
            foreach (var s in shops) { await s.Node.SyncAsync(main); await s.Node.Link.HeartbeatOnceAsync(CancellationToken.None); }
        await main.Applier.ApplyAllAsync(CancellationToken.None);
    }

    [PgFact]
    public async Task Consolidated_reports_equal_the_sum_of_the_branches_and_each_branch_servers_own_with_honest_as_of_times()
    {
        var salesPer = int.TryParse(Environment.GetEnvironmentVariable("KITE_P13_SALES"), out var n) && n > 0 ? n : 12;
        var clock = Stopwatch.StartNew();
        var problems = new List<string>();

        await using var main = await SyncNode.StartAsync("HO", Pg!);
        await main.SetUpHeadOfficeAsync();
        using var hoOwner = await main.OwnerAsync();
        await Phase13Tests.EnableAllAsync(hoOwner);
        var cable = await ProductAsync(hoOwner, "USB-C cable", 5.000m);
        var case_ = await ProductAsync(hoOwner, "Phone case", 3.000m);
        var phone = await ProductAsync(hoOwner, "Galaxy A55", 199.000m, "device", "imei");
        await OpeningAsync(hoOwner, main.BranchId, cable, 100, 2.000m);
        var hoTill = await TillAsync(main, hoOwner);
        var rent = await PurchKit.AccountIdAsync(hoOwner, "6100");
        var vat = (await hoOwner.GetFromJsonAsync<JsonElement>("/api/v1/tax/codes")).EnumerateArray().Single(c => c.GetProperty("code").GetString() == "VAT-STD").GetProperty("id").GetGuid();

        var shops = new List<Shop>();
        foreach (var (code, name) in new[] { ("B02", "Sohar"), ("B03", "Nizwa"), ("B04", "Sur") })
        {
            var node = await SyncNode.StartAsync(code, Pg!);
            await node.JoinAsync(main, code, name);
            shops.Add(new Shop(node, await node.OwnerAsync(), null!));
        }
        try
        {
            for (var i = 0; i < shops.Count; i++)
            {
                var s = shops[i];
                await OpeningAsync(s.Owner, s.Node.BranchId, cable, 200, 2.000m);
                await OpeningAsync(s.Owner, s.Node.BranchId, case_, 200, 1.000m);
                var imeis = await PhonesAsync(s.Owner, s.Node.BranchId, phone, 150.000m, 2);
                var till = await TillAsync(s.Node, s.Owner);
                shops[i] = s with { Till = till };
                // Accessories, a new phone, a cable taken back, and the rent.
                var first = Guid.CreateVersion7();
                for (var k = 0; k < salesPer; k++)
                {
                    var item = k % 2 == 0 ? cable : case_;
                    var qty = 1 + (k + i) % 3;
                    await SellAsync(till.Pos, item, qty, qty * (item == cable ? 5.000m : 3.000m), k == 0 ? first : null);
                }
                var unit = (await Ok(await s.Owner.GetAsync($"/api/v1/devices/lookup/{imeis[0]}"))).GetProperty("id").GetGuid();
                await Ok(await till.Pos.PostAsJsonAsync($"/api/v1/sales/{Guid.CreateVersion7()}/complete", new
                {
                    lines = new[] { new { variantId = phone.VariantId, qty = 1m, deviceUnitId = unit } },
                    payments = new[] { new { method = "cash", amount = 199.000m, tendered = (decimal?)null } },
                }));
                var sale = await s.Owner.GetFromJsonAsync<JsonElement>($"/api/v1/sales/{first}");
                await Ok(await till.Pos.PostAsJsonAsync($"/api/v1/sales/{first}/return", new
                {
                    id = Guid.CreateVersion7(), reason = "faulty", lines = new[] { new { lineId = sale.GetProperty("lines")[0].GetProperty("id").GetGuid(), qty = 1m, restock = true } },
                    refunds = new[] { new { method = "cash", amount = 5.000m, tendered = (decimal?)null } },
                }));
                await Ok(await PurchKit.ExpenseRawAsync(s.Owner, s.Node.BranchId, rent, 100.000m + 10 * i, taxCode: vat));
            }
            for (var k = 0; k < Math.Max(1, salesPer / 2); k++) await SellAsync(hoTill.Pos, cable, 1, 5.000m);
            await SyncAllAsync(main, shops);
            var traded = clock.Elapsed;

            var today = await main.ScalarAsync<string>("SELECT (now() AT TIME ZONE 'Asia/Muscat')::date::text");
            var monthStart = today[..8] + "01";

            // ---------------------------------------------------------------- 1. consolidated = the sum of the branches, for every report
            problems.AddRange((await Phase13Tests.SumOfBranchesAsync(hoOwner, monthStart, today)).Select(p => "head office: " + p));

            // ---------------------------------------------------------------- 2. head office's report of a branch = the branch server's own
            var compared = 0;
            foreach (var s in shops)
                foreach (var id in Phase13Tests.Reports)
                {
                    var ho = await TotalsAsync(hoOwner, id, monthStart, today, s.Node.BranchId);
                    var own = await TotalsAsync(s.Owner, id, monthStart, today, s.Node.BranchId);
                    foreach (var k in ho.Keys.Union(own.Keys).Where(k => k != "b_none"))
                        if (ho.GetValueOrDefault(k) != own.GetValueOrDefault(k))
                            problems.Add($"{s.Node.BranchCode} {id}.{k}: head office {ho.GetValueOrDefault(k)}, the branch server {own.GetValueOrDefault(k)}");
                    compared++;
                }
            // The figures are the documents': each branch's sales as the branch holds them.
            foreach (var s in shops)
            {
                var net = await s.Node.ScalarAsync<decimal>($"""
                    SELECT sum(CASE WHEN x.doc_type = 'credit_note' THEN -l.net_amount ELSE l.net_amount END) FROM sales.sale x JOIN sales.sale_line l ON l.sale_id = x.id
                     WHERE x.branch_id = '{s.Node.BranchId}'
                    """);
                var reported = (await TotalsAsync(hoOwner, "sales-summary", monthStart, today, s.Node.BranchId))["net"];
                if (net != reported) problems.Add($"{s.Node.BranchCode}: sales {net} at the branch, head office's report {reported}");
            }

            // ---------------------------------------------------------------- 3. "data as of"
            var asOf = await AsOfAsync(hoOwner);
            var hoBranch = asOf.Single(a => a.GetProperty("branchId").GetGuid() == main.BranchId);
            if (!hoBranch.GetProperty("live").GetBoolean()) problems.Add("head office's own branch is not live");
            var asOfReport = new List<object>();
            foreach (var s in shops)
            {
                var a = asOf.Single(x => x.GetProperty("branchId").GetGuid() == s.Node.BranchId);
                var lastSale = await s.Node.ScalarAsync<DateTime>($"SELECT max(occurred_at) FROM sync.outbox WHERE origin_server_id = '{s.Node.ServerId}'");
                var at = a.GetProperty("asOf").ValueKind == JsonValueKind.Null ? (DateTimeOffset?)null : a.GetProperty("asOf").GetDateTimeOffset();
                if (a.GetProperty("live").GetBoolean()) problems.Add($"{s.Node.BranchCode} is shown live at head office");
                if (at is null || at.Value < SyncStoreUtc(lastSale)) problems.Add($"{s.Node.BranchCode}: as of {at}, but its last change at {lastSale:O} is at head office");
                if (at > DateTimeOffset.UtcNow) problems.Add($"{s.Node.BranchCode}: as of {at}, later than now");
                var ownAsOf = (await AsOfAsync(s.Owner)).Single();
                if (!ownAsOf.GetProperty("live").GetBoolean() || ownAsOf.GetProperty("branchId").GetGuid() != s.Node.BranchId) problems.Add($"{s.Node.BranchCode}: its own server is not live for it");
                asOfReport.Add(new { branch = s.Node.BranchCode, asOf = at, lastChange = SyncStoreUtc(lastSale) });
            }

            // ---------------------------------------------------------------- 4. a branch cut off keeps selling: head office stays honest
            var cut = shops[0];
            var beforeHo = await TotalsAsync(hoOwner, "sales-summary", monthStart, today, cut.Node.BranchId);
            var beforeOwn = await TotalsAsync(cut.Owner, "sales-summary", monthStart, today, cut.Node.BranchId);
            var asOfBefore = (await AsOfAsync(hoOwner)).Single(x => x.GetProperty("branchId").GetGuid() == cut.Node.BranchId).GetProperty("asOf").GetDateTimeOffset();
            cut.Node.Network.Cut = true;
            await Task.Delay(50);
            var cutAt = DateTimeOffset.UtcNow;
            for (var k = 0; k < 3; k++) await SellAsync(cut.Till.Pos, cable, 2, 10.000m);
            await Assert.ThrowsAnyAsync<Exception>(() => cut.Node.Agent.SyncNowAsync(CancellationToken.None));
            try { await cut.Node.Link.HeartbeatOnceAsync(CancellationToken.None); } catch (Exception e) when (e is not OutOfMemoryException) { output.WriteLine("heartbeat while cut: " + e.Message); }
            var duringHo = await TotalsAsync(hoOwner, "sales-summary", monthStart, today, cut.Node.BranchId);
            var duringOwn = await TotalsAsync(cut.Owner, "sales-summary", monthStart, today, cut.Node.BranchId);
            var asOfDuring = (await AsOfAsync(hoOwner)).Single(x => x.GetProperty("branchId").GetGuid() == cut.Node.BranchId).GetProperty("asOf").GetDateTimeOffset();
            if (duringHo["net"] != beforeHo["net"]) problems.Add($"cut off: head office's figures for {cut.Node.BranchCode} changed without a sync");
            if (duringOwn["invoices"] != beforeOwn["invoices"] + 3) problems.Add($"cut off: the branch's own report has {duringOwn["invoices"]} invoices, expected {beforeOwn["invoices"] + 3}");
            if (asOfDuring != asOfBefore || asOfDuring >= cutAt) problems.Add($"cut off: head office says {cut.Node.BranchCode} is as of {asOfDuring:O}, the sales started at {cutAt:O}");
            // The consolidated report says so too: the branch's line carries the earlier time.
            var consolidated = await Ok(await hoOwner.GetAsync(Phase13Tests.Query("sales-summary", monthStart, today)));
            var line = consolidated.GetProperty("asOf").EnumerateArray().Single(x => x.GetProperty("branchId").GetGuid() == cut.Node.BranchId);
            if (line.GetProperty("asOf").GetDateTimeOffset() >= cutAt) problems.Add("cut off: the consolidated report does not show the branch's earlier time");

            // ---------------------------------------------------------------- 5. the link is back: head office catches up and the time moves on
            cut.Node.Network.Cut = false;
            await SyncAllAsync(main, shops);
            var afterHo = await TotalsAsync(hoOwner, "sales-summary", monthStart, today, cut.Node.BranchId);
            var afterOwn = await TotalsAsync(cut.Owner, "sales-summary", monthStart, today, cut.Node.BranchId);
            var asOfAfter = (await AsOfAsync(hoOwner)).Single(x => x.GetProperty("branchId").GetGuid() == cut.Node.BranchId).GetProperty("asOf").GetDateTimeOffset();
            foreach (var k in afterOwn.Keys)
                if (afterHo.GetValueOrDefault(k) != afterOwn[k]) problems.Add($"after reconnecting: {k} {afterHo.GetValueOrDefault(k)} at head office, {afterOwn[k]} at the branch");
            if (asOfAfter <= cutAt) problems.Add($"after reconnecting: still as of {asOfAfter:O}");
            problems.AddRange((await Phase13Tests.SumOfBranchesAsync(hoOwner, monthStart, today, ["sales-summary", "sales-by-category", "net-profit", "consolidated-accounting"]))
                .Select(p => "after reconnecting: " + p));
            // The read models match their sources on every server.
            foreach (var node in shops.Select(s => s.Node).Prepend(main))
                if (await node.ScalarAsync<long>("SELECT count(*) FROM rpt.check()") != 0) problems.Add($"{node.BranchCode}: the read models differ from their sources");

            var result = new
            {
                phase = 13, salesPerBranch = salesPer, reports = Phase13Tests.Reports.Length, branchReportsCompared = compared,
                consolidatedSales = (await TotalsAsync(hoOwner, "sales-summary", monthStart, today))["net"],
                asOf = asOfReport, cutOff = new { branch = cut.Node.BranchCode, cutAt, asOfBefore, asOfDuring, asOfAfter, headOfficeNetDuring = duringHo["net"], branchNetDuring = duringOwn["net"], headOfficeNetAfter = afterHo["net"] },
                seconds = new { trading = Math.Round(traded.TotalSeconds, 1), total = Math.Round(clock.Elapsed.TotalSeconds, 1) },
                problems,
            };
            var json = JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true });
            output.WriteLine(json);
            if (Environment.GetEnvironmentVariable("KITE_P13_REPORT") is { Length: > 0 } path) await File.WriteAllTextAsync(path, json);
            Assert.True(problems.Count == 0, string.Join("\n", problems));
        }
        finally
        {
            foreach (var s in shops) { s.Owner.Dispose(); s.Till?.Pos.Dispose(); await s.Node.DisposeAsync(); }
        }
    }

    private static DateTimeOffset SyncStoreUtc(DateTime d) => new(DateTime.SpecifyKind(d, DateTimeKind.Utc));
}
