using System.Globalization;
using System.IO.Compression;
using System.Security;
using System.Text;

namespace Kite.Platform;

/// <summary>How a report column's values are shown and exported (blueprint 21.3: OMR always with three decimals).</summary>
public enum ReportKind { Text, Money, Qty, Count, Percent, Date, DateTime }

/// <summary>
/// A report column: its key in each row, its heading in English and Arabic, and whether it is totalled. A text column may read its Arabic
/// wording from another key (ArKey). A ratio (a margin) is not added up: its total is the total of Num over the total of Den.
/// </summary>
public sealed record ReportColumn(string Key, string En, string Ar, ReportKind Kind, bool Sum = false, string? ArKey = null, string? Num = null, string? Den = null)
{
    public bool HasTotal => Sum || Num is not null;

    /// <summary>The key to read in a row for the language.</summary>
    public string KeyFor(bool arabic) => arabic && ArKey is not null ? ArKey : Key;
}

/// <summary>One "data as of" line of a report: a branch and how current its figures are (blueprint 0.3, 17.7).</summary>
public sealed record ReportAsOf(Guid BranchId, string Code, string NameEn, string NameAr, bool Live, DateTimeOffset? AsOf);

/// <summary>A finished report, ready to show or to export.</summary>
public sealed class ReportTable
{
    public required string Id { get; init; }
    public required string TitleEn { get; init; }
    public required string TitleAr { get; init; }
    public required string BusinessEn { get; init; }
    public required string BusinessAr { get; init; }
    /// <summary>The period or date the report covers, already worded (for example "2026-12-01 to 2026-12-30").</summary>
    public required string Period { get; init; }
    public required string Scope { get; init; }
    public required IReadOnlyList<ReportColumn> Columns { get; init; }
    public required IReadOnlyList<IReadOnlyDictionary<string, object?>> Rows { get; init; }
    public required IReadOnlyDictionary<string, decimal> Totals { get; init; }
    public required IReadOnlyList<ReportAsOf> AsOf { get; init; }
    public required DateTimeOffset GeneratedAt { get; init; }
    public bool Truncated { get; init; }
    /// <summary>The business's time zone: "data as of" times are shown in it.</summary>
    public TimeZoneInfo Zone { get; init; } = TimeZoneInfo.Utc;

    public DateTime Local(DateTimeOffset at) => TimeZoneInfo.ConvertTime(at, Zone).DateTime;

    /// <summary>The sum of every totalled column over the rows; a ratio's total from the totals of its parts.</summary>
    public static Dictionary<string, decimal> Sum(IReadOnlyList<ReportColumn> columns, IEnumerable<IReadOnlyDictionary<string, object?>> rows)
    {
        ArgumentNullException.ThrowIfNull(columns);
        ArgumentNullException.ThrowIfNull(rows);
        var summed = columns.Where(c => c.Sum).ToList();
        var totals = summed.ToDictionary(c => c.Key, _ => 0m);
        foreach (var r in rows)
            foreach (var c in summed)
                if (r.TryGetValue(c.Key, out var v) && v is not null) totals[c.Key] += Convert.ToDecimal(v, CultureInfo.InvariantCulture);
        foreach (var c in columns.Where(c => c.Num is not null && c.Den is not null))
            if (totals.TryGetValue(c.Num!, out var n) && totals.TryGetValue(c.Den!, out var d) && d != 0) totals[c.Key] = Math.Round(n / d, 4, MidpointRounding.AwayFromZero);
        return totals;
    }

