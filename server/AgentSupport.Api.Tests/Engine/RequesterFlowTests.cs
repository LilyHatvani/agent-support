using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AgentSupport.Client;
using AgentSupport.Client.Wire;
using AgentSupport.Core.Tests.Database;
using AgentSupport.Api.Tests.Support;
using AgentSupport.Api.Workers;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace AgentSupport.Api.Tests;

/// <summary>
/// A requester's journey through the real host: their own tickets only, never an internal
/// note's text or file nor an assignee or priority, uploads sealed at send in one write,
/// and the staff reply reaching their the platform stream and inbox with no masked author.
/// </summary>
[Collection(ActiveSupportDatabase.Name)]
[Trait("Category", "RequiresPostgres")]
public sealed class RequesterFlowTests(SupportDatabaseFixture database) : IAsyncLifetime
{
    private const string Me = "/api/helpdesk/tenants/main/me";
    private const string Staff = "/api/helpdesk/tenants/main/staff";
    private readonly SupportApiFactory _api = new(database);
    private readonly string _alice = $"r{SupportDatabaseFixture.Unique()}";
    private readonly string _bob = $"r{SupportDatabaseFixture.Unique()}";
    private readonly string _agent = $"s{SupportDatabaseFixture.Unique()}";

    public async ValueTask InitializeAsync()
    {
        await _api.ActivateAsync();
        _api.Adapter.Staff(_agent, "Agent Kim", "ticket.view", "ticket.act");
    }

    public ValueTask DisposeAsync() => _api.DisposeAsync();

