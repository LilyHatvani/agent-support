using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentSupport.Core.Tests.Database;
using Xunit;

namespace AgentSupport.Api.Tests.Standalone;

/// <summary>
/// The console's pages read through the same gate and projection as the API: staff see the ticket and its internal note,
/// the requester sees their ticket without it, a page someone may not open answers sign-in, "not staff" or "not found",
/// and a file link gives a requester only what the API would.
/// </summary>
[Trait("Category", "RequiresPostgres")]
public sealed class ConsolePageTests : IClassFixture<SupportDatabaseFixture>, IAsyncLifetime
{
    private readonly StandaloneHost _host;
    private HttpClient _owner = null!;
    private HttpClient _member = null!;
    private string _key = "";
    private long _number;
    private string _noteFile = "";

    public ConsolePageTests(SupportDatabaseFixture db) => _host = new StandaloneHost(db);

    private static string Snowflake() => (810_000_000_000_000_000 + SupportDatabaseFixture.Unique()).ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static async Task<JsonElement> Json(HttpResponseMessage r) => await r.Content.ReadFromJsonAsync<JsonElement>();

    public async ValueTask InitializeAsync()
    {
        _host.SetupToken = "setup-" + Guid.NewGuid().ToString("N") + "-0123456789";
        (_owner, _) = await _host.SetupAsync(Snowflake(), "Owner");
        _key = $"p{SupportDatabaseFixture.Unique()}";
        Assert.Equal(HttpStatusCode.Created, (await _owner.PostAsJsonAsync("/api/instance/communities", new { key = _key, guildId = Snowflake(), name = "Page Community" })).StatusCode);
        var category = (await Json(await _owner.PostAsJsonAsync($"/api/helpdesk/tenants/{_key}/staff/categories", new { name = "Billing" }))).GetProperty("id").GetString();
        _member = await _host.SignedInAsync(Snowflake(), "Riley");
        var opened = await _member.PostAsJsonAsync($"/api/helpdesk/tenants/{_key}/me/tickets",
            new { categoryId = category, subject = "Charged twice", content = "Two charges on my card.", clientRequestId = "p1" });
        _number = (await Json(opened)).GetProperty("number").GetInt64();

        // An internal note with a file: neither may reach the requester through a page.
        var mint = await Json(await _owner.PostAsJsonAsync($"/api/helpdesk/tenants/{_key}/staff/tickets/{_number}/uploads",
            new { fileName = "ledger.txt", contentType = "text/plain", sizeBytes = 6 }));
        _host.Bucket.BrowserPost(mint.GetProperty("post").GetProperty("fields").GetProperty("key").GetString()!, "ledger"u8.ToArray(), "text/plain");
        var note = await _owner.PostAsJsonAsync($"/api/helpdesk/tenants/{_key}/staff/tickets/{_number}/messages", new
        {
            content = "Refund pending with the processor.", visibility = "internal", clientMessageId = "n1",
            uploadIds = new[] { mint.GetProperty("uploadId").GetString() },
        });
        Assert.True(note.IsSuccessStatusCode, await note.Content.ReadAsStringAsync());
        var thread = await Json(await _owner.GetAsync($"/api/helpdesk/tenants/{_key}/staff/tickets/{_number}/messages"));
        _noteFile = thread.GetProperty("messages").EnumerateArray().SelectMany(m => m.GetProperty("attachments").EnumerateArray()).Single().GetProperty("id").GetString()!;
    }

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    [Fact]
    public async Task Staff_see_the_ticket_in_the_inbox_and_its_note_on_its_page()
    {
        var inbox = await _owner.GetStringAsync($"/c/{_key}/inbox");
        Assert.Contains("Charged twice", inbox);
        Assert.Contains("Riley", inbox);
        var page = await _owner.GetStringAsync($"/c/{_key}/inbox/{_number}");
        Assert.Contains("Two charges on my card.", page);
        Assert.Contains("Refund pending with the processor.", page);
        Assert.Contains($"/c/{_key}/inbox/{_number}/files/{_noteFile}", page);
        // The staff file link leads to the bucket's signed address.
        var file = await _owner.GetAsync($"/c/{_key}/inbox/{_number}/files/{_noteFile}");
        Assert.Equal(HttpStatusCode.Redirect, file.StatusCode);
    }

