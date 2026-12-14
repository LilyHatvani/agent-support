using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using AgentSupport.Client;
using AgentSupport.Client.Wire;

namespace AgentSupport.Discord;

/// <summary>The bot's configuration: its application, its bot user (the gateway's READY says; the application id until then).</summary>
public sealed class TicketBotOptions
{
    public required ulong ApplicationId { get; init; }

    /// <summary>The bot's own user id, for its overwrite in ticket channels. Most bots' equals the application id.</summary>
    public ulong BotUserId { get; set; }

    /// <summary>Register the commands on this server only (instant; for a test server), instead of globally.</summary>
    public ulong? CommandGuildId { get; init; }

    /// <summary>The largest file the bot uploads to or takes from Discord (Discord's own limit for a bot is 25 MB without boosts).</summary>
    public long MaxFileBytes { get; init; } = 25L * 1024 * 1024;

    /// <summary>How long a closed ticket's channel shows its closing notice before the bot deletes it.</summary>
    public TimeSpan CloseDelay { get; init; } = TimeSpan.FromSeconds(3);
}

/// <summary>
/// The Ticket Bot (docs/ROADMAP.md AS4): every server it is in that is a community on this instance gets the panel, the
/// <c>/ticket</c> commands and <c>/ticket-setup</c>; each ticket is a private channel (or thread, D-27) whose messages are the
/// ticket's, both ways. The service decides everything (who is staff, what a status may become, the open-ticket cap):
/// the bot shows its answers, in its words, to the person who asked.
/// </summary>
public sealed partial class TicketBot
{
    private readonly DiscordRest _discord;
    private readonly HttpSupportServiceClient _support;
    private readonly TicketBotOptions _options;
    private readonly IBotLog _log;

    private readonly ConcurrentDictionary<ulong, BotGuild> _guilds = new();
    private readonly ConcurrentDictionary<ulong, Community> _communities = new();
    private readonly ConcurrentDictionary<ulong, TicketChannel> _ticketChannels = new();
    private readonly ConcurrentDictionary<ulong, byte> _closingByBot = new();
    private readonly ConcurrentDictionary<ulong, ConcurrentDictionary<string, string?>> _problems = new();
    private readonly ConcurrentDictionary<ulong, string> _reportedProblems = new();
    private readonly ConcurrentDictionary<(ulong Guild, ulong User), DiscordMemberFact> _unreportedFacts = new();
    private readonly ConcurrentDictionary<ulong, DateTimeOffset> _reconciledAt = new();
    private readonly ConcurrentDictionary<ulong, (ulong Guild, ulong FromMessage)> _uncaptured = new();
    private readonly ConcurrentDictionary<(ulong Guild, ulong User), byte> _knownStaff = new();
    private readonly ConcurrentDictionary<(ulong Guild, ulong Channel), bool> _logChannelChecked = new();

    /// <summary>How often a community's staff facts are re-checked in full, besides reconnects (a missed role event is caught within it).</summary>
    public static readonly TimeSpan ReconcileEvery = TimeSpan.FromHours(1);

    public TicketBot(DiscordRest discord, HttpSupportServiceClient support, TicketBotOptions options, IBotLog log)
    {
        _discord = discord;
        _support = support;
        _options = options;
        _log = log;
        if (_options.BotUserId == 0) _options.BotUserId = options.ApplicationId;
    }

    /// <summary>A server that is a community here: its key, its client, its links and settings (re-read before each open).</summary>
    internal sealed record Community(ulong GuildId, DiscordGuildResolution Resolution, HttpSupportServiceClient Client)
    {
        public string? TicketUrl(long number) =>
            Resolution.TicketUrlTemplate?.Replace("{number}", number.ToString(CultureInfo.InvariantCulture), StringComparison.Ordinal);

        public DiscordTicketSettings? Settings => Resolution.Settings;
        public bool Threads => Settings?.TicketMode == "thread";
    }

    internal sealed record TicketChannel(ulong GuildId, long Number, bool IsThread);

    /// <summary>The servers that are communities, as the bot knows them now.</summary>
    internal IReadOnlyCollection<ulong> CommunityGuilds => _communities.Keys.ToArray();

