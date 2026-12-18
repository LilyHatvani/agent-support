using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentSupport.Api.Tests.Standalone;
using AgentSupport.Client;
using AgentSupport.Client.Wire;
using AgentSupport.Core.Tests.Database;
using AgentSupport.Discord;
using Xunit;
using static AgentSupport.Api.Tests.Bot.BotHarness;

namespace AgentSupport.Api.Tests.Bot;

/// <summary>
/// The Ticket Bot at its edges: a web close, thread mode, the catch-up after an outage, a member losing the staff role, a
/// stranger trying to connect a server, Discord not answering or a channel gone, the open-ticket cap, and one community's
/// bot requests never reaching another's.
/// </summary>
[Trait("Category", "RequiresPostgres")]
public sealed class TicketBotEdgeTests(SupportDatabaseFixture db) : IClassFixture<SupportDatabaseFixture>, IAsyncLifetime
{
    private readonly BotHarness _h = new(db);
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync() => await _h.DisposeAsync();

    private sealed record Server(ulong Guild, ulong SupportRole, BotMember Owner, ulong Log, ulong Panel, string Key, HttpClient OwnerWeb);

    /// <summary>A server connected by its owner from Discord, with a log channel, a support role and a panel channel.</summary>
    private async Task<Server> ConnectedAsync(string mode = "channel", int? maxOpen = null)
    {
        var ownerId = Snowflake();
        var web = await _h.OwnerAsync(ownerId);
        var (guild, adminRole, supportRole) = _h.Server(ownerId);
        var log = _h.Discord.AddChannel(guild, name: "ticket-log");
        var panel = _h.Discord.AddChannel(guild, name: "help");
        await _h.Bot.OnGuildAvailableAsync(new BotGuild(guild, "Guild " + guild, ownerId, null), joined: false, _ct);
        var owner = _h.Member(guild, ownerId, "Owner", true, adminRole);
        var options = new Dictionary<string, BotOption>
        {
            ["log-channel"] = new(Id: log.Id), ["support-role"] = new(Id: supportRole), ["mode"] = new(mode),
        };
        if (maxOpen is { } m) options["max-open"] = new BotOption(Integer: m);
        await _h.Bot.OnInteractionAsync(_h.Command(guild, panel.Id, owner, TicketCommands.Setup, "config", options: options), _ct);
        Assert.StartsWith("Saved.", _h.LastAnswer());
        var communities = await Json(await web.GetAsync("/api/instance/communities", _ct));
        var key = communities.EnumerateArray().Single(c => c.GetProperty("guildId").GetString() == BotHarness.Id(guild)).GetProperty("key").GetString()!;
        return new Server(guild, supportRole, owner, log.Id, panel.Id, key, web);
    }

    private async Task<(ulong Channel, long Number)> OpenAsync(Server s, BotMember member, string subject = "Can't sign in")
    {
        var before = _h.Discord.Channels.Keys.ToHashSet();
        await _h.Bot.OnInteractionAsync(_h.Modal(s.Guild, s.Panel, member, "ticket:modal", subject, "Details here."), _ct);
        Assert.True(_h.LastAnswer().Contains("is open", StringComparison.Ordinal), _h.LastAnswer() + " | " + string.Join(" / ", _h.Log.Lines));
        var channel = _h.Discord.Channels.Keys.Single(k => !before.Contains(k));
        var info = await _h.Support.WithTenant(s.Key).GetDiscordChannelAsync(channel, _ct);
        return (channel, info!.Number);
    }

    [Fact]
    public async Task A_web_close_logs_the_transcript_and_removes_the_channel()
    {
        var s = await ConnectedAsync();
        var member = _h.Member(s.Guild, Snowflake(), "Rae");
        var (channel, number) = await OpenAsync(s, member);
        var staffId = Snowflake();
        _h.Member(s.Guild, staffId, "Sol", false, s.SupportRole);
        await _h.Bot.OnMemberChangedAsync(s.Guild, staffId, [s.SupportRole], _ct);
        // The owner is staff on the web too (the server's Administrator); they close it there.
        var closed = await s.OwnerWeb.PatchAsJsonAsync($"/api/helpdesk/tenants/{s.Key}/staff/tickets/{number}", new { status = "closed" }, _ct);
        Assert.Equal(HttpStatusCode.OK, closed.StatusCode);

        Assert.Equal(1, await _h.Bot.RelayOnceAsync(_ct));
        Assert.Contains(channel, _h.Discord.DeletedChannels);
        var entry = _h.Discord.In(s.Log).Single(m => m.Body["embeds"]?[0]?["title"]?.GetValue<string>() == "Ticket closed");
        Assert.Contains("Closed on the web desk", entry.Body["embeds"]![0]!["description"]!.GetValue<string>());
        Assert.Contains("Details here.", Encoding.UTF8.GetString(Assert.Single(entry.Files).Bytes));
        Assert.Equal(0, await _h.Bot.RelayOnceAsync(_ct));
    }

