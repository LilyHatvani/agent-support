using AgentSupport.Api.Hosting;
using AgentSupport.Api.Tests.Support;
using AgentSupport.Core;
using Microsoft.Extensions.Configuration;
using Npgsql;
using Xunit;

namespace AgentSupport.Api.Tests.Boot;

/// <summary>
/// Every serving session runs as <c>support_runtime</c>, which may only call the schema's functions and read its views:
/// on a fresh connection and on one the pool hands out again after its reset.
/// </summary>
public sealed class RuntimeRoleTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task A_reused_pooled_connection_is_still_the_runtime_role_and_still_reads_no_table()
    {
        await using var scratch = await ScratchDatabase.CreateAsync();
        await SupportSchema.MigrateAsync(scratch.ConnectionString, Ct);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [SupportDatabaseConnection.UrlVariable] = DatabaseUrl.For(scratch.ConnectionString),
        }).Build();
        var pooled = new NpgsqlConnectionStringBuilder(new SupportDatabaseConnection(configuration).PooledConnectionString)
        {
            MaxPoolSize = 1,
        }.ConnectionString;
        await using var pool = NpgsqlDataSource.Create(pooled);

        for (var use = 0; use < 3; use++)
        {
            await using var connection = await pool.OpenConnectionAsync(Ct);
            await using (var who = new NpgsqlCommand("SELECT current_user", connection))
                Assert.Equal(SupportDatabaseConnection.RuntimeRole, (string?)await who.ExecuteScalarAsync(Ct));
            await using var table = new NpgsqlCommand("SELECT count(*) FROM support.support_tenants", connection);
            var refused = await Assert.ThrowsAsync<PostgresException>(() => table.ExecuteScalarAsync(Ct));
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, refused.SqlState);
        }
    }
}
