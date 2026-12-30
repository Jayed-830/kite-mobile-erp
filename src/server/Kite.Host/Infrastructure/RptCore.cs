using System.Globalization;
using Kite.Accounting;
using Kite.Persistence;
using Kite.Platform;

namespace Kite.Host.Infrastructure;

/// <summary>What a report is asked for: a period (or the "as at" date in To), one branch or all the user may see, and a search.</summary>
public sealed record ReportQuery(DateOnly From, DateOnly To, Guid? BranchId, string? Q);

/// <summary>Which parameters a report takes: a period, an "as at" date, or a search.</summary>
public enum ReportParams { Period, Date, Search }

/// <summary>A report in the catalogue (master prompt 20). Every report needs RPT.VIEW and the permission to see its subject.</summary>
public sealed record ReportDef(string Id, string Group, string TitleEn, string TitleAr, string DescEn, string DescAr, ReportParams Params,
    string Permission, string? Module, Func<ReportContext, Task<ReportData>> Run, bool Search = false);

public sealed record ReportData(IReadOnlyList<ReportColumn> Columns, IReadOnlyList<IReadOnlyDictionary<string, object?>> Rows);

/// <summary>A branch, and how current this server's figures for it are (blueprint 9.7, 17.7).</summary>
public sealed record BranchAsOfRow(Guid BranchId, string Code, string NameEn, string NameAr, bool IsHeadOffice, bool KeptHere, Guid? ServerId, string? ServerName,
    DateTime? AsOf, DateTime? LastContactAt, long? PendingAtBranch, long WaitingHere, long FailedHere)
{
    public DateTimeOffset? AsOfUtc => AsOf is { } a ? SyncStore.Utc(a) : null;
}

/// <summary>Everything a report's query needs.</summary>
public sealed class ReportContext(DbTx t, ReportQuery q, BusinessInfo biz, Guid[] held, DateOnly yearStart, bool businessWide = false)
{
    /// <summary>All branches asked for by a user who sees every branch: ledger lines without a branch belong in the consolidated figures.</summary>
    public bool BusinessWide { get; } = businessWide;
    public DbTx T { get; } = t;
    public ReportQuery Q { get; } = q;
    public BusinessInfo Biz { get; } = biz;
    /// <summary>The branches the report covers: kept on this server or sent here, that the user works at, and the one asked for.</summary>
    public Guid[] Held { get; } = held;
    public DateOnly YearStart { get; } = yearStart;

    /// <summary>The query parameters every report uses.</summary>
    public object Args => new
    {
        from = Q.From.ToDateTime(TimeOnly.MinValue), to = Q.To.ToDateTime(TimeOnly.MinValue), held = Held, tz = Biz.TimeZone, lim = RptCore.MaxFetch + 1,
        q = string.IsNullOrWhiteSpace(Q.Q) ? null : "%" + Q.Q.Trim().Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal) + "%",
        ys = YearStart.ToDateTime(TimeOnly.MinValue), wide = BusinessWide,
    };

    public async Task<ReportData> Rows(IReadOnlyList<ReportColumn> columns, string sql) =>
        new(columns, (await T.RowsAsync(sql, Args)).Cast<IReadOnlyDictionary<string, object?>>().ToList());
}

/// <summary>
/// Reporting (blueprint 2.2 "rpt", 9.7, 17.7; master prompt 19-20): the catalogue of reports, read through the read models (rpt.*) for the
/// consolidated figures and through each module's tables for the lists, never through a module's write path. Every report covers the
/// branches the user works at, one or all, and says per branch how current its figures are.
/// </summary>
public static class RptCore
{
    /// <summary>Rows fetched at most (exports); the screen shows the first <see cref="MaxScreen"/>.</summary>
    public const int MaxFetch = 100_000;
    public const int MaxScreen = 2_000;
    public const int MaxPeriodDays = 731;

    // ---------------------------------------------------------------- columns used again and again
    private static ReportColumn Branch => new("branch", "Branch", "الفرع", ReportKind.Text, ArKey: "branchAr");
    private static ReportColumn M(string key, string en, string ar, bool sum = true) => new(key, en, ar, ReportKind.Money, sum);
    private static ReportColumn N(string key, string en, string ar, bool sum = true) => new(key, en, ar, ReportKind.Count, sum);
    private static ReportColumn Qt(string key, string en, string ar, bool sum = true) => new(key, en, ar, ReportKind.Qty, sum);
    private static ReportColumn T(string key, string en, string ar, string? arKey = null) => new(key, en, ar, ReportKind.Text, ArKey: arKey);
    private static ReportColumn D(string key, string en, string ar) => new(key, en, ar, ReportKind.Date);
    private static ReportColumn Margin => new("margin", "Margin", "الهامش", ReportKind.Percent, Num: "profit", Den: "net");

    // Branch label, the filter on the branches a report covers, and a business day of a time.
    private const string BranchCols = """b.code || ' ' || b.name_en AS branch, b.code || ' ' || b.name_ar AS "branchAr", b.id AS "branchId" """;
    private static string In(string col) => $"{col} = ANY (@held)";
    private static string Day(string col) => $"({col} AT TIME ZONE @tz)::date";

    private const string Categories = """
        cat(code, en, ar, ord) AS (VALUES ('new_device','New phones','هواتف جديدة',1), ('used_device','Used phones','هواتف مستعملة',2),
          ('refurbished_device','Refurbished phones','هواتف مجددة',3), ('accessory','Accessories','إكسسوارات',4), ('spare_part','Spare parts','قطع غيار',5),
          ('service','Services and repairs','خدمات وصيانة',6), ('consumable','Consumables','مواد استهلاكية',7))
        """;
    private const string Conditions = """
        cond(code, en, ar) AS (VALUES ('brand_new','New','جديد'), ('used','Used','مستعمل'), ('refurbished','Refurbished','مجدد'), ('damaged','Damaged','تالف'),
          ('for_parts','For parts','لقطع الغيار'))
        """;
    // The phone's condition on the line, as the read model takes it (V0022).
    private const string LineCondition = "coalesce(l.device_condition, u.condition, 'brand_new')";
    private const string Sign = "CASE WHEN s.doc_type = 'credit_note' THEN -1 ELSE 1 END";

