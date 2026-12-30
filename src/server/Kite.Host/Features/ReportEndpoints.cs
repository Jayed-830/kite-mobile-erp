using System.Text;
using Kite.Host.Infrastructure;
using Kite.Persistence;
using Kite.Platform;

namespace Kite.Host.Features;

/// <summary>
/// Reports and the owner control panel (blueprint 2.2 "rpt", 9.7, 17.7, 21.1; master prompt 19-20): the catalogue, every report as JSON, PDF,
/// Excel or CSV (exports need RPT.EXPORT and are recorded in the audit log, 18.3), each branch's "data as of", the read models' check, and the
/// owner's overview of sales, stock, repairs, sync, backups and alerts across the branches.
/// </summary>
public static class ReportEndpoints
{
    private static readonly string[] Formats = ["json", "pdf", "xlsx", "csv"];

    public static void Map(WebApplication app)
    {
        var g = app.MapGroup("/api/v1/reports");

        // The reports this user may run here: RPT.VIEW, the subject's own view permission, and its module switched on.
        g.MapGet("/", async (HttpContext http, ModuleStateCache modules, CancellationToken ct) =>
        {
            var list = new List<object>();
            foreach (var r in RptCore.All)
                if (http.User.Has(r.Permission) && (r.Module is null || await modules.IsEnabledAsync(r.Module, ct))) list.Add(RptCore.Describe(r));
            return Results.Ok(new { reports = list, canExport = http.User.Has(Permissions.RptExport), owner = http.User.Has(Permissions.OwnerDashboard) });
        }).RequirePermission(Permissions.RptView);

        // Each branch the user works at that this server holds, and how current its figures are.
        g.MapGet("/as-of", async (HttpContext http, KiteDb db, CancellationToken ct) =>
            Results.Ok(await db.InTransactionAsync(http.User.ScopeOf(), http.ActorOf(), async t =>
            {
                var now = t.Clock.UtcNow;
                return (object)(await RptCore.CoveredAsync(t, http.User.ScopeOf(), null)).Select(b => RptCore.AsOfJson(b, now)).ToList();
            }, ct))).RequirePermission(Permissions.RptView);

        g.MapGet("/{id}", async (string id, DateOnly? from, DateOnly? to, DateOnly? date, Guid? branchId, string? q, string? format, string? lang,
            HttpContext http, KiteDb db, ModuleStateCache modules, CancellationToken ct) =>
        {
            var def = RptCore.Find(id) ?? throw new KiteException(ErrorCodes.NotFound, "There is no report with that name.", 404);
            var fmt = (format ?? "json").Trim().ToLowerInvariant();
            if (!Formats.Contains(fmt)) throw new KiteException(ErrorCodes.Validation, "Choose json, pdf, xlsx or csv.", 400, "format");
            if (!http.User.Has(def.Permission))
                throw new KiteException(ErrorCodes.Forbidden, $"You do not have permission {def.Permission}, which this report needs.", 403);
            if (def.Module is { } m && !await modules.IsEnabledAsync(m, ct))
                throw new KiteException(ErrorCodes.ModuleDisabled, $"The {ModuleCatalog.Get(m).NameEn} module is switched off.", 403);
            if (fmt != "json" && !http.User.Has(Permissions.RptExport))
                throw new KiteException(ErrorCodes.Forbidden, $"You do not have permission {Permissions.RptExport}.", 403);
            if (q is { Length: > 100 }) throw new KiteException(ErrorCodes.Validation, "Search for 100 characters or fewer.", 400, "q");
            var arabic = string.Equals(lang, "ar", StringComparison.OrdinalIgnoreCase);
            // The read models first take in every change committed so far (9.7): this server's own and what sync has applied.
            await RptCore.RefreshAsync(db, ct);
            var scope = http.User.ScopeOf();
            return await db.InTransactionAsync(scope, http.ActorOf(), async t =>
            {
                var biz = await BusinessInfo.LoadAsync(t);
                var (f, e) = RptCore.Range(def, from, to, date, BusinessDay.Today(biz.TimeZone, t.Clock));
                var query = new ReportQuery(f, e, branchId, string.IsNullOrWhiteSpace(q) ? null : q.Trim());
                var (table, covered, count) = await RptCore.RunAsync(t, def, query, scope, arabic);
                if (fmt == "json") return Results.Ok(RptCore.ToJson(def, query, table, covered));
                await t.AuditAsync(new AuditEntry("report.exported", "report", null, After: Json.Obj(new
                {
                    report = def.Id, format = fmt, lang = arabic ? "ar" : "en", from = query.From, to = query.To, branchId, q = query.Q, rows = count,
                    branches = covered.Select(b => b.Code).ToArray(),
                }), BranchId: branchId));
                var name = $"{def.Id}-{(branchId is null ? "all" : covered[0].Code)}-{query.From:yyyyMMdd}{(def.Params == ReportParams.Period ? $"-{query.To:yyyyMMdd}" : "")}";
                return fmt switch
                {
                    "pdf" => Results.File(ReportPdf.Write(table, arabic), "application/pdf", name + ".pdf"),
                    "xlsx" => Results.File(XlsxWriter.Write(table, arabic), "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", name + ".xlsx"),
                    _ => Results.File(CsvWriter.Write(table, arabic), "text/csv; charset=utf-8", name + ".csv"),
                };
            }, ct);
        }).RequirePermission(Permissions.RptView);

        // The read models against their sources (blueprint 23.2): any difference is listed (and nothing is changed).
        g.MapGet("/check", async (HttpContext http, KiteDb db, CancellationToken ct) =>
        {
            await RptCore.RefreshAsync(db, ct);
            return Results.Ok(await db.InTransactionAsync(AccessScope.System, http.ActorOf(), async t => (object)new
            {
                checkedAt = t.Clock.UtcNow,
                differences = (await t.RowsAsync("""
                    SELECT c.model, b.code AS branch, c.day::text AS day, c.item, c.expected, c.actual FROM rpt.check() c LEFT JOIN core.branch b ON b.id = c.branch_id
                     ORDER BY c.model, b.code, c.day LIMIT 500
                    """)),
            }, ct));
        }).RequirePermission(Permissions.OwnerDashboard);

        // Builds every read model again from the sources (after a restore, or when the check found a difference). Recorded in the audit log.
        g.MapPost("/rebuild", async (HttpContext http, KiteDb db, CancellationToken ct) =>
        {
            var queued = await db.InTransactionAsync(AccessScope.System, http.ActorOf(), async t =>
            {
                var n = await t.ExecuteScalarAsync<int>("SELECT rpt.rebuild()");
                await t.AuditAsync(new AuditEntry("report.rebuilt", "report", null, After: Json.Obj(new { branchDays = n })));
                return n;
            }, ct);
            var done = await RptCore.RefreshAsync(db, ct);
            return Results.Ok(new { queued, refreshed = done });
        }).RequirePermission(Permissions.OwnerDashboard);

        app.MapGet("/api/v1/owner/overview", async (HttpContext http, KiteDb db, ServerContext server, CancellationToken ct) =>
        {
            await RptCore.RefreshAsync(db, ct);
            var scope = http.User.ScopeOf();
            return Results.Ok(await db.InTransactionAsync(scope, http.ActorOf(), t => OwnerOverview.BuildAsync(t, scope, server), ct));
        }).RequirePermission(Permissions.OwnerDashboard);
    }
}

