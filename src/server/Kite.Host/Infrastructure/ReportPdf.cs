using System.Globalization;
using Kite.Platform;
using QuestPDF.Fluent;
using QuestPDF.Helpers;
using QuestPDF.Infrastructure;

namespace Kite.Host.Infrastructure;

/// <summary>
/// A report as a printable PDF (master prompt 20: PDF and printing): A4, landscape when the table is wide, the business, title, period, branches and each
/// branch's "data as of" in the heading of every page, the totals at the end. Arabic reads right to left (shaped by QuestPDF, ADR 22).
/// </summary>
public static class ReportPdf
{
    public const int MaxRows = 5_000;
    private static readonly string[] Fonts = ["Segoe UI", "Tahoma", "DejaVu Sans", "Noto Sans Arabic"];

    public static byte[] Write(ReportTable r, bool arabic)
    {
        ArgumentNullException.ThrowIfNull(r);
        var cols = r.Columns;
        var wide = cols.Count > 7;
        var rows = r.Rows.Take(MaxRows).ToList();
        string L(string en, string ar) => arabic ? ar : en;
        string Stamp(DateTimeOffset t) => r.Local(t).ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        var asOf = string.Join(" · ", r.AsOf.Select(a => $"{a.Code} " + (a.Live ? L("live", "مباشر") : a.AsOf is { } t ? Stamp(t) : L("nothing received yet", "لم تصل بيانات بعد"))));
        static bool Right(ReportColumn c) => c.Kind is not (ReportKind.Text or ReportKind.Date or ReportKind.DateTime);

        return Document.Create(doc => doc.Page(page =>
        {
            page.Size(wide ? PageSizes.A4.Landscape() : PageSizes.A4);
            page.Margin(24);
            page.DefaultTextStyle(x => x.FontSize(cols.Count > 10 ? 6.5f : 8f).FontFamily(Fonts));
            if (arabic) page.ContentFromRightToLeft();
            page.Header().PaddingBottom(6).Column(h =>
            {
                h.Item().Row(row =>
                {
                    row.RelativeItem().Column(c =>
                    {
                        c.Item().Text(arabic ? r.BusinessAr : r.BusinessEn).Bold().FontSize(11);
                        c.Item().Text(arabic ? r.TitleAr : r.TitleEn).Bold().FontSize(14);
                    });
                    row.ConstantItem(170).AlignRight().Column(c =>
                    {
                        c.Item().AlignRight().Text(r.Period);
                        c.Item().AlignRight().Text(r.Scope);
                    });
                });
                h.Item().PaddingTop(2).Text($"{L("Data as of", "البيانات حتى")}: {asOf}").FontSize(7);
            });
            page.Content().Column(content =>
            {
                content.Item().Table(tb =>
                {
                    tb.ColumnsDefinition(cd =>
                    {
                        foreach (var c in cols)
                            if (c.Kind == ReportKind.Text) cd.RelativeColumn(2.2f); else cd.RelativeColumn(1f);
                    });
                    tb.Header(hd =>
                    {
                        foreach (var c in cols)
                            hd.Cell().Background(Colors.Grey.Lighten3).BorderBottom(1).Padding(2).Element(e => Right(c) ? e.AlignRight() : e).Text(arabic ? c.Ar : c.En).SemiBold();
                    });
                    var i = 0;
                    foreach (var row in rows)
                    {
                        var shade = i++ % 2 == 1;
                        foreach (var c in cols)
                        {
                            row.TryGetValue(c.KeyFor(arabic), out var v);
                            tb.Cell().Element(e => shade ? e.Background(Colors.Grey.Lighten5) : e).PaddingVertical(1).PaddingHorizontal(2)
                                .Element(e => Right(c) ? e.AlignRight() : e).Text(ReportTable.Format(c.Kind, v));
                        }
                    }
                    if (cols.Any(c => c.HasTotal))
                        for (var k = 0; k < cols.Count; k++)
                        {
                            var c = cols[k];
                            var text = c.HasTotal && r.Totals.TryGetValue(c.Key, out var tv) ? ReportTable.Format(c.Kind, tv) : k == 0 ? L("Total", "الإجمالي") : "";
                            tb.Cell().BorderTop(1).PaddingTop(2).PaddingHorizontal(2).Element(e => Right(c) ? e.AlignRight() : e).Text(text).Bold();
                        }
                });
                if (rows.Count == 0) content.Item().PaddingTop(8).Text(L("Nothing to show for this choice.", "لا توجد بيانات لهذا الاختيار.")).Italic();
                if (r.Rows.Count > MaxRows || r.Truncated)
                    content.Item().PaddingTop(6).Text(L($"The first {MaxRows:N0} rows are printed; the totals cover every row. Export to Excel for all of them.",
                        $"طُبعت أول {MaxRows:N0} صف؛ الإجماليات تشمل كل الصفوف. صدّر إلى Excel للحصول عليها كلها.")).Italic().FontSize(7);
            });
            page.Footer().Row(row =>
            {
                row.RelativeItem().Text($"KITE MOBILE ERP · {r.Id} · {L("printed", "طُبع")} {Stamp(r.GeneratedAt)}").FontSize(6.5f);
                row.RelativeItem().AlignRight().Text(x => { x.CurrentPageNumber().FontSize(6.5f); x.Span(" / ").FontSize(6.5f); x.TotalPages().FontSize(6.5f); });
            });
        })).GeneratePdf();
    }
}
