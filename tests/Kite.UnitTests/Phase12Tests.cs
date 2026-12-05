using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Kite.Identity;
using Kite.Platform;
using Xunit;

namespace Kite.UnitTests;

/// <summary>Phase 12 protocol decisions against the vectors of an independent Python implementation (tests/vectors/generators/sync_vectors.py).</summary>
public sealed class SyncVectorTests
{
    private static readonly JsonElement V =
        JsonDocument.Parse(File.ReadAllText(Path.Combine(RepoRoot.Path, "tests", "vectors", "sync-protocol-vectors.json"))).RootElement;

    [Fact]
    public void Retry_delays_match()
    {
        foreach (var v in V.GetProperty("backoff").EnumerateArray())
            Assert.Equal(v.GetProperty("ms").GetInt64(), (long)SyncRules.Backoff(v.GetProperty("failures").GetInt32(), v.GetProperty("jitter").GetInt32()).TotalMilliseconds);
    }

    [Fact]
    public void Batch_cuts_match()
    {
        foreach (var v in V.GetProperty("cut").EnumerateArray())
            Assert.Equal(v.GetProperty("n").GetInt32(), SyncRules.Cut(v.GetProperty("sizes").EnumerateArray().Select(x => x.GetInt64()).ToList(),
                v.GetProperty("maxEvents").GetInt32(), v.GetProperty("maxBytes").GetInt64()));
    }

    [Fact]
    public void Batch_judgements_match()
    {
        foreach (var v in V.GetProperty("judge").EnumerateArray())
        {
            var (verdict, ack) = SyncRules.Judge(v.GetProperty("expected").GetInt64(), v.GetProperty("from").GetInt64(), v.GetProperty("to").GetInt64(),
                v.GetProperty("seqs").EnumerateArray().Select(x => x.GetInt64()).ToList());
            Assert.Equal(v.GetProperty("verdict").GetString(), verdict.ToString());
            Assert.Equal(v.GetProperty("ack").GetInt64(), ack);
        }
    }

    [Fact]
    public void Event_shape_verdicts_match()
    {
        foreach (var v in V.GetProperty("schema").EnumerateArray())
            Assert.Equal(v.GetProperty("verdict").GetString(), SyncRules.Schema(v.GetProperty("schema").GetInt32(), v.GetProperty("current").GetInt32()).ToString());
    }

    [Fact]
    public void Batch_digests_and_payload_hashes_match()
    {
        foreach (var v in V.GetProperty("digest").EnumerateArray())
        {
            var events = v.GetProperty("events").EnumerateArray()
                .Select(e => (e.GetProperty("eventId").GetGuid(), e.GetProperty("seq").GetInt64(), e.GetProperty("payloadSha256").GetString()!)).ToList();
            Assert.Equal(v.GetProperty("sha256").GetString(),
                Convert.ToHexStringLower(SyncCrypto.BatchDigest(v.GetProperty("batchId").GetGuid(), v.GetProperty("from").GetInt64(), v.GetProperty("to").GetInt64(), events)));
        }
        foreach (var v in V.GetProperty("payloadHash").EnumerateArray())
            Assert.Equal(v.GetProperty("sha256").GetString(), SyncCrypto.Sha256Hex(v.GetProperty("text").GetString()!));
    }
}

/// <summary>Phase 12: the protocol's own rules, signatures and sealed files.</summary>
public sealed class SyncProtocolTests
{
    [Fact]
    public void Retry_delays_climb_to_fifteen_minutes_and_stay_there_spread_by_a_fifth()
    {
        Assert.Equal(TimeSpan.Zero, SyncRules.Backoff(0, 500));
        Assert.Equal(TimeSpan.FromSeconds(5), SyncRules.Backoff(1, 500));
        Assert.Equal(TimeSpan.FromSeconds(4), SyncRules.Backoff(1, 0));
        Assert.Equal(TimeSpan.FromSeconds(6), SyncRules.Backoff(1, 1000));
        Assert.Equal(TimeSpan.FromMinutes(15), SyncRules.Backoff(6, 500));
        Assert.Equal(TimeSpan.FromMinutes(15), SyncRules.Backoff(600, 500));
        for (var f = 1; f < 10; f++) Assert.True(SyncRules.Backoff(f + 1, 500) >= SyncRules.Backoff(f, 500));
    }

    [Fact]
    public void A_batch_carries_at_least_one_event_and_respects_both_limits()
    {
        Assert.Equal(0, SyncRules.Cut([]));
        Assert.Equal(1, SyncRules.Cut([5_000_000]));
        Assert.Equal(500, SyncRules.Cut(Enumerable.Repeat(100L, 900).ToList()));
        Assert.Equal(2, SyncRules.Cut([1_000_000, 1_000_000, 1_000_000]));
    }

