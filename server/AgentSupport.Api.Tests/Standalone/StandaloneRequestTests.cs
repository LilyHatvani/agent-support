using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentSupport.Core.Tests.Database;
using Xunit;

namespace AgentSupport.Api.Tests.Standalone;

/// <summary>
/// Requests through a standalone instance's HTTP surface and its console (docs/ROADMAP.md AS4b): a member files a bug with a
/// file, staff triage it, ask the reporter in a ticket the reporter answers, merge a second reporter's duplicate into it,
/// and mark it shipped; each reporter follows it and reads only their own words and files. Then the edges: another
/// community's requests are "not found" or closed, a merge can't reach across, the reverse of each change, and the pages.
/// </summary>
[Trait("Category", "RequiresPostgres")]
public sealed class StandaloneRequestTests : IClassFixture<SupportDatabaseFixture>, IAsyncLifetime
{
    private readonly StandaloneHost _host;
    private HttpClient _owner = null!;

    public StandaloneRequestTests(SupportDatabaseFixture db) => _host = new StandaloneHost(db);

    public async ValueTask InitializeAsync()
    {
        _host.SetupToken = "setup-" + Guid.NewGuid().ToString("N") + "-0123456789";
        var (owner, _) = await _host.SetupAsync(Snowflake(), "Owner");
        _owner = owner;
    }

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    private static string Snowflake() => (800_000_000_000_000_000 + SupportDatabaseFixture.Unique()).ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static async Task<JsonElement> Json(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>();

    private static async Task<JsonElement> Ok(Task<HttpResponseMessage> call, HttpStatusCode expected = HttpStatusCode.OK)
    {
        var response = await call;
        Assert.True(response.StatusCode == expected, $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync()}");
        return await Json(response);
    }

    private async Task<string> CommunityAsync()
    {
        var n = SupportDatabaseFixture.Unique();
        var made = await Ok(_owner.PostAsJsonAsync("/api/instance/communities", new { key = $"c{n}", guildId = Snowflake(), name = $"Community {n}" }),
            HttpStatusCode.Created);
        return made.GetProperty("key").GetString()!;
    }

    private async Task<string> UploadAsync(HttpClient member, string key, string name, byte[] bytes)
    {
        var minted = await Ok(member.PostAsJsonAsync($"/api/helpdesk/tenants/{key}/me/uploads", new { fileName = name, contentType = "text/plain", sizeBytes = bytes.Length }));
        Assert.True(_host.Bucket.BrowserPost(minted.GetProperty("post").GetProperty("fields").GetProperty("key").GetString()!, bytes, "text/plain"));
        return minted.GetProperty("uploadId").GetString()!;
    }

    private static Task<JsonElement> FileBugAsync(HttpClient member, string key, string title, string steps, string[]? uploads = null) =>
        Ok(member.PostAsJsonAsync($"/api/helpdesk/tenants/{key}/me/requests", new
        {
            kind = "bug", title, summary = "It doesn't save.", steps, expectedResult = "Saved", actualResult = "Nothing",
            environment = "Firefox", frequency = "Always", uploadIds = uploads ?? [], clientRequestId = Guid.NewGuid().ToString("N"),
        }), HttpStatusCode.Created);

    [Fact]
    public async Task A_bug_goes_from_filing_through_triage_a_question_a_merge_and_shipping_with_each_reporter_reading_their_own()
    {
        var key = await CommunityAsync();
        var alice = await _host.SignedInAsync(Snowflake(), "Alice");
        var bob = await _host.SignedInAsync(Snowflake(), "Bob");
        var api = $"/api/helpdesk/tenants/{key}";

        // The kinds a member may send.
        var kinds = (await Ok(alice.GetAsync($"{api}/request-kinds"))).EnumerateArray().Select(k => k.GetProperty("kind").GetString()).ToArray();
        Assert.Equal(new[] { "bug", "feature_request", "feedback" }, kinds);

        // Alice files a bug with a file.
        var upload = await UploadAsync(alice, key, "alice.log", "alice's log"u8.ToArray());
        var filed = await FileBugAsync(alice, key, "Save does nothing", "1. Type 2. Save", [upload]);
        var number = filed.GetProperty("number").GetInt64();
        Assert.Equal(("new", "Received"), (filed.GetProperty("status").GetString(), filed.GetProperty("statusLabel").GetString()));
        var aliceFile = filed.GetProperty("filings")[0].GetProperty("files")[0];
        Assert.Equal("alice.log", aliceFile.GetProperty("fileName").GetString());

        // Staff see it in the queue and triage it.
        var queue = await Ok(_owner.GetAsync($"{api}/staff/requests?status=open"));
        Assert.Equal(number, Assert.Single(queue.GetProperty("items").EnumerateArray()).GetProperty("number").GetInt64());
        var triaged = await Ok(_owner.PatchAsJsonAsync($"{api}/staff/requests/{number}", new { priority = "high", assignee = "me", area = "Editor" }));
        Assert.Equal(("high", "Owner"), (triaged.GetProperty("priority").GetString(), triaged.GetProperty("assignee").GetProperty("displayName").GetString()));
        await Ok(_owner.PostAsJsonAsync($"{api}/staff/requests/{number}/status", new { status = "accepted", note = "We can reproduce it.", staffNote = "only staff" }));

        // Staff ask the reporter: a ticket waits on Alice's answer.
        var asked = await Ok(_owner.PostAsJsonAsync($"{api}/staff/requests/{number}/ask", new { question = "Which version are you on?", clientRequestId = "ask-1" }));
        Assert.Equal("needs_info", asked.GetProperty("status").GetString());
        var ask = Assert.Single(asked.GetProperty("asks").EnumerateArray());
        var ticket = ask.GetProperty("ticketNumber").GetInt64();
        Assert.Equal(("waiting", false), (ask.GetProperty("ticketStatus").GetString(), ask.GetProperty("answered").GetBoolean()));
        var forAlice = await Ok(alice.GetAsync($"{api}/me/requests/{number}"));
        Assert.Equal(("We need more from you", ticket), (forAlice.GetProperty("statusLabel").GetString(), forAlice.GetProperty("askTicketNumber").GetInt64()));
        var question = await Ok(alice.GetAsync($"{api}/me/tickets/{ticket}/messages"));
        Assert.Contains(question.GetProperty("messages").EnumerateArray(), m => m.GetProperty("content").GetString() == "Which version are you on?");

        // Alice answers in the ticket; staff see it answered.
        await Ok(alice.PostAsJsonAsync($"{api}/me/tickets/{ticket}/messages", new { content = "Version 2.3.", clientMessageId = "a1" }), HttpStatusCode.Created);
        var afterAnswer = await Ok(_owner.GetAsync($"{api}/staff/requests/{number}"));
        Assert.True(afterAnswer.GetProperty("asks")[0].GetProperty("answered").GetBoolean());

        // Bob files the same bug; staff merge his into Alice's: both follow the one that stays.
        var bobUpload = await UploadAsync(bob, key, "bob.log", "bob's log"u8.ToArray());
        var bobs = await FileBugAsync(bob, key, "Bob cannot save", "Bob's steps", [bobUpload]);
        var bobNumber = bobs.GetProperty("number").GetInt64();
        var bobFile = bobs.GetProperty("filings")[0].GetProperty("files")[0].GetProperty("id").GetString();
        var merged = await Ok(_owner.PostAsJsonAsync($"{api}/staff/requests/{bobNumber}/merge", new { into = number.ToString(System.Globalization.CultureInfo.InvariantCulture), note = "Merged with an earlier report." }));
        Assert.Equal((number, 2), (merged.GetProperty("number").GetInt64(), merged.GetProperty("filings").GetArrayLength()));

        var aliceList = (await Ok(alice.GetAsync($"{api}/me/requests"))).GetProperty("items");
        var bobList = (await Ok(bob.GetAsync($"{api}/me/requests"))).GetProperty("items");
        Assert.Equal((number, "Save does nothing"), (aliceList[0].GetProperty("number").GetInt64(), aliceList[0].GetProperty("title").GetString()));
        Assert.Equal((number, "Bob cannot save", "Being looked at"),
            (bobList[0].GetProperty("number").GetInt64(), bobList[0].GetProperty("title").GetString(), bobList[0].GetProperty("statusLabel").GetString()));
        // Alice answered her question: nothing waits on her any more.
        Assert.Equal("Being looked at", aliceList[0].GetProperty("statusLabel").GetString());

        // Bob reads only his words and his file, never Alice's, the staff note or the note staff wrote before he arrived;
        // his old number reaches the request his report lives on now.
        var forBob = await Ok(bob.GetAsync($"{api}/me/requests/{bobNumber}"));
        Assert.Equal(number, forBob.GetProperty("number").GetInt64());
        var bobText = forBob.GetRawText();
        Assert.Equal("Bob's steps", Assert.Single(forBob.GetProperty("filings").EnumerateArray()).GetProperty("bug").GetProperty("steps").GetString());
        Assert.DoesNotContain("1. Type 2. Save", bobText);
        Assert.DoesNotContain("Save does nothing", bobText);
        Assert.DoesNotContain("only staff", bobText);
        Assert.DoesNotContain("We can reproduce it.", bobText);
        Assert.Equal(("Being looked at", JsonValueKind.Null), (forBob.GetProperty("statusLabel").GetString(), forBob.GetProperty("askTicketNumber").ValueKind));
        Assert.Contains(forBob.GetProperty("timeline").EnumerateArray(), t => t.GetProperty("kind").GetString() == "merged");
        Assert.Equal(HttpStatusCode.NotFound, (await bob.GetAsync($"{api}/me/requests/{number}/files/{aliceFile.GetProperty("id").GetString()}/download")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await bob.GetAsync($"{api}/me/requests/{number}/files/{bobFile}/download")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await _owner.GetAsync($"{api}/staff/requests/{number}/files/{bobFile}/download")).StatusCode);
        // A file is read through the request it is on, never through another number.
        Assert.Equal(HttpStatusCode.NotFound, (await _owner.GetAsync($"{api}/staff/requests/{bobNumber}/files/{bobFile}/download")).StatusCode);

        // Shipped: both reporters read it.
        await Ok(_owner.PostAsJsonAsync($"{api}/staff/requests/{number}/ship", new { @ref = "v2.4.0", note = "Fixed in 2.4." }));
        foreach (var reporter in new[] { alice, bob })
        {
            var view = await Ok(reporter.GetAsync($"{api}/me/requests/{number}"));
            Assert.Equal(("Fixed", "v2.4.0", JsonValueKind.Null),
                (view.GetProperty("statusLabel").GetString(), view.GetProperty("shippedRef").GetString(), view.GetProperty("askTicketNumber").ValueKind));
            Assert.Contains(view.GetProperty("timeline").EnumerateArray(), t => t.GetProperty("kind").GetString() == "shipped" && t.GetProperty("note").GetString() == "Fixed in 2.4.");
        }
    }

    [Fact]
    public async Task Every_change_has_its_reverse_and_the_merge_one_moves_the_reporter_back()
    {
        var key = await CommunityAsync();
        var api = $"/api/helpdesk/tenants/{key}";
        var alice = await _host.SignedInAsync(Snowflake(), "Alice");
        var bob = await _host.SignedInAsync(Snowflake(), "Bob");
        var a = (await FileBugAsync(alice, key, "A", "a")).GetProperty("number").GetInt64();
        var b = (await FileBugAsync(bob, key, "B", "b")).GetProperty("number").GetInt64();

        var merged = await Ok(_owner.PostAsJsonAsync($"{api}/staff/requests/{b}/merge", new { into = a }));
        var mergeEvent = merged.GetProperty("events").EnumerateArray().Single(e => e.GetProperty("kind").GetString() == "merged_in");
        Assert.True(mergeEvent.GetProperty("revertible").GetBoolean());
        var undone = await Ok(_owner.PostAsync($"{api}/staff/requests/{a}/events/{mergeEvent.GetProperty("id").GetString()}/revert", null));
        Assert.Equal((b, "new", 1), (undone.GetProperty("number").GetInt64(), undone.GetProperty("status").GetString(), undone.GetProperty("filings").GetArrayLength()));
        Assert.Equal(b, (await Ok(bob.GetAsync($"{api}/me/requests"))).GetProperty("items")[0].GetProperty("number").GetInt64());

        var declined = await Ok(_owner.PostAsJsonAsync($"{api}/staff/requests/{a}/status", new { status = "declined", resolutionNote = "Not for now." }));
        var change = declined.GetProperty("events").EnumerateArray().Last();
        var back = await Ok(_owner.PostAsync($"{api}/staff/requests/{a}/events/{change.GetProperty("id").GetString()}/revert", null));
        Assert.Equal(("new", JsonValueKind.Null), (back.GetProperty("status").GetString(), back.GetProperty("resolutionNote").ValueKind));
        var twice = await _owner.PostAsync($"{api}/staff/requests/{a}/events/{change.GetProperty("id").GetString()}/revert", null);
        Assert.Equal(HttpStatusCode.Conflict, twice.StatusCode);
        Assert.Equal("already_reverted", (await Json(twice)).GetProperty("code").GetString());
    }

    [Fact]
    public async Task Another_communitys_requests_are_closed_or_not_found_and_a_merge_cannot_reach_them()
    {
        var mine = await CommunityAsync();
        var theirs = await CommunityAsync();
        var member = await _host.SignedInAsync(Snowflake(), "Member");
        var theirNumber = (await FileBugAsync(member, theirs, "Over there", "x")).GetProperty("number").GetInt64();
        var myNumber = (await FileBugAsync(member, mine, "Over here", "y")).GetProperty("number").GetInt64();

        // Staff of one community only: make a staffer of mine.
        var staffer = Snowflake();
        Assert.True((await _owner.PostAsJsonAsync($"/api/communities/{mine}/staff", new { discordUserId = staffer, role = "staff" })).IsSuccessStatusCode);
        var staff = await _host.SignedInAsync(staffer, "Staffer");
        Assert.Equal(HttpStatusCode.OK, (await staff.GetAsync($"/api/helpdesk/tenants/{mine}/staff/requests/{myNumber}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await staff.GetAsync($"/api/helpdesk/tenants/{theirs}/staff/requests/{theirNumber}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await staff.PostAsJsonAsync($"/api/helpdesk/tenants/{theirs}/staff/requests/{theirNumber}/status", new { status = "declined" })).StatusCode);

        // My staff naming a number that exists only over there: not found, nothing moved.
        var across = await staff.PostAsJsonAsync($"/api/helpdesk/tenants/{mine}/staff/requests/{myNumber}/merge", new { into = theirNumber + 50 });
        Assert.Equal(HttpStatusCode.NotFound, across.StatusCode);
        // A member not on a request reads it as not there, in any community.
        var stranger = await _host.SignedInAsync(Snowflake(), "Stranger");
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.GetAsync($"/api/helpdesk/tenants/{theirs}/me/requests/{theirNumber}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await member.GetAsync($"/api/helpdesk/tenants/{mine}/staff/requests")).StatusCode);
        // A cookie write without the console's header is refused before anything is read.
        var noCsrf = await _host.SignedInAsync(Snowflake(), "No header");
        noCsrf.DefaultRequestHeaders.Remove(StandaloneHost.Csrf);
        var refused = await noCsrf.PostAsJsonAsync($"/api/helpdesk/tenants/{mine}/me/requests", new { kind = "bug", title = "x", clientRequestId = "c" });
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        Assert.Equal("csrf", (await Json(refused)).GetProperty("code").GetString());
    }

    [Fact]
    public async Task The_pages_show_the_bug_form_the_reporters_request_and_staffs_queue_and_case()
    {
        var key = await CommunityAsync();
        var member = await _host.SignedInAsync(Snowflake(), "Member");
        var number = (await FileBugAsync(member, key, "Page bug <b>", "1. <script>")).GetProperty("number").GetInt64();

        var chooser = await member.GetStringAsync($"/c/{key}/requests/new");
        Assert.Contains("Bug report", chooser);
        var form = await member.GetStringAsync($"/c/{key}/requests/new?kind=bug");
        Assert.Contains("name=\"steps\"", form);
        Assert.Contains("data-api=\"POST /api/helpdesk/tenants/" + key + "/me/requests\"", form);
        var feedback = await member.GetStringAsync($"/c/{key}/requests/new?kind=feedback");
        Assert.DoesNotContain("name=\"steps\"", feedback);

        var page = await member.GetStringAsync($"/c/{key}/requests/{number}");
        Assert.Contains("Page bug &lt;b&gt;", page);
        Assert.DoesNotContain("<script>", page);
        Assert.Contains("Received", page);
        Assert.Contains("My requests", await member.GetStringAsync($"/c/{key}/requests"));
        Assert.Equal(HttpStatusCode.Forbidden, (await member.GetAsync($"/c/{key}/triage")).StatusCode);

        var queue = await _owner.GetStringAsync($"/c/{key}/triage");
        Assert.Contains($"/c/{key}/triage/{number}", queue);
        var casePage = await _owner.GetStringAsync($"/c/{key}/triage/{number}");
        Assert.Contains("Ask the reporter", casePage);
        Assert.Contains("data-api=\"POST /api/helpdesk/tenants/" + key + "/staff/requests/" + number + "/merge\"", casePage);
        Assert.Contains("Turn off", await _owner.GetStringAsync($"/c/{key}/triage/kinds"));
    }
}
