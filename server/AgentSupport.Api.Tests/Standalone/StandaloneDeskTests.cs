using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AgentSupport.Api.Tests.Support;
using AgentSupport.Core.Tests.Database;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentSupport.Api.Tests.Standalone;

/// <summary>
/// A standalone instance end to end through its HTTP surface: the setup token claims it, the owner makes a community
/// and its category, a member opens a ticket, staff answer, and each person sees exactly their side. Then the edges:
/// one community's people reach nothing of another's, a session never reaches the integrated tenant and its token never
/// reaches a community, a cookie write needs the CSRF header, and roles are a manager's to give.
/// </summary>
[Trait("Category", "RequiresPostgres")]
public sealed class StandaloneDeskTests : IClassFixture<SupportDatabaseFixture>, IAsyncLifetime
{
    private readonly SupportDatabaseFixture _db;
    private readonly StandaloneHost _host;
    private HttpClient _owner = null!;

    public StandaloneDeskTests(SupportDatabaseFixture db)
    {
        _db = db;
        _host = new StandaloneHost(db);
    }

    public async ValueTask InitializeAsync()
    {
        // Every test starts from its own setup token, so each claims the instance afresh (a new token reopens setup).
        _host.SetupToken = "setup-" + Guid.NewGuid().ToString("N") + "-0123456789";
        var (owner, callback) = await _host.SetupAsync(Snowflake(), "Owner");
        Assert.Equal("/console?claimed=1", callback.Headers.Location!.OriginalString);
        _owner = owner;
    }

    public async ValueTask DisposeAsync() => await _host.DisposeAsync();

    private static string Snowflake() => (800_000_000_000_000_000 + SupportDatabaseFixture.Unique()).ToString(System.Globalization.CultureInfo.InvariantCulture);

    private static async Task<JsonElement> Json(HttpResponseMessage response) => await response.Content.ReadFromJsonAsync<JsonElement>();

    private async Task<string> CommunityAsync()
    {
        var n = SupportDatabaseFixture.Unique();
        var made = await _owner.PostAsJsonAsync("/api/instance/communities", new { key = $"c{n}", guildId = Snowflake(), name = $"Community {n}" });
        Assert.Equal(HttpStatusCode.Created, made.StatusCode);
        return (await Json(made)).GetProperty("key").GetString()!;
    }

    private async Task<string> CategoryAsync(HttpClient staff, string key)
    {
        var made = await staff.PostAsJsonAsync($"/api/helpdesk/tenants/{key}/staff/categories", new { name = "Account help" });
        Assert.Equal(HttpStatusCode.Created, made.StatusCode);
        return (await Json(made)).GetProperty("id").GetString()!;
    }

    private static async Task<long> OpenAsync(HttpClient requester, string key, string category, string text = "I can't sign in.")
    {
        var opened = await requester.PostAsJsonAsync($"/api/helpdesk/tenants/{key}/me/tickets",
            new { categoryId = category, subject = "Sign-in trouble", content = text, clientRequestId = Guid.NewGuid().ToString("N") });
        Assert.Equal(HttpStatusCode.Created, opened.StatusCode);
        return (await Json(opened)).GetProperty("number").GetInt64();
    }

    [Fact]
    public async Task Setup_makes_the_signer_the_owner_and_closes_until_a_new_token_is_set()
    {
        var me = await Json(await _owner.GetAsync("/api/auth/me"));
        Assert.True(me.GetProperty("instanceOwner").GetBoolean());
        Assert.False((await Json(await _host.Browser().GetAsync("/api/auth/setup"))).GetProperty("open").GetBoolean());

        var again = await _host.Browser().PostAsJsonAsync("/api/auth/setup", new { token = _host.SetupToken, provider = "discord" });
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        Assert.Equal("setup_done", (await Json(again)).GetProperty("code").GetString());
        var wrong = await _host.Browser().PostAsJsonAsync("/api/auth/setup", new { token = "not-the-token-0123456789abcdef0123456789", provider = "discord" });
        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);

