using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kite.Host.Features;
using Kite.Identity;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Kite.IntegrationTests;

/// <summary>
/// Runs when KITE_TEST_PG is set and KITE_TEST_PGBIN names the bin folder of the PostgreSQL tools (pg_dump, pg_restore) of the
/// server's own version: a restore takes a real backup and puts it into a real database. (The tools on a CI runner's PATH can be
/// older than its PostgreSQL service, so they are never picked up by chance.)
/// </summary>
public sealed class MoveFactAttribute : FactAttribute
{
    public MoveFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("KITE_TEST_PG")))
            Skip = "KITE_TEST_PG not set; integration tests need PostgreSQL.";
        else if (!MoveKit.ToolsFound)
            Skip = "KITE_TEST_PGBIN (the PostgreSQL bin folder of the server's version, with pg_dump and pg_restore) is not set.";
    }
}

/// <summary>Servers with backups on, a stand-in for Nextdab's check-in (the Nextdab Admin 5.60 rules) and the restore call.</summary>
public static class MoveKit
{
    public const string BackupPassword = "backup-test-pw";
    public static string? PgBin => Environment.GetEnvironmentVariable("KITE_TEST_PGBIN");
    public static string? RealNextdab => Environment.GetEnvironmentVariable("KITE_TEST_NEXTDAB_URL") is { Length: > 0 } u ? u : null;

    public static bool ToolsFound
    {
        get
        {
            if (string.IsNullOrWhiteSpace(PgBin)) return false;
            var names = OperatingSystem.IsWindows() ? new[] { "pg_dump.exe", "pg_restore.exe" } : ["pg_dump", "pg_restore"];
            return names.All(n => File.Exists(Path.Combine(PgBin, n)));
        }
    }

    /// <summary>A node with the backup agent's login and tools, and (optionally) the Nextdab stand-in.</summary>
    public static Action<SyncNode, IWebHostBuilder> Node(FakeNextdab? nextdab = null) => (n, b) =>
    {
        var cs = new NpgsqlConnectionStringBuilder(n.SuperCs) { Database = n.DbName, Username = "kite_backup", Password = BackupPassword }.ConnectionString;
        b.UseSetting("ConnectionStrings:Backup", cs);
        b.UseSetting("Kite:Backup:PgBin", PgBin);
        // KITE_TEST_NEXTDAB_URL: a real Nextdab Admin (a throwaway copy started for the test) in place of the stand-in.
        b.UseSetting("Kite:Licensing:ControlUrl", RealNextdab ?? "http://nextdab.test");
        if (nextdab is not null && RealNextdab is null)
            b.ConfigureTestServices(s => s.AddHttpClient("nextdab").ConfigurePrimaryHttpMessageHandler(() => new FakeNextdab.Handler(nextdab)));
    };