    private async Task<long> CreateAsync(HttpClient client, object? uploads = null)
    {
        var response = await client.PostJsonAsync($"{Me}/tickets", new
        {
            subject = "My export failed",
            content = "It stops at 80%.",
            clientRequestId = Guid.NewGuid().ToString("N"),
            uploadIds = uploads,
        });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.JsonAsync()).GetProperty("number").GetInt64();
    }

    private async Task<string> UploadAsync(HttpClient client, byte[] bytes, string type = "image/png", long? ticket = null, string path = $"{Me}/uploads")
    {
        var mint = path.Contains("/staff/", StringComparison.Ordinal) || ticket is null
            ? await client.PostJsonAsync(path, new { fileName = "screen shot.png", contentType = type, sizeBytes = bytes.Length })
            : await client.PostJsonAsync(path, new { fileName = "screen shot.png", contentType = type, sizeBytes = bytes.Length, ticketNumber = ticket });
        Assert.Equal(HttpStatusCode.OK, mint.StatusCode);
        var body = await mint.JsonAsync();
        var key = body.GetProperty("post").GetProperty("fields").GetProperty("key").GetString()!;
        Assert.True(_api.Bucket.BrowserPost(key, bytes, type));
        return body.GetProperty("uploadId").GetString()!;
    }

    [Fact]
    public async Task Another_persons_ticket_answers_exactly_like_a_missing_one()
    {
        using var alice = _api.As(_alice);
        using var bob = _api.As(_bob);
        var number = await CreateAsync(alice);

        var theirs = await bob.GetAsync($"{Me}/tickets/{number}");
        var missing = await bob.GetAsync($"{Me}/tickets/999999999");
        var theirMessages = await bob.GetAsync($"{Me}/tickets/{number}/messages");
        var reply = await bob.PostJsonAsync($"{Me}/tickets/{number}/messages", new { content = "hi", clientMessageId = "b-1" });
        var list = await (await bob.GetAsync($"{Me}/tickets")).JsonAsync();

        Assert.Equal(HttpStatusCode.NotFound, theirs.StatusCode);
        Assert.Equal(await missing.Content.ReadAsStringAsync(), await theirs.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.NotFound, theirMessages.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, reply.StatusCode);
        Assert.DoesNotContain(list.GetProperty("items").EnumerateArray(), t => t.GetProperty("number").GetInt64() == number);
    }

    [Fact]
    public async Task A_requester_never_sees_an_internal_note_its_file_the_assignee_or_the_priority()
    {
        using var alice = _api.As(_alice);
        using var agent = _api.As(_agent);
        var number = await CreateAsync(alice);
        await agent.PostJsonAsync($"{Staff}/tickets/{number}/assign", new { assignee = "me" });
        await agent.PatchAsync($"{Staff}/tickets/{number}", JsonContent(new { priority = "urgent" }));
        var noteFile = await UploadAsync(agent, Encoding.UTF8.GetBytes("internal evidence"), "text/plain", number, $"{Staff}/tickets/{number}/uploads");
        var note = await agent.PostJsonAsync($"{Staff}/tickets/{number}/messages",
            new { content = "Their card was flagged.", visibility = "internal", staffMasked = false, uploadIds = new[] { noteFile }, clientMessageId = "note-1" });
        Assert.Equal(HttpStatusCode.Created, note.StatusCode);
        var noteAttachment = (await note.JsonAsync()).GetProperty("attachments")[0].GetProperty("id").GetString();

        var ticketText = await (await alice.GetAsync($"{Me}/tickets/{number}")).Content.ReadAsStringAsync();
        var messagesText = await (await alice.GetAsync($"{Me}/tickets/{number}/messages")).Content.ReadAsStringAsync();
        var download = await alice.GetAsync($"{Me}/tickets/{number}/attachments/{noteAttachment}/download");
        var staffDownload = await agent.GetAsync($"{Staff}/tickets/{number}/attachments/{noteAttachment}/download");

        Assert.DoesNotContain("flagged", messagesText);
        Assert.DoesNotContain("urgent", ticketText);
        Assert.DoesNotContain("Agent Kim", ticketText);
        using var ticket = JsonDocument.Parse(ticketText);
        Assert.False(ticket.RootElement.TryGetProperty("assignee", out _));
        Assert.False(ticket.RootElement.TryGetProperty("priority", out _));
        Assert.False(ticket.RootElement.TryGetProperty("counts", out _));
        Assert.Equal(HttpStatusCode.NotFound, download.StatusCode);
        Assert.Equal(HttpStatusCode.OK, staffDownload.StatusCode);
        // Staff see what the requester doesn't: the counts, read with the ticket (not from an empty message window).
        var counts = (await (await agent.GetAsync($"{Staff}/tickets/{number}")).JsonAsync()).GetProperty("counts");
        Assert.Equal(1, counts.GetProperty("publicMessages").GetInt32());
        Assert.Equal(1, counts.GetProperty("internalNotes").GetInt32());
        Assert.Equal(1, counts.GetProperty("attachments").GetInt32());
    }

    [Fact]
    public async Task Staffs_internal_work_changes_nothing_the_requester_can_read_on_any_door()
    {
        using var alice = _api.As(_alice);
        using var agent = _api.As(_agent);
        using var platform = _api.Service(SupportServiceCallers.Platform, SupportApiFactory.PlatformSecret);
        using var bot = _api.Service(SupportServiceCallers.Bot, SupportApiFactory.BotSecret);
        var number = await CreateAsync(alice);
        await CreateAsync(alice);
        Assert.Equal(HttpStatusCode.OK, (await agent.PatchAsync($"{Staff}/tickets/{number}", JsonContent(new { status = "in_progress" }))).StatusCode);

        // The requester's own routes, the route a platform lists their tickets by, and what was written for their stream and inbox.
        async Task<string> ReadsAsync()
        {
            var reads = new List<string>();
            foreach (var path in new[] { $"{Me}/tickets", $"{Me}/tickets?limit=1", $"{Me}/tickets/{number}", $"{Me}/tickets/{number}/messages", $"{Me}/unread" })
                reads.Add(await (await alice.GetAsync(path)).Content.ReadAsStringAsync());
            reads.Add(await (await platform.GetAsync($"/api/internal/helpdesk/tenants/main/people/{_alice}/tickets")).Content.ReadAsStringAsync());
            // Their list on Discord, as the bot asks for it on their behalf (not staff there).
            reads.Add(await (await bot.GetAsync($"/api/internal/helpdesk/tenants/main/discord/tickets?actorSub={_alice}&guildId=950000000000000001&administrator=false")).Content.ReadAsStringAsync());
            var told = await database.RuntimeRowsAsync(
                "SELECT delivery_id FROM support.vw_support_deliveries WHERE tenant_id = @t AND number = @n AND kind <> 'staff_event'",
                ("t", SupportDatabaseFixture.IntegratedTenantId), ("n", number));
            reads.Add(told.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
            return string.Join('\n', reads);
        }

        var before = await ReadsAsync();
        Assert.Contains($"\"number\":{number}", before);
        Assert.Contains($"\"number\":{number}", before.Split('\n')[6]);   // the bot's read lists it, with nothing of staff's
        Assert.Contains("\"priority\":\"\"", before.Split('\n')[6]);

        var note = await agent.PostJsonAsync($"{Staff}/tickets/{number}/messages",
            new { content = "Between us.", visibility = "internal", staffMasked = false, clientMessageId = "quiet-1" });
        Assert.Equal(HttpStatusCode.Created, note.StatusCode);
        Assert.Equal(before, await ReadsAsync());
        Assert.Equal(HttpStatusCode.OK, (await agent.PatchAsync($"{Staff}/tickets/{number}", JsonContent(new { priority = "urgent" }))).StatusCode);
        Assert.Equal(before, await ReadsAsync());
        Assert.Equal(HttpStatusCode.OK, (await agent.PostJsonAsync($"{Staff}/tickets/{number}/assign", new { assignee = "me" })).StatusCode);
        Assert.Equal(before, await ReadsAsync());
        Assert.Equal(HttpStatusCode.OK, (await agent.PostJsonAsync($"{Staff}/tickets/{number}/assign", new { assignee = (string?)null })).StatusCode);
        Assert.Equal(before, await ReadsAsync());

        var reply = await agent.PostJsonAsync($"{Staff}/tickets/{number}/messages",
            new { content = "Try again now.", visibility = "public", staffMasked = false, clientMessageId = "loud-1" });
        Assert.Equal(HttpStatusCode.Created, reply.StatusCode);
        Assert.Equal(number, (await (await alice.GetAsync($"{Me}/tickets")).JsonAsync()).GetProperty("items")[0].GetProperty("number").GetInt64());
        Assert.NotEqual(before, await ReadsAsync());
    }

    [Fact]
    public async Task Files_seal_with_the_first_message_and_a_resend_or_a_second_post_changes_nothing()
    {
        using var alice = _api.As(_alice);
        var original = RandomNumberGenerator.GetBytes(2048);
        var upload = await UploadAsync(alice, original);
        var stagingKey = $"stg/{upload}";

        var number = await CreateAsync(alice, new[] { upload });
        var page = await (await alice.GetAsync($"{Me}/tickets/{number}/messages")).JsonAsync();
        var attachment = Assert.Single(page.GetProperty("messages")[0].GetProperty("attachments").EnumerateArray());
        var row = await database.RuntimeRowAsync(
            "SELECT object_key, sha256, size_bytes FROM support.vw_support_attachments WHERE tenant_id = @t AND attachment_id = @a",
            ("t", SupportDatabaseFixture.IntegratedTenantId), ("a", Guid.Parse(attachment.GetProperty("id").GetString()!)));
        var key = (string)row!["object_key"]!;

        // Sealed: a fresh final key with no name or identity in it, the bytes' hash recorded, the staging object gone.
        Assert.Matches(@"^t/[0-9a-f-]{36}/k/[0-9a-f-]{36}/[A-Za-z0-9_-]{22}$", key);
        Assert.DoesNotContain("screen", key);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(original)).ToLowerInvariant(), row["sha256"]);
        Assert.Equal(2048L, row["size_bytes"]);
        Assert.False(_api.Bucket.Objects.ContainsKey(stagingKey));

        // A second POST through the still-valid policy rewrites only the staging key: the sealed bytes stand.
        _api.Bucket.BrowserPost(stagingKey, RandomNumberGenerator.GetBytes(10), "image/png");
        Assert.Equal(original, _api.Bucket.Objects[key].Bytes);

        // A reply with a file, sent twice with one clientMessageId: one message, one file.
        var file = await UploadAsync(alice, RandomNumberGenerator.GetBytes(64), ticket: number);
        var first = await alice.PostJsonAsync($"{Me}/tickets/{number}/messages", new { content = "Here", uploadIds = new[] { file }, clientMessageId = "reply-1" });
        var second = await alice.PostJsonAsync($"{Me}/tickets/{number}/messages", new { content = "Here", uploadIds = new[] { file }, clientMessageId = "reply-1" });
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal((await first.JsonAsync()).GetProperty("seq").GetInt64(), (await second.JsonAsync()).GetProperty("seq").GetInt64());
        var files = await database.ScalarAsync<long>(
            "SELECT count(*) FROM support.support_attachments a JOIN support.support_tickets k ON k.id = a.ticket_id WHERE k.number = @n AND k.tenant_id = @t",
            ("n", number), ("t", SupportDatabaseFixture.IntegratedTenantId));
        Assert.Equal(2, files);
    }

    [Fact]
    public async Task A_lapsed_upload_is_refused_with_attach_again_and_leaves_nothing_behind()
    {
        using var alice = _api.As(_alice);
        var number = await CreateAsync(alice);
        var upload = await UploadAsync(alice, RandomNumberGenerator.GetBytes(32), ticket: number);
        await database.ExecuteAsync("UPDATE support.support_upload_records SET created_at = NOW() - INTERVAL '2 days', expires_at = NOW() - INTERVAL '1 hour' WHERE id = @u",
            ("u", Guid.Parse(upload)));
        var before = _api.Bucket.Objects.Keys.Count(k => k.StartsWith("t/", StringComparison.Ordinal));

        var response = await alice.PostJsonAsync($"{Me}/tickets/{number}/messages", new { content = "late", uploadIds = new[] { upload }, clientMessageId = "late-1" });

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("upload_expired", await response.CodeAsync());
        Assert.Equal(before, _api.Bucket.Objects.Keys.Count(k => k.StartsWith("t/", StringComparison.Ordinal)));
        var messages = await (await alice.GetAsync($"{Me}/tickets/{number}/messages")).JsonAsync();
        Assert.Single(messages.GetProperty("messages").EnumerateArray());

        // The sweep takes the lapsed record and its staging object.
        await _api.Services.GetRequiredService<StagingSweepWorker>().RunOnceAsync(CancellationToken.None);
        Assert.False(_api.Bucket.Objects.ContainsKey($"stg/{upload}"));
    }

    [Fact]
    public async Task Uploads_outside_the_ceiling_or_the_types_are_refused_at_mint()
    {
        using var alice = _api.As(_alice);

        var tooBig = await alice.PostJsonAsync($"{Me}/uploads", new { fileName = "a.png", contentType = "image/png", sizeBytes = 51L * 1024 * 1024 });
        var html = await alice.PostJsonAsync($"{Me}/uploads", new { fileName = "a.html", contentType = "text/html", sizeBytes = 10 });

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, tooBig.StatusCode);
        Assert.Equal("file_too_large", await tooBig.CodeAsync());
        Assert.Equal(HttpStatusCode.UnprocessableEntity, html.StatusCode);
        Assert.Equal("content_type_not_allowed", await html.CodeAsync());
    }

    [Fact]
    public async Task A_masked_staff_reply_reaches_the_requesters_stream_and_inbox_naming_nobody()
    {
        using var alice = _api.As(_alice);
        using var agent = _api.As(_agent);
        var number = await CreateAsync(alice);

        var reply = await agent.PostJsonAsync($"{Staff}/tickets/{number}/messages",
            new { content = "We fixed it.", visibility = "public", staffMasked = true, clientMessageId = "masked-1" });
        Assert.Equal(HttpStatusCode.Created, reply.StatusCode);
        await DrainOutboxAsync();

        var seen = (await (await alice.GetAsync($"{Me}/tickets/{number}/messages")).JsonAsync()).GetProperty("messages")[1];
        Assert.Equal("Support Team", seen.GetProperty("author").GetProperty("displayName").GetString());
        Assert.Equal(JsonValueKind.Null, seen.GetProperty("author").GetProperty("identityId").ValueKind);
        var posted = _api.Adapter.Posted.ToArray();
        // One notification for the reply: the status it moved (open -> waiting) rides on it, not on a second one.
        var notification = Assert.Single(posted.OfType<NotificationRequest>(), n => n.Number == number);
        Assert.Equal(_alice, notification.Sub);
        Assert.Equal("staff_reply", notification.Kind);
        Assert.Null(notification.TriggeredBySub);
        Assert.Contains(posted.OfType<UserEventRequest>(), e => e.Number == number && e.Sub == _alice && e.Kind == "ticket_message");
        Assert.Contains(posted.OfType<StaffEventRequest>(), e => e.Number == number);
    }

    /// <summary>
    /// Runs the outbox worker until nothing the adapter owns is due. One run claims the 25 oldest due rows, and the
    /// collection shares one database and tenant: every class's tickets leave staff events and requester events behind
    /// that no other class's worker sends, so a single run can spend itself on them and never reach this test's rows.
    /// </summary>
    private async Task DrainOutboxAsync()
    {
        var worker = _api.Services.GetRequiredService<OutboxWorker>();
        for (var run = 0; run < 100; run++)
        {
            await worker.RunOnceAsync(CancellationToken.None);
            var due = await database.ScalarAsync<long>(
                """
                SELECT count(*) FROM support.support_deliveries d
                JOIN support.support_tenants t ON t.id = d.tenant_id AND t.state <> 'provisioning'
                WHERE d.owner_kind = 'adapter' AND d.available_at <= NOW()
                  AND (d.state = 'pending' OR (d.state = 'claimed' AND d.claimed_until < NOW()))
                """);
            if (due == 0) return;
        }
        Assert.Fail("The outbox still had due deliveries after 100 runs.");
    }

    private static StringContent JsonContent(object body) => new(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
}
