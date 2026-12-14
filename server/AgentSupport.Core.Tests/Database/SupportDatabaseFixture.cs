using AgentSupport.Core;
using Npgsql;
using NpgsqlTypes;
using Xunit;

namespace AgentSupport.Core.Tests.Database;

/// <summary>A JSONB argument for a support function (Npgsql would otherwise send a string as text).</summary>
public sealed record Jsonb(string Json);

/// <summary>
/// A scratch database per test class, built by the engine's own migrations (<see cref="SupportSchema"/>, the boot
/// migration) and dropped afterwards, with the integrated tenant arranged in it. The server comes from
/// <c>SUPPORT_TEST_PG</c>, a connection string to any database on it whose login may create databases; without it the
/// local PostgreSQL as <c>postgres</c> (its password from the environment or pgpass).
/// </summary>
/// <remarks>
/// Two data sources: <see cref="Admin"/> (the server login, for arranging rows no function writes) and
/// <see cref="Runtime"/>, every session of which runs as <c>support_runtime</c> (<c>-c role=support_runtime</c>), so a
/// test calls the functions with exactly the rights the service holds.
/// </remarks>
public sealed class SupportDatabaseFixture : IAsyncLifetime
{
    /// <summary>The integrated tenant's fixed id and key here (an instance configures its own key).</summary>
    public static readonly Guid IntegratedTenantId = Guid.Parse("00000000-0000-4000-8000-0000000000a1");

    public const string IntegratedTenantKey = "main";

    /// <summary>The trusted issuer the tests sign as.</summary>
    public const string IntegratedIssuer = "https://account.test";

    private const int CommandTimeoutSeconds = 300;

    private static int _next;

    private readonly string _serverConnectionString =
        Environment.GetEnvironmentVariable("SUPPORT_TEST_PG") is { Length: > 0 } configured
            ? configured
            : "Host=localhost;Port=5432;Username=postgres;Database=postgres";

    private readonly string _databaseName = $"support_test_{Guid.NewGuid():N}";

    public NpgsqlDataSource Admin { get; private set; } = null!;

    public NpgsqlDataSource Runtime { get; private set; } = null!;

    /// <summary>The scratch database as the server login.</summary>
    public string DatabaseConnectionString =>
        new NpgsqlConnectionStringBuilder(_serverConnectionString) { Database = _databaseName }.ConnectionString;

    public async ValueTask InitializeAsync()
    {
        await using (var server = new NpgsqlConnection(_serverConnectionString))
        {
            await server.OpenAsync();
            await using var create = new NpgsqlCommand($"CREATE DATABASE {_databaseName}", server) { CommandTimeout = CommandTimeoutSeconds };
            await create.ExecuteNonQueryAsync();
        }

        Admin = NpgsqlDataSource.Create(DatabaseConnectionString);
        await ReplayAsync();
        await ExecuteAsync(
            """
            INSERT INTO support.support_tenants
                (id, key, kind, guild_id, state, discoverable, identity_issuer, capability_source, attachment_ceiling_bytes)
            VALUES (@id, @key, 'integrated', NULL, 'provisioning', FALSE, NULL, 'adapter', 50 * 1024 * 1024)
            ON CONFLICT (key) DO NOTHING
            """,
            ("id", IntegratedTenantId), ("key", IntegratedTenantKey));
        Runtime = NpgsqlDataSource.Create(
            new NpgsqlConnectionStringBuilder(DatabaseConnectionString) { Options = "-c role=support_runtime" }.ConnectionString);
    }

    public async ValueTask DisposeAsync()
    {
        await Runtime.DisposeAsync();
        await Admin.DisposeAsync();
        NpgsqlConnection.ClearAllPools();
        await using var server = new NpgsqlConnection(_serverConnectionString);
        await server.OpenAsync();
        await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS {_databaseName} WITH (FORCE)", server) { CommandTimeout = CommandTimeoutSeconds };
        await drop.ExecuteNonQueryAsync();
    }

    /// <summary>Runs the boot migration over this database again: applied scripts are skipped, the grants re-asserted.</summary>
    public Task ReplayAsync() => SupportSchema.MigrateAsync(DatabaseConnectionString);