    [Fact]
    public async Task Thread_mode_opens_a_private_thread_that_pings_the_staff_role_and_archives_on_close()
    {
        var s = await ConnectedAsync(mode: "thread");
        var memberId = Snowflake();
        var member = _h.Member(s.Guild, memberId, "Tao");
        var (thread, number) = await OpenAsync(s, member, "Lost my items");
        var t = _h.Discord.Channels[thread];
        Assert.Equal(DiscordChannelTypes.PrivateThread, t.Type);
        Assert.Equal(s.Panel, t.ParentId);
        Assert.Contains(memberId, t.ThreadMembers);
        var welcome = _h.Discord.In(thread).First();
        // Mentioning the staff role is what adds its members to a private thread; nothing else may ping.
        Assert.Equal(BotHarness.Id(s.SupportRole), welcome.Body["allowed_mentions"]!["roles"]![0]!.GetValue<string>());
        Assert.Contains($"<@&{BotHarness.Id(s.SupportRole)}>", welcome.Content);

        await _h.Bot.OnInteractionAsync(_h.Component(s.Guild, thread, member, $"ticket:close:{number}"), _ct);
        Assert.True(t.Archived && t.Locked);
        Assert.DoesNotContain(thread, _h.Discord.DeletedChannels);

        // Staff reopen it: the same thread comes back.
        await _h.Bot.OnInteractionAsync(_h.Command(s.Guild, s.Panel, s.Owner, TicketCommands.Ticket, "reopen",
            options: new() { ["number"] = new BotOption(Integer: number) }), _ct);
        Assert.Contains("open again", _h.LastAnswer());
        Assert.False(t.Archived || t.Locked);
    }

