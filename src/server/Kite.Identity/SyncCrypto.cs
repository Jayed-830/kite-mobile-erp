using System.Globalization;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Kite.Identity;

/// <summary>
/// Signatures and sealed files for synchronisation (blueprint 7.1, 7.7). A batch is signed with the sending server's own
/// key (ECDSA P-256, SHA-256), so a batch moved on a USB stick is as trustworthy as one sent over mutual TLS. A .kitesync
/// file is encrypted for one receiver (ephemeral ECDH with the receiver's certificate key, AES-256-GCM) and signed by its
/// sender; the header (business, sender, receiver, kind, time) is authenticated with it.
/// </summary>
public static class SyncCrypto
{
    public const string FileFormat = "kitesync";
    public const int FileVersion = 1;

    /// <summary>What a batch signature covers: the batch and, for each event, its id, sequence and payload hash.</summary>
    public static byte[] BatchDigest(Guid batchId, long fromSeq, long toSeq, IEnumerable<(Guid EventId, long Seq, string PayloadSha256Hex)> events)
    {
        ArgumentNullException.ThrowIfNull(events);
        var sb = new StringBuilder();
        sb.Append("kite-batch-v1|").Append(batchId.ToString("D")).Append('|')
          .Append(fromSeq.ToString(CultureInfo.InvariantCulture)).Append('|').Append(toSeq.ToString(CultureInfo.InvariantCulture));
        foreach (var (id, seq, hash) in events)
            sb.Append('\n').Append(id.ToString("D")).Append('|').Append(seq.ToString(CultureInfo.InvariantCulture)).Append('|').Append(hash.ToLowerInvariant());
        return SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
    }

