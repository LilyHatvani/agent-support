using Discord;
using Discord.WebSocket;

namespace AgentSupport.Discord;

/// <summary>
/// The gateway half of the Discord port, on Discord.Net (decision 0002): it holds the one gateway session the application
/// may have, turns what Discord sends into the port's records, and hands each to <see cref="TicketBot"/> off the gateway's
/// own thread (a slow handler must never stall the session). It never answers or sends anything itself: the bot does,
/// over REST.
/// </summary>
public sealed class DiscordNetGateway : IAsyncDisposable
{
    private readonly DiscordSocketClient _client;
    private readonly TicketBot _bot;
    private readonly TicketBotOptions _options;
    private readonly IBotLog _log;
    private readonly string _token;
    private CancellationToken _stopping;

    public DiscordNetGateway(TicketBot bot, TicketBotOptions options, string botToken, IBotLog log, string? gatewayHost = null)
    {
        _bot = bot;
        _options = options;
        _log = log;
        _token = botToken;
        _client = new DiscordSocketClient(new DiscordSocketConfig
        {
            // Guilds (servers, channels, roles), their messages and the message text (a privileged intent the owner turns
            // on), and members (privileged too: role changes keep the web desk's staff current).
            GatewayIntents = GatewayIntents.Guilds | GatewayIntents.GuildMessages | GatewayIntents.MessageContent | GatewayIntents.GuildMembers,
            MessageCacheSize = 0,
            AlwaysDownloadUsers = false,
            UseInteractionSnowflakeDate = false,
            LogGatewayIntentWarnings = false,
            GatewayHost = gatewayHost,
        });
        _client.Log += m =>
        {
            if (m.Severity <= LogSeverity.Warning) _log.Warning($"Discord gateway: {m.Message}", m.Exception);
            return Task.CompletedTask;
        };
        _client.Ready += () => Run("ready", async ct =>
        {
            _options.BotUserId = _client.CurrentUser.Id;
            await _bot.RegisterCommandsAsync(ct);
            _log.Info($"The ticket bot is connected as {_client.CurrentUser.Id} to {_client.Guilds.Count} server(s).");
        });
        _client.GuildAvailable += g => Run("guild", ct => _bot.OnGuildAvailableAsync(Guild(g), joined: false, ct));
        _client.JoinedGuild += g => Run("joined", ct => _bot.OnGuildAvailableAsync(Guild(g), joined: true, ct));
        _client.LeftGuild += g => Run("left", ct => _bot.OnGuildGoneAsync(g.Id, ct));
        _client.GuildUpdated += (_, after) => Run("guild-updated", ct => _bot.OnGuildUpdatedAsync(Guild(after), ct));
        _client.InteractionCreated += i => Run("interaction", ct => Interaction(i) is { } mapped ? _bot.OnInteractionAsync(mapped, ct) : Task.CompletedTask);
        _client.MessageReceived += m => Run("message", ct => Message(m) is { } mapped ? _bot.OnMessageAsync(mapped, ct) : Task.CompletedTask);
        _client.ChannelDestroyed += c => Run("channel", ct => c is SocketGuildChannel gc ? _bot.OnChannelDeletedAsync(gc.Guild.Id, gc.Id, ct) : Task.CompletedTask);
        _client.ThreadDeleted += t => Run("thread", ct => t.HasValue ? _bot.OnChannelDeletedAsync(t.Value.Guild.Id, t.Id, ct) : _bot.OnChannelDeletedAsync(t.Id, ct));
        _client.GuildMemberUpdated += (before, after) => Run("member", ct =>
            before.HasValue && before.Value.Roles.Select(r => r.Id).Order().SequenceEqual(after.Roles.Select(r => r.Id).Order())
                ? Task.CompletedTask
                : _bot.OnMemberChangedAsync(after.Guild.Id, after.Id, Roles(after), ct));
        _client.UserLeft += (guild, user) => Run("left-member", ct => _bot.OnMemberChangedAsync(guild.Id, user.Id, null, ct));
        _client.RoleUpdated += (before, after) => Run("role", ct =>
            before.Permissions.Administrator == after.Permissions.Administrator ? Task.CompletedTask : _bot.OnRolesChangedAsync(after.Guild.Id, ct));
        _client.RoleDeleted += r => Run("role", ct => _bot.OnRolesChangedAsync(r.Guild.Id, ct));
    }

