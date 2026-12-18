using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using AgentSupport.Core.Tests.Database;
using AgentSupport.Api.Routes;
using AgentSupport.Api.Tests.Support;
using AgentSupport.Api.Workers;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentSupport.Api.Tests;

/// <summary>
/// The staff door: View reads, Act writes, the adapter asked fresh on every write and at most 30 s
/// stale on a read, the adapter's outage failing staff closed and requesters not at all, the status
/// machine at the API, and the staff stream re-authorized in its loop and closed at the token's end.
/// </summary>
[Collection(ActiveSupportDatabase.Name)]
[Trait("Category", "RequiresPostgres")]
public sealed class StaffTests(SupportDatabaseFixture database) : IAsyncLifetime
{
    private const string Me = "/api/helpdesk/tenants/main/me";
    private const string Staff = "/api/helpdesk/tenants/main/staff";
    private readonly SupportApiFactory _api = new(database)
    {
        StreamTimings = new StaffStreamTimings(TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(100)),
    };
    private readonly string _requester = $"r{SupportDatabaseFixture.Unique()}";
    private readonly string _viewer = $"v{SupportDatabaseFixture.Unique()}";
    private readonly string _actor = $"a{SupportDatabaseFixture.Unique()}";

    public async ValueTask InitializeAsync()
    {
        await _api.ActivateAsync();
        _api.Adapter.Staff(_viewer, "Viewer Vi", "ticket.view");
        _api.Adapter.Staff(_actor, "Actor Al", "ticket.view", "ticket.act");
    }

    public ValueTask DisposeAsync() => _api.DisposeAsync();

    private async Task<long> TicketAsync()
    {
        using var requester = _api.As(_requester);
        var response = await requester.PostJsonAsync($"{Me}/tickets", new { subject = "Stuck", content = "Help", clientRequestId = Guid.NewGuid().ToString("N") });
        return (await response.JsonAsync()).GetProperty("number").GetInt64();
    }

    private static StringContent Json(object body) => new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");

    private async Task<string?> AssigneeAsync(long number) => (string?)(await database.RuntimeRowAsync(
        "SELECT assignee_identity_id::text AS a FROM support.vw_support_tickets WHERE tenant_id = @t AND number = @n",
        ("t", SupportDatabaseFixture.IntegratedTenantId), ("n", number)))!["a"];

    [Fact]
    public async Task A_ticket_is_given_to_someone_else_only_while_they_can_act_on_tickets()
    {
        var number = await TicketAsync();
        var other = $"o{SupportDatabaseFixture.Unique()}";
        _api.Adapter.Staff(other, "Other Ola", "ticket.view", "ticket.act");
        Task<Guid> PersonAsync(string sub) => database.IdentityAsync(SupportDatabaseFixture.IntegratedTenantId, SupportDatabaseFixture.IntegratedIssuer, sub);
        var (requesterId, viewerId, otherId) = (await PersonAsync(_requester), await PersonAsync(_viewer), await PersonAsync(other));
        var (foreignTenant, _, foreignIssuer) = await database.NewTenantAsync();
        var foreignId = await database.IdentityAsync(foreignTenant, foreignIssuer, other);   // a staffer's subject, another tenant's person
        using var actor = _api.As(_actor);
        Task<HttpResponseMessage> AssignAsync(Guid id) => actor.PostJsonAsync($"{Staff}/tickets/{number}/assign", new { assignee = id.ToString("D") });

        foreach (var notStaff in new[] { requesterId, viewerId, Guid.NewGuid() })
        {
            var refused = await AssignAsync(notStaff);
            Assert.Equal((HttpStatusCode.Conflict, "assignee_not_staff"), (refused.StatusCode, await refused.CodeAsync()));
        }
        Assert.False((await AssignAsync(foreignId)).IsSuccessStatusCode);
        Assert.Null(await AssigneeAsync(number));

        _api.Adapter.DownFor[other] = true;
        var unknown = await AssignAsync(otherId);
        Assert.Equal((HttpStatusCode.ServiceUnavailable, "capability_check_unavailable"), (unknown.StatusCode, await unknown.CodeAsync()));
        Assert.Null(await AssigneeAsync(number));
        _api.Adapter.DownFor.TryRemove(other, out _);

        Assert.Equal(HttpStatusCode.OK, (await AssignAsync(otherId)).StatusCode);
        Assert.Equal(otherId.ToString("D"), await AssigneeAsync(number));
    }

