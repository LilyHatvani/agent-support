using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentSupport.Api.Mcp;
using AgentSupport.Api.Tests.Standalone;
using AgentSupport.Core.Tests.Database;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static AgentSupport.Api.Tests.Mcp.McpKit;

namespace AgentSupport.Api.Tests.Mcp;

/// <summary>
/// The MCP door end to end (docs/ROADMAP.md AS5): a manager mints a connection on the consent page, the agent works at
/// the level the community set, a person approves what is above it, a reply waits out the hold with Stop, goes out with
/// its AI label, and a person retracts it.
/// </summary>
[Trait("Category", "RequiresPostgres")]
public sealed partial class McpDoorTests : IClassFixture<SupportDatabaseFixture>, IAsyncLifetime
{
    private readonly SupportDatabaseFixture _db;
    private readonly StandaloneHost _host;
    private HttpClient _owner = null!;
    private HttpClient _member = null!;
    private string _key = null!;
    private string _category = null!;

    public McpDoorTests(SupportDatabaseFixture db)
    {
        _db = db;
        _host = new StandaloneHost(db);
    }

    public async ValueTask InitializeAsync()
    {
        _host.SetupToken = "setup-" + Guid.NewGuid().ToString("N") + "-0123456789";
        (_owner, _) = await _host.SetupAsync(Snowflake(), "Owner");
        (_key, _category) = await CommunityAsync(_owner);
        _member = await _host.SignedInAsync(Snowflake(), "Member");
    }

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    private async Task<(string Key, string Category)> CommunityAsync(HttpClient owner)
    {
        var n = SupportDatabaseFixture.Unique();
        var made = await owner.PostAsJsonAsync("/api/instance/communities", new { key = $"c{n}", guildId = Snowflake(), name = $"Community {n}" });
        Assert.Equal(HttpStatusCode.Created, made.StatusCode);
        var key = (await Json(made)).GetProperty("key").GetString()!;
        var cat = await owner.PostAsJsonAsync($"/api/helpdesk/tenants/{key}/staff/categories", new { name = "Account help" });
        Assert.Equal(HttpStatusCode.Created, cat.StatusCode);
        return (key, (await Json(cat)).GetProperty("id").GetString()!);
    }

    private async Task<long> OpenAsync(string text = "I can't sign in.", HttpClient? requester = null, string? key = null, string? category = null)
    {
        var opened = await (requester ?? _member).PostAsJsonAsync($"/api/helpdesk/tenants/{key ?? _key}/me/tickets",
            new { categoryId = category ?? _category, subject = "Sign-in trouble", content = text, clientRequestId = Guid.NewGuid().ToString("N") });
        Assert.Equal(HttpStatusCode.Created, opened.StatusCode);
        return (await Json(opened)).GetProperty("number").GetInt64();
    }

    private async Task<JsonElement[]> RequesterMessagesAsync(long number, HttpClient? requester = null) =>
        [.. (await Json(await (requester ?? _member).GetAsync($"/api/helpdesk/tenants/{_key}/me/tickets/{number}/messages")))
            .GetProperty("messages").EnumerateArray()];