    public async Task StartAsync(CancellationToken stopping)
    {
        _stopping = stopping;
        await _client.LoginAsync(TokenType.Bot, _token);
        await _client.StartAsync();
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            await _client.StopAsync();
            await _client.LogoutAsync();
        }
        finally
        {
            await _client.DisposeAsync();
        }
    }

    private Task Run(string what, Func<CancellationToken, Task> handler)
    {
        _ = Task.Run(async () =>
        {
            try
            {
                await handler(_stopping);
            }
            catch (OperationCanceledException) when (_stopping.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                _log.Error($"The ticket bot's {what} handler failed.", ex);
            }
        });
        return Task.CompletedTask;
    }

    private static BotGuild Guild(SocketGuild g) => new(g.Id, g.Name, g.OwnerId, g.SystemChannel?.Id);

    private static IReadOnlyList<ulong> Roles(SocketGuildUser user) => user.Roles.Where(r => !r.IsEveryone).Select(r => r.Id).ToArray();

    private static BotMember Member(IUser user) => user is SocketGuildUser m
        ? new BotMember(m.Id, m.DisplayName, m.GuildPermissions.Administrator || m.Guild.OwnerId == m.Id, Roles(m), m.IsBot)
        : new BotMember(user.Id, user.GlobalName ?? user.Username, false, [], user.IsBot);

    private static BotMessage? Message(SocketMessage m)
    {
        if (m is not SocketUserMessage message || m.Channel is not SocketGuildChannel channel) return null;
        return new BotMessage(m.Id, channel.Guild.Id, channel.Id, Member(m.Author), m.Content ?? "",
            m.Attachments.Select(a => new BotAttachment(a.Id, a.Filename, a.ContentType, a.Size, a.Url)).ToArray());
    }

    private static BotInteraction? Interaction(SocketInteraction i)
    {
        if (i.GuildId is not { } guild || i.ChannelId is not { } channel) return null;
        var member = Member(i.User);
        switch (i)
        {
            case SocketSlashCommand command:
            {
                string? group = null, sub = null;
                IEnumerable<SocketSlashCommandDataOption> options = command.Data.Options;
                var first = options.FirstOrDefault();
                if (first?.Type == ApplicationCommandOptionType.SubCommandGroup)
                {
                    group = first.Name;
                    first = first.Options.FirstOrDefault();
                    options = first?.Options ?? [];
                }
                if (first?.Type == ApplicationCommandOptionType.SubCommand)
                {
                    sub = first.Name;
                    options = first.Options;
                }
                return new BotInteraction(i.Id, i.Token, BotInteractionKind.Command, guild, channel, member, command.Data.Name, group, sub,
                    options.ToDictionary(o => o.Name, Option));
            }
            case SocketModal modal:
                return new BotInteraction(i.Id, i.Token, BotInteractionKind.ModalSubmit, guild, channel, member, CustomId: modal.Data.CustomId,
                    Fields: modal.Data.Components.ToDictionary(c => c.CustomId, c => c.Value ?? ""));
            case SocketMessageComponent component:
                return new BotInteraction(i.Id, i.Token, BotInteractionKind.Component, guild, channel, member, CustomId: component.Data.CustomId,
                    Values: component.Data.Values?.ToArray() ?? []);
            default:
                return null;
        }
    }

    private static BotOption Option(SocketSlashCommandDataOption o) => o.Value switch
    {
        string text => new BotOption(Text: text),
        long n => new BotOption(Integer: n),
        int n => new BotOption(Integer: n),
        IGuildUser user => new BotOption(Id: user.Id, Member: Member(user)),
        IUser user => new BotOption(Id: user.Id),
        IChannel c => new BotOption(Id: c.Id),
        IRole r => new BotOption(Id: r.Id),
        _ => new BotOption(Text: o.Value?.ToString()),
    };
}
