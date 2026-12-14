using System.Net;
using System.Net.Http.Json;
using AgentSupport.Core.Agents;
using Microsoft.Extensions.DependencyInjection;
using Xunit;
using static AgentSupport.Api.Tests.Mcp.McpKit;

namespace AgentSupport.Api.Tests.Mcp;

/// <summary>The adversary's checks (2026-12-14) kept as tests, and the guards for what it broke.</summary>
public sealed partial class McpDoorTests
{
    [Fact]
    public async Task An_agents_bearer_opens_none_of_the_peoples_routes()
    {
        var agent = await ConnectAsync(_host, _owner, _key);
        var number = await OpenAsync();
        var asked = await CallAsync(_host, agent.AccessToken, "send_reply", new { ticket = number, content = "x", read_seq = await LastSeqAsync(agent.AccessToken, number) });
        var request = asked["request"]!.GetValue<long>();
        var bearer = _host.Browser(csrf: true);
        bearer.DefaultRequestHeaders.Authorization = new("Bearer", agent.AccessToken);
        var r1 = await bearer.PostAsJsonAsync($"/api/helpdesk/tenants/{_key}/staff/agent/approvals/{request}/approve", new { seenSeq = 9999 });
        Assert.Equal(HttpStatusCode.Unauthorized, r1.StatusCode);
        var r2 = await bearer.PutAsJsonAsync($"/api/communities/{_key}/agent-settings", new { holdSeconds = 0 });
        Assert.Equal(HttpStatusCode.Unauthorized, r2.StatusCode);
        Assert.Equal("waiting", (await CallAsync(_host, agent.AccessToken, "get_approval", new { request }))["state"]!.GetValue<string>());
    }

    [Fact]
    public async Task Another_communitys_staff_category_reply_and_action_ids_are_not_found()
    {
        var (otherKey, otherCategory) = await CommunityAsync(_owner);
        var otherAgent = await ConnectAsync(_host, _owner, otherKey);
        await _owner.PatchAsJsonAsync($"/api/communities/{otherKey}/agents/{otherAgent.Id}", new { level = "full", confirmFull = true });
        var otherStaff = (await CallAsync(_host, otherAgent.AccessToken, "get_desk"))["staff"]!.AsArray().Select(s => s!["id"]!.GetValue<string>()).ToArray();
        var mineAgent = await ConnectAsync(_host, _owner, _key);
        await SetLevelAsync(mineAgent.Id, "full", confirmFull: true);
        var mineStaff = (await CallAsync(_host, mineAgent.AccessToken, "get_desk"))["staff"]!.AsArray().Select(s => s!["id"]!.GetValue<string>()).ToArray();
        var number = await OpenAsync();
        Assert.NotEmpty(otherStaff.Except(mineStaff));
        foreach (var id in otherStaff.Except(mineStaff))
        {
            var (ok, body) = await TryCallAsync(_host, mineAgent.AccessToken, "update_ticket", new { ticket = number, read_seq = await LastSeqAsync(mineAgent.AccessToken, number), assignee = id });
            Assert.False(ok, "cross-tenant assignee applied: " + body.ToJsonString());
        }
        var (okc, bodyc) = await TryCallAsync(_host, mineAgent.AccessToken, "update_ticket", new { ticket = number, read_seq = await LastSeqAsync(mineAgent.AccessToken, number), category = otherCategory });
        Assert.False(okc, "cross-tenant category applied: " + bodyc.ToJsonString());

        var held = await CallAsync(_host, mineAgent.AccessToken, "send_reply", new { ticket = number, content = "ADV7", read_seq = await LastSeqAsync(mineAgent.AccessToken, number) });
        var replyId = held["reply_id"]!.GetValue<string>();
        Assert.Equal(HttpStatusCode.NotFound, (await _owner.PostAsJsonAsync($"/api/helpdesk/tenants/{otherKey}/staff/agent/replies/{replyId}/stop", new { })).StatusCode);
        var tenant = await TenantIdAsync(_host, _key);
        var action = (await _host.Services.GetRequiredService<SupportAgentStore>().ActionsAsync(tenant, number, 10, CancellationToken.None)).First();
        Assert.Equal(HttpStatusCode.NotFound, (await _owner.PostAsJsonAsync($"/api/helpdesk/tenants/{otherKey}/staff/agent/actions/{action.Id}/reverse", new { })).StatusCode);
    }

    [Fact]
    public async Task Approving_after_a_revoke_is_stale_and_applies_nothing()
    {
        var agent = await ConnectAsync(_host, _owner, _key);
        var number = await OpenAsync();
        var asked = await CallAsync(_host, agent.AccessToken, "update_ticket", new { ticket = number, read_seq = await LastSeqAsync(agent.AccessToken, number), priority = "urgent" });
        var request = asked["request"]!.GetValue<long>();
        Assert.Equal(HttpStatusCode.NoContent, (await _owner.DeleteAsync($"/api/communities/{_key}/agents/{agent.Id}")).StatusCode);
        var decided = await Json(await ApproveAsync(request, 9999));
        Assert.Equal("stale", decided.GetProperty("state").GetString());
        Assert.Equal("connection_revoked", decided.GetProperty("outcome").GetString());
        Assert.Equal("normal", (await Json(await _owner.GetAsync($"/api/helpdesk/tenants/{_key}/staff/tickets/{number}"))).GetProperty("priority").GetString());
    }

