using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Nodes;
using AgentSupport.Core.Tests.Database;
using AgentSupport.Discord;
using Xunit;
using static AgentSupport.Api.Tests.Bot.BotHarness;

namespace AgentSupport.Api.Tests.Bot;

/// <summary>
/// The Ticket Bot's whole life on one server, as people meet it: the bot joins and says how to connect it, the desk's owner
/// runs /ticket-setup, staff post the panel, a member opens a ticket from it into a private channel only they, the staff
/// role and the bot see, messages go both ways once each, staff by Discord role are staff on the web too, and a close
/// puts the transcript (with no internal note) in the log channel and the portal, and removes the channel.
/// </summary>
[Trait("Category", "RequiresPostgres")]
public sealed class TicketBotFlowTests(SupportDatabaseFixture db) : IClassFixture<SupportDatabaseFixture>, IAsyncLifetime
{
    private readonly BotHarness _h = new(db);
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync() => await _h.DisposeAsync();

    [Fact]
    public async Task Panel_open_channel_permissions_relay_both_ways_staff_role_close_and_transcript()
    {
        var ownerId = Snowflake();
        await _h.OwnerAsync(ownerId);
        var (guild, adminRole, supportRole) = _h.Server(ownerId);
        var system = _h.Discord.AddChannel(guild, name: "general");
        var category = _h.Discord.AddChannel(guild, DiscordChannelTypes.GuildCategory, "Tickets");
        var log = _h.Discord.AddChannel(guild, name: "ticket-log");
        var panelChannel = _h.Discord.AddChannel(guild, name: "help");

        // The bot joins a server that isn't a community yet: one welcome, saying how to connect it.
        await _h.Bot.OnGuildAvailableAsync(new BotGuild(guild, "Lantern Club", ownerId, system.Id), joined: true, _ct);
        Assert.Contains("/ticket-setup config", Assert.Single(_h.Discord.In(system.Id)).Content);

        // The desk's owner connects it and sets it up from Discord.
        var owner = _h.Member(guild, ownerId, "Owner", admin: true, adminRole);
        await _h.Bot.OnInteractionAsync(_h.Command(guild, system.Id, owner, TicketCommands.Setup, "config", options: new()
        {
            ["ticket-category"] = new BotOption(Id: category.Id),
            ["log-channel"] = new BotOption(Id: log.Id),
            ["support-role"] = new BotOption(Id: supportRole),
        }), _ct);
        Assert.StartsWith("Saved.", _h.LastAnswer());
        Assert.Contains(_h.Discord.In(log.Id), m => m.Body["embeds"]![0]!["title"]!.GetValue<string>() == "Ticket log connected");
        await _h.Bot.OnInteractionAsync(_h.Command(guild, system.Id, owner, TicketCommands.Setup, "add", "category",
            new() { ["name"] = new BotOption("Billing") }), _ct);
        Assert.Contains("Billing", _h.LastAnswer());

        // Staff post the panel.
        await _h.Bot.OnInteractionAsync(_h.Command(guild, panelChannel.Id, owner, TicketCommands.Panel, null), _ct);
        var panel = Assert.Single(_h.Discord.In(panelChannel.Id));
        Assert.Equal("ticket:open", panel.Body["components"]![0]!["components"]![0]!["custom_id"]!.GetValue<string>());

        // A member: the button offers the categories, the category opens the form, the form opens the ticket.
        var memberId = Snowflake();
        var member = _h.Member(guild, memberId, "Mira");
        var click = _h.Component(guild, panelChannel.Id, member, "ticket:open");
        await _h.Bot.OnInteractionAsync(click, _ct);
        var menu = _h.ResponseTo(click.Id)["data"]!["components"]![0]!["components"]![0]!;
        Assert.Equal("ticket:category", menu["custom_id"]!.GetValue<string>());
        var billing = menu["options"]![0]!["value"]!.GetValue<string>();
        var pick = _h.Component(guild, panelChannel.Id, member, "ticket:category", billing);
        await _h.Bot.OnInteractionAsync(pick, _ct);
        Assert.Equal(9, _h.ResponseTo(pick.Id)["type"]!.GetValue<int>());
        Assert.Equal("ticket:modal:" + billing, _h.ResponseTo(pick.Id)["data"]!["custom_id"]!.GetValue<string>());
        await _h.Bot.OnInteractionAsync(_h.Modal(guild, panelChannel.Id, member, "ticket:modal:" + billing, "Refund for March", "I was charged twice."), _ct);
        Assert.Contains("is open", _h.LastAnswer());

        // The channel: in the ticket category, nobody sees it but the member, the staff role and the bot.
        var channel = Assert.Single(_h.Discord.Channels.Values, c => c.ParentId == category.Id);
        Assert.StartsWith("ticket-", channel.CurrentName);
        var overwrites = channel.Overwrites.Select(o => (Id: ulong.Parse(o!["id"]!.GetValue<string>()), Allow: ulong.Parse(o["allow"]!.GetValue<string>()),
            Deny: ulong.Parse(o["deny"]!.GetValue<string>()))).ToDictionary(o => o.Id);
        Assert.NotEqual(0UL, overwrites[guild].Deny & DiscordPermissions.ViewChannel);
        Assert.NotEqual(0UL, overwrites[memberId].Allow & DiscordPermissions.ViewChannel);
        Assert.NotEqual(0UL, overwrites[supportRole].Allow & DiscordPermissions.ViewChannel);
        Assert.NotEqual(0UL, overwrites[BotUser].Allow & DiscordPermissions.ManageChannels);
        Assert.Equal(4, overwrites.Count);

        // The welcome pings the member only; the log has the open.
        var welcome = _h.Discord.In(channel.Id).First();
        Assert.Equal(BotHarness.Id(memberId), welcome.Body["allowed_mentions"]!["users"]![0]!.GetValue<string>());
        Assert.Empty(welcome.Body["allowed_mentions"]!["parse"]!.AsArray());
        Assert.Contains(_h.Discord.In(log.Id), m => m.Body["embeds"]![0]!["title"]!.GetValue<string>() == "Ticket opened");

        // The member writes in the channel; it is the ticket's, once.
        var said = _h.Discord.Post(channel.Id, memberId, "Mira", "Order #4411, both on the 3rd.");
        var asMessage = new BotMessage(said.Id, guild, channel.Id, member, said.Content, []);
        await _h.Bot.OnMessageAsync(asMessage, _ct);
        await _h.Bot.OnMessageAsync(asMessage, _ct);

        // On the web: the member signs in with Discord and finds the same ticket with both messages.
        var key = (await Json(await _h.Host.SignedInAsync(BotHarness.Id(ownerId), "Owner").ContinueWith(t => t.Result.GetAsync("/api/instance/communities", _ct)).Unwrap()))[0].GetProperty("key").GetString()!;
        var web = await _h.Host.SignedInAsync(BotHarness.Id(memberId), "Mira");
        var mine = await Json(await web.GetAsync($"/api/helpdesk/tenants/{key}/me/tickets", _ct));
        var number = mine.GetProperty("items")[0].GetProperty("number").GetInt64();
        var thread = await Json(await web.GetAsync($"/api/helpdesk/tenants/{key}/me/tickets/{number}/messages", _ct));
        var texts = thread.GetProperty("messages").EnumerateArray().Select(m => m.GetProperty("content").GetString()).ToArray();
        Assert.Equal(["I was charged twice.", "Order #4411, both on the 3rd."], texts);

        // A member with the support role: their message is staff's, and the web desk counts them as staff too (D-12).
        var staffId = Snowflake();
        var staff = _h.Member(guild, staffId, "Sol", false, supportRole);
        var staffSaid = _h.Discord.Post(channel.Id, staffId, "Sol", "Looking into it now.", [supportRole]);
        await _h.Bot.OnMessageAsync(new BotMessage(staffSaid.Id, guild, channel.Id, staff, staffSaid.Content, []), _ct);
        var staffWeb = await _h.Host.SignedInAsync(BotHarness.Id(staffId), "Sol");
        var standing = await Json(await staffWeb.GetAsync($"/api/communities/{key}", _ct));
        Assert.True(standing.GetProperty("me").GetProperty("canAct").GetBoolean());

        // Staff reply on the web, and write an internal note; the reply reaches the channel once, labelled, pinging nobody.
        var reply = await staffWeb.PostAsJsonAsync($"/api/helpdesk/tenants/{key}/staff/tickets/{number}/messages",
            new { content = "Refunded @everyone — you'll see it in 3 days.", visibility = "public", clientMessageId = Guid.NewGuid().ToString("N") }, _ct);
        Assert.Equal(HttpStatusCode.Created, reply.StatusCode);
        var note = await staffWeb.PostAsJsonAsync($"/api/helpdesk/tenants/{key}/staff/tickets/{number}/messages",
            new { content = "SECRET NOTE: card ending 0042", visibility = "internal", clientMessageId = Guid.NewGuid().ToString("N") }, _ct);
        Assert.Equal(HttpStatusCode.Created, note.StatusCode);
        Assert.Equal(1, await _h.Bot.RelayOnceAsync(_ct));
        Assert.Equal(0, await _h.Bot.RelayOnceAsync(_ct));
        var relayed = _h.Discord.In(channel.Id).Single(m => m.AuthorBot && m.Content.Contains("Refunded", StringComparison.Ordinal));
        Assert.StartsWith("**Sol** · Staff\n", relayed.Content);
        Assert.Empty(relayed.Body["allowed_mentions"]!["parse"]!.AsArray());
        Assert.True(relayed.Body["enforce_nonce"]!.GetValue<bool>());
        Assert.DoesNotContain(_h.Discord.In(channel.Id), m => m.Content.Contains("SECRET NOTE", StringComparison.Ordinal));

        // The member closes it in Discord: the log gets the close and the transcript; the channel goes.
        await _h.Bot.OnInteractionAsync(_h.Command(guild, channel.Id, member, TicketCommands.Ticket, "close", options: new() { ["reason"] = new BotOption("Sorted, thanks") }), _ct);
        Assert.Contains("is closed", _h.LastAnswer());
        Assert.Contains(channel.Id, _h.Discord.DeletedChannels);
        var closed = _h.Discord.In(log.Id).Single(m => m.Body["embeds"]?[0]?["title"]?.GetValue<string>() == "Ticket closed");
        var transcript = Encoding.UTF8.GetString(Assert.Single(closed.Files).Bytes);
        Assert.Contains("Order #4411", transcript);
        Assert.Contains("Refunded", transcript);
        Assert.DoesNotContain("SECRET NOTE", transcript);
        // The gateway then announces the deletion: the ticket is closed already and the close isn't logged twice.
        await _h.Bot.OnChannelDeletedAsync(guild, channel.Id, _ct);
        Assert.Single(_h.Discord.In(log.Id), m => m.Body["embeds"]?[0]?["title"]?.GetValue<string>() == "Ticket closed");

        // The same transcript is the member's to download from the portal, without the note.
        var download = await web.GetAsync($"/api/helpdesk/tenants/{key}/me/tickets/{number}/transcript", _ct);
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        Assert.Equal("text/plain", download.Content.Headers.ContentType!.MediaType);
        var text = await download.Content.ReadAsStringAsync(_ct);
        Assert.Contains("Order #4411", text);
        Assert.DoesNotContain("SECRET NOTE", text);
        Assert.Equal("closed", (await Json(await web.GetAsync($"/api/helpdesk/tenants/{key}/me/tickets/{number}", _ct))).GetProperty("status").GetString());
    }
}
