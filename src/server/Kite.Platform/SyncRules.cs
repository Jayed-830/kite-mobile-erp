using System.Text.Json.Nodes;

namespace Kite.Platform;

/// <summary>
/// The decisions of the sync protocol that do not need a database (blueprint 7.3–7.6), so they are tested on their own:
/// retry delays, how a batch is cut, what a receiver does with a batch's sequence numbers, which event shapes it accepts,
/// and which rows of a head-office event a branch is sent.
/// </summary>
public static class SyncRules
{
    /// <summary>The protocol spoken on the sync port: a minor change is backward compatible, a major one is not.</summary>
    public const string Protocol = "1.0";
    public static int ProtocolMajor(string? protocol) =>
        int.TryParse((protocol ?? "").Split('.')[0], System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var m) ? m : -1;

    /// <summary>The shape of sync.changes rows this build writes and understands (sync.event_schema() in V0021).</summary>
    public const int EventSchema = 1;
    /// <summary>Head office accepts events one shape behind, converted by an upcaster (7.6).</summary>
    public const int OldestAcceptedSchema = EventSchema - 1;

    public const int BatchMaxEvents = 500;
    public const long BatchMaxBytes = 2 * 1024 * 1024;

    /// <summary>
    /// Retry delays after transport failures (7.5): 5 s, 10 s, 30 s, 1 min, 5 min, then every 15 min, for ever, each
    /// spread by up to a fifth either way so a hundred branches coming back do not knock at the same second.
    /// </summary>
    /// <param name="jitterPermille">0 to 1000: 0 is a fifth sooner, 500 on time, 1000 a fifth later.</param>
    public static TimeSpan Backoff(int failures, int jitterPermille)
    {
        if (failures <= 0) return TimeSpan.Zero;
        int[] steps = [5, 10, 30, 60, 300, 900];
        long ms = steps[Math.Min(failures, steps.Length) - 1] * 1000L;
        return TimeSpan.FromMilliseconds(ms * (800 + Math.Clamp(jitterPermille, 0, 1000) * 400L / 1000) / 1000);
    }

    /// <summary>How many of the next events (with their sizes) go in one batch: up to the event and byte limits, at least one.</summary>
    public static int Cut(IReadOnlyList<long> sizes, int maxEvents = BatchMaxEvents, long maxBytes = BatchMaxBytes)
    {
        ArgumentNullException.ThrowIfNull(sizes);
        long bytes = 0;
        var n = 0;
        foreach (var s in sizes)
        {
            if (n >= maxEvents || (n > 0 && bytes + s > maxBytes)) break;
            bytes += s;
            n++;
        }
        return n;
    }

    public enum BatchVerdict { Accept, Duplicate, Gap, Invalid }

    /// <summary>
    /// What a receiver does with a batch, given the next sequence it expects from that server (7.3): a batch that starts
    /// later leaves a gap (the sender resends from what is expected); one that ends before it is a repeat (acknowledged
    /// again, nothing stored twice); one that overlaps is stored from the expected sequence on. The events must run without
    /// a hole from <paramref name="fromSeq"/> to <paramref name="toSeq"/>.
    /// </summary>
    public static (BatchVerdict Verdict, long Ack) Judge(long expected, long fromSeq, long toSeq, IReadOnlyList<long> seqs)
    {
        ArgumentNullException.ThrowIfNull(seqs);
        if (fromSeq < 1 || toSeq < fromSeq || seqs.Count != toSeq - fromSeq + 1) return (BatchVerdict.Invalid, expected - 1);
        for (var i = 0; i < seqs.Count; i++)
            if (seqs[i] != fromSeq + i) return (BatchVerdict.Invalid, expected - 1);
        if (fromSeq > expected) return (BatchVerdict.Gap, expected - 1);
        if (toSeq < expected) return (BatchVerdict.Duplicate, expected - 1);
        return (BatchVerdict.Accept, toSeq);
    }

    public enum SchemaVerdict { Apply, Upcast, Gate, Refuse }

    /// <summary>
    /// Whether an event of shape <paramref name="schema"/> can be applied here (7.4, 7.6): the current shape is applied,
    /// one older shape is converted first, a newer shape stops the stream at that event until this server is upgraded,
    /// anything older than that is refused (the sender must upgrade).
    /// </summary>
    public static SchemaVerdict Schema(int schema, int current = EventSchema) =>
        schema == current ? SchemaVerdict.Apply
        : schema > current ? SchemaVerdict.Gate
        : schema >= current - 1 ? SchemaVerdict.Upcast
        : SchemaVerdict.Refuse;

    /// <summary>
    /// The rows of a head-office event that are for <paramref name="branchId"/>: rows naming their branches ("g") only when
    /// the branch is among them; rows naming none are for every branch.
    /// </summary>
    public static JsonArray RowsFor(JsonArray rows, Guid branchId)
    {
        ArgumentNullException.ThrowIfNull(rows);
        var b = branchId.ToString("D");
        var result = new JsonArray();
        foreach (var r in rows.OfType<JsonObject>())
        {
            if (r["g"] is JsonArray g && !g.Any(x => string.Equals((string?)x, b, StringComparison.OrdinalIgnoreCase))) continue;
            var copy = (JsonObject)r.DeepClone();
            copy.Remove("g");
            result.Add(copy);
        }
        return result;
    }
}
