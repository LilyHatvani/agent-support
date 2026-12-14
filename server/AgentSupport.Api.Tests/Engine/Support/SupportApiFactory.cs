using System.Diagnostics;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using AgentSupport.Core.Logging;
using AgentSupport.Client;
using AgentSupport.Core.Authorization;
using AgentSupport.Core.Tests.Database;
using AgentSupport.Api.Adapter;
using AgentSupport.Api.Auth;
using AgentSupport.Api.Hosting;
using AgentSupport.Api.Routes;
using AgentSupport.Api.Storage;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Xunit;
using ILoggerFactory = AgentSupport.Core.Logging.ILoggerFactory;

namespace AgentSupport.Api.Tests.Support;

/// <summary>
/// The real host (Program.cs), Production, over a scratch community database (the support schema replayed by
/// <see cref="SupportDatabaseFixture"/>; every session as <c>support_runtime</c>, the rights the deployed login holds),
/// with only its edges replaced: the platform's JWKS, the adapter, the bucket, the clock and the log. The hosted
/// workers and listener don't run: a test runs a worker's pass itself.
/// </summary>
public sealed class SupportApiFactory(SupportDatabaseFixture database) : WebApplicationFactory<Program>
{
    public const string PlatformSecret = "platform-secret-0123456789abcdef0123456789";
    public const string BotSecret = "bot-secret-0123456789abcdef0123456789abcdef";
    public const string MigratorSecret = "migrator-secret-0123456789abcdef012345678";
    public const ulong BotApplication = 990_000_000_000_000_001;

    public SupportTokens Tokens { get; } = new();
    public JwksStub Jwks { get; } = new();
    public FakeAdapter Adapter { get; } = new();
    public InMemoryObjectStore Bucket { get; } = new();
    public ManualClock Clock { get; } = new(DateTimeOffset.UtcNow);
    public CapturingLoggerFactory Logs { get; } = new();
    public StaffStreamTimings StreamTimings { get; init; } = StaffStreamTimings.Default;

    /// <summary>
    /// How long, in real time, <see cref="ReadinessUntilAsync"/> keeps asking. Readiness probes on the deploy gate's
    /// timeouts (connect 2 s, command 2 s, a 3 s deadline), and those run in real time: on a loaded gate box, with other
    /// classes' scratch databases replaying the community schema beside it, one probe can miss them, which answers false.
    /// </summary>
    public static readonly TimeSpan ReadinessPatience = TimeSpan.FromSeconds(60);