    public static async Task BackupLoginAsync(string superCs)
    {
        await using var c = new NpgsqlConnection(superCs);
        await c.OpenAsync();
        // On a fresh PostgreSQL the role comes with the first server's bootstrap, which runs later: make it here (as the bootstrap
        // does; the bootstrap then adds its rights) so the daily backups can sign in with this password.
        await using var cmd = new NpgsqlCommand($"""
            DO $$ BEGIN
              IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = 'kite_backup') THEN
                CREATE ROLE kite_backup LOGIN NOSUPERUSER NOCREATEROLE;
              END IF;
            END $$;
            ALTER ROLE kite_backup PASSWORD '{BackupPassword}';
            """, c);
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>Runs a daily backup now and returns its file and the printed recovery key.</summary>
    public static async Task<(string File, string RecoveryKey)> BackupAsync(SyncNode node)
    {
        var backups = node.Services.GetRequiredService<BackupService>();
        var id = await backups.RunAsync("logical", "manual", null, CancellationToken.None);
        var row = (await node.RowsAsync($"SELECT status, file_name, error FROM ops.backup_run WHERE id = '{id}'")).Single();
        Assert.True((string)row["status"]! == "succeeded", $"{node.Name}: backup failed: {row["error"]}");
        return (Path.Combine(backups.Folder, (string)row["file_name"]!), BackupCrypto.FormatRecoveryKey(backups.BackupKey));
    }

    /// <summary>The first screen's "Restore from a backup": the file as the body, the setup code and recovery key as headers.</summary>
    public static async Task<HttpResponseMessage> RestoreAsync(SyncNode node, byte[] file, string recoveryKey, string? setupCode = null)
    {
        using var c = node.Client();
        c.Timeout = TimeSpan.FromMinutes(10);
        using var body = new ByteArrayContent(file);
        body.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        using var req = new HttpRequestMessage(HttpMethod.Post, "/api/v1/setup/restore") { Content = body };
        req.Headers.Add("X-Kite-Setup-Code", setupCode ?? node.Services.GetRequiredService<Kite.Host.Infrastructure.SetupCodeStore>().GetOrCreate());
        req.Headers.Add("X-Kite-Recovery-Key", recoveryKey);
        return await c.SendAsync(req);
    }

    public static async Task<JsonElement> RestoredAsync(SyncNode node, string file, string recoveryKey) =>
        await NodeOps.Ok(await RestoreAsync(node, await File.ReadAllBytesAsync(file), recoveryKey));

    public static async Task<string> CodeOf(HttpResponseMessage r) =>
        JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.TryGetProperty("code", out var c) ? c.GetString()! : "";
}

/// <summary>
/// Nextdab's KITE MOBILE ERP check-in as Nextdab Admin 5.60 answers it (server/control.js kmeCheckin): the first check-in binds
/// the Machine ID to its key; a check-in with the bound key and a new_key moves the installation to the new key and keeps the
/// old one as moved; the old key is then refused with "moved"; the new PC asking again (lost answer) is accepted.
/// </summary>
public sealed class FakeNextdab
{
    public sealed class Install
    {
        public string? KeyHash;
        public readonly List<(string OldHash, DateTimeOffset At, string? From)> Moves = [];
        public int Checkins;
        public JsonObject? LastReport;
    }

    public readonly ConcurrentDictionary<string, Install> Installs = new();

    private static string Sha(string s) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(s)));

    public (HttpStatusCode Status, JsonObject Body) Checkin(JsonObject b)
    {
        var mid = b["mid"]?.GetValue<string>() ?? "";
        var key = b["key"]?.GetValue<string>() ?? "";
        var newKey = b["new_key"]?.GetValue<string>();
        if (newKey is { Length: < 20 }) newKey = null;
        var I = Installs.GetOrAdd(mid, _ => new Install());
        lock (I)
        {
            var kh = Sha(key);
            var changed = false;
            if (I.KeyHash is null) { I.KeyHash = newKey is null ? kh : Sha(newKey); changed = newKey is not null; }
            else if (I.KeyHash == kh)
            {
                if (newKey is not null) { I.Moves.Add((kh, DateTimeOffset.UtcNow, b["moved_from"]?.GetValue<string>())); I.KeyHash = Sha(newKey); changed = true; }
            }
            else if (newKey is not null && Sha(newKey) == I.KeyHash) changed = true;
            else if (I.Moves.FirstOrDefault(m => m.OldHash == kh) is { OldHash: not null } m)
                return (HttpStatusCode.Forbidden, new JsonObject
                {
                    ["error"] = "This KITE was moved to another PC (restored from a backup there). This PC no longer works; contact Nextdab if this is wrong.",
                    ["moved"] = new JsonObject { ["at"] = m.At.ToString("yyyy-MM-ddTHH:mm:ssZ") },
                });
            else return (HttpStatusCode.Forbidden, new JsonObject { ["error"] = "This installation is not the one registered for this installation ID. Ask Nextdab." });
            I.Checkins++;
            I.LastReport = b["report"] as JsonObject;
            var answer = new JsonObject { ["ok"] = true, ["server_time"] = DateTimeOffset.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ"), ["next"] = 3600, ["commands"] = new JsonArray() };
            if (changed) answer["key_changed"] = true;
            return (HttpStatusCode.OK, answer);
        }
    }

    public sealed class Handler(FakeNextdab nd) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (request.Method != HttpMethod.Post || request.RequestUri?.AbsolutePath != "/v1/kme/checkin") return new HttpResponseMessage(HttpStatusCode.NotFound);
            var b = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct)) as JsonObject ?? [];
            var (status, body) = nd.Checkin(b);
            return new HttpResponseMessage(status) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"), RequestMessage = request };
        }
    }
}
