using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using AgentSupport.Client;
using AgentSupport.Client.Wire;

namespace AgentSupport.Discord;

public sealed partial class TicketBot
{
    private const string NotConnected =
        "This server isn't connected to a desk yet. The desk's owner connects it by running `/ticket-setup config` here, or adds it in the console.";

    /// <summary>
    /// A slash command, a button, a select menu or a modal. Discord gives three seconds to answer: anything that waits on the
    /// service or makes a channel answers "thinking" first (only the sender sees it) and then edits it with the outcome.
    /// </summary>
    public async Task OnInteractionAsync(BotInteraction i, CancellationToken ct)
    {
        if (_communities.TryGetValue(i.GuildId, out var known)) NoteStaff(known, i.Member);
        try
        {
            switch (i.Kind)
            {
                case BotInteractionKind.Command when i.CommandName == TicketCommands.Ticket:
                    await TicketCommandAsync(i, ct);
                    break;
                case BotInteractionKind.Command when i.CommandName == TicketCommands.Panel:
                    await PanelCommandAsync(i, ct);
                    break;
                case BotInteractionKind.Command when i.CommandName == TicketCommands.Setup:
                    await SetupCommandAsync(i, ct);
                    break;
                case BotInteractionKind.Component when i.CustomId == "ticket:open":
                    await PanelButtonAsync(i, ct);
                    break;
                case BotInteractionKind.Component when i.CustomId == "ticket:category":
                    await RespondAsync(i, Modal(i.Values is { Count: > 0 } v && Guid.TryParse(v[0], out var picked) ? picked : null), ct);
                    break;
                case BotInteractionKind.Component when i.CustomId?.StartsWith("ticket:close:", StringComparison.Ordinal) == true:
                {
                    await DeferAsync(i, ct);
                    if (!long.TryParse(i.CustomId["ticket:close:".Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var number)) break;
                    var (answer, channel) = await CloseAsync(i, number, null, ct);
                    await AnswerAsync(i, answer, ct);
                    if (channel is { } c && _communities.TryGetValue(i.GuildId, out var closed)) await RemoveTicketChannelAsync(closed, c, ct);
                    break;
                }
                case BotInteractionKind.ModalSubmit when i.CustomId?.StartsWith("ticket:modal", StringComparison.Ordinal) == true:
                {
                    await DeferAsync(i, ct);
                    Guid? category = i.CustomId.Length > "ticket:modal:".Length && Guid.TryParse(i.CustomId["ticket:modal:".Length..], out var c) ? c : null;
                    await AnswerAsync(i, await OpenAsync(i, i.Field("subject") ?? "", i.Field("message"), category, ct), ct);
                    break;
                }
            }
        }
        catch (Exception ex) when (ex is DiscordRestException or DiscordNoAnswerException)
        {
            _log.Warning($"Couldn't answer an interaction ({i.CommandName ?? i.CustomId}) in server {i.GuildId}.", ex);
        }
    }

    // ---- /ticket ----

    private async Task TicketCommandAsync(BotInteraction i, CancellationToken ct)
    {
        await DeferAsync(i, ct);
        if (await CommunityForAsync(i, ct) is not { } community)
        {
            await AnswerAsync(i, NotConnected, ct);
            return;
        }
        ulong? closedChannel = null;
        var answer = i.Subcommand switch
        {
            "open" => await OpenAsync(i, i.Text("subject") ?? "", i.Text("message"), await CategoryByNameAsync(community, i.Text("category"), ct), ct),
            "close" => await InTicketAsync(i, community, async number =>
            {
                var (answer, channel) = await CloseAsync(i, number, i.Text("reason"), ct);
                closedChannel = channel;
                return answer;
            }, ct),
            "reopen" => await ReopenAsync(i, community, i.Option("number")?.Integer ?? 0, i.Text("reason"), ct),
            "assign" => await InTicketAsync(i, community, number => AssignAsync(i, community, number, ct), ct),
            "status" => await InTicketAsync(i, community, number => ActAsync(i, community, number,
                new DiscordTicketActionRequest(null, "status", Facts(i.GuildId, i.Member), Status: i.Text("status")),
                t => $"Ticket **#{t.Number}** is now **{StatusName(t.Status)}**.", ct), ct),
            "note" => await InTicketAsync(i, community, number => ActAsync(i, community, number,
                new DiscordTicketActionRequest(null, "note", Facts(i.GuildId, i.Member), Content: i.Text("message")),
                t => $"Internal note added to ticket **#{t.Number}**. Only staff see it.", ct), ct),
            "info" => await InfoAsync(i, community, ct),
            "list" => await ListAsync(i, community, ct),
            _ => "That command isn't known here.",
        };
        await AnswerAsync(i, answer, ct);
        // The channel goes after the answer: an answer edited into a deleted channel would be lost.
        if (closedChannel is { } c) await RemoveTicketChannelAsync(community, c, ct);
    }

    private async Task<string> InTicketAsync(BotInteraction i, Community community, Func<long, Task<string>> act, CancellationToken ct)
    {
        if (_ticketChannels.TryGetValue(i.ChannelId, out var t) && t.GuildId == i.GuildId) return await act(t.Number);
        var info = await community.Client.GetDiscordChannelAsync(i.ChannelId, ct);
        if (info is null) return "Use this inside a ticket's channel.";
        _ticketChannels[i.ChannelId] = new TicketChannel(i.GuildId, info.Number, community.Threads);
        return await act(info.Number);
    }

    private async Task<string> ActAsync(BotInteraction i, Community community, long number, DiscordTicketActionRequest request,
        Func<DiscordTicket, string> said, CancellationToken ct)
    {
        try
        {
            return said(await community.Client.ActOnDiscordTicketAsync(number, request, ct));
        }
        catch (SupportServiceException refused)
        {
            return Refusal(refused);
        }
    }

    private async Task<string> AssignAsync(BotInteraction i, Community community, long number, CancellationToken ct)
    {
        if (i.Option("user") is not { Id: { } user } option) return "Pick who works the ticket.";
        var seen = option.Member is { } m ? new DiscordMemberFact(user, m.IsAdministrator, m.RoleIds) : null;
        return await ActAsync(i, community, number,
            new DiscordTicketActionRequest(null, "assign", Facts(i.GuildId, i.Member), AssigneeDiscordUserId: user, AssigneeFacts: seen),
            t => $"Ticket **#{t.Number}** is assigned to **{TicketText.Escape(t.AssigneeName ?? option.Member?.DisplayName ?? "them")}**.", ct);
    }

    private async Task<string> InfoAsync(BotInteraction i, Community community, CancellationToken ct)
    {
        // As the member asking: priority and the assignee are shown to staff only.
        var info = await community.Client.GetDiscordChannelAsync(i.ChannelId, Facts(i.GuildId, i.Member), ct);
        if (info is null) return "Use this inside a ticket's channel.";
        var url = community.TicketUrl(info.Number);
        // The desk sends a priority only to staff; without one, priority and assignee aren't this person's to see.
        var staffView = info.Priority is { Length: > 0 };
        var priority = staffView ? $" · **Priority:** {Cap(info.Priority)}" : "";
        var assignee = staffView ? $" · **Assigned to:** {TicketText.Escape(info.AssigneeName ?? "Nobody yet")}" : "";
        return $"""
            **Ticket #{info.Number}**: {TicketText.Escape(info.Subject)}
            **Status:** {StatusName(info.Status)}{priority}
            **Category:** {TicketText.Escape(info.CategoryName ?? "None")}{assignee}
            **Opened:** {info.CreatedAt.ToUniversalTime().ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture)}{(url is null ? "" : "\n" + url)}
            """;
    }

    private async Task<string> ListAsync(BotInteraction i, Community community, CancellationToken ct)
    {
        try
        {
            var page = await community.Client.ListDiscordTicketsAsync(null, Facts(i.GuildId, i.Member), i.Text("status"), null, ct);
            if (page.Items.Count == 0) return "No tickets here.";
            var lines = new StringBuilder();
            foreach (var t in page.Items.Take(15))
                lines.Append(CultureInfo.InvariantCulture, $"`#{t.Number}` **{TicketText.Escape(t.Subject)}** · {StatusName(t.Status)}")
                    .Append(t.ChannelId is { } channel ? $" · <#{DiscordRest.Id(channel)}>" : "").Append('\n');
            if (page.Items.Count > 15 || page.NextCursor is not null) lines.Append(community.Resolution.PortalUrl is { } portal ? $"More on the web: {portal}" : "More on the web desk.");
            return lines.ToString();
        }
        catch (SupportServiceException refused)
        {
            return Refusal(refused);
        }
    }

    // ---- opening ----

    private async Task PanelButtonAsync(BotInteraction i, CancellationToken ct)
    {
        if (!_communities.TryGetValue(i.GuildId, out var community))
        {
            await RespondAsync(i, TicketText.Ephemeral(NotConnected), ct);
            return;
        }
        IReadOnlyList<DiscordCategory> categories;
        try
        {
            categories = await community.Client.ListDiscordCategoriesAsync(ct);
        }
        catch (SupportServiceException)
        {
            await RespondAsync(i, TicketText.Ephemeral(Unreachable(community)), ct);
            return;
        }
        if (categories.Count == 0)
        {
            await RespondAsync(i, Modal(null), ct);
            return;
        }
        var options = new JsonArray(categories.Take(25).Select(c => (JsonNode)new JsonObject
        {
            ["label"] = TicketText.Cut((c.Emoji is { Length: > 0 } e ? e + " " : "") + c.Name, 100),
            ["value"] = c.Id.ToString("D"),
            ["description"] = TicketText.Cut(c.Description is { Length: > 0 } d ? d : c.Name, 100),
        }).ToArray());
        await RespondAsync(i, new JsonObject
        {
            ["type"] = 4,
            ["data"] = new JsonObject
            {
                ["flags"] = 64,
                ["content"] = "What is it about?",
                ["allowed_mentions"] = TicketText.NoMentions(),
                ["components"] = new JsonArray(new JsonObject
                {
                    ["type"] = 1,
                    ["components"] = new JsonArray(new JsonObject
                    {
                        ["type"] = 3, ["custom_id"] = "ticket:category", ["placeholder"] = "Pick a category", ["min_values"] = 1, ["max_values"] = 1,
                        ["options"] = options,
                    }),
                }),
            },
        }, ct);
    }

    private static JsonObject Modal(Guid? category) => new()
    {
        ["type"] = 9,
        ["data"] = new JsonObject
        {
            ["custom_id"] = category is { } c ? $"ticket:modal:{c:D}" : "ticket:modal",
            ["title"] = "Open a ticket",
            ["components"] = new JsonArray(
                new JsonObject
                {
                    ["type"] = 1,
                    ["components"] = new JsonArray(new JsonObject
                    {
                        ["type"] = 4, ["custom_id"] = "subject", ["label"] = "Subject", ["style"] = 1, ["min_length"] = 3, ["max_length"] = 200,
                        ["required"] = true, ["placeholder"] = "What it's about, in a line",
                    }),
                },
                new JsonObject
                {
                    ["type"] = 1,
                    ["components"] = new JsonArray(new JsonObject
                    {
                        ["type"] = 4, ["custom_id"] = "message", ["label"] = "Message", ["style"] = 2, ["max_length"] = 2000,
                        ["required"] = false, ["placeholder"] = "Tell us more (optional)",
                    }),
                }),
        },
    };

    private async Task<Guid?> CategoryByNameAsync(Community community, string? name, CancellationToken ct)
    {
        if (name is null) return null;
        try
        {
            var categories = await community.Client.ListDiscordCategoriesAsync(ct);
            return categories.FirstOrDefault(c => string.Equals(c.Name.Trim(), name.Trim(), StringComparison.OrdinalIgnoreCase))?.Id;
        }
        catch (SupportServiceException)
        {
            return null;
        }
    }

    /// <summary>
    /// Opens a ticket: a private channel (or a private thread, D-27) only the requester, the staff roles and the bot see,
    /// bound to a new ticket, with the welcome, and logged. When the service refuses (the open-ticket cap, say), the channel
    /// it was made for goes again and the person reads why.
    /// </summary>
    internal async Task<string> OpenAsync(BotInteraction i, string subject, string? content, Guid? category, CancellationToken ct)
    {
        subject = subject.Trim();
        if (subject.Length < 3) return "A ticket needs a subject of at least 3 characters.";
        // Fresh settings: the console may have changed them since the bot last read them.
        if (await ResolveAsync(i.GuildId, ct) is not { } community) return NotConnected;
        var settings = community.Settings;
        var staffRoles = new[] { settings?.SupportRoleId, settings?.AdminRoleId }.OfType<ulong>().Distinct().ToArray();

        ulong channel;
        bool thread = community.Threads && await ThreadsArePrivateAsync(community, i.ChannelId, ct);
        try
        {
            channel = thread
                ? await _discord.CreatePrivateThreadAsync(i.ChannelId, TicketText.Cut("ticket " + subject, 100), ct)
                : await CreateTicketChannelAsync(community, i.Member.UserId, subject, staffRoles, ct);
            if (thread) await _discord.AddThreadMemberAsync(channel, i.Member.UserId, ct);
        }
        catch (DiscordRestException refused) when (refused.Refused)
        {
            await ProblemAsync(i.GuildId, "ticket_channels", thread
                ? "The bot can't make private threads where the panel is. Give it Create Private Threads, Manage Threads and Send Messages in Threads there."
                : "The bot can't make ticket channels. Give it Manage Channels and Manage Roles (and access to the ticket category).", ct);
            return "The bot isn't allowed to make your ticket's channel here; the server's staff have been told. " + Portal(community);
        }
        catch (DiscordNoAnswerException)
        {
            return "Discord didn't answer, so no ticket was opened. Try again in a moment.";
        }
        catch (DiscordRestException refused)
        {
            // Discord refused the channel itself (a category at its 50-channel limit, a thread asked for inside a thread):
            // answered, and said in the console with Discord's own words.
            await ProblemAsync(i.GuildId, "ticket_channels", TicketText.Cut($"Discord refused a ticket's channel: {refused.Message}", 300), ct);
            return "Discord didn't let the bot make your ticket's channel here. " + Portal(community);
        }
        await ProblemAsync(i.GuildId, "ticket_channels", null, ct);

        DiscordTicket ticket;
        try
        {
            ticket = await community.Client.OpenDiscordTicketAsync(new DiscordOpenTicketRequest(
                null, subject, i.GuildId, channel, _options.ApplicationId, Facts(i.GuildId, i.Member), category, content), ct);
        }
        catch (SupportServiceException refused)
        {
            await DeleteQuietlyAsync(channel, ct);
            return refused is SupportServiceUnavailableException ? Unreachable(community) : Refusal(refused);
        }
        _ticketChannels[channel] = new TicketChannel(i.GuildId, ticket.Number, thread);
        try
        {
            // Named by its number once it has one.
            await _discord.ModifyChannelAsync(channel, new JsonObject { ["name"] = thread
                ? TicketText.Cut($"#{ticket.Number.ToString(CultureInfo.InvariantCulture)} {subject}", 100)
                : TicketText.ChannelName(ticket.Number, subject) }, ct);
        }
        catch (Exception ex) when (ex is DiscordRestException or DiscordNoAnswerException)
        {
            _log.Info($"Ticket #{ticket.Number}'s channel kept its first name: {ex.Message}");
        }

        var url = community.TicketUrl(ticket.Number);
        try
        {
            // In a thread, mentioning the staff roles is what adds them to it; in a channel their overwrite already lets them in.
            await _discord.SendMessageAsync(channel, TicketText.Welcome(ticket.Number, subject, content, settings?.WelcomeMessage, url, i.Member.UserId,
                thread ? staffRoles : []), null, ct);
        }
        catch (Exception ex) when (ex is DiscordRestException or DiscordNoAnswerException)
        {
            _log.Warning($"Ticket #{ticket.Number}'s welcome wasn't posted.", ex);
        }
        await LogAsync(community, TicketText.Log("Ticket opened",
            $"**#{ticket.Number}** · {TicketText.Escape(subject)}\nOpened by <@{DiscordRest.Id(i.Member.UserId)}> in <#{DiscordRest.Id(channel)}>", TicketText.Green), null, ct);
        return $"Your ticket **#{ticket.Number}** is open: <#{DiscordRest.Id(channel)}>";
    }

    /// <summary>
    /// Whether a private thread under <paramref name="parent"/> would be seen only by its members, staff and Administrators.
    /// Discord shows every private thread to whoever has Manage Threads in its channel: when someone else does (a role that
    /// isn't staff, or @everyone, or a member's own overwrite), the ticket gets a private channel instead, and the console
    /// says why, so a ticket is never opened where others can read it.
    /// </summary>
    internal async Task<bool> ThreadsArePrivateAsync(Community community, ulong parent, CancellationToken ct)
    {
        try
        {
            var channel = await _discord.GetChannelAsync(parent, ct);
            var roles = await _discord.RolesAsync(community.GuildId, ct);
            var staff = StaffRoles(community).ToHashSet();
            // The bot's own role has Manage Threads (it asks for it): it is the bot, not a reader.
            foreach (var (role, botUser) in await _discord.BotRolesAsync(community.GuildId, ct))
                if (botUser == _options.BotUserId || botUser == _options.ApplicationId) staff.Add(role);
            var everyone = roles.GetValueOrDefault(community.GuildId);
            var overwrites = channel?.Overwrites ?? [];
            var everyoneOverwrite = overwrites.FirstOrDefault(o => o.Type == 0 && o.Id == community.GuildId);
            ulong Effective(ulong rolePermissions, ulong roleId)
            {
                var bits = everyone | rolePermissions;
                if ((bits & DiscordPermissions.Administrator) != 0) return ulong.MaxValue;
                bits = (bits & ~everyoneOverwrite.Deny) | everyoneOverwrite.Allow;
                if (roleId != community.GuildId && overwrites.FirstOrDefault(o => o.Type == 0 && o.Id == roleId) is { Id: > 0 } own)
                    bits = (bits & ~own.Deny) | own.Allow;
                return bits;
            }
            const ulong reads = DiscordPermissions.ManageThreads | DiscordPermissions.ViewChannel;
            var exposed = roles.Any(r => !staff.Contains(r.Key) && (r.Value & DiscordPermissions.Administrator) == 0
                                         && (Effective(r.Value, r.Key) & reads) == reads)
                          || overwrites.Any(o => o.Type == 1 && o.Id != _options.BotUserId && (o.Allow & DiscordPermissions.ManageThreads) != 0);
            await ProblemAsync(community.GuildId, "thread_visibility", exposed
                ? "Someone who isn't staff can manage threads where the panel is, and could read every ticket thread there, so tickets there are private channels instead. Take Manage Threads from them in that channel, or use channels."
                : null, ct);
            return !exposed;
        }
        catch (Exception ex) when (ex is DiscordRestException or DiscordNoAnswerException)
        {
            // Unknown: a private channel, whose overwrites the bot writes itself.
            _log.Info($"Couldn't check who sees threads in {parent}: {ex.Message}");
            return false;
        }
    }

    private async Task<ulong> CreateTicketChannelAsync(Community community, ulong requester, string subject, IReadOnlyList<ulong> staffRoles, CancellationToken ct)
    {
        var settings = community.Settings;
        ulong? parent = null;
        if (settings?.TicketChannelCategoryId is { } category)
        {
            var c = await _discord.GetChannelAsync(category, ct);
            if (c is { Type: DiscordChannelTypes.GuildCategory } && c.GuildId == community.GuildId)
            {
                parent = category;
                await ProblemAsync(community.GuildId, "ticket_category", null, ct);
            }
            else
            {
                await ProblemAsync(community.GuildId, "ticket_category",
                    "The channel category set for tickets no longer exists, so new ticket channels go at the top of the server. Set another with /ticket-setup config or in the console.", ct);
            }
        }
        var overwrites = new JsonArray
        {
            // Nobody sees a ticket's channel by default (the server's @everyone role has the server's own id).
            Overwrite(community.GuildId, 0, 0, DiscordPermissions.ViewChannel),
            Overwrite(requester, 1, DiscordPermissions.TicketMember, 0),
            Overwrite(_options.BotUserId, 1, DiscordPermissions.TicketBot, 0),
        };
        foreach (var role in staffRoles)
            overwrites.Add(Overwrite(role, 0, role == settings?.AdminRoleId ? DiscordPermissions.TicketMember | DiscordPermissions.ManageMessages : DiscordPermissions.TicketMember, 0));
        var body = new JsonObject
        {
            ["name"] = TicketText.ChannelName(null, subject),
            ["type"] = DiscordChannelTypes.GuildText,
            ["topic"] = TicketText.Cut("Support ticket: " + subject, 1024),
            ["permission_overwrites"] = overwrites,
        };
        if (parent is { } p) body["parent_id"] = DiscordRest.Id(p);
        var channel = await _discord.CreateChannelAsync(community.GuildId, body, ct);
        return channel;
    }

    private static JsonObject Overwrite(ulong id, int type, ulong allow, ulong deny) => new()
    {
        ["id"] = DiscordRest.Id(id),
        ["type"] = type,
        ["allow"] = allow.ToString(CultureInfo.InvariantCulture),
        ["deny"] = deny.ToString(CultureInfo.InvariantCulture),
    };

    // ---- closing and reopening ----

    /// <summary>Closes the ticket as the member (its requester, or staff); then the log, the transcript, and the channel goes.</summary>
    /// <returns>The answer, and the ticket's channel the caller removes once the answer is shown.</returns>
    internal async Task<(string Answer, ulong? Channel)> CloseAsync(BotInteraction i, long number, string? reason, CancellationToken ct)
    {
        if (!_communities.TryGetValue(i.GuildId, out var community)) return (NotConnected, null);
        DiscordTicket ticket;
        try
        {
            ticket = await community.Client.ActOnDiscordTicketAsync(number,
                new DiscordTicketActionRequest(null, "close", Facts(i.GuildId, i.Member), Reason: reason), ct);
        }
        catch (SupportServiceException refused)
        {
            return (refused.Status == 403 ? "Only the person who opened this ticket, or staff, can close it." : Refusal(refused), null);
        }
        var by = $"Closed by <@{DiscordRest.Id(i.Member.UserId)}>" + (reason is { Length: > 0 } r ? $"\nReason: {TicketText.Escape(r)}" : "");
        await LogCloseAsync(community, number, "Ticket closed", by, ct);
        return ($"Ticket **#{number}** is closed.", ticket.ChannelId);
    }

    /// <summary>
    /// A closed ticket's channel: a channel shows a closing notice and is deleted; a thread is locked and archived, so its
    /// history stays in Discord too. Either way the transcript is already in the log channel.
    /// </summary>
    internal async Task RemoveTicketChannelAsync(Community community, ulong channel, CancellationToken ct)
    {
        var thread = _ticketChannels.TryGetValue(channel, out var t) ? t.IsThread : community.Threads;
        try
        {
            await _discord.SendMessageAsync(channel, TicketText.Plain(thread
                ? "This ticket is closed. Its transcript is in the server's ticket log, and it stays on the web desk."
                : "This ticket is closed. This channel is removed in a few seconds; the ticket stays on the web desk."), null, ct);
        }
        catch (Exception ex) when (ex is DiscordRestException or DiscordNoAnswerException)
        {
            _log.Info($"The closing notice in {channel} wasn't posted: {ex.Message}");
        }
        if (thread)
        {
            await _discord.ModifyChannelAsync(channel, new JsonObject { ["archived"] = true, ["locked"] = true }, ct);
            return;
        }
        _closingByBot[channel] = 0;
        if (_options.CloseDelay > TimeSpan.Zero) await Task.Delay(_options.CloseDelay, ct);
        await _discord.DeleteChannelAsync(channel, ct);
    }

    /// <summary>Reopens a closed ticket (staff) and gives it its channel back: the thread unarchived, or a new channel.</summary>
    private async Task<string> ReopenAsync(BotInteraction i, Community community, long number, string? reason, CancellationToken ct)
    {
        if (number <= 0) return "Name the ticket's number.";
        DiscordTicket ticket;
        try
        {
            ticket = await community.Client.ActOnDiscordTicketAsync(number,
                new DiscordTicketActionRequest(null, "reopen", Facts(i.GuildId, i.Member), Reason: reason), ct);
        }
        catch (SupportServiceException refused)
        {
            return Refusal(refused);
        }
        if (ticket.ChannelId is { } kept)
        {
            // A thread stays bound when its ticket closes: bring it back.
            try
            {
                await _discord.ModifyChannelAsync(kept, new JsonObject { ["archived"] = false, ["locked"] = false }, ct);
                await _discord.SendMessageAsync(kept, TicketText.Plain($"Ticket #{number} is open again."), null, ct);
            }
            catch (Exception ex) when (ex is DiscordRestException or DiscordNoAnswerException)
            {
                _log.Info($"Ticket #{number}'s thread wasn't brought back: {ex.Message}");
            }
            return $"Ticket **#{number}** is open again: <#{DiscordRest.Id(kept)}>";
        }
        if (ticket.RequesterDiscordUserId is not { } requester)
            return $"Ticket **#{number}** is open again. It has no Discord member to give a channel to, so it continues on the web desk.";
        var staffRoles = new[] { community.Settings?.SupportRoleId, community.Settings?.AdminRoleId }.OfType<ulong>().Distinct().ToArray();
        ulong channel;
        var thread = community.Threads && await ThreadsArePrivateAsync(community, i.ChannelId, ct);
        try
        {
            channel = thread
                ? await _discord.CreatePrivateThreadAsync(i.ChannelId, TicketText.Cut("ticket " + ticket.Subject, 100), ct)
                : await CreateTicketChannelAsync(community, requester, ticket.Subject, staffRoles, ct);
            if (thread) await _discord.AddThreadMemberAsync(channel, requester, ct);
            await community.Client.ActOnDiscordTicketAsync(number,
                new DiscordTicketActionRequest(null, "bind", Facts(i.GuildId, i.Member), ChannelId: channel), ct);
        }
        catch (Exception ex) when (ex is DiscordRestException or DiscordNoAnswerException or SupportServiceException)
        {
            _log.Warning($"Reopened ticket #{number} got no channel.", ex);
            return $"Ticket **#{number}** is open again, but its channel couldn't be made; it continues on the web desk.";
        }
        _ticketChannels[channel] = new TicketChannel(i.GuildId, number, thread);
        try
        {
            await _discord.SendMessageAsync(channel, TicketText.Welcome(number, ticket.Subject, null, "This ticket is open again.",
                community.TicketUrl(number), requester, thread ? staffRoles : []), null, ct);
        }
        catch (Exception ex) when (ex is DiscordRestException or DiscordNoAnswerException)
        {
            _log.Info($"Reopened ticket #{number}'s welcome wasn't posted: {ex.Message}");
        }
        await LogAsync(community, TicketText.Log("Ticket reopened", $"**#{number}** · reopened by <@{DiscordRest.Id(i.Member.UserId)}>", TicketText.Gold), null, ct);
        return $"Ticket **#{number}** is open again: <#{DiscordRest.Id(channel)}>";
    }

    // ---- /ticket-panel ----

    private async Task PanelCommandAsync(BotInteraction i, CancellationToken ct)
    {
        await DeferAsync(i, ct);
        if (await CommunityForAsync(i, ct) is not { } community)
        {
            await AnswerAsync(i, NotConnected, ct);
            return;
        }
        // Staff only, by the service's rule: reading the server's settings is staff's.
        try
        {
            await community.Client.GetDiscordSettingsAsync(i.GuildId, null, Facts(i.GuildId, i.Member), ct);
        }
        catch (SupportServiceException refused)
        {
            await AnswerAsync(i, refused.Status == 403 ? "Only staff can post the ticket panel." : Refusal(refused), ct);
            return;
        }
        try
        {
            await _discord.SendMessageAsync(i.ChannelId, TicketText.Panel(i.Text("title"), i.Text("description"), i.Text("button-label"),
                community.Resolution.PortalUrl is { } p ? p + "/new" : null), null, ct);
        }
        catch (DiscordRestException refused) when (refused.Refused)
        {
            await AnswerAsync(i, "The bot can't post here. Give it View Channel, Send Messages and Embed Links in this channel.", ct);
            return;
        }
        await AnswerAsync(i, community.Threads
            ? "The panel is posted. Each ticket opened from it is a private thread in this channel."
            : "The panel is posted.", ct);
    }

    // ---- /ticket-setup ----

    private async Task SetupCommandAsync(BotInteraction i, CancellationToken ct)
    {
        await DeferAsync(i, ct);
        var community = await CommunityForAsync(i, ct);
        if (community is null && i.Subcommand == "config")
        {
            try
            {
                var name = _guilds.TryGetValue(i.GuildId, out var g) ? g.Name : $"Server {DiscordRest.Id(i.GuildId)}";
                var made = await _support.RegisterCommunityAsync(i.GuildId,
                    new DiscordGuildCommunityRequest(_options.ApplicationId, name, Facts(i.GuildId, i.Member)), ct);
                community = new Community(i.GuildId, made.Community, _support.WithTenant(made.Community.TenantKey));
                _communities[i.GuildId] = community;
            }
            catch (SupportServiceException refused)
            {
                await AnswerAsync(i, refused.Status == 403 ? NotConnected : Refusal(refused), ct);
                return;
            }
        }
        if (community is null)
        {
            await AnswerAsync(i, NotConnected, ct);
            return;
        }
        var facts = Facts(i.GuildId, i.Member);
        try
        {
            var answer = (i.SubcommandGroup, i.Subcommand) switch
            {
                (null, "config") => await ConfigAsync(i, community, facts, ct),
                ("category", "add") => await CategoryAddAsync(i, community, facts, ct),
                ("category", "remove") => await CategoryRemoveAsync(i, community, facts, ct),
                ("category", "list") => await CategoryListAsync(community, ct),
                _ => "That command isn't known here.",
            };
            await AnswerAsync(i, answer, ct);
        }
        catch (SupportServiceException refused)
        {
            await AnswerAsync(i, refused is { Status: 403, Code: "missing_capability" } ? "Only staff can set up tickets here." : Refusal(refused), ct);
        }
    }

    private async Task<string> ConfigAsync(BotInteraction i, Community community, DiscordActorFacts facts, CancellationToken ct)
    {
        var current = await community.Client.GetDiscordSettingsAsync(i.GuildId, null, facts, ct)
                      ?? new DiscordTicketSettings(i.GuildId, null, null, null, null, 3, null);
        var mode = i.Text("mode") ?? current.TicketMode;
        var next = current with
        {
            TicketChannelCategoryId = i.Option("ticket-category")?.Id ?? current.TicketChannelCategoryId,
            LogChannelId = i.Option("log-channel")?.Id ?? current.LogChannelId,
            SupportRoleId = i.Option("support-role")?.Id ?? current.SupportRoleId,
            AdminRoleId = i.Option("admin-role")?.Id ?? current.AdminRoleId,
            MaxOpenPerRequester = i.Option("max-open")?.Integer is { } max ? (int)max : current.MaxOpenPerRequester,
            WelcomeMessage = i.Text("welcome-message") ?? current.WelcomeMessage,
            TicketMode = mode,
        };
        await community.Client.PutDiscordSettingsAsync(new DiscordSettingsPutRequest(null, facts, next), ct);
        community = await ResolveAsync(i.GuildId, ct) ?? community;
        if (next.LogChannelId is not null)
            await LogAsync(community, TicketText.Log("Ticket log connected", "Opened and closed tickets are logged here, with their transcripts.", TicketText.Blue), null, ct);
        await ReconcileFactsAsync(community, ct);
        var lines = new StringBuilder("Saved.");
        lines.Append(mode == "thread" ? " Each ticket is a private thread where its panel is." : " Each ticket is a private channel.");
        if (next.SupportRoleId is null && next.AdminRoleId is null) lines.Append(" Only the server's Administrators work tickets until you set a support role.");
        lines.Append(" Post the panel with `/ticket-panel` in the channel where members should open tickets.");
        return lines.ToString();
    }

    private static async Task<string> CategoryAddAsync(BotInteraction i, Community community, DiscordActorFacts facts, CancellationToken ct)
    {
        var name = i.Text("name")?.Trim() ?? "";
        if (name.Length == 0) return "A category needs a name.";
        var made = await community.Client.CreateDiscordCategoryAsync(new DiscordCategoryCreateRequest(null, name, facts, i.Text("description"), i.Text("emoji")), ct);
        return $"Category **{TicketText.Escape(made.Name)}** added.";
    }

    private static async Task<string> CategoryRemoveAsync(BotInteraction i, Community community, DiscordActorFacts facts, CancellationToken ct)
    {
        var name = i.Text("name")?.Trim() ?? "";
        var categories = await community.Client.ListDiscordCategoriesAsync(ct);
        if (categories.FirstOrDefault(c => string.Equals(c.Name.Trim(), name, StringComparison.OrdinalIgnoreCase)) is not { } category)
            return "No category by that name.";
        await community.Client.DeactivateDiscordCategoryAsync(category.Id, new DiscordActorRequest(null, facts), ct);
        return $"Category **{TicketText.Escape(category.Name)}** is no longer offered.";
    }

    private static async Task<string> CategoryListAsync(Community community, CancellationToken ct)
    {
        var categories = await community.Client.ListDiscordCategoriesAsync(ct);
        return categories.Count == 0
            ? "No categories yet. Add one with `/ticket-setup category add`."
            : string.Join('\n', categories.Select(c => $"{c.Emoji} **{TicketText.Escape(c.Name)}**" + (c.Description is { Length: > 0 } d ? " · " + TicketText.Escape(d) : "")));
    }

    // ---- answering ----

    private async Task<Community?> CommunityForAsync(BotInteraction i, CancellationToken ct) =>
        _communities.TryGetValue(i.GuildId, out var known) ? known : await ResolveAsync(i.GuildId, ct);

    private Task RespondAsync(BotInteraction i, JsonObject response, CancellationToken ct) => _discord.RespondAsync(i.Id, i.Token, response, ct);

    private Task DeferAsync(BotInteraction i, CancellationToken ct) => _discord.RespondAsync(i.Id, i.Token, TicketText.Deferred(), ct);

    private Task AnswerAsync(BotInteraction i, string content, CancellationToken ct) =>
        _discord.EditOriginalAsync(_options.ApplicationId, i.Token, new JsonObject
        {
            ["content"] = TicketText.Cut(content, TicketText.MaxContent),
            ["allowed_mentions"] = TicketText.NoMentions(),
        }, ct);

    private async Task DeleteQuietlyAsync(ulong channel, CancellationToken ct)
    {
        try
        {
            await _discord.DeleteChannelAsync(channel, ct);
        }
        catch (Exception ex) when (ex is DiscordRestException or DiscordNoAnswerException)
        {
            _log.Warning($"A ticket channel made for a refused open ({channel}) wasn't removed.", ex);
        }
    }

    /// <summary>The service's refusal, in words for the person who asked (its own sentence when it gave one).</summary>
    private static string Refusal(SupportServiceException refused) => refused switch
    {
        SupportServiceUnavailableException => "The desk isn't answering right now. Try again in a moment.",
        { Code: "missing_capability" } => "Only staff can do that here.",
        { Code: "not_found" } => "That ticket isn't here.",
        { Code: "assignee_not_staff" } => "Only a staff member can be assigned a ticket.",
        _ when !string.IsNullOrEmpty(refused.Message) && !refused.Message.StartsWith("Support refused", StringComparison.Ordinal) => refused.Message,
        _ => $"The desk refused that ({refused.Code}).",
    };

    private static string Unreachable(Community community) =>
        "The desk isn't answering right now. " + Portal(community);

    private static string Portal(Community community) =>
        community.Resolution.PortalUrl is { } portal ? $"You can open a ticket on the web: {portal}/new" : "Try again in a moment.";

    private static string StatusName(string status) =>
        TicketCommands.Statuses.FirstOrDefault(s => s.Value == status).Name ?? status;

    private static string Cap(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];
}
