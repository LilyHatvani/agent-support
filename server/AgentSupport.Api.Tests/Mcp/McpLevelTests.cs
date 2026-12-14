using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json.Nodes;
using AgentSupport.Api.Mcp;
using AgentSupport.Core.Agents;
using AgentSupport.Core.Persistence;
using AgentSupport.Core.Tests.Database;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Server;
using Xunit;
using static AgentSupport.Api.Tests.Mcp.McpKit;

namespace AgentSupport.Api.Tests.Mcp;

/// <summary>Each tool at each level, the person-only lines, and the level and connection read on every call.</summary>
public sealed partial class McpDoorTests
{
    private static readonly string[] Tools = typeof(DeskTools).GetMethods()
        .Select(m => m.GetCustomAttribute<McpServerToolAttribute>()?.Name).OfType<string>().Order(StringComparer.Ordinal).ToArray();

    [Fact]
    public async Task Every_tool_is_in_the_policy_table_none_is_a_person_only_line_and_a_reply_takes_no_files()
    {
        Assert.Equal(ToolPolicy.Needs.Keys.Order(StringComparer.Ordinal), Tools);
        foreach (var tool in Tools)
            Assert.DoesNotContain(ToolPolicy.PersonOnlyWords, w => tool.Contains(w, StringComparison.Ordinal));

        var agent = await ConnectAsync(_host, _owner, _key);
        Assert.Equal(Tools, (await ListToolsAsync(_host, agent.AccessToken)).Order(StringComparer.Ordinal));
        // An agent's reply carries text only: no file or note can ride on it.
        var listed = (await RpcResultAsync(await McpAsync(_host, agent.AccessToken, "tools/list")))["tools"]!.AsArray();
        string[] Props(string name) => [.. listed.Single(t => t!["name"]!.GetValue<string>() == name)!["inputSchema"]!["properties"]!.AsObject()
            .Select(p => p.Key).Order(StringComparer.Ordinal)];
        Assert.Equal(["content", "read_seq", "set_status", "ticket"], Props("send_reply"));
        Assert.Equal(["content", "read_seq", "ticket"], Props("draft_reply"));
    }