    [Fact]
    public async Task View_only_staff_read_and_every_write_is_403()
    {
        var number = await TicketAsync();
        using var viewer = _api.As(_viewer);

        Assert.Equal(HttpStatusCode.OK, (await viewer.GetAsync($"{Staff}/tickets/{number}")).StatusCode);
        var writes = new[]
        {
            await viewer.PatchAsync($"{Staff}/tickets/{number}", Json(new { status = "resolved" })),
            await viewer.PostJsonAsync($"{Staff}/tickets/{number}/assign", new { assignee = "me" }),
            await viewer.PostJsonAsync($"{Staff}/tickets/{number}/messages", new { content = "x", visibility = "public", staffMasked = false, clientMessageId = "v-1" }),
            await viewer.PostJsonAsync($"{Staff}/tickets/bulk", new { numbers = new[] { number }, action = "close" }),
            await viewer.PostJsonAsync($"{Staff}/categories", new { name = "Nope" }),
        };
        Assert.All(writes, w => Assert.Equal(HttpStatusCode.Forbidden, w.StatusCode));
        var summary = await (await viewer.GetAsync($"{Staff}/summary")).JsonAsync();
        Assert.Equal(["ticket.view"], summary.GetProperty("capabilities").EnumerateArray().Select(c => c.GetString()).ToArray());
    }

    [Fact]
    public async Task A_revoked_staffer_fails_the_next_write_at_once_and_reads_within_30_seconds()
    {
        var number = await TicketAsync();
        using var actor = _api.As(_actor);
        Assert.Equal(HttpStatusCode.OK, (await actor.GetAsync($"{Staff}/tickets/{number}")).StatusCode);

        _api.Adapter.Revoke(_actor);

        // A read may reuse the answer for up to 30 s...
        Assert.Equal(HttpStatusCode.OK, (await actor.GetAsync($"{Staff}/tickets/{number}")).StatusCode);
        // ...a write never does: the very next one is refused.
        var write = await actor.PostJsonAsync($"{Staff}/tickets/{number}/assign", new { assignee = "me" });
        Assert.Equal(HttpStatusCode.Forbidden, write.StatusCode);
        // And past the window the read is asked again.
        _api.Clock.Advance(TimeSpan.FromSeconds(31));
        using var later = _api.As(_actor);
        Assert.Equal(HttpStatusCode.Forbidden, (await later.GetAsync($"{Staff}/tickets/{number}")).StatusCode);
    }

    [Fact]
    public async Task The_adapter_down_fails_staff_closed_and_leaves_requesters_working()
    {
        await TicketAsync();
        using var actor = _api.As(_actor);
        using var requester = _api.As(_requester);
        _api.Adapter.Down = true;
        try
        {
            var staff = await actor.PostJsonAsync($"{Staff}/tickets/bulk", new { numbers = new[] { 1L }, action = "close" });
            var mine = await requester.GetAsync($"{Me}/tickets");

            Assert.Equal(HttpStatusCode.ServiceUnavailable, staff.StatusCode);
            Assert.Equal("capability_check_unavailable", await staff.CodeAsync());
            Assert.Equal(HttpStatusCode.OK, mine.StatusCode);
        }
        finally
        {
            _api.Adapter.Down = false;
        }
    }

    [Fact]
    public async Task The_status_machine_holds_at_the_api_and_a_staff_reply_moves_status_as_today()
    {
        using var actor = _api.As(_actor);

        var open = await TicketAsync();
        var refused = await actor.PatchAsync($"{Staff}/tickets/{open}", Json(new { status = "waiting" }));
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal("transition_not_allowed", await refused.CodeAsync());
        Assert.Equal("open", (await refused.JsonAsync()).GetProperty("currentStatus").GetString());

        await actor.PostJsonAsync($"{Staff}/tickets/{open}/messages", new { content = "On it", visibility = "internal", staffMasked = false, clientMessageId = "n-1" });
        Assert.Equal("open", await database.StatusAsync(SupportDatabaseFixture.IntegratedTenantId, open));
        await actor.PostJsonAsync($"{Staff}/tickets/{open}/messages", new { content = "Try again?", visibility = "public", staffMasked = false, clientMessageId = "r-1" });
        Assert.Equal("waiting", await database.StatusAsync(SupportDatabaseFixture.IntegratedTenantId, open));

        var other = await TicketAsync();
        await actor.PostJsonAsync($"{Staff}/tickets/{other}/messages", new { content = "Looking", visibility = "public", staffMasked = false, setWaiting = false, clientMessageId = "r-2" });
        Assert.Equal("in_progress", await database.StatusAsync(SupportDatabaseFixture.IntegratedTenantId, other));

        var closed = await actor.PostJsonAsync($"{Staff}/tickets/bulk", new { numbers = new[] { open, other, 999_999_999L }, action = "close" });
        var results = (await closed.JsonAsync()).GetProperty("results").EnumerateArray().ToArray();
        Assert.Equal([true, true, false], results.Select(r => r.GetProperty("ok").GetBoolean()).ToArray());
        var reopenWithoutNote = await actor.PostJsonAsync($"{Staff}/tickets/{open}/reopen", new { note = "" });
        Assert.Equal(HttpStatusCode.UnprocessableEntity, reopenWithoutNote.StatusCode);
        var reopened = await actor.PostJsonAsync($"{Staff}/tickets/{open}/reopen", new { note = "Customer wrote back by mail" });
        Assert.Equal("open", (await reopened.JsonAsync()).GetProperty("status").GetString());
    }

