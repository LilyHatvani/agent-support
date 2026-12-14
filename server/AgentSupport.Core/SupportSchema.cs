using AgentKit.Postgres;

namespace AgentSupport.Core;

/// <summary>
/// The engine's schema: numbered run-once scripts (<c>Migrations/*.sql</c>, embedded), each applied in its own
/// transaction with the row that records it, by AgentKit.Postgres's migrator; then the runtime's grants, on every start. A failed script throws
/// <see cref="MigrationFailedException"/> naming it and leaves nothing of itself behind.
/// </summary>
public static class SupportSchema
{
    /// <summary>The applied-scripts table. Its own name, so the engine can share a database with another product.</summary>
    public const string MigrationsTable = "public.support_schema_migrations";

    /// <summary>The migrator's advisory lock key: "SUPPORTM".</summary>
    public const long LockKey = 0x5355_5050_4F52_544D;

    /// <summary>The scripts, in order.</summary>
    public static IReadOnlyList<MigrationScript> Scripts { get; } =
        MigrationScript.FromEmbeddedResources(typeof(SupportSchema).Assembly, "migrations/");

    /// <summary>Applies the scripts not yet applied, as <paramref name="ownerConnectionString"/>'s login.</summary>
    public static Task<MigrationResult> MigrateAsync(string ownerConnectionString, CancellationToken cancellationToken = default) =>
        Migrator.RunAsync(ownerConnectionString, Scripts, new MigratorOptions
        {
            Table = MigrationsTable,
            LockKey = LockKey,
            LockTimeout = TimeSpan.FromSeconds(5),
            LockRetryFor = TimeSpan.FromMinutes(2),
            AfterScripts = GrantAsync,
        }, cancellationToken);

    /// <summary>The runtime's grants (<c>Schema/grants.sql</c>): change-only, so a start where they are right reads the catalog only.</summary>
    private static async Task GrantAsync(Npgsql.NpgsqlConnection connection, CancellationToken cancellationToken)
    {
        await using var command = new Npgsql.NpgsqlCommand(Grants, connection) { CommandTimeout = 300 };
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static readonly string Grants = ReadResource("schema/grants.sql");

    private static string ReadResource(string name)
    {
        using var stream = typeof(SupportSchema).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException($"The embedded resource {name} is missing.");
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
