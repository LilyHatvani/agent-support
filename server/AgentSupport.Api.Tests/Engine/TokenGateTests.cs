using System.Net;
using System.Net.Http.Headers;
using System.Text;
using AgentSupport.Core.Tests.Database;
using AgentSupport.Api.Tests.Support;
using Xunit;

namespace AgentSupport.Api.Tests;

/// <summary>
/// The <c>support</c> token at the browser door: only an ES256 <c>at+jwt</c> from the platform's
/// keys, for audience <c>support</c>, from the platform issuer, inside its lifetime, gets in; every other token gets the same
/// 401. A write needs a token minted in the last 60 s. The tenant comes from the issuer: another key is 404.
/// </summary>
[Collection(ActiveSupportDatabase.Name)]
[Trait("Category", "RequiresPostgres")]
public sealed class TokenGateTests(SupportDatabaseFixture database) : IAsyncLifetime
{
    private const string Unread = "/api/helpdesk/tenants/main/me/unread";
    private readonly SupportApiFactory _api = new(database);

    public async ValueTask InitializeAsync() => await _api.ActivateAsync();

    public ValueTask DisposeAsync() => _api.DisposeAsync();

    private async Task<HttpResponseMessage> GetWith(string? token)
    {
        using var client = _api.As(null);
        if (token is not null) client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return await client.GetAsync(Unread);
    }

    [Fact]
    public async Task A_valid_support_token_reads_its_own_state()
    {
        var response = await GetWith(_api.Tokens.Mint(_api.Clock.GetUtcNow(), "7001"));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False((await response.JsonAsync()).GetProperty("hasUnread").GetBoolean());
    }

    [Fact]
    public async Task Every_other_token_is_the_same_401()
    {
        var now = _api.Clock.GetUtcNow();
        using var stranger = new SupportTokens("stranger-key");
        var tokens = new Dictionary<string, string?>
        {
            ["none"] = null,
            ["discord audience"] = _api.Tokens.Mint(now, "7001", (_, p) => p["aud"] = "discord"),
            ["another issuer"] = _api.Tokens.Mint(now, "7001", (_, p) => p["iss"] = "https://evil.test"),
            ["expired"] = _api.Tokens.Mint(now.AddMinutes(-10), "7001"),
            ["unknown key"] = stranger.Mint(now, "7001"),
            ["the platform HS256 access token"] = SupportTokens.SignHs256(new() { ["iss"] = SupportTokens.Issuer, ["aud"] = "support", ["sub"] = "7001" },
                Encoding.UTF8.GetBytes("a-shared-jwt-secret-of-thirty-two-bytes!!")),
            ["ID token type"] = _api.Tokens.Mint(now, "7001", (h, _) => h["typ"] = "JWT"),
            ["lifetime over 330 s"] = _api.Tokens.Mint(now, "7001", (_, p) => p["exp"] = now.ToUnixTimeSeconds() + 3600),
        };

        foreach (var (name, token) in tokens)
        {
            var response = await GetWith(token);
            Assert.True(response.StatusCode == HttpStatusCode.Unauthorized, $"{name}: {response.StatusCode}");
            Assert.Equal("unauthenticated", await response.CodeAsync());
        }
    }

    [Fact]
    public async Task A_write_with_a_token_older_than_60_seconds_is_refused_stale_while_a_read_passes()
    {
        var old = _api.Tokens.Mint(_api.Clock.GetUtcNow().AddSeconds(-90), "7002");
        using var client = _api.As(null);
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", old);

        var write = await client.PostJsonAsync("/api/helpdesk/tenants/main/me/tickets", new { subject = "Help", content = "x", clientRequestId = "stale-1" });
        var read = await client.GetAsync(Unread);

        Assert.Equal(HttpStatusCode.Unauthorized, write.StatusCode);
        Assert.Equal("token_stale", await write.CodeAsync());
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
    }

    [Fact]
    public async Task Another_tenant_key_is_the_uniform_not_found()
    {
        using var client = _api.As("7003");

        var other = await client.GetAsync("/api/helpdesk/tenants/acme/me/unread");
        var staffOther = await client.GetAsync("/api/helpdesk/tenants/acme/staff/summary");

        Assert.Equal(HttpStatusCode.NotFound, other.StatusCode);
        Assert.Equal("not_found", await other.CodeAsync());
        Assert.Equal(HttpStatusCode.NotFound, staffOther.StatusCode);
        // No adapter call for a key that isn't the caller's tenant.
        Assert.Equal(0, _api.Adapter.CapabilityCalls);
    }

    [Fact]
    public async Task A_client_supplied_tenant_or_staff_claim_is_refused_not_honoured()
    {
        using var client = _api.As("7004");

        var response = await client.PostJsonAsync("/api/helpdesk/tenants/main/me/tickets",
            new { subject = "Help", content = "x", clientRequestId = "claims-1", isStaff = true, tenantId = Guid.NewGuid() });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }
}
