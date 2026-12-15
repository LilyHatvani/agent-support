using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentKit.ProviderSignIn;
using AgentSupport.Api.Adapter;
using AgentSupport.Api.Hosting;
using AgentSupport.Api.Routes;
using AgentSupport.Api.Standalone;
using AgentSupport.Api.Storage;
using AgentSupport.Api.Tests.Support;
using AgentSupport.Client;
using AgentSupport.Core.Authorization;
using AgentSupport.Core.Tests.Database;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Xunit;
using ILoggerFactory = AgentSupport.Core.Logging.ILoggerFactory;

namespace AgentSupport.Api.Tests.Standalone;

/// <summary>
/// The real host as a standalone instance over a scratch database: its own sign-in (Discord, through
/// AgentKit.ProviderSignIn, whose provider endpoints are configuration pointed at <see cref="FakeDiscord"/>), a setup token,
/// and the integrated tenant's trusted issuer configured beside it (so every test also proves the two never meet). Only
/// the edges are replaced: the provider, the adapter, the bucket and the log.
/// </summary>
public sealed class StandaloneHost(SupportDatabaseFixture database, bool withBucket = true) : WebApplicationFactory<Program>
{
    public const string PublicUrl = "https://desk.test";
    public const string ProviderBase = "https://discord.test";
    public const string Csrf = StandaloneSettings.CsrfHeader;
    public const ulong BotApplication = 990_000_000_000_000_002;

    /// <summary>The configured setup token; a test changes it to reopen setup.</summary>
    public string SetupToken { get; set; } = "setup-token-0123456789abcdef0123456789abcdef";

    public FakeDiscord Discord { get; } = new();
    public FakeAdapter Adapter { get; } = new();
    public InMemoryObjectStore Bucket { get; } = new();
    public CapturingLoggerFactory Logs { get; } = new();
    public SupportTokens Tokens { get; } = new();
    public JwksStub Jwks { get; } = new();

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        Jwks.Document = SupportTokens.Jwks(Tokens);
        builder.UseEnvironment(Environments.Production);
        builder.UseSetting(SupportDatabaseConnection.UrlVariable, DatabaseUrl.For(database.DatabaseConnectionString));
        builder.UseSetting("SUPPORT_MIGRATE_AT_BOOT", "false");
        builder.UseSetting(SupportIdentity.IssuerVariable, SupportDatabaseFixture.IntegratedIssuer);
        builder.UseSetting(SupportIdentity.TenantKeyVariable, SupportDatabaseFixture.IntegratedTenantKey);
        builder.UseSetting(AgentSupport.Api.Auth.SupportTokenSettings.JwksUrlVariable, "https://account.test/jwks");
        builder.UseSetting(BotApplicationSetting.Variable, BotApplication.ToString(System.Globalization.CultureInfo.InvariantCulture));
        builder.UseSetting("Support:PublicUrl", PublicUrl);
        // The bucket's address (the in-memory bucket stands in for it): the console's pages let the browser post there.
        builder.UseSetting(S3SupportObjectStore.EndpointVariable, "https://bucket.test");
        builder.UseSetting("Support:Auth:Discord:ClientId", "client-id");
        builder.UseSetting("Support:Auth:Discord:ClientSecret", "client-secret");
        builder.UseSetting("Support:Auth:Discord:AuthorizeEndpoint", ProviderBase + "/oauth2/authorize");
        builder.UseSetting("Support:Auth:Discord:TokenEndpoint", ProviderBase + "/api/oauth2/token");
        builder.UseSetting("Support:Auth:Discord:UserEndpoint", ProviderBase + "/api/users/@me");
        builder.ConfigureAppConfiguration(c => c.Add(new SetupTokenSource(this)));

        // The MCP door's OAuth tables, as the boot migration makes them (the scratch database is migrated by the fixture).
        McpSchema.EnsureOnce(database.DatabaseConnectionString);

