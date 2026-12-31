using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Kite.Host.Features;
using Kite.Host.Infrastructure;
using Kite.Identity;
using Kite.Persistence;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using Xunit.Abstractions;
using static Kite.IntegrationTests.NodeOps;

namespace Kite.IntegrationTests;

/// <summary>
/// 0.13.1: moving KITE to a new PC by restoring a backup there. Everything moves (the data, the users and their passwords and
/// two-step secrets, the settings, the keys and certificates, the server's identity and the licence), and once the new PC has
/// taken over, the old PC stops: a single shop or head office through Nextdab (the new PC changes the device key), a branch server
/// through head office (the new PC gets a new certificate; the old one is revoked as moved). Real servers, each on its own database,
/// with real pg_dump / pg_restore.
/// </summary>
public sealed class MoveToNewPcTests(ITestOutputHelper output)
{
    private static string Pg => Environment.GetEnvironmentVariable("KITE_TEST_PG")!;

    [MoveFact]
    public async Task A_single_shop_restored_on_a_new_PC_has_everything_and_its_licence_and_the_old_PC_stops_at_its_next_Nextdab_check_in()
    {
        await MoveKit.BackupLoginAsync(Pg);
        var nextdab = new FakeNextdab();
        await using var old = await SyncNode.StartAsync("OLD-PC", Pg, MoveKit.Node(nextdab));
        await old.SetUpHeadOfficeAsync();
        using var owner = await old.OwnerAsync();
        var cable = await ProductAsync(owner, "USB-C cable", 5.000m);
        await OpeningAsync(owner, old.BranchId, cable, 50, 2.000m);
        var till = await TillAsync(old, owner);
        for (var i = 0; i < 3; i++) await SellAsync(till.Pos, cable, 1, 5.000m);
        // Two-step sign-in for the owner: its secret is encrypted with this PC's secrets key, which must move too.
        var secret = Base32.Decode((await Ok(await owner.PostAsync("/api/v1/auth/2fa/setup", null))).GetProperty("secret").GetString()!);
        await Ok(await owner.PostAsJsonAsync("/api/v1/auth/2fa/enable", new { code = Totp.Code(secret, DateTimeOffset.UtcNow) }), HttpStatusCode.NoContent);
        var oldProtector = old.Services.GetRequiredService<ISecretProtector>();
        var sealedByOld = oldProtector.Protect("tunnel token 42"u8);

        var checkin = old.Services.GetRequiredService<NextdabCheckinService>();
        await checkin.CheckInOnceAsync(CancellationToken.None);   // Nextdab knows the installation by the old PC's key
        var mid = await old.ScalarAsync<string>("SELECT installation_id FROM core.server WHERE is_self");
        var (file, recovery) = await MoveKit.BackupAsync(old);
        var before = await FactsAsync(old);

        // ---- the new PC: a fresh KITE, restored from the backup on its first screen ----
        await using var pc = await SyncNode.StartAsync("NEW-PC", Pg, MoveKit.Node(nextdab));
        var result = await MoveKit.RestoredAsync(pc, file, recovery);
        output.WriteLine("restore: " + result);
        pc.BranchId = old.BranchId;
        Assert.Equal("combined", result.GetProperty("role").GetString());
        Assert.Equal("nextdab", result.GetProperty("oldPc").GetString());
        Assert.Equal("active", result.GetProperty("licenceState").GetString());
        Assert.True(result.GetProperty("keysRestored").GetInt32() >= 4);

        // Everything moved: data, identity, licence, keys.
        Assert.Equal(before, await FactsAsync(pc));
        Assert.Equal(mid, await pc.ScalarAsync<string>("SELECT installation_id FROM core.server WHERE is_self"));
        Assert.Equal(old.ServerId, pc.ServerId);
        Assert.Equal(BackupCrypto.FormatRecoveryKey(old.Services.GetRequiredService<BackupService>().BackupKey),
            BackupCrypto.FormatRecoveryKey(pc.Services.GetRequiredService<BackupService>().BackupKey));   // the printed recovery key stays valid
        Assert.Equal("tunnel token 42", System.Text.Encoding.UTF8.GetString(pc.Services.GetRequiredService<ISecretProtector>().Unprotect(sealedByOld)));
        Assert.Equal(await BusinessCaFingerprint(old), await BusinessCaFingerprint(pc));
        Assert.True(await pc.ScalarAsync<bool>("SELECT ok FROM audit.verify_chain()"));
        Assert.Equal(1L, await pc.ScalarAsync<long>("SELECT count(*) FROM audit.audit_log WHERE action = 'server.restored_from_backup'"));

        // The owner signs in on the new PC with the same password and the same authenticator.
        using var anon = pc.Client();
        var login = await Ok(await anon.PostAsJsonAsync("/api/v1/auth/login", new { username = KiteServerFixture.OwnerUsername, password = KiteServerFixture.OwnerPassword }));
        Assert.True(login.GetProperty("mfaRequired").GetBoolean());
        using var pending = pc.Client(login.GetProperty("accessToken").GetString());
        var step = await pc.ScalarAsync<long>("SELECT totp_last_step FROM iam.\"user\" WHERE username = 'owner'");
        await Ok(await pending.PostAsJsonAsync("/api/v1/auth/mfa", new { code = Totp.CodeForStep(secret, step + 1) }), HttpStatusCode.NoContent);
        Assert.Equal(HttpStatusCode.OK, (await pending.GetAsync("/api/v1/settings/business")).StatusCode);

        // ---- Nextdab: the new PC's first check-in moves the installation to its new key; the old PC is refused from then on ----
        await pc.Services.GetRequiredService<NextdabCheckinService>().CheckInOnceAsync(CancellationToken.None);
        if (MoveKit.RealNextdab is null) Assert.Single(nextdab.Installs[mid].Moves);
        Assert.NotNull(await pc.ScalarAsync<DateTime?>("SELECT nextdab_moved_at FROM ops.relocation"));
        Assert.Null(await pc.ScalarAsync<string?>("SELECT nextdab_new_key FROM ops.relocation"));
        Assert.NotEqual(await old.ScalarAsync<string>("SELECT checkin_key FROM lic.control_state"), await pc.ScalarAsync<string>("SELECT checkin_key FROM lic.control_state"));
        if (MoveKit.RealNextdab is null) Assert.Equal(Environment.MachineName, nextdab.Installs[mid].LastReport?["pc"]?["name"]?.GetValue<string>());

        await checkin.CheckInOnceAsync(CancellationToken.None);
        var oldServer = old.Services.GetRequiredService<ServerContext>();
        Assert.True(oldServer.IsRetired);
        Assert.Equal("nextdab", oldServer.RetiredReason);
        using (var oldAnon = old.Client())
        {
            var status = await Ok(await oldAnon.GetAsync("/api/v1/setup/status"));
            Assert.Equal("nextdab", status.GetProperty("moved").GetProperty("reason").GetString());
            var refused = await oldAnon.PostAsJsonAsync("/api/v1/auth/login", new { username = KiteServerFixture.OwnerUsername, password = KiteServerFixture.OwnerPassword });
            Assert.Equal(HttpStatusCode.Gone, refused.StatusCode);
            Assert.Equal("SRV-010", await MoveKit.CodeOf(refused));
        }
        var tillRefused = await till.Pos.PostAsJsonAsync($"/api/v1/sales/{Guid.CreateVersion7()}/complete", new { lines = Array.Empty<object>(), payments = Array.Empty<object>() });
        Assert.Equal(HttpStatusCode.Gone, tillRefused.StatusCode);
        Assert.Equal(0L, await old.ScalarAsync<long>("SELECT count(*) FROM iam.session WHERE revoked_at IS NULL"));
        Assert.Equal(1L, await old.ScalarAsync<long>("SELECT count(*) FROM audit.audit_log WHERE action = 'server.moved_away'"));
        var noBackup = await Assert.ThrowsAsync<Kite.Platform.KiteException>(() => old.Services.GetRequiredService<BackupService>().RunAsync("logical", "manual", null, CancellationToken.None));
        Assert.Equal("SRV-010", noBackup.Code);

        // The new PC goes on: it checks in as before, sells, and its own backups hold the keys.
        await pc.Services.GetRequiredService<NextdabCheckinService>().CheckInOnceAsync(CancellationToken.None);
        Assert.Null(await pc.ScalarAsync<string?>("SELECT last_error FROM lic.control_state"));
        await Ok(await pending.PostAsJsonAsync("/api/v1/auth/2fa/disable", new { currentPassword = KiteServerFixture.OwnerPassword }), HttpStatusCode.NoContent);
        var tillAgain = await TillAsync(pc, pending);
        await SellAsync(tillAgain.Pos, cable, 1, 5.000m);
        Assert.Equal(4L, await pc.ScalarAsync<long>("SELECT count(*) FROM sales.sale"));
        var (file2, recovery2) = await MoveKit.BackupAsync(pc);
        Assert.Equal(recovery, recovery2);
        await using (var f = File.OpenRead(file2))
        {
            var opened = await BackupBundle.OpenEncryptedAsync(f, BackupCrypto.ParseRecoveryKey(recovery2), Path.Combine(pc.DataDir, "check"), CancellationToken.None);
            Assert.Equal(2, opened.Format);
            Assert.Contains(opened.Keys, k => k.File == "business-ca.key");
            Assert.Equal(Environment.MachineName, opened.Manifest!.MachineName);
        }
    }