    /// <summary>A cell as text in a fixed, culture-independent form (exports and tests).</summary>
    public static string Format(ReportKind kind, object? v) => v switch
    {
        null => "",
        DateTimeOffset d => d.UtcDateTime.ToString(kind == ReportKind.Date ? "yyyy-MM-dd" : "yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture),
        DateTime d => d.ToString(kind == ReportKind.Date ? "yyyy-MM-dd" : "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
        DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        _ when kind is ReportKind.Money => Convert.ToDecimal(v, CultureInfo.InvariantCulture).ToString("#,##0.000", CultureInfo.InvariantCulture),
        _ when kind is ReportKind.Percent => (Convert.ToDecimal(v, CultureInfo.InvariantCulture) * 100m).ToString("0.0", CultureInfo.InvariantCulture) + "%",
        _ when kind is ReportKind.Qty => Convert.ToDecimal(v, CultureInfo.InvariantCulture).ToString("#,##0.###", CultureInfo.InvariantCulture),
        _ when kind is ReportKind.Count => Convert.ToDecimal(v, CultureInfo.InvariantCulture).ToString("#,##0", CultureInfo.InvariantCulture),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => v.ToString() ?? "",
    };
}

/// <summary>
/// Writes a report as an Excel workbook (Office Open XML, one sheet): the title, period, scope and each branch's "data as of",
/// then the table with its totals. Numbers stay numbers (OMR with three decimals), dates stay dates, and an Arabic report
/// reads right to left. No library: the format needs a handful of XML parts in a zip.
/// </summary>
public static class XlsxWriter
{
    private const int Header = 1, Money = 2, MoneyBold = 3, Percent = 4, Date = 5, Bold = 6, Count = 7, Qty = 8, DateTime = 9, Title = 10, CountBold = 11, QtyBold = 12;

    public static byte[] Write(ReportTable r, bool arabic)
    {
        ArgumentNullException.ThrowIfNull(r);
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            Part(zip, "[Content_Types].xml", """
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
                <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
                <Default Extension="xml" ContentType="application/xml"/>
                <Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/>
                <Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>
                <Override PartName="/xl/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml"/>
                <Override PartName="/docProps/core.xml" ContentType="application/vnd.openxmlformats-package.core-properties+xml"/>
                </Types>
                """);
            Part(zip, "_rels/.rels", """
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/>
                <Relationship Id="rId2" Type="http://schemas.openxmlformats.org/package/2006/relationships/metadata/core-properties" Target="docProps/core.xml"/>
                </Relationships>
                """);
            Part(zip, "docProps/core.xml", $"""
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <cp:coreProperties xmlns:cp="http://schemas.openxmlformats.org/package/2006/metadata/core-properties" xmlns:dc="http://purl.org/dc/elements/1.1/" xmlns:dcterms="http://purl.org/dc/terms/" xmlns:xsi="http://www.w3.org/2001/XMLSchema-instance">
                <dc:title>{X(arabic ? r.TitleAr : r.TitleEn)}</dc:title><dc:creator>KITE MOBILE ERP</dc:creator>
                <dcterms:created xsi:type="dcterms:W3CDTF">{r.GeneratedAt.UtcDateTime.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture)}</dcterms:created>
                </cp:coreProperties>
                """);
            Part(zip, "xl/workbook.xml", $"""
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships">
                <sheets><sheet name="{X(SheetName(arabic ? r.TitleAr : r.TitleEn))}" sheetId="1" r:id="rId1"/></sheets>
                </workbook>
                """);
            Part(zip, "xl/_rels/workbook.xml.rels", """
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/>
                <Relationship Id="rId2" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles" Target="styles.xml"/>
                </Relationships>
                """);
            Part(zip, "xl/styles.xml", """
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <styleSheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">
                <numFmts count="5"><numFmt numFmtId="164" formatCode="#,##0.000"/><numFmt numFmtId="165" formatCode="0.0%"/><numFmt numFmtId="166" formatCode="yyyy-mm-dd"/><numFmt numFmtId="167" formatCode="#,##0.###"/><numFmt numFmtId="168" formatCode="yyyy-mm-dd hh:mm"/></numFmts>
                <fonts count="3"><font><sz val="11"/><name val="Calibri"/></font><font><b/><sz val="11"/><name val="Calibri"/></font><font><b/><sz val="14"/><name val="Calibri"/></font></fonts>
                <fills count="3"><fill><patternFill patternType="none"/></fill><fill><patternFill patternType="gray125"/></fill><fill><patternFill patternType="solid"><fgColor rgb="FFE8EEF4"/><bgColor indexed="64"/></patternFill></fill></fills>
                <borders count="2"><border><left/><right/><top/><bottom/><diagonal/></border><border><left/><right/><top style="thin"/><bottom/><diagonal/></border></borders>
                <cellStyleXfs count="1"><xf numFmtId="0" fontId="0" fillId="0" borderId="0"/></cellStyleXfs>
                <cellXfs count="13">
                <xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0"/>
                <xf numFmtId="0" fontId="1" fillId="2" borderId="0" xfId="0" applyFont="1" applyFill="1"/>
                <xf numFmtId="164" fontId="0" fillId="0" borderId="0" xfId="0" applyNumberFormat="1"/>
                <xf numFmtId="164" fontId="1" fillId="0" borderId="1" xfId="0" applyNumberFormat="1" applyFont="1" applyBorder="1"/>
                <xf numFmtId="165" fontId="0" fillId="0" borderId="0" xfId="0" applyNumberFormat="1"/>
                <xf numFmtId="166" fontId="0" fillId="0" borderId="0" xfId="0" applyNumberFormat="1"/>
                <xf numFmtId="0" fontId="1" fillId="0" borderId="1" xfId="0" applyFont="1" applyBorder="1"/>
                <xf numFmtId="3" fontId="0" fillId="0" borderId="0" xfId="0" applyNumberFormat="1"/>
                <xf numFmtId="167" fontId="0" fillId="0" borderId="0" xfId="0" applyNumberFormat="1"/>
                <xf numFmtId="168" fontId="0" fillId="0" borderId="0" xfId="0" applyNumberFormat="1"/>
                <xf numFmtId="0" fontId="2" fillId="0" borderId="0" xfId="0" applyFont="1"/>
                <xf numFmtId="3" fontId="1" fillId="0" borderId="1" xfId="0" applyNumberFormat="1" applyFont="1" applyBorder="1"/>
                <xf numFmtId="167" fontId="1" fillId="0" borderId="1" xfId="0" applyNumberFormat="1" applyFont="1" applyBorder="1"/>
                </cellXfs>
                </styleSheet>
                """);
            Part(zip, "xl/worksheets/sheet1.xml", Sheet(r, arabic));
        }
        return ms.ToArray();
    }

    /// <summary>The number of rows above the table's heading: title, business, period and scope, a line per branch, a blank row.</summary>
    public static int HeadingRow(ReportTable r) => 7 + (r?.AsOf.Count ?? 0);

    private static string Sheet(ReportTable r, bool arabic)
    {
        var sb = new StringBuilder();
        var rowNo = 0;
        void Row(Action<StringBuilder, int> cells) { rowNo++; sb.Append(CultureInfo.InvariantCulture, $"<row r=\"{rowNo}\">"); cells(sb, rowNo); sb.Append("</row>"); }
        Row((s, n) => Str(s, 0, n, arabic ? r.TitleAr : r.TitleEn, Title));
        Row((s, n) => Str(s, 0, n, arabic ? r.BusinessAr : r.BusinessEn, 0));
        Row((s, n) => Str(s, 0, n, r.Period, 0));
        Row((s, n) => Str(s, 0, n, r.Scope, 0));
        Row((s, n) => Str(s, 0, n, arabic ? "البيانات حتى" : "Data as of", Bold));
        foreach (var a in r.AsOf)
            Row((s, n) =>
            {
                Str(s, 0, n, $"{a.Code} {(arabic ? a.NameAr : a.NameEn)}", 0);
                if (a.Live) Str(s, 1, n, arabic ? "مباشر" : "live", 0);
                else if (a.AsOf is { } t) Num(s, 1, n, Serial(r.Local(t)), DateTime);
                else Str(s, 1, n, arabic ? "لم تصل بيانات بعد" : "nothing received yet", 0);
            });
        rowNo++;   // blank
        var head = rowNo + 1;
        Row((s, n) => { for (var i = 0; i < r.Columns.Count; i++) Str(s, i, n, arabic ? r.Columns[i].Ar : r.Columns[i].En, Header); });
        foreach (var row in r.Rows)
            Row((s, n) =>
            {
                for (var i = 0; i < r.Columns.Count; i++)
                {
                    var c = r.Columns[i];
                    row.TryGetValue(c.KeyFor(arabic), out var v);
                    Cell(s, i, n, c.Kind, v, false);
                }
            });
        if (r.Columns.Any(c => c.HasTotal))
            Row((s, n) =>
            {
                for (var i = 0; i < r.Columns.Count; i++)
                {
                    var c = r.Columns[i];
                    if (c.HasTotal && r.Totals.TryGetValue(c.Key, out var tv)) Cell(s, i, n, c.Kind, tv, true);
                    else if (i == 0) Str(s, i, n, arabic ? "الإجمالي" : "Total", Bold);
                }
            });
        var cols = new StringBuilder("<cols>");
        for (var i = 0; i < r.Columns.Count; i++)
            cols.Append(CultureInfo.InvariantCulture, $"<col min=\"{i + 1}\" max=\"{i + 1}\" width=\"{(r.Columns[i].Kind == ReportKind.Text ? 28 : 16)}\" customWidth=\"1\"/>");
        cols.Append("</cols>");
        return $"""
            <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
            <worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">
            <sheetViews><sheetView workbookViewId="0"{(arabic ? " rightToLeft=\"1\"" : "")}><pane ySplit="{head}" topLeftCell="A{head + 1}" activePane="bottomLeft" state="frozen"/></sheetView></sheetViews>
            {cols}<sheetData>{sb}</sheetData>
            </worksheet>
            """;
    }

    private static void Cell(StringBuilder s, int col, int row, ReportKind kind, object? v, bool total)
    {
        if (v is null) return;
        switch (kind)
        {
            case ReportKind.Text: Str(s, col, row, v.ToString() ?? "", total ? Bold : 0); break;
            case ReportKind.Money: Num(s, col, row, Dec(v), total ? MoneyBold : Money); break;
            case ReportKind.Percent: Num(s, col, row, Dec(v), Percent); break;
            case ReportKind.Count: Num(s, col, row, Dec(v), total ? CountBold : Count); break;
            case ReportKind.Qty: Num(s, col, row, Dec(v), total ? QtyBold : Qty); break;
            case ReportKind.Date or ReportKind.DateTime:
                var d = v switch
                {
                    DateTimeOffset o => o.UtcDateTime, DateTime t => t, DateOnly o => o.ToDateTime(TimeOnly.MinValue),
                    _ => System.DateTime.Parse(v.ToString()!, CultureInfo.InvariantCulture),
                };
                Num(s, col, row, Serial(d), kind == ReportKind.Date ? Date : DateTime);
                break;
        }
    }

    private static decimal Dec(object v) => Convert.ToDecimal(v, CultureInfo.InvariantCulture);

    /// <summary>Excel's date number: days since 1899-12-30, with the time as a fraction.</summary>
    public static decimal Serial(DateTime d) => (decimal)(d - new DateTime(1899, 12, 30, 0, 0, 0, d.Kind)).Ticks / TimeSpan.TicksPerDay;

    private static void Str(StringBuilder s, int col, int row, string text, int style) =>
        s.Append(CultureInfo.InvariantCulture, $"<c r=\"{Ref(col, row)}\" t=\"inlineStr\"{(style == 0 ? "" : $" s=\"{style}\"")}><is><t xml:space=\"preserve\">{X(text)}</t></is></c>");

    private static void Num(StringBuilder s, int col, int row, decimal v, int style) =>
        s.Append(CultureInfo.InvariantCulture, $"<c r=\"{Ref(col, row)}\" s=\"{style}\"><v>{v.ToString(CultureInfo.InvariantCulture)}</v></c>");

    public static string Ref(int col, int row)
    {
        var name = "";
        for (var c = col + 1; c > 0; c = (c - 1) / 26) name = (char)('A' + (c - 1) % 26) + name;
        return name + row.ToString(CultureInfo.InvariantCulture);
    }

    private static string SheetName(string title)
    {
        var clean = new string(title.Where(ch => ch is not ('\\' or '/' or '?' or '*' or '[' or ']' or ':')).ToArray()).Trim();
        return clean.Length == 0 ? "Report" : clean.Length > 31 ? clean[..31] : clean;
    }

    private static string X(string s) => SecurityElement.Escape(RemoveControl(s)) ?? "";

    /// <summary>XML 1.0 cannot carry control characters other than tab, new line and carriage return.</summary>
    private static string RemoveControl(string s) => new(s.Where(ch => ch >= ' ' || ch is '\t' or '\n' or '\r').ToArray());

    private static void Part(ZipArchive zip, string name, string xml)
    {
        var e = zip.CreateEntry(name, CompressionLevel.Optimal);
        using var w = new StreamWriter(e.Open(), new UTF8Encoding(false));
        w.Write(xml.Trim());
    }
}

