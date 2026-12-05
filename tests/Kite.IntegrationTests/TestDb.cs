using Kite.Persistence;
using Npgsql;

namespace Kite.IntegrationTests;

/// <summary>
/// Runs the bootstrap script on a test database. Test classes run in parallel and the script creates cluster-wide roles
/// (check, then create), so two first runs on a fresh cluster could both try to create them: a lock taken in the
/// maintenance database (advisory locks belong to one database) lets one bootstrap run at a time.
/// </summary>
public static class TestDb
{
    public static async Task BootstrapAsync(string superCs, string dbCs)
    {
        await using var admin = new NpgsqlConnection(superCs);
        await admin.OpenAsync();
        await using (var lockCmd = new NpgsqlCommand("SELECT pg_advisory_lock(hashtextextended('kite:test:bootstrap', 0))", admin))
            await lockCmd.ExecuteNonQueryAsync();
        try
        {
            await using var conn = new NpgsqlConnection(dbCs);
            await conn.OpenAsync();
            await using var boot = new NpgsqlCommand(Migrator.BootstrapSql(), conn);
            await boot.ExecuteNonQueryAsync();
            await using var pw = new NpgsqlCommand("ALTER ROLE kite_migrator PASSWORD 'migrator-test-pw'; ALTER ROLE kite_app PASSWORD 'app-test-pw';", conn);
            await pw.ExecuteNonQueryAsync();
        }
        finally
        {
            await using var unlock = new NpgsqlCommand("SELECT pg_advisory_unlock(hashtextextended('kite:test:bootstrap', 0))", admin);
            await unlock.ExecuteNonQueryAsync();
        }
    }
}