    [MoveFact]
    public async Task A_branch_server_restored_on_a_new_PC_takes_back_its_newer_events_from_head_office_and_head_office_stops_the_old_PC()
    {
        await MoveKit.BackupLoginAsync(Pg);
        await using var main = await SyncNode.StartAsync("HO", Pg);
        await main.SetUpHeadOfficeAsync();
        using var hoOwner = await main.OwnerAsync();
        var cable = await ProductAsync(hoOwner, "USB-C cable", 5.000m);
        await using var old = await SyncNode.StartAsync("B02-OLD", Pg, MoveKit.Node());
        await old.JoinAsync(main, "B02", "Sohar");
        await old.SyncAsync(main);
        using var owner = await old.OwnerAsync();
        await OpeningAsync(owner, old.BranchId, cable, 50, 2.000m);
        var till = await TillAsync(old, owner);
        for (var i = 0; i < 2; i++) await SellAsync(till.Pos, cable, 1, 5.000m);
        await old.SyncAsync(main);
        var (file, recovery) = await MoveKit.BackupAsync(old);
        // After the backup the old PC sells on, and head office gets those sales: the backup does not have them.
        for (var i = 0; i < 3; i++) await SellAsync(till.Pos, cable, 1, 5.000m);
        await old.SyncAsync(main);
        var oldLast = await old.ScalarAsync<long>("SELECT max(origin_seq) FROM sync.outbox");
        var oldNumbers = (await old.RowsAsync("SELECT number FROM sales.sale ORDER BY number")).Select(r => (string)r["number"]!).ToList();
        Assert.Equal(5, oldNumbers.Count);

        // ---- the new PC: restored from the backup; head office gives it a new certificate and its three newer sales back ----
        await using var pc = await SyncNode.StartAsync("B02-NEW", Pg, MoveKit.Node());
        pc.Network.Main = main;
        var result = await MoveKit.RestoredAsync(pc, file, recovery);
        output.WriteLine("restore: " + result);
        pc.BranchId = old.BranchId;
        pc.BranchCode = "B02";
        Assert.Equal("branch", result.GetProperty("role").GetString());
        Assert.Equal("head_office", result.GetProperty("oldPc").GetString());
        Assert.True(result.GetProperty("headOfficeReached").GetBoolean());
        Assert.True(result.GetProperty("eventsRecovered").GetInt64() >= 3);
        Assert.False(pc.Services.GetRequiredService<ServerContext>().MoveUnfinished);
        Assert.Equal(oldLast, await pc.ScalarAsync<long>("SELECT max(origin_seq) FROM sync.outbox"));
        Assert.Equal(oldNumbers, (await pc.RowsAsync("SELECT number FROM sales.sale ORDER BY number")).Select(r => (string)r["number"]!).ToList());
        Assert.Equal(await old.ScalarAsync<decimal>("SELECT sum(qty) FROM inv.stock_balance"), await pc.ScalarAsync<decimal>("SELECT sum(qty) FROM inv.stock_balance"));
        Assert.Equal(0L, await pc.ScalarAsync<long>("SELECT count(*) FROM sync.inbox WHERE status = 'failed'"));

        // Head office revoked the old PC's certificate as moved and knows the new one.
        Assert.Equal(1L, await main.ScalarAsync<long>($"SELECT count(*) FROM pki.certificate WHERE server_id = '{old.ServerId}' AND revoked_reason = 'moved'"));
        Assert.Equal(1L, await main.ScalarAsync<long>($"SELECT count(*) FROM pki.certificate WHERE server_id = '{old.ServerId}' AND kind = 'branch_server' AND revoked_at IS NULL"));
        Assert.Equal(1L, await main.ScalarAsync<long>("SELECT count(*) FROM audit.audit_log WHERE action = 'server.moved'"));

        // The new PC trades on: its next document number follows the old PC's, and head office takes its sale.
        using var pcOwner = await pc.OwnerAsync();
        var newTill = await TillAsync(pc, pcOwner);
        var sale = await SellAsync(newTill.Pos, cable, 1, 5.000m);
        var number = sale.GetProperty("number").GetString()!;
        Assert.DoesNotContain(number, oldNumbers);
        Assert.True(string.CompareOrdinal(number, oldNumbers[^1]) > 0, $"{number} should follow {oldNumbers[^1]}");
        await pc.SyncAsync(main);
        Assert.Equal(6L, await main.ScalarAsync<long>($"SELECT count(*) FROM sales.sale WHERE branch_id = '{old.BranchId}'"));
        Assert.Equal(0L, await main.ScalarAsync<long>("SELECT count(*) FROM sync.conflict WHERE status = 'open' AND kind IN ('sequence','failed_event','security')"));
        Assert.Equal(0L, await pc.ScalarAsync<long>("SELECT count(*) FROM sync.conflict WHERE status = 'open'"));

        // ---- the old PC: refused by head office at its next heartbeat, it stops ----
        await old.Link.HeartbeatOnceAsync(CancellationToken.None);
        var oldServer = old.Services.GetRequiredService<ServerContext>();
        Assert.True(oldServer.IsRetired);
        Assert.Equal("head_office", oldServer.RetiredReason);
        var refused = await till.Pos.PostAsJsonAsync($"/api/v1/sales/{Guid.CreateVersion7()}/complete", new { lines = Array.Empty<object>(), payments = Array.Empty<object>() });
        Assert.Equal(HttpStatusCode.Gone, refused.StatusCode);

        // ---- a third PC restoring the same backup: head office already moved the branch server, so that PC stops at once ----
        await using var third = await SyncNode.StartAsync("B02-THIRD", Pg, MoveKit.Node());
        third.Network.Main = main;
        var r3 = await MoveKit.RestoredAsync(third, file, recovery);
        Assert.False(r3.GetProperty("headOfficeReached").GetBoolean());
        Assert.True(third.Services.GetRequiredService<ServerContext>().IsRetired);
        Assert.Equal(1L, await main.ScalarAsync<long>($"SELECT count(*) FROM pki.certificate WHERE server_id = '{old.ServerId}' AND kind = 'branch_server' AND revoked_at IS NULL"));
    }