    [Fact]
    public async Task Each_change_applies_at_or_above_its_level_and_below_it_becomes_an_approval_request()
    {
        await SetHoldAsync(0);
        var propose = await ConnectAsync(_host, _owner, _key, "propose");
        var reply = await ConnectAsync(_host, _owner, _key, "reply");
        var full = await ConnectAsync(_host, _owner, _key, "full");
        await SetLevelAsync(reply.Id, "reply");
        await SetLevelAsync(full.Id, "full", confirmFull: true);
        var levels = new[] { ("propose", propose.AccessToken), ("reply", reply.AccessToken), ("full", full.AccessToken) };
        var staffId = (await CallAsync(_host, full.AccessToken, "get_desk"))["staff"]!.AsArray()[0]!["id"]!.GetValue<string>();
        var filed = await _member.PostAsJsonAsync($"/api/helpdesk/tenants/{_key}/me/requests",
            new { kind = "bug", title = "The button does nothing", summary = "Pressing it", clientRequestId = Guid.NewGuid().ToString("N") });
        Assert.True(filed.IsSuccessStatusCode, await filed.Content.ReadAsStringAsync());
        var request = (await Json(filed)).GetProperty("number").GetInt64();

        // Tickets come from several requesters: one person opening this many at once meets the per-person rate limit.
        HttpClient[] requesters = [_member, await _host.SignedInAsync(Snowflake(), "R1"), await _host.SignedInAsync(Snowflake(), "R2"),
            await _host.SignedInAsync(Snowflake(), "R3")];
        var turn = 0;
        HttpClient NextRequester() => requesters[turn++ % requesters.Length];

        async Task Expect(string tool, Func<long, long, object> args, Dictionary<string, bool> applies, bool closed = false, bool replied = false)
        {
            foreach (var (level, bearer) in levels)
            {
                var number = await OpenAsync($"{tool} at {level}", NextRequester());
                if (replied)
                    Assert.True((await CallAsync(_host, reply.AccessToken == bearer || full.AccessToken == bearer ? bearer : full.AccessToken, "send_reply",
                        new { ticket = number, content = "Here's how.", read_seq = await LastSeqAsync(bearer, number) }))["done"] is not null);
                if (closed)
                    Assert.True((await _owner.PatchAsJsonAsync($"/api/helpdesk/tenants/{_key}/staff/tickets/{number}", new { status = "closed" })).IsSuccessStatusCode);
                var (ok, body) = await TryCallAsync(_host, bearer, tool, args(number, await LastSeqAsync(bearer, number)));
                Assert.True(ok, $"{tool} at {level}: {body.ToJsonString()}");
                Assert.True(applies[level] ? body["done"]?.GetValue<bool>() == true : body["waiting_for_person"]?.GetValue<bool>() == true,
                    $"{tool} at {level} should {(applies[level] ? "apply" : "wait for a person")}: {body.ToJsonString()}");
            }
        }

        var all = new Dictionary<string, bool> { ["propose"] = true, ["reply"] = true, ["full"] = true };
        var none = new Dictionary<string, bool> { ["propose"] = false, ["reply"] = false, ["full"] = false };
        var replyUp = new Dictionary<string, bool> { ["propose"] = false, ["reply"] = true, ["full"] = true };
        var fullOnly = new Dictionary<string, bool> { ["propose"] = false, ["reply"] = false, ["full"] = true };
        await Expect("add_note", (n, q) => new { ticket = n, content = "Seen this before.", read_seq = q }, all);
        await Expect("draft_reply", (n, q) => new { ticket = n, content = "A draft.", read_seq = q }, none);
        await Expect("send_reply", (n, q) => new { ticket = n, content = "An answer.", read_seq = q }, replyUp);
        await Expect("update_ticket", (n, q) => new { ticket = n, read_seq = q, priority = "high" }, fullOnly);
        await Expect("update_ticket", (n, q) => new { ticket = n, read_seq = q, tags = new[] { "billing" } }, fullOnly);
        await Expect("update_ticket", (n, q) => new { ticket = n, read_seq = q, assignee = staffId }, fullOnly);
        await Expect("update_ticket", (n, q) => new { ticket = n, read_seq = q, status = "in_progress" }, fullOnly);
        // Waiting or resolved on a ticket it replied to is Reply's.
        await Expect("update_ticket", (n, q) => new { ticket = n, read_seq = q, status = "resolved" }, replyUp, replied: true);
        await Expect("close_ticket", (n, q) => new { ticket = n, read_seq = q }, fullOnly);
        await Expect("reopen_ticket", (n, q) => new { ticket = n, read_seq = q }, fullOnly, closed: true);
        await Expect("file_request", (n, _) => new { kind = "feedback", title = $"Noted from #{n}" }, all);
        await Expect("file_request", (n, _) => new { kind = "feedback", title = $"For #{n}'s requester", for_ticket = n }, replyUp);

        foreach (var (level, bearer) in levels)
        {
            var (ok, body) = await TryCallAsync(_host, bearer, "triage_request", new { request, priority = level == "full" ? "high" : "urgent" });
            Assert.True(ok, body.ToJsonString());
            Assert.Equal(level == "full", body["done"]?.GetValue<bool>() == true);
            (ok, body) = await TryCallAsync(_host, bearer, "ask_reporter", new { request, question = $"Which device? ({level})" });
            Assert.True(ok, body.ToJsonString());
            Assert.Equal(level != "propose", body["done"]?.GetValue<bool>() == true);
        }

        // Retracting a delivered reply is a person's click at every level, Full included.
        foreach (var (level, bearer) in levels)
        {
            var number = await OpenAsync("retract at " + level, NextRequester());
            var sent = await CallAsync(_host, full.AccessToken, "send_reply", new { ticket = number, content = "Delivered.", read_seq = await LastSeqAsync(full.AccessToken, number) });
            var seq = (await CallAsync(_host, full.AccessToken, "read_ticket", new { ticket = number }))["messages"]!.AsArray()
                .Single(m => m!["text"]!.GetValue<string>() == "Delivered.")!["seq"]!.GetValue<long>();
            var (ok, body) = await TryCallAsync(_host, full.AccessToken, "retract_reply", new { ticket = number, seq });
            Assert.True(ok && body["waiting_for_person"]?.GetValue<bool>() == true, body.ToJsonString());
            _ = sent;
        }

        // Every read answers at every level.
        foreach (var (_, bearer) in levels)
        {
            foreach (var tool in new[] { "get_desk", "list_tickets", "list_requests", "list_my_approvals" })
                Assert.True((await TryCallAsync(_host, bearer, tool)).Ok);
            Assert.True((await TryCallAsync(_host, bearer, "read_request", new { request })).Ok);
        }
    }

