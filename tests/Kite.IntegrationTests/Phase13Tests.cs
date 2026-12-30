using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Xunit;
using static Kite.IntegrationTests.PosKit;

namespace Kite.IntegrationTests;

/// <summary>
/// Phase 13 (blueprint 2.2 "rpt", 9.7, 17.7, 21.1; master prompt 19-20) on one server: every report runs as JSON, PDF, Excel and CSV; each
/// report's totals over all branches equal the sum of its totals branch by branch; the figures are those of the documents; exports need
/// RPT.EXPORT and are in the audit log; each report needs its subject's view permission and covers only the branches the user works at;
/// the owner overview's totals are the sum of its branches; the read models' check is clean and a rebuild gives the same figures.
/// </summary>
[Collection("server")]
public sealed class Phase13Tests(KiteServerFixture fx)
{
    private readonly PosKit kit = new(fx);
    private CreditKit Credit => new(fx, kit);
    private DeviceKit Dev => new(fx, kit);

    public static readonly string[] Reports =
    [
        "sales-summary", "sales-by-category", "sales-by-day", "new-phones", "used-phones", "accessories", "spare-parts", "trade-ins",
        "inventory", "stock-valuation", "imei", "repairs", "technician-performance", "technician-commissions",
        "customer-credit", "supplier-balances", "purchases", "expenses", "vat", "gross-profit", "net-profit", "cash-flow",
        "branch-comparison", "consolidated-accounting",
    ];

    public static async Task EnableAllAsync(HttpClient owner) =>
        await Ok(await owner.PutAsJsonAsync("/api/v1/settings/modules", new
        {
            changes = new Dictionary<string, bool>
            {
                ["device"] = true, ["refurb"] = true, ["tradein"] = true, ["repair"] = true, ["comm"] = true, ["credit"] = true, ["purch"] = true, ["exp"] = true,
            },
        }));