    [MoveFact]
    public async Task A_restored_branch_server_that_cannot_reach_head_office_waits_and_does_not_trade_until_it_has()
    {
        await MoveKit.BackupLoginAsync(Pg);
        await using var main = await SyncNode.StartAsync("HO", Pg);
        await main.SetUpHeadOfficeAsync();
        using var hoOwner = await main.OwnerAsync();
        var cable = await ProductAsync(hoOwner, "USB-C cable", 5.000m);
        await using var old = await SyncNode.StartAsync("B03-OLD", Pg, MoveKit.Node());
        await old.JoinAsync(main, "B03", "Nizwa");
        await old.SyncAsync(main);
        using var owner = await old.OwnerAsync();
        await OpeningAsync(owner, old.BranchId, cable, 20, 2.000m);
        var till = await TillAsync(old, owner);
        await SellAsync(till.Pos, cable, 1, 5.000m);
        await old.SyncAsync(main);
        var (file, recovery) = await MoveKit.BackupAsync(old);
        await SellAsync(till.Pos, cable, 1, 5.000m);
        await old.SyncAsync(main);

        await using var pc = await SyncNode.StartAsync("B03-NEW", Pg, MoveKit.Node());
        pc.Network.Main = main;
        pc.Network.Cut = true;   // head office cannot be reached from the new PC yet
        var result = await MoveKit.RestoredAsync(pc, file, recovery);
        pc.BranchId = old.BranchId;
        Assert.False(result.GetProperty("headOfficeReached").GetBoolean());
        Assert.Contains("head_office_needed", result.GetProperty("notes").EnumerateArray().Select(n => n.GetString()));
        Assert.True(pc.Services.GetRequiredService<ServerContext>().MoveUnfinished);

        // People can sign in and look, but nothing is written until head office has been reached (it would number events again).
        using var pcOwner = await pc.OwnerAsync();
        Assert.Equal(HttpStatusCode.OK, (await pcOwner.GetAsync("/api/v1/servers")).StatusCode);
        var refused = await pcOwner.PostAsJsonAsync("/api/v1/branches", new { code = "B09", nameEn = "X", nameAr = "س" });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, refused.StatusCode);
        Assert.Equal("SRV-011", await MoveKit.CodeOf(refused));
        var status = await Ok(await pcOwner.GetAsync("/api/v1/relocation"));
        Assert.True(status.GetProperty("branch").GetProperty("unfinished").GetBoolean());
        Assert.False(string.IsNullOrEmpty(status.GetProperty("branch").GetProperty("error").GetString()));
        await old.Link.HeartbeatOnceAsync(CancellationToken.None);   // nothing changed at head office yet: the old PC still works
        Assert.False(old.Services.GetRequiredService<ServerContext>().IsRetired);