    public static readonly IReadOnlyList<ReportDef> All =
    [
        // ============================================================ sales
        new("sales-summary", "sales", "Sales summary", "ملخص المبيعات",
            "Invoices, credit notes, sales, VAT, cost and profit by branch.", "الفواتير وإشعارات الدائن والمبيعات والضريبة والتكلفة والربح حسب الفرع.",
            ReportParams.Period, Permissions.PosReportsView, "sales", c => c.Rows(
            [Branch, N("invoices", "Invoices", "الفواتير"), N("creditNotes", "Credit notes", "إشعارات دائن"), M("net", "Sales (net)", "المبيعات (صافي)"),
             M("tax", "VAT", "الضريبة"), M("gross", "Sales with VAT", "المبيعات مع الضريبة"), M("discount", "Discounts", "الخصومات"), M("cost", "Cost", "التكلفة"),
             M("profit", "Gross profit", "إجمالي الربح"), Margin],
            $"""
            SELECT {BranchCols}, coalesce(d.invoices, 0) AS invoices, coalesce(d.credit_notes, 0) AS "creditNotes", coalesce(s.net, 0) AS net, coalesce(s.tax, 0) AS tax,
                   coalesce(s.gross, 0) AS gross, coalesce(s.discount, 0) AS discount, coalesce(s.cost, 0) AS cost, coalesce(s.profit, 0) AS profit,
                   CASE WHEN coalesce(s.net, 0) <> 0 THEN round(s.profit / s.net, 4) END AS margin
              FROM core.branch b
              LEFT JOIN (SELECT branch_id, sum(net) AS net, sum(tax) AS tax, sum(gross) AS gross, sum(discount) AS discount, sum(cost) AS cost, sum(profit) AS profit
                           FROM rpt.sales_day WHERE day BETWEEN @from AND @to GROUP BY 1) s ON s.branch_id = b.id
              LEFT JOIN (SELECT branch_id, sum(docs) FILTER (WHERE doc_type <> 'credit_note') AS invoices, sum(docs) FILTER (WHERE doc_type = 'credit_note') AS credit_notes
                           FROM rpt.sales_docs_day WHERE day BETWEEN @from AND @to GROUP BY 1) d ON d.branch_id = b.id
             WHERE {In("b.id")}
             ORDER BY b.code
            """)),

        new("sales-by-category", "sales", "Sales by category", "المبيعات حسب الفئة",
            "New and used phones, accessories, spare parts and repairs, by branch.", "الهواتف الجديدة والمستعملة والإكسسوارات وقطع الغيار والصيانة، حسب الفرع.",
            ReportParams.Period, Permissions.PosReportsView, "sales", c => c.Rows(
            [Branch, T("category", "Category", "الفئة", "categoryAr"), N("lines", "Lines", "البنود"), Qt("qty", "Quantity", "الكمية"), M("net", "Sales (net)", "المبيعات (صافي)"),
             M("tax", "VAT", "الضريبة"), M("cost", "Cost", "التكلفة"), M("profit", "Gross profit", "إجمالي الربح"), Margin],
            $"""
            WITH {Categories}
            SELECT {BranchCols}, cat.en AS category, cat.ar AS "categoryAr", s.category AS "categoryCode", sum(s.lines)::bigint AS lines, sum(s.qty) AS qty,
                   sum(s.net) AS net, sum(s.tax) AS tax, sum(s.cost) AS cost, sum(s.profit) AS profit,
                   CASE WHEN sum(s.net) <> 0 THEN round(sum(s.profit) / sum(s.net), 4) END AS margin
              FROM rpt.sales_day s JOIN core.branch b ON b.id = s.branch_id JOIN cat ON cat.code = s.category
             WHERE {In("s.branch_id")} AND s.day BETWEEN @from AND @to
             GROUP BY b.id, b.code, b.name_en, b.name_ar, cat.en, cat.ar, cat.ord, s.category
             ORDER BY b.code, cat.ord
            """)),

        new("sales-by-day", "sales", "Sales by day", "المبيعات حسب اليوم",
            "Each day's invoices, sales and profit by branch.", "فواتير ومبيعات وربح كل يوم حسب الفرع.",
            ReportParams.Period, Permissions.PosReportsView, "sales", c => c.Rows(
            [D("day", "Day", "اليوم"), Branch, N("invoices", "Invoices", "الفواتير"), M("net", "Sales (net)", "المبيعات (صافي)"), M("tax", "VAT", "الضريبة"),
             M("gross", "Sales with VAT", "المبيعات مع الضريبة"), M("profit", "Gross profit", "إجمالي الربح"), new("margin", "Margin", "الهامش", ReportKind.Percent, Num: "profit", Den: "net")],
            $"""
            WITH days AS (SELECT branch_id, day, sum(net) AS net, sum(tax) AS tax, sum(gross) AS gross, sum(profit) AS profit FROM rpt.sales_day
                           WHERE {In("branch_id")} AND day BETWEEN @from AND @to GROUP BY 1, 2),
                 docs AS (SELECT branch_id, day, sum(docs) FILTER (WHERE doc_type <> 'credit_note') AS invoices FROM rpt.sales_docs_day
                           WHERE {In("branch_id")} AND day BETWEEN @from AND @to GROUP BY 1, 2)
            SELECT coalesce(d.day, o.day)::text AS day, {BranchCols}, coalesce(o.invoices, 0) AS invoices, coalesce(d.net, 0) AS net, coalesce(d.tax, 0) AS tax,
                   coalesce(d.gross, 0) AS gross, coalesce(d.profit, 0) AS profit, CASE WHEN coalesce(d.net, 0) <> 0 THEN round(d.profit / d.net, 4) END AS margin
              FROM days d FULL JOIN docs o ON o.branch_id = d.branch_id AND o.day = d.day
              JOIN core.branch b ON b.id = coalesce(d.branch_id, o.branch_id)
             ORDER BY coalesce(d.day, o.day), b.code
             LIMIT @lim
            """)),

        new("new-phones", "sales", "New phones sold", "الهواتف الجديدة المباعة",
            "Every new phone sold or returned, with its IMEI, price, cost and profit.", "كل هاتف جديد بيع أو أُرجع، مع رقم IMEI والسعر والتكلفة والربح.",
            ReportParams.Period, Permissions.PosReportsView, "sales", c => c.Rows(PhoneColumns(false), PhoneSql($"{LineCondition} = 'brand_new'"))),

        new("used-phones", "sales", "Used and refurbished phones sold", "الهواتف المستعملة والمجددة المباعة",
            "Every used, refurbished or damaged phone sold or returned.", "كل هاتف مستعمل أو مجدد أو تالف بيع أو أُرجع.",
            ReportParams.Period, Permissions.PosReportsView, "sales", c => c.Rows(PhoneColumns(true), PhoneSql($"{LineCondition} <> 'brand_new'"))),

        new("accessories", "sales", "Accessories sold", "الإكسسوارات المباعة",
            "Accessories and consumables sold, by branch and item.", "الإكسسوارات والمواد الاستهلاكية المباعة حسب الفرع والصنف.",
            ReportParams.Period, Permissions.PosReportsView, "sales", c => c.Rows(ItemColumns(false), ItemSql("('accessory','consumable')", false))),

        new("spare-parts", "sales", "Spare parts", "قطع الغيار",
            "Spare parts sold at the counter and used in repairs, by branch and item.", "قطع الغيار المباعة في المتجر والمستخدمة في الصيانة حسب الفرع والصنف.",
            ReportParams.Period, Permissions.PosReportsView, "sales", c => c.Rows(ItemColumns(true), ItemSql("('spare_part')", true))),

        new("trade-ins", "sales", "Trade-ins", "الاستبدال",
            "Every trade-in started in the period, its device, values and what became of it.", "كل عملية استبدال بدأت في الفترة، والجهاز والقيم وما آلت إليه.",
            ReportParams.Period, Permissions.TradeInView, "tradein", c => c.Rows(
            [D("date", "Date", "التاريخ"), Branch, T("number", "Number", "الرقم"), T("customer", "Customer", "العميل", "customerAr"), T("item", "Device", "الجهاز", "itemAr"),
             T("imei", "IMEI / serial", "IMEI / الرقم التسلسلي"), T("condition", "Condition", "الحالة", "conditionAr"), T("status", "Status", "الوضع", "statusAr"),
             M("guide", "Guide value", "القيمة الاسترشادية", false), M("offered", "Offered", "المعروض", false), M("taken", "Taken in at", "قيمة الاستلام"),
             T("settledBy", "Settled by", "طريقة التسوية", "settledByAr")],
            $"""
            WITH {Conditions},
                 st(code, en, ar) AS (VALUES ('open','Open','مفتوح'), ('accepted','Accepted','مقبول'), ('settled','Settled','مُسوّى'), ('rejected','Rejected','مرفوض'), ('cancelled','Cancelled','ملغى')),
                 sk(code, en, ar) AS (VALUES ('sale','Against a sale','مقابل بيع'), ('store_credit','Store credit','رصيد لدى المتجر'), ('cash','Cash paid out','نقدًا'))
            SELECT {Day("x.created_at")}::text AS date, {BranchCols}, x.number, cu.name_en AS customer, coalesce(cu.name_ar, cu.name_en) AS "customerAr",
                   p.name_en || coalesce(' ' || v.sku, '') AS item, p.name_ar || coalesce(' ' || v.sku, '') AS "itemAr", coalesce(x.imei1, x.serial) AS imei,
                   cond.en AS condition, cond.ar AS "conditionAr", st.en AS status, st.ar AS "statusAr", x.guide_value AS guide, x.offered_value AS offered,
                   CASE WHEN x.status IN ('accepted','settled') THEN coalesce(x.agreed_value, x.offered_value, 0) ELSE 0 END AS taken,
                   (SELECT string_agg(DISTINCT sk.en, ', ') FROM tradein.settlement z JOIN sk ON sk.code = z.kind WHERE z.tradein_id = x.id) AS "settledBy",
                   (SELECT string_agg(DISTINCT sk.ar, '، ') FROM tradein.settlement z JOIN sk ON sk.code = z.kind WHERE z.tradein_id = x.id) AS "settledByAr"
              FROM tradein.tradein x JOIN core.branch b ON b.id = x.branch_id
              LEFT JOIN crm.customer cu ON cu.id = x.customer_id
              LEFT JOIN catalog.variant v ON v.id = x.variant_id LEFT JOIN catalog.product p ON p.id = v.product_id
              LEFT JOIN cond ON cond.code = x.condition JOIN st ON st.code = x.status
             WHERE {In("x.branch_id")} AND {Day("x.created_at")} BETWEEN @from AND @to
             ORDER BY x.created_at, x.number
             LIMIT @lim
            """)),

        // ============================================================ stock
        new("inventory", "stock", "Stock on hand", "المخزون المتوفر",
            "Quantity and value of every item in every warehouse at the end of the day chosen.", "كمية وقيمة كل صنف في كل مستودع في نهاية اليوم المختار.",
            ReportParams.Date, Permissions.InvView, "inv", c => c.Rows(
            [Branch, T("warehouse", "Warehouse", "المستودع", "warehouseAr"), T("item", "Item", "الصنف", "itemAr"), T("sku", "SKU", "رمز الصنف"),
             T("type", "Type", "النوع", "typeAr"), Qt("qty", "Quantity", "الكمية"), M("avgCost", "Average cost", "متوسط التكلفة", false), M("value", "Value", "القيمة")],
            $"""
            WITH ty(code, en, ar) AS (VALUES ('device','Phone','هاتف'), ('accessory','Accessory','إكسسوار'), ('spare_part','Spare part','قطعة غيار'), ('consumable','Consumable','مادة استهلاكية'),
                                             ('service','Service','خدمة')),
                 m AS (SELECT branch_id, warehouse_id, variant_id, sum(qty) AS qty, sum(value) AS value FROM inv.stock_movement
                        WHERE {In("branch_id")} AND movement_at < ((@to::date + 1)::timestamp AT TIME ZONE @tz) GROUP BY 1, 2, 3
                       HAVING sum(qty) <> 0 OR sum(value) <> 0)
            SELECT {BranchCols}, w.code || ' ' || w.name_en AS warehouse, w.code || ' ' || w.name_ar AS "warehouseAr", p.name_en AS item, p.name_ar AS "itemAr", v.sku,
                   ty.en AS type, ty.ar AS "typeAr", m.qty, CASE WHEN m.qty <> 0 THEN round(m.value / m.qty, 3) END AS "avgCost", m.value
              FROM m JOIN core.branch b ON b.id = m.branch_id JOIN core.warehouse w ON w.id = m.warehouse_id
              JOIN catalog.variant v ON v.id = m.variant_id JOIN catalog.product p ON p.id = v.product_id LEFT JOIN ty ON ty.code = p.product_type
             WHERE @q::text IS NULL OR p.name_en ILIKE @q OR p.name_ar ILIKE @q OR v.sku ILIKE @q
             ORDER BY b.code, w.code, p.name_en, v.sku
             LIMIT @lim
            """), Search: true),

        new("stock-valuation", "stock", "Stock valuation", "تقييم المخزون",
            "Stock value by inventory account and branch, against the ledger.", "قيمة المخزون حسب حساب المخزون والفرع، مقارنة بالدفاتر.",
            ReportParams.Date, Permissions.InvView, "inv", c => c.Rows(
            [Branch, T("account", "Inventory account", "حساب المخزون", "accountAr"), Qt("qty", "Quantity", "الكمية"), M("value", "Stock value", "قيمة المخزون"),
             M("ledger", "Ledger balance", "رصيد الدفاتر"), M("difference", "Difference", "الفرق")],
            $"""
            WITH end_at AS (SELECT (@to::date + 1)::timestamp AT TIME ZONE @tz AS t),
                 mv AS (SELECT m.branch_id, m.device_unit_id, p.product_type, sum(m.qty) AS qty, sum(m.value) AS value
                          FROM inv.stock_movement m JOIN catalog.variant v ON v.id = m.variant_id JOIN catalog.product p ON p.id = v.product_id, end_at
                         WHERE {In("m.branch_id")} AND m.movement_at < end_at.t
                         GROUP BY 1, 2, 3),
                 cls AS (SELECT mv.branch_id,
                                CASE WHEN mv.product_type = 'device' THEN CASE WHEN coalesce(u.condition, 'brand_new') = 'brand_new' THEN '1400' ELSE '1410' END
                                     WHEN mv.product_type = 'spare_part' THEN '1430' ELSE '1420' END AS code,
                                sum(mv.qty) AS qty, sum(mv.value) AS value
                           FROM mv LEFT JOIN device.device_unit u ON u.id = mv.device_unit_id
                          WHERE mv.product_type <> 'service'
                          GROUP BY 1, 2),
                 led AS (SELECT l.branch_id, a.code, sum(l.debit - l.credit) AS balance FROM rpt.ledger_day l JOIN acct.account a ON a.id = l.account_id
                          WHERE {In("l.branch_id")} AND l.day <= @to AND a.code IN ('1400','1410','1420','1430') GROUP BY 1, 2),
                 k AS (SELECT b.id AS branch_id, x.code FROM core.branch b CROSS JOIN (VALUES ('1400'),('1410'),('1420'),('1430')) x(code) WHERE {In("b.id")})
            SELECT {BranchCols}, a.code || ' ' || a.name_en AS account, a.code || ' ' || a.name_ar AS "accountAr", coalesce(cls.qty, 0) AS qty,
                   coalesce(cls.value, 0) AS value, coalesce(led.balance, 0) AS ledger, coalesce(cls.value, 0) - coalesce(led.balance, 0) AS difference
              FROM k JOIN core.branch b ON b.id = k.branch_id JOIN acct.account a ON a.code = k.code
              LEFT JOIN cls ON cls.branch_id = k.branch_id AND cls.code = k.code
              LEFT JOIN led ON led.branch_id = k.branch_id AND led.code = k.code
             ORDER BY b.code, a.code
            """)),

        new("imei", "stock", "IMEI and serial numbers", "أرقام IMEI والأرقام التسلسلية",
            "Find any phone by IMEI, serial or model: where it is, its condition and its history dates.", "ابحث عن أي هاتف برقم IMEI أو الرقم التسلسلي أو الطراز: مكانه وحالته وتواريخه.",
            ReportParams.Search, Permissions.DeviceView, "device", c => c.Rows(
            [T("imei", "IMEI / serial", "IMEI / الرقم التسلسلي"), T("item", "Phone", "الهاتف", "itemAr"), Branch, T("condition", "Condition", "الحالة", "conditionAr"),
             T("status", "Status", "الوضع", "statusAr"), D("received", "Received", "الاستلام"), D("sold", "Sold", "البيع"), N("units", "Units", "الوحدات"),
             M("cost", "Cost", "التكلفة"), M("price", "Price", "السعر", false)],
            $"""
            WITH {Conditions},
                 st(code, en, ar) AS (VALUES ('in_stock','In stock','في المخزون'), ('under_inspection','Under inspection','قيد الفحص'),
                   ('returned_inspection','Returned, to inspect','مرتجع للفحص'), ('refurbishing','Refurbishing','قيد التجديد'), ('for_parts','For parts','لقطع الغيار'),
                   ('supplier_return','To return to supplier','للإرجاع للمورد'), ('sold','Sold','مباع'), ('in_transit','In transit','في الطريق'), ('quarantined','Held','محجوز'),
                   ('supplier_returned','Returned to supplier','أعيد للمورد'), ('written_off','Written off','مشطوب'), ('reversed','Reversed','ملغى'), ('fitted','Fitted in a repair','مركب في صيانة'))
            SELECT (SELECT string_agg(r.value, ' / ' ORDER BY r.kind, r.slot) FROM device.imei_registry r WHERE r.device_unit_id = u.id AND r.status = 'active') AS imei,
                   p.name_en || coalesce(' ' || v.sku, '') AS item, p.name_ar || coalesce(' ' || v.sku, '') AS "itemAr", {BranchCols},
                   cond.en AS condition, cond.ar AS "conditionAr", st.en AS status, st.ar AS "statusAr",
                   {Day("u.received_at")}::text AS received, CASE WHEN u.sold_at IS NOT NULL THEN {Day("u.sold_at")}::text END AS sold, 1 AS units,
                   u.accumulated_cost AS cost, u.selling_price AS price
              FROM device.device_unit u JOIN core.branch b ON b.id = u.branch_id
              JOIN catalog.variant v ON v.id = u.variant_id JOIN catalog.product p ON p.id = v.product_id
              JOIN cond ON cond.code = u.condition JOIN st ON st.code = u.status
             WHERE {In("u.branch_id")}
               AND (@q::text IS NULL OR p.name_en ILIKE @q OR p.name_ar ILIKE @q OR v.sku ILIKE @q
                    OR EXISTS (SELECT 1 FROM device.imei_registry r WHERE r.device_unit_id = u.id AND r.value ILIKE @q))
             ORDER BY u.received_at DESC, u.id
             LIMIT @lim
            """), Search: true),

        // ============================================================ repairs
        new("repairs", "repairs", "Repairs", "الصيانة",
            "Jobs received and delivered, outcomes, time to deliver and repair sales by branch.", "الأعمال المستلمة والمسلمة والنتائج ومدة التسليم ومبيعات الصيانة حسب الفرع.",
            ReportParams.Period, Permissions.RepairView, "repair", c => c.Rows(
            [Branch, N("received", "Received", "المستلمة"), N("delivered", "Delivered", "المسلمة"), N("repaired", "Repaired", "تم إصلاحها"),
             N("unrepairable", "Unrepairable", "غير قابلة للإصلاح"), N("cancelled", "Cancelled", "الملغاة"), N("open", "Open now", "مفتوحة الآن"),
             new("avgDays", "Days to deliver (average)", "متوسط أيام التسليم", ReportKind.Qty), M("net", "Repair sales (net)", "مبيعات الصيانة (صافي)"),
             M("cost", "Cost", "التكلفة"), M("profit", "Gross profit", "إجمالي الربح")],
            $"""
            WITH j AS (SELECT branch_id, count(*) FILTER (WHERE {Day("created_at")} BETWEEN @from AND @to) AS received,
                              count(*) FILTER (WHERE delivered_at IS NOT NULL AND {Day("delivered_at")} BETWEEN @from AND @to) AS delivered,
                              count(*) FILTER (WHERE delivered_at IS NOT NULL AND {Day("delivered_at")} BETWEEN @from AND @to AND outcome = 'repaired') AS repaired,
                              count(*) FILTER (WHERE {Day("updated_at")} BETWEEN @from AND @to AND outcome = 'unrepairable') AS unrepairable,
                              count(*) FILTER (WHERE {Day("updated_at")} BETWEEN @from AND @to AND status = 'cancelled') AS cancelled,
                              count(*) FILTER (WHERE status NOT IN ('delivered','cancelled')) AS open,
                              round(avg(extract(epoch FROM delivered_at - created_at) / 86400) FILTER (WHERE delivered_at IS NOT NULL AND {Day("delivered_at")} BETWEEN @from AND @to)::numeric, 1) AS avg_days
                         FROM repair.repair_job WHERE {In("branch_id")} GROUP BY 1),
                 m AS (SELECT s.branch_id, sum({Sign} * l.net_amount) AS net, sum({Sign} * l.cost_value) AS cost
                         FROM sales.sale s JOIN sales.sale_line l ON l.sale_id = s.id
                        WHERE {In("s.branch_id")} AND s.repair_job_id IS NOT NULL AND s.sale_date BETWEEN @from AND @to GROUP BY 1)
            SELECT {BranchCols}, coalesce(j.received, 0) AS received, coalesce(j.delivered, 0) AS delivered, coalesce(j.repaired, 0) AS repaired,
                   coalesce(j.unrepairable, 0) AS unrepairable, coalesce(j.cancelled, 0) AS cancelled, coalesce(j.open, 0) AS open, j.avg_days AS "avgDays",
                   coalesce(m.net, 0) AS net, coalesce(m.cost, 0) AS cost, coalesce(m.net, 0) - coalesce(m.cost, 0) AS profit
              FROM core.branch b LEFT JOIN j ON j.branch_id = b.id LEFT JOIN m ON m.branch_id = b.id
             WHERE {In("b.id")}
             ORDER BY b.code
            """)),

        new("technician-performance", "repairs", "Technician performance", "أداء الفنيين",
            "Each technician's delivered jobs, labour time, parts, repair sales and commission.", "الأعمال المسلمة ووقت العمل والقطع ومبيعات الصيانة والعمولة لكل فني.",
            ReportParams.Period, Permissions.RepairView, "repair", c => c.Rows(
            [T("technician", "Technician", "الفني", "technicianAr"), Branch, N("delivered", "Jobs delivered", "الأعمال المسلمة"), N("repaired", "Repaired", "تم إصلاحها"),
             N("minutes", "Labour minutes", "دقائق العمل"), M("parts", "Parts used (cost)", "القطع المستخدمة (تكلفة)"), M("net", "Repair sales (net)", "مبيعات الصيانة (صافي)"),
             M("commission", "Commission", "العمولة")],
            $"""
            WITH jobs AS (SELECT branch_id, technician_id, count(*) AS delivered, count(*) FILTER (WHERE outcome = 'repaired') AS repaired
                            FROM repair.repair_job WHERE {In("branch_id")} AND technician_id IS NOT NULL AND delivered_at IS NOT NULL AND {Day("delivered_at")} BETWEEN @from AND @to
                           GROUP BY 1, 2),
                 work AS (SELECT r.branch_id, coalesce(r.technician_id, j.technician_id) AS technician_id, sum(r.minutes) FILTER (WHERE r.kind = 'labour') AS minutes,
                                 sum(r.cost) FILTER (WHERE r.kind IN ('part','external')) AS parts
                            FROM repair.repair_line r JOIN repair.repair_job j ON j.id = r.job_id
                           WHERE {In("r.branch_id")} AND {Day("r.created_at")} BETWEEN @from AND @to AND coalesce(r.technician_id, j.technician_id) IS NOT NULL GROUP BY 1, 2),
                 sold AS (SELECT s.branch_id, j.technician_id, sum({Sign} * s.net_total) AS net
                            FROM sales.sale s JOIN repair.repair_job j ON j.id = s.repair_job_id
                           WHERE {In("s.branch_id")} AND s.sale_date BETWEEN @from AND @to AND j.technician_id IS NOT NULL GROUP BY 1, 2),
                 comm AS (SELECT branch_id, technician_id, sum(amount) AS amount FROM comm.accrual
                           WHERE {In("branch_id")} AND accrual_date BETWEEN @from AND @to GROUP BY 1, 2),
                 k AS (SELECT branch_id, technician_id FROM jobs UNION SELECT branch_id, technician_id FROM work UNION SELECT branch_id, technician_id FROM sold
                       UNION SELECT branch_id, technician_id FROM comm)
            SELECT coalesce(u.display_name_en, u.username) AS technician, coalesce(u.display_name_ar, u.display_name_en, u.username) AS "technicianAr", {BranchCols},
                   coalesce(jobs.delivered, 0) AS delivered, coalesce(jobs.repaired, 0) AS repaired, coalesce(work.minutes, 0) AS minutes, coalesce(work.parts, 0) AS parts,
                   coalesce(sold.net, 0) AS net, coalesce(comm.amount, 0) AS commission
              FROM k JOIN core.branch b ON b.id = k.branch_id LEFT JOIN iam."user" u ON u.id = k.technician_id
              LEFT JOIN jobs USING (branch_id, technician_id) LEFT JOIN work USING (branch_id, technician_id)
              LEFT JOIN sold USING (branch_id, technician_id) LEFT JOIN comm USING (branch_id, technician_id)
             ORDER BY 1, b.code
            """)),

        new("technician-commissions", "repairs", "Technician commissions", "عمولات الفنيين",
            "Commission earned, taken back, approved and paid, by technician and branch.", "العمولات المستحقة والمستردة والمعتمدة والمدفوعة حسب الفني والفرع.",
            ReportParams.Period, Permissions.CommView, "comm", c => c.Rows(
            [T("technician", "Technician", "الفني", "technicianAr"), Branch, N("jobs", "Jobs", "الأعمال"), M("earned", "Earned", "المستحقة"),
             M("clawedBack", "Taken back", "المستردة"), M("reversed", "Reversed", "الملغاة"), M("net", "Net commission", "صافي العمولة"),
             M("waiting", "Waiting for approval", "بانتظار الاعتماد"), M("approved", "Approved, unpaid", "معتمدة غير مدفوعة"), M("paid", "Paid", "المدفوعة")],
            $"""
            SELECT coalesce(u.display_name_en, u.username) AS technician, coalesce(u.display_name_ar, u.display_name_en, u.username) AS "technicianAr", {BranchCols},
                   count(DISTINCT a.job_id) FILTER (WHERE a.kind = 'repair') AS jobs,
                   coalesce(sum(a.amount) FILTER (WHERE a.kind = 'repair'), 0) AS earned, coalesce(sum(a.amount) FILTER (WHERE a.kind = 'clawback'), 0) AS "clawedBack",
                   coalesce(sum(a.amount) FILTER (WHERE a.kind = 'reversal'), 0) AS reversed, sum(a.amount) AS net,
                   coalesce(sum(a.amount) FILTER (WHERE a.status = 'accrued'), 0) AS waiting, coalesce(sum(a.amount) FILTER (WHERE a.status = 'approved'), 0) AS approved,
                   coalesce(sum(a.amount) FILTER (WHERE a.status = 'paid'), 0) AS paid
              FROM comm.accrual a JOIN core.branch b ON b.id = a.branch_id LEFT JOIN iam."user" u ON u.id = a.technician_id
             WHERE {In("a.branch_id")} AND a.accrual_date BETWEEN @from AND @to
             GROUP BY u.id, u.display_name_en, u.display_name_ar, u.username, b.id, b.code, b.name_en, b.name_ar
             ORDER BY 1, b.code
            """)),

        // ============================================================ customers and suppliers
        new("customer-credit", "parties", "Customer credit", "ائتمان العملاء",
            "What each customer owes at the end of the day chosen, how much is overdue, and the limit.", "ما يستحق على كل عميل في نهاية اليوم المختار، والمتأخر منه، وحد الائتمان.",
            ReportParams.Date, Permissions.CreditView, "credit", c => c.Rows(
            [T("customer", "Customer", "العميل", "customerAr"), T("number", "Number", "الرقم"), T("phone", "Phone", "الهاتف"), M("limit", "Credit limit", "حد الائتمان", false),
             M("balance", "Balance", "الرصيد"), M("overdue", "Overdue", "المتأخر"), M("available", "Available", "المتاح", false)],
            $"""
            WITH bal AS (SELECT coalesce(cu.merged_into_id, l.customer_id) AS customer_id, sum(l.amount) AS balance
                           FROM crm.credit_ledger l JOIN crm.customer cu ON cu.id = l.customer_id
                          WHERE {In("l.branch_id")} AND l.balance_type = 'receivable' AND l.doc_date <= @to GROUP BY 1),
                 due AS (SELECT coalesce(cu.merged_into_id, i.customer_id) AS customer_id,
                                sum(greatest(i.amount - coalesce((SELECT sum(a.amount) FROM crm.receivable_allocation a WHERE a.item_id = i.id
                                                                    AND {Day("a.created_at")} <= @to), 0), 0)) AS overdue
                           FROM crm.receivable_item i JOIN crm.customer cu ON cu.id = i.customer_id
                          WHERE {In("i.branch_id")} AND i.due_date < @to GROUP BY 1)
            SELECT cu.name_en AS customer, coalesce(cu.name_ar, cu.name_en) AS "customerAr", cu.number, cu.phone_e164 AS phone, ca.credit_limit AS "limit",
                   coalesce(bal.balance, 0) AS balance, least(coalesce(due.overdue, 0), greatest(coalesce(bal.balance, 0), 0)) AS overdue,
                   CASE WHEN ca.credit_limit IS NOT NULL THEN ca.credit_limit - coalesce(bal.balance, 0) END AS available
              FROM bal FULL JOIN due USING (customer_id) JOIN crm.customer cu ON cu.id = customer_id
              LEFT JOIN crm.credit_account ca ON ca.customer_id = cu.id
             WHERE coalesce(bal.balance, 0) <> 0 OR coalesce(due.overdue, 0) <> 0
             ORDER BY coalesce(bal.balance, 0) DESC, cu.number
             LIMIT @lim
            """)),

        new("supplier-balances", "parties", "Supplier balances", "أرصدة الموردين",
            "What the business owes each supplier at the end of the day chosen, and how much is overdue.", "ما على العمل لكل مورد في نهاية اليوم المختار، والمتأخر منه.",
            ReportParams.Date, Permissions.SupplierView, "purch", c => c.Rows(
            [T("supplier", "Supplier", "المورد", "supplierAr"), T("number", "Number", "الرقم"), N("invoices", "Open invoices", "الفواتير المفتوحة"),
             M("balance", "Balance", "الرصيد"), M("overdue", "Overdue", "المتأخر")],
            $"""
            WITH l AS (SELECT coalesce(s.merged_into_id, l.supplier_id) AS supplier_id, l.amount, coalesce(l.due_date, l.doc_date) AS due,
                              l.amount - coalesce((SELECT sum(a.amount) FROM purch.supplier_allocation a WHERE a.debit_entry_id = l.id), 0)
                                       + coalesce((SELECT sum(a.amount) FROM purch.supplier_allocation a WHERE a.credit_entry_id = l.id), 0) AS open
                         FROM purch.supplier_ledger l JOIN purch.supplier s ON s.id = l.supplier_id
                        WHERE {In("l.branch_id")} AND l.doc_date <= @to)
            SELECT s.name_en AS supplier, coalesce(s.name_ar, s.name_en) AS "supplierAr", s.number, count(*) FILTER (WHERE l.open > 0) AS invoices,
                   sum(l.amount) AS balance, coalesce(sum(l.open) FILTER (WHERE l.open > 0 AND l.due < @to), 0) AS overdue
              FROM l JOIN purch.supplier s ON s.id = l.supplier_id
             GROUP BY s.id, s.name_en, s.name_ar, s.number
            HAVING sum(l.amount) <> 0 OR coalesce(sum(l.open) FILTER (WHERE l.open > 0 AND l.due < @to), 0) <> 0
             ORDER BY sum(l.amount) DESC, s.number
             LIMIT @lim
            """)),

        new("purchases", "parties", "Purchases", "المشتريات",
            "Posted supplier invoices by branch and supplier.", "فواتير الموردين المرحلة حسب الفرع والمورد.",
            ReportParams.Period, Permissions.PurchView, "purch", c => c.Rows(
            [Branch, T("supplier", "Supplier", "المورد", "supplierAr"), N("invoices", "Invoices", "الفواتير"), M("net", "Net", "الصافي"), M("tax", "VAT", "الضريبة"),
             M("gross", "Total", "الإجمالي")],
            $"""
            SELECT {BranchCols}, s.name_en AS supplier, coalesce(s.name_ar, s.name_en) AS "supplierAr", count(*) AS invoices, sum(p.net_total) AS net,
                   sum(p.tax_total) AS tax, sum(p.gross_total) AS gross
              FROM purch.purchase_invoice p JOIN core.branch b ON b.id = p.branch_id JOIN purch.supplier s ON s.id = p.supplier_id
             WHERE {In("p.branch_id")} AND p.status = 'posted' AND p.invoice_date BETWEEN @from AND @to
             GROUP BY b.id, b.code, b.name_en, b.name_ar, s.id, s.name_en, s.name_ar
             ORDER BY b.code, sum(p.gross_total) DESC
            """)),

        new("expenses", "accounts", "Expenses", "المصروفات",
            "Expenses recorded, by branch and account.", "المصروفات المسجلة حسب الفرع والحساب.",
            ReportParams.Period, Permissions.ExpView, "exp", c => c.Rows(
            [Branch, T("account", "Account", "الحساب", "accountAr"), N("count", "Expenses", "المصروفات"), M("net", "Net", "الصافي"), M("tax", "VAT", "الضريبة"),
             M("gross", "Total", "الإجمالي")],
            $"""
            SELECT {BranchCols}, a.code || ' ' || a.name_en AS account, a.code || ' ' || a.name_ar AS "accountAr", count(*) AS count, sum(e.net_amount) AS net,
                   sum(e.tax_amount) AS tax, sum(e.gross_amount) AS gross
              FROM exp.expense e JOIN core.branch b ON b.id = e.branch_id JOIN acct.account a ON a.id = e.account_id
             WHERE {In("e.branch_id")} AND e.expense_date BETWEEN @from AND @to
             GROUP BY b.id, b.code, b.name_en, b.name_ar, a.code, a.name_en, a.name_ar
             ORDER BY b.code, a.code
            """)),

        // ============================================================ accounts
        new("vat", "accounts", "VAT", "ضريبة القيمة المضافة",
            "VAT charged on sales and VAT paid on purchases and expenses, by branch.", "الضريبة المحصلة على المبيعات والمدفوعة على المشتريات والمصروفات حسب الفرع.",
            ReportParams.Period, Permissions.AcctView, null, c => c.Rows(
            [Branch, M("salesNet", "Sales (net)", "المبيعات (صافي)"), M("outputVat", "VAT on sales", "ضريبة المبيعات"), M("purchasesNet", "Purchases and expenses (net)", "المشتريات والمصروفات (صافي)"),
             M("inputVat", "VAT on purchases and expenses", "ضريبة المشتريات والمصروفات"), M("netVat", "VAT due", "الضريبة المستحقة")],
            $"""
            WITH o AS (SELECT branch_id, sum(net) AS net, sum(tax) AS tax FROM rpt.sales_day WHERE {In("branch_id")} AND day BETWEEN @from AND @to GROUP BY 1),
                 i AS (SELECT branch_id, sum(net) AS net, sum(tax) AS tax FROM (
                         SELECT branch_id, net_total AS net, tax_total AS tax FROM purch.purchase_invoice WHERE {In("branch_id")} AND status = 'posted' AND invoice_date BETWEEN @from AND @to
                         UNION ALL
                         SELECT branch_id, net_amount, tax_amount FROM exp.expense WHERE {In("branch_id")} AND expense_date BETWEEN @from AND @to) x GROUP BY 1)
            SELECT {BranchCols}, coalesce(o.net, 0) AS "salesNet", coalesce(o.tax, 0) AS "outputVat", coalesce(i.net, 0) AS "purchasesNet", coalesce(i.tax, 0) AS "inputVat",
                   coalesce(o.tax, 0) - coalesce(i.tax, 0) AS "netVat"
              FROM core.branch b LEFT JOIN o ON o.branch_id = b.id LEFT JOIN i ON i.branch_id = b.id
             WHERE {In("b.id")}
             ORDER BY b.code
            """)),

        new("gross-profit", "accounts", "Gross profit", "إجمالي الربح",
            "Revenue less cost of sales from the ledger, by branch.", "الإيرادات ناقص تكلفة المبيعات من الدفاتر، حسب الفرع.",
            ReportParams.Period, Permissions.AcctView, null, c => c.Rows(
            [Branch, M("revenue", "Revenue", "الإيرادات"), M("cost", "Cost of sales", "تكلفة المبيعات"), M("profit", "Gross profit", "إجمالي الربح"),
             new("margin", "Margin", "الهامش", ReportKind.Percent, Num: "profit", Den: "revenue")],
            Profit(net: false))),

        new("net-profit", "accounts", "Net profit", "صافي الربح",
            "Revenue, cost of sales, expenses and net profit from the ledger, by branch.", "الإيرادات وتكلفة المبيعات والمصروفات وصافي الربح من الدفاتر، حسب الفرع.",
            ReportParams.Period, Permissions.AcctView, null, c => c.Rows(
            [Branch, M("revenue", "Revenue", "الإيرادات"), M("cost", "Cost of sales", "تكلفة المبيعات"), M("gross", "Gross profit", "إجمالي الربح"),
             M("expenses", "Expenses", "المصروفات"), M("profit", "Net profit", "صافي الربح"), new("margin", "Net margin", "هامش صافي الربح", ReportKind.Percent, Num: "profit", Den: "revenue")],
            Profit(net: true))),

        new("cash-flow", "accounts", "Cash and bank", "النقدية والبنك",
            "Opening, money in, money out and closing of every cash, card and bank account, by branch.", "الرصيد الافتتاحي والوارد والصادر والختامي لكل حساب نقدية وبطاقات وبنك، حسب الفرع.",
            ReportParams.Period, Permissions.AcctView, null, c => c.Rows(
            [Branch, T("account", "Account", "الحساب", "accountAr"), M("opening", "Opening", "الافتتاحي"), M("moneyIn", "Money in", "الوارد"),
             M("moneyOut", "Money out", "الصادر"), M("closing", "Closing", "الختامي")],
            $"""
            SELECT {BranchCols}, a.code || ' ' || a.name_en AS account, a.code || ' ' || a.name_ar AS "accountAr",
                   coalesce(sum(l.debit - l.credit) FILTER (WHERE l.day < @from), 0) AS opening,
                   coalesce(sum(l.debit) FILTER (WHERE l.day BETWEEN @from AND @to), 0) AS "moneyIn",
                   coalesce(sum(l.credit) FILTER (WHERE l.day BETWEEN @from AND @to), 0) AS "moneyOut",
                   coalesce(sum(l.debit - l.credit), 0) AS closing
              FROM rpt.ledger_day l JOIN acct.account a ON a.id = l.account_id JOIN core.branch b ON b.id = l.branch_id
             WHERE {In("l.branch_id")} AND a.cash_flow_class = 'cash' AND l.day <= @to
             GROUP BY b.id, b.code, b.name_en, b.name_ar, a.code, a.name_en, a.name_ar
             ORDER BY b.code, a.code
            """)),

        new("branch-comparison", "owner", "Branch comparison", "مقارنة الفروع",
            "Sales, profit, expenses, repairs, trade-ins, stock and money owed, branch by branch.", "المبيعات والربح والمصروفات والصيانة والاستبدال والمخزون والذمم، فرعًا بفرع.",
            ReportParams.Period, Permissions.PosReportsView, null, c => c.Rows(
            [Branch, N("invoices", "Invoices", "الفواتير"), M("net", "Sales (net)", "المبيعات (صافي)"), M("profit", "Gross profit", "إجمالي الربح"), Margin,
             M("expenses", "Expenses", "المصروفات"), N("repairs", "Repairs delivered", "الصيانة المسلمة"), N("tradeIns", "Trade-ins taken", "الاستبدال المقبول"),
             M("stock", "Stock value", "قيمة المخزون"), M("receivable", "Customers owe", "مستحق على العملاء")],
            $"""
            WITH s AS (SELECT branch_id, sum(net) AS net, sum(profit) AS profit FROM rpt.sales_day WHERE {In("branch_id")} AND day BETWEEN @from AND @to GROUP BY 1),
                 d AS (SELECT branch_id, sum(docs) FILTER (WHERE doc_type <> 'credit_note') AS invoices FROM rpt.sales_docs_day WHERE {In("branch_id")} AND day BETWEEN @from AND @to GROUP BY 1),
                 e AS (SELECT l.branch_id, sum(l.debit - l.credit) AS expenses FROM rpt.ledger_day l JOIN acct.account a ON a.id = l.account_id
                        WHERE {In("l.branch_id")} AND l.day BETWEEN @from AND @to AND NOT l.year_end AND a.type = 'expense' AND a.code NOT LIKE '5%' GROUP BY 1),
                 r AS (SELECT branch_id, count(*) AS n FROM repair.repair_job WHERE {In("branch_id")} AND delivered_at IS NOT NULL AND {Day("delivered_at")} BETWEEN @from AND @to GROUP BY 1),
                 t AS (SELECT branch_id, count(*) AS n FROM tradein.tradein WHERE {In("branch_id")} AND status IN ('accepted','settled') AND {Day("coalesce(accepted_at, created_at)")} BETWEEN @from AND @to GROUP BY 1),
                 k AS (SELECT branch_id, sum(value) AS v FROM inv.stock_movement WHERE {In("branch_id")} AND movement_at < ((@to::date + 1)::timestamp AT TIME ZONE @tz) GROUP BY 1),
                 c AS (SELECT branch_id, sum(amount) AS v FROM crm.credit_ledger WHERE {In("branch_id")} AND balance_type = 'receivable' AND doc_date <= @to GROUP BY 1)
            SELECT {BranchCols}, coalesce(d.invoices, 0) AS invoices, coalesce(s.net, 0) AS net, coalesce(s.profit, 0) AS profit,
                   CASE WHEN coalesce(s.net, 0) <> 0 THEN round(s.profit / s.net, 4) END AS margin, coalesce(e.expenses, 0) AS expenses,
                   coalesce(r.n, 0) AS repairs, coalesce(t.n, 0) AS "tradeIns", coalesce(k.v, 0) AS stock, coalesce(c.v, 0) AS receivable
              FROM core.branch b LEFT JOIN s ON s.branch_id = b.id LEFT JOIN d ON d.branch_id = b.id LEFT JOIN e ON e.branch_id = b.id
              LEFT JOIN r ON r.branch_id = b.id LEFT JOIN t ON t.branch_id = b.id LEFT JOIN k ON k.branch_id = b.id LEFT JOIN c ON c.branch_id = b.id
             WHERE {In("b.id")}
             ORDER BY b.code
            """)),

        new("consolidated-accounting", "owner", "Consolidated trial balance", "ميزان المراجعة الموحد",
            "Every account's balance at the end of the period, one column per branch and the business total.", "رصيد كل حساب في نهاية الفترة، عمود لكل فرع وإجمالي العمل.",
            ReportParams.Period, Permissions.AcctView, null, ConsolidatedAsync),
    ];