    private static readonly TimeSpan ReadinessBackoff = TimeSpan.FromMilliseconds(250);

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        Jwks.Document = SupportTokens.Jwks(Tokens);
        builder.UseEnvironment(Environments.Production);
        builder.UseSetting(SupportDatabaseConnection.UrlVariable, DatabaseUrl.For(database.DatabaseConnectionString));
        // The fixture migrated the schema already; the boot migration has its own test.
        builder.UseSetting("SUPPORT_MIGRATE_AT_BOOT", "false");
        builder.UseSetting(SupportIdentity.IssuerVariable, SupportDatabaseFixture.IntegratedIssuer);
        builder.UseSetting(SupportIdentity.TenantKeyVariable, SupportDatabaseFixture.IntegratedTenantKey);
        builder.UseSetting(SupportTokenSettings.JwksUrlVariable, "https://account.test/api/account/support-token/jwks");
        builder.UseSetting(SupportServiceCallers.PlatformSecretVariable, PlatformSecret);
        builder.UseSetting(SupportServiceCallers.BotSecretVariable, BotSecret);
        builder.UseSetting(SupportServiceCallers.ImporterSecretVariable, MigratorSecret);
        builder.UseSetting(BotApplicationSetting.Variable, BotApplication.ToString(System.Globalization.CultureInfo.InvariantCulture));

        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IHostedService>();
            // The API's pool as support_runtime (the fixture's runtime source), never the server login.
            services.AddSingleton(database.Runtime);
            services.AddSingleton<TimeProvider>(Clock);
            services.AddSingleton<ILoggerFactory>(Logs);
            services.AddSingleton(StreamTimings);
            services.AddSingleton<ITenantAdapter>(Adapter);
            services.AddSingleton<ICapabilitySource>(Adapter);
            services.AddSingleton<ISupportObjectStore>(Bucket);
            services.AddHttpClient(SupportJwks.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => Jwks);
        });
    }

    /// <summary>A browser client carrying a fresh token for <paramref name="sub"/> (null: no bearer).</summary>
    public HttpClient As(string? sub)
    {
        var client = CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        if (sub is not null)
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", Tokens.Mint(Clock.GetUtcNow(), sub));
        return client;
    }

    /// <summary>A service client for <paramref name="callerId"/> with <paramref name="secret"/>.</summary>
    public HttpClient Service(string callerId, string secret)
    {
        var client = CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });
        client.DefaultRequestHeaders.Add(SupportServiceCallers.CallerHeader, callerId);
        client.DefaultRequestHeaders.Add(SupportServiceCallers.SecretHeader, secret);
        return client;
    }

    /// <summary>
    /// The integrated tenant made active, as the cutover does: readiness writes its issuer, then the migrator's
    /// <c>activate</c> with its freeze attestation. Idempotent across the tests sharing one database.
    /// </summary>
    public async Task ActivateAsync()
    {
        await ReadyAsync();
        var state = await database.ScalarAsync<string>("SELECT state FROM support.support_tenants WHERE key = 'main'");
        if (state == "active") return;
        using var migrator = Service(SupportServiceCallers.Importer, MigratorSecret);
        var response = await migrator.PostAsJsonAsync("/api/internal/helpdesk/tenants/main/activate",
            new AgentSupport.Client.Wire.ActivationRequest(AgentSupport.Client.Wire.ActivationRequest.FrozenStore, 0), SupportJson.Options);
        Assert.Equal(System.Net.HttpStatusCode.OK, response.StatusCode);
    }

    /// <summary>Readiness has said ready (it has written the integrated tenant's issuer). See <see cref="ReadinessUntilAsync"/>.</summary>
    public async Task ReadyAsync() => await ReadinessUntilAsync(ready => ready, "said ready");

    /// <summary>
    /// Asks readiness until <paramref name="settled"/> holds for its answer, and returns that answer. A probe that missed
    /// its deadline under load answers false like a real refusal, and a test's setup is not about that miss. Between tries
    /// the clock moves past <see cref="SupportReadiness.ReuseFor"/>, so the next call checks again instead of reusing the
    /// false: time passing, as it would between the deploy gate's polls (the wall clock, JWKS and rate-limit timestamps
    /// move with it, all before the test's first request). Past <see cref="ReadinessPatience"/> it fails with what
    /// readiness logged, the failure's cause included, which the gate would otherwise show only as "Expected: True".
    /// </summary>
    public async Task<bool> ReadinessUntilAsync(Func<bool, bool> settled, string what)
    {
        var readiness = Services.GetRequiredService<SupportReadiness>();
        var started = Stopwatch.GetTimestamp();
        for (var tries = 1; ; tries++)
        {
            var ready = await readiness.IsReadyAsync();
            if (settled(ready)) return ready;
            if (Stopwatch.GetElapsedTime(started) >= ReadinessPatience)
                Assert.Fail($"Readiness never {what}: {tries} tries over {ReadinessPatience.TotalSeconds:0} s, the last answering {ready}. "
                    + $"It logged:\n{string.Join('\n', ReadinessLines())}");
            Clock.Advance(SupportReadiness.ReuseFor);
            await Task.Delay(ReadinessBackoff);
        }
    }

    /// <summary>What readiness and its probe logged (SupportReadiness, SupportReadinessProbe), oldest first.</summary>
    public IReadOnlyList<string> ReadinessLines() =>
        Logs.Lines.Where(line => line.Contains(" " + nameof(SupportReadiness), StringComparison.Ordinal)).ToList();

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing) Tokens.Dispose();
    }
}

/// <summary>One scratch community database shared by the test classes of the active-tenant collection.</summary>
[CollectionDefinition(Name)]
public sealed class ActiveSupportDatabase : ICollectionFixture<SupportDatabaseFixture>
{
    public const string Name = "The service over an active tenant";
}

public static class JsonPosting
{
    public static Task<HttpResponseMessage> PostJsonAsync<T>(this HttpClient client, string path, T body) => client.PostAsJsonAsync(path, body);
}