        // Head office reachable: "Finish the move" does the rest, and the old PC stops at its next heartbeat.
        pc.Network.Cut = false;
        var done = await Ok(await pcOwner.PostAsync("/api/v1/relocation/finish", null));
        Assert.True(done.GetProperty("finished").GetBoolean());
        Assert.True(done.GetProperty("recoveredEvents").GetInt64() >= 1);
        Assert.False(pc.Services.GetRequiredService<ServerContext>().MoveUnfinished);
        var newTill = await TillAsync(pc, pcOwner);
        await SellAsync(newTill.Pos, cable, 1, 5.000m);
        await pc.SyncAsync(main);
        Assert.Equal(3L, await main.ScalarAsync<long>($"SELECT count(*) FROM sales.sale WHERE branch_id = '{old.BranchId}'"));
        await old.Link.HeartbeatOnceAsync(CancellationToken.None);
        Assert.True(old.Services.GetRequiredService<ServerContext>().IsRetired);
    }

    [MoveFact]
    public async Task Head_office_restored_on_a_new_PC_numbers_its_events_above_the_old_PCs_and_its_branch_server_goes_on_at_the_new_address()
    {
        await MoveKit.BackupLoginAsync(Pg);
        var nextdab = new FakeNextdab();
        await using var old = await SyncNode.StartAsync("HO-OLD", Pg, MoveKit.Node(nextdab));
        await old.SetUpHeadOfficeAsync();
        await old.Services.GetRequiredService<NextdabCheckinService>().CheckInOnceAsync(CancellationToken.None);
        using var hoOwner = await old.OwnerAsync();
        var cable = await ProductAsync(hoOwner, "USB-C cable", 5.000m);
        await using var branch = await SyncNode.StartAsync("B02", Pg);
        await branch.JoinAsync(old, "B02", "Sohar");
        await branch.SyncAsync(old);
        using var bOwner = await branch.OwnerAsync();
        await OpeningAsync(bOwner, branch.BranchId, cable, 50, 2.000m);
        var till = await TillAsync(branch, bOwner);
        await SellAsync(till.Pos, cable, 1, 5.000m);
        await branch.SyncAsync(old);
        var (file, recovery) = await MoveKit.BackupAsync(old);
        // Head office goes on after the backup; the branch server receives those changes under the old PC's numbers.
        await ProductAsync(hoOwner, "Screen guard", 2.000m);
        await branch.SyncAsync(old);
        var branchHas = await branch.ScalarAsync<long>($"SELECT last_acked_seq FROM sync.peer_cursor WHERE peer_server_id = '{old.ServerId}' AND direction = 'in'");
        var oldMax = await old.ScalarAsync<long>("SELECT max(origin_seq) FROM sync.outbox");
        Assert.True(branchHas > 0);

        // ---- the new PC ----
        await using var pc = await SyncNode.StartAsync("HO-NEW", Pg, MoveKit.Node(nextdab));
        var result = await MoveKit.RestoredAsync(pc, file, recovery);
        output.WriteLine("restore: " + result);
        pc.BranchId = old.BranchId;
        pc.Network.Main = pc;
        Assert.Contains("branch_servers_address", result.GetProperty("notes").EnumerateArray().Select(n => n.GetString()));
        var next = await pc.ScalarAsync<long>("SELECT seq_jump_next FROM ops.relocation");
        Assert.True(next > oldMax + 1000, $"numbering goes on at {next}, the old PC was at {oldMax}");

        // A different business's head office at the new address is refused; this business's new head office is taken.
        await using var other = await SyncNode.StartAsync("OTHER", Pg);
        await other.SetUpHeadOfficeAsync();
        branch.Network.Main = other;
        var wrong = await bOwner.PostAsJsonAsync("/api/v1/servers/head-office-address", new { mainUrl = "https://other.test" });
        Assert.Equal(HttpStatusCode.Conflict, wrong.StatusCode);
        Assert.Equal("SRV-007", await MoveKit.CodeOf(wrong));
        branch.Network.Main = pc;
        await Ok(await bOwner.PostAsJsonAsync("/api/v1/servers/head-office-address", new { mainUrl = "https://main2.test:5443" }));
        Assert.Equal("https://main2.test:5443", await branch.ScalarAsync<string>("SELECT sync_url FROM core.server WHERE is_self"));

        // New head office changes reach the branch server (none is skipped as "already had"), and the branch server's sales reach it.
        using var pcOwner = await pc.OwnerAsync();
        var charger = await ProductAsync(pcOwner, "Wall charger", 7.000m);
        await SellAsync(till.Pos, cable, 1, 5.000m);
        await branch.Link.HeartbeatOnceAsync(CancellationToken.None);
        await branch.SyncAsync(pc);
        Assert.Equal(1L, await branch.ScalarAsync<long>($"SELECT count(*) FROM catalog.variant WHERE id = '{charger.VariantId}'"));
        Assert.Equal(await branch.ScalarAsync<long>("SELECT count(*) FROM sales.sale"), await pc.ScalarAsync<long>($"SELECT count(*) FROM sales.sale WHERE branch_id = '{branch.BranchId}'"));
        Assert.Equal(0L, await pc.ScalarAsync<long>("SELECT count(*) FROM sync.conflict WHERE status = 'open' AND kind IN ('sequence','failed_event','security')"));
        Assert.Equal(0L, await pc.ScalarAsync<long>("SELECT sync.outbox_holes()"));

        // Nextdab: the new PC takes the installation over; the old head office stops, and a branch server still sent there is told.
        await pc.Services.GetRequiredService<NextdabCheckinService>().CheckInOnceAsync(CancellationToken.None);
        await old.Services.GetRequiredService<NextdabCheckinService>().CheckInOnceAsync(CancellationToken.None);
        Assert.True(old.Services.GetRequiredService<ServerContext>().IsRetired);
        branch.Network.Main = old;
        await branch.Link.HeartbeatOnceAsync(CancellationToken.None);
        Assert.Contains("Head office was moved", branch.Link.LastError ?? "", StringComparison.Ordinal);
        Assert.False(branch.Services.GetRequiredService<ServerContext>().IsRetired);
        branch.Network.Main = pc;

        // The new head office's own backup passes the weekly restore check (its numbering jump is recorded, so no hole).
        await MoveKit.BackupAsync(pc);
        var verify = await pc.Services.GetRequiredService<BackupService>().RunAsync("verify", "manual", null, CancellationToken.None);
        var v = (await pc.RowsAsync($"SELECT status, error, checks::text AS checks FROM ops.backup_run WHERE id = '{verify}'")).Single();
        Assert.True((string)v["status"]! == "succeeded", $"verify: {v["error"]} {v["checks"]}");
        Assert.Contains("\"outbox_gap_free\": true", (string)v["checks"]!, StringComparison.Ordinal);
    }

    [MoveFact]
    public async Task A_restore_refuses_a_wrong_key_an_old_or_base_backup_and_a_set_up_server_and_a_failed_restore_leaves_a_fresh_PC()
    {
        await MoveKit.BackupLoginAsync(Pg);
        await using var old = await SyncNode.StartAsync("OLD-PC", Pg, MoveKit.Node());
        await old.SetUpHeadOfficeAsync();
        var (file, recovery) = await MoveKit.BackupAsync(old);
        var bytes = await File.ReadAllBytesAsync(file);
        var key = BackupCrypto.ParseRecoveryKey(recovery);

        await using var pc = await SyncNode.StartAsync("NEW-PC", Pg, MoveKit.Node());
        async Task Refused(HttpResponseMessage r, HttpStatusCode status, string code, string? says = null)
        {
            var text = await r.Content.ReadAsStringAsync();
            Assert.True(r.StatusCode == status, $"expected {(int)status}, got {(int)r.StatusCode}: {text}");
            Assert.Equal(code, await MoveKit.CodeOf(r));
            if (says is not null) Assert.Contains(says, text, StringComparison.Ordinal);
            Assert.False(pc.Services.GetRequiredService<ServerContext>().IsConfigured);
        }
        await Refused(await MoveKit.RestoreAsync(pc, bytes, recovery, "WRONG123"), HttpStatusCode.Forbidden, "SET-002");
        await Refused(await MoveKit.RestoreAsync(pc, bytes, BackupCrypto.FormatRecoveryKey(new byte[32])), HttpStatusCode.BadRequest, "BAK-005");
        await Refused(await MoveKit.RestoreAsync(pc, bytes, "not a key"), HttpStatusCode.BadRequest, "BAK-005");
        var damaged = (byte[])bytes.Clone();
        damaged[damaged.Length / 2] ^= 0x5a;
        await Refused(await MoveKit.RestoreAsync(pc, damaged, recovery), HttpStatusCode.BadRequest, "BAK-004", "damaged");
        await Refused(await MoveKit.RestoreAsync(pc, bytes[..(bytes.Length / 2)], recovery), HttpStatusCode.BadRequest, "BAK-004");

        // A backup from KITE 0.13.0 (the database only, no keys) cannot move a server.
        var work = Path.Combine(pc.DataDir, "t");
        Directory.CreateDirectory(work);
        string dump;
        await using (var f = File.OpenRead(file)) dump = (await BackupBundle.OpenEncryptedAsync(f, key, work, CancellationToken.None)).DatabaseFile!;
        await Refused(await MoveKit.RestoreAsync(pc, await EncryptAsync(await File.ReadAllBytesAsync(dump), key), recovery), HttpStatusCode.BadRequest, "BAK-004", "0.13.0");
        // A base backup (the "base" folder) is for a support restore to a point in time.
        var fakeBase = Path.Combine(work, "base.tar");
        await File.WriteAllTextAsync(fakeBase, "not really a data folder");
        var manifest = new BackupManifest(BackupBundle.Format, "base", DateTimeOffset.UtcNow, old.ServerId, null, null, "combined", null, null, null, "X", "0.13.1", 23, "base.tar");
        await Refused(await MoveKit.RestoreAsync(pc, await BundleAsync(manifest, [("secrets.key", "secrets", new byte[32])], fakeBase, key), recovery), HttpStatusCode.BadRequest, "BAK-004", "base backup");
        // A backup from a newer KITE.
        var newer = manifest with { Kind = "logical", SchemaVersion = 999, AppVersion = "9.9.9", DatabaseEntry = "database.dump" };
        await Refused(await MoveKit.RestoreAsync(pc, await BundleAsync(newer, [("secrets.key", "secrets", new byte[32])], dump, key), recovery), HttpStatusCode.BadRequest, "BAK-004", "9.9.9");

        // The restore itself fails (the database part is not a dump): this PC is put back as a new, empty KITE, which sets up normally.
        var broken = Path.Combine(work, "broken.dump");
        await File.WriteAllTextAsync(broken, "PGDMP but not really");
        var keys = new[] { ("secrets.key", "secrets", new byte[32]), ("backup.key", "backup", key), ("business-ca.key", "business-ca", new byte[32]) };
        var r = await MoveKit.RestoreAsync(pc, await BundleAsync(manifest with { Kind = "logical", DatabaseEntry = "database.dump" }, keys, broken, key), recovery);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, r.StatusCode);
        Assert.Equal("BAK-006", await MoveKit.CodeOf(r));
        Assert.False(pc.Services.GetRequiredService<ServerContext>().IsConfigured);
        Assert.False(File.Exists(Path.Combine(pc.DataDir, "business-ca.key")));
        Assert.Equal(Kite.Persistence.Migrator.LoadScripts().Count, await pc.ScalarAsync<int>("SELECT max(version) FROM meta.schema_info"));
        Assert.Equal(0L, await pc.ScalarAsync<long>("SELECT count(*) FROM core.business"));
        await pc.SetUpHeadOfficeAsync();   // a normal setup still works
        Assert.True(pc.Services.GetRequiredService<ServerContext>().IsConfigured);

        // A server that is set up is never replaced by a restore.
        await Refused2(await MoveKit.RestoreAsync(pc, bytes, recovery), HttpStatusCode.Conflict, "SET-001");
        static async Task Refused2(HttpResponseMessage r, HttpStatusCode status, string code)
        {
            Assert.Equal(status, r.StatusCode);
            Assert.Equal(code, await MoveKit.CodeOf(r));
        }
    }

    // ------------------------------------------------------------------------------------------ helpers
    /// <summary>What must be the same on the old PC and the new one.</summary>
    private static async Task<string> FactsAsync(SyncNode n)
    {
        var rows = await n.RowsAsync("""
            SELECT (SELECT count(*) FROM sales.sale) AS sales, (SELECT coalesce(sum(gross_total), 0) FROM sales.sale) AS takings,
                   (SELECT count(*) FROM iam."user") AS users, (SELECT string_agg(username || ':' || password_hash, ',' ORDER BY username) FROM iam."user") AS logins,
                   (SELECT count(*) FROM acct.journal) AS journals, (SELECT count(*) FROM core.terminal) AS terminals,
                   (SELECT id FROM lic.licence WHERE is_current) AS licence, (SELECT checkin_key FROM lic.control_state) AS nextdab_key,
                   (SELECT count(*) FROM audit.audit_log WHERE action <> 'server.restored_from_backup') AS audit_rows,
                   (SELECT string_agg(code || '=' || coalesce(enabled::text, ''), ',' ORDER BY code) FROM (SELECT module_code AS code, enabled FROM core.module_setting) m) AS modules
            """);
        return JsonSerializer.Serialize(rows[0]);
    }

    private static async Task<string> BusinessCaFingerprint(SyncNode n)
    {
        var pki = n.Services.GetRequiredService<PkiService>();
        await pki.EnsureAsync(CancellationToken.None);
        return BusinessCa.Fingerprint(pki.Authority);
    }

    private static async Task<byte[]> EncryptAsync(byte[] plain, byte[] key)
    {
        using var input = new MemoryStream(plain);
        using var output = new MemoryStream();
        await BackupCrypto.EncryptAsync(input, output, key);
        return output.ToArray();
    }

    private static async Task<byte[]> BundleAsync(BackupManifest m, (string, string, byte[])[] keys, string dataFile, byte[] key)
    {
        using var output = new MemoryStream();
        await BackupBundle.WriteEncryptedAsync(output, key, m, keys, dataFile, CancellationToken.None);
        return output.ToArray();
    }
}