    public static ReportDef? Find(string id) => All.FirstOrDefault(r => r.Id == id);

    // ---------------------------------------------------------------- shared queries
    private static ReportColumn[] PhoneColumns(bool used) =>
    [
        D("date", "Date", "التاريخ"), Branch, T("number", "Document", "المستند"), T("item", "Phone", "الهاتف", "itemAr"), T("imei", "IMEI / serial", "IMEI / الرقم التسلسلي"),
        .. used ? new[] { T("condition", "Condition", "الحالة", "conditionAr") } : [],
        Qt("qty", "Quantity", "الكمية"), M("net", "Sales (net)", "المبيعات (صافي)"), M("tax", "VAT", "الضريبة"), M("cost", "Cost", "التكلفة"), M("profit", "Gross profit", "إجمالي الربح"),
    ];

    private static string PhoneSql(string condition) => $"""
        WITH {Conditions}
        SELECT s.sale_date::text AS date, {BranchCols}, s.number, coalesce(p.name_en, l.description_en) || coalesce(' ' || v.sku, '') AS item,
               coalesce(p.name_ar, l.description_ar, l.description_en) || coalesce(' ' || v.sku, '') AS "itemAr",
               (SELECT string_agg(r.value, ' / ' ORDER BY r.kind, r.slot) FROM device.imei_registry r WHERE r.device_unit_id = l.device_unit_id AND r.status = 'active') AS imei,
               cond.en AS condition, cond.ar AS "conditionAr",
               {Sign} * l.qty AS qty, {Sign} * l.net_amount AS net, {Sign} * l.tax_amount AS tax, {Sign} * l.cost_value AS cost, {Sign} * (l.net_amount - l.cost_value) AS profit
          FROM sales.sale s JOIN sales.sale_line l ON l.sale_id = s.id JOIN core.branch b ON b.id = s.branch_id
          LEFT JOIN device.device_unit u ON u.id = l.device_unit_id
          LEFT JOIN catalog.variant v ON v.id = l.variant_id LEFT JOIN catalog.product p ON p.id = v.product_id
          LEFT JOIN cond ON cond.code = {LineCondition}
         WHERE {In("s.branch_id")} AND s.sale_date BETWEEN @from AND @to AND l.product_type = 'device' AND {condition}
         ORDER BY s.sale_date, s.number, l.line_no
         LIMIT @lim
        """;