    // ===================== the gateway's events =====================

    /// <summary>Registers the commands (globally, or on the configured test server).</summary>
    public Task RegisterCommandsAsync(CancellationToken ct) =>
        _discord.RegisterCommandsAsync(_options.ApplicationId, _options.CommandGuildId, TicketCommands.All(), ct);

    /// <summary>
    /// A server the bot is in: at connect, or just joined. A community gets its catch-up (messages posted while the bot was
    /// away, recorded once) and its staff facts re-checked; a server that just added the bot and isn't one yet gets the one
    /// welcome message saying how to connect it.
    /// </summary>
    public async Task OnGuildAvailableAsync(BotGuild guild, bool joined, CancellationToken ct)
    {
        _guilds[guild.Id] = guild;
        var community = await ResolveAsync(guild.Id, ct);
        if (community is null)
        {
            if (joined) await WelcomeServerAsync(guild, ct);
            return;
        }
        await ReportStatusAsync(guild.Id, force: true, ct);
        await CatchUpAsync(community, ct);
        await ReconcileFactsAsync(community, ct);
    }

    /// <summary>
    /// The bot was removed from a server: it stops serving it, and the staff standing it reported there ends (it can't see
    /// that server any more, so it can't vouch for anyone's roles). People given a role in the console keep it.
    /// </summary>
    public async Task OnGuildGoneAsync(ulong guildId, CancellationToken ct)
    {
        if (_communities.TryGetValue(guildId, out var community))
        {
            try
            {
                var holders = await community.Client.GetFactHoldersAsync(ct);
                foreach (var batch in holders.UserIds.Chunk(500))
                    await community.Client.ReportMemberFactsAsync(new DiscordMemberFactsRequest(guildId,
                        batch.Select(u => new DiscordMemberFact(u, false, [], Present: false)).ToArray()), ct);
                await community.Client.ReportStatusAsync(new DiscordStatusRequest(_options.ApplicationId, guildId,
                    [new DiscordProblemReport("bot_removed", "The bot was removed from this server. Staff by Discord role are staff again once it's back.")]), ct);
            }
            catch (SupportServiceException ex)
            {
                _log.Warning($"Couldn't end the Discord staff standing of server {guildId} after the bot left it.", ex);
            }
        }
        _guilds.TryRemove(guildId, out _);
        _communities.TryRemove(guildId, out _);
        foreach (var (channel, t) in _ticketChannels)
            if (t.GuildId == guildId) _ticketChannels.TryRemove(channel, out _);
    }

    /// <summary>The server changed (its owner, say): who counts as its Administrator is re-checked.</summary>
    public async Task OnGuildUpdatedAsync(BotGuild guild, CancellationToken ct)
    {
        var before = _guilds.GetValueOrDefault(guild.Id);
        _guilds[guild.Id] = guild;
        if (before is not null && before.OwnerId != guild.OwnerId && _communities.TryGetValue(guild.Id, out var community))
            await ReconcileFactsAsync(community, ct);
    }

    /// <summary>
    /// A message in a ticket's channel becomes the ticket's message, once (by its Discord id), with its files. Bots, and
    /// channels that aren't a ticket's, are ignored. A message nobody could record (the service not answering) is picked up
    /// by the next catch-up.
    /// </summary>
    public async Task OnMessageAsync(BotMessage message, CancellationToken ct)
    {
        if (message.Author.IsBot || !_ticketChannels.TryGetValue(message.ChannelId, out var t) || t.GuildId != message.GuildId) return;
        if (!_communities.TryGetValue(message.GuildId, out var community)) return;
        NoteStaff(community, message.Author);
        await CaptureAsync(community, message, ct);
    }

    /// <summary>
    /// A channel or thread was deleted. One of a ticket: the ticket closes (the service's rule), and unless the bot deleted
    /// it itself on a close it already logged, the close and the transcript go to the log channel.
    /// </summary>
    public async Task OnChannelDeletedAsync(ulong guildId, ulong channelId, CancellationToken ct)
    {
        if (!_ticketChannels.TryRemove(channelId, out var t) || !_communities.TryGetValue(guildId, out var community)) return;
        var byBot = _closingByBot.TryRemove(channelId, out _);
        try
        {
            await community.Client.ReportChannelDestroyedAsync(channelId, ct);
        }
        catch (SupportServiceException ex)
        {
            _log.Warning($"Couldn't tell the desk that ticket #{t.Number}'s channel was deleted; the next catch-up will.", ex);
            return;
        }
        if (!byBot) await LogCloseAsync(community, t.Number, "Ticket closed", "Its channel was deleted in Discord.", ct);
    }