    /// <summary>A number no other test in the process uses (keys, guild ids, subjects).</summary>
    public static long Unique() => 1_000_000 + Interlocked.Increment(ref _next);

    // ---- Admin (arrange-only) ----

    public Task ExecuteAsync(string sql, params (string Name, object? Value)[] parameters) =>
        ExecuteOnAsync(Admin, sql, parameters);

    public Task<T?> ScalarAsync<T>(string sql, params (string Name, object? Value)[] parameters) =>
        ScalarOnAsync<T>(Admin, sql, parameters);

    // ---- Runtime (as support_runtime) ----
    //
    // Each call is its own transaction, run the way the service's repositories run one: when the call carries a Guid
    // parameter named "t" (the tenant every fn_* takes first), the transaction starts with
    // set_config('support.tenant_id', t, true), which the tenant-scoped vw_* read (views/03_support_views.sql).
    // RuntimeRowsAsTenantAsync names the scope explicitly (null = unset), for the tests of that scoping itself.

    public async Task RuntimeExecuteAsync(string sql, params (string Name, object? Value)[] parameters) =>
        await RuntimeRowsAsTenantAsync(TenantOf(parameters), sql, parameters);

    public async Task<T?> RuntimeScalarAsync<T>(string sql, params (string Name, object? Value)[] parameters)
    {
        var rows = await RuntimeRowsAsTenantAsync(TenantOf(parameters), sql, parameters);
        var value = rows.Count == 0 ? null : rows[0].Values.FirstOrDefault();
        return value is null ? default : (T)value;
    }

    /// <summary>The first row of a runtime query, by column name (null when there is none).</summary>
    public async Task<IReadOnlyDictionary<string, object?>?> RuntimeRowAsync(string sql, params (string Name, object? Value)[] parameters)
    {
        var rows = await RuntimeRowsAsync(sql, parameters);
        return rows.Count == 0 ? null : rows[0];
    }

    public Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> RuntimeRowsAsync(
        string sql, params (string Name, object? Value)[] parameters) =>
        RuntimeRowsAsTenantAsync(TenantOf(parameters), sql, parameters);