    /// <summary>A report's totals, by column.</summary>
    public static Dictionary<string, decimal> Totals(JsonElement report) =>
        report.GetProperty("totals").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetDecimal(), StringComparer.Ordinal);

    /// <summary>The columns that add up (ratios such as a margin do not).</summary>
    public static string[] Summed(JsonElement report) =>
        [.. report.GetProperty("columns").EnumerateArray()
            .Where(c => c.GetProperty("total").GetBoolean() && c.GetProperty("kind").GetString() != "percent").Select(c => c.GetProperty("key").GetString()!)];

    public static string Query(string id, string? from, string? to, Guid? branch = null, string? extra = null) =>
        $"/api/v1/reports/{id}?from={from}&to={to}&date={to}{(branch is null ? "" : $"&branchId={branch}")}{extra}";

    /// <summary>
    /// For every report: the totals over all the branches equal the sum of the totals of each branch (blueprint 23.2), and each branch carries
    /// its "data as of". Returns what did not add up.
    /// </summary>
    public static async Task<List<string>> SumOfBranchesAsync(HttpClient c, string from, string to, IEnumerable<string>? reports = null)
    {
        var problems = new List<string>();
        foreach (var id in reports ?? Reports)
        {
            var all = await Ok(await c.GetAsync(Query(id, from, to)));
            var asOf = all.GetProperty("asOf").EnumerateArray().ToList();
            if (asOf.Count == 0) problems.Add($"{id}: no branch in \"data as of\"");
            var totals = Totals(all);
            var sum = Summed(all).ToDictionary(k => k, _ => 0m, StringComparer.Ordinal);
            // Ledger lines for the business as a whole are in no branch's own run.
            if (id == "consolidated-accounting" && sum.ContainsKey("total")) sum["total"] = totals.GetValueOrDefault("b_none");
            foreach (var b in asOf)
            {
                var one = await Ok(await c.GetAsync(Query(id, from, to, b.GetProperty("branchId").GetGuid())));
                var oneAsOf = one.GetProperty("asOf").EnumerateArray().ToList();
                if (oneAsOf.Count != 1 || oneAsOf[0].GetProperty("branchId").GetGuid() != b.GetProperty("branchId").GetGuid())
                    problems.Add($"{id} {b.GetProperty("code").GetString()}: the branch's report covers other branches");
                var t = Totals(one);
                // The consolidated trial balance has a column per branch: a branch's own run has only its column and the total.
                if (id == "consolidated-accounting")
                {
                    sum["total"] += t.GetValueOrDefault("total");
                    var col = "b_" + b.GetProperty("code").GetString();
                    if (totals.GetValueOrDefault(col) != t.GetValueOrDefault("total")) problems.Add($"{id} {col}: column {totals.GetValueOrDefault(col)}, own run {t.GetValueOrDefault("total")}");
                    continue;
                }
                foreach (var k in sum.Keys) sum[k] += t.GetValueOrDefault(k);
            }
            foreach (var (k, v) in sum)
                if (id != "consolidated-accounting" || k == "total")
                    if (totals.GetValueOrDefault(k) != v) problems.Add($"{id}.{k}: all branches {totals.GetValueOrDefault(k)}, sum of branches {v}");
        }
        return problems;
    }

    [Fact]
    public void The_catalogue_has_each_report_once_in_both_languages_with_a_known_permission_and_module()
    {
        var all = Kite.Host.Infrastructure.RptCore.All;
        Assert.Equal(Reports.Order(StringComparer.Ordinal), all.Select(r => r.Id).Order(StringComparer.Ordinal));
        foreach (var r in all)
        {
            Assert.Matches("^[a-z]+(-[a-z]+)*$", r.Id);
            Assert.False(string.IsNullOrWhiteSpace(r.TitleEn) || string.IsNullOrWhiteSpace(r.TitleAr) || string.IsNullOrWhiteSpace(r.DescEn) || string.IsNullOrWhiteSpace(r.DescAr), r.Id);
            Assert.Contains(r.Permission, Kite.Platform.Permissions.All);
            if (r.Module is { } m) Assert.Contains(m, Kite.Platform.ModuleCatalog.All.Select(x => x.Code));
            Assert.Contains(r.Group, new[] { "sales", "stock", "repairs", "parties", "accounts", "owner" });
        }
    }

    [PgFact]
    public async Task Every_report_runs_in_every_format_with_totals_that_are_the_sum_of_the_branches_and_exports_are_audited()
    {
        using var owner = await kit.OwnerAsync();
        await EnableAllAsync(owner);
        var cable = await kit.ProductAsync(owner, "P13 cable " + Suffix(), 10.500m);
        var phone = await Dev.PhoneAsync(owner, "P13 phone " + Suffix(), 315.000m);
        await kit.OpeningAsync(owner, cable, 20, 4.000m);
        var units = await Dev.ReceiveAsync(owner, phone, (200.000m, "brand_new", "in_stock", null, null), (150.000m, "used", "in_stock", 210.000m, null));
        var term = await kit.TerminalAsync(owner);
        using var pos = await kit.OwnerPosAsync(term);
        await OpenShiftAsync(pos, 20m);
        var (b2, pos2) = await Credit.SecondBranchAsync(owner);
        using var _ = pos2;
        await NodeOps.OpeningAsync(owner, b2, new NodeOps.Item(cable.VariantId, cable.Sku, "cable"), 10, 4.000m);

        // The main branch sells three cables, a new phone and a used one, then takes one cable back; the new branch sells two cables.
        var first = Guid.CreateVersion7();
        await SellAsync(pos, [Line(cable, 3)], [Cash(31.500m)], first);
        await SellAsync(pos, [DeviceKit.UnitLine(phone, units[0].Id)], [Card(315.000m)]);
        await SellAsync(pos, [DeviceKit.UnitLine(phone, units[1].Id)], [Cash(210.000m)]);
        var sale = await owner.GetFromJsonAsync<JsonElement>($"/api/v1/sales/{first}");
        await Ok(await pos.PostAsJsonAsync($"/api/v1/sales/{first}/return", new
        {
            id = Guid.CreateVersion7(), reason = "not needed", lines = new[] { new { lineId = sale.GetProperty("lines")[0].GetProperty("id").GetGuid(), qty = 1m, restock = true } },
            refunds = new[] { Cash(10.500m) },
        }));
        await SellAsync(pos2, [Line(cable, 2)], [Cash(21.000m)]);
        var today = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(4)).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

        // The catalogue: every report, for the owner, with all modules on.
        var catalogue = await Ok(await owner.GetAsync("/api/v1/reports"));
        Assert.True(catalogue.GetProperty("canExport").GetBoolean());
        Assert.Equal(Reports.Order(StringComparer.Ordinal), catalogue.GetProperty("reports").EnumerateArray().Select(r => r.GetProperty("id").GetString()!).Order(StringComparer.Ordinal));

        // Every report as JSON: columns, totals and "data as of" (live: both branches are kept on this server).
        foreach (var id in Reports)
        {
            var r = await Ok(await owner.GetAsync(Query(id, today, today)));
            Assert.True(r.GetProperty("columns").GetArrayLength() > 1, id);
            var asOf = r.GetProperty("asOf").EnumerateArray().ToList();
            Assert.Contains(asOf, a => a.GetProperty("branchId").GetGuid() == kit.Branch && a.GetProperty("live").GetBoolean());
            Assert.Contains(asOf, a => a.GetProperty("branchId").GetGuid() == b2 && a.GetProperty("live").GetBoolean());
        }
        var problems = await SumOfBranchesAsync(owner, today, today);
        Assert.True(problems.Count == 0, string.Join("\n", problems));

        // The figures are the documents': the new branch's sales, VAT and cost; a credit note counts against the day.
        var s2 = Totals(await Ok(await owner.GetAsync(Query("sales-summary", today, today, b2))));
        Assert.Equal(await fx.QueryDbAsync<decimal>($"SELECT sum(l.net_amount) FROM sales.sale s JOIN sales.sale_line l ON l.sale_id = s.id WHERE s.branch_id = '{b2}'"), s2["net"]);
        Assert.Equal(await fx.QueryDbAsync<decimal>($"SELECT sum(l.tax_amount) FROM sales.sale s JOIN sales.sale_line l ON l.sale_id = s.id WHERE s.branch_id = '{b2}'"), s2["tax"]);
        Assert.Equal(8.000m, s2["cost"]);
        Assert.Equal(1m, s2["invoices"]);
        var mainSql = $"""
            SELECT sum(CASE WHEN s.doc_type = 'credit_note' THEN -l.net_amount ELSE l.net_amount END) FROM sales.sale s JOIN sales.sale_line l ON l.sale_id = s.id
             WHERE s.branch_id = '{kit.Branch}' AND s.sale_date = '{today}'
            """;
        Assert.Equal(await fx.QueryDbAsync<decimal>(mainSql), Totals(await Ok(await owner.GetAsync(Query("sales-summary", today, today, kit.Branch))))["net"]);
        // The phone lists add up to their categories; the used phone is in the used list with its condition.
        var cats = await Ok(await owner.GetAsync(Query("sales-by-category", today, today, kit.Branch)));
        decimal Cat(string code) => cats.GetProperty("rows").EnumerateArray().Where(r => r.GetProperty("categoryCode").GetString() == code).Sum(r => r.GetProperty("net").GetDecimal());
        Assert.Equal(Cat("new_device"), Totals(await Ok(await owner.GetAsync(Query("new-phones", today, today, kit.Branch))))["net"]);
        var used = await Ok(await owner.GetAsync(Query("used-phones", today, today, kit.Branch)));
        Assert.Equal(Cat("used_device") + Cat("refurbished_device"), Totals(used)["net"]);
        Assert.Contains(used.GetProperty("rows").EnumerateArray(), r => r.GetProperty("imei").GetString() == units[1].Imei && r.GetProperty("condition").GetString() == "Used");
        // The IMEI search finds the sold phone with its status.
        var found = await Ok(await owner.GetAsync($"/api/v1/reports/imei?q={units[0].Imei}"));
        Assert.Equal("Sold", Assert.Single(found.GetProperty("rows").EnumerateArray()).GetProperty("status").GetString());
        // Stock on hand: the new branch's eight cables at 4.000.
        var stock = Totals(await Ok(await owner.GetAsync(Query("inventory", today, today, b2, $"&q={cable.Sku}"))));
        Assert.Equal(8m, stock["qty"]);
        Assert.Equal(32.000m, stock["value"]);

        // Exports: PDF, Excel and CSV, in English and Arabic, each one in the audit log.
        var before = await fx.QueryDbAsync<long>("SELECT count(*) FROM audit.audit_log WHERE action = 'report.exported'");
        var pdf = await owner.GetAsync(Query("sales-summary", today, today) + "&format=pdf");
        Assert.Equal("application/pdf", pdf.Content.Headers.ContentType?.MediaType);
        Assert.StartsWith("%PDF", Encoding.ASCII.GetString((await pdf.Content.ReadAsByteArrayAsync())[..4]), StringComparison.Ordinal);
        var arPdf = await owner.GetAsync(Query("sales-by-category", today, today) + "&format=pdf&lang=ar");
        Assert.Equal(HttpStatusCode.OK, arPdf.StatusCode);
        var xlsx = await owner.GetAsync(Query("sales-summary", today, today, b2) + "&format=xlsx&lang=ar");
        Assert.Equal("application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", xlsx.Content.Headers.ContentType?.MediaType);
        using (var zip = new ZipArchive(new MemoryStream(await xlsx.Content.ReadAsByteArrayAsync())))
        {
            var sheet = new StreamReader(zip.GetEntry("xl/worksheets/sheet1.xml")!.Open()).ReadToEnd();
            Assert.Contains("rightToLeft=\"1\"", sheet, StringComparison.Ordinal);
            Assert.Contains("ملخص المبيعات", sheet, StringComparison.Ordinal);
            Assert.Contains($"<v>{s2["net"].ToString(System.Globalization.CultureInfo.InvariantCulture)}</v>", sheet, StringComparison.Ordinal);
            Assert.NotNull(zip.GetEntry("xl/styles.xml"));
        }
        var csv = await (await owner.GetAsync(Query("accessories", today, today) + "&format=csv")).Content.ReadAsByteArrayAsync();
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, csv[..3]);
        Assert.StartsWith("Branch,Item,SKU,Sold", Encoding.UTF8.GetString(csv[3..]), StringComparison.Ordinal);
        Assert.Equal(before + 4, await fx.QueryDbAsync<long>("SELECT count(*) FROM audit.audit_log WHERE action = 'report.exported'"));
        Assert.Equal(1L, await fx.QueryDbAsync<long>($"""
            SELECT count(*) FROM audit.audit_log WHERE action = 'report.exported' AND after->>'report' = 'sales-summary' AND after->>'format' = 'xlsx' AND after->>'branchId' = '{b2}'
            """));

        // Unknown reports and formats, and a period backwards.
        await Problem(await owner.GetAsync("/api/v1/reports/no-such-report"), HttpStatusCode.NotFound, "GEN-404");
        await Problem(await owner.GetAsync(Query("vat", today, today) + "&format=docx"), HttpStatusCode.BadRequest, "VAL-001");
        await Problem(await owner.GetAsync(Query("vat", "2026-12-31", "2026-12-01")), HttpStatusCode.BadRequest, "VAL-001");
    }

    [PgFact]
    public async Task Reports_need_their_subjects_permission_cover_only_the_users_branches_and_exports_need_their_own_permission()
    {
        using var owner = await kit.OwnerAsync();
        await EnableAllAsync(owner);
        var (b2, pos2) = await Credit.SecondBranchAsync(owner);
        pos2.Dispose();
        var today = DateOnly.FromDateTime(DateTime.UtcNow.AddHours(4)).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

        // An inventory controller sees the stock reports and the purchases they receive, and cannot export.
        var ic = await kit.UserAsync(owner, "p13inv", "inventory_controller");
        using var inv = fx.Client(await fx.TokenAsync(ic.Username, ic.Password));
        var list = await Ok(await inv.GetAsync("/api/v1/reports"));
        Assert.Equal(["imei", "inventory", "purchases", "stock-valuation"], list.GetProperty("reports").EnumerateArray().Select(r => r.GetProperty("id").GetString()!).Order(StringComparer.Ordinal));
        Assert.False(list.GetProperty("canExport").GetBoolean());
        await Problem(await inv.GetAsync(Query("sales-summary", today, today)), HttpStatusCode.Forbidden, "AUTH-403");
        await Problem(await inv.GetAsync(Query("inventory", today, today) + "&format=xlsx"), HttpStatusCode.Forbidden, "AUTH-403");
        var invReport = await Ok(await inv.GetAsync(Query("inventory", today, today)));
        Assert.Equal([kit.Branch], invReport.GetProperty("asOf").EnumerateArray().Select(a => a.GetProperty("branchId").GetGuid()));
        await Problem(await inv.GetAsync("/api/v1/owner/overview"), HttpStatusCode.Forbidden, "AUTH-403");

        // A branch manager of the main branch: its own branch only, the other one is not found for them.
        var bm = await kit.UserAsync(owner, "p13mgr", "branch_manager");
        using var mgr = fx.Client(await fx.TokenAsync(bm.Username, bm.Password));
        var mine = await Ok(await mgr.GetAsync(Query("sales-summary", today, today)));
        Assert.Equal([kit.Branch], mine.GetProperty("rows").EnumerateArray().Select(r => r.GetProperty("branchId").GetGuid()));
        Assert.Equal([kit.Branch], mine.GetProperty("asOf").EnumerateArray().Select(a => a.GetProperty("branchId").GetGuid()));
        await Problem(await mgr.GetAsync(Query("sales-summary", today, today, b2)), HttpStatusCode.NotFound, "GEN-404");
        Assert.Equal(HttpStatusCode.OK, (await mgr.GetAsync(Query("sales-summary", today, today) + "&format=pdf")).StatusCode);
        // Without the module's own view permission (accounting) the profit reports are not theirs.
        await Problem(await mgr.GetAsync(Query("net-profit", today, today)), HttpStatusCode.Forbidden, "AUTH-403");

        // A cashier has no reports at all.
        var cs = await kit.UserAsync(owner, "p13cash", "cashier");
        using var cashier = fx.Client(await fx.TokenAsync(cs.Username, cs.Password));
        await Problem(await cashier.GetAsync("/api/v1/reports"), HttpStatusCode.Forbidden, "AUTH-403");

        // A switched-off module's reports are not offered.
        await Ok(await owner.PutAsJsonAsync("/api/v1/settings/modules", new { changes = new Dictionary<string, bool> { ["comm"] = false } }));
        try
        {
            var ids = (await Ok(await owner.GetAsync("/api/v1/reports"))).GetProperty("reports").EnumerateArray().Select(r => r.GetProperty("id").GetString()).ToList();
            Assert.DoesNotContain("technician-commissions", ids);
            await Problem(await owner.GetAsync(Query("technician-commissions", today, today)), HttpStatusCode.Forbidden, "MOD-403");
        }
        finally { await EnableAllAsync(owner); }
    }

    [PgFact]
    public async Task The_owner_overview_adds_up_its_branches_and_the_read_models_check_clean_before_and_after_a_rebuild()
    {
        using var owner = await kit.OwnerAsync();
        await EnableAllAsync(owner);
        var cable = await kit.ProductAsync(owner, "P13 overview cable " + Suffix(), 5.250m);
        await kit.OpeningAsync(owner, cable, 10, 2.000m);
        var term = await kit.TerminalAsync(owner);
        using var pos = await kit.OwnerPosAsync(term);
        await OpenShiftAsync(pos, 20m);
        var before = await Ok(await owner.GetAsync("/api/v1/owner/overview"));
        await SellAsync(pos, [Line(cable, 2)], [Cash(10.500m)]);

        var o = await Ok(await owner.GetAsync("/api/v1/owner/overview"));
        var branches = o.GetProperty("branches").EnumerateArray().ToList();
        foreach (var k in new[] { "salesToday", "salesMonth", "profitMonth", "stockValue", "receivable" })
            Assert.Equal(o.GetProperty("total").GetProperty(k).GetDecimal(), branches.Sum(b => b.GetProperty(k).GetDecimal()));
        foreach (var k in new[] { "invoicesToday", "repairsInWork", "repairsReady", "tradeInsMonth" })
            Assert.Equal(o.GetProperty("total").GetProperty(k).GetInt64(), branches.Sum(b => b.GetProperty(k).GetInt64()));
        var main = branches.Single(b => b.GetProperty("branchId").GetGuid() == kit.Branch);
        var mainBefore = before.GetProperty("branches").EnumerateArray().Single(b => b.GetProperty("branchId").GetGuid() == kit.Branch);
        Assert.Equal(10.000m, main.GetProperty("salesToday").GetDecimal() - mainBefore.GetProperty("salesToday").GetDecimal());
        Assert.Equal(1, main.GetProperty("invoicesToday").GetInt64() - mainBefore.GetProperty("invoicesToday").GetInt64());
        Assert.True(main.GetProperty("asOf").GetProperty("live").GetBoolean());
        foreach (var a in o.GetProperty("alerts").EnumerateArray())
            Assert.Contains(a.GetProperty("severity").GetString(), new[] { "critical", "warning", "info" });

        // The read models match their sources; a rebuild gives the same figures.
        var check = await Ok(await owner.GetAsync("/api/v1/reports/check"));
        Assert.Equal(0, check.GetProperty("differences").GetArrayLength());
        var today = o.GetProperty("today").GetString();
        var summary = Totals(await Ok(await owner.GetAsync(Query("sales-summary", today, today))));
        var rebuilt = await Ok(await owner.PostAsync("/api/v1/reports/rebuild", null));
        Assert.True(rebuilt.GetProperty("queued").GetInt32() > 0);
        Assert.Equal(summary, Totals(await Ok(await owner.GetAsync(Query("sales-summary", today, today)))));
        Assert.Equal(0, (await Ok(await owner.GetAsync("/api/v1/reports/check"))).GetProperty("differences").GetArrayLength());
        Assert.True(await fx.QueryDbAsync<long>("SELECT count(*) FROM audit.audit_log WHERE action = 'report.rebuilt'") >= 1);
    }
}
