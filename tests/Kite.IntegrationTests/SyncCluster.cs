using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Kite.Host.Features;
using Kite.Host.Infrastructure;
using Kite.Identity;
using Kite.Persistence;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Kite.IntegrationTests;

/// <summary>
/// The network between branch servers and head office, in one test process: requests go straight to head office's
/// in-memory server with the branch's client certificate, as over mutual TLS. It can be cut, and it can deliver the next
/// batch twice, to test what the sync engine does when the link fails (blueprint 23.2).
/// </summary>
public sealed class SyncNetwork : IHeadOfficeConnector
{
    public SyncNode? Main { get; set; }
    public volatile bool Cut;
    public int DuplicateNextBatches;
    public int Requests;

    public async Task<(CaInfo Info, X509Certificate2? Presented)> FetchCaAsync(string url, CancellationToken ct)
    {
        if (Cut || Main is null) throw new HttpRequestException("The network to head office is cut.");
        var pki = Main.Services.GetRequiredService<PkiService>();
        await pki.EnsureAsync(ct);
        var name = await Main.ScalarAsync<string>("SELECT legal_name_en FROM core.business");
        return (pki.Info(name), pki.SyncTlsCertificate);
    }

    public HttpClient Create(X509Certificate2 ca, Guid mainServerId, X509Certificate2? clientCert, TimeSpan timeout) =>
        new(new Route(this, clientCert), disposeHandler: true) { Timeout = timeout };

    private sealed class Route(SyncNetwork net, X509Certificate2? cert) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref net.Requests);
            if (net.Cut || net.Main is null) throw new HttpRequestException("The network to head office is cut.");
            var body = request.Content is null ? [] : await request.Content.ReadAsByteArrayAsync(ct);
            var contentType = request.Content?.Headers.ContentType?.ToString();
            var times = request.RequestUri!.AbsolutePath.EndsWith("/batches", StringComparison.Ordinal) && Interlocked.Decrement(ref net.DuplicateNextBatches) >= 0 ? 2 : 1;
            HttpResponseMessage? last = null;
            for (var i = 0; i < times; i++)
            {
                var ctx = await net.Main.Factory.Server.SendAsync(c =>
                {
                    c.Request.Method = request.Method.Method;
                    c.Request.Scheme = "https";
                    c.Request.Host = new HostString("main.test");
                    c.Request.Path = request.RequestUri!.AbsolutePath;
                    c.Request.QueryString = new QueryString(request.RequestUri.Query);
                    if (body.Length > 0)
                    {
                        c.Request.Body = new MemoryStream(body);
                        c.Request.ContentLength = body.Length;
                        c.Request.ContentType = contentType;
                        c.Features.Set<Microsoft.AspNetCore.Http.Features.IHttpRequestBodyDetectionFeature>(new HasBody());
                    }
                    c.Connection.ClientCertificate = cert;
                }, ct);
                if (ctx.Response.Body.CanSeek) ctx.Response.Body.Position = 0;
                var bytes = new MemoryStream();
                await ctx.Response.Body.CopyToAsync(bytes, ct);
                last = new HttpResponseMessage((HttpStatusCode)ctx.Response.StatusCode) { Content = new ByteArrayContent(bytes.ToArray()), RequestMessage = request };
                if (ctx.Response.ContentType is { } ctype) last.Content.Headers.ContentType = MediaTypeHeaderValue.Parse(ctype);
            }
            return last!;
        }
    }

    private sealed class HasBody : Microsoft.AspNetCore.Http.Features.IHttpRequestBodyDetectionFeature { public bool CanHaveBody => true; }
}

/// <summary>One KITE server with its own database and data folder, as a shop PC or head office's PC.</summary>
public sealed class SyncNode : IAsyncDisposable
{
    public string Name { get; }
    public string DbName { get; } = "kite_p12_" + Guid.NewGuid().ToString("N")[..10];
    public SyncNetwork Network { get; } = new();
    public WebApplicationFactory<Program> Factory { get; private set; } = null!;
    public JsonElement Setup { get; private set; }
    public Guid BranchId { get; set; }
    public string BranchCode { get; set; } = "";
    private readonly string _superCs;
    private readonly string _dataDir = Path.Combine(Path.GetTempPath(), "kite-p12-" + Guid.NewGuid().ToString("N"));

    private SyncNode(string name, string superCs) { Name = name; _superCs = superCs; }

    public IServiceProvider Services => Factory.Services;
    public SyncAgent Agent => Services.GetRequiredService<SyncAgent>();
    public SyncApplier Applier => Services.GetRequiredService<SyncApplier>();
    public BranchLinkService Link => Services.GetRequiredService<BranchLinkService>();
    public Guid ServerId => Services.GetRequiredService<ServerContext>().ServerId!.Value;

