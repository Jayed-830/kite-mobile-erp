using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml.Linq;
using FsCheck;
using FsCheck.Xunit;
using Kite.Platform;
using Xunit;

namespace Kite.UnitTests;

/// <summary>Phase 13: report totals and ratios, cell wording, and the Excel and CSV exports (master prompt 20).</summary>
public class ReportExportTests
{
    private static readonly XNamespace S = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";

    private static ReportTable Table(IReadOnlyList<IReadOnlyDictionary<string, object?>>? rows = null, IReadOnlyList<ReportAsOf>? asOf = null)
    {
        ReportColumn[] cols =
        [
            new("branch", "Branch", "الفرع", ReportKind.Text, ArKey: "branchAr"),
            new("day", "Day", "اليوم", ReportKind.Date),
            new("qty", "Quantity", "الكمية", ReportKind.Qty, Sum: true),
            new("net", "Sales", "المبيعات", ReportKind.Money, Sum: true),
            new("profit", "Profit", "الربح", ReportKind.Money, Sum: true),
            new("margin", "Margin", "الهامش", ReportKind.Percent, Num: "profit", Den: "net"),
            new("invoices", "Invoices", "الفواتير", ReportKind.Count, Sum: true),
        ];
        rows ??=
        [
            new Dictionary<string, object?> { ["branch"] = "B01 Ruwi & <Main>", ["branchAr"] = "B01 روي", ["day"] = "2026-12-30", ["qty"] = 3m, ["net"] = 1234.567m, ["profit"] = 234.567m, ["margin"] = 0.19m, ["invoices"] = 4L },
            new Dictionary<string, object?> { ["branch"] = "B02 Sohar", ["branchAr"] = "B02 صحار", ["day"] = "2026-12-29", ["qty"] = 1.5m, ["net"] = -10.000m, ["profit"] = -2.000m, ["margin"] = null, ["invoices"] = 1L },
        ];
        return new ReportTable
        {
            Id = "sales-summary", TitleEn = "Sales summary", TitleAr = "ملخص المبيعات", BusinessEn = "Al Noor Mobiles", BusinessAr = "النور للهواتف",
            Period = "2026-12-01 to 2026-12-30", Scope = "Branches: B01, B02", Columns = cols, Rows = rows, Totals = ReportTable.Sum(cols, rows),
            AsOf = asOf ?? [new ReportAsOf(Guid.NewGuid(), "B01", "Ruwi", "روي", true, null), new ReportAsOf(Guid.NewGuid(), "B02", "Sohar", "صحار", false, new DateTimeOffset(2026, 12, 30, 10, 30, 0, TimeSpan.Zero))],
            GeneratedAt = new DateTimeOffset(2026, 12, 30, 11, 0, 0, TimeSpan.Zero), Zone = TimeZoneInfo.CreateCustomTimeZone("Gulf+4", TimeSpan.FromHours(4), "Gulf", "Gulf"),
        };
    }

    private static (XDocument Sheet, ZipArchive Zip) Open(byte[] xlsx)
    {
        var zip = new ZipArchive(new MemoryStream(xlsx));
        using var s = zip.GetEntry("xl/worksheets/sheet1.xml")!.Open();
        return (XDocument.Load(s), zip);
    }

    [Fact]
    public void Totals_add_up_the_summed_columns_and_a_ratio_is_its_parts_totals()
    {
        var t = Table();
        Assert.Equal(4.5m, t.Totals["qty"]);
        Assert.Equal(1224.567m, t.Totals["net"]);
        Assert.Equal(232.567m, t.Totals["profit"]);
        Assert.Equal(5m, t.Totals["invoices"]);
        Assert.Equal(Math.Round(232.567m / 1224.567m, 4), t.Totals["margin"]);
        Assert.False(t.Totals.ContainsKey("branch"));
        // A ratio over nothing has no total.
        var none = ReportTable.Sum(t.Columns, []);
        Assert.False(none.ContainsKey("margin"));
        Assert.Equal(0m, none["net"]);
    }

