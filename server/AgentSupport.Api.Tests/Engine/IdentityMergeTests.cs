using System.Net;
using AgentSupport.Client;
using AgentSupport.Client.Wire;
using AgentSupport.Core.Tests.Database;
using AgentSupport.Api.Tests.Support;
using Xunit;

namespace AgentSupport.Api.Tests;

/// <summary>
/// The platform's orphan-account merge (<c>POST identities/merge</c>): the platform caller merges <c>fromSub</c> into
/// <c>toSub</c>; the orphan's tickets become the person's own on support. — listed, theirs to read, their words marked
/// theirs — the answer counts them, a repeat answers 0, and only the platform caller may ask.
/// </summary>
[Collection(ActiveSupportDatabase.Name)]
[Trait("Category", "RequiresPostgres")]
public sealed class IdentityMergeTests(SupportDatabaseFixture database) : IAsyncLifetime
{
    private const string Me = "/api/helpdesk/tenants/main/me";
    private const string Merge = "/api/internal/helpdesk/tenants/main/identities/merge";
    private readonly SupportApiFactory _api = new(database);
    private readonly string _orphan = $"o{SupportDatabaseFixture.Unique()}";
    private readonly string _person = $"p{SupportDatabaseFixture.Unique()}";

    public async ValueTask InitializeAsync() => await _api.ActivateAsync();

    public ValueTask DisposeAsync() => _api.DisposeAsync();

    private HttpClient Platform() => _api.Service(SupportServiceCallers.Platform, SupportApiFactory.PlatformSecret);

    private async Task<long> OrphanTicketAsync(string content)
    {
        using var orphan = _api.As(_orphan);
        var created = await orphan.PostJsonAsync($"{Me}/tickets",
            new { subject = "Filed before I signed up", content, clientRequestId = Guid.NewGuid().ToString("N") });
        Assert.True(created.IsSuccessStatusCode, $"create: {created.StatusCode}");
        return (await created.JsonAsync()).GetProperty("number").GetInt64();
    }

    [Fact]
    public async Task A_merge_hands_the_orphans_tickets_to_the_person_and_answers_how_many_moved()
    {
        var first = await OrphanTicketAsync("My words from before.");
        var second = await OrphanTicketAsync("Another one.");
        using var platform = Platform();

        var response = await platform.PostJsonAsync(Merge, new IdentityMergeRequest(_orphan, _person));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, (await response.JsonAsync()).GetProperty("movedTickets").GetInt32());

        // The person's own list on support. holds both, and the orphan's old message reads as theirs.
        using var person = _api.As(_person);
        var mine = await (await person.GetAsync($"{Me}/tickets")).JsonAsync();
        Assert.Equal(new[] { first, second }.Order(),
            mine.GetProperty("items").EnumerateArray().Select(t => t.GetProperty("number").GetInt64()).Order());
        // The last word on each is the orphan's, which is now the person's own: no reply waiting.
        Assert.All(mine.GetProperty("items").EnumerateArray(), t => Assert.False(t.GetProperty("hasUnread").GetBoolean()));
        var messages = await person.GetAsync($"{Me}/tickets/{first}/messages");
        Assert.Equal(HttpStatusCode.OK, messages.StatusCode);
        var before = Assert.Single((await messages.JsonAsync()).GetProperty("messages").EnumerateArray(),
            m => m.GetProperty("content").GetString() == "My words from before.");
        Assert.True(before.GetProperty("isMine").GetBoolean());

        // The platform's own read of the person (people/{sub}/tickets, the filed list) sees them too.
        var filed = await (await platform.GetAsync($"/api/internal/helpdesk/tenants/main/people/{_person}/tickets")).JsonAsync();
        Assert.Equal(new[] { first, second }.Order(),
            filed.GetProperty("items").EnumerateArray().Select(t => t.GetProperty("number").GetInt64()).Order());

        // The outbox delivers it again: nothing left to move.
        var again = await platform.PostJsonAsync(Merge, new IdentityMergeRequest(_orphan, _person));
        Assert.Equal(HttpStatusCode.OK, again.StatusCode);
        Assert.Equal(0, (await again.JsonAsync()).GetProperty("movedTickets").GetInt32());
    }

    [Fact]
    public async Task A_subject_support_never_saw_merges_as_zero()
    {
        using var platform = Platform();

        var response = await platform.PostJsonAsync(Merge, new IdentityMergeRequest($"g{SupportDatabaseFixture.Unique()}", _person));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(0, (await response.JsonAsync()).GetProperty("movedTickets").GetInt32());
    }

    [Fact]
    public async Task A_blank_or_missing_subject_is_the_callers_400_and_moves_nothing()
    {
        var number = await OrphanTicketAsync("Still mine.");
        using var platform = Platform();

        foreach (var body in new object[]
                 {
                     new { fromSub = "   ", toSub = _person },
                     new { fromSub = _orphan, toSub = "" },
                     new { fromSub = _orphan },
                     new { fromSub = new string('x', 201), toSub = _person },
                 })
        {
            var response = await platform.PostJsonAsync(Merge, body);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            Assert.Equal("bad_request", await response.CodeAsync());
        }

        using var orphan = _api.As(_orphan);
        var mine = await (await orphan.GetAsync($"{Me}/tickets")).JsonAsync();
        Assert.Contains(mine.GetProperty("items").EnumerateArray(), t => t.GetProperty("number").GetInt64() == number);
    }

    [Fact]
    public async Task A_merge_of_a_subject_into_itself_is_refused_by_the_schema()
    {
        using var platform = Platform();

        var response = await platform.PostJsonAsync(Merge, new IdentityMergeRequest(_person, _person));

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Equal("merge_same_identity", await response.CodeAsync());
    }

    [Fact]
    public async Task Only_the_platform_caller_may_merge()
    {
        var number = await OrphanTicketAsync("Not to be moved.");
        var cases = new (string Name, HttpClient Client)[]
        {
            ("no headers", _api.CreateClient()),
            ("the bot", _api.Service(SupportServiceCallers.Bot, SupportApiFactory.BotSecret)),
            ("the migrator", _api.Service(SupportServiceCallers.Importer, SupportApiFactory.MigratorSecret)),
            ("a person's token", _api.As(_orphan)),
        };

        foreach (var (name, client) in cases)
        {
            using (client)
            {
                var response = await client.PostJsonAsync(Merge, new IdentityMergeRequest(_orphan, _person));
                Assert.True(response.StatusCode == HttpStatusCode.Unauthorized, $"{name}: {response.StatusCode}");
                Assert.Equal("unauthorized", await response.CodeAsync());
            }
        }

        using var orphan = _api.As(_orphan);
        var mine = await (await orphan.GetAsync($"{Me}/tickets")).JsonAsync();
        Assert.Contains(mine.GetProperty("items").EnumerateArray(), t => t.GetProperty("number").GetInt64() == number);
    }
}
