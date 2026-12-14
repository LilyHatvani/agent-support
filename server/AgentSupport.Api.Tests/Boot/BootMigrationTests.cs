using System.Net;
using System.Text.RegularExpressions;
using AgentSupport.Api.Hosting;
using AgentSupport.Api.Tests.Support;
using AgentSupport.Core;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace AgentSupport.Api.Tests.Boot;

/// <summary>
/// The image's own start: on a stock, empty database the host migrates the schema before it serves, a second start
/// applies nothing, and the result carries no host product's name anywhere a reader of the catalog or the public
/// surface would see it. Without a database the host still serves health, and the engine's routes say why they can't.
/// </summary>
public sealed class BootMigrationTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task On_an_empty_database_the_host_migrates_before_it_serves_and_a_second_start_applies_nothing()
    {
        await using var scratch = await ScratchDatabase.CreateAsync();
        await using (var first = Host(scratch.ConnectionString))
        {
            using var client = first.CreateClient();
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/healthz", Ct)).StatusCode);
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/health/ready", Ct)).StatusCode);
        }

        var applied = await scratch.ScalarListAsync("SELECT name FROM public.support_schema_migrations ORDER BY name");
        Assert.Equal(SupportSchema.Scripts.Select(s => s.Name), applied);
        Assert.Equal(0L, await scratch.ScalarAsync<long>("SELECT count(*) FROM support.support_tenants"));

        var again = await SupportSchema.MigrateAsync(scratch.ConnectionString, Ct);
        Assert.Empty(again.Applied);
        Assert.Equal(SupportSchema.Scripts.Count, again.AlreadyApplied);
    }

    [Fact]
    public async Task Without_a_database_health_serves_and_the_engine_answers_503_with_the_reason()
    {
        await using var host = new WebApplicationFactory<Program>();
        using var client = host.CreateClient();

        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/healthz", Ct)).StatusCode);
        var browser = await client.GetAsync("/api/helpdesk/tenants/main/me/tickets", Ct);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, browser.StatusCode);
        Assert.Contains("database_unavailable", await browser.Content.ReadAsStringAsync(Ct));
        var service = await client.GetAsync("/api/internal/helpdesk/tenants/main/summary", Ct);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, service.StatusCode);
    }

    [Fact]
    public async Task The_migrated_catalog_names_no_host_product()
    {
        await using var scratch = await ScratchDatabase.CreateAsync();
        await SupportSchema.MigrateAsync(scratch.ConnectionString, Ct);

        // Everything of the schema a reader sees: names, columns, function bodies, constraints, indexes, comments, rows.
        var texts = await scratch.ScalarListAsync(
            """
            SELECT c.relname || ' ' || coalesce(obj_description(c.oid, 'pg_class'), '') FROM pg_class c
              JOIN pg_namespace n ON n.oid = c.relnamespace WHERE n.nspname = 'support'
            UNION ALL SELECT a.attrelid::regclass::text || '.' || a.attname || ' ' || coalesce(col_description(a.attrelid, a.attnum), '')
              FROM pg_attribute a JOIN pg_class c ON c.oid = a.attrelid JOIN pg_namespace n ON n.oid = c.relnamespace
              WHERE n.nspname = 'support' AND a.attnum > 0 AND NOT a.attisdropped
            UNION ALL SELECT pg_get_functiondef(p.oid) || ' ' || coalesce(obj_description(p.oid, 'pg_proc'), '')
              FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace WHERE n.nspname = 'support' AND p.prokind = 'f'
            UNION ALL SELECT conname || ' ' || pg_get_constraintdef(oid) FROM pg_constraint
              WHERE connamespace = 'support'::regnamespace
            UNION ALL SELECT indexname || ' ' || indexdef FROM pg_indexes WHERE schemaname = 'support'
            UNION ALL SELECT pg_get_viewdef(c.oid) FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace
              WHERE n.nspname = 'support' AND c.relkind = 'v'
            UNION ALL SELECT t::text FROM support.support_tenants t
            """);

        Assert.NotEmpty(texts);
        Assert.DoesNotContain(texts, HostNames.Match);
    }

    [Fact]
    public async Task The_public_surface_names_no_host_product()
    {
        // Types and their public members, in the engine's assemblies and the host's.
        var assemblies = new[] { typeof(Program).Assembly, typeof(SupportSchema).Assembly, typeof(AgentSupport.Client.SupportIdentity).Assembly };
        var names = assemblies.SelectMany(a => a.GetExportedTypes())
            .SelectMany(t => new[] { t.FullName ?? t.Name }.Concat(t.GetMembers().Select(m => t.Name + "." + m.Name)))
            .ToList();
        Assert.NotEmpty(names);
        Assert.DoesNotContain(names, HostNames.Match);

        // Every mapped route pattern.
        await using var host = new WebApplicationFactory<Program>();
        _ = host.CreateClient();
        var routes = Routes.Patterns(host.Services);
        Assert.Contains(routes, r => r.StartsWith("/api/helpdesk/", StringComparison.Ordinal));
        Assert.DoesNotContain(routes, HostNames.Match);
        // Every column the migrations create is in the catalog test above (pg_attribute after migrating).
    }

    [Fact]
    public void The_name_check_catches_the_name_and_passes_ordinary_words()
    {
        // Spelled in pieces so this file doesn't carry the name it checks for.
        var shortName = "e" + "od";
        Assert.True(HostNames.Match("tenant_" + shortName + "_id"));
        Assert.True(HostNames.Match("I" + char.ToUpperInvariant(shortName[0]) + shortName[1..] + "Adapter"));
        Assert.True(HostNames.Match("Echo" + " of " + "Dreams"));
        Assert.False(HostNames.Match("geodesic periodic Theodore"));
    }

    private static WebApplicationFactory<Program> Host(string connectionString) =>
        new WebApplicationFactory<Program>().WithWebHostBuilder(b =>
            b.UseSetting(SupportDatabaseConnection.UrlVariable, DatabaseUrl.For(connectionString)));
}