    /// <summary>A runtime query in one transaction scoped to <paramref name="tenant"/> (null: support.tenant_id unset).</summary>
    public async Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> RuntimeRowsAsTenantAsync(
        Guid? tenant, string sql, params (string Name, object? Value)[] parameters)
    {
        await using var connection = await Runtime.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        if (tenant is { } scope)
        {
            await using var set = new NpgsqlCommand("SELECT set_config('support.tenant_id', @scope, true)", connection, transaction);
            set.Parameters.AddWithValue("scope", scope.ToString());
            await set.ExecuteNonQueryAsync();
        }
        var rows = new List<IReadOnlyDictionary<string, object?>>();
        await using (var command = Command(connection, sql, parameters))
        {
            command.Transaction = transaction;
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                var row = new Dictionary<string, object?>(StringComparer.Ordinal);
                for (var i = 0; i < reader.FieldCount; i++)
                    row[reader.GetName(i)] = reader.IsDBNull(i) ? null : reader.GetValue(i);
                rows.Add(row);
            }
        }
        await transaction.CommitAsync();
        return rows;
    }

    private static Guid? TenantOf((string Name, object? Value)[] parameters) =>
        parameters.Where(p => p.Name == "t").Select(p => p.Value).OfType<Guid>().Cast<Guid?>().FirstOrDefault();

    /// <summary>
    /// The refusal a call raises: a support refusal is SQLSTATE SU + the HTTP status, its message the code token. Fails
    /// the test when the call succeeds.
    /// </summary>
    public static async Task<PostgresException> RefusedAsync(Func<Task> call)
    {
        try
        {
            await call();
        }
        catch (PostgresException ex)
        {
            return ex;
        }
        Assert.Fail("Expected the call to be refused, but it succeeded.");
        return null!;
    }

    // ---- Shared arrangements ----

    /// <summary>
    /// A community tenant arranged directly (no function creates tenants here): its own key, guild and issuer.
    /// </summary>
    public async Task<(Guid Id, string Key, string Issuer)> NewTenantAsync(string state = "active", bool withIssuer = true,
        long ceilingBytes = 50L * 1024 * 1024)
    {
        var n = Unique();
        var key = $"t{n}";
        var issuer = $"https://issuer-{n}.test";
        var id = await ScalarAsync<Guid>(
            """
            INSERT INTO support.support_tenants
                (key, kind, guild_id, state, discoverable, identity_issuer, capability_source, attachment_ceiling_bytes, activated_at)
            VALUES (@key, 'community', @guild, @state, FALSE, @issuer, 'members', @ceiling,
                    CASE WHEN @state = 'provisioning' THEN NULL ELSE NOW() END)
            RETURNING id
            """,
            ("key", key), ("guild", 800_000_000_000_000_000 + n), ("state", state),
            ("issuer", withIssuer ? issuer : DBNull.Value), ("ceiling", ceilingBytes));
        return (id, key, issuer);
    }

    public async Task<Guid> IdentityAsync(Guid tenantId, string issuer, string? subject = null, string? displayName = null) =>
        await RuntimeScalarAsync<Guid>(
            "SELECT support.fn_support_ensure_identity(@t, @iss, @sub, @name)",
            ("t", tenantId), ("iss", issuer), ("sub", subject ?? $"sub-{Unique()}"), ("name", displayName));

    public async Task<(Guid Id, long Number)> TicketAsync(Guid tenantId, Guid requester, string origin = "web",
        string createdVia = "web", string? clientRequestId = null)
    {
        var row = await RuntimeRowAsync(
            """
            SELECT * FROM support.fn_support_create_ticket(
                p_tenant_id => @t, p_requester_identity_id => @r, p_subject => 'A ticket', p_origin => @o,
                p_created_via => @v, p_client_request_id => @c)
            """,
            ("t", tenantId), ("r", requester), ("o", origin), ("v", createdVia), ("c", clientRequestId));
        return ((Guid)row!["ticket_id"]!, (long)row["number"]!);
    }

    public async Task<IReadOnlyDictionary<string, object?>> MessageAsync(Guid tenantId, long number, Guid? author, string role,
        string visibility = "public", string content = "hello", string origin = "web", string? clientMessageId = null,
        bool setWaiting = false, string attachments = "[]", long? discordMessageId = null) =>
        (await RuntimeRowAsync(
            """
            SELECT * FROM support.fn_support_add_message(
                p_tenant_id => @t, p_number => @n, p_author_identity_id => @a, p_author_role => @role,
                p_visibility => @vis, p_content => @content, p_origin => @origin, p_client_message_id => @cm,
                p_set_waiting => @w, p_attachments => @att, p_discord_message_id => @dm)
            """,
            ("t", tenantId), ("n", number), ("a", author), ("role", role), ("vis", visibility), ("content", content),
            ("origin", origin), ("cm", clientMessageId), ("w", setWaiting), ("att", new Jsonb(attachments)),
            ("dm", discordMessageId)))!;

    public Task<string?> StatusAsync(Guid tenantId, long number) =>
        ScalarAsync<string>("SELECT status FROM support.support_tickets WHERE tenant_id = @t AND number = @n",
            ("t", tenantId), ("n", number));

    // ---- plumbing ----

    private static async Task ExecuteOnAsync(NpgsqlDataSource source, string sql, (string Name, object? Value)[] parameters)
    {
        await using var connection = await source.OpenConnectionAsync();
        await using var command = Command(connection, sql, parameters);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task<T?> ScalarOnAsync<T>(NpgsqlDataSource source, string sql, (string Name, object? Value)[] parameters)
    {
        await using var connection = await source.OpenConnectionAsync();
        await using var command = Command(connection, sql, parameters);
        var result = await command.ExecuteScalarAsync();
        return result is null or DBNull ? default : (T)result;
    }

    private static NpgsqlCommand Command(NpgsqlConnection connection, string sql, (string Name, object? Value)[] parameters)
    {
        var command = new NpgsqlCommand(sql, connection);
        foreach (var (name, value) in parameters)
        {
            command.Parameters.Add(value switch
            {
                Jsonb j => new NpgsqlParameter(name, NpgsqlDbType.Jsonb) { Value = j.Json },
                null => new NpgsqlParameter(name, DBNull.Value),
                _ => new NpgsqlParameter(name, value),
            });
        }
        return command;
    }
}
