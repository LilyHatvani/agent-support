namespace AgentSupport.Client.Wire;

// The platform caller's routes, under /api/internal/helpdesk/tenants/{t}/. Statuses, roles and
// visibilities are the wire spellings (open, in_progress, …; requester|system|staff; public|internal).

/// <summary>
/// One message of a filing: today's up-to-four (public assistant summary, reporter transcript, internal dossier, internal
/// misuse note), or "Ask the reporter"'s question: <see cref="AuthorRole"/> <c>staff</c>, public, with
/// <see cref="AuthorSub"/> the staffer who asked. <c>staff</c> and <see cref="AuthorSub"/> belong to a
/// <c>createdVia: "staff"</c> filing only; any other filing carrying them is refused (400).
/// </summary>
public sealed record FilingMessage(
    string ClientMessageId,
    string AuthorRole,
    bool IsAssistant,
    string Visibility,
    string Content,
    string? AuthorSub = null);

/// <summary>
/// <c>POST filings</c>: an assistant's escalation, a "this wasn't me" security report, or "Ask the reporter"
/// (<c>createdVia: "staff"</c>). <see cref="TicketNumber"/> appends to an existing filing (only when
/// <see cref="ActorSub"/> is its requester, else 404); a repeated <see cref="FilingMessage.ClientMessageId"/> is skipped.
/// On a staff filing <see cref="ActorSub"/> is the reporter, who becomes the requester; its one message is the staffer's
/// public question, and the ticket opens waiting on the reporter. A staff filing never appends (<see cref="TicketNumber"/>
/// set is 400) and carries no category or references; the same <see cref="IdempotencyKey"/> answers the same ticket. A
/// repeat of a staff filing (the first answer lost) carries its question's <see cref="FilingMessage.ClientMessageId"/>
/// unchanged, or it is refused 400. Any answer that isn't a success (a 5xx, or a refusal such as the reporter erased
/// meanwhile) may come after the ticket committed: the repeat with the same key and the same id tells the reporter, once.
/// </summary>
public sealed record FilingRequest(
    string ActorSub,
    string CreatedVia,
    string Subject,
    string IdempotencyKey,
    IReadOnlyList<FilingMessage> Messages,
    Guid? CategoryId = null,
    IReadOnlyList<string>? Refs = null,
    long? TicketNumber = null);

/// <summary>
/// <c>GET tickets/{number}/status</c> (platform): where a ticket stands, for the filed-report case page after the
/// switch. No subject, no text.
/// </summary>
public sealed record PlatformTicketStatus(long Number, string Status, DateTimeOffset UpdatedAt, DateTimeOffset? ClosedAt);

/// <summary>The filing's ticket number (the plan's <c>{ ticketId: number }</c>: the number is the ticket's id to the platform).</summary>
public sealed record FilingResponse(long TicketId);

/// <summary><c>GET people/{sub}/unread</c>.</summary>
public sealed record UnreadResponse(bool HasUnread);

/// <summary>One of a person's tickets, in the requester projection.</summary>
public sealed record PersonTicketSummary(
    long Number,
    string Subject,
    string Status,
    string CreatedVia,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    bool HasUnreadReply);

/// <summary><c>GET people/{sub}/tickets?createdVia=…</c> (intake's <c>list_my_filed</c>, migrated filings included).</summary>
public sealed record PersonTicketPage(IReadOnlyList<PersonTicketSummary> Items, string? NextCursor);

/// <summary><c>GET summary</c>: today's <c>vw_support_ticket_summary</c> columns (Today's Support row, the staff webhook).</summary>
public sealed record SupportSummary(
    int OpenCount,
    int UnassignedCount,
    int InProgressCount,
    int WaitingCount,
    int HighPriorityCount,
    int StaleCount,
    DateTimeOffset? OldestUnassignedAt,
    int ResolvedTodayCount);

/// <summary>One row of <c>GET tickets</c> / <c>GET tickets/created-since</c>: what Today and the staff webhook list.</summary>
public sealed record ServiceTicketRow(
    long Number,
    string Subject,
    string Status,
    string Priority,
    string? CategoryName,
    bool Assigned,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);

public sealed record ServiceTicketPage(IReadOnlyList<ServiceTicketRow> Items, string? NextCursor);

/// <summary><c>POST identities/merge</c>: an orphan account merged into another.</summary>
public sealed record IdentityMergeRequest(string FromSub, string ToSub);

public sealed record IdentityMergeResponse(int MovedTickets);

/// <summary><c>POST erasures</c>: account deletion's erasure job.</summary>
public sealed record ErasureRequest(string Sub);

public sealed record ErasureCreated(Guid JobId);

/// <summary>One target of an erasure job: a ticket's rows, one object, a Discord binding.</summary>
public sealed record ErasureTarget(
    string Kind,
    string Ref,
    string State,
    string? Reason = null,
    DateTimeOffset? HoldUntil = null,
    string? LastError = null);

/// <summary>
/// <c>GET erasures/{jobId}</c>. <see cref="State"/> stays <c>pending</c> until every target is done; the platform never reports
/// "erased" before it is.
/// </summary>
public sealed record ErasureStatus(Guid JobId, string State, IReadOnlyList<ErasureTarget> Targets, DateTimeOffset? CompletedAt = null);