/// <summary>
/// The owner control panel (master prompt 19; blueprint 21.1 "KPI tiles, branch comparison, alerts (sync, backups, conflicts, credit), drill-down"):
/// today's and this month's figures per branch and in total, and what needs the owner's attention.
/// </summary>
public static class OwnerOverview
{
    public sealed record Alert(string Kind, string Severity, string? BranchCode, long Count, string MessageEn, string MessageAr, string Link);

    public static async Task<object> BuildAsync(DbTx t, AccessScope scope, ServerContext server)
    {
        var biz = await BusinessInfo.LoadAsync(t);
        var today = BusinessDay.Today(biz.TimeZone, t.Clock);
        var monthStart = new DateOnly(today.Year, today.Month, 1);
        var now = t.Clock.UtcNow;
        var covered = await RptCore.CoveredAsync(t, scope, null);
        var held = covered.Select(b => b.BranchId).ToArray();
        var args = new { held, today = today.ToDateTime(TimeOnly.MinValue), month = monthStart.ToDateTime(TimeOnly.MinValue), tz = biz.TimeZone };

        var kpis = (await t.RowsAsync("""
            WITH s AS (SELECT branch_id, sum(net) FILTER (WHERE day = @today) AS sales_today, sum(net) AS sales_month, sum(profit) AS profit_month
                         FROM rpt.sales_day WHERE branch_id = ANY (@held) AND day BETWEEN @month AND @today GROUP BY 1),
                 d AS (SELECT branch_id, sum(docs) FILTER (WHERE day = @today AND doc_type <> 'credit_note') AS invoices_today
                         FROM rpt.sales_docs_day WHERE branch_id = ANY (@held) AND day BETWEEN @month AND @today GROUP BY 1),
                 r AS (SELECT branch_id, count(*) FILTER (WHERE status NOT IN ('completed','ready','delivered','cancelled','unrepairable')) AS in_work,
                              count(*) FILTER (WHERE status IN ('completed','ready')) AS ready
                         FROM repair.repair_job WHERE branch_id = ANY (@held) AND status <> 'delivered' GROUP BY 1),
                 k AS (SELECT branch_id, sum(value) AS stock FROM inv.stock_balance WHERE branch_id = ANY (@held) GROUP BY 1),
                 c AS (SELECT branch_id, sum(amount) AS receivable FROM crm.credit_ledger WHERE branch_id = ANY (@held) AND balance_type = 'receivable' GROUP BY 1),
                 x AS (SELECT branch_id, count(*) AS trade_ins FROM tradein.tradein WHERE branch_id = ANY (@held) AND status IN ('accepted','settled')
                          AND (coalesce(accepted_at, created_at) AT TIME ZONE @tz)::date BETWEEN @month AND @today GROUP BY 1)
            SELECT b.id AS "branchId", b.code, b.name_en AS "nameEn", b.name_ar AS "nameAr",
                   coalesce(s.sales_today, 0) AS "salesToday", coalesce(d.invoices_today, 0) AS "invoicesToday", coalesce(s.sales_month, 0) AS "salesMonth",
                   coalesce(s.profit_month, 0) AS "profitMonth", coalesce(r.in_work, 0) AS "repairsInWork", coalesce(r.ready, 0) AS "repairsReady",
                   coalesce(k.stock, 0) AS "stockValue", coalesce(c.receivable, 0) AS receivable, coalesce(x.trade_ins, 0) AS "tradeInsMonth"
              FROM core.branch b LEFT JOIN s ON s.branch_id = b.id LEFT JOIN d ON d.branch_id = b.id LEFT JOIN r ON r.branch_id = b.id
              LEFT JOIN k ON k.branch_id = b.id LEFT JOIN c ON c.branch_id = b.id LEFT JOIN x ON x.branch_id = b.id
             WHERE b.id = ANY (@held)
             ORDER BY b.code
            """, args)).ToList();
        string[] money = ["salesToday", "salesMonth", "profitMonth", "stockValue", "receivable"];
        string[] counts = ["invoicesToday", "repairsInWork", "repairsReady", "tradeInsMonth"];
        var total = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var k in money) total[k] = kpis.Sum(r => Convert.ToDecimal(r[k], System.Globalization.CultureInfo.InvariantCulture));
        foreach (var k in counts) total[k] = kpis.Sum(r => Convert.ToInt64(r[k], System.Globalization.CultureInfo.InvariantCulture));
        foreach (var r in kpis)
        {
            var b = covered.First(c => c.BranchId == (Guid)r["branchId"]!);
            r["asOf"] = RptCore.AsOfJson(b, now);
        }