    [Fact]
    public async Task The_requester_sees_their_ticket_without_the_note_or_its_file()
    {
        var mine = await _member.GetStringAsync($"/c/{_key}/tickets");
        Assert.Contains("Charged twice", mine);
        var page = await _member.GetStringAsync($"/c/{_key}/tickets/{_number}");
        Assert.Contains("Two charges on my card.", page);
        Assert.DoesNotContain("Refund pending", page);
        Assert.DoesNotContain(_noteFile, page);
        Assert.Equal(HttpStatusCode.NotFound, (await _member.GetAsync($"/c/{_key}/tickets/{_number}/files/{_noteFile}")).StatusCode);
    }

    [Fact]
    public async Task A_page_someone_may_not_open_says_so_instead_of_showing_it()
    {
        // Signed out: to sign-in, coming back here after.
        var anonymous = await _host.Browser().GetAsync($"/c/{_key}/inbox");
        Assert.Equal(HttpStatusCode.Redirect, anonymous.StatusCode);
        Assert.StartsWith("/sign-in?returnTo=", anonymous.Headers.Location!.OriginalString);
        // A member on the staff side: told it's the staff's side, never shown it.
        var notStaff = await _member.GetAsync($"/c/{_key}/inbox");
        Assert.Equal(HttpStatusCode.Forbidden, notStaff.StatusCode);
        Assert.DoesNotContain("Charged twice", await notStaff.Content.ReadAsStringAsync());
        // Someone else's ticket, and a community that doesn't exist: not found.
        var stranger = await _host.SignedInAsync(Snowflake(), "Stranger");
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.GetAsync($"/c/{_key}/tickets/{_number}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.GetAsync("/c/no-such-desk/tickets")).StatusCode);
    }

    [Fact]
    public async Task Every_form_the_page_script_sends_posts_natively_so_what_was_written_never_lands_in_a_url()
    {
        foreach (var path in new[] { $"/c/{_key}/inbox/{_number}", $"/c/{_key}/settings", "/console" })
        {
            var html = await _owner.GetStringAsync(path);
            var forms = System.Text.RegularExpressions.Regex.Matches(html, "<form[^>]*data-api=[^>]*>");
            Assert.NotEmpty(forms);
            Assert.All(forms, f => Assert.Contains("method=\"post\"", f.Value));
        }
    }

    [Fact]
    public async Task An_owner_recovered_with_a_new_setup_token_reaches_the_settings_and_can_give_themselves_a_role()
    {
        _host.SetupToken = "setup-" + Guid.NewGuid().ToString("N") + "-recovered";
        var (recovered, _) = await _host.SetupAsync(Snowflake(), "Recovered Owner");

        var settings = await recovered.GetAsync($"/c/{_key}/settings");
        Assert.Equal(HttpStatusCode.OK, settings.StatusCode);
        Assert.Contains("Discord user id", await settings.Content.ReadAsStringAsync());
        // No role here yet: the inbox is staff's, and the page says so.
        Assert.Equal(HttpStatusCode.Forbidden, (await recovered.GetAsync($"/c/{_key}/inbox")).StatusCode);

        var me = (await Json(await recovered.GetAsync("/api/auth/me"))).GetProperty("accountId").GetString();
        Assert.Equal(HttpStatusCode.NoContent, (await recovered.PostAsJsonAsync($"/api/communities/{_key}/staff", new { accountId = me, role = "owner" })).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await recovered.GetAsync($"/c/{_key}/inbox")).StatusCode);
    }

    [Fact]
    public async Task Pages_that_attach_files_may_post_to_the_bucket_and_no_page_may_reach_anywhere_else()
    {
        var attach = (await _member.GetAsync($"/c/{_key}/tickets/new")).Headers.GetValues("Content-Security-Policy").Single();
        Assert.Contains("connect-src 'self' https://bucket.test;", attach);
        // A ticket's page shows attached pictures from the bucket's signed address.
        var ticket = (await _member.GetAsync($"/c/{_key}/tickets/{_number}")).Headers.GetValues("Content-Security-Policy").Single();
        Assert.Contains("img-src 'self' https://bucket.test;", ticket);
        var list = (await _member.GetAsync($"/c/{_key}/tickets")).Headers.GetValues("Content-Security-Policy").Single();
        Assert.Contains("connect-src 'self';", list);
        Assert.DoesNotContain("bucket.test", list);
        Assert.All(new[] { attach, list }, p => Assert.Contains("script-src 'self';", p));
    }
}