    [Fact]
    public async Task A_reopened_ticket_whose_channel_went_gets_a_new_one_for_its_requester()
    {
        var s = await ConnectedAsync();
        var memberId = Snowflake();
        var member = _h.Member(s.Guild, memberId, "Ivo");
        var (channel, number) = await OpenAsync(s, member);
        await _h.Bot.OnInteractionAsync(_h.Command(s.Guild, channel, member, TicketCommands.Ticket, "close"), _ct);
        await _h.Bot.OnChannelDeletedAsync(s.Guild, channel, _ct);

        await _h.Bot.OnInteractionAsync(_h.Command(s.Guild, s.Panel, s.Owner, TicketCommands.Ticket, "reopen",
            options: new() { ["number"] = new BotOption(Integer: number) }), _ct);
        Assert.Contains("open again", _h.LastAnswer());
        var fresh = _h.Discord.Channels.Values.Single(c => c.Id != channel && c.Overwrites.Count > 0);
        Assert.Contains(fresh.Overwrites, o => o!["id"]!.GetValue<string>() == BotHarness.Id(memberId));
        Assert.Equal(number, (await _h.Support.WithTenant(s.Key).GetDiscordChannelAsync(fresh.Id, _ct))!.Number);

        // A web reply reaches the new channel.
        var reply = await s.OwnerWeb.PostAsJsonAsync($"/api/helpdesk/tenants/{s.Key}/staff/tickets/{number}/messages",
            new { content = "Back on it.", visibility = "public", clientMessageId = Guid.NewGuid().ToString("N") }, _ct);
        Assert.Equal(HttpStatusCode.Created, reply.StatusCode);
        Assert.Equal(1, await _h.Bot.RelayOnceAsync(_ct));
        Assert.Contains(_h.Discord.In(fresh.Id), m => m.AuthorBot && m.Content.Contains("Back on it.", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Catch_up_records_what_was_posted_while_away_once_and_closes_a_channel_deleted_meanwhile()
    {
        var s = await ConnectedAsync();
        var member = _h.Member(s.Guild, Snowflake(), "Ana");
        var (channel, number) = await OpenAsync(s, member);
        var (gone, goneNumber) = await OpenAsync(s, _h.Member(s.Guild, Snowflake(), "Ben"), "Other thing");
        // While the bot is away: two messages (one with a file), and one ticket channel deleted.
        _h.Discord.Post(channel, member.UserId, "Ana", "Hello?");
        _h.Discord.Post(channel, member.UserId, "Ana", "Here's the log.", files: [("log.txt", "line one"u8.ToArray())]);
        _h.Discord.Channels.TryRemove(gone, out _);

        for (var i = 0; i < 2; i++)
            await _h.Bot.OnGuildAvailableAsync(new BotGuild(s.Guild, "Guild", s.Owner.UserId, null), joined: false, _ct);

        var web = await _h.Host.SignedInAsync(BotHarness.Id(member.UserId), "Ana");
        var thread = await Json(await web.GetAsync($"/api/helpdesk/tenants/{s.Key}/me/tickets/{number}/messages", _ct));
        var texts = thread.GetProperty("messages").EnumerateArray().Select(m => m.GetProperty("content").GetString()).ToArray();
        Assert.Equal(["Details here.", "Hello?", "Here's the log."], texts);
        Assert.Equal("log.txt", thread.GetProperty("messages")[2].GetProperty("attachments")[0].GetProperty("fileName").GetString());
        Assert.Null(await _h.Support.WithTenant(s.Key).GetDiscordChannelAsync(gone, _ct));
        Assert.Single(_h.Discord.In(s.Log), m => m.Body["embeds"]?[0]?["description"]?.GetValue<string>().Contains($"#{goneNumber}") == true
                                                  && m.Body["embeds"]![0]!["title"]!.GetValue<string>() == "Ticket closed");
    }

    [Fact]
    public async Task A_member_who_loses_the_staff_role_or_leaves_is_no_longer_staff_on_the_web()
    {
        var s = await ConnectedAsync();
        var staffId = Snowflake();
        var staff = _h.Member(s.Guild, staffId, "Sol", false, s.SupportRole);
        var web = await _h.Host.SignedInAsync(BotHarness.Id(staffId), "Sol");
        // Signed in but never met by the bot: not staff until the bot reports what it sees.
        Assert.False((await Json(await web.GetAsync($"/api/communities/{s.Key}", _ct))).GetProperty("me").GetProperty("canAct").GetBoolean());
        await _h.Bot.OnMemberChangedAsync(s.Guild, staffId, [s.SupportRole], _ct);
        Assert.True((await Json(await web.GetAsync($"/api/communities/{s.Key}", _ct))).GetProperty("me").GetProperty("canAct").GetBoolean());
        await _h.Bot.OnMemberChangedAsync(s.Guild, staffId, [], _ct);
        Assert.False((await Json(await web.GetAsync($"/api/communities/{s.Key}", _ct))).GetProperty("me").GetProperty("canAct").GetBoolean());
        await _h.Bot.OnMemberChangedAsync(s.Guild, staffId, [s.SupportRole], _ct);
        await _h.Bot.OnMemberChangedAsync(s.Guild, staffId, null, _ct);
        Assert.False((await Json(await web.GetAsync($"/api/communities/{s.Key}", _ct))).GetProperty("me").GetProperty("canAct").GetBoolean());

        // And on reconnect the bot re-checks everyone it reported: a role taken away while it was offline is caught.
        await _h.Bot.OnMemberChangedAsync(s.Guild, staffId, [s.SupportRole], _ct);
        _h.Discord.Members[s.Guild][staffId] = ("Sol", []);
        await _h.Bot.OnGuildAvailableAsync(new BotGuild(s.Guild, "Guild", s.Owner.UserId, null), joined: false, _ct);
        Assert.False((await Json(await web.GetAsync($"/api/communities/{s.Key}", _ct))).GetProperty("me").GetProperty("canAct").GetBoolean());
        _ = staff;
    }

    [Fact]
    public async Task A_staff_role_changed_in_the_console_moves_the_live_ticket_channels_to_the_new_role()
    {
        var s = await ConnectedAsync();
        var (channel, _) = await OpenAsync(s, _h.Member(s.Guild, Snowflake(), "Noa"));
        var newRole = Snowflake();
        var changed = await s.OwnerWeb.PutAsJsonAsync($"/api/communities/{s.Key}/discord", new { supportRoleId = BotHarness.Id(newRole) }, _ct);
        Assert.Equal(HttpStatusCode.NoContent, changed.StatusCode);
        // The bot sees the console's change at its next read of the settings (the heartbeat at the latest).
        await _h.Bot.HeartbeatAsync(_ct);
        var ids = _h.Discord.Channels[channel].Overwrites.Select(o => o!["id"]!.GetValue<string>()).ToArray();
        Assert.Contains(BotHarness.Id(newRole), ids);
        Assert.DoesNotContain(BotHarness.Id(s.SupportRole), ids);
    }

    [Fact]
    public async Task Only_the_desks_owner_connects_a_server_from_Discord()
    {
        await _h.OwnerAsync(Snowflake());
        var guild = Snowflake();
        var stranger = _h.Member(guild, Snowflake(), "Admin of some server", admin: true);
        var channel = _h.Discord.AddChannel(guild);
        await _h.Bot.OnGuildAvailableAsync(new BotGuild(guild, "Somewhere", stranger.UserId, null), joined: false, _ct);
        await _h.Bot.OnInteractionAsync(_h.Command(guild, channel.Id, stranger, TicketCommands.Setup, "config"), _ct);
        Assert.Contains("isn't connected to a desk", _h.LastAnswer());
        Assert.Null(await _h.Support.ResolveGuildAsync(guild, StandaloneHost.BotApplication, _ct));
        // And nothing else works there.
        await _h.Bot.OnInteractionAsync(_h.Command(guild, channel.Id, stranger, TicketCommands.Ticket, "open",
            options: new() { ["subject"] = new BotOption("Hello there") }), _ct);
        Assert.Contains("isn't connected to a desk", _h.LastAnswer());
    }

    [Fact]
    public async Task Members_can_not_post_panels_or_work_tickets_and_the_cap_removes_the_channel_it_made()
    {
        var s = await ConnectedAsync(maxOpen: 1);
        var member = _h.Member(s.Guild, Snowflake(), "Kit");
        await _h.Bot.OnInteractionAsync(_h.Command(s.Guild, s.Panel, member, TicketCommands.Panel, null), _ct);
        Assert.Equal("Only staff can post the ticket panel.", _h.LastAnswer());
        var (channel, _) = await OpenAsync(s, member);
        await _h.Bot.OnInteractionAsync(_h.Command(s.Guild, channel, member, TicketCommands.Ticket, "status",
            options: new() { ["status"] = new BotOption("resolved") }), _ct);
        Assert.Equal("Only staff can do that here.", _h.LastAnswer());
        await _h.Bot.OnInteractionAsync(_h.Command(s.Guild, channel, member, TicketCommands.Ticket, "note",
            options: new() { ["message"] = new BotOption("psst") }), _ct);
        Assert.Equal("Only staff can do that here.", _h.LastAnswer());

        var before = _h.Discord.Channels.Count;
        await _h.Bot.OnInteractionAsync(_h.Modal(s.Guild, s.Panel, member, "ticket:modal", "Second one"), _ct);
        Assert.Contains("open tickets here", _h.LastAnswer());
        Assert.Equal(before, _h.Discord.Channels.Count);
    }

    [Fact]
    public async Task Discord_not_answering_defers_the_reply_and_a_channel_gone_twice_ends_its_relay_not_the_ticket()
    {
        var s = await ConnectedAsync();
        var member = _h.Member(s.Guild, Snowflake(), "Lu");
        var (channel, number) = await OpenAsync(s, member);
        async Task ReplyAsync(string text) => Assert.Equal(HttpStatusCode.Created, (await s.OwnerWeb.PostAsJsonAsync(
            $"/api/helpdesk/tenants/{s.Key}/staff/tickets/{number}/messages",
            new { content = text, visibility = "public", clientMessageId = Guid.NewGuid().ToString("N") }, _ct)).StatusCode);

        await ReplyAsync("First.");
        _h.Discord.Override = r => r.RequestUri!.AbsolutePath.EndsWith("/messages", StringComparison.Ordinal) && r.Method == HttpMethod.Post
            ? new HttpResponseMessage(HttpStatusCode.BadGateway) { Content = new StringContent("<html>edge</html>") }
            : null;
        Assert.Equal(1, await _h.Bot.RelayOnceAsync(_ct));
        Assert.DoesNotContain(_h.Discord.In(channel), m => m.Content.Contains("First.", StringComparison.Ordinal));
        // Deferred, not dropped: it waits (30 s at first), then goes once Discord answers.
        _h.Discord.Override = null;
        await db.ExecuteAsync("UPDATE support.support_deliveries SET available_at = NOW() WHERE state = 'pending'");
        Assert.Equal(1, await _h.Bot.RelayOnceAsync(_ct));
        Assert.Single(_h.Discord.In(channel), m => m.Content.Contains("First.", StringComparison.Ordinal));

        // The channel goes behind the bot's back: one miss waits, the second ends the relay; the ticket stays open.
        _h.Discord.Channels.TryRemove(channel, out _);
        await ReplyAsync("Second.");
        Assert.Equal(1, await _h.Bot.RelayOnceAsync(_ct));
        await db.ExecuteAsync("UPDATE support.support_deliveries SET available_at = NOW() WHERE state = 'pending'");
        Assert.Equal(1, await _h.Bot.RelayOnceAsync(_ct));
        await db.ExecuteAsync("UPDATE support.support_deliveries SET available_at = NOW() WHERE state = 'pending'");
        Assert.Equal(0, await _h.Bot.RelayOnceAsync(_ct));
        Assert.NotEqual("closed", (await Json(await s.OwnerWeb.GetAsync($"/api/helpdesk/tenants/{s.Key}/staff/tickets/{number}", _ct))).GetProperty("status").GetString());
    }

    [Fact]
    public async Task One_communitys_bot_requests_never_reach_another_and_only_the_bot_reaches_a_community()
    {
        var a = await ConnectedAsync();
        var b = await ConnectedAsync();
        var member = _h.Member(a.Guild, Snowflake(), "Ola");
        var (channelA, numberA) = await OpenAsync(a, member);
        var onB = _h.Support.WithTenant(b.Key);
        var factsA = new DiscordActorFacts(a.Guild, true, [], member.UserId, "Ola");

        // B's key with A's server: not found, every way in.
        await AssertNotFound(() => onB.CaptureDiscordMessageAsync(channelA, new DiscordMessageCaptureRequest(member.UserId, Snowflake(), "hi", factsA), _ct));
        await AssertNotFound(() => onB.ActOnDiscordTicketAsync(numberA, new DiscordTicketActionRequest(null, "close", factsA), _ct));
        await AssertNotFound(() => onB.OpenDiscordTicketAsync(new DiscordOpenTicketRequest(null, "Sneaky", a.Guild, Snowflake(),
            StandaloneHost.BotApplication, factsA), _ct));
        await AssertNotFound(() => onB.ReportMemberFactsAsync(new DiscordMemberFactsRequest(a.Guild, [new DiscordMemberFact(member.UserId, true, [])]), _ct));
        Assert.Null(await onB.GetDiscordChannelAsync(channelA, _ct));
        // B's own ticket channel asked with A's server's facts (an Administrator there): not found, never B's staff view.
        var (channelB, _) = await OpenAsync(b, _h.Member(b.Guild, Snowflake(), "Bea"));
        Assert.Null(await onB.GetDiscordChannelAsync(channelB, factsA, _ct));
        // A community's actor is the Discord member: a subject in the body is refused.
        var withSub = await Assert.ThrowsAsync<SupportServiceException>(() => _h.Support.WithTenant(a.Key).ActOnDiscordTicketAsync(numberA,
            new DiscordTicketActionRequest("some-account", "close", factsA), _ct));
        Assert.Equal(400, withSub.Status);

        // The platform's and the importer's callers never reach a community, even with a valid secret.
        foreach (var (caller, secret, path) in new[]
        {
            (SupportServiceCallers.Platform, StandaloneHost.PlatformSecret, "summary"),
            (SupportServiceCallers.Importer, StandaloneHost.ImporterSecret, "ingest/checkpoint"),
        })
        {
            var http = _h.Host.CreateClient(new() { BaseAddress = new Uri("https://localhost/api/internal/helpdesk/") });
            var request = new HttpRequestMessage(HttpMethod.Get, $"tenants/{a.Key}/{path}");
            request.Headers.Add(SupportServiceCallers.CallerHeader, caller);
            request.Headers.Add(SupportServiceCallers.SecretHeader, secret);
            var answer = await http.SendAsync(request, _ct);
            Assert.Equal(HttpStatusCode.NotFound, answer.StatusCode);
            // The same caller does reach the integrated tenant: the 404 above is the community, not the credential.
            var integrated = new HttpRequestMessage(HttpMethod.Get, $"tenants/{SupportDatabaseFixture.IntegratedTenantKey}/{path}");
            integrated.Headers.Add(SupportServiceCallers.CallerHeader, caller);
            integrated.Headers.Add(SupportServiceCallers.SecretHeader, caller == SupportServiceCallers.Platform ? StandaloneHost.PlatformSecret : StandaloneHost.ImporterSecret);
            Assert.NotEqual(HttpStatusCode.Unauthorized, (await http.SendAsync(integrated, _ct)).StatusCode);
        }
    }

    [Fact]
    public void A_relayed_reply_carries_its_labels_and_its_names_do_nothing()
    {
        var text = TicketText.Relay(new RelayChannelMessage
        {
            TicketNumber = 4, MessageSeq = 9, AuthorRole = "staff", AuthorName = "**@everyone**", IsAssistant = true,
            Content = "Here's how.", AttachmentIds = [],
        }, null);
        Assert.StartsWith(@"**\*\*\@everyone\*\*** · Staff · AI" + "\n", text);
        var masked = TicketText.Relay(new RelayChannelMessage
        {
            TicketNumber = 4, MessageSeq = 10, AuthorRole = "staff", AuthorName = null, IsAssistant = false, Content = new string('x', 3000), AttachmentIds = [],
        }, "https://desk.test/c/k/tickets/4");
        Assert.Equal(TicketText.MaxContent, masked.Length);
        Assert.EndsWith("https://desk.test/c/k/tickets/4)", masked);
    }

    [Fact]
    public async Task Only_the_servers_Administrators_change_the_staff_roles_from_Discord_and_it_is_logged()
    {
        var s = await ConnectedAsync();
        var modId = Snowflake();
        var mod = _h.Member(s.Guild, modId, "Mod", false, s.SupportRole);
        var everyRole = Snowflake();
        await _h.Bot.OnInteractionAsync(_h.Command(s.Guild, s.Panel, mod, TicketCommands.Setup, "config",
            options: new() { ["admin-role"] = new BotOption(Id: everyRole) }), _ct);
        Assert.Equal("Only the server's Administrators change which roles are staff.", _h.LastAnswer());
        var settings = await Json(await s.OwnerWeb.GetAsync($"/api/communities/{s.Key}/discord", _ct));
        Assert.Equal(JsonValueKind.Null, settings.GetProperty("adminRoleId").ValueKind);
        // A staffer still changes what isn't who is staff.
        await _h.Bot.OnInteractionAsync(_h.Command(s.Guild, s.Panel, mod, TicketCommands.Setup, "config",
            options: new() { ["welcome-message"] = new BotOption("Hi from the mods.") }), _ct);
        Assert.StartsWith("Saved.", _h.LastAnswer());

        await _h.Bot.OnInteractionAsync(_h.Command(s.Guild, s.Panel, s.Owner, TicketCommands.Setup, "config",
            options: new() { ["admin-role"] = new BotOption(Id: everyRole) }), _ct);
        Assert.StartsWith("Saved.", _h.LastAnswer());
        var logged = await db.ScalarAsync<long>(
            "SELECT count(*) FROM support.support_admin_events WHERE kind = 'staff_roles_set' AND detail->>'via' = 'discord' AND detail->>'admin_role_id' = @r",
            ("r", BotHarness.Id(everyRole)));
        Assert.Equal(1, logged);
        // @everyone (the server's own id) is never a staff role, from Discord or the console.
        await _h.Bot.OnInteractionAsync(_h.Command(s.Guild, s.Panel, s.Owner, TicketCommands.Setup, "config",
            options: new() { ["support-role"] = new BotOption(Id: s.Guild) }), _ct);
        Assert.Contains("@everyone", _h.LastAnswer());
        var viaConsole = await s.OwnerWeb.PutAsJsonAsync($"/api/communities/{s.Key}/discord", new { supportRoleId = BotHarness.Id(s.Guild) }, _ct);
        Assert.Equal(HttpStatusCode.BadRequest, viaConsole.StatusCode);
    }

    [Fact]
    public async Task A_log_channel_in_another_server_gets_nothing_and_the_console_says_why()
    {
        var a = await ConnectedAsync();
        var b = await ConnectedAsync();
        var bChannel = _h.Discord.AddChannel(b.Guild, name: "b-private");
        var set = await a.OwnerWeb.PutAsJsonAsync($"/api/communities/{a.Key}/discord", new { logChannelId = BotHarness.Id(bChannel.Id) }, _ct);
        Assert.Equal(HttpStatusCode.NoContent, set.StatusCode);
        var member = _h.Member(a.Guild, Snowflake(), "Pia");
        var (channel, _) = await OpenAsync(a, member);
        await _h.Bot.OnInteractionAsync(_h.Command(a.Guild, channel, member, TicketCommands.Ticket, "close"), _ct);
        Assert.Empty(_h.Discord.In(bChannel.Id));
        var discord = await Json(await a.OwnerWeb.GetAsync($"/api/communities/{a.Key}/discord", _ct));
        Assert.Contains(discord.GetProperty("problems").EnumerateArray(), p => p.GetProperty("code").GetString() == "log_channel");
    }

    [Fact]
    public async Task A_staffer_who_loses_the_role_leaves_every_ticket_thread_but_their_own()
    {
        var s = await ConnectedAsync(mode: "thread");
        var staffId = Snowflake();
        _h.Member(s.Guild, staffId, "Sol", false, s.SupportRole);
        var (thread, _) = await OpenAsync(s, _h.Member(s.Guild, Snowflake(), "Uma"));
        var (own, _) = await OpenAsync(s, _h.Member(s.Guild, staffId, "Sol", false, s.SupportRole), "My own question");
        // Staff join a thread from its welcome's mention; here as Discord would have added them.
        _h.Discord.Channels[thread].ThreadMembers.Add(staffId);
        await _h.Bot.OnMemberChangedAsync(s.Guild, staffId, [], _ct);
        Assert.DoesNotContain(staffId, _h.Discord.Channels[thread].ThreadMembers);
        Assert.Contains(staffId, _h.Discord.Channels[own].ThreadMembers);
    }

    [Fact]
    public async Task A_member_change_the_desk_missed_during_a_restart_is_sent_again()
    {
        var s = await ConnectedAsync();
        var staffId = Snowflake();
        _h.Member(s.Guild, staffId, "Sol", false, s.SupportRole);
        var web = await _h.Host.SignedInAsync(BotHarness.Id(staffId), "Sol");
        await _h.Bot.OnMemberChangedAsync(s.Guild, staffId, [s.SupportRole], _ct);
        Assert.True((await Json(await web.GetAsync($"/api/communities/{s.Key}", _ct))).GetProperty("me").GetProperty("canAct").GetBoolean());

        _h.ServiceOutage.FailPathsContaining = "/members/facts";
        await _h.Bot.OnMemberChangedAsync(s.Guild, staffId, [], _ct);
        Assert.True((await Json(await web.GetAsync($"/api/communities/{s.Key}", _ct))).GetProperty("me").GetProperty("canAct").GetBoolean());
        _h.ServiceOutage.FailPathsContaining = null;
        await _h.Bot.RelayOnceAsync(_ct);
        Assert.False((await Json(await web.GetAsync($"/api/communities/{s.Key}", _ct))).GetProperty("me").GetProperty("canAct").GetBoolean());
    }

    [Fact]
    public async Task A_new_server_owner_takes_the_Administrator_standing_and_the_old_one_loses_it()
    {
        var s = await ConnectedAsync();
        var newOwnerId = Snowflake();
        _h.Member(s.Guild, newOwnerId, "Heir");
        // The old owner holds no Administrator role of their own: their standing was the ownership.
        _h.Discord.Members[s.Guild][s.Owner.UserId] = ("Owner", []);
        await _h.Bot.OnGuildUpdatedAsync(new BotGuild(s.Guild, "Guild", newOwnerId, null), _ct);
        var admin = await db.ScalarAsync<bool?>(
            "SELECT m.discord_admin FROM support.support_community_members m JOIN support.support_account_logins l ON l.account_id = m.account_id " +
            "WHERE l.provider = 'discord' AND l.provider_account_id = @u", ("u", BotHarness.Id(s.Owner.UserId)));
        Assert.False(admin);
    }

    [Fact]
    public async Task Thread_mode_opens_a_private_channel_instead_where_someone_not_staff_can_manage_threads()
    {
        var s = await ConnectedAsync(mode: "thread");
        var mods = Snowflake();
        _h.Discord.Roles[s.Guild][mods] = DiscordPermissions.ManageThreads | DiscordPermissions.ViewChannel;
        var (channel, _) = await OpenAsync(s, _h.Member(s.Guild, Snowflake(), "Vi"));
        Assert.Equal(DiscordChannelTypes.GuildText, _h.Discord.Channels[channel].Type);
        Assert.Contains(_h.Discord.Channels[channel].Overwrites, o => o!["id"]!.GetValue<string>() == BotHarness.Id(s.SupportRole));
        var discord = await Json(await s.OwnerWeb.GetAsync($"/api/communities/{s.Key}/discord", _ct));
        Assert.Contains(discord.GetProperty("problems").EnumerateArray(), p => p.GetProperty("code").GetString() == "thread_visibility");

        // Taken from them in that channel: threads again, and the console's note goes.
        _h.Discord.Channels[s.Panel].Overwrites.Add(new JsonObject { ["id"] = BotHarness.Id(mods), ["type"] = 0, ["allow"] = "0",
            ["deny"] = DiscordPermissions.ManageThreads.ToString(System.Globalization.CultureInfo.InvariantCulture) });
        var (thread, _) = await OpenAsync(s, _h.Member(s.Guild, Snowflake(), "Wen"), "Another one");
        Assert.Equal(DiscordChannelTypes.PrivateThread, _h.Discord.Channels[thread].Type);
    }

    [Fact]
    public async Task A_mention_in_a_relayed_reply_is_text_that_adds_or_pings_nobody()
    {
        var s = await ConnectedAsync();
        var (channel, number) = await OpenAsync(s, _h.Member(s.Guild, Snowflake(), "Xu"));
        var reply = await s.OwnerWeb.PostAsJsonAsync($"/api/helpdesk/tenants/{s.Key}/staff/tickets/{number}/messages",
            new { content = "Ask <@123456789012345678> or <@&42>.", visibility = "public", clientMessageId = Guid.NewGuid().ToString("N") }, _ct);
        Assert.Equal(HttpStatusCode.Created, reply.StatusCode);
        Assert.Equal(1, await _h.Bot.RelayOnceAsync(_ct));
        var relayed = _h.Discord.In(channel).Last(m => m.AuthorBot);
        Assert.DoesNotContain("<@", relayed.Content, StringComparison.Ordinal);
        Assert.Contains("123456789012345678", relayed.Content);
    }

    [Fact]
    public async Task A_message_the_desk_missed_while_restarting_is_recorded_with_the_next_relay_pass()
    {
        var s = await ConnectedAsync();
        var member = _h.Member(s.Guild, Snowflake(), "Yan");
        var (channel, number) = await OpenAsync(s, member);
        var first = _h.Discord.Post(channel, member.UserId, "Yan", "Said while the desk was down.");
        _h.ServiceOutage.FailPathsContaining = $"/channels/{BotHarness.Id(channel)}/messages";
        await _h.Bot.OnMessageAsync(new BotMessage(first.Id, s.Guild, channel, member, first.Content, []), _ct);
        _h.ServiceOutage.FailPathsContaining = null;
        // A later message is taken; the missed one must not be skipped because of it.
        var second = _h.Discord.Post(channel, member.UserId, "Yan", "And after.");
        await _h.Bot.OnMessageAsync(new BotMessage(second.Id, s.Guild, channel, member, second.Content, []), _ct);
        await _h.Bot.RelayOnceAsync(_ct);
        var web = await _h.Host.SignedInAsync(BotHarness.Id(member.UserId), "Yan");
        var thread = await Json(await web.GetAsync($"/api/helpdesk/tenants/{s.Key}/me/tickets/{number}/messages", _ct));
        // Each once; the missed one is recorded when the desk answers again, after the later one.
        var texts = thread.GetProperty("messages").EnumerateArray().Select(m => m.GetProperty("content").GetString()).ToArray();
        Assert.Equal(["Details here.", "And after.", "Said while the desk was down."], texts);
    }

    [Fact]
    public async Task A_thread_closed_in_Discord_and_reopened_on_the_web_comes_back_for_the_next_reply()
    {
        var s = await ConnectedAsync(mode: "thread");
        var member = _h.Member(s.Guild, Snowflake(), "Zed");
        var (thread, number) = await OpenAsync(s, member);
        await _h.Bot.OnInteractionAsync(_h.Component(s.Guild, thread, member, $"ticket:close:{number}"), _ct);
        Assert.True(_h.Discord.Channels[thread].Archived);
        var reopened = await s.OwnerWeb.PostAsJsonAsync($"/api/helpdesk/tenants/{s.Key}/staff/tickets/{number}/reopen", new { note = "One more thing." }, _ct);
        Assert.Equal(HttpStatusCode.OK, reopened.StatusCode);
        var reply = await s.OwnerWeb.PostAsJsonAsync($"/api/helpdesk/tenants/{s.Key}/staff/tickets/{number}/messages",
            new { content = "Following up.", visibility = "public", clientMessageId = Guid.NewGuid().ToString("N") }, _ct);
        Assert.Equal(HttpStatusCode.Created, reply.StatusCode);
        await _h.Bot.RelayOnceAsync(_ct);
        Assert.False(_h.Discord.Channels[thread].Archived);
        Assert.Contains(_h.Discord.In(thread), m => m.AuthorBot && m.Content.Contains("Following up.", StringComparison.Ordinal));
    }

    private static async Task AssertNotFound(Func<Task> call)
    {
        var refused = await Assert.ThrowsAsync<SupportServiceException>(call);
        Assert.Equal(404, refused.Status);
    }

    [Fact]
    public async Task Ticket_info_shows_priority_and_assignee_to_staff_only()
    {
        var s = await ConnectedAsync();
        var member = _h.Member(s.Guild, Snowflake(), "Rae");
        var staffer = _h.Member(s.Guild, Snowflake(), "Sam", false, s.SupportRole);
        var (channel, _) = await OpenAsync(s, member);
        await _h.Bot.OnInteractionAsync(_h.Command(s.Guild, channel, staffer, TicketCommands.Ticket, "assign",
            options: new() { ["user"] = new BotOption(Id: staffer.UserId, Member: staffer) }), _ct);
        Assert.Contains("is assigned to", _h.LastAnswer());

        await _h.Bot.OnInteractionAsync(_h.Command(s.Guild, channel, member, TicketCommands.Ticket, "info"), _ct);
        var asRequester = _h.LastAnswer();
        Assert.Contains("Ticket #", asRequester);
        Assert.DoesNotContain("Priority", asRequester);
        Assert.DoesNotContain("Assigned to", asRequester);
        Assert.DoesNotContain("Sam", asRequester);

        await _h.Bot.OnInteractionAsync(_h.Command(s.Guild, channel, staffer, TicketCommands.Ticket, "info"), _ct);
        Assert.Contains("Priority", _h.LastAnswer());
        Assert.Contains("Sam", _h.LastAnswer());

        // Asked with no one's facts (the bot finding a channel's ticket), the desk leaves both out.
        var bare = await _h.Support.WithTenant(s.Key).GetDiscordChannelAsync(channel, _ct);
        Assert.Equal("", bare!.Priority);
        Assert.Null(bare.AssigneeName);
    }

    [Fact]
    public async Task A_member_without_the_support_role_is_not_assigned_a_ticket_and_one_with_it_is()
    {
        var s = await ConnectedAsync();
        var member = _h.Member(s.Guild, Snowflake(), "Rae");
        var bystander = _h.Member(s.Guild, Snowflake(), "Bo");
        var staffer = _h.Member(s.Guild, Snowflake(), "Sam", false, s.SupportRole);
        var (channel, number) = await OpenAsync(s, member);
        async Task<JsonValueKind> AssigneeAsync() =>
            (await Json(await s.OwnerWeb.GetAsync($"/api/helpdesk/tenants/{s.Key}/staff/tickets/{number}", _ct))).GetProperty("assignee").ValueKind;

        await _h.Bot.OnInteractionAsync(_h.Command(s.Guild, channel, s.Owner, TicketCommands.Ticket, "assign",
            options: new() { ["user"] = new BotOption(Id: bystander.UserId, Member: bystander) }), _ct);
        Assert.DoesNotContain("is assigned to", _h.LastAnswer());
        Assert.Equal(JsonValueKind.Null, await AssigneeAsync());

        await _h.Bot.OnInteractionAsync(_h.Command(s.Guild, channel, s.Owner, TicketCommands.Ticket, "assign",
            options: new() { ["user"] = new BotOption(Id: staffer.UserId, Member: staffer) }), _ct);
        Assert.Contains("is assigned to", _h.LastAnswer());
        Assert.NotEqual(JsonValueKind.Null, await AssigneeAsync());
    }

    [Fact]
    public async Task The_bot_connects_only_on_its_own_applications_token_and_waits_out_Discord_not_answering()
    {
        var rest = new DiscordRest(new HttpClient(_h.Discord) { BaseAddress = new Uri(FakeDiscordApi.ApiBase) }, new HttpClient(_h.Discord), "bot-token");
        var waits = new List<TimeSpan>();
        Task Delay(TimeSpan wait, CancellationToken ct)
        {
            waits.Add(wait);
            // Discord answers again after the second wait.
            if (waits.Count == 2) _h.Discord.TokenApplication = StandaloneHost.BotApplication;
            return Task.CompletedTask;
        }

        _h.Discord.TokenApplication = StandaloneHost.BotApplication + 1;
        Assert.False(await TicketBotHost.ConfirmApplicationAsync(rest, StandaloneHost.BotApplication, _h.Log, Delay, _ct));
        Assert.Contains(_h.Log.Lines, l => l.StartsWith("warn The ticket bot isn't connecting: its token belongs to", StringComparison.Ordinal));
        Assert.Empty(waits);

        _h.Discord.TokenApplication = null;
        Assert.True(await TicketBotHost.ConfirmApplicationAsync(rest, StandaloneHost.BotApplication, _h.Log, Delay, _ct));
        Assert.Equal([TimeSpan.FromSeconds(15), TimeSpan.FromSeconds(30)], waits);
        Assert.Null(_h.Discord.RegisteredCommands);
    }
}
