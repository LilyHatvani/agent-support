using AgentKit.Postgres;
using AgentSupport.Core;
using AgentSupport.Core.Logging;
using ILogger = AgentSupport.Core.Logging.ILogger;

namespace AgentSupport.Api.Hosting;

/// <summary>
/// The schema migration the host runs before it listens. Each script is one transaction with the row that records it,
/// so a script that fails leaves nothing of itself; this logs which one failed and why, then rethrows, so the process
/// exits and a platform keeps the previous deployment serving.
/// </summary>
public static class BootMigration
{
    public static async Task RunAsync(string ownerConnectionString, ILogger log, CancellationToken cancellationToken = default)
    {
        MigrationResult migrated;
        try
        {
            migrated = await SupportSchema.MigrateAsync(ownerConnectionString, cancellationToken);
            // The MCP door's OAuth tables: AgentKit.McpOAuth's own script, in their own schema (every statement IF NOT EXISTS).
            await AgentSupport.Api.Mcp.McpDoor.EnsureSchemaAsync(ownerConnectionString, cancellationToken);
        }
        catch (MigrationFailedException ex)
        {
            // The script's name, and the database's own sentence: never the connection string.
            var cause = ex.InnerException is Npgsql.PostgresException pg ? $"{pg.SqlState} {pg.MessageText}" : ex.InnerException?.GetType().Name ?? ex.Message;
            log.Log(LogLevel.Fatal, $"Schema migration failed at {ex.Script ?? "an unnamed step"}: {cause}. Nothing of that script was applied; the service doesn't start.");
            throw;
        }
        log.Log(LogLevel.Info,
            $"Schema: {migrated.Applied.Count} script(s) applied{(migrated.Applied.Count > 0 ? " (" + string.Join(", ", migrated.Applied) + ")" : "")}, {migrated.AlreadyApplied} already.");
    }
}
