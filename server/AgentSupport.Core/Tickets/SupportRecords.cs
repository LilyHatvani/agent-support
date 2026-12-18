namespace AgentSupport.Core.Tickets;

/// <summary>
/// One ticket as <c>support.vw_support_tickets</c> reads it (<c>support_tickets</c>), plus two derived facts the
/// view supplies: whether a reopen request is pending (the latest of <c>reopen_requested</c> / <c>reopened</c> /
/// <c>reopen_declined</c> is a request) and the live transport binding. This is the engine's full knowledge of a ticket;
/// what any reader may see of it is <see cref="Projection.Audience"/>'s to decide.
/// </summary>
public sealed record SupportTicketRecord
{
    public required Guid Id { get; init; }
    public required Guid TenantId { get; init; }

    /// <summary>Per-tenant; a migrated ticket's number is its legacy id.</summary>
    public required long Number { get; init; }

    public Guid? CategoryId { get; init; }
    public string? CategoryName { get; init; }
    public string? CategoryEmoji { get; init; }

    public required Guid RequesterIdentityId { get; init; }
    public Guid? AssigneeIdentityId { get; init; }

    public required TicketStatus Status { get; init; }

    /// <summary><c>low|normal|high|urgent</c>.</summary>
    public required string Priority { get; init; }

    public required string Subject { get; init; }

    /// <summary><c>web|discord</c>, immutable.</summary>
    public required string Origin { get; init; }

    /// <summary><c>web|discord|intake|security_report|staff</c>.</summary>
    public required string CreatedVia { get; init; }

    public bool Migrated { get; init; }
    public bool DiscordTainted { get; init; }

    public DateTimeOffset? LegalHoldUntil { get; init; }
    public string? LegalHoldReason { get; init; }

    public DateTimeOffset? ClosedAt { get; init; }
    public Guid? ClosedByIdentityId { get; init; }

    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>The last change of the row, whoever made it. Staff's: an internal note, a priority or an assignment moves it.</summary>
    public required DateTimeOffset UpdatedAt { get; init; }

    /// <summary>
    /// The requester's "updated": opened, closed, the last public message, the last event they read or the last category move
    /// (they read the category), whichever is latest.
    /// Null where the read didn't ask for it (the staff lists); a requester's view refuses to be built then
    /// (<see cref="RequireRequesterUpdatedAt"/>), never falling back to <see cref="UpdatedAt"/>.
    /// </summary>
    public DateTimeOffset? RequesterUpdatedAt { get; init; }

    /// <summary><see cref="RequesterUpdatedAt"/>, or a failure: a requester is never shown staff's time in its place.</summary>
    public DateTimeOffset RequireRequesterUpdatedAt() => RequesterUpdatedAt
        ?? throw new InvalidOperationException("This ticket was read without its requester's time, so it can't be shown to them.");

    /// <summary>Set when the requester was erased. A redacted ticket is never reopened.</summary>
    public DateTimeOffset? RedactedAt { get; init; }

    public bool ReopenRequestPending { get; init; }

    public SupportTransportBinding? Binding { get; init; }
}

/// <summary>A ticket's live <c>support_transport_bindings</c> row (the Discord channel it is mirrored to).</summary>
public sealed record SupportTransportBinding(ulong ApplicationId, ulong GuildId, ulong ChannelId, DateTimeOffset? BoundAt = null);

/// <summary>One <c>support_messages</c> row.</summary>
public sealed record SupportMessageRecord
{
    public required Guid Id { get; init; }
    public required Guid TicketId { get; init; }

    /// <summary>The cursor: the identity column, ascending in insertion order.</summary>
    public required long Seq { get; init; }

    /// <summary>NULL only for <see cref="MessageAuthorRole.System"/>.</summary>
    public Guid? AuthorIdentityId { get; init; }

    public required MessageAuthorRole AuthorRole { get; init; }
    public required MessageVisibility Visibility { get; init; }

    /// <summary>Posted as "Support Team" (today's <c>is_anonymous</c>).</summary>
    public bool StaffMasked { get; init; }

    public bool IsAssistant { get; init; }
    public required string Content { get; init; }

    /// <summary><c>web|discord</c>.</summary>
    public required string Origin { get; init; }

