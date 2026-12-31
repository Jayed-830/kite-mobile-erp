using System.Formats.Tar;
using System.IO.Pipelines;
using System.Security.Cryptography;
using System.Text.Json;
using Kite.Identity;

namespace Kite.Host.Infrastructure;

/// <summary>What a backup says about itself (format 2, from 0.13.1).</summary>
public sealed record BackupManifest(
    string Format, string Kind, DateTimeOffset CreatedAt, Guid? ServerId, Guid? BusinessId, Guid? BranchId, string? Role, string? InstallationId,
    string? BusinessName, string? ServerName, string MachineName, string AppVersion, int SchemaVersion, string DatabaseEntry);

public sealed record BackupKeyEntry(string File, string Purpose, string Key);

/// <summary>A backup opened with its key: the manifest and keys (format 2), and the database part written to a work file.</summary>
public sealed class OpenedBackup(int format, string kind, BackupManifest? manifest, IReadOnlyList<(string File, string Purpose, byte[] Key)> keys, string? databaseFile)
{
    /// <summary>1 (0.13.0 and earlier: the database only) or 2 (with the manifest and the server's keys).</summary>
    public int Format { get; } = format;
    /// <summary>"logical" (a database dump) or "base" (a base backup for a point-in-time restore).</summary>
    public string Kind { get; } = kind;
    public BackupManifest? Manifest { get; } = manifest;
    public IReadOnlyList<(string File, string Purpose, byte[] Key)> Keys { get; } = keys;
    public string? DatabaseFile { get; } = databaseFile;
}

/// <summary>
/// The inside of a .kbak file from 0.13.1 (format 2): a tar with manifest.json, keys.json (every key in the server's data
/// folder) and the database part (database.dump from pg_dump, or base.tar from pg_basebackup), the whole encrypted with the
/// backup key. The keys never touch the disk unencrypted: the tar is written straight into the encryption and read straight
/// out of the decryption. Format 1 (0.13.0 and earlier) is the database part alone; it is still read.
/// </summary>
public static class BackupBundle
{
    public const string Format = "kite-backup/2";
    public const string ManifestEntry = "manifest.json", KeysEntry = "keys.json";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static ReadOnlySpan<byte> PgDumpMagic => "PGDMP"u8;

    public static async Task WriteEncryptedAsync(Stream output, byte[] backupKey, BackupManifest manifest,
        IReadOnlyList<(string File, string Purpose, byte[] Key)> keys, string databaseFile, CancellationToken ct)
    {
        var pipe = new Pipe();
        var writer = Task.Run(async () =>
        {
            try
            {
                await using var stream = pipe.Writer.AsStream(leaveOpen: true);
                await using (var tar = new TarWriter(stream, TarEntryFormat.Pax, leaveOpen: true))
                {
                    await WriteBytesAsync(tar, ManifestEntry, JsonSerializer.SerializeToUtf8Bytes(manifest, Json), ct);
                    var entries = keys.Select(k => new BackupKeyEntry(k.File, k.Purpose, Convert.ToBase64String(k.Key))).ToList();
                    await WriteBytesAsync(tar, KeysEntry, JsonSerializer.SerializeToUtf8Bytes(entries, Json), ct);
                    await tar.WriteEntryAsync(databaseFile, manifest.DatabaseEntry, ct);
                }
                await pipe.Writer.CompleteAsync();
            }
            catch (Exception e) { await pipe.Writer.CompleteAsync(e); throw; }
        }, ct);
        await using (var input = pipe.Reader.AsStream())
            await BackupCrypto.EncryptAsync(input, output, backupKey, ct);
        await writer;
    }

    private static async Task WriteBytesAsync(TarWriter tar, string name, byte[] bytes, CancellationToken ct)
    {
        using var data = new MemoryStream(bytes, writable: false);
        var entry = new PaxTarEntry(TarEntryType.RegularFile, name) { DataStream = data };
        await tar.WriteEntryAsync(entry, ct);
    }