/// <summary>Every mapped route pattern: the enumerator any test that walks the routes reuses.</summary>
internal static class Routes
{
    public static IReadOnlyList<string> Patterns(IServiceProvider services) =>
        services.GetServices<EndpointDataSource>().SelectMany(s => s.Endpoints).OfType<RouteEndpoint>()
            .Select(e => "/" + (e.RoutePattern.RawText ?? "").TrimStart('/')).Distinct().ToList();
}

/// <summary>
/// The host product's name, as CI's names job spells it (its NAMES_WORDS and NAMES_IDENTS, read from the workflow, so
/// the two checks can't drift apart and this file needn't spell the name itself).
/// </summary>
internal static class HostNames
{
    private static readonly Lazy<(Regex Words, Regex Idents)> Patterns = new(Load);

    public static bool Match(string text) => Patterns.Value.Words.IsMatch(text) || Patterns.Value.Idents.IsMatch(text);

    private static (Regex, Regex) Load()
    {
        var workflow = File.ReadAllText(Path.Combine(AboutTests.RepoRoot(), ".github", "workflows", "ci.yml"));
        string Read(string name) =>
            Regex.Match(workflow, $@"^\s*{name}:\s*'(.+)'\s*$", RegexOptions.Multiline) is { Success: true } m
                ? m.Groups[1].Value.Replace("[[:space:]", @"[\s", StringComparison.Ordinal)
                : throw new InvalidOperationException($"ci.yml has no {name}.");
        return (new Regex(Read("NAMES_WORDS"), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant),
                new Regex(Read("NAMES_IDENTS"), RegexOptions.CultureInvariant));
    }
}

/// <summary>An empty database of its own on the test server (SUPPORT_TEST_PG), dropped afterwards.</summary>
internal sealed class ScratchDatabase : IAsyncDisposable
{
    private readonly string _server;

    private ScratchDatabase(string server, string name)
    {
        _server = server;
        Name = name;
        ConnectionString = new NpgsqlConnectionStringBuilder(server) { Database = name }.ConnectionString;
    }

    public string Name { get; }

    public string ConnectionString { get; }

    public static async Task<ScratchDatabase> CreateAsync()
    {
        var server = Environment.GetEnvironmentVariable("SUPPORT_TEST_PG") is { Length: > 0 } configured
            ? configured
            : "Host=localhost;Port=5432;Username=postgres;Database=postgres";
        var name = $"support_boot_{Guid.NewGuid():N}";
        await using var connection = new NpgsqlConnection(server);
        await connection.OpenAsync();
        await using var create = new NpgsqlCommand($"CREATE DATABASE {name}", connection);
        await create.ExecuteNonQueryAsync();
        return new ScratchDatabase(server, name);
    }

    public async Task<T> ScalarAsync<T>(string sql)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        return (T)(await command.ExecuteScalarAsync())!;
    }

    public async Task<List<string>> ScalarListAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync();
        var list = new List<string>();
        while (await reader.ReadAsync()) list.Add(reader.GetString(0));
        return list;
    }

    public async ValueTask DisposeAsync()
    {
        NpgsqlConnection.ClearAllPools();
        await using var connection = new NpgsqlConnection(_server);
        await connection.OpenAsync();
        await using var drop = new NpgsqlCommand($"DROP DATABASE IF EXISTS {Name} WITH (FORCE)", connection);
        await drop.ExecuteNonQueryAsync();
    }
}