    public ulong? DiscordMessageId { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? RedactedAt { get; init; }
}

/// <summary>One <c>support_attachments</c> row. It has no visibility of its own: its message's is its.</summary>
public sealed record SupportAttachmentRecord
{
    public required Guid Id { get; init; }
    public required Guid TicketId { get; init; }
    public required Guid MessageId { get; init; }
    public required string FileName { get; init; }
    public required long SizeBytes { get; init; }
    public required string ContentType { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary><c>web|discord|legacy</c>.</summary>
    public string Source { get; init; } = "web";
}

/// <summary>One <c>support_ticket_events</c> row (append-only).</summary>
public sealed record SupportEventRecord
{
    public required long Id { get; init; }
    public required Guid TicketId { get; init; }
    public required TicketEventKind Kind { get; init; }
    public Guid? ActorIdentityId { get; init; }

    /// <summary>The service caller that caused it (<c>platform</c>, <c>bot</c>…), when one did.</summary>
    public string? ViaCaller { get; init; }

    public string? FromValue { get; init; }
    public string? ToValue { get; init; }
    public string? Note { get; init; }
    public required SupportAudience Audience { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
}

/// <summary>One <c>support_ticket_refs</c> row: an opaque typed reference.</summary>
public sealed record SupportTicketRefRecord
{
    /// <summary>The canonical <c>kind:id</c> text (<see cref="References.EntityReference"/>).</summary>
    public required string Ref { get; init; }

    /// <summary>NULL once the adder was erased.</summary>
    public Guid? AddedByIdentityId { get; init; }
    public DateTimeOffset? ValidatedAt { get; init; }
}

/// <summary>What a reader is shown for an identity: <c>support_identities.display_name</c>, an avatar if known.</summary>
public sealed record SupportIdentityName(string? DisplayName, string? AvatarUrl = null, bool Erased = false)
{
    /// <summary>The identity's subject (the platform user id for the integrated tenant), for staff only; null once erased.</summary>
    public string? Subject { get; init; }

    /// <summary>When <see cref="DisplayName"/> was last refreshed from its source; null when never.</summary>
    public DateTimeOffset? RefreshedAt { get; init; }
}

/// <summary>
/// Everything one ticket view is projected from: the ticket, its messages (all visibilities, as stored), their files,
/// its events, its references and the names of the identities they mention. A store loads the whole set; the projector
/// decides what of it a reader sees.
/// </summary>
public sealed record SupportTicketTranscript
{
    public required SupportTicketRecord Ticket { get; init; }
    public IReadOnlyList<SupportMessageRecord> Messages { get; init; } = [];
    public IReadOnlyList<SupportAttachmentRecord> Attachments { get; init; } = [];
    public IReadOnlyList<SupportEventRecord> Events { get; init; } = [];
    public IReadOnlyList<SupportTicketRefRecord> Refs { get; init; } = [];
    public IReadOnlyDictionary<Guid, SupportIdentityName> Names { get; init; } = new Dictionary<Guid, SupportIdentityName>();

    /// <summary>
    /// The ticket's counts as the store read them, when it loaded the ticket without its messages (a ticket read; the
    /// messages come by window). Null: count <see cref="Messages"/> and <see cref="Attachments"/>.
    /// </summary>
    public SupportTicketCounts? Counts { get; init; }
}

/// <summary>
/// One ticket as a list row (<c>support.vw_support_ticket_list</c>): the ticket plus the counts and the latest public
/// message's author, which is all the derived unread indicator needs.
/// </summary>
public sealed record SupportTicketSummaryRecord
{
    public required SupportTicketRecord Ticket { get; init; }
    public int PublicMessageCount { get; init; }
    public int InternalNoteCount { get; init; }
    public int AttachmentCount { get; init; }
    public DateTimeOffset? LastPublicMessageAt { get; init; }

    /// <summary>The latest public message's author; null when it was system-authored or there is none.</summary>
    public Guid? LastPublicMessageAuthorIdentityId { get; init; }

    /// <summary>The latest public message's role, null when there is none.</summary>
    public MessageAuthorRole? LastPublicMessageAuthorRole { get; init; }
}

/// <summary>A ticket's public messages, internal notes and live files, counted by the store.</summary>
public sealed record SupportTicketCounts(int PublicMessages, int InternalNotes, int Attachments);