    [Fact]
    public void Gaps_repeats_overlaps_and_holes()
    {
        Assert.Equal((SyncRules.BatchVerdict.Accept, 3L), SyncRules.Judge(1, 1, 3, [1, 2, 3]));
        Assert.Equal((SyncRules.BatchVerdict.Gap, 0L), SyncRules.Judge(1, 4, 5, [4, 5]));
        Assert.Equal((SyncRules.BatchVerdict.Duplicate, 3L), SyncRules.Judge(4, 1, 3, [1, 2, 3]));
        Assert.Equal((SyncRules.BatchVerdict.Accept, 6L), SyncRules.Judge(4, 2, 6, [2, 3, 4, 5, 6]));
        Assert.Equal((SyncRules.BatchVerdict.Invalid, 3L), SyncRules.Judge(4, 4, 6, [4, 6, 5]));
        Assert.Equal(1, SyncRules.ProtocolMajor(SyncRules.Protocol));
        Assert.Equal(-1, SyncRules.ProtocolMajor("x.1"));
    }

    [Fact]
    public void A_branch_is_sent_only_the_rows_meant_for_it_without_the_target_list()
    {
        var b2 = Guid.NewGuid();
        var b3 = Guid.NewGuid();
        var rows = new JsonArray
        {
            new JsonObject { ["t"] = "catalog.product", ["r"] = new JsonObject { ["id"] = "1" } },
            new JsonObject { ["t"] = "inv.transfer", ["g"] = new JsonArray(b2.ToString(), b3.ToString().ToUpperInvariant()), ["r"] = new JsonObject { ["id"] = "2" } },
            new JsonObject { ["t"] = "device.device_unit", ["g"] = new JsonArray(b2.ToString()), ["r"] = new JsonObject { ["id"] = "3" } },
        };
        var forB3 = SyncRules.RowsFor(rows, b3);
        Assert.Equal(["1", "2"], forB3.Select(r => (string)r!["r"]!["id"]!).ToArray());
        Assert.All(forB3, r => Assert.False(r!.AsObject().ContainsKey("g")));
        Assert.Equal(3, SyncRules.RowsFor(rows, b2).Count);
        Assert.Equal(3, rows.Count);
        Assert.True(rows[1]!.AsObject().ContainsKey("g"));
    }

    private static X509Certificate2 Cert(ECDsa key, string name)
    {
        var req = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256);
        return req.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(30));
    }

    [Fact]
    public void A_signature_covers_every_event_id_sequence_and_payload()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var cert = Cert(key, "branch");
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var otherCert = Cert(other, "other");
        var batch = Guid.NewGuid();
        var e1 = Guid.NewGuid();
        var digest = SyncCrypto.BatchDigest(batch, 7, 8, [(e1, 7, SyncCrypto.Sha256Hex("a")), (Guid.NewGuid(), 8, SyncCrypto.Sha256Hex("b"))]);
        var sig = SyncCrypto.Sign(key, digest);
        Assert.True(SyncCrypto.Verify(cert, digest, sig));
        Assert.False(SyncCrypto.Verify(otherCert, digest, sig));
        Assert.False(SyncCrypto.Verify(cert, SyncCrypto.BatchDigest(batch, 7, 8, [(e1, 7, SyncCrypto.Sha256Hex("a2"))]), sig));
        Assert.False(SyncCrypto.Verify(cert, digest, []));
        Assert.NotEqual(Convert.ToHexString(digest), Convert.ToHexString(SyncCrypto.BatchDigest(batch, 7, 9, [(e1, 7, SyncCrypto.Sha256Hex("a"))])));
    }

    [Fact]
    public void A_sync_file_opens_only_for_its_receiver_and_only_as_its_sender_made_it()
    {
        using var senderKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var senderCert = Cert(senderKey, "sohar");
        using var receiverKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var receiverCert = Cert(receiverKey, "head office");
        using var strangerKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var strangerCert = Cert(strangerKey, "stranger");
        var header = new SyncCrypto.FileHeader("to-head-office", Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow);
        var plain = Encoding.UTF8.GetBytes("""{"events":[1,2,3],"note":"مبيعات صحار"}""");
        var file = SyncCrypto.SealFile(header, plain, receiverCert, senderKey);

        Assert.Equal(header.Canonical(), SyncCrypto.ReadHeader(file).Canonical());
        Assert.Equal(plain, SyncCrypto.OpenFile(file, senderCert, receiverKey));
        Assert.DoesNotContain("مبيعات", Encoding.UTF8.GetString(file), StringComparison.Ordinal);
        Assert.Throws<CryptographicException>(() => SyncCrypto.OpenFile(file, senderCert, strangerKey));
        Assert.Throws<CryptographicException>(() => SyncCrypto.OpenFile(file, strangerCert, receiverKey));
        // The header is bound to the contents: the same file readdressed does not open.
        var doc = JsonNode.Parse(file)!.AsObject();
        doc["to"] = Guid.NewGuid().ToString("D");
        Assert.Throws<CryptographicException>(() => SyncCrypto.OpenFile(Encoding.UTF8.GetBytes(doc.ToJsonString()), senderCert, receiverKey));
        Assert.Throws<CryptographicException>(() => SyncCrypto.ReadHeader(Encoding.UTF8.GetBytes("not json")));
        Assert.Throws<CryptographicException>(() => SyncCrypto.ReadHeader(Encoding.UTF8.GetBytes("""{"format":"other"}""")));
    }
}
