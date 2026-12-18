using System.Text.Json.Serialization;

namespace AgentSupport.Client.Wire;

// The bot caller's routes: the relay, today's /ticket and /ticket-setup commands, and the capture.
// Discord snowflakes are ulong here (BIGINT in the database).

/// <summary>
/// What the bot saw of the acting Discord member: Administrator, and their role ids in that guild. The one
/// trusted service claim, honoured only from <c>bot</c> on its Discord routes. On a community tenant the member IS the
/// actor: <see cref="UserId"/> (required there) and <see cref="DisplayName"/> name them, the service finds or makes their
/// account, and their facts are recorded for the console's staff rule. The integrated tenant's actor is the platform's
/// <c>actorSub</c> instead.
/// </summary>
public sealed record DiscordActorFacts(ulong GuildId, bool IsAdministrator, IReadOnlyList<ulong> RoleIds, ulong? UserId = null, string? DisplayName = null);

/// <summary><c>POST deliveries/claim</c>: leases up to <see cref="Limit"/> pending deliveries owned by <see cref="ApplicationId"/>.</summary>
public sealed record DeliveryClaimRequest(ulong ApplicationId, int Limit);

/// <summary>
/// <c>kind='channel_message'</c>: one public message, already in the requester projection. Its JSON names are fixed
/// (the payload is stored as JSONB by Support.Core and read here), so a serializer's naming policy can't change them.
/// </summary>
public sealed record RelayChannelMessage
{
    [JsonPropertyName("ticketNumber")]
    public required long TicketNumber { get; init; }

    [JsonPropertyName("messageSeq")]
    public required long MessageSeq { get; init; }

    [JsonPropertyName("authorRole")]
    public required string AuthorRole { get; init; }

    [JsonPropertyName("authorName")]
    public string? AuthorName { get; init; }

    [JsonPropertyName("isAssistant")]
    public required bool IsAssistant { get; init; }

    [JsonPropertyName("content")]
    public required string Content { get; init; }

    /// <summary>Fetch each with <c>GET deliveries/{id}/files/{attachmentId}</c>; never a signed URL.</summary>
    [JsonPropertyName("attachmentIds")]
    public required IReadOnlyList<Guid> AttachmentIds { get; init; }
}

/// <summary>
/// <c>kind='channel_close'</c>: the ticket closed on the web; its channel goes (today's behaviour). Delete the channel
/// <see cref="ClaimedDelivery.ChannelId"/> names, then report it delivered. The <c>discordMessageId</c> sent with it is
/// ignored (any id will do; the row records <c>closed</c>, so no channel id is kept). A channel Discord answers 404 for is
/// already gone: that is delivered too, never a failure.
/// </summary>
public sealed record RelayChannelClose
{
    [JsonPropertyName("ticketNumber")]
    public required long TicketNumber { get; init; }

    [JsonPropertyName("reason")]
    public string? Reason { get; init; }