    private async Task SetLevelAsync(Guid connection, string level, bool confirmFull = false)
    {
        var r = await _owner.PatchAsJsonAsync($"/api/communities/{_key}/agents/{connection}", new { level, confirmFull });
        Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync());
    }

    private async Task SetHoldAsync(int seconds)
    {
        var r = await _owner.PutAsJsonAsync($"/api/communities/{_key}/agent-settings", new { holdSeconds = seconds });
        Assert.Equal(HttpStatusCode.NoContent, r.StatusCode);
    }

    private Task ReleasePassAsync() => _host.Services.GetRequiredService<AgentReplyWorker>().RunOnceAsync(CancellationToken.None);

    private async Task<long> LastSeqAsync(string bearer, long number) =>
        (await CallAsync(_host, bearer, "read_ticket", new { ticket = number }))["last_seq"]!.GetValue<long>();

    [Fact]
    public async Task A_manager_connects_an_agent_at_Propose_its_reply_waits_for_approval_then_the_hold_and_goes_out_labelled_AI_and_a_person_retracts_it()
    {
        var number = await OpenAsync();
        var agent = await ConnectAsync(_host, _owner, _key, label: "Claude on the desk");

        var desk = await CallAsync(_host, agent.AccessToken, "get_desk");
        Assert.Equal("propose", desk["you"]!["level"]!.GetValue<string>());
        Assert.Equal(60, desk["send_hold_seconds"]!.GetValue<int>());

        // At Propose a reply becomes an approval request, pinned to the ticket's last message.
        var seq = await LastSeqAsync(agent.AccessToken, number);
        var asked = await CallAsync(_host, agent.AccessToken, "send_reply", new { ticket = number, content = "Use the reset link on the sign-in page.", read_seq = seq });
        Assert.True(asked["waiting_for_person"]!.GetValue<bool>());
        var request = asked["request"]!.GetValue<long>();
        Assert.Contains("Reply", asked["why"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Equal(seq, asked["pinned_seq"]!.GetValue<long>());
        Assert.Single(await RequesterMessagesAsync(number));

        // A person approves: the reply waits out the community's hold before anything can see it.
        await SetHoldAsync(1);
        var approved = await _owner.PostAsJsonAsync($"/api/helpdesk/tenants/{_key}/staff/agent/approvals/{request}/approve", new { seenSeq = seq });
        Assert.True(approved.IsSuccessStatusCode, await approved.Content.ReadAsStringAsync());
        Assert.Equal("approved", (await Json(approved)).GetProperty("state").GetString());
        await ReleasePassAsync();
        Assert.Single(await RequesterMessagesAsync(number));

        await Task.Delay(TimeSpan.FromMilliseconds(1200));
        await ReleasePassAsync();
        var thread = await RequesterMessagesAsync(number);
        var reply = Assert.Single(thread, m => m.GetProperty("content").GetString() == "Use the reset link on the sign-in page.");
        Assert.True(reply.GetProperty("isAssistant").GetBoolean());
        Assert.Equal("claude.ai", reply.GetProperty("author").GetProperty("displayName").GetString());
        var messageId = reply.GetProperty("id").GetString();

        var status = await CallAsync(_host, agent.AccessToken, "get_approval", new { request });
        Assert.Equal("approved", status["state"]!.GetValue<string>());

        // Retract: the dialog's words first, then the tombstone for both sides.
        var unconfirmed = await _owner.PostAsJsonAsync($"/api/helpdesk/tenants/{_key}/staff/tickets/{number}/messages/{messageId}/retract", new { confirm = false });
        Assert.Equal(HttpStatusCode.Conflict, unconfirmed.StatusCode);
        Assert.Contains("may already have read it", (await Json(unconfirmed)).GetProperty("message").GetString(), StringComparison.Ordinal);
        var retracted = await _owner.PostAsJsonAsync($"/api/helpdesk/tenants/{_key}/staff/tickets/{number}/messages/{messageId}/retract", new { confirm = true });
        Assert.True(retracted.IsSuccessStatusCode, await retracted.Content.ReadAsStringAsync());
        var after = Assert.Single(await RequesterMessagesAsync(number), m => m.GetProperty("id").GetString() == messageId);
        Assert.Equal("A reply was retracted.", after.GetProperty("content").GetString());
        var staffView = (await Json(await _owner.GetAsync($"/api/helpdesk/tenants/{_key}/staff/tickets/{number}/messages"))).GetProperty("messages")
            .EnumerateArray().Single(m => m.GetProperty("id").GetString() == messageId);
        Assert.Equal("A reply was retracted.", staffView.GetProperty("content").GetString());
        var agentView = await CallAsync(_host, agent.AccessToken, "read_ticket", new { ticket = number });
        Assert.Contains(agentView["messages"]!.AsArray(), m => m!["text"]!.GetValue<string>() == "A reply was retracted.");
    }
}