    public static string Sha256Hex(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    public static byte[] Sign(ECDsa key, byte[] digest)
    {
        ArgumentNullException.ThrowIfNull(key);
        return key.SignHash(digest, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }

    public static bool Verify(X509Certificate2 signer, byte[] digest, byte[] signature)
    {
        ArgumentNullException.ThrowIfNull(signer);
        using var key = signer.GetECDsaPublicKey();
        return key is not null && signature.Length > 0 && key.VerifyHash(digest, signature, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
    }

    public sealed record FileHeader(string Kind, Guid BusinessId, Guid FromServerId, Guid ToServerId, DateTimeOffset CreatedAt)
    {
        public string Canonical() =>
            string.Join('|', FileFormat, FileVersion.ToString(CultureInfo.InvariantCulture), Kind, BusinessId.ToString("D"), FromServerId.ToString("D"),
                ToServerId.ToString("D"), CreatedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
    }

    /// <summary>Encrypts <paramref name="plaintext"/> for the holder of <paramref name="recipient"/>'s private key and signs it.</summary>
    public static byte[] SealFile(FileHeader header, byte[] plaintext, X509Certificate2 recipient, ECDsa signer)
    {
        ArgumentNullException.ThrowIfNull(header);
        ArgumentNullException.ThrowIfNull(recipient);
        using var recipientKey = recipient.GetECDsaPublicKey() ?? throw new CryptographicException("The receiver's certificate has no EC key.");
        using var recipientDh = ECDiffieHellman.Create(recipientKey.ExportParameters(false));
        using var ephemeral = ECDiffieHellman.Create(ECCurve.NamedCurves.nistP256);
        var aad = Encoding.UTF8.GetBytes(header.Canonical());
        var key = ephemeral.DeriveKeyFromHash(recipientDh.PublicKey, HashAlgorithmName.SHA256, Encoding.UTF8.GetBytes("kitesync-v1"), SHA256.HashData(aad));
        var nonce = RandomNumberGenerator.GetBytes(12);
        var cipher = new byte[plaintext.Length];
        var tag = new byte[16];
        using (var gcm = new AesGcm(key, 16)) gcm.Encrypt(nonce, plaintext, cipher, tag, aad);
        CryptographicOperations.ZeroMemory(key);
        var eph = ephemeral.PublicKey.ExportSubjectPublicKeyInfo();
        var signature = Sign(signer, FileDigest(aad, eph, nonce, cipher, tag));
        var doc = new JsonObject
        {
            ["format"] = FileFormat,
            ["version"] = FileVersion,
            ["kind"] = header.Kind,
            ["business"] = header.BusinessId.ToString("D"),
            ["from"] = header.FromServerId.ToString("D"),
            ["to"] = header.ToServerId.ToString("D"),
            ["createdAt"] = header.CreatedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            ["ephemeralKey"] = Convert.ToBase64String(eph),
            ["nonce"] = Convert.ToBase64String(nonce),
            ["ciphertext"] = Convert.ToBase64String(cipher),
            ["tag"] = Convert.ToBase64String(tag),
            ["signature"] = Convert.ToBase64String(signature),
        };
        return Encoding.UTF8.GetBytes(doc.ToJsonString());
    }

    /// <summary>Reads a file's header without opening it, to know who sent it and for whom.</summary>
    public static FileHeader ReadHeader(byte[] file)
    {
        JsonObject doc;
        try { doc = JsonNode.Parse(file) as JsonObject ?? throw new CryptographicException("Not a sync file."); }
        catch (JsonException) { throw new CryptographicException("Not a sync file."); }
        if ((string?)doc["format"] != FileFormat) throw new CryptographicException("Not a KITE sync file.");
        if ((int?)doc["version"] != FileVersion) throw new CryptographicException("This sync file was made by a different KITE version.");
        try
        {
            return new FileHeader((string)doc["kind"]!, Guid.Parse((string)doc["business"]!), Guid.Parse((string)doc["from"]!), Guid.Parse((string)doc["to"]!),
                DateTimeOffset.Parse((string)doc["createdAt"]!, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind));
        }
        catch (Exception e) when (e is FormatException or InvalidOperationException or NullReferenceException) { throw new CryptographicException("The sync file's header is damaged."); }
    }

    /// <summary>Checks the sender's signature, then decrypts with this server's key. Throws if either fails.</summary>
    public static byte[] OpenFile(byte[] file, X509Certificate2 sender, ECDsa recipientPrivate)
    {
        ArgumentNullException.ThrowIfNull(recipientPrivate);
        var header = ReadHeader(file);
        var doc = (JsonObject)JsonNode.Parse(file)!;
        byte[] eph, nonce, cipher, tag, signature;
        try
        {
            eph = Convert.FromBase64String((string)doc["ephemeralKey"]!);
            nonce = Convert.FromBase64String((string)doc["nonce"]!);
            cipher = Convert.FromBase64String((string)doc["ciphertext"]!);
            tag = Convert.FromBase64String((string)doc["tag"]!);
            signature = Convert.FromBase64String((string)doc["signature"]!);
        }
        catch (Exception e) when (e is FormatException or NullReferenceException or InvalidOperationException) { throw new CryptographicException("The sync file is damaged."); }
        var aad = Encoding.UTF8.GetBytes(header.Canonical());
        if (!Verify(sender, FileDigest(aad, eph, nonce, cipher, tag), signature))
            throw new CryptographicException("The sync file's signature does not match its sender.");
        using var mine = ECDiffieHellman.Create(recipientPrivate.ExportParameters(true));
        using var peer = ECDiffieHellman.Create();
        peer.ImportSubjectPublicKeyInfo(eph, out _);
        var key = mine.DeriveKeyFromHash(peer.PublicKey, HashAlgorithmName.SHA256, Encoding.UTF8.GetBytes("kitesync-v1"), SHA256.HashData(aad));
        var plain = new byte[cipher.Length];
        try
        {
            using var gcm = new AesGcm(key, 16);
            gcm.Decrypt(nonce, cipher, tag, plain, aad);
        }
        catch (AuthenticationTagMismatchException) { throw new CryptographicException("The sync file is not for this server, or it was changed."); }
        finally { CryptographicOperations.ZeroMemory(key); }
        return plain;
    }

    private static byte[] FileDigest(byte[] aad, byte[] eph, byte[] nonce, byte[] cipher, byte[] tag)
    {
        using var h = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var part in new[] { aad, eph, nonce, cipher, tag })
        {
            h.AppendData(BitConverter.GetBytes(part.Length));
            h.AppendData(part);
        }
        return h.GetHashAndReset();
    }
}
