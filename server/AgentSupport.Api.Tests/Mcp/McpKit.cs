using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AgentSupport.Api.Mcp;
using AgentSupport.Api.Tests.Standalone;
using AgentSupport.Core.Tests.Database;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentSupport.Api.Tests.Mcp;

/// <summary>
/// The MCP door as a client drives it: claude.ai's OAuth flow (PKCE S256, the owner's consent in their signed-in
/// browser, the code exchanged for tokens), then JSON-RPC calls to /mcp with the bearer, stateless.
/// </summary>
internal static partial class McpKit
{
    public const string ClaudeAi = "claude-ai";
    public const string ClaudeAiCallback = "https://claude.ai/api/mcp/auth_callback";
    public static readonly string Resource = StandaloneHost.PublicUrl + "/mcp";

    public sealed record Connected(Guid Id, string AccessToken, string RefreshToken);

    public sealed record Pkce(string Verifier, string Challenge)
    {
        public static Pkce New()
        {
            var verifier = Base64Url(RandomNumberGenerator.GetBytes(32));
            return new Pkce(verifier, Base64Url(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))));
        }
    }

    public static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public static string Snowflake() =>
        (800_000_000_000_000_000 + SupportDatabaseFixture.Unique()).ToString(System.Globalization.CultureInfo.InvariantCulture);

    public static async Task<JsonElement> Json(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>();

    /// <summary>The whole flow as claude.ai runs it, a manager approving in <paramref name="owner"/>'s browser, for <paramref name="community"/>.</summary>
    public static async Task<Connected> ConnectAsync(StandaloneHost host, HttpClient owner, string community, string? label = null)
    {
        var pkce = Pkce.New();
        label ??= "test-" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(4));
        var page = await ConsentPageAsync(owner, pkce, "st-c");
        var allowed = await PostConsentAsync(owner, page, new() { ["community"] = community, ["label"] = label });
        Assert.True(allowed.StatusCode == HttpStatusCode.Redirect, $"{allowed.StatusCode} {await allowed.Content.ReadAsStringAsync()}");
        var location = allowed.Headers.Location!;
        Assert.StartsWith(ClaudeAiCallback, location.AbsoluteUri, StringComparison.Ordinal);
        var code = QueryHelpers.ParseQuery(location.Query)["code"].ToString();

        var r = await owner.PostAsync("/oauth/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "authorization_code", ["code"] = code, ["redirect_uri"] = ClaudeAiCallback,
            ["client_id"] = ClaudeAi, ["code_verifier"] = pkce.Verifier, ["resource"] = Resource,
        }));
        var tokens = JsonNode.Parse(await r.Content.ReadAsStringAsync())!.AsObject();
        Assert.True(r.IsSuccessStatusCode, tokens.ToJsonString());

        var connections = await host.Services.GetRequiredService<AgentSupport.Core.Agents.SupportAgentStore>()
            .ConnectionsAsync(await TenantIdAsync(host, community), includeRevoked: false, CancellationToken.None);
        var made = connections.Single(c => c.Label == label);
        return new Connected(made.Id, tokens["access_token"]!.GetValue<string>(), tokens["refresh_token"]!.GetValue<string>());
    }

    public static async Task<Guid> TenantIdAsync(StandaloneHost host, string key) =>
        (await host.Services.GetRequiredService<AgentSupport.Core.Persistence.ISupportTenantStore>().GetByKeyAsync(key))!.Id;

    public static async Task<string> ConsentPageAsync(HttpClient owner, Pkce pkce, string state)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, AuthorizeUrl(pkce.Challenge, state));
        request.Headers.Accept.ParseAdd("text/html");
        var page = await owner.SendAsync(request);
        var html = await page.Content.ReadAsStringAsync();
        Assert.True(page.StatusCode == HttpStatusCode.OK, $"{page.StatusCode} {page.Headers.Location} {html}");
        return html;
    }

    public static async Task<HttpResponseMessage> PostConsentAsync(HttpClient owner, string pageHtml, Dictionary<string, string> choices)
    {
        var hidden = HiddenInput().Matches(pageHtml).Select(m => new KeyValuePair<string, string>(
            WebUtility.HtmlDecode(m.Groups[1].Value), WebUtility.HtmlDecode(m.Groups[2].Value)));
        var fields = hidden.Where(kv => !choices.ContainsKey(kv.Key) && kv.Key != "consent")
            .Concat(choices).Append(new("consent", "allow")).ToList();
        return await owner.PostAsync("/oauth/authorize", new FormUrlEncodedContent(fields));
    }

    [GeneratedRegex("<input type=\"hidden\" name=\"([^\"]*)\" value=\"([^\"]*)\">")]
    private static partial Regex HiddenInput();

    public static string AuthorizeUrl(string challenge, string state) =>
        QueryHelpers.AddQueryString("/oauth/authorize", new Dictionary<string, string?>
        {
            ["response_type"] = "code", ["client_id"] = ClaudeAi, ["redirect_uri"] = ClaudeAiCallback, ["scope"] = McpDoor.Scope,
            ["state"] = state, ["code_challenge"] = challenge, ["code_challenge_method"] = "S256", ["resource"] = Resource,
        });

    /// <summary>One JSON-RPC request to /mcp with the bearer, as a client sends it (stateless: no session to open first).</summary>
    public static async Task<HttpResponseMessage> McpAsync(StandaloneHost host, string bearer, string method, object? @params = null)
    {
        var http = host.Browser(csrf: false);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/mcp")
        {
            Content = new StringContent(JsonSerializer.Serialize(new { jsonrpc = "2.0", id = 1, method, @params = @params ?? new { } }),
                Encoding.UTF8, "application/json"),
        };
        request.Headers.Authorization = new("Bearer", bearer);
        request.Headers.Accept.ParseAdd("application/json, text/event-stream");
        request.Headers.Add("MCP-Protocol-Version", "2025-06-18");
        return await http.SendAsync(request);
    }

    /// <summary>The JSON-RPC result, whether the server answered with JSON or with one SSE event.</summary>
    public static async Task<JsonObject> RpcResultAsync(HttpResponseMessage r)
    {
        var text = await r.Content.ReadAsStringAsync();
        Assert.True(r.IsSuccessStatusCode, $"{r.StatusCode} {text}");
        var json = text.TrimStart().StartsWith('{')
            ? text
            : string.Join("", text.Split('\n').Where(l => l.StartsWith("data:", StringComparison.Ordinal)).Select(l => l[5..].Trim()));
        var message = JsonNode.Parse(json)!.AsObject();
        Assert.True(message["error"] is null, message.ToJsonString());
        return message["result"]!.AsObject();
    }

    /// <summary>A tool call that must succeed.</summary>
    public static async Task<JsonObject> CallAsync(StandaloneHost host, string bearer, string tool, object? arguments = null)
    {
        var (ok, body) = await TryCallAsync(host, bearer, tool, arguments);
        Assert.True(ok, body.ToJsonString());
        return body;
    }

    /// <summary>A tool call: (succeeded, its JSON body: the result, or the refusal's code and message).</summary>
    public static async Task<(bool Ok, JsonObject Body)> TryCallAsync(StandaloneHost host, string bearer, string tool, object? arguments = null)
    {
        var result = await RpcResultAsync(await McpAsync(host, bearer, "tools/call", new { name = tool, arguments = arguments ?? new { } }));
        var text = result["content"]![0]!["text"]!.GetValue<string>();
        return (result["isError"]?.GetValue<bool>() != true, JsonNode.Parse(text)!.AsObject());
    }

    public static async Task<List<string>> ListToolsAsync(StandaloneHost host, string bearer) =>
        [.. (await RpcResultAsync(await McpAsync(host, bearer, "tools/list")))["tools"]!.AsArray().Select(t => t!["name"]!.GetValue<string>())];
}