    private static ReportColumn[] ItemColumns(bool parts) =>
    [
        Branch, T("item", "Item", "الصنف", "itemAr"), T("sku", "SKU", "رمز الصنف"), Qt("qty", "Sold", "المباع"), M("net", "Sales (net)", "المبيعات (صافي)"),
        M("cost", "Cost", "التكلفة"), M("profit", "Gross profit", "إجمالي الربح"),
        .. parts ? new[] { Qt("usedQty", "Used in repairs", "المستخدم في الصيانة"), M("usedCost", "Repair use (cost)", "تكلفة المستخدم في الصيانة") } : [],
    ];

    private static string ItemSql(string types, bool parts) => $"""
        WITH sold AS (SELECT s.branch_id, l.variant_id, sum({Sign} * l.qty) AS qty, sum({Sign} * l.net_amount) AS net, sum({Sign} * l.cost_value) AS cost
                        FROM sales.sale s JOIN sales.sale_line l ON l.sale_id = s.id
                       WHERE {In("s.branch_id")} AND s.sale_date BETWEEN @from AND @to AND l.product_type IN {types} AND l.variant_id IS NOT NULL GROUP BY 1, 2),
             used AS (SELECT r.branch_id, r.variant_id, sum(r.qty) AS qty, sum(r.cost) AS cost FROM repair.repair_line r
                       WHERE {(parts ? "true" : "false")} AND {In("r.branch_id")} AND r.kind = 'part' AND r.product_type IN {types} AND {Day("r.created_at")} BETWEEN @from AND @to
                       GROUP BY 1, 2)
        SELECT {BranchCols}, p.name_en AS item, p.name_ar AS "itemAr", v.sku, coalesce(sold.qty, 0) AS qty, coalesce(sold.net, 0) AS net, coalesce(sold.cost, 0) AS cost,
               coalesce(sold.net, 0) - coalesce(sold.cost, 0) AS profit, coalesce(used.qty, 0) AS "usedQty", coalesce(used.cost, 0) AS "usedCost"
          FROM sold FULL JOIN used USING (branch_id, variant_id)
          JOIN core.branch b ON b.id = branch_id JOIN catalog.variant v ON v.id = variant_id JOIN catalog.product p ON p.id = v.product_id
         ORDER BY b.code, coalesce(sold.net, 0) DESC, p.name_en
         LIMIT @lim
        """;