    [Property(MaxTest = 200)]
    public bool Totals_are_the_sum_of_the_rows_in_any_order(int[] cents)
    {
        var rows = (cents ?? []).Select(c => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?> { ["net"] = c / 1000m, ["profit"] = 0m, ["qty"] = 1m }).ToList();
        var cols = Table().Columns;
        var a = ReportTable.Sum(cols, rows);
        var b = ReportTable.Sum(cols, rows.AsEnumerable().Reverse().ToList());
        return a["net"] == rows.Sum(r => (decimal)r["net"]!) && a["net"] == b["net"] && a["qty"] == rows.Count;
    }

    [Fact]
    public void Cells_are_worded_the_same_whatever_the_computers_language()
    {
        var saved = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("ar-OM");
            Assert.Equal("1,234.567", ReportTable.Format(ReportKind.Money, 1234.567m));
            Assert.Equal("-10.000", ReportTable.Format(ReportKind.Money, -10m));
            Assert.Equal("19.2%", ReportTable.Format(ReportKind.Percent, 0.1915m));
            Assert.Equal("1.5", ReportTable.Format(ReportKind.Qty, 1.5m));
            Assert.Equal("1,200", ReportTable.Format(ReportKind.Count, 1200L));
            Assert.Equal("2026-12-30", ReportTable.Format(ReportKind.Date, new DateOnly(2026, 12, 30)));
            Assert.Equal("", ReportTable.Format(ReportKind.Money, null));
        }
        finally { CultureInfo.CurrentCulture = saved; }
    }

    [Fact]
    public void The_workbook_has_the_parts_excel_needs_numbers_as_numbers_and_the_totals_last()
    {
        var bytes = XlsxWriter.Write(Table(), arabic: false);
        var (sheet, zip) = Open(bytes);
        using var _ = zip;
        foreach (var part in new[] { "[Content_Types].xml", "_rels/.rels", "xl/workbook.xml", "xl/_rels/workbook.xml.rels", "xl/styles.xml", "docProps/core.xml" })
            Assert.NotNull(zip.GetEntry(part));
        // Every part is well-formed XML.
        foreach (var e in zip.Entries) using (var s = e.Open()) XDocument.Load(s);
        var rows = sheet.Descendants(S + "row").ToList();
        var head = XlsxWriter.HeadingRow(Table());
        Assert.Equal(9, head);   // title, business, period, scope, "data as of", two branches, a blank row, then the heading
        string? Cell(string r) => sheet.Descendants(S + "c").SingleOrDefault(c => (string?)c.Attribute("r") == r) is { } c
            ? (string?)c.Element(S + "v") ?? c.Descendants(S + "t").Single().Value : null;
        Assert.Equal("Sales summary", Cell("A1"));
        Assert.Equal("Branch", Cell($"A{head}"));
        Assert.Equal("B01 Ruwi & <Main>", Cell($"A{head + 1}"));
        Assert.Equal("1234.567", Cell($"D{head + 1}"));
        Assert.Equal("-10.000", Cell($"D{head + 2}"));
        Assert.Equal("46386", Cell($"B{head + 1}"));             // 2026-12-30 as Excel's day number
        Assert.Equal("Total", Cell($"A{head + 3}"));
        Assert.Equal("1224.567", Cell($"D{head + 3}"));
        Assert.Equal("5", Cell($"G{head + 3}"));
        Assert.Equal("live", Cell("B6"));
        Assert.Equal(XlsxWriter.Serial(new DateTime(2026, 12, 30, 14, 30, 0)).ToString(CultureInfo.InvariantCulture), Cell("B7"));   // 10:30 UTC is 14:30 in Muscat
        var pane = sheet.Descendants(S + "pane").Single();
        Assert.Equal(head.ToString(CultureInfo.InvariantCulture), (string?)pane.Attribute("ySplit"));
        Assert.Null(sheet.Descendants(S + "sheetView").Single().Attribute("rightToLeft"));
        Assert.Equal(rows.Count, rows.Select(r => (string?)r.Attribute("r")).Distinct().Count());
    }

    [Fact]
    public void An_arabic_workbook_reads_right_to_left_with_the_arabic_headings_and_names()
    {
        var (sheet, zip) = Open(XlsxWriter.Write(Table(), arabic: true));
        using var _ = zip;
        Assert.Equal("1", (string?)sheet.Descendants(S + "sheetView").Single().Attribute("rightToLeft"));
        var text = string.Join("|", sheet.Descendants(S + "t").Select(t => t.Value));
        Assert.Contains("ملخص المبيعات", text, StringComparison.Ordinal);
        Assert.Contains("الفرع", text, StringComparison.Ordinal);
        Assert.Contains("B02 صحار", text, StringComparison.Ordinal);
        Assert.Contains("الإجمالي", text, StringComparison.Ordinal);
        Assert.DoesNotContain("B02 Sohar", text, StringComparison.Ordinal);
    }

    [Fact]
    public void Control_characters_are_left_out_of_the_workbook_and_long_titles_fit_a_sheet_name()
    {
        var t = Table([new Dictionary<string, object?> { ["branch"] = "bad\u0001name\u0007", ["net"] = 1m, ["profit"] = 0m, ["qty"] = 1m }]);
        var named = new ReportTable
        {
            Id = t.Id, TitleEn = "A very long report title that is far over thirty one characters: [x]", TitleAr = t.TitleAr, BusinessEn = t.BusinessEn, BusinessAr = t.BusinessAr,
            Period = t.Period, Scope = t.Scope, Columns = t.Columns, Rows = t.Rows, Totals = t.Totals, AsOf = [], GeneratedAt = t.GeneratedAt,
        };
        var (sheet, zip) = Open(XlsxWriter.Write(named, arabic: false));
        using var _ = zip;
        Assert.Contains(sheet.Descendants(S + "t"), x => x.Value == "badname");
        using var wb = zip.GetEntry("xl/workbook.xml")!.Open();
        var name = (string?)XDocument.Load(wb).Descendants(S + "sheet").Single().Attribute("name");
        Assert.True(name!.Length <= 31 && !name.Contains('[', StringComparison.Ordinal) && !name.Contains(':', StringComparison.Ordinal), name);
    }

    [Theory]
    [InlineData(0, 1, "A1")]
    [InlineData(25, 3, "Z3")]
    [InlineData(26, 10, "AA10")]
    [InlineData(51, 2, "AZ2")]
    [InlineData(701, 1, "ZZ1")]
    [InlineData(702, 1, "AAA1")]
    public void Cell_references_count_columns_like_excel(int col, int row, string expected) => Assert.Equal(expected, XlsxWriter.Ref(col, row));

    [Fact]
    public void The_csv_has_a_byte_order_mark_plain_numbers_and_quotes_where_needed()
    {
        var t = Table([
            new Dictionary<string, object?> { ["branch"] = "Ruwi, \"Main\"", ["day"] = "2026-12-30", ["qty"] = 2m, ["net"] = 5m, ["profit"] = 1m, ["margin"] = 0.2m, ["invoices"] = 1L },
            new Dictionary<string, object?> { ["branch"] = "=HYPERLINK(\"http://x\")", ["day"] = null, ["qty"] = -1m, ["net"] = -2.5m, ["profit"] = 0m, ["margin"] = null, ["invoices"] = 0L },
        ]);
        var bytes = CsvWriter.Write(t, arabic: false);
        Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, bytes[..3]);
        var lines = Encoding.UTF8.GetString(bytes[3..]).Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("Branch,Day,Quantity,Sales,Profit,Margin,Invoices", lines[0]);
        Assert.Equal("\"Ruwi, \"\"Main\"\"\",2026-12-30,2,5.000,1.000,0.2,1", lines[1]);
        // A cell a spreadsheet would run as a formula is kept as text; negative numbers stay numbers.
        Assert.StartsWith("\"'=HYPERLINK", lines[2], StringComparison.Ordinal);
        Assert.EndsWith(",,-1,-2.500,0.000,,0", lines[2], StringComparison.Ordinal);
        var ar = Encoding.UTF8.GetString(CsvWriter.Write(t, arabic: true)[3..]);
        Assert.StartsWith("الفرع,اليوم", ar, StringComparison.Ordinal);
    }
}