    /// <summary>
    /// Decrypts a backup and writes its database dump to <paramref name="workDir"/> (a base backup's part is not taken out:
    /// a base backup is for a support restore to a point in time). Throws <see cref="CryptographicException"/> when the key
    /// does not open it, or the file was damaged or cut short; it returns only after the whole file has been checked.
    /// </summary>
    public static async Task<OpenedBackup> OpenEncryptedAsync(Stream encrypted, byte[] backupKey, string workDir, CancellationToken ct)
    {
        Directory.CreateDirectory(workDir);
        var pipe = new Pipe();
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var decrypt = Task.Run(async () =>
        {
            try
            {
                await using (var plain = pipe.Writer.AsStream(leaveOpen: true))
                    await BackupCrypto.DecryptAsync(encrypted, plain, backupKey, stop.Token);
                await pipe.Writer.CompleteAsync();
            }
            catch (Exception e) { await pipe.Writer.CompleteAsync(e); throw; }
        }, CancellationToken.None);

        OpenedBackup opened;
        var whole = true;   // false: the rest of the file is not needed (a base backup), so its decryption is stopped
        try
        {
            await using var reader = pipe.Reader.AsStream(leaveOpen: true);
            var head = new byte[512];
            var got = 0;
            while (got < head.Length) { var n = await reader.ReadAsync(head.AsMemory(got), ct); if (n == 0) break; got += n; }
            await using var all = new PrefixedStream(head.AsMemory(0, got), reader);
            if (got >= PgDumpMagic.Length && head.AsSpan(0, PgDumpMagic.Length).SequenceEqual(PgDumpMagic))
            {
                var dump = Path.Combine(workDir, "database.dump");
                await using (var f = File.Create(dump)) await all.CopyToAsync(f, ct);
                opened = new OpenedBackup(1, "logical", null, [], dump);
            }
            else
            {
                await using var tar = new TarReader(all, leaveOpen: true);
                var first = await tar.GetNextEntryAsync(copyData: false, ct);
                if (first?.Name != ManifestEntry)
                {
                    whole = false;   // format 1 base backup: a tar of the PostgreSQL data folder
                    opened = new OpenedBackup(1, "base", null, [], null);
                }
                else
                {
                    var manifest = await JsonSerializer.DeserializeAsync<BackupManifest>(first.DataStream!, Json, ct)
                        ?? throw new InvalidDataException("the manifest is empty");
                    if (manifest.Format != Format) throw new CryptographicException($"This backup has format {manifest.Format}, which this KITE does not know. Update KITE.");
                    var keysEntry = await tar.GetNextEntryAsync(copyData: false, ct);
                    if (keysEntry?.Name != KeysEntry || keysEntry.DataStream is null) throw new InvalidDataException("there is no keys part");
                    var keys = (await JsonSerializer.DeserializeAsync<List<BackupKeyEntry>>(keysEntry.DataStream, Json, ct) ?? [])
                        .Select(k => (k.File, k.Purpose, Convert.FromBase64String(k.Key))).ToList();
                    var db = await tar.GetNextEntryAsync(copyData: false, ct);
                    if (db?.Name != manifest.DatabaseEntry || db.DataStream is null) throw new InvalidDataException("there is no database part");
                    string? file = null;
                    if (manifest.Kind == "logical")
                    {
                        file = Path.Combine(workDir, "database.dump");
                        await using (var f = File.Create(file)) await db.DataStream.CopyToAsync(f, ct);
                        while (await tar.GetNextEntryAsync(copyData: false, ct) is not null) { }
                        await all.CopyToAsync(Stream.Null, ct);
                    }
                    else whole = false;
                    opened = new OpenedBackup(2, manifest.Kind, manifest, keys, file);
                }
            }
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // A problem with the decryption (a wrong key, a damaged or cut-short file) explains anything else that went wrong.
            if (!decrypt.IsCompleted) stop.Cancel();
            try { await decrypt; }
            catch (CryptographicException) { throw; }
            catch (Exception) { /* stopped here */ }
            if (e is InvalidDataException or JsonException or FormatException or EndOfStreamException)
                throw new CryptographicException("The backup file is damaged: " + e.Message, e);
            throw;
        }
        if (!whole)
        {
            stop.Cancel();
            try { await decrypt; } catch (Exception) when (stop.IsCancellationRequested) { }
            return opened;
        }
        await decrypt;   // the last part has been checked: the file is whole and unchanged
        return opened;
    }

    /// <summary>Reads a few bytes already taken from a stream, then the rest of it.</summary>
    private sealed class PrefixedStream(ReadOnlyMemory<byte> prefix, Stream rest) : Stream
    {
        private ReadOnlyMemory<byte> _prefix = prefix;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override int Read(Span<byte> buffer)
        {
            if (_prefix.Length > 0) { var n = Math.Min(buffer.Length, _prefix.Length); _prefix.Span[..n].CopyTo(buffer); _prefix = _prefix[n..]; return n; }
            return rest.Read(buffer);
        }
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            if (_prefix.Length > 0) { var n = Math.Min(buffer.Length, _prefix.Length); _prefix[..n].CopyTo(buffer); _prefix = _prefix[n..]; return n; }
            return await rest.ReadAsync(buffer, ct);
        }
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
