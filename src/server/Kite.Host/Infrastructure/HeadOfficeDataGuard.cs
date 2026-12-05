using System.Text.RegularExpressions;
using Kite.Persistence;
using Kite.Platform;

namespace Kite.Host.Infrastructure;

/// <summary>
/// On a branch server, head office's data is a copy kept by sync (blueprint 4.1, 4.3, 8.1 single owner): the catalog and
/// prices, users and roles, tax codes, the chart of accounts and periods, and every policy and setup list. Changing it
/// here is refused with SYN-005; the change is made at head office and arrives by sync. A user's own password, PIN and
/// two-step setting (the sign-in endpoints) are changed where the user is, and travel up as usual.
/// </summary>
public sealed partial class HeadOfficeDataGuard(RequestDelegate next)
{
    [GeneratedRegex(@"^/api/v1/(catalog/|roles(/|$)|users(?!/[0-9a-fA-F-]{36}/unlock$)(/|$)|tax/|settings/|repair-setup/|tradein/|commissions/(settings|rules)|devices/(settings|grades|checklists|blocked|tac/|serial-formats)|purchasing/(policy|approval-limits|branches/)|accounting/(accounts|policy|periods|year-end|vat/)|credit/(policy|accounts)|whatsapp/(settings|templates))",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, 1000)]
    private static partial Regex HeadOfficePaths();

    public async Task InvokeAsync(HttpContext ctx, ServerContext server)
    {
        if (server.IsConfigured && server.Role == "branch" && !HttpMethods.IsGet(ctx.Request.Method) && !HttpMethods.IsHead(ctx.Request.Method)
            && HeadOfficePaths().IsMatch(ctx.Request.Path.Value ?? ""))
            throw new KiteException(ErrorCodes.HeadOfficeData,
                "This is head office's data: change it at head office, and it reaches this branch with the next sync.", 409);
        await next(ctx);
    }
}