        var alerts = new List<Alert>();
        // Sync (7.5): a branch server not heard from, events that failed to apply, events still waiting, open conflicts.
        foreach (var b in covered.Where(b => !b.KeptHere))
        {
            var last = b.LastContactAt is { } lc ? SyncStore.Utc(lc) : (DateTimeOffset?)null;
            if (last is null || now - last.Value > TimeSpan.FromHours(1))
                alerts.Add(new("sync", "critical", b.Code, 1,
                    last is null ? $"{b.Code}: head office has not heard from the branch server yet." : $"{b.Code}: no contact from the branch server since {BusinessDay.Local(last.Value, biz.TimeZone):yyyy-MM-dd HH:mm}.",
                    last is null ? $"{b.Code}: لم يتصل خادم الفرع بالمكتب الرئيسي بعد." : $"{b.Code}: لا اتصال من خادم الفرع منذ {BusinessDay.Local(last.Value, biz.TimeZone):yyyy-MM-dd HH:mm}.", "/sync"));
            else if (now - last.Value > TimeSpan.FromMinutes(15))
                alerts.Add(new("sync", "warning", b.Code, 1, $"{b.Code}: the branch server last called {(int)(now - last.Value).TotalMinutes} minutes ago.",
                    $"{b.Code}: آخر اتصال من خادم الفرع قبل {(int)(now - last.Value).TotalMinutes} دقيقة.", "/sync"));
            if (b.FailedHere > 0)
                alerts.Add(new("sync", "critical", b.Code, b.FailedHere, $"{b.Code}: {b.FailedHere} changes from the branch could not be applied.",
                    $"{b.Code}: تعذر تطبيق {b.FailedHere} تغييرًا من الفرع.", "/sync"));
            if (b.PendingAtBranch is > 0)
                alerts.Add(new("sync", "info", b.Code, b.PendingAtBranch.Value, $"{b.Code}: {b.PendingAtBranch} changes are waiting at the branch to be sent.",
                    $"{b.Code}: {b.PendingAtBranch} تغييرًا بانتظار الإرسال من الفرع.", "/sync"));
        }
        var conflicts = await t.ExecuteScalarAsync<long>("SELECT count(*) FROM sync.conflict WHERE status = 'open'");
        if (conflicts > 0) alerts.Add(new("conflicts", "warning", null, conflicts, $"{conflicts} sync conflicts are waiting for a decision.", $"{conflicts} تعارضات مزامنة بانتظار قرار.", "/sync"));