    public static async Task<SyncNode> StartAsync(string name, string superCs)
    {
        var n = new SyncNode(name, superCs);
        await using (var admin = new NpgsqlConnection(superCs))
        {
            await admin.OpenAsync();
            await using var create = new NpgsqlCommand($"CREATE DATABASE \"{n.DbName}\"", admin);
            await create.ExecuteNonQueryAsync();
        }
        var dbCs = new NpgsqlConnectionStringBuilder(superCs) { Database = n.DbName }.ConnectionString;
        await using (var conn = new NpgsqlConnection(dbCs))
        {
            await conn.OpenAsync();
            await using var boot = new NpgsqlCommand(Migrator.BootstrapSql(), conn);
            await boot.ExecuteNonQueryAsync();
            await using var pw = new NpgsqlCommand("ALTER ROLE kite_migrator PASSWORD 'migrator-test-pw'; ALTER ROLE kite_app PASSWORD 'app-test-pw';", conn);
            await pw.ExecuteNonQueryAsync();
        }
        var basis = new NpgsqlConnectionStringBuilder(superCs) { Database = n.DbName };
        var appCs = new NpgsqlConnectionStringBuilder(basis.ConnectionString) { Username = "kite_app", Password = "app-test-pw", MaxPoolSize = 30 }.ConnectionString;
        var migCs = new NpgsqlConnectionStringBuilder(basis.ConnectionString) { Username = "kite_migrator", Password = "migrator-test-pw" }.ConnectionString;
        n.Factory = new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
        {
            b.UseSetting("ConnectionStrings:App", appCs);
            b.UseSetting("ConnectionStrings:Migrator", migCs);
            b.UseSetting("Kite:DataDir", n._dataDir);
            b.UseSetting("Kite:Argon2:MemoryKiB", "1024");
            b.UseSetting("Kite:Argon2:Iterations", "1");
            b.UseSetting("Kite:Argon2:Parallelism", "1");
            b.UseEnvironment("Development");
            b.UseSetting("Kite:Licensing:DevPublicKey", Convert.ToHexString(NextdabSignature.PublicKeyOf(KiteServerFixture.LicenceSeed)));
            b.UseSetting("Kite:Licensing:CheckinEnabled", "false");
            b.UseSetting("Kite:Backup:Enabled", "false");
            b.UseSetting("Kite:Sync:Port", "0");
            b.UseSetting("Kite:Sync:Background", "false");          // the tests drive the sync agent and the apply worker
            b.UseSetting("Kite:Sync:HeartbeatSeconds", "86400");    // and the heartbeat
            b.UseSetting("Kite:WhatsApp:Background", "false");
            b.UseSetting("Kite:WhatsApp:WebhookPort", "0");
            b.UseSetting("Kite:Repairs:PartsBackground", "false");
            b.ConfigureTestServices(s => s.AddSingleton<IHeadOfficeConnector>(n.Network));
        });
        _ = n.Factory.Server;
        return n;
    }

    public HttpClient Client(string? token = null)
    {
        var c = Factory.CreateClient();
        if (token is not null) c.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return c;
    }

    public async Task<string> TokenAsync(string username, string password, Guid? terminalId = null, string? deviceKey = null)
    {
        using var c = Client();
        var r = await c.PostAsJsonAsync("/api/v1/auth/login", new { username, password, terminalId, deviceKey });
        Assert.True(r.IsSuccessStatusCode, $"{Name}: login {username} failed: {(int)r.StatusCode} {await r.Content.ReadAsStringAsync()}");
        return (await r.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString()!;
    }

    public async Task<HttpClient> OwnerAsync() => Client(await TokenAsync(KiteServerFixture.OwnerUsername, KiteServerFixture.OwnerPassword));

    public async Task<T> ScalarAsync<T>(string sql, params (string Name, object Value)[] args)
    {
        await using var conn = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(_superCs) { Database = DbName }.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var (name, value) in args) cmd.Parameters.AddWithValue(name, value);
        var v = await cmd.ExecuteScalarAsync();
        return v is DBNull or null ? default! : (T)Convert.ChangeType(v, Nullable.GetUnderlyingType(typeof(T)) ?? typeof(T), System.Globalization.CultureInfo.InvariantCulture);
    }

    public async Task ExecAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(_superCs) { Database = DbName }.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    /// <summary>Rows of a query as name → value, for comparisons between servers.</summary>
    public async Task<List<Dictionary<string, object?>>> RowsAsync(string sql)
    {
        await using var conn = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(_superCs) { Database = DbName }.ConnectionString);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand(sql, conn);
        await using var rd = await cmd.ExecuteReaderAsync();
        var list = new List<Dictionary<string, object?>>();
        while (await rd.ReadAsync())
        {
            var d = new Dictionary<string, object?>();
            for (var i = 0; i < rd.FieldCount; i++) d[rd.GetName(i)] = rd.IsDBNull(i) ? null : rd.GetValue(i);
            list.Add(d);
        }
        return list;
    }

    // ------------------------------------------------------------------------------------------ head office
    public async Task SetUpHeadOfficeAsync()
    {
        using var c = Client();
        var code = Services.GetRequiredService<SetupCodeStore>().GetOrCreate();
        var r = await c.PostAsJsonAsync("/api/v1/setup", KiteServerFixture.SetupBody(code));
        Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
        Setup = await r.Content.ReadFromJsonAsync<JsonElement>();
        BranchId = Setup.GetProperty("branchId").GetGuid();
        BranchCode = "B01";
        Network.Main = this;
        using var owner = await OwnerAsync();
        var lic = MakeLicence(Setup.GetProperty("installationId").GetString()!);
        var li = await owner.PostAsJsonAsync("/api/v1/licence/import", new { fileText = lic });
        Assert.True(li.IsSuccessStatusCode, await li.Content.ReadAsStringAsync());
    }

    private static long _tick;
    private static string MakeLicence(string mid)
    {
        var issued = DateTimeOffset.UtcNow.AddSeconds(Interlocked.Increment(ref _tick));
        var lic = NextdabCanonicalJson.ParseObject(JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["id"] = "kme-test-" + Guid.NewGuid().ToString("N")[..12], ["product"] = "kite-mobile-erp", ["mid"] = mid, ["customer"] = "Al Noor Mobiles LLC",
            ["kind"] = "subscription", ["modules"] = Kite.Platform.ModuleCatalog.All.Select(m => m.Code).ToArray(), ["branches"] = 20, ["terminals"] = 200,
            ["issued"] = issued.ToString("yyyy-MM-ddTHH:mm:ssZ", System.Globalization.CultureInfo.InvariantCulture), ["valid_until"] = KiteServerFixture.FutureDate(365),
            ["grace_days"] = 30,
        }));
        return new System.Text.Json.Nodes.JsonObject { ["type"] = "KITE MOBILE ERP licence file", ["version"] = 1, ["licence"] = lic, ["sig"] = NextdabSignature.Sign(KiteServerFixture.LicenceSeed, lic) }.ToJsonString();
    }

    // ------------------------------------------------------------------------------------------ a branch server joins
    public async Task JoinAsync(SyncNode main, string branchCode, string nameEn)
    {
        Network.Main = main;
        using var owner = await main.OwnerAsync();
        var br = await owner.PostAsJsonAsync("/api/v1/branches", new { code = branchCode, nameEn, nameAr = "فرع " + nameEn });
        Assert.True(br.IsSuccessStatusCode, await br.Content.ReadAsStringAsync());
        BranchId = (await br.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        BranchCode = branchCode;
        var tr = await owner.PostAsync($"/api/v1/branches/{BranchId}/registration-tokens", null);
        Assert.True(tr.IsSuccessStatusCode, await tr.Content.ReadAsStringAsync());
        var token = (await tr.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("token").GetString()!;
        using var c = Client();
        var code = Services.GetRequiredService<SetupCodeStore>().GetOrCreate();
        var ins = await c.PostAsJsonAsync("/api/v1/setup/join/inspect", new { mainUrl = "https://main.test", setupCode = code });
        Assert.True(ins.IsSuccessStatusCode, await ins.Content.ReadAsStringAsync());
        var fp = (await ins.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("fingerprint").GetString();
        var join = await c.PostAsJsonAsync("/api/v1/setup/join", new { mainUrl = "https://main.test", setupCode = code, token, confirmedFingerprint = fp, serverName = "PC-" + branchCode });
        Assert.True(join.IsSuccessStatusCode, $"{Name} join: {await join.Content.ReadAsStringAsync()}");
        await Link.HeartbeatOnceAsync(CancellationToken.None);   // brings head office's licence
    }

    /// <summary>Everything waiting goes up, everything at head office comes down, and both sides apply.</summary>
    public async Task SyncAsync(SyncNode main)
    {
        // Applying can write new rows here (a sender closing a transfer it sees received): those go up in the next round.
        for (var round = 0; round < 4; round++)
        {
            var run = await Agent.SyncNowAsync(CancellationToken.None);
            var up = await main.Applier.ApplyAllAsync(CancellationToken.None);
            var down = await Applier.ApplyAllAsync(CancellationToken.None);
            if (run.Pushed == 0 && run.Pulled == 0 && up.Applied == 0 && down.Applied == 0) break;
        }
    }

    public async ValueTask DisposeAsync()
    {
        try { await Factory.DisposeAsync(); } catch (ObjectDisposedException) { }
        NpgsqlConnection.ClearAllPools();
        await using var admin = new NpgsqlConnection(_superCs);
        await admin.OpenAsync();
        await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{DbName}\" WITH (FORCE)", admin);
        await drop.ExecuteNonQueryAsync();
        try { Directory.Delete(_dataDir, recursive: true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}

/// <summary>Helpers on a node's REST API: items, stock, tills and sales.</summary>
public static class NodeOps
{
    public sealed record Item(Guid VariantId, string Sku, string Name);
    public sealed record Till(Guid Id, string DeviceKey, HttpClient Pos);

    public static async Task<JsonElement> Ok(HttpResponseMessage r, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var text = await r.Content.ReadAsStringAsync();
        Assert.True(r.StatusCode == expected, $"{r.RequestMessage?.Method} {r.RequestMessage?.RequestUri}: expected {(int)expected}, got {(int)r.StatusCode}: {text}");
        return text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone();
    }

    public static async Task<Item> ProductAsync(HttpClient owner, string name, decimal price, string type = "accessory", string tracking = "none")
    {
        var codes = await owner.GetFromJsonAsync<JsonElement>("/api/v1/tax/codes");
        var tax = codes.EnumerateArray().Single(c => c.GetProperty("code").GetString() == "VAT-STD").GetProperty("id").GetGuid();
        var sku = "P12-" + PosKit.Suffix();
        var p = await Ok(await owner.PostAsJsonAsync("/api/v1/catalog/products", new
        {
            nameEn = name, nameAr = "منتج " + name, productType = type, tracking, taxCodeId = tax, defaultWarrantyDays = 30,
            variants = new[] { new { sku, barcodes = new[] { "629" + RandomNumberGenerator.GetInt32(100000000, 999999999) }, price, minPrice = (decimal?)null } },
        }), HttpStatusCode.Created);
        return new Item(p.GetProperty("variants")[0].GetProperty("variant").GetProperty("id").GetGuid(), sku, name);
    }

    public static async Task OpeningAsync(HttpClient owner, Guid branchId, Item item, decimal qty, decimal unitCost) =>
        await Ok(await owner.PostAsJsonAsync("/api/v1/inventory/adjustments", new
        {
            branchId, kind = "opening", note = "opening stock",
            lines = new[] { new { variantId = item.VariantId, qty, unitCost, reasonCode = "opening" } },
        }), HttpStatusCode.Created);

    public static async Task<string[]> PhonesAsync(HttpClient owner, Guid branchId, Item phone, decimal cost, int count, string[]? imeis = null)
    {
        imeis ??= Enumerable.Range(0, count).Select(_ => DeviceKit.Imei()).ToArray();
        await Ok(await owner.PostAsJsonAsync("/api/v1/inventory/adjustments", new
        {
            branchId, kind = "opening", note = "phones",
            lines = new[]
            {
                new { variantId = phone.VariantId, qty = (decimal)imeis.Length, reasonCode = "opening",
                      units = imeis.Select(i => new { imei1 = i, unitCost = cost, condition = "brand_new", status = "in_stock", sellingPrice = (decimal?)null, gradeId = (Guid?)null }).ToArray() },
            },
        }), HttpStatusCode.Created);
        return imeis;
    }

    public static async Task<Till> TillAsync(SyncNode node, HttpClient owner, string? password = null)
    {
        var code = "T" + PosKit.Suffix();
        var key = PosKit.NewDeviceKey();
        var r = await Ok(await owner.PostAsJsonAsync("/api/v1/terminals", new { branchId = node.BranchId, code, name = "Till " + code, kind = "browser", deviceKey = key }), HttpStatusCode.Created);
        var id = r.GetProperty("id").GetGuid();
        await Ok(await owner.PostAsJsonAsync($"/api/v1/terminals/{id}/approve", new { emergencyEnabled = false }));
        var pos = node.Client(await node.TokenAsync(KiteServerFixture.OwnerUsername, password ?? KiteServerFixture.OwnerPassword, id, key));
        await Ok(await pos.PostAsJsonAsync("/api/v1/pos/shifts", new { openingFloat = 20m }), HttpStatusCode.Created);
        return new Till(id, key, pos);
    }

    public static async Task<JsonElement> SellAsync(HttpClient pos, Item item, decimal qty, decimal amount, Guid? id = null) =>
        await Ok(await pos.PostAsJsonAsync($"/api/v1/sales/{id ?? Guid.CreateVersion7()}/complete", new
        {
            lines = new[] { new { variantId = item.VariantId, qty, discount = (decimal?)null, unitPrice = (decimal?)null, approvalId = (Guid?)null } },
            payments = new[] { new { method = "cash", amount, tendered = (decimal?)null } },
        }));
}