    [Fact]
    public async Task Full_needs_its_plain_words_confirmation_and_a_lowered_level_applies_to_the_very_next_call()
    {
        var number = await OpenAsync();
        var agent = await ConnectAsync(_host, _owner, _key);
        var refused = await _owner.PatchAsJsonAsync($"/api/communities/{_key}/agents/{agent.Id}", new { level = "full" });
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal("full_needs_confirmation", (await Json(refused)).GetProperty("code").GetString());
        await SetLevelAsync(agent.Id, "full", confirmFull: true);
        Assert.Equal("full", (await CallAsync(_host, agent.AccessToken, "get_desk"))["you"]!["level"]!.GetValue<string>());
        Assert.True((await CallAsync(_host, agent.AccessToken, "update_ticket", new { ticket = number, read_seq = await LastSeqAsync(agent.AccessToken, number), priority = "high" }))["done"] is not null);

        // Lowered mid-session: the same token, the next call, the new level.
        await SetLevelAsync(agent.Id, "propose");
        var next = await CallAsync(_host, agent.AccessToken, "update_ticket", new { ticket = number, read_seq = await LastSeqAsync(agent.AccessToken, number), priority = "low" });
        Assert.True(next["waiting_for_person"]!.GetValue<bool>());

        // No tool raises a level: the managers' route is the only way, and it needs a signed-in manager.
        var member = await _member.PatchAsJsonAsync($"/api/communities/{_key}/agents/{agent.Id}", new { level = "full", confirmFull = true });
        Assert.Equal(HttpStatusCode.NotFound, member.StatusCode);
        var bearerOnly = _host.Browser(csrf: true);
        bearerOnly.DefaultRequestHeaders.Authorization = new("Bearer", agent.AccessToken);
        Assert.Equal(HttpStatusCode.Unauthorized, (await bearerOnly.PatchAsJsonAsync($"/api/communities/{_key}/agents/{agent.Id}", new { level = "full", confirmFull = true })).StatusCode);
        Assert.Equal("propose", (await CallAsync(_host, agent.AccessToken, "get_desk"))["you"]!["level"]!.GetValue<string>());
    }

