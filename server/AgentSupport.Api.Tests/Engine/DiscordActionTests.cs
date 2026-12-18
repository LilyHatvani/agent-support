using System.Net;
using System.Text.Json;
using AgentSupport.Client;
using AgentSupport.Client.Wire;
using AgentSupport.Core.Tests.Database;
using AgentSupport.Api.Tests.Support;
using Xunit;

namespace AgentSupport.Api.Tests;

/// <summary>
/// The bot's <c>/ticket</c> actions: whom a ticket may be given to is the staff console's own rule, and what the
/// ticket's requester is shown of it carries no priority and no assignee.
/// </summary>
[Collection(ActiveSupportDatabase.Name)]
[Trait("Category", "RequiresPostgres")]
public sealed class DiscordActionTests(SupportDatabaseFixture database) : IAsyncLifetime
{
    private const string Discord = "/api/internal/helpdesk/tenants/main/discord";
    private static readonly Guid Tenant = SupportDatabaseFixture.IntegratedTenantId;
    private readonly SupportApiFactory _api = new(database);
    private readonly string _requester = $"r{SupportDatabaseFixture.Unique()}";
    private readonly string _moderator = $"m{SupportDatabaseFixture.Unique()}";
    private readonly string _agent = $"s{SupportDatabaseFixture.Unique()}";
    private readonly DiscordActorFacts _staff = new((ulong)(930_000_000_000_000_000 + SupportDatabaseFixture.Unique()), true, []);

    public async ValueTask InitializeAsync()
    {
        await _api.ActivateAsync();
        _api.Adapter.Staff(_agent, "Agent Kim", "ticket.view", "ticket.act");
    }

    public ValueTask DisposeAsync() => _api.DisposeAsync();

    private HttpClient Bot() => _api.Service(SupportServiceCallers.Bot, SupportApiFactory.BotSecret);

    private async Task<long> TicketAsync()
    {
        var person = await database.IdentityAsync(Tenant, SupportDatabaseFixture.IntegratedIssuer, _requester);
        return (await database.TicketAsync(Tenant, person)).Number;
    }

    private async Task<HttpResponseMessage> ActAsync(long number, string actor, string action, DiscordActorFacts facts, string? assignee = null)
    {
        using var bot = Bot();
        return await bot.PostJsonAsync($"{Discord}/tickets/{number}/actions", new DiscordTicketActionRequest(actor, action, facts, AssigneeSub: assignee));
    }

    private async Task<string?> AssigneeAsync(long number) => (string?)(await database.RuntimeRowAsync(
        "SELECT assignee_identity_id::text AS a FROM support.vw_support_tickets WHERE tenant_id = @t AND number = @n", ("t", Tenant), ("n", number)))!["a"];

    [Fact]
    public async Task A_ticket_is_given_only_to_someone_who_can_act_on_tickets()
    {
        var number = await TicketAsync();
        var stranger = $"x{SupportDatabaseFixture.Unique()}";

        var toRequester = await ActAsync(number, _moderator, "assign", _staff, _requester);
        var toStranger = await ActAsync(number, _moderator, "assign", _staff, stranger);

        Assert.Equal((HttpStatusCode.Conflict, "assignee_not_staff"), (toRequester.StatusCode, await toRequester.CodeAsync()));
        Assert.Equal((HttpStatusCode.Conflict, "assignee_not_staff"), (toStranger.StatusCode, await toStranger.CodeAsync()));
        Assert.Null(await AssigneeAsync(number));
        Assert.Equal("open", await database.StatusAsync(Tenant, number));
        Assert.Equal(0L, await database.ScalarAsync<long>("SELECT count(*) FROM support.support_identities WHERE subject = @s", ("s", stranger)));

        Assert.Equal(HttpStatusCode.OK, (await ActAsync(number, _moderator, "assign", _staff, _agent)).StatusCode);
        Assert.NotNull(await AssigneeAsync(number));
    }

    [Fact]
    public async Task Each_assignment_asks_again_so_a_revoked_person_is_refused_the_next_time()
    {
        var number = await TicketAsync();
        Assert.Equal(HttpStatusCode.OK, (await ActAsync(number, _moderator, "assign", _staff, _agent)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await ActAsync(number, _moderator, "assign", _staff)).StatusCode);

        _api.Adapter.Revoke(_agent);
        var again = await ActAsync(number, _moderator, "assign", _staff, _agent);

        Assert.Equal((HttpStatusCode.Conflict, "assignee_not_staff"), (again.StatusCode, await again.CodeAsync()));
        Assert.Null(await AssigneeAsync(number));
    }