        // Backups (18.6): this server's last good backup and last run; each branch server's from its heartbeat.
        var backup = await t.QuerySingleOrDefaultAsync<(DateTime? LastOk, string? LastStatus)>("""
            SELECT max(finished_at) FILTER (WHERE status = 'succeeded'),
                   (SELECT status FROM ops.backup_run WHERE kind IN ('logical','base') ORDER BY started_at DESC LIMIT 1)
              FROM ops.backup_run WHERE kind IN ('logical','base')
            """);
        var thisServer = server.IsHeadOffice ? "head office" : "this server";
        var thisServerAr = server.IsHeadOffice ? "المكتب الرئيسي" : "هذا الخادم";
        if (backup.LastStatus == "failed")
            alerts.Add(new("backup", "critical", null, 1, $"The last backup of {thisServer} failed.", $"فشل آخر نسخ احتياطي لـ{thisServerAr}.", "/backups"));
        if (backup.LastOk is null || now - SyncStore.Utc(backup.LastOk.Value) > TimeSpan.FromHours(26))
            alerts.Add(new("backup", "warning", null, 1, $"{char.ToUpperInvariant(thisServer[0])}{thisServer[1..]} has no good backup from the last 26 hours.",
                $"لا توجد نسخة احتياطية سليمة لـ{thisServerAr} خلال آخر 26 ساعة.", "/backups"));
        var branchBackups = await t.QueryAsync<(string Code, string? Status, DateTime? LastOk)>("""
            SELECT b.code, s.heartbeat->>'backupStatus', (s.heartbeat->>'lastBackupOkAt')::timestamptz
              FROM core.server s JOIN core.branch b ON b.id = s.branch_id
             WHERE s.role = 'branch' AND NOT s.is_self AND s.status = 'active' AND s.branch_id = ANY (@held) AND s.heartbeat IS NOT NULL
            """, new { held });
        foreach (var bb in branchBackups)
        {
            if (bb.Status == "failed")
                alerts.Add(new("backup", "critical", bb.Code, 1, $"{bb.Code}: the branch server's last backup failed.", $"{bb.Code}: فشل آخر نسخ احتياطي لخادم الفرع.", "/servers"));
            else if (bb.LastOk is null || now - SyncStore.Utc(bb.LastOk.Value) > TimeSpan.FromHours(26))
                alerts.Add(new("backup", "warning", bb.Code, 1, $"{bb.Code}: the branch server has no good backup from the last 26 hours.",
                    $"{bb.Code}: لا توجد نسخة احتياطية سليمة لخادم الفرع خلال آخر 26 ساعة.", "/servers"));
        }

        // The ledger against its subledgers (17.6): the latest check's differences.
        var ledger = await t.QueryAsync<(string Ledger, string? Code, decimal Difference)>("""
            SELECT c.ledger, b.code, c.difference FROM acct.subledger_check c LEFT JOIN core.branch b ON b.id = c.branch_id
             WHERE c.run_id = (SELECT run_id FROM acct.subledger_check ORDER BY checked_at DESC LIMIT 1) AND c.difference <> 0
               AND (c.branch_id IS NULL OR c.branch_id = ANY (@held))
            """, new { held });
        foreach (var l in ledger)
            alerts.Add(new("ledger", "warning", l.Code, 1, $"{l.Code ?? "Business"}: the {l.Ledger} ledger differs from its control account by OMR {l.Difference:0.000}.",
                $"{l.Code ?? "العمل"}: دفتر {l.Ledger} يختلف عن حسابه الرقابي بمبلغ {l.Difference:0.000} ر.ع.", "/accounting"));