    /// <summary>A deleted thread whose server the gateway no longer has: the bot knows it from its own ticket channels.</summary>
    public Task OnChannelDeletedAsync(ulong channelId, CancellationToken ct) =>
        _ticketChannels.TryGetValue(channelId, out var t) ? OnChannelDeletedAsync(t.GuildId, channelId, ct) : Task.CompletedTask;

    /// <summary>A member's roles changed, or they left: what makes them staff on the web desk follows (D-12).</summary>
    public async Task OnMemberChangedAsync(ulong guildId, ulong userId, IReadOnlyList<ulong>? roles, CancellationToken ct)
    {
        if (!_communities.TryGetValue(guildId, out var community)) return;
        DiscordMemberFact fact;
        try
        {
            fact = roles is null
                ? new DiscordMemberFact(userId, false, [], Present: false)
                : new DiscordMemberFact(userId, await IsAdministratorAsync(guildId, userId, roles, ct), roles);
        }
        catch (Exception ex) when (ex is DiscordRestException or DiscordNoAnswerException)
        {
            // Administrator unknown: record the roles as not Administrator now (never more than they are), re-checked in full later.
            fact = new DiscordMemberFact(userId, false, roles ?? [], Present: roles is not null);
            _reconciledAt.TryRemove(guildId, out _);
        }
        await ReportFactAsync(community, fact, ct);
        var isStaff = fact.Present && (fact.IsAdministrator || fact.RoleIds.Intersect(StaffRoles(community)).Any());
        // Only someone the bot knew as staff leaves the threads: an ordinary member's change costs nothing.
        if (isStaff) _knownStaff[(guildId, userId)] = 0;
        else if (_knownStaff.TryRemove((guildId, userId), out _)) await LeaveThreadsAsync(community, userId, ct);
    }

    /// <summary>Remembers who the bot has seen as staff, so their losing it takes them out of ticket threads.</summary>
    internal void NoteStaff(Community community, BotMember member)
    {
        if (member.IsAdministrator || member.RoleIds.Intersect(StaffRoles(community)).Any()) _knownStaff[(community.GuildId, member.UserId)] = 0;
    }

    /// <summary>Reports one member's facts; one the service didn't take is kept and sent again, never dropped.</summary>
    private async Task ReportFactAsync(Community community, DiscordMemberFact fact, CancellationToken ct)
    {
        _unreportedFacts[(community.GuildId, fact.UserId)] = fact;
        try
        {
            await community.Client.ReportMemberFactsAsync(new DiscordMemberFactsRequest(community.GuildId, [fact]), ct);
            _unreportedFacts.TryRemove(new KeyValuePair<(ulong, ulong), DiscordMemberFact>((community.GuildId, fact.UserId), fact));
        }
        catch (SupportServiceException ex)
        {
            _log.Warning($"A member change in server {community.GuildId} wasn't recorded yet; it is sent again.", ex);
        }
    }

    /// <summary>
    /// Sends again what the service didn't take before (a restart, a deploy): member facts, and the channels whose messages
    /// it didn't record, caught up from the first one missed. Runs with every relay pass.
    /// </summary>
    public async Task FlushFactsAsync(CancellationToken ct)
    {
        foreach (var ((guild, _), fact) in _unreportedFacts)
            if (_communities.TryGetValue(guild, out var community)) await ReportFactAsync(community, fact, ct);
        foreach (var (channel, (guild, from)) in _uncaptured)
        {
            if (!_uncaptured.TryRemove(new KeyValuePair<ulong, (ulong, ulong)>(channel, (guild, from)))) continue;
            if (_communities.TryGetValue(guild, out var community)) await CatchUpAsync(community, ct, channel, from);
        }
    }