        builder.ConfigureTestServices(services =>
        {
            // The workers run one pass when a test says so; the OAuth client seeder stays (it writes claude.ai's and
            // Claude Code's clients at start, as in production).
            var seeder = services.Where(d => d.ServiceType == typeof(IHostedService) && d.ImplementationType?.Name == "McpOAuthSeeder").ToList();
            services.RemoveAll<IHostedService>();
            foreach (var keep in seeder) services.Add(keep);
            services.AddSingleton(database.Runtime);
            services.AddSingleton<ILoggerFactory>(Logs);
            services.AddSingleton<ITenantAdapter>(Adapter);
            services.AddSingleton<ICapabilitySource>(Adapter);
            if (withBucket) services.AddSingleton<ISupportObjectStore>(Bucket);
            else services.AddSingleton<ISupportObjectStore>(new S3SupportObjectStore(new ConfigurationBuilder().Build()));
            services.AddHttpClient(ProviderSignInDefaults.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => Discord);
            services.AddHttpClient(AgentSupport.Api.Auth.SupportJwks.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => Jwks);
        });
    }

    /// <summary>A browser on https (so the Secure cookies are kept), keeping its cookies, not following redirects.</summary>
    public HttpClient Browser(bool csrf = true)
    {
        var client = CreateClient(new WebApplicationFactoryClientOptions
        {
            BaseAddress = new Uri("https://localhost"),
            AllowAutoRedirect = false,
            HandleCookies = true,
        });
        if (csrf) client.DefaultRequestHeaders.Add(Csrf, "1");
        return client;
    }

    /// <summary>
    /// Signs a browser in as the Discord user <paramref name="discordId"/>: begins at <paramref name="start"/> (a plain
    /// sign-in, or a setup's own URL), plays Discord's redirect back with the state, and returns the callback's answer.
    /// </summary>
    public async Task<HttpResponseMessage> CompleteAsync(HttpClient browser, Uri providerUrl, string discordId, string name)
    {
        var query = System.Web.HttpUtility.ParseQueryString(providerUrl.Query);
        Assert.StartsWith(ProviderBase + "/oauth2/authorize", providerUrl.GetLeftPart(UriPartial.Path), StringComparison.Ordinal);
        var code = Discord.Issue(discordId, name);
        return await browser.GetAsync($"/api/auth/discord/callback?code={Uri.EscapeDataString(code)}&state={Uri.EscapeDataString(query["state"]!)}");
    }

    /// <summary>A browser signed in as <paramref name="discordId"/>.</summary>
    public async Task<HttpClient> SignedInAsync(string discordId, string name)
    {
        var browser = Browser();
        var start = await browser.GetAsync("/api/auth/discord/start?returnTo=/console");
        Assert.Equal(HttpStatusCode.Redirect, start.StatusCode);
        var done = await CompleteAsync(browser, start.Headers.Location!, discordId, name);
        Assert.Equal(HttpStatusCode.Redirect, done.StatusCode);
        Assert.Equal("/console", done.Headers.Location!.OriginalString);
        return browser;
    }

    /// <summary>Runs setup with the current token as <paramref name="discordId"/>: the browser ends signed in as the owner.</summary>
    public async Task<(HttpClient Browser, HttpResponseMessage Callback)> SetupAsync(string discordId, string name, string? token = null)
    {
        var browser = Browser();
        var begun = await browser.PostAsJsonAsync("/api/auth/setup", new { token = token ?? SetupToken, provider = "discord" });
        Assert.Equal(HttpStatusCode.OK, begun.StatusCode);
        var url = new Uri((await begun.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("url").GetString()!);
        return (browser, await CompleteAsync(browser, url, discordId, name));
    }

    /// <summary>A setting read at each use, so a test changes the setup token on a running host.</summary>
    private sealed class SetupTokenSource(StandaloneHost host) : IConfigurationSource
    {
        public IConfigurationProvider Build(IConfigurationBuilder builder) => new Provider(host);

        private sealed class Provider(StandaloneHost host) : ConfigurationProvider
        {
            public override bool TryGet(string key, out string? value)
            {
                if (string.Equals(key, StandaloneSettings.SetupTokenKey, StringComparison.OrdinalIgnoreCase))
                {
                    value = host.SetupToken;
                    return true;
                }
                return base.TryGet(key, out value);
            }
        }
    }
}

/// <summary>
/// Discord's OAuth endpoints as a test double: the token endpoint exchanges a code this double issued for an access token,
/// and the user endpoint answers the user that code was issued for. A code is good once, as Discord's are.
/// </summary>
public sealed class FakeDiscord : HttpMessageHandler
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string Id, string Name)> _codes = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string Id, string Name)> _tokens = new();

    public string Issue(string discordId, string name)
    {
        var code = Guid.NewGuid().ToString("N");
        _codes[code] = (discordId, name);
        return code;
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var path = request.RequestUri!.AbsolutePath;
        if (path == "/api/oauth2/token" && request.Method == HttpMethod.Post)
        {
            var form = System.Web.HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync(cancellationToken));
            if (form["code"] is not { } code || !_codes.TryRemove(code, out var user)) return Json(HttpStatusCode.BadRequest, new { error = "invalid_grant" });
            var token = Guid.NewGuid().ToString("N");
            _tokens[token] = user;
            return Json(HttpStatusCode.OK, new { access_token = token, token_type = "Bearer", expires_in = 600, scope = "identify" });
        }
        if (path == "/api/users/@me" && request.Headers.Authorization?.Parameter is { } bearer && _tokens.TryGetValue(bearer, out var me))
            return Json(HttpStatusCode.OK, new { id = me.Id, username = me.Name, global_name = me.Name });
        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    private static HttpResponseMessage Json(HttpStatusCode status, object body) =>
        new(status) { Content = JsonContent.Create(body) };
}

/// <summary>The MCP door's OAuth schema in a scratch database, made once per database.</summary>
internal static class McpSchema
{
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> Done = new();

    public static void EnsureOnce(string ownerConnectionString)
    {
        if (Done.ContainsKey(ownerConnectionString)) return;
        AgentSupport.Api.Mcp.McpDoor.EnsureSchemaAsync(ownerConnectionString).GetAwaiter().GetResult();
        Done[ownerConnectionString] = true;
    }
}
