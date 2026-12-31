using Npgsql;
using Xunit;

namespace Kite.IntegrationTests;

/// <summary>
/// WhatsApp gateway events become visible in the order of their numbers (V0024, 0.13.1). Relays read "every event after the last one
/// applied"; before V0024 an event could commit after a later-numbered one had been read and was then never read (a customer's Approve
/// tap lost, seen as a rare failure of the Phase 8 exit gate). Two transactions write events at the same time here: the second waits
/// for the first to end, so a reader never sees a number before a smaller one that is still to commit.
/// </summary>
[Collection("server")]
public sealed class GatewayEventOrderTests(KiteServerFixture fx)
{
    private const string Insert = """
        INSERT INTO notif.gateway_event (origin_server_id, kind, status) VALUES ('00000000-0000-0000-0000-0000000000e1', 'status', 'sent') RETURNING seq
        """;
    private const string After = "SELECT coalesce(string_agg(seq::text, ',' ORDER BY seq), '') FROM notif.gateway_event WHERE origin_server_id = '00000000-0000-0000-0000-0000000000e1' AND seq > @after";

    [PgFact]
    public async Task A_later_event_waits_for_an_earlier_one_to_commit_so_a_reader_after_N_misses_none()
    {
        await using var a = new NpgsqlConnection(fx.DbCs);
        await using var b = new NpgsqlConnection(fx.DbCs);
        await using var reader = new NpgsqlConnection(fx.DbCs);
        await Task.WhenAll(a.OpenAsync(), b.OpenAsync(), reader.OpenAsync());
        var mark = await ScalarAsync<long>(reader, "SELECT coalesce(max(seq), 0) FROM notif.gateway_event");

        // A writes an event and has not committed (a delivery status being written).
        await using var ta = await a.BeginTransactionAsync();
        var seqA = await ScalarAsync<long>(a, Insert, ta);

        // B writes another (the customer's tap): it waits for A, instead of committing a later number first.
        await using var tb = await b.BeginTransactionAsync();
        var bInsert = ScalarAsync<long>(b, Insert, tb);
        await Task.Delay(700);
        Assert.False(bInsert.IsCompleted, "the second event did not wait for the first transaction");

        // A reader now sees nothing after its mark: nothing it could skip past.
        Assert.Equal("", await ReadAfterAsync(reader, mark));

        await ta.CommitAsync();
        var seqB = await bInsert.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.True(seqB > seqA, $"{seqB} after {seqA}");
        Assert.Equal($"{seqA}", await ReadAfterAsync(reader, mark));   // B is not visible yet, A is: nothing behind the reader
        await tb.CommitAsync();
        Assert.Equal($"{seqA},{seqB}", await ReadAfterAsync(reader, mark));

        // A rolled-back event leaves a gap; numbers never go back.
        await using (var tr = await a.BeginTransactionAsync())
        {
            await ScalarAsync<long>(a, Insert, tr);
            await tr.RollbackAsync();
        }
        var next = await ScalarAsync<long>(a, Insert);
        Assert.True(next > seqB + 1, $"{next} after {seqB} and a rolled-back number");
        Assert.Equal($"{next}", await ReadAfterAsync(reader, seqB));
    }

    private static async Task<string> ReadAfterAsync(NpgsqlConnection c, long after)
    {
        await using var cmd = new NpgsqlCommand(After, c);
        cmd.Parameters.AddWithValue("after", after);
        return (string)(await cmd.ExecuteScalarAsync())!;
    }

    private static async Task<T> ScalarAsync<T>(NpgsqlConnection c, string sql, NpgsqlTransaction? tx = null)
    {
        await using var cmd = new NpgsqlCommand(sql, c, tx);
        return (T)(await cmd.ExecuteScalarAsync())!;
    }
}