    /// <summary>
    /// A member who is no longer staff (or left) is taken out of every open ticket thread that isn't their own: a thread has
    /// no overwrites, so membership is what lets someone in. Channels follow their role overwrites by themselves.
    /// </summary>
    private async Task LeaveThreadsAsync(Community community, ulong userId, CancellationToken ct)
    {
        if (!_ticketChannels.Values.Any(t => t.GuildId == community.GuildId && t.IsThread)) return;
        try
        {
            foreach (var c in await community.Client.CatchupAsync(_options.ApplicationId, ct))
                if (_ticketChannels.TryGetValue(c.ChannelId, out var t) && t.IsThread && c.RequesterDiscordUserId != userId)
                    await _discord.RemoveThreadMemberAsync(c.ChannelId, userId, ct);
        }
        catch (Exception ex) when (ex is SupportServiceException or DiscordRestException or DiscordNoAnswerException)
        {
            await ProblemAsync(community.GuildId, "thread_members",
                "A member who is no longer staff couldn't be taken out of the ticket threads. Remove them by hand, and check the bot has Manage Threads.", ct);
        }
    }

    /// <summary>A role's permissions changed or it was deleted: who is an Administrator may have changed, so staff facts are re-checked.</summary>
    public async Task OnRolesChangedAsync(ulong guildId, CancellationToken ct)
    {
        if (_communities.TryGetValue(guildId, out var community)) await ReconcileFactsAsync(community, ct);
    }

    // ===================== communities =====================

    /// <summary>Which community a server is, fresh from the service (its settings included); null when it is none.</summary>
    internal async Task<Community?> ResolveAsync(ulong guildId, CancellationToken ct)
    {
        DiscordGuildResolution? resolution;
        try
        {
            resolution = await _support.ResolveGuildAsync(guildId, _options.ApplicationId, ct);
        }
        catch (SupportServiceException ex)
        {
            _log.Warning($"Couldn't ask the desk which community server {guildId} is.", ex);
            return _communities.GetValueOrDefault(guildId);
        }
        if (resolution is null)
        {
            _communities.TryRemove(guildId, out _);
            return null;
        }
        var community = new Community(guildId, resolution, _support.WithTenant(resolution.TenantKey));
        var previous = _communities.GetValueOrDefault(guildId);
        _communities[guildId] = community;
        if (previous is not null && !StaffRoles(previous).SequenceEqual(StaffRoles(community)))
            await ReapplyStaffRolesAsync(community, StaffRoles(previous), ct);
        if (!resolution.DeliveriesOwned)
            _log.Warning($"Community {resolution.TenantKey}'s Discord messages belong to another bot application; this bot sends none of them.");
        return community;
    }

    /// <summary>The server's staff roles (support, then admin), as its settings name them.</summary>
    internal static ulong[] StaffRoles(Community c) => new[] { c.Settings?.SupportRoleId, c.Settings?.AdminRoleId }.OfType<ulong>().Distinct().ToArray();

    /// <summary>
    /// The staff roles changed (here, or in the console, seen at the next resolve): every live ticket channel lets the new
    /// roles in and the old ones out, so a ticket's channel never stays open to a role that is no longer staff. A thread
    /// has no overwrites: a role's members once added to it stay until removed by hand (said in the console).
    /// </summary>
    private async Task ReapplyStaffRolesAsync(Community community, IReadOnlyList<ulong> before, CancellationToken ct)
    {
        var now = StaffRoles(community);
        IReadOnlyList<DiscordCatchupChannel> channels;
        try
        {
            channels = await community.Client.CatchupAsync(_options.ApplicationId, ct);
        }
        catch (SupportServiceException ex)
        {
            _log.Warning($"Couldn't list community {community.Resolution.TenantKey}'s ticket channels to update their staff roles.", ex);
            return;
        }
        foreach (var c in channels.Where(c => c.Status != "closed"))
        {
            if (_ticketChannels.TryGetValue(c.ChannelId, out var known) && known.IsThread) continue;
            try
            {
                foreach (var role in now)
                    await _discord.SetPermissionAsync(c.ChannelId, role, 0,
                        role == community.Settings?.AdminRoleId ? DiscordPermissions.TicketMember | DiscordPermissions.ManageMessages : DiscordPermissions.TicketMember, 0, ct);
                foreach (var role in before.Except(now))
                    await _discord.DeletePermissionAsync(c.ChannelId, role, ct);
            }
            catch (DiscordRestException ex) when (ex.UnknownChannel)
            {
                // Gone: the catch-up closes its ticket.
            }
            catch (Exception ex) when (ex is DiscordRestException or DiscordNoAnswerException)
            {
                await ProblemAsync(community.GuildId, "ticket_channels",
                    "The bot couldn't update a ticket channel's staff roles. Give it Manage Roles (and access to the ticket channels).", ct);
            }
        }
    }