        // A plain sign-in by someone else makes them a person here, never the owner.
        var member = await _host.SignedInAsync(Snowflake(), "Member");
        Assert.False((await Json(await member.GetAsync("/api/auth/me"))).GetProperty("instanceOwner").GetBoolean());
        var refused = await member.PostAsJsonAsync("/api/instance/communities", new { key = "mine", guildId = Snowflake(), name = "Mine" });
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
    }

    [Fact]
    public async Task A_member_opens_a_ticket_staff_answer_with_a_reply_and_a_note_and_the_member_sees_only_the_reply()
    {
        var key = await CommunityAsync();
        var category = await CategoryAsync(_owner, key);
        var member = await _host.SignedInAsync(Snowflake(), "Member");

        // The member sees the community and may file there; they are not staff.
        var seen = await Json(await member.GetAsync($"/api/communities/{key}"));
        Assert.False(seen.GetProperty("me").GetProperty("canView").GetBoolean());
        var number = await OpenAsync(member, key, category);

        var inbox = await Json(await _owner.GetAsync($"/api/helpdesk/tenants/{key}/staff/tickets"));
        var row = Assert.Single(inbox.GetProperty("items").EnumerateArray());
        Assert.Equal(number, row.GetProperty("number").GetInt64());
        Assert.Equal("Member", row.GetProperty("requester").GetProperty("displayName").GetString());

        var reply = await _owner.PostAsJsonAsync($"/api/helpdesk/tenants/{key}/staff/tickets/{number}/messages",
            new { content = "Try the reset link.", visibility = "public", clientMessageId = "r1" });
        Assert.True(reply.IsSuccessStatusCode, await reply.Content.ReadAsStringAsync());
        var note = await _owner.PostAsJsonAsync($"/api/helpdesk/tenants/{key}/staff/tickets/{number}/messages",
            new { content = "Second report this week.", visibility = "internal", clientMessageId = "n1" });
        Assert.True(note.IsSuccessStatusCode, await note.Content.ReadAsStringAsync());

        var thread = await Json(await member.GetAsync($"/api/helpdesk/tenants/{key}/me/tickets/{number}/messages"));
        var contents = thread.GetProperty("messages").EnumerateArray().Select(m => m.GetProperty("content").GetString()).ToArray();
        Assert.Contains("Try the reset link.", contents);
        Assert.DoesNotContain("Second report this week.", contents);
        // The member is a requester, not staff: the staff side of their own community is closed to them.
        Assert.Equal(HttpStatusCode.Forbidden, (await member.GetAsync($"/api/helpdesk/tenants/{key}/staff/tickets")).StatusCode);
        // Nothing of a community goes to the adapter.
        Assert.Equal(0L, await _db.ScalarAsync<long>(
            "SELECT count(*) FROM support.support_deliveries d JOIN support.support_tenants t ON t.id = d.tenant_id WHERE t.key = @k AND d.owner_kind = 'adapter'",
            ("k", key)));
    }

    [Fact]
    public async Task One_communitys_staff_and_members_reach_nothing_of_another_and_sessions_and_tokens_stay_on_their_own_tenants()
    {
        var a = await CommunityAsync();
        var b = await CommunityAsync();
        var categoryB = await CategoryAsync(_owner, b);
        var staffA = await _host.SignedInAsync(Snowflake(), "Staff A");
        var staffAId = (await Json(await staffA.GetAsync("/api/auth/me"))).GetProperty("accountId").GetString();
        Assert.Equal(HttpStatusCode.NoContent,
            (await _owner.PostAsJsonAsync($"/api/communities/{a}/staff", new { accountId = staffAId, role = "staff" })).StatusCode);
        var memberB = await _host.SignedInAsync(Snowflake(), "Member B");
        var number = await OpenAsync(memberB, b, categoryB);

        // Staff of A: A's inbox opens; B's staff side is closed to them (they hold no capability there), and B's ticket
        // under A's key doesn't exist.
        Assert.Equal(HttpStatusCode.OK, (await staffA.GetAsync($"/api/helpdesk/tenants/{a}/staff/tickets")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await staffA.GetAsync($"/api/helpdesk/tenants/{b}/staff/tickets")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await staffA.GetAsync($"/api/helpdesk/tenants/{a}/staff/tickets/{number}")).StatusCode);
        // B's member reads their ticket in B only.
        Assert.Equal(HttpStatusCode.NotFound, (await memberB.GetAsync($"/api/helpdesk/tenants/{a}/me/tickets/{number}")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await memberB.GetAsync($"/api/helpdesk/tenants/{b}/me/tickets/{number}")).StatusCode);
        // B's manage routes are "not found" to A's staff.
        Assert.Equal(HttpStatusCode.NotFound, (await staffA.GetAsync($"/api/communities/{b}/staff")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await staffA.GetAsync($"/api/communities/{a}/staff")).StatusCode);

        // A session never reaches the integrated tenant, and the trusted issuer's token never reaches a community.
        Assert.Equal(HttpStatusCode.NotFound,
            (await _owner.GetAsync($"/api/helpdesk/tenants/{SupportDatabaseFixture.IntegratedTenantKey}/me/tickets")).StatusCode);
        using var platformPerson = _host.CreateClient();
        platformPerson.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _host.Tokens.Mint(DateTimeOffset.UtcNow, "platform-user-1"));
        Assert.Equal(HttpStatusCode.NotFound, (await platformPerson.GetAsync($"/api/helpdesk/tenants/{b}/me/tickets")).StatusCode);
    }

    [Fact]
    public async Task A_cookie_write_without_the_csrf_header_is_refused_and_changes_nothing()
    {
        var key = await CommunityAsync();
        var category = await CategoryAsync(_owner, key);
        // The same person, signed in in a browser that doesn't send the header (a cross-site form can't).
        var forged = await _host.SignedInAsync(Snowflake(), "Forged");
        forged.DefaultRequestHeaders.Remove(StandaloneHost.Csrf);

        var ticket = await forged.PostAsJsonAsync($"/api/helpdesk/tenants/{key}/me/tickets",
            new { categoryId = category, subject = "x", content = "x", clientRequestId = "c1" });
        Assert.Equal(HttpStatusCode.Forbidden, ticket.StatusCode);
        Assert.Equal("csrf", (await Json(ticket)).GetProperty("code").GetString());
        var rename = await forged.PatchAsJsonAsync($"/api/communities/{key}", new { name = "x" });
        Assert.Equal(HttpStatusCode.Forbidden, rename.StatusCode);
        Assert.Equal(0L, await _db.ScalarAsync<long>(
            "SELECT count(*) FROM support.support_tickets k JOIN support.support_tenants t ON t.id = k.tenant_id WHERE t.key = @k", ("k", key)));
    }

    [Fact]
    public async Task Staff_given_by_Discord_id_before_they_sign_in_find_the_inbox_when_they_do_and_lose_it_when_taken_away()
    {
        var key = await CommunityAsync();
        var discord = Snowflake();
        Assert.Equal(HttpStatusCode.NoContent,
            (await _owner.PostAsJsonAsync($"/api/communities/{key}/staff", new { discordUserId = discord, role = "staff" })).StatusCode);

        var staff = await _host.SignedInAsync(discord, "Later Staff");
        Assert.Equal(HttpStatusCode.OK, (await staff.GetAsync($"/api/helpdesk/tenants/{key}/staff/tickets")).StatusCode);
        // Staff don't manage: giving roles answers like a missing community.
        Assert.Equal(HttpStatusCode.NotFound,
            (await staff.PostAsJsonAsync($"/api/communities/{key}/staff", new { discordUserId = Snowflake(), role = "owner" })).StatusCode);

        var staffId = (await Json(await staff.GetAsync("/api/auth/me"))).GetProperty("accountId").GetString();
        Assert.Equal(HttpStatusCode.NoContent, (await _owner.DeleteAsync($"/api/communities/{key}/staff/{staffId}")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await staff.GetAsync($"/api/helpdesk/tenants/{key}/staff/tickets")).StatusCode);
    }

    [Fact]
    public async Task Plain_staff_can_neither_take_an_owners_role_nor_make_an_account_by_giving_one()
    {
        var key = await CommunityAsync();
        var staffDiscord = Snowflake();
        await _owner.PostAsJsonAsync($"/api/communities/{key}/staff", new { discordUserId = staffDiscord, role = "staff" });
        var staff = await _host.SignedInAsync(staffDiscord, "Plain Staff");
        var ownerId = (await Json(await _owner.GetAsync("/api/auth/me"))).GetProperty("accountId").GetString();
        var stranger = Snowflake();

        Assert.Equal(HttpStatusCode.NotFound, (await staff.DeleteAsync($"/api/communities/{key}/staff/{ownerId}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await staff.PostAsJsonAsync($"/api/communities/{key}/staff", new { discordUserId = stranger, role = "staff" })).StatusCode);

        var roles = await Json(await _owner.GetAsync($"/api/communities/{key}/staff"));
        Assert.Contains(roles.EnumerateArray(), r => r.GetProperty("accountId").GetString() == ownerId && r.GetProperty("role").GetString() == "owner");
        Assert.Equal(0L, await _db.ScalarAsync<long>(
            "SELECT count(*) FROM support.support_account_logins WHERE provider = 'discord' AND provider_account_id = @id", ("id", stranger)));
    }

    [Fact]
    public async Task An_integrated_staffer_assigning_a_community_identity_is_refused_and_the_adapter_never_hears_of_it()
    {
        await _db.ExecuteAsync("""
            UPDATE support.support_tenants SET state = 'active', activated_at = COALESCE(activated_at, NOW()), identity_issuer = @issuer
            WHERE key = @key
            """, ("issuer", SupportDatabaseFixture.IntegratedIssuer), ("key", SupportDatabaseFixture.IntegratedTenantKey));
        _host.Adapter.Staff("platform-staff-1", "Platform Staff", "ticket.view", "ticket.act");
        var main = SupportDatabaseFixture.IntegratedTenantKey;
        using var platformRequester = Bearer("platform-user-9");
        var opened = await platformRequester.PostAsJsonAsync($"/api/helpdesk/tenants/{main}/me/tickets",
            new { subject = "Platform ticket", content = "Hello.", clientRequestId = Guid.NewGuid().ToString("N") });
        Assert.Equal(HttpStatusCode.Created, opened.StatusCode);
        var number = (await Json(opened)).GetProperty("number").GetInt64();

        // A community member's identity id, as staff of that community would see it.
        var key = await CommunityAsync();
        var category = await CategoryAsync(_owner, key);
        var member = await _host.SignedInAsync(Snowflake(), "Community Member");
        var theirs = await OpenAsync(member, key, category);
        var row = (await Json(await _owner.GetAsync($"/api/helpdesk/tenants/{key}/staff/tickets/{theirs}"))).GetProperty("requester");
        var communityIdentity = row.GetProperty("identityId").GetString();
        var memberSubject = row.GetProperty("subject").GetString();

        using var platformStaff = Bearer("platform-staff-1");
        var before = _host.Adapter.CapabilityCalls;
        var assign = await platformStaff.PostAsJsonAsync($"/api/helpdesk/tenants/{main}/staff/tickets/{number}/assign", new { assignee = communityIdentity });

        Assert.Equal(HttpStatusCode.Conflict, assign.StatusCode);
        // The adapter was asked about the caller (a write asks fresh), and about nobody else.
        Assert.Equal(before + 1, _host.Adapter.CapabilityCalls);
        Assert.False(_host.Adapter.Answers.ContainsKey(memberSubject!));
        var after = await Json(await platformStaff.GetAsync($"/api/helpdesk/tenants/{main}/staff/tickets/{number}"));
        Assert.Equal(JsonValueKind.Null, after.GetProperty("assignee").ValueKind);
    }

    [Fact]
    public async Task A_community_ticket_goes_only_to_someone_who_is_the_communitys_staff_at_that_moment()
    {
        var key = await CommunityAsync();
        var category = await CategoryAsync(_owner, key);
        var requester = await _host.SignedInAsync(Snowflake(), "Asking Ann");
        var number = await OpenAsync(requester, key, category);
        var requesterIdentity = (await Json(await _owner.GetAsync($"/api/helpdesk/tenants/{key}/staff/tickets/{number}")))
            .GetProperty("requester").GetProperty("identityId").GetString();

        var staffDiscord = Snowflake();
        await _owner.PostAsJsonAsync($"/api/communities/{key}/staff", new { discordUserId = staffDiscord, role = "staff" });
        var staff = await _host.SignedInAsync(staffDiscord, "Staff Sam");
        var staffAccount = (await Json(await staff.GetAsync("/api/auth/me"))).GetProperty("accountId").GetString();
        var ownTicket = await OpenAsync(staff, key, category, "My own question.");
        var staffIdentity = (await Json(await _owner.GetAsync($"/api/helpdesk/tenants/{key}/staff/tickets/{ownTicket}")))
            .GetProperty("requester").GetProperty("identityId").GetString();
        async Task<JsonElement> AssigneeAsync() =>
            (await Json(await _owner.GetAsync($"/api/helpdesk/tenants/{key}/staff/tickets/{number}"))).GetProperty("assignee");

        // A member who isn't staff is refused, and the ticket stays unassigned.
        var refused = await _owner.PostAsJsonAsync($"/api/helpdesk/tenants/{key}/staff/tickets/{number}/assign", new { assignee = requesterIdentity });
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal("assignee_not_staff", (await Json(refused)).GetProperty("code").GetString());
        Assert.Equal(JsonValueKind.Null, (await AssigneeAsync()).ValueKind);

        // The community's staffer is given it.
        var given = await _owner.PostAsJsonAsync($"/api/helpdesk/tenants/{key}/staff/tickets/{number}/assign", new { assignee = staffIdentity });
        Assert.Equal(HttpStatusCode.OK, given.StatusCode);
        Assert.NotEqual(JsonValueKind.Null, (await AssigneeAsync()).ValueKind);

        // Their role taken away, the next assignment to them is refused: asked fresh, not from what they were.
        Assert.True((await _owner.DeleteAsync($"/api/communities/{key}/staff/{staffAccount}")).IsSuccessStatusCode);
        await _owner.PostAsJsonAsync($"/api/helpdesk/tenants/{key}/staff/tickets/{number}/assign", new { assignee = (string?)null });
        var gone = await _owner.PostAsJsonAsync($"/api/helpdesk/tenants/{key}/staff/tickets/{number}/assign", new { assignee = staffIdentity });
        Assert.Equal(HttpStatusCode.Conflict, gone.StatusCode);
    }

    [Fact]
    public async Task The_servers_staff_roles_are_set_by_a_manager_and_logged_and_plain_staff_cannot_set_them()
    {
        var key = await CommunityAsync();
        var staffDiscord = Snowflake();
        await _owner.PostAsJsonAsync($"/api/communities/{key}/staff", new { discordUserId = staffDiscord, role = "staff" });
        var staff = await _host.SignedInAsync(staffDiscord, "Plain Staff");

        Assert.Equal(HttpStatusCode.NotFound, (await staff.PutAsJsonAsync($"/api/communities/{key}/discord", new { supportRoleId = "777" })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await _owner.PutAsJsonAsync($"/api/communities/{key}/discord", new { supportRoleId = "555", adminRoleId = "666" })).StatusCode);

        var roles = await Json(await _owner.GetAsync($"/api/communities/{key}/discord"));
        Assert.Equal("555", roles.GetProperty("supportRoleId").GetString());
        Assert.Equal("666", roles.GetProperty("adminRoleId").GetString());
        Assert.Equal(1L, await _db.ScalarAsync<long>(
            "SELECT count(*) FROM support.support_admin_events e JOIN support.support_tenants t ON t.id = e.tenant_id WHERE t.key = @k AND e.kind = 'staff_roles_set'",
            ("k", key)));
    }

    [Fact]
    public async Task A_communitys_lapsed_upload_is_swept_like_the_integrated_tenants()
    {
        var key = await CommunityAsync();
        var member = await _host.SignedInAsync(Snowflake(), "Uploader");
        var mint = await Json(await member.PostAsJsonAsync($"/api/helpdesk/tenants/{key}/me/uploads", new { fileName = "a.txt", contentType = "text/plain", sizeBytes = 3 }));
        var upload = Guid.Parse(mint.GetProperty("uploadId").GetString()!);
        await _db.ExecuteAsync("UPDATE support.support_upload_records SET created_at = NOW() - interval '2 hours', expires_at = NOW() - interval '1 hour' WHERE id = @id", ("id", upload));

        await _host.Services.GetRequiredService<AgentSupport.Api.Workers.StagingSweepWorker>().RunOnceAsync(TestContext.Current.CancellationToken);

        Assert.Equal(0L, await _db.ScalarAsync<long>("SELECT count(*) FROM support.support_upload_records WHERE id = @id", ("id", upload)));
    }

    private HttpClient Bearer(string sub)
    {
        var client = _host.CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", _host.Tokens.Mint(DateTimeOffset.UtcNow, sub));
        return client;
    }

    [Fact]
    public async Task An_attachment_goes_through_the_bucket_and_back_to_staff()
    {
        var key = await CommunityAsync();
        var category = await CategoryAsync(_owner, key);
        var member = await _host.SignedInAsync(Snowflake(), "Member");
        var bytes = System.Text.Encoding.UTF8.GetBytes("a log the member attached");

        var mint = await member.PostAsJsonAsync($"/api/helpdesk/tenants/{key}/me/uploads", new { fileName = "log.txt", contentType = "text/plain", sizeBytes = bytes.Length });
        Assert.Equal(HttpStatusCode.OK, mint.StatusCode);
        var minted = await Json(mint);
        Assert.True(_host.Bucket.BrowserPost(minted.GetProperty("post").GetProperty("fields").GetProperty("key").GetString()!, bytes, "text/plain"));
        var opened = await member.PostAsJsonAsync($"/api/helpdesk/tenants/{key}/me/tickets", new
        {
            categoryId = category, subject = "Logs", content = "Attached.", clientRequestId = "a1",
            uploadIds = new[] { minted.GetProperty("uploadId").GetString() },
        });
        Assert.Equal(HttpStatusCode.Created, opened.StatusCode);
        var number = (await Json(opened)).GetProperty("number").GetInt64();

        var thread = await Json(await _owner.GetAsync($"/api/helpdesk/tenants/{key}/staff/tickets/{number}/messages"));
        var file = thread.GetProperty("messages").EnumerateArray().SelectMany(m => m.GetProperty("attachments").EnumerateArray()).Single();
        Assert.Equal("log.txt", file.GetProperty("fileName").GetString());
        var download = await _owner.GetAsync($"/api/helpdesk/tenants/{key}/staff/tickets/{number}/attachments/{file.GetProperty("id").GetString()}/download");
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        var url = (await Json(download)).GetProperty("url").GetString()!;
        // The signed address names the sealed object, whose bytes are the member's.
        var sealedKey = new Uri(url).AbsolutePath["/support-attachments/".Length..];
        Assert.Equal(bytes, _host.Bucket.Objects[sealedKey].Bytes);
    }
}

/// <summary>With no bucket configured, the desk says uploads are off and why, and tickets still work.</summary>
[Trait("Category", "RequiresPostgres")]
public sealed class StandaloneNoBucketTests(SupportDatabaseFixture db) : IClassFixture<SupportDatabaseFixture>
{
    [Fact]
    public async Task Without_a_bucket_uploads_say_they_are_off_and_why_and_a_ticket_still_opens()
    {
        await using var host = new StandaloneHost(db, withBucket: false) { SetupToken = "setup-" + Guid.NewGuid().ToString("N") + "-0123456789" };
        var (owner, _) = await host.SetupAsync("800000000000000999", "Owner");
        var made = await owner.PostAsJsonAsync("/api/instance/communities", new { key = "nobucket", guildId = "800000000000000998", name = "No bucket" });
        Assert.Equal(HttpStatusCode.Created, made.StatusCode);

        var community = await (await owner.GetAsync("/api/communities/nobucket")).Content.ReadFromJsonAsync<JsonElement>();
        var uploads = community.GetProperty("uploads");
        Assert.False(uploads.GetProperty("enabled").GetBoolean());
        Assert.Contains("can't be attached", uploads.GetProperty("reason").GetString());

        var mint = await owner.PostAsJsonAsync("/api/helpdesk/tenants/nobucket/me/uploads", new { fileName = "a.txt", contentType = "text/plain", sizeBytes = 3 });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, mint.StatusCode);
        var category = await owner.PostAsJsonAsync("/api/helpdesk/tenants/nobucket/staff/categories", new { name = "General" });
        var categoryId = (await category.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetString();
        var opened = await owner.PostAsJsonAsync("/api/helpdesk/tenants/nobucket/me/tickets",
            new { categoryId, subject = "Hello", content = "No files here.", clientRequestId = "nb1" });
        Assert.Equal(HttpStatusCode.Created, opened.StatusCode);
    }
}