    /// <summary>
    /// Set when an erasure redacted the ticket while the close was owed: the binding's ids are cleared, so the close
    /// carries the channel it deletes until it is delivered or finally fails. The claim answers it as
    /// <see cref="ClaimedDelivery.ChannelId"/>.
    /// </summary>
    [JsonPropertyName("channelId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ulong? ChannelId { get; init; }

    [JsonPropertyName("guildId")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ulong? GuildId { get; init; }
}

/// <summary>
/// One leased delivery. <see cref="Nonce"/> is <see cref="SupportDeliveryNonce.For(Guid)"/> of <see cref="Id"/>: send
/// it as Discord's <c>nonce</c> with <c>enforce_nonce: true</c>. Exactly one of the payload members is set, by kind.
/// </summary>
public sealed record ClaimedDelivery(
    Guid Id,
    string Kind,
    ulong ChannelId,
    DateTimeOffset ClaimedUntil,
    string Nonce,
    RelayChannelMessage? ChannelMessage = null,
    RelayChannelClose? ChannelClose = null);

public sealed record DeliveryClaimResponse(IReadOnlyList<ClaimedDelivery> Deliveries);

/// <summary>
/// <c>POST deliveries/{id}/delivered</c>: the Discord message the relay posted, recorded as the delivery's ref (cleared when
/// its author is erased). Ignored for a <see cref="RelayChannelClose"/>.
/// </summary>
public sealed record DeliveryDeliveredRequest(ulong DiscordMessageId);

/// <summary>
/// <c>POST deliveries/{id}/failed</c>: a definitive answer about this delivery. Retryable is Discord refusing
/// the message (a 4xx with its own error code): one counted attempt, the next try spaced 1, 5, 10 then 15 minutes, five at
/// most. Not retryable ends it. <see cref="DeliveryReasons.ChannelGone"/> is the channel verdict: the binding ends,
/// the ticket's owed relays end <see cref="DeliveryReasons.ChannelDeleted"/>, and the ticket stays open. Anything that
/// isn't an answer (no answer, a rate limit, the bot refused the channel, a failure before the send) is a deferral
/// (<see cref="DeliveryDeferredRequest"/>), never a failure.
/// </summary>
public sealed record DeliveryFailedRequest(string Reason, bool Retryable);

/// <summary>
/// <c>POST deliveries/{id}/deferred</c>: the bot has no answer about the message ("Don't drop, resync"), or
/// couldn't try the send at all. The claim's attempt is given back and the delivery waits (30 s doubling, at most 5
/// minutes) at no attempt. Support reads the code (<see cref="DeliveryReasons.WaitOf"/>): a send that got no answer waits
/// for as long as it lasts and holds the ticket's later relays back; a step before the send that got no answer waits for as
/// long as it lasts; any other failure before the send waits 30 minutes from its first, then counts as a failed attempt
/// (today's sync, <c>DiscordWaitWindow</c>). <see cref="Reason"/> is a code (<see cref="DeliveryReasons.IsDeferralCode"/>),
/// never text from the message.
/// </summary>
public sealed record DeliveryDeferredRequest(string Reason);

/// <summary>The relay's reason codes: the failure Support acts on, and the bot's deferral codes.</summary>
public static class DeliveryReasons
{
    /// <summary>Failed: Discord says the channel doesn't exist (the bot heard it twice a poll apart). Marks the channel deleted.</summary>
    public const string ChannelGone = "channel_gone";

    /// <summary>What the ticket's other owed relays record when its channel is marked deleted.</summary>
    public const string ChannelDeleted = "channel_deleted";

    /// <summary>Deferred, a send with no answer: Discord didn't answer the send (5xx, timeout, edge page, 40333, 401, code 0).</summary>
    public const string NoAnswer = "no_answer";

    /// <summary>Deferred, a send with no answer: a 429; nothing was created.</summary>
    public const string RateLimited = "rate_limited";

    /// <summary>Deferred, a send with no answer: Discord refuses the bot the channel (50001, 50013, a lookup's 403), a misconfiguration staff fix.</summary>
    public const string BotRefused = "bot_refused";

    /// <summary>Deferred, a step before the send with no answer: the bot's Discord client isn't logged in yet.</summary>
    public const string NotReady = "not_ready";

    /// <summary>Deferred, a step before the send with no answer: the channel lookup over REST got none.</summary>
    public const string LookupNoAnswer = "lookup_no_answer";

    /// <summary>Deferred, a failure before the send: the channel isn't in the bot's cache and couldn't be looked up yet.</summary>
    public const string CacheMiss = "cache_miss";

    /// <summary>
    /// Deferred, a step before the send with no answer: Support or its file store didn't answer when the bot read a file of
    /// the delivery: a timeout, a dropped connection, a 5xx, an answer that isn't Support's own (a proxy's page), or a body
    /// that stopped before its end (the store or the service went away mid-file). <see cref="ForFileRead"/> classifies it.
    /// </summary>
    public const string SupportNoAnswer = "support_no_answer";

    /// <summary>
    /// A failure before the send: Support ANSWERED that a file of the delivery isn't there (its 4xx with its own code, a 404
    /// <c>not_found</c>). Only that: anything that isn't Support's answer is <see cref="SupportNoAnswer"/>
    /// (<see cref="ForFileRead"/>). A relay that sends the message without the file instead of deferring it never needs it.
    /// </summary>
    public const string FileRead = "file_read";

    /// <summary>The longest deferral code.</summary>
    public const int MaxDeferralCodeLength = 64;

    /// <summary><see cref="WaitOf"/>'s answers, as <c>fn_support_defer_delivery</c> takes them.</summary>
    public const string SendWait = "send";
    public const string PreSendWait = "pre_send_wait";
    public const string PreSend = "pre_send";

    /// <summary>A send (or the channel) got no answer: waits with no cap and holds the ticket's later relays (today's channel hold).</summary>
    public static IReadOnlySet<string> SendWaitCodes { get; } = new HashSet<string>(StringComparer.Ordinal) { NoAnswer, RateLimited, BotRefused };

    /// <summary>A step before the send got no answer: waits with no cap, holds nothing back.</summary>
    public static IReadOnlySet<string> PreSendWaitCodes { get; } = new HashSet<string>(StringComparer.Ordinal) { NotReady, LookupNoAnswer, SupportNoAnswer };

    /// <summary>A deferral code: 1 to <see cref="MaxDeferralCodeLength"/> characters, each <c>a-z</c> or <c>_</c>.</summary>
    public static bool IsDeferralCode(string? reason) =>
        !string.IsNullOrEmpty(reason) && reason.Length <= MaxDeferralCodeLength && reason.All(c => c is (>= 'a' and <= 'z') or '_');

    /// <summary>Whether a deferral code is "no answer": it never spends an attempt.</summary>
    public static bool IsNoAnswer(string? reason) => reason is not null && (SendWaitCodes.Contains(reason) || PreSendWaitCodes.Contains(reason));

    /// <summary>How Support treats a deferral code: <see cref="SendWait"/>, <see cref="PreSendWait"/>, or (any other code) <see cref="PreSend"/>.</summary>
    public static string WaitOf(string reason) =>
        SendWaitCodes.Contains(reason) ? SendWait : PreSendWaitCodes.Contains(reason) ? PreSendWait : PreSend;

    /// <summary>
    /// What a failed read of a delivery's file (<c>GET deliveries/{id}/files/{attachmentId}</c>, the open and the read of its
    /// body) means for the relay: <see cref="FileRead"/> only when Support answered, with its own error body, a 404 (the file
    /// isn't there); <see cref="SupportNoAnswer"/> for everything else, so a store that stalls, a
    /// The service restarting mid-file or a proxy's page never spends the relay's attempts, "Don't drop, resync").
    /// </summary>
    public static string ForFileRead(Exception failure)
    {
        ArgumentNullException.ThrowIfNull(failure);
        return failure is SupportServiceException { Status: 404 } answered
               and not SupportServiceUnavailableException
               && !answered.Code.StartsWith("http_", StringComparison.Ordinal)
            ? FileRead
            : SupportNoAnswer;
    }
}

/// <summary><c>POST discord/tickets</c>: <c>/ticket open</c>, with a category.</summary>
public sealed record DiscordOpenTicketRequest(
    string? ActorSub,
    string Subject,
    ulong GuildId,
    ulong ChannelId,
    ulong ApplicationId,
    DiscordActorFacts Discord,
    Guid? CategoryId = null,
    string? Content = null);

/// <summary>
/// A ticket as the bot shows it in a channel (staff see more on the console, not here). Asked for by the ticket's
/// requester, <see cref="Priority"/> is empty and <see cref="AssigneeName"/> null: empty rather than null, because a bot
/// built before this reads a null priority as a broken answer.
/// </summary>
public sealed record DiscordTicket(
    long Number,
    string Subject,
    string Status,
    string Priority,
    string? CategoryName,
    string? AssigneeName,
    DateTimeOffset CreatedAt,
    ulong? ChannelId)
{
    /// <summary>On a community: the requester's Discord id, when they have one (the bot gives them a reopened ticket's new channel).</summary>
    public ulong? RequesterDiscordUserId { get; init; }
}

public sealed record DiscordTicketPage(IReadOnlyList<DiscordTicket> Items, string? NextCursor);

/// <summary>
/// <c>POST discord/tickets/{n}/actions</c>: <c>close|reopen|bind|status|assign|note</c>. <see cref="Status"/> for <c>status</c>,
/// <see cref="AssigneeSub"/> for <c>assign</c> (null unassigns; on a community <see cref="AssigneeDiscordUserId"/> with
/// <see cref="AssigneeFacts"/>, what the bot saw of them), <see cref="Content"/> for <c>note</c>, <see cref="Reason"/> for
/// <c>close</c> and <c>reopen</c>, <see cref="ChannelId"/> for <c>bind</c> (a new channel for an open ticket with none).
/// </summary>
public sealed record DiscordTicketActionRequest(
    string? ActorSub,
    string Action,
    DiscordActorFacts Discord,
    string? Status = null,
    string? AssigneeSub = null,
    string? Content = null,
    string? Reason = null,
    ulong? AssigneeDiscordUserId = null,
    ulong? ChannelId = null,
    DiscordMemberFact? AssigneeFacts = null);

/// <summary>A category as <c>/ticket-setup category</c> and the open picker see it.</summary>
public sealed record DiscordCategory(Guid Id, string Name, string? Description, string? Emoji, bool IsActive, string DefaultPriority);

/// <summary><c>POST discord/categories</c>.</summary>
public sealed record DiscordCategoryCreateRequest(
    string? ActorSub,
    string Name,
    DiscordActorFacts Discord,
    string? Description = null,
    string? Emoji = null,
    string DefaultPriority = "normal");

/// <summary>The actor of a body-less Discord command (deactivate a category).</summary>
public sealed record DiscordActorRequest(string? ActorSub, DiscordActorFacts Discord);

/// <summary><c>GET/PUT discord/settings</c>: today's <c>ticket_discord_settings</c>, per guild.</summary>
public sealed record DiscordTicketSettings(
    ulong GuildId,
    ulong? TicketChannelCategoryId,
    ulong? LogChannelId,
    ulong? AdminRoleId,
    ulong? SupportRoleId,
    int MaxOpenPerRequester,
    string? WelcomeMessage,
    string TicketMode = "channel");

public sealed record DiscordSettingsPutRequest(string? ActorSub, DiscordActorFacts Discord, DiscordTicketSettings Settings);

/// <summary>
/// <c>POST discord/channels/{channelId}/messages</c>: a message posted in a bound channel. <see cref="ActorSub"/> is the
/// author's the platform user (null when their Discord account isn't linked: the message is not recorded, as today).
/// </summary>
public sealed record DiscordMessageCaptureRequest(
    ulong DiscordUserId,
    ulong DiscordMessageId,
    string Content,
    DiscordActorFacts Discord,
    string? ActorSub = null);

/// <summary>The capture's answer: recorded once by the Discord message id (a retry answers <see cref="Recorded"/> false).</summary>
public sealed record DiscordMessageCaptureResponse(bool Recorded, string? AuthorRole = null);

/// <summary><c>GET discord/channels/{channelId}</c> (<c>/ticket info</c>).</summary>
public sealed record DiscordChannelInfo(long Number, string Subject, string Status, string Priority, string? CategoryName, string? AssigneeName, DateTimeOffset CreatedAt);

// ---- the standalone Ticket Bot: one bot, many community tenants ----

/// <summary><c>POST discord/guilds/{guildId}/resolve</c> (no tenant in the path): which community this server is.</summary>
public sealed record DiscordGuildResolveRequest(ulong ApplicationId);

/// <summary>
/// The community a server is: its tenant key (every other bot route names it), its name, and the portal's address of a
/// ticket (<see cref="TicketUrlTemplate"/>, <c>{number}</c> replaced), or null when the instance has no public address set.
/// <see cref="DeliveriesOwned"/> is false when another application owns this community's Discord deliveries (the bot
/// claims nothing for it and says so).
/// </summary>
public sealed record DiscordGuildResolution(string TenantKey, string Name, string? TicketUrlTemplate, string? PortalUrl, bool DeliveriesOwned = true)
{
    /// <summary>The server's ticket settings (null until it has any): the bot reads them here, as itself, before opening a ticket.</summary>
    public DiscordTicketSettings? Settings { get; init; }
}

/// <summary><c>POST discord/guilds/{guildId}/community</c>: makes the server a community, when its actor owns the instance.</summary>
public sealed record DiscordGuildCommunityRequest(ulong ApplicationId, string Name, DiscordActorFacts Discord);

/// <summary>The community made (or already there), as <see cref="DiscordGuildResolution"/>.</summary>
public sealed record DiscordGuildCommunityResponse(bool Created, DiscordGuildResolution Community);

/// <summary><c>GET discord/catchup</c>: a live ticket channel and the newest Discord message Support captured from it.</summary>
public sealed record DiscordCatchupChannel(long Number, ulong ChannelId, string Status, ulong? LastDiscordMessageId, ulong? RequesterDiscordUserId = null);

/// <summary>What the bot saw of one member: <see cref="Present"/> false when they left the server (no standing there).</summary>
public sealed record DiscordMemberFact(ulong UserId, bool IsAdministrator, IReadOnlyList<ulong> RoleIds, bool Present = true);

/// <summary>
/// <c>POST discord/members/facts</c>: member facts the bot saw outside a command (a role change, a member leaving, the
/// reconcile after a reconnect). Only people the instance already knows (they signed in, or the bot met them in a
/// command) are recorded; nobody gets an account from this.
/// </summary>
public sealed record DiscordMemberFactsRequest(ulong GuildId, IReadOnlyList<DiscordMemberFact> Members);

public sealed record DiscordMemberFactsResponse(int Recorded);

/// <summary><c>GET discord/members/facts</c>: the Discord users the community holds staff-like facts for (to re-check).</summary>
public sealed record DiscordFactHolders(IReadOnlyList<ulong> UserIds);

/// <summary>A problem the bot can't fix itself, as the console shows it (a code, and a sentence naming the fix).</summary>
public sealed record DiscordProblemReport(string Code, string? Detail);

/// <summary><c>POST discord/status</c>: the bot is serving this server; its open problems (empty clears them).</summary>
public sealed record DiscordStatusRequest(ulong ApplicationId, ulong GuildId, IReadOnlyList<DiscordProblemReport> Problems);