    private async Task WelcomeServerAsync(BotGuild guild, CancellationToken ct)
    {
        if (guild.SystemChannelId is not { } channel) return;
        try
        {
            await _discord.SendMessageAsync(channel, TicketText.Plain(
                "Thanks for adding the ticket bot. To connect this server to the desk, its owner runs `/ticket-setup config` here " +
                "(or adds the server in the desk's console). Then `/ticket-panel` posts the button members open tickets with."), null, ct);
        }
        catch (Exception ex) when (ex is DiscordRestException or DiscordNoAnswerException)
        {
            _log.Info($"Couldn't post the welcome in server {guild.Id}: {ex.Message}");
        }
    }

    // ===================== problems the console shows =====================

    /// <summary>Records (or clears, with null) a problem the bot can't fix itself; the console shows the open ones.</summary>
    internal async Task ProblemAsync(ulong guildId, string code, string? detail, CancellationToken ct)
    {
        var set = _problems.GetOrAdd(guildId, _ => new ConcurrentDictionary<string, string?>());
        if (detail is null) set.TryRemove(code, out _);
        else set[code] = detail;
        await ReportStatusAsync(guildId, force: false, ct);
    }

    /// <summary>Tells the service the bot serves this server, with its open problems: when they change, or when forced (a heartbeat).</summary>
    public async Task ReportStatusAsync(ulong guildId, bool force, CancellationToken ct)
    {
        if (!_communities.TryGetValue(guildId, out var community)) return;
        var set = _problems.GetOrAdd(guildId, _ => new ConcurrentDictionary<string, string?>());
        var problems = set.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => new DiscordProblemReport(p.Key, p.Value)).ToArray();
        var fingerprint = string.Join('|', problems.Select(p => p.Code + "=" + p.Detail));
        if (!force && _reportedProblems.TryGetValue(guildId, out var last) && last == fingerprint) return;
        try
        {
            await community.Client.ReportStatusAsync(new DiscordStatusRequest(_options.ApplicationId, guildId, problems), ct);
            _reportedProblems[guildId] = fingerprint;
        }
        catch (SupportServiceException ex)
        {
            _log.Warning($"Couldn't report server {guildId}'s status to the desk.", ex);
        }
    }

    /// <summary>A heartbeat for every community, so the console's "last reported" stays current.</summary>
    public async Task HeartbeatAsync(CancellationToken ct)
    {
        foreach (var guild in _communities.Keys)
        {
            // Re-read the settings too: a change made in the console reaches the bot here at the latest.
            if (await ResolveAsync(guild, ct) is not { } community) continue;
            await ReportStatusAsync(guild, force: true, ct);
            if (DateTimeOffset.UtcNow - _reconciledAt.GetValueOrDefault(guild) >= ReconcileEvery) await ReconcileFactsAsync(community, ct);
        }
    }

    // ===================== member facts =====================

    private async Task<bool> IsAdministratorAsync(ulong guildId, ulong userId, IReadOnlyList<ulong> roles, CancellationToken ct)
    {
        if (_guilds.TryGetValue(guildId, out var g) && g.OwnerId == userId) return true;
        var permissions = await _discord.RolesAsync(guildId, ct);
        return roles.Append(guildId).Any(r => permissions.TryGetValue(r, out var p) && (p & DiscordPermissions.Administrator) != 0);
    }

    /// <summary>
    /// Re-checks every member the community holds staff-like facts for (a role removed or a member gone while the bot was
    /// away) and reports the server's Administrators and staff-role holders, so the web desk's staff match the server's.
    /// </summary>
    internal async Task ReconcileFactsAsync(Community community, CancellationToken ct)
    {
        try
        {
            var guildId = community.GuildId;
            var permissions = await _discord.RolesAsync(guildId, ct);
            var owner = _guilds.TryGetValue(guildId, out var g) ? g.OwnerId : 0;
            bool Admin(ulong user, IReadOnlyList<ulong> roles) =>
                user == owner || roles.Append(guildId).Any(r => permissions.TryGetValue(r, out var p) && (p & DiscordPermissions.Administrator) != 0);
            var staffRoles = new HashSet<ulong>(new[] { community.Settings?.SupportRoleId, community.Settings?.AdminRoleId }.OfType<ulong>());
            var adminRoles = permissions.Where(p => (p.Value & DiscordPermissions.Administrator) != 0).Select(p => p.Key).ToHashSet();

            var facts = new Dictionary<ulong, DiscordMemberFact>();
            foreach (var user in (await community.Client.GetFactHoldersAsync(ct)).UserIds)
            {
                var member = await _discord.MemberAsync(guildId, user, ct);
                facts[user] = member is { } m ? new DiscordMemberFact(user, Admin(user, m.Roles), m.Roles) : new DiscordMemberFact(user, false, [], Present: false);
            }
            // The server's staff by its own rule: its owner, Administrators and the configured roles' holders (known people only
            // are recorded). Needs the Server Members intent; without it this half is skipped and said in the console.
            try
            {
                ulong after = 0;
                for (var page = 0; page < 50; page++)
                {
                    var members = await _discord.MembersAsync(guildId, after, ct);
                    foreach (var (user, roles, isBot) in members)
                        if (!isBot && (user == owner || roles.Any(r => staffRoles.Contains(r) || adminRoles.Contains(r))))
                        {
                            facts[user] = new DiscordMemberFact(user, Admin(user, roles), roles);
                            _knownStaff[(guildId, user)] = 0;
                        }
                    if (members.Count < 1000) break;
                    after = members[^1].UserId;
                }
                await ProblemAsync(guildId, "members_intent", null, ct);
            }
            catch (DiscordRestException refused) when (refused.Refused)
            {
                await ProblemAsync(guildId, "members_intent",
                    "The bot can't list this server's members: turn on the Server Members intent for the bot in Discord's developer portal, so staff by role show on the web desk.", ct);
            }
            foreach (var batch in facts.Values.Chunk(500))
                await community.Client.ReportMemberFactsAsync(new DiscordMemberFactsRequest(guildId, batch), ct);
            _reconciledAt[guildId] = DateTimeOffset.UtcNow;
            foreach (var f in facts.Values.Where(f => !f.Present || (!f.IsAdministrator && !f.RoleIds.Any(r => staffRoles.Contains(r)))))
                if (_knownStaff.TryRemove((guildId, f.UserId), out _)) await LeaveThreadsAsync(community, f.UserId, ct);
        }
        catch (Exception ex) when (ex is SupportServiceException or DiscordRestException or DiscordNoAnswerException)
        {
            _log.Warning($"Couldn't re-check the staff of server {community.GuildId}; the next reconnect tries again.", ex);
        }
    }

    // ===================== capture and catch-up =====================

    private static DiscordActorFacts Facts(ulong guildId, BotMember m) => new(guildId, m.IsAdministrator, m.RoleIds, m.UserId, m.DisplayName);

    private async Task CaptureAsync(Community community, BotMessage message, CancellationToken ct)
    {
        var content = message.Content.Length > 0 ? message.Content
            : message.Attachments.Count > 0 ? "(sent " + (message.Attachments.Count == 1 ? "a file" : "files") + ")" : "";
        if (content.Length == 0) return;
        try
        {
            var captured = await community.Client.CaptureDiscordMessageAsync(message.ChannelId,
                new DiscordMessageCaptureRequest(message.Author.UserId, message.Id, content, Facts(message.GuildId, message.Author)), ct);
            if (!captured.Recorded) return;
            foreach (var file in message.Attachments)
            {
                try
                {
                    if (file.Size > _options.MaxFileBytes) continue;
                    var bytes = await _discord.DownloadAsync(file.Url, _options.MaxFileBytes, ct);
                    using var stream = new MemoryStream(bytes);
                    await community.Client.CaptureDiscordAttachmentAsync(message.ChannelId, message.Id, file.Id, stream,
                        file.ContentType ?? "application/octet-stream", file.FileName, ct);
                }
                catch (Exception ex) when (ex is SupportServiceException or DiscordRestException or DiscordNoAnswerException)
                {
                    _log.Warning($"A file on message {message.Id} in ticket channel {message.ChannelId} wasn't recorded.", ex);
                }
            }
        }
        catch (SupportServiceException ex) when (ex is not SupportServiceUnavailableException && ex.Status == 404)
        {
            // The channel isn't a ticket's any more (closed and unbound elsewhere).
            _ticketChannels.TryRemove(message.ChannelId, out _);
        }
        catch (SupportServiceException ex)
        {
            // The desk didn't take it (a restart, a deploy): never dropped. The channel is caught up again from this
            // message with the next relay pass, once the desk answers (capture is once per Discord message id).
            _uncaptured.AddOrUpdate(message.ChannelId, (message.GuildId, message.Id), (_, was) => (was.Guild, Math.Min(was.FromMessage, message.Id)));
            _log.Info($"A message in ticket channel {message.ChannelId} waits for the desk: {ex.Message}");
        }
    }

    /// <summary>
    /// Every live ticket channel of the community: a channel that went while the bot was away closes its ticket; the rest
    /// have every message posted after the last one recorded captured now, once.
    /// </summary>
    internal async Task CatchUpAsync(Community community, CancellationToken ct, ulong? onlyChannel = null, ulong? fromMessage = null)
    {
        IReadOnlyList<DiscordCatchupChannel> channels;
        try
        {
            channels = await community.Client.CatchupAsync(_options.ApplicationId, ct);
        }
        catch (SupportServiceException ex)
        {
            _log.Warning($"Couldn't read community {community.Resolution.TenantKey}'s ticket channels for the catch-up.", ex);
            return;
        }
        var authors = new Dictionary<ulong, BotMember>();
        foreach (var c in channels.Where(c => onlyChannel is null || c.ChannelId == onlyChannel))
        {
            try
            {
                var channel = await _discord.GetChannelAsync(c.ChannelId, ct);
                if (channel is null)
                {
                    _ticketChannels[c.ChannelId] = new TicketChannel(community.GuildId, c.Number, false);
                    await OnChannelDeletedAsync(community.GuildId, c.ChannelId, ct);
                    continue;
                }
                _ticketChannels[c.ChannelId] = new TicketChannel(community.GuildId, c.Number, channel.Type == DiscordChannelTypes.PrivateThread);
                // From a message the desk didn't take (it was down), even when a later one was taken since.
                var after = fromMessage is { } from ? Math.Min(from - 1, c.LastDiscordMessageId ?? c.ChannelId) : c.LastDiscordMessageId ?? c.ChannelId;
                for (var page = 0; page < 100; page++)
                {
                    var messages = await _discord.MessagesAfterAsync(c.ChannelId, after, ct);
                    foreach (var m in messages)
                    {
                        after = Math.Max(after, DiscordRest.ParseId(m["id"]));
                        if (Message(community.GuildId, c.ChannelId, m) is not { Author.IsBot: false } message) continue;
                        // A message read back carries no roles or permissions: the author's standing is read from the server
                        // now, so their authorship (staff or not) and their recorded facts are right.
                        if (!authors.TryGetValue(message.Author.UserId, out var author))
                        {
                            var member = await _discord.MemberAsync(community.GuildId, message.Author.UserId, ct);
                            var roles = member?.Roles ?? [];
                            author = message.Author with
                            {
                                RoleIds = roles,
                                IsAdministrator = member is not null && await IsAdministratorAsync(community.GuildId, message.Author.UserId, roles, ct),
                            };
                            authors[message.Author.UserId] = author;
                        }
                        await CaptureAsync(community, message with { Author = author }, ct);
                    }
                    if (messages.Count < 100) break;
                }
            }
            catch (Exception ex) when (ex is DiscordRestException or DiscordNoAnswerException or SupportServiceException)
            {
                _log.Warning($"Catch-up of ticket #{c.Number}'s channel stopped; the next reconnect continues it.", ex);
            }
        }
    }

    /// <summary>A message as the REST API returns it, as the gateway would have handed it (roles from its member, when present).</summary>
    internal static BotMessage? Message(ulong guildId, ulong channelId, JsonObject m)
    {
        var author = m["author"] as JsonObject;
        if (author is null) return null;
        var roles = m["member"] is JsonObject member ? DiscordRest.Roles(member) : [];
        var name = author["global_name"]?.GetValue<string>() is { Length: > 0 } g ? g : author["username"]?.GetValue<string>() ?? "";
        var files = (m["attachments"] as JsonArray ?? []).OfType<JsonObject>().Select(a => new BotAttachment(
            DiscordRest.ParseId(a["id"]), a["filename"]?.GetValue<string>() ?? "file", a["content_type"]?.GetValue<string>(),
            a["size"]?.GetValue<long>() ?? 0, a["url"]?.GetValue<string>() ?? "")).ToArray();
        // A message read back has no permissions on it: Administrator comes from the facts the bot reported, so false here
        // only means "not decided by this message".
        return new BotMessage(DiscordRest.ParseId(m["id"]), guildId, channelId,
            new BotMember(DiscordRest.ParseId(author["id"]), name, false, roles, author["bot"]?.GetValue<bool>() == true),
            m["content"]?.GetValue<string>() ?? "", files);
    }

    // ===================== logging to the server's log channel =====================

    /// <summary>Posts a closed ticket's entry and its TXT transcript to the log channel (D-28); a channel that's gone is said in the console.</summary>
    internal async Task LogCloseAsync(Community community, long number, string title, string line, CancellationToken ct)
    {
        string? transcript = null;
        try
        {
            transcript = await community.Client.GetTranscriptAsync(number, ct);
        }
        catch (SupportServiceException ex)
        {
            _log.Warning($"Couldn't read ticket #{number}'s transcript for the log channel.", ex);
        }
        var files = transcript is null
            ? null
            : new[] { new DiscordFile($"ticket-{number.ToString(CultureInfo.InvariantCulture)}-transcript.txt", Encoding.UTF8.GetBytes(transcript), "text/plain") };
        await LogAsync(community, TicketText.Log(title, $"**#{number.ToString(CultureInfo.InvariantCulture)}** · {line}", TicketText.Red), files, ct);
    }

    internal async Task LogAsync(Community community, JsonObject entry, IReadOnlyList<DiscordFile>? files, CancellationToken ct)
    {
        if (community.Settings?.LogChannelId is not { } log) return;
        try
        {
            // The log channel must be this server's: an id pointing into another server (the bot may be there too) would
            // carry this community's tickets and transcripts into it.
            if (!_logChannelChecked.ContainsKey((community.GuildId, log)))
            {
                if (await _discord.GetChannelAsync(log, ct) is not { } channel)
                    throw new DiscordRestException(404, 10003, "Unknown Channel");
                if (channel.GuildId != community.GuildId)
                {
                    await ProblemAsync(community.GuildId, "log_channel",
                        "The log channel set for tickets isn't in this server, so nothing is logged. Set one of this server's channels with /ticket-setup config or in the console.", ct);
                    return;
                }
                _logChannelChecked[(community.GuildId, log)] = true;
            }
            await _discord.SendMessageAsync(log, entry, files, ct);
            await ProblemAsync(community.GuildId, "log_channel", null, ct);
        }
        catch (DiscordRestException ex) when (ex.UnknownChannel || ex.Refused)
        {
            _logChannelChecked.TryRemove((community.GuildId, log), out _);
            await ProblemAsync(community.GuildId, "log_channel", ex.UnknownChannel
                ? "The log channel set for tickets no longer exists. Set another with /ticket-setup config or in the console."
                : "The bot can't post in the log channel set for tickets. Give it View Channel, Send Messages, Embed Links and Attach Files there.", ct);
        }
        catch (DiscordNoAnswerException ex)
        {
            _log.Info($"A log entry for server {community.GuildId} wasn't posted: {ex.Message}");
        }
    }
}