        // Credit (14.5): accounts that went over their limit in the last 30 days; open IMEI conflicts (11.4); negative stock; approvals waiting.
        var breaches = await t.ExecuteScalarAsync<long>("SELECT count(DISTINCT customer_id) FROM crm.credit_breach WHERE detected_at > now() - interval '30 days' AND (branch_id IS NULL OR branch_id = ANY (@held))", new { held });
        if (breaches > 0) alerts.Add(new("credit", "warning", null, breaches, $"{breaches} customers went over their credit limit in the last 30 days.", $"{breaches} عملاء تجاوزوا حد الائتمان خلال آخر 30 يومًا.", "/credit"));
        var imei = await t.ExecuteScalarAsync<long>("SELECT count(*) FROM device.imei_conflict WHERE status = 'open'");
        if (imei > 0) alerts.Add(new("imei", "warning", null, imei, $"{imei} IMEI or serial conflicts are open.", $"{imei} تعارضات IMEI أو أرقام تسلسلية مفتوحة.", "/devices/conflicts"));
        var negative = await t.ExecuteScalarAsync<long>("SELECT count(*) FROM inv.stock_exception WHERE status = 'open' AND branch_id = ANY (@held)", new { held });
        if (negative > 0) alerts.Add(new("stock", "warning", null, negative, $"{negative} items went below zero in stock and need checking.", $"{negative} أصناف أصبحت بالسالب في المخزون وتحتاج مراجعة.", "/inventory"));
        var approvals = await t.ExecuteScalarAsync<long>("SELECT count(*) FROM iam.approval WHERE status = 'pending' AND (expires_at IS NULL OR expires_at > now()) AND (branch_id IS NULL OR branch_id = ANY (@held))", new { held });
        if (approvals > 0) alerts.Add(new("approvals", "info", null, approvals, $"{approvals} requests are waiting for approval.", $"{approvals} طلبات بانتظار الموافقة.", "/approvals"));

        // Licence (24.3) and Nextdab's suspension.
        var lic = await t.QuerySingleOrDefaultAsync<(DateTime? ValidUntil, int Grace)>("SELECT valid_until, grace_days FROM lic.licence WHERE is_current");
        if (lic.ValidUntil is { } vu)
        {
            var until = DateOnly.FromDateTime(vu);
            var left = until.DayNumber - today.DayNumber;
            if (left < 0) alerts.Add(new("licence", "critical", null, 1, $"The licence ended on {until:yyyy-MM-dd}; {Math.Max(0, lic.Grace + left)} days of grace are left.",
                $"انتهى الترخيص في {until:yyyy-MM-dd}؛ بقي {Math.Max(0, lic.Grace + left)} يومًا من فترة السماح.", "/licence"));
            else if (left <= 14) alerts.Add(new("licence", "warning", null, 1, $"The licence ends on {until:yyyy-MM-dd} ({left} days).", $"ينتهي الترخيص في {until:yyyy-MM-dd} ({left} يومًا).", "/licence"));
        }
        if (await t.ExecuteScalarAsync<bool?>("SELECT suspended FROM lic.control_state LIMIT 1") == true)
            alerts.Add(new("licence", "critical", null, 1, "Nextdab has suspended this installation.", "أوقفت Nextdab هذا التثبيت.", "/licence"));

        var order = new Dictionary<string, int>(StringComparer.Ordinal) { ["critical"] = 0, ["warning"] = 1, ["info"] = 2 };
        return new
        {
            today = today.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            monthStart = monthStart.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
            generatedAt = now, headOffice = server.IsHeadOffice,
            branches = kpis, total,
            alerts = alerts.OrderBy(a => order[a.Severity]).ThenBy(a => a.BranchCode, StringComparer.Ordinal).ToList(),
        };
    }

    /// <summary>Plain text of the alerts (for the tests and the log).</summary>
    public static string Describe(IEnumerable<Alert> alerts) =>
        alerts.Aggregate(new StringBuilder(), (sb, a) => sb.AppendLine($"{a.Severity} {a.Kind} {a.BranchCode}: {a.MessageEn}")).ToString();
}