    [Fact]
    public async Task Only_the_actors_own_exact_subject_skips_the_question()
    {
        var number = await TicketAsync();

        // Not the actor: asked of the adapter, which knows no such person.
        foreach (var lookalike in new[] { _moderator.ToUpperInvariant(), _moderator + " " })
        {
            var answer = await ActAsync(number, _moderator, "assign", _staff, lookalike);
            Assert.Equal((HttpStatusCode.Conflict, "assignee_not_staff"), (answer.StatusCode, await answer.CodeAsync()));
            Assert.Equal(0L, await database.ScalarAsync<long>("SELECT count(*) FROM support.support_identities WHERE subject = @s", ("s", lookalike)));
        }
        Assert.Null(await AssigneeAsync(number));
    }

    [Fact]
    public async Task Discord_staff_still_take_a_ticket_themselves_and_give_one_back()
    {
        var number = await TicketAsync();

        // Discord staff by the server's own roles: no Tickets area on the site, as today.
        Assert.Equal(HttpStatusCode.OK, (await ActAsync(number, _moderator, "assign", _staff, _moderator)).StatusCode);
        Assert.NotNull(await AssigneeAsync(number));
        Assert.Equal(HttpStatusCode.OK, (await ActAsync(number, _moderator, "assign", _staff)).StatusCode);
        Assert.Null(await AssigneeAsync(number));
    }

    [Fact]
    public async Task Someone_who_isnt_discord_staff_assigns_no_one_not_even_themselves()
    {
        var number = await TicketAsync();
        var none = _staff with { IsAdministrator = false };

        // The skipped second question for taking a ticket oneself is safe only because a non-staff actor never gets that far.
        var self = await ActAsync(number, _requester, "assign", none, _requester);
        var toStaff = await ActAsync(number, _requester, "assign", none, _agent);

        Assert.Equal((HttpStatusCode.Forbidden, "missing_capability"), (self.StatusCode, await self.CodeAsync()));
        Assert.Equal((HttpStatusCode.Forbidden, "missing_capability"), (toStaff.StatusCode, await toStaff.CodeAsync()));
        Assert.Null(await AssigneeAsync(number));
    }

    [Fact]
    public async Task An_assignee_who_cant_be_asked_about_is_503_and_nothing_changes()
    {
        var number = await TicketAsync();
        _api.Adapter.Down = true;
        try
        {
            var answer = await ActAsync(number, _moderator, "assign", _staff, _agent);

            Assert.Equal((HttpStatusCode.ServiceUnavailable, "capability_check_unavailable"), (answer.StatusCode, await answer.CodeAsync()));
            Assert.Null(await AssigneeAsync(number));
        }
        finally
        {
            _api.Adapter.Down = false;
        }
    }

    [Fact]
    public async Task The_requester_is_shown_no_priority_and_no_assignee_and_staff_are()
    {
        var number = await TicketAsync();
        Assert.Equal(HttpStatusCode.OK, (await ActAsync(number, _moderator, "assign", _staff, _agent)).StatusCode);
        var none = _staff with { IsAdministrator = false };
        using var bot = Bot();
        string List(string actor, bool administrator) =>
            $"{Discord}/tickets?actorSub={actor}&guildId={_staff.GuildId}&administrator={(administrator ? "true" : "false")}";

        var theirs = (await (await bot.GetAsync(List(_requester, false))).JsonAsync()).GetProperty("items").EnumerateArray().Single();
        var staffs = (await (await bot.GetAsync(List(_moderator, true))).JsonAsync()).GetProperty("items").EnumerateArray()
            .Single(t => t.GetProperty("number").GetInt64() == number);
        var closed = await (await ActAsync(number, _requester, "close", none)).JsonAsync();

        var opened = await (await bot.PostJsonAsync($"{Discord}/tickets", new DiscordOpenTicketRequest(
            $"o{SupportDatabaseFixture.Unique()}", "A new one", _staff.GuildId, (ulong)(940_000_000_000_000_000 + SupportDatabaseFixture.Unique()),
            SupportApiFactory.BotApplication, none))).JsonAsync();

        Assert.Equal("", opened.GetProperty("priority").GetString());
        foreach (var shown in new[] { theirs, closed })
        {
            Assert.Equal(number, shown.GetProperty("number").GetInt64());
            Assert.Equal("", shown.GetProperty("priority").GetString());   // a string still: an older bot reads null as a broken answer
            Assert.False(shown.TryGetProperty("assigneeName", out var assignee) && assignee.ValueKind != JsonValueKind.Null);
        }
        Assert.Equal("normal", staffs.GetProperty("priority").GetString());
    }
}
