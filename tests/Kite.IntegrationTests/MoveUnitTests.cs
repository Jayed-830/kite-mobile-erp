using System.Formats.Tar;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Kite.Host.Features;
using Kite.Host.Infrastructure;
using Kite.Identity;
using Kite.Platform;
using Xunit;

namespace Kite.IntegrationTests;

/// <summary>
/// 0.13.1 without a database: the backup format 2 (manifest, keys, database part, all under the backup key) and how format 1 is
/// still read; the key store's export and import (and undo); what a restore refuses; the dump's entries a restore leaves out or
/// adds after the data; the document numbers collected from events taken back.
/// </summary>
public sealed class MoveUnitTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "kite-move-" + Guid.NewGuid().ToString("N")[..10]);
    private readonly byte[] _key = RandomNumberGenerator.GetBytes(32);

    public MoveUnitTests() => Directory.CreateDirectory(_dir);
    public void Dispose() { try { Directory.Delete(_dir, true); } catch (IOException) { } }

    private BackupManifest Manifest(string kind = "logical", string role = "combined", int schema = 23) =>
        new(BackupBundle.Format, kind, DateTimeOffset.UtcNow, Guid.NewGuid(), Guid.NewGuid(), null, role, "1A2B-3C4D-5E6F-7A8B", "Al Noor Mobiles LLC", "HQ server",
            "OLD-PC", "0.13.1", schema, kind == "logical" ? "database.dump" : "base.tar");

    private async Task<byte[]> BundleAsync(BackupManifest m, (string, string, byte[])[] keys, byte[] database)
    {
        var db = Path.Combine(_dir, "db-" + Guid.NewGuid().ToString("N")[..6]);
        await File.WriteAllBytesAsync(db, database);
        using var output = new MemoryStream();
        await BackupBundle.WriteEncryptedAsync(output, _key, m, keys, db, CancellationToken.None);
        return output.ToArray();
    }

    private async Task<OpenedBackup> OpenAsync(byte[] file, byte[]? key = null)
    {
        using var input = new MemoryStream(file);
        return await BackupBundle.OpenEncryptedAsync(input, key ?? _key, Path.Combine(_dir, "open-" + Guid.NewGuid().ToString("N")[..6]), CancellationToken.None);
    }

    private static async Task<byte[]> EncryptAsync(byte[] plain, byte[] key)
    {
        using var input = new MemoryStream(plain);
        using var output = new MemoryStream();
        await BackupCrypto.EncryptAsync(input, output, key);
        return output.ToArray();
    }

    [Fact]
    public async Task A_format_2_backup_holds_the_manifest_every_key_and_the_dump_and_gives_them_back_exactly()
    {
        var dump = Encoding.ASCII.GetBytes("PGDMP").Concat(RandomNumberGenerator.GetBytes(3 << 20)).ToArray();   // more than one encrypted part
        var keys = new[] { ("secrets.key", "secrets", RandomNumberGenerator.GetBytes(32)), ("backup.key", "backup", _key), ("business-ca.key", "business-ca", RandomNumberGenerator.GetBytes(121)) };
        var m = Manifest();
        var file = await BundleAsync(m, keys, dump);
        Assert.Equal("KITEBAK1", Encoding.ASCII.GetString(file, 0, 8));
        Assert.DoesNotContain("secrets.key", Encoding.ASCII.GetString(file), StringComparison.Ordinal);   // nothing readable without the key
        var o = await OpenAsync(file);
        Assert.Equal(2, o.Format);
        Assert.Equal("logical", o.Kind);
        Assert.Equal(m, o.Manifest);
        Assert.Equal(keys.Select(k => (k.Item1, k.Item2, Convert.ToHexString(k.Item3))), o.Keys.Select(k => (k.File, k.Purpose, Convert.ToHexString(k.Key))));
        Assert.Equal(dump, await File.ReadAllBytesAsync(o.DatabaseFile!));
    }

    [Fact]
    public async Task A_backup_from_0_13_0_is_still_read_a_dump_alone_or_a_base_backup_tar()
    {
        var dump = Encoding.ASCII.GetBytes("PGDMP-0.13.0-dump");
        var v1 = await OpenAsync(await EncryptAsync(dump, _key));
        Assert.Equal((1, "logical", 0), (v1.Format, v1.Kind, v1.Keys.Count));
        Assert.Null(v1.Manifest);
        Assert.Equal(dump, await File.ReadAllBytesAsync(v1.DatabaseFile!));

        using var tar = new MemoryStream();
        await using (var w = new TarWriter(tar, TarEntryFormat.Pax, leaveOpen: true))
            await w.WriteEntryAsync(new PaxTarEntry(TarEntryType.RegularFile, "PG_VERSION") { DataStream = new MemoryStream("16\n"u8.ToArray()) });
        var baseV1 = await OpenAsync(await EncryptAsync(tar.ToArray(), _key));
        Assert.Equal((1, "base"), (baseV1.Format, baseV1.Kind));
        Assert.Null(baseV1.DatabaseFile);

        var baseV2 = await OpenAsync(await BundleAsync(Manifest("base"), [("secrets.key", "secrets", new byte[32])], RandomNumberGenerator.GetBytes(2 << 20)));
        Assert.Equal((2, "base"), (baseV2.Format, baseV2.Kind));
        Assert.Null(baseV2.DatabaseFile);   // a base backup's part is not taken out
    }

    [Fact]
    public async Task Another_key_a_changed_byte_or_a_cut_file_is_refused_before_anything_is_used()
    {
        var file = await BundleAsync(Manifest(), [("secrets.key", "secrets", new byte[32])], Encoding.ASCII.GetBytes("PGDMP").Concat(new byte[2 << 20]).ToArray());
        var wrong = await Assert.ThrowsAsync<CryptographicException>(() => OpenAsync(file, RandomNumberGenerator.GetBytes(32)));
        Assert.Contains("different backup key", wrong.Message, StringComparison.Ordinal);
        var changed = (byte[])file.Clone();
        changed[file.Length / 2] ^= 1;
        await Assert.ThrowsAsync<CryptographicException>(() => OpenAsync(changed));
        await Assert.ThrowsAsync<CryptographicException>(() => OpenAsync(file[..(file.Length - 100)]));
        await Assert.ThrowsAsync<CryptographicException>(() => OpenAsync(Encoding.ASCII.GetBytes("not a backup at all")));
    }

    [Fact]
    public void The_key_store_exports_every_key_imports_them_protected_for_this_PC_and_can_undo_an_import()
    {
        var store = new KeyStore(_dir, new FilePermissionKeyProtector());
        var secrets = store.LoadOrCreate("secrets.key", "secrets");
        var backup = store.LoadOrCreate("backup.key", "backup");
        File.WriteAllBytes(Path.Combine(_dir, "notes.txt"), [1, 2, 3]);
        var exported = store.ExportAll();
        Assert.Equal(["backup.key", "secrets.key"], exported.Select(k => k.File).Order().ToArray());

        var oldPcCa = RandomNumberGenerator.GetBytes(64);
        var incoming = new (string, string, byte[])[] { ("secrets.key", "secrets", RandomNumberGenerator.GetBytes(32)), ("business-ca.key", "business-ca", oldPcCa) };
        var added = store.ImportAll(incoming);
        Assert.Equal(["business-ca.key"], added);
        Assert.Equal(incoming[0].Item3, store.TryLoad("secrets.key", "secrets"));
        Assert.Equal(oldPcCa, store.TryLoad("business-ca.key", "business-ca"));
        Assert.True(File.Exists(Path.Combine(_dir, "secrets.key.before-restore")));

        store.PutBackReplaced(added);   // the restore failed: this PC is as it was
        Assert.Equal(secrets, store.TryLoad("secrets.key", "secrets"));
        Assert.Equal(backup, store.TryLoad("backup.key", "backup"));
        Assert.False(File.Exists(Path.Combine(_dir, "business-ca.key")));
        Assert.Empty(Directory.GetFiles(_dir, "*.before-restore"));

        store.ImportAll(incoming);
        store.DropReplaced();           // the restore worked: only the restored keys stay
        Assert.Empty(Directory.GetFiles(_dir, "*.before-restore"));
        Assert.Equal(oldPcCa, store.TryLoad("business-ca.key", "business-ca"));

        foreach (var bad in new[] { "../secrets.key", "sub/secrets.key", "..\\x.key", "SECRETS.KEY", "secrets.txt", ".key" })
        {
            Assert.False(KeyStore.IsKeyFileName(bad), bad);
            Assert.Throws<CryptographicException>(() => store.ImportAll([(bad, "secrets", new byte[32])]));
        }
    }

    [Fact]
    public void A_restore_refuses_a_base_backup_an_old_or_newer_backup_and_one_without_the_server_keys()
    {
        static OpenedBackup O(int format, string kind, BackupManifest? m, params string[] files) =>
            new(format, kind, m, files.Select(f => (f, "x", new byte[32])).ToList(), kind == "logical" ? "/tmp/database.dump" : null);
        var latest = Kite.Persistence.Migrator.LoadScripts().Count;
        string Refusal(OpenedBackup o) => Assert.Throws<KiteException>(() => RestoreService.Check(o)).Message;
        Assert.Contains("base backup", Refusal(O(2, "base", Manifest("base"), "secrets.key", "backup.key", "business-ca.key")), StringComparison.Ordinal);
        Assert.Contains("0.13.0", Refusal(O(1, "logical", null)), StringComparison.Ordinal);
        Assert.Contains("newer", Refusal(O(2, "logical", Manifest(schema: latest + 1) with { AppVersion = "9.0.0" }, "secrets.key", "backup.key", "business-ca.key")), StringComparison.Ordinal);
        Assert.Contains("business-ca.key", Refusal(O(2, "logical", Manifest(), "secrets.key", "backup.key")), StringComparison.Ordinal);
        Assert.Contains("branch-client.key", Refusal(O(2, "logical", Manifest(role: "branch"), "secrets.key", "backup.key")), StringComparison.Ordinal);
        Assert.Equal("combined", RestoreService.Check(O(2, "logical", Manifest(schema: latest), "secrets.key", "backup.key", "business-ca.key")).Role);
        Assert.Equal("branch", RestoreService.Check(O(2, "logical", Manifest(role: "branch", schema: latest - 2), "secrets.key", "backup.key", "branch-client.key")).Role);
    }

    [Fact]
    public void A_restore_leaves_out_the_extension_entries_and_adds_the_foreign_keys_after_the_data()
    {
        Assert.True(DumpRestore.NeedsSuperuser("2; 3079 483330 EXTENSION - btree_gist "));
        Assert.True(DumpRestore.NeedsSuperuser("8101; 0 0 COMMENT - EXTENSION btree_gist "));
        Assert.False(DumpRestore.NeedsSuperuser("383; 1259 489461 TABLE crm credit_hold_event kite_migrator"));
        Assert.True(DumpRestore.IsForeignKey("8521; 2606 491000 FK CONSTRAINT sales sale sale_terminal_id_fkey kite_migrator"));
        Assert.False(DumpRestore.IsForeignKey("8400; 2606 490000 CONSTRAINT sales sale sale_pkey kite_migrator"));
        const string script = """
            SELECT pg_catalog.set_config('search_path', '', false);

            ALTER TABLE ONLY sales.sale
                ADD CONSTRAINT sale_terminal_id_fkey FOREIGN KEY (terminal_id) REFERENCES core.terminal(id);

            ALTER TABLE ONLY iam."user"
                ADD CONSTRAINT user_default_branch_id_fkey FOREIGN KEY (default_branch_id) REFERENCES core.branch(id) ON DELETE SET NULL DEFERRABLE INITIALLY DEFERRED;
            """;
        var fks = DumpRestore.ForeignKeys(script);
        Assert.Equal(2, fks.Count);
        Assert.Equal(("sales.sale", "sale_terminal_id_fkey", "FOREIGN KEY (terminal_id) REFERENCES core.terminal(id)"), fks[0]);
        Assert.Equal("iam.\"user\"", fks[1].Table);
        Assert.EndsWith("DEFERRABLE INITIALLY DEFERRED", fks[1].Definition, StringComparison.Ordinal);
    }

    [Fact]
    public void Document_numbers_are_collected_from_the_events_taken_back()
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        RelocationService.CollectNumbers(JsonNode.Parse("""
            {"rows":[{"t":"sales.sale","o":"i","r":{"number":"INV-B02-2026-000017","qty":3,"note":"no digits at the end-x","id":"01a2cd8a-160c-7721-907e-93d7b0f0ea0c"}},
                     {"t":"repair.job","o":"u","r":{"number":"R-B02-2026-000004","lines":[{"ref":"TR-B02-2026-000002"}]}},{"t":"x","r":{"n":"12345"}}]}
            """), found);
        Assert.Contains("INV-B02-2026-000017", found);
        Assert.Contains("R-B02-2026-000004", found);
        Assert.Contains("TR-B02-2026-000002", found);
        Assert.DoesNotContain("12345", found);            // no prefix
        Assert.DoesNotContain("no digits at the end-x", found);
    }

    [Fact]
    public void The_secret_protector_takes_the_restored_key_while_the_server_runs()
    {
        var oldKey = RandomNumberGenerator.GetBytes(32);
        var newPc = new ReloadableSecretProtector(RandomNumberGenerator.GetBytes(32));
        var sealedOnOldPc = new AesGcmSecretProtector(oldKey).Protect("123456"u8);
        Assert.ThrowsAny<CryptographicException>(() => newPc.Unprotect(sealedOnOldPc));
        newPc.Reload(oldKey);
        Assert.Equal("123456", Encoding.UTF8.GetString(newPc.Unprotect(sealedOnOldPc)));
    }

    [Fact]
    public void A_branch_server_asks_again_for_its_certificate_with_the_same_key_and_head_office_can_tell()
    {
        var (csr, key) = BusinessCa.CreateBranchRequest("PC-B02");
        var again = BusinessCa.CreateBranchRequest("PC-B02", key);
        var now = DateTimeOffset.UtcNow;
        var ca = BusinessCa.CreateAuthority(Guid.NewGuid(), "Al Noor Mobiles LLC", now);
        var issued = BusinessCa.SignBranchRequest(ca, csr, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), now);
        Assert.True(BusinessCa.SameKey(issued, again));
        Assert.False(BusinessCa.SameKey(issued, BusinessCa.CreateBranchRequest("PC-B02").CsrPem));
        Assert.False(BusinessCa.SameKey(issued, "not a request"));
    }
}