/// <summary>A report as CSV for other tools: UTF-8 with a byte-order mark (so Excel reads Arabic), plain numbers, ISO dates.</summary>
public static class CsvWriter
{
    public static byte[] Write(ReportTable r, bool arabic)
    {
        ArgumentNullException.ThrowIfNull(r);
        var sb = new StringBuilder();
        sb.AppendLine(string.Join(',', r.Columns.Select(c => Q(arabic ? c.Ar : c.En))));
        foreach (var row in r.Rows)
            sb.AppendLine(string.Join(',', r.Columns.Select(c => Q(Plain(c.Kind, row.TryGetValue(c.KeyFor(arabic), out var v) ? v : null)))));
        return [.. Encoding.UTF8.GetPreamble(), .. Encoding.UTF8.GetBytes(sb.ToString())];
    }

    public static string Plain(ReportKind kind, object? v) => v switch
    {
        null => "",
        DateTimeOffset d => d.UtcDateTime.ToString(kind == ReportKind.Date ? "yyyy-MM-dd" : "yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
        DateTime d => d.ToString(kind == ReportKind.Date ? "yyyy-MM-dd" : "yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture),
        DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        decimal m when kind == ReportKind.Money => m.ToString("0.000", CultureInfo.InvariantCulture),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => v.ToString() ?? "",
    };

    private static string Q(string s)
    {
        // A cell starting with = + - @ is read as a formula by spreadsheets: kept as text (OWASP CSV injection).
        if (s.Length > 0 && s[0] is '=' or '+' or '-' or '@' && !decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out _)) s = "'" + s;
        return s.IndexOfAny([',', '"', '\n', '\r']) >= 0 ? "\"" + s.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"" : s;
    }
}
