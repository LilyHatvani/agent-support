namespace AgentSupport.Core.Projection;

// The projector's output: what each audience is shown. These are the browser shapes the service writes
// (RequesterTicket / RequesterTicketSummary, StaffTicket) with its camelCase web options. The requester
// and staff shapes are separate types on purpose: a requester view has no member that could carry an assignee, a
// priority, an internal count, a staff-added reference, legal-hold data or a binding id, so no serializer
// setting and no forgotten null can leak one. Values are wire spellings (lowercase snake_case vocabularies, ISO
// instants via DateTimeOffset).

/// <summary>A category as a ticket shows it.</summary>
public sealed record CategoryView(Guid Id, string Name, string? Emoji);

/// <summary>A file as a reader is shown it: an id to ask a download for, never a URL.</summary>
public sealed record AttachmentView(Guid Id, string FileName, long SizeBytes, string ContentType, DateTimeOffset CreatedAt)
{
    /// <summary><c>web|discord|legacy</c>.</summary>
    public string Source { get; init; } = "web";
}

/// <summary>
/// A message's author as the requester sees it. A masked staff reply reads "Support Team" with no avatar; no identity
/// id ever reaches the requester (<see cref="IsMine"/> is all they need to tell their own messages apart).
/// </summary>
public sealed record RequesterAuthorView(string Role, string? DisplayName, string? AvatarUrl, bool IsMine);

public sealed record RequesterMessageView
{
    /// <summary>The message row id (an opaque handle; nothing is authorized by it).</summary>
    public required Guid Id { get; init; }
    public required long Seq { get; init; }
    public required RequesterAuthorView Author { get; init; }
    public required bool IsAssistant { get; init; }
    public required string Content { get; init; }
    public required string Origin { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required IReadOnlyList<AttachmentView> Attachments { get; init; }

    /// <summary>Retracted by a person: <see cref="Content"/> is the tombstone and no file is listed.</summary>
    public DateTimeOffset? RetractedAt { get; init; }
}

/// <summary>A timeline entry the requester sees: the requester subset of kinds, no actor.</summary>
public sealed record RequesterEventView(string Kind, string? From, string? To, string? Note, DateTimeOffset At)
{
    public long Id { get; init; }
}

/// <summary> <c>RequesterTicket</c>: no assignee, no priority, no internal counts.</summary>
public sealed record RequesterTicketView
{
    public required long Number { get; init; }
    public required string Subject { get; init; }
    public required string Status { get; init; }
    public CategoryView? Category { get; init; }
    public required string Origin { get; init; }
    public string CreatedVia { get; init; } = "web";
    public required DateTimeOffset CreatedAt { get; init; }
    public required DateTimeOffset UpdatedAt { get; init; }
    public DateTimeOffset? ClosedAt { get; init; }
    public DateTimeOffset? RedactedAt { get; init; }
    public required bool ReopenRequestPending { get; init; }

    /// <summary>Only the references the requester attached themselves.</summary>
    public required IReadOnlyList<string> Refs { get; init; }

    public required IReadOnlyList<RequesterEventView> Timeline { get; init; }
}

/// <summary> <c>RequesterTicketSummary</c>, one row of My tickets.</summary>
public sealed record RequesterTicketSummaryView
{
    public required long Number { get; init; }
    public required string Subject { get; init; }
    public required string Status { get; init; }
    public CategoryView? Category { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required DateTimeOffset UpdatedAt { get; init; }
    public DateTimeOffset? LastMessageAt { get; init; }

    /// <summary>"A reply is waiting for you": not closed, and the latest public message isn't theirs.</summary>
    public required bool HasUnreadReply { get; init; }

    public required bool ReopenRequestPending { get; init; }
}

/// <summary>An identity as staff see it: the real one, with the name support has for it.</summary>
public sealed record StaffIdentityView(Guid IdentityId, string? DisplayName, string? AvatarUrl, bool Erased)
{
    /// <summary>The identity's subject (the platform user id on the integrated tenant, for the investigation read); null once erased.</summary>
    public string? Subject { get; init; }
}

public sealed record StaffMessageView
{
    public required Guid Id { get; init; }
    public required long Seq { get; init; }
    public required string AuthorRole { get; init; }

    /// <summary>The real author, masked or not; null only for a system message.</summary>
    public StaffIdentityView? Author { get; init; }

    /// <summary>Shown to staff as "posted as Support Team".</summary>
    public required bool StaffMasked { get; init; }

    public required string Visibility { get; init; }
    public required bool IsAssistant { get; init; }
    public required string Content { get; init; }
    public required string Origin { get; init; }
    public ulong? DiscordMessageId { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public DateTimeOffset? RedactedAt { get; init; }
    public required IReadOnlyList<AttachmentView> Attachments { get; init; }

    /// <summary>Retracted by a person: <see cref="Content"/> is the tombstone and no file is listed.</summary>
    public DateTimeOffset? RetractedAt { get; init; }
}

public sealed record StaffEventView
{
    public long Id { get; init; }
    public required string Kind { get; init; }
    public StaffIdentityView? Actor { get; init; }
    public string? ViaCaller { get; init; }
    public string? From { get; init; }
    public string? To { get; init; }
    public string? Note { get; init; }
    public required string Audience { get; init; }
    public required DateTimeOffset At { get; init; }
}

public sealed record StaffRefView(string Ref, StaffIdentityView? AddedBy, DateTimeOffset? ValidatedAt);

public sealed record StaffBindingView(ulong ApplicationId, ulong GuildId, ulong ChannelId, DateTimeOffset? BoundAt);

public sealed record LegalHoldView(DateTimeOffset Until, string? Reason);

/// <summary> <c>StaffTicket</c>: requester identity + name, assignee, refs, transport binding, legal hold, counts.</summary>
public sealed record StaffTicketView
{
    public required long Number { get; init; }
    public required string Subject { get; init; }
    public required string Status { get; init; }
    public required string Priority { get; init; }
    public CategoryView? Category { get; init; }
    public required string Origin { get; init; }
    public required string CreatedVia { get; init; }
    public required bool Migrated { get; init; }
    public required bool DiscordTainted { get; init; }
    public required StaffIdentityView Requester { get; init; }
    public StaffIdentityView? Assignee { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required DateTimeOffset UpdatedAt { get; init; }
    public DateTimeOffset? ClosedAt { get; init; }
    public StaffIdentityView? ClosedBy { get; init; }
    public DateTimeOffset? RedactedAt { get; init; }
    public required bool ReopenRequestPending { get; init; }
    public LegalHoldView? LegalHold { get; init; }
    public StaffBindingView? Binding { get; init; }
    public required int PublicMessageCount { get; init; }
    public required int InternalNoteCount { get; init; }
    public required int AttachmentCount { get; init; }
    public required IReadOnlyList<StaffRefView> Refs { get; init; }
    public required IReadOnlyList<StaffEventView> Timeline { get; init; }
}

/// <summary>One inbox row.</summary>
public sealed record StaffTicketSummaryView
{
    public required long Number { get; init; }
    public required string Subject { get; init; }
    public required string Status { get; init; }
    public required string Priority { get; init; }
    public CategoryView? Category { get; init; }
    public required string Origin { get; init; }
    public required StaffIdentityView Requester { get; init; }
    public StaffIdentityView? Assignee { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required DateTimeOffset UpdatedAt { get; init; }
    public DateTimeOffset? LastMessageAt { get; init; }
    public required bool ReopenRequestPending { get; init; }
    public required int PublicMessageCount { get; init; }
    public required int InternalNoteCount { get; init; }
    public required int AttachmentCount { get; init; }
}