    // Revenue (4xxx) and cost of sales (5xxx) and, for net profit, the other expenses (6xxx), from the ledger read model; the year-end close left out.
    private static string Profit(bool net) => $"""
        WITH x AS (SELECT l.branch_id, sum(l.credit - l.debit) FILTER (WHERE a.type = 'revenue') AS revenue,
                          sum(l.debit - l.credit) FILTER (WHERE a.type = 'expense' AND a.code LIKE '5%') AS cost,
                          sum(l.debit - l.credit) FILTER (WHERE a.type = 'expense' AND a.code NOT LIKE '5%') AS expenses
                     FROM rpt.ledger_day l JOIN acct.account a ON a.id = l.account_id
                    WHERE {In("l.branch_id")} AND l.day BETWEEN @from AND @to AND NOT l.year_end GROUP BY 1)
        SELECT {BranchCols}, coalesce(x.revenue, 0) AS revenue, coalesce(x.cost, 0) AS cost,
               {(net ? """coalesce(x.revenue, 0) - coalesce(x.cost, 0) AS gross, coalesce(x.expenses, 0) AS expenses, coalesce(x.revenue, 0) - coalesce(x.cost, 0) - coalesce(x.expenses, 0) AS profit,"""
                     : """coalesce(x.revenue, 0) - coalesce(x.cost, 0) AS profit,""")}
               CASE WHEN coalesce(x.revenue, 0) <> 0
                    THEN round((coalesce(x.revenue, 0) - coalesce(x.cost, 0){(net ? " - coalesce(x.expenses, 0)" : "")}) / x.revenue, 4) END AS margin
          FROM core.branch b LEFT JOIN x ON x.branch_id = b.id
         WHERE {In("b.id")}
         ORDER BY b.code
        """;