    [Fact]
    public async Task With_notes_off_no_request_staff_note_reaches_any_request_tool()
    {
        var filed = await _member.PostAsJsonAsync($"/api/helpdesk/tenants/{_key}/me/requests",
            new { kind = "bug", title = "ADV12 bug", clientRequestId = Guid.NewGuid().ToString("N") });
        var request = (await Json(filed)).GetProperty("number").GetInt64();
        var s1 = await _owner.PatchAsJsonAsync($"/api/helpdesk/tenants/{_key}/staff/requests/{request}", new { priority = "high", staffNote = "STAFFSECRET-1" });
        Assert.True(s1.IsSuccessStatusCode, await s1.Content.ReadAsStringAsync());
        var s2 = await _owner.PostAsJsonAsync($"/api/helpdesk/tenants/{_key}/staff/requests/{request}/status", new { status = "accepted", note = "public note", staffNote = "STAFFSECRET-2" });
        Assert.True(s2.IsSuccessStatusCode, await s2.Content.ReadAsStringAsync());
        var agent = await ConnectAsync(_host, _owner, _key);
        Assert.Contains("STAFFSECRET", (await CallAsync(_host, agent.AccessToken, "read_request", new { request })).ToJsonString(), StringComparison.Ordinal);
        await SetLevelAsync(agent.Id, "reply");
        var asked = await CallAsync(_host, agent.AccessToken, "triage_request", new { request, priority = "low" });
        var n = asked["request"]!.GetValue<long>();
        foreach (var (tool, args) in new (string, object?)[] { ("read_request", new { request }), ("list_requests", null), ("list_my_approvals", null), ("get_approval", new { request = n }), ("get_desk", null) })
            Assert.DoesNotContain("STAFFSECRET", (await CallAsync(_host, agent.AccessToken, tool, args)).ToJsonString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_reply_a_person_approves_after_a_Talk_to_a_person_goes_out_and_one_pressed_after_the_approval_stops_it()
    {
        var agent = await ConnectAsync(_host, _owner, _key);
        await SetLevelAsync(agent.Id, "reply");
        var number = await OpenAsync();
        Assert.True((await _member.PostAsJsonAsync($"/api/helpdesk/tenants/{_key}/me/tickets/{number}/person", new { })).IsSuccessStatusCode);
        var asked = await CallAsync(_host, agent.AccessToken, "send_reply", new { ticket = number, content = "Approved answer.", read_seq = await LastSeqAsync(agent.AccessToken, number) });
        Assert.True((await ApproveAsync(asked["request"]!.GetValue<long>(), 9999)).IsSuccessStatusCode);
        var held = (await _host.Services.GetRequiredService<SupportAgentStore>().RepliesAsync(await TenantIdAsync(_host, _key), number, "held", 5, CancellationToken.None)).Single();
        await ForceDueAndReleaseAsync(held.Id.ToString("D"));
        Assert.Contains(await RequesterMessagesAsync(number), m => m.GetProperty("content").GetString() == "Approved answer.");

        // Asked for a person after a person approved: the approved reply stops at the hold's end.
        var other = await OpenAsync("Another.");
        var drafted = await CallAsync(_host, agent.AccessToken, "draft_reply", new { ticket = other, content = "Drafted.", read_seq = await LastSeqAsync(agent.AccessToken, other) });
        Assert.True((await ApproveAsync(drafted["request"]!.GetValue<long>(), 9999)).IsSuccessStatusCode);
        Assert.True((await _member.PostAsJsonAsync($"/api/helpdesk/tenants/{_key}/me/tickets/{other}/person", new { })).IsSuccessStatusCode);
        var held2 = (await _host.Services.GetRequiredService<SupportAgentStore>().RepliesAsync(await TenantIdAsync(_host, _key), other, "held", 5, CancellationToken.None)).Single();
        await ForceDueAndReleaseAsync(held2.Id.ToString("D"));
        Assert.Equal("failed:person_requested", await HeldStateAsync(held2.Id.ToString("D")));
    }

    [Fact]
    public async Task When_the_connector_no_longer_manages_the_community_its_calls_held_replies_and_waiting_requests_all_stop()
    {
        // A second manager connects the agent; the instance owner takes their role away.
        var manager = await _host.SignedInAsync(Snowflake(), "Manager");
        var managerId = (await Json(await manager.GetAsync("/api/auth/me"))).GetProperty("accountId").GetString();
        Assert.Equal(HttpStatusCode.NoContent, (await _owner.PostAsJsonAsync($"/api/communities/{_key}/staff", new { accountId = managerId, role = "owner" })).StatusCode);
        var agent = await ConnectAsync(_host, manager, _key);
        await _owner.PatchAsJsonAsync($"/api/communities/{_key}/agents/{agent.Id}", new { level = "reply" });
        var number = await OpenAsync();
        var held = (await CallAsync(_host, agent.AccessToken, "send_reply", new { ticket = number, content = "Held.", read_seq = await LastSeqAsync(agent.AccessToken, number) }))["reply_id"]!.GetValue<string>();
        var asked = (await CallAsync(_host, agent.AccessToken, "close_ticket", new { ticket = number, read_seq = await LastSeqAsync(agent.AccessToken, number) }))["request"]!.GetValue<long>();
        Assert.Equal(HttpStatusCode.NoContent, (await _owner.DeleteAsync($"/api/communities/{_key}/staff/{managerId}")).StatusCode);

        Assert.Equal(HttpStatusCode.Unauthorized, (await McpAsync(_host, agent.AccessToken, "tools/call", new { name = "get_desk", arguments = new { } })).StatusCode);
        await ForceDueAndReleaseAsync(held);
        Assert.Equal("failed:connector_left", await HeldStateAsync(held));
        var decided = await Json(await ApproveAsync(asked, 9999));
        Assert.Equal("connector_left", decided.GetProperty("outcome").GetString());
        Assert.Single(await RequesterMessagesAsync(number));
    }
}
