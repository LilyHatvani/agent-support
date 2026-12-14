using AgentSupport.Api.Hosting;
using AgentSupport.Api.Tests.Support;
using AgentKit.Postgres;
using Xunit;

namespace AgentSupport.Api.Tests.Boot;

/// <summary>
/// A boot migration that fails (docs/ROADMAP.md AS1, Edges): the script that failed leaves nothing of itself, the ones
/// before it stay applied, the host doesn't start, and the log names the script.
/// </summary>
[Trait("Category", "RequiresPostgres")]
public sealed class FailedMigrationTests
{
    [Fact]
    public async Task A_script_that_fails_leaves_none_of_its_schema_and_the_log_names_it()
    {
        await using var db = await ScratchDatabase.CreateAsync();
        // Something already in the way of the third script: a view where 0003 makes the accounts table. 0003's next table
        // points at it and can't.
        await using (var connection = new Npgsql.NpgsqlConnection(db.ConnectionString))
        {
            await connection.OpenAsync(TestContext.Current.CancellationToken);
            await using var arrange = new Npgsql.NpgsqlCommand(
                "CREATE SCHEMA support; CREATE VIEW support.support_accounts AS SELECT gen_random_uuid() AS id;", connection);
            await arrange.ExecuteNonQueryAsync(TestContext.Current.CancellationToken);
        }
        var logs = new CapturingLoggerFactory();

        await Assert.ThrowsAsync<MigrationFailedException>(() =>
            BootMigration.RunAsync(db.ConnectionString, logs.Create("AgentSupport"),
                TestContext.Current.CancellationToken));

        var line = Assert.Single(logs.Lines, l => l.StartsWith("Fatal", StringComparison.Ordinal));
        Assert.Contains("0003_standalone.sql", line);
        Assert.Equal(["0001_import.sql", "0002_generic_names.sql"],
            await db.ScalarListAsync("SELECT name FROM public.support_schema_migrations ORDER BY name"));
        // Nothing 0003 makes is there: not the tables before the one that failed, nor any after it.
        Assert.Equal(0L, await db.ScalarAsync<long>(
            "SELECT count(*) FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = 'support' "
            + "AND c.relname IN ('support_account_logins', 'support_sessions', 'support_instance', 'support_communities', 'support_admin_events')"));
        Assert.Equal("v", await db.ScalarAsync<string>(
            "SELECT c.relkind::text FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = 'support' AND c.relname = 'support_accounts'"));
        // And the connection string, which carries the password, is never in the log.
        Assert.DoesNotContain(logs.Lines, l => l.Contains("Password", StringComparison.OrdinalIgnoreCase));
    }
}