    /// <summary>
    /// The trial balance at the end of the period with one column per branch (17.7 consolidated): balance sheet accounts from the start, revenue and
    /// expenses from the start of the fiscal year, and the result of earlier years not yet closed on its own line, so each column balances.
    /// </summary>
    private static async Task<ReportData> ConsolidatedAsync(ReportContext c)
    {
        var branches = (await c.T.QueryAsync<(Guid Id, string Code, string NameEn, string NameAr)>(
            $"SELECT id, code, name_en, name_ar FROM core.branch b WHERE {In("b.id")} ORDER BY code", c.Args)).ToList();
        var lines = await c.T.QueryAsync<(string Code, string NameEn, string NameAr, string Type, Guid? Branch, decimal Balance)>($"""
            SELECT CASE WHEN a.type IN ('revenue','expense') AND l.day < @ys THEN '3990' ELSE a.code END,
                   CASE WHEN a.type IN ('revenue','expense') AND l.day < @ys THEN 'Result of earlier years not yet closed' ELSE a.name_en END,
                   CASE WHEN a.type IN ('revenue','expense') AND l.day < @ys THEN 'نتيجة سنوات سابقة لم تُقفل' ELSE a.name_ar END,
                   a.type, l.branch_id, sum(l.debit - l.credit)
              FROM rpt.ledger_day l JOIN acct.account a ON a.id = l.account_id
             WHERE ({In("l.branch_id")} OR (@wide AND l.branch_id IS NULL)) AND l.day <= @to AND NOT (l.year_end AND l.day >= @ys)
             GROUP BY 1, 2, 3, 4, 5
            """, c.Args);
        var columns = new List<ReportColumn> { T("account", "Account", "الحساب", "accountAr") };
        columns.AddRange(branches.Select(b => M("b_" + b.Code, b.Code + " " + b.NameEn, b.Code + " " + b.NameAr)));
        // Lines posted for the business as a whole (no branch), shown only when there are any.
        var noBranch = lines.Any(l => l.Branch is null && l.Balance != 0);
        if (noBranch) columns.Add(M("b_none", "No branch", "بدون فرع"));
        columns.Add(M("total", "Business total", "إجمالي العمل"));
        var rows = lines.GroupBy(l => (l.Code, l.NameEn, l.NameAr)).OrderBy(g => g.Key.Code, StringComparer.Ordinal)
            .Select(g =>
            {
                var row = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["account"] = g.Key.Code + " " + g.Key.NameEn, ["accountAr"] = g.Key.Code + " " + g.Key.NameAr, ["accountCode"] = g.Key.Code,
                };
                foreach (var b in branches) row["b_" + b.Code] = g.Where(x => x.Branch == b.Id).Sum(x => x.Balance);
                if (noBranch) row["b_none"] = g.Where(x => x.Branch is null).Sum(x => x.Balance);
                row["total"] = g.Sum(x => x.Balance);
                return (IReadOnlyDictionary<string, object?>)row;
            })
            .Where(r => (decimal)r["total"]! != 0 || branches.Any(b => (decimal)r["b_" + b.Code]! != 0))
            .ToList();
        return new ReportData(columns, rows);
    }

    // ---------------------------------------------------------------- running a report
    /// <summary>Every branch this server holds and how current it is: live for the ones kept here, the sync position for the ones sent here.</summary>
    public static async Task<IReadOnlyList<BranchAsOfRow>> BranchAsOfAsync(DbTx t) =>
        (await t.QueryAsync<BranchAsOfRow>("""
            SELECT branch_id AS BranchId, code AS Code, name_en AS NameEn, name_ar AS NameAr, is_head_office AS IsHeadOffice, kept_here AS KeptHere,
                   server_id AS ServerId, server_name AS ServerName, as_of AS AsOf, last_contact_at AS LastContactAt, pending_at_branch::bigint AS PendingAtBranch,
                   waiting_here::bigint AS WaitingHere, failed_here::bigint AS FailedHere
              FROM rpt.branch_as_of()
            """)).ToList();

    /// <summary>The branches a report covers: held here, that the user works at, and the one asked for.</summary>
    public static async Task<List<BranchAsOfRow>> CoveredAsync(DbTx t, AccessScope scope, Guid? branchId)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var held = (await BranchAsOfAsync(t)).Where(b => scope.CanSee(b.BranchId) && (branchId is null || b.BranchId == branchId)).ToList();
        if (branchId is not null && held.Count == 0)
            throw new KiteException(ErrorCodes.NotFound, "That branch's figures are not on this server, or you do not work at that branch.", 404, "branchId");
        return held;
    }

    /// <summary>Brings the read models up to date with every committed change (blueprint 9.7). Several rounds when much has changed.</summary>
    public static async Task<int> RefreshAsync(KiteDb db, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(db);
        var total = 0;
        for (var round = 0; round < 40; round++)
        {
            var n = await db.InTransactionAsync(AccessScope.System, ActorContext.System, t => t.ExecuteScalarAsync<int>("SELECT rpt.refresh(5000)"), ct);
            if (n == 0) break;
            total += n;
        }
        return total;
    }

    public static (DateOnly From, DateOnly To) Range(ReportDef def, DateOnly? from, DateOnly? to, DateOnly? date, DateOnly today)
    {
        ArgumentNullException.ThrowIfNull(def);
        if (def.Params != ReportParams.Period)
        {
            var d = date ?? to ?? today;
            return (d, d);
        }
        var f = from ?? new DateOnly(today.Year, today.Month, 1);
        var e = to ?? today;
        if (e < f) throw new KiteException(ErrorCodes.Validation, "The end date is on or after the start date.", 400, "to");
        if (e.DayNumber - f.DayNumber >= MaxPeriodDays) throw new KiteException(ErrorCodes.Validation, "Choose a period of two years or less.", 400, "from");
        return (f, e);
    }

    /// <summary>Runs a report in the caller's branch scope (row-level security) and returns it with each covered branch's "data as of".</summary>
    public static async Task<(ReportTable Table, List<BranchAsOfRow> Covered, int RowCount)> RunAsync(DbTx t, ReportDef def, ReportQuery q, AccessScope scope, bool arabic)
    {
        ArgumentNullException.ThrowIfNull(t);
        ArgumentNullException.ThrowIfNull(def);
        ArgumentNullException.ThrowIfNull(q);
        var biz = await BusinessInfo.LoadAsync(t);
        var covered = await CoveredAsync(t, scope, q.BranchId);
        var ysMonth = await t.ExecuteScalarAsync<short>("SELECT fiscal_year_start_month FROM core.business WHERE id = @id", new { id = biz.Id });
        var yearStart = FiscalCalendar.YearContaining(q.To, ysMonth)[0].StartsOn;
        var data = await def.Run(new ReportContext(t, q, biz, covered.Select(b => b.BranchId).ToArray(), yearStart, scope.AllBranches && q.BranchId is null));
        var rows = data.Rows;
        var truncated = rows.Count > MaxFetch;
        if (truncated) rows = rows.Take(MaxFetch).ToList();
        var period = def.Params switch
        {
            ReportParams.Period => arabic ? $"من {q.From:yyyy-MM-dd} إلى {q.To:yyyy-MM-dd}" : $"{q.From:yyyy-MM-dd} to {q.To:yyyy-MM-dd}",
            ReportParams.Date => arabic ? $"في نهاية يوم {q.To:yyyy-MM-dd}" : $"At the end of {q.To:yyyy-MM-dd}",
            _ => string.IsNullOrWhiteSpace(q.Q) ? (arabic ? "الكل" : "All") : (arabic ? $"بحث: {q.Q.Trim()}" : $"Search: {q.Q.Trim()}"),
        };
        var codes = string.Join(", ", covered.Select(b => b.Code));
        var scopeText = q.BranchId is not null
            ? (arabic ? $"الفرع {covered[0].Code} {covered[0].NameAr}" : $"Branch {covered[0].Code} {covered[0].NameEn}")
            : (arabic ? $"الفروع: {codes}" : $"Branches: {codes}");
        var now = t.Clock.UtcNow;
        var table = new ReportTable
        {
            Id = def.Id, TitleEn = def.TitleEn, TitleAr = def.TitleAr, BusinessEn = biz.SellerNameEn, BusinessAr = biz.SellerNameAr,
            Period = period, Scope = scopeText, Columns = data.Columns, Rows = rows, Totals = ReportTable.Sum(data.Columns, rows),
            AsOf = covered.Select(b => new ReportAsOf(b.BranchId, b.Code, b.NameEn, b.NameAr, b.KeptHere, b.KeptHere ? now : b.AsOfUtc)).ToList(),
            GeneratedAt = now, Truncated = truncated, Zone = BusinessDay.Zone(biz.TimeZone),
        };
        return (table, covered, rows.Count);
    }

    /// <summary>The report as the web app gets it: columns, the first rows, the totals over every row, and each branch's "data as of".</summary>
    public static object ToJson(ReportDef def, ReportQuery q, ReportTable r, IReadOnlyList<BranchAsOfRow> covered) => new
    {
        id = def.Id, group = def.Group, titleEn = def.TitleEn, titleAr = def.TitleAr, @params = def.Params.ToString().ToLowerInvariant(), search = def.Search,
        from = q.From.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), to = q.To.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), branchId = q.BranchId, q = q.Q,
        columns = r.Columns.Select(c => new { key = c.Key, en = c.En, ar = c.Ar, kind = c.Kind.ToString().ToLowerInvariant(), total = c.HasTotal, arKey = c.ArKey }),
        rows = r.Rows.Take(MaxScreen), rowCount = r.Rows.Count, shown = Math.Min(r.Rows.Count, MaxScreen), truncated = r.Truncated,
        totals = r.Totals,
        asOf = covered.Select(b => AsOfJson(b, r.GeneratedAt)),
        generatedAt = r.GeneratedAt,
    };

    public static object AsOfJson(BranchAsOfRow b, DateTimeOffset now) => new
    {
        branchId = b.BranchId, code = b.Code, nameEn = b.NameEn, nameAr = b.NameAr, isHeadOffice = b.IsHeadOffice, live = b.KeptHere,
        asOf = b.KeptHere ? now : b.AsOfUtc, serverName = b.ServerName,
        lastContactAt = b.LastContactAt is { } lc ? SyncStore.Utc(lc) : (DateTimeOffset?)null,
        pendingAtBranch = b.PendingAtBranch, waitingHere = b.WaitingHere, failedHere = b.FailedHere,
    };

    /// <summary>The catalogue entry of a report.</summary>
    public static object Describe(ReportDef r) => new
    {
        id = r.Id, group = r.Group, titleEn = r.TitleEn, titleAr = r.TitleAr, descriptionEn = r.DescEn, descriptionAr = r.DescAr,
        @params = r.Params.ToString().ToLowerInvariant(), module = r.Module, search = r.Search,
    };
}

/// <summary>Keeps the read models current between reports (blueprint 9.7): a report also refreshes them before it reads.</summary>
public sealed class ReportRefresher(KiteDb db, ServerContext server, ILogger<ReportRefresher> log) : BackgroundService
{
    public static readonly TimeSpan Every = TimeSpan.FromSeconds(20);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (server.IsConfigured) await RptCore.RefreshAsync(db, stoppingToken);
            }
            catch (Exception e) when (e is not OperationCanceledException)
            {
                log.LogWarning("Refreshing the report read models failed: {Error}", e.Message);
            }
            try { await Task.Delay(Every, stoppingToken); }
            catch (OperationCanceledException) { break; }
        }
    }
}