    [Fact]
    public async Task The_staff_stream_carries_ids_and_closes_when_the_capability_lapses()
    {
        using var actor = _api.As(_actor);
        using var request = new HttpRequestMessage(HttpMethod.Get, $"{Staff}/stream");
        using var response = await actor.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await using var stream = await response.Content.ReadAsStreamAsync();
        using var reader = new StreamReader(stream);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        Assert.Equal("event: ready", await NextEventAsync(reader, timeout.Token));
        _api.Services.GetRequiredService<SupportEventHub>().Publish(new SupportEventSignal(SupportDatabaseFixture.IntegratedTenantId, 42, "message_created", "staff", "open"));
        Assert.Equal("event: ticket", await NextEventAsync(reader, timeout.Token));

        _api.Adapter.Revoke(_actor);
        // The stream re-asks on the host's clock: past one re-check interval, the lapsed capability closes it.
        _api.Clock.Advance(TimeSpan.FromSeconds(1));
        var end = await NextEventAsync(reader, timeout.Token, withData: true);
        Assert.Contains("capability_lapsed", end);
    }

    [Fact]
    public async Task A_ticket_frame_is_named_by_its_event_line_and_its_data_carries_no_type()
    {
        // The console's SSE parser names a frame by its `event:` line only when the data has no `type`
        // (shared/src/api/sseHelpers.ts): a `type` in this data would win and the console would stop seeing tickets.
        using var actor = _api.As(_actor);
        using var response = await actor.SendAsync(new HttpRequestMessage(HttpMethod.Get, $"{Staff}/stream"), HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        await using var stream = await response.Content.ReadAsStreamAsync();
        using var reader = new StreamReader(stream);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        Assert.Equal("event: ready", await NextEventAsync(reader, timeout.Token));
        _api.Services.GetRequiredService<SupportEventHub>().Publish(new SupportEventSignal(SupportDatabaseFixture.IntegratedTenantId, 4242, "message_created", "staff", "open"));
        var frame = await NextEventAsync(reader, timeout.Token, withData: true);

        Assert.StartsWith("event: ticket data: ", frame, StringComparison.Ordinal);
        using var data = JsonDocument.Parse(frame["event: ticket data: ".Length..]);
        Assert.False(data.RootElement.TryGetProperty("type", out _));
        Assert.Equal(4242, data.RootElement.GetProperty("number").GetInt64());
    }

    [Fact]
    public async Task The_staff_stream_closes_at_the_tokens_expiry()
    {
        var now = _api.Clock.GetUtcNow();
        using var actor = _api.As(null);
        actor.DefaultRequestHeaders.Authorization = new("Bearer",
            _api.Tokens.Mint(now, _actor, (_, p) => p["exp"] = now.ToUnixTimeSeconds() + 2));
        using var response = await actor.SendAsync(new HttpRequestMessage(HttpMethod.Get, $"{Staff}/stream"), HttpCompletionOption.ResponseHeadersRead);
        await using var stream = await response.Content.ReadAsStreamAsync();
        using var reader = new StreamReader(stream);
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        Assert.Equal("event: ready", await NextEventAsync(reader, timeout.Token));
        _api.Clock.Advance(TimeSpan.FromSeconds(3));
        Assert.Contains("token_expired", await NextEventAsync(reader, timeout.Token, withData: true));
    }

    /// <summary>The next <c>event:</c> line (keep-alives skipped); with <paramref name="withData"/>, the event and its data.</summary>
    private static async Task<string> NextEventAsync(StreamReader reader, CancellationToken ct, bool withData = false)
    {
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (!line.StartsWith("event: ", StringComparison.Ordinal)) continue;
            if (!withData) return line;
            return line + " " + await reader.ReadLineAsync(ct);
        }
        throw new InvalidOperationException("The stream ended without another event.");
    }
}
