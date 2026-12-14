namespace AgentSupport.Discord;

// The Discord port: what the gateway hands the bot (events), in plain records with no Discord.Net type in them, so the
// bot's logic is the same whatever reads the gateway, and a test feeds it the events Discord would.

/// <summary>A server member as the bot saw them: their id, the name to show, Administrator (or the server's owner), their roles.</summary>
public sealed record BotMember(ulong UserId, string DisplayName, bool IsAdministrator, IReadOnlyList<ulong> RoleIds, bool IsBot = false);

/// <summary>A slash command option's value: a string, an integer, or an id (a user, channel or role) with the member it resolved to.</summary>
public sealed record BotOption(string? Text = null, long? Integer = null, ulong? Id = null, BotMember? Member = null);

/// <summary>Discord's interaction types the bot answers.</summary>
public enum BotInteractionKind
{
    /// <summary>A slash command (type 2).</summary>
    Command,

    /// <summary>A button or a select menu (type 3).</summary>
    Component,

    /// <summary>A modal's submit (type 5).</summary>
    ModalSubmit,
}

/// <summary>
/// An interaction: its id and token (the bot answers within Discord's three seconds, or defers), where it came from, who
/// sent it, and its data: a command with its subcommand group, subcommand and options, a component's custom id and
/// selected values, or a modal's custom id and field values.
/// </summary>
public sealed record BotInteraction(
    ulong Id,
    string Token,
    BotInteractionKind Kind,
    ulong GuildId,
    ulong ChannelId,
    BotMember Member,
    string? CommandName = null,
    string? SubcommandGroup = null,
    string? Subcommand = null,
    IReadOnlyDictionary<string, BotOption>? Options = null,
    string? CustomId = null,
    IReadOnlyList<string>? Values = null,
    IReadOnlyDictionary<string, string>? Fields = null)
{
    public BotOption? Option(string name) => Options is not null && Options.TryGetValue(name, out var o) ? o : null;
    public string? Text(string name) => Option(name)?.Text is { Length: > 0 } t ? t : null;
    public string? Field(string customId) => Fields is not null && Fields.TryGetValue(customId, out var v) ? v : null;
}

/// <summary>A file on a Discord message.</summary>
public sealed record BotAttachment(ulong Id, string FileName, string? ContentType, long Size, string Url);

/// <summary>A message posted in a server channel or thread.</summary>
public sealed record BotMessage(ulong Id, ulong GuildId, ulong ChannelId, BotMember Author, string Content, IReadOnlyList<BotAttachment> Attachments);

/// <summary>A server the bot is in, as the gateway announced it (at connect, or on joining it).</summary>
public sealed record BotGuild(ulong Id, string Name, ulong OwnerId, ulong? SystemChannelId);

/// <summary>Discord's permission bits the bot sets and checks.</summary>
public static class DiscordPermissions
{
    public const ulong Administrator = 1UL << 3;
    public const ulong ManageChannels = 1UL << 4;
    public const ulong ViewChannel = 1UL << 10;
    public const ulong SendMessages = 1UL << 11;
    public const ulong ManageMessages = 1UL << 13;
    public const ulong EmbedLinks = 1UL << 14;
    public const ulong AttachFiles = 1UL << 15;
    public const ulong ReadMessageHistory = 1UL << 16;
    public const ulong ManageRoles = 1UL << 28;
    public const ulong ManageThreads = 1UL << 34;
    public const ulong CreatePrivateThreads = 1UL << 36;
    public const ulong SendMessagesInThreads = 1UL << 38;

    /// <summary>What a ticket's requester and its staff roles get in a ticket channel.</summary>
    public const ulong TicketMember = ViewChannel | SendMessages | ReadMessageHistory | AttachFiles | EmbedLinks;

    /// <summary>What the bot gives itself in a ticket channel: everything it does there, and deleting it.</summary>
    public const ulong TicketBot = ViewChannel | SendMessages | ReadMessageHistory | AttachFiles | EmbedLinks | ManageChannels | ManageMessages;

    /// <summary>What the bot needs in the server for its ticket features (the invite link asks for exactly these).</summary>
    public const ulong Invite = ViewChannel | SendMessages | ReadMessageHistory | AttachFiles | EmbedLinks | ManageChannels | ManageRoles
                                | ManageThreads | CreatePrivateThreads | SendMessagesInThreads | ManageMessages;
}

/// <summary>A channel the bot reads back (its type and parent, to check a configured category or log channel).</summary>
public sealed record BotChannel(ulong Id, int Type, ulong? GuildId, ulong? ParentId, string? Name)
{
    /// <summary>The channel's permission overwrites: (role or member id, type 0 role / 1 member, allow, deny).</summary>
    public IReadOnlyList<(ulong Id, int Type, ulong Allow, ulong Deny)> Overwrites { get; init; } = [];
}

/// <summary>Discord's channel types the bot uses.</summary>
public static class DiscordChannelTypes
{
    public const int GuildText = 0;
    public const int GuildCategory = 4;
    public const int PrivateThread = 12;
}

/// <summary>Where the bot writes its log: a sink the host maps onto its own logging (the bot takes no logging framework).</summary>
public interface IBotLog
{
    void Info(string message);
    void Warning(string message, Exception? exception = null);
    void Error(string message, Exception? exception = null);
}