    [Fact]
    public async Task Revoking_fails_the_next_call_with_connection_revoked_and_every_human_workflow_keeps_working()
    {
        var number = await OpenAsync();
        var agent = await ConnectAsync(_host, _owner, _key);
        Assert.Contains("may read your ticket", await (await _member.GetAsync($"/c/{_key}/tickets/new")).Content.ReadAsStringAsync(), StringComparison.Ordinal);
        Assert.Equal(HttpStatusCode.NoContent, (await _owner.DeleteAsync($"/api/communities/{_key}/agents/{agent.Id}")).StatusCode);

        var refused = await McpAsync(_host, agent.AccessToken, "tools/call", new { name = "get_desk", arguments = new { } });
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        Assert.Contains("connection revoked", refused.Headers.WwwAuthenticate.ToString(), StringComparison.Ordinal);
        // Its refresh token can't bring it back.
        var refreshed = await _owner.PostAsync("/oauth/token", new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["grant_type"] = "refresh_token", ["refresh_token"] = agent.RefreshToken, ["client_id"] = ClaudeAi, ["resource"] = Resource,
        }));
        Assert.False(refreshed.IsSuccessStatusCode);

        // People carry on: staff reply and note, the requester replies and closes; the intake says nothing of an AI.
        Assert.True((await _owner.PostAsJsonAsync($"/api/helpdesk/tenants/{_key}/staff/tickets/{number}/messages",
            new { content = "A person here.", visibility = "public", clientMessageId = "h1" })).IsSuccessStatusCode);
        Assert.True((await _owner.PostAsJsonAsync($"/api/helpdesk/tenants/{_key}/staff/tickets/{number}/messages",
            new { content = "A note.", visibility = "internal", clientMessageId = "h2" })).IsSuccessStatusCode);
        Assert.True((await _member.PostAsJsonAsync($"/api/helpdesk/tenants/{_key}/me/tickets/{number}/messages",
            new { content = "Thanks.", clientMessageId = "m1" })).IsSuccessStatusCode);
        Assert.True((await _member.PostAsJsonAsync($"/api/helpdesk/tenants/{_key}/me/tickets/{number}/close", new { })).IsSuccessStatusCode);
        Assert.DoesNotContain("may read your ticket", await (await _member.GetAsync($"/c/{_key}/tickets/new")).Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_connection_of_one_community_reads_drafts_and_approves_nothing_in_another()
    {
        var (otherKey, otherCategory) = await CommunityAsync(_owner);
        var otherMember = await _host.SignedInAsync(Snowflake(), "Elsewhere");
        // Only the other community has tickets: this one's agent asks for #1 and finds nothing.
        var theirs = await OpenAsync("Their ticket", otherMember, otherKey, otherCategory);
        var agent = await ConnectAsync(_host, _owner, _key);
        foreach (var (tool, args) in new (string, object)[]
                 {
                     ("read_ticket", new { ticket = theirs }), ("add_note", new { ticket = theirs, content = "x", read_seq = 99 }),
                     ("send_reply", new { ticket = theirs, content = "x", read_seq = 99 }), ("draft_reply", new { ticket = theirs, content = "x", read_seq = 99 }),
                 })
        {
            var (ok, body) = await TryCallAsync(_host, agent.AccessToken, tool, args);
            Assert.False(ok);
            Assert.Equal("not_found", body["code"]!.GetValue<string>());
        }
        Assert.Empty((await CallAsync(_host, agent.AccessToken, "list_tickets"))["tickets"]!.AsArray());

        // Its approval request is this community's: the other community's staff find nothing under its number there.
        var mine = await OpenAsync();
        var asked = await CallAsync(_host, agent.AccessToken, "send_reply", new { ticket = mine, content = "Hi.", read_seq = await LastSeqAsync(agent.AccessToken, mine) });
        var request = asked["request"]!.GetValue<long>();
        var otherStaff = await _host.SignedInAsync(Snowflake(), "Other staff");
        var otherStaffId = (await Json(await otherStaff.GetAsync("/api/auth/me"))).GetProperty("accountId").GetString();
        Assert.Equal(HttpStatusCode.NoContent, (await _owner.PostAsJsonAsync($"/api/communities/{otherKey}/staff", new { accountId = otherStaffId, role = "staff" })).StatusCode);
        var crossed = await otherStaff.PostAsJsonAsync($"/api/helpdesk/tenants/{otherKey}/staff/agent/approvals/{request}/approve", new { seenSeq = 999 });
        Assert.Equal(HttpStatusCode.NotFound, crossed.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await otherStaff.PostAsJsonAsync($"/api/helpdesk/tenants/{_key}/staff/agent/approvals/{request}/approve", new { seenSeq = 999 })).StatusCode);
        Assert.Equal("waiting", (await CallAsync(_host, agent.AccessToken, "get_approval", new { request }))["state"]!.GetValue<string>());

        // A manager of the other community can't change or revoke this one's connection.
        var otherOwner = await _host.SignedInAsync(Snowflake(), "Other owner");
        var otherOwnerId = (await Json(await otherOwner.GetAsync("/api/auth/me"))).GetProperty("accountId").GetString();
        Assert.Equal(HttpStatusCode.NoContent, (await _owner.PostAsJsonAsync($"/api/communities/{otherKey}/staff", new { accountId = otherOwnerId, role = "owner" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await otherOwner.PatchAsJsonAsync($"/api/communities/{_key}/agents/{agent.Id}", new { level = "reply" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await otherOwner.PatchAsJsonAsync($"/api/communities/{otherKey}/agents/{agent.Id}", new { level = "reply" })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await otherOwner.DeleteAsync($"/api/communities/{otherKey}/agents/{agent.Id}")).StatusCode);
    }

    [Fact]
    public async Task Only_a_manager_mints_a_connection_and_a_forged_community_on_the_consent_form_is_refused()
    {
        // Signed out: the consent page sends the person to sign in and back.
        var pkce = Pkce.New();
        using (var anonymous = new HttpRequestMessage(HttpMethod.Get, AuthorizeUrl(pkce.Challenge, "s1")))
        {
            anonymous.Headers.Accept.ParseAdd("text/html");
            var r = await _host.Browser().SendAsync(anonymous);
            Assert.Equal(HttpStatusCode.Redirect, r.StatusCode);
            Assert.StartsWith("/sign-in?returnTo=", r.Headers.Location!.OriginalString, StringComparison.Ordinal);
        }
        // A member manages nothing: nothing to connect, and posting the owner's community is refused.
        var page = await ConsentPageAsync(_member, pkce, "s2");
        Assert.Contains("You don't manage a community", page, StringComparison.Ordinal);
        var forged = await PostConsentAsync(_member, page, new() { ["community"] = _key, ["label"] = "forged" });
        Assert.NotEqual(HttpStatusCode.Redirect, forged.StatusCode);
        var tenant = await TenantIdAsync(_host, _key);
        Assert.Empty(await _host.Services.GetRequiredService<SupportAgentStore>().ConnectionsAsync(tenant, includeRevoked: true, CancellationToken.None));
    }
}
