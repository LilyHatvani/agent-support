using AgentSupport.Core.Tenants;
using AgentSupport.Core.Tickets;

namespace AgentSupport.Core.Persistence;

// The repository contracts over the community database's `support` schema (the schema migrations):
// writes are support.fn_*, every one taking the tenant id first; reads are support.vw_*, and every tenant-scoped read
// runs in a transaction that first sets support.tenant_id (SupportReadScope), so a view returns the resolved tenant's
// rows and nothing when the setting is absent.
//
// Who decides a transition: the schema's functions apply under the ticket's row lock (support_staff_transition_allowed,
// fn_support_add_message's automatic moves, the reopen guards) and answer what happened. Support.Core's
// TicketStateMachine is the same table in C#: the host runs it first (the 409 / 422 and the current status come back
// without a round trip, and the console previews the move), and the function stays the authority under concurrency.
// The two tables are held equal by Persistence/ tests (RequiresPostgres). Lane recorded this against.
//
// A refusal comes back as SupportRefusalException (SQLSTATE SU + status, the code the message carries); every 404 of
// the schema (tenant_not_found, tenant_mismatch, ticket_not_found, …) collapses to the one not_found.
//
// Declared beside this file by: uploads (SupportUploadStore), the delivery outbox (SupportOutboxStore),
// erasure jobs (SupportJobStore), transport bindings, Discord settings, the legacy checkpoint read and activation
// (SupportTransportStore). The migrator's ingest upserts and the identity merge have no functions yet.

/// <summary>Tenants (<c>support.vw_support_tenants</c>, <c>support.fn_set_tenant_issuer</c>).</summary>
public interface ISupportTenantStore
{
    /// <summary>The tenant whose <c>identity_issuer</c> is exactly <paramref name="issuer"/>, or null.</summary>
    Task<SupportTenant?> GetByIssuerAsync(string issuer, CancellationToken cancellationToken = default);

    Task<SupportTenant?> GetByKeyAsync(string key, CancellationToken cancellationToken = default);

    Task<SupportTenant?> GetByIdAsync(Guid tenantId, CancellationToken cancellationToken = default);

    /// <summary>
    /// The service's startup write: sets a NULL issuer (<see cref="SetIssuerResult.Set"/>), accepts the same value
    /// again (<see cref="SetIssuerResult.AlreadySet"/>), and refuses to change a set one
    /// (<see cref="SetIssuerResult.Conflict"/>: readiness fails; a change is a reviewed migration).
    /// </summary>
    Task<SetIssuerResult> SetIssuerAsync(string key, string issuer, CancellationToken cancellationToken = default);
}

public enum SetIssuerResult
{
    Set,
    AlreadySet,
    Conflict,
    NotFound,
}

/// <summary>Identities (<c>support_identities</c>): global, one per <c>(issuer, subject)</c>.</summary>
public interface ISupportIdentityStore
{
    /// <summary>
    /// Finds or creates the identity for a validated token's <c>(iss, sub)</c> in the tenant its issuer is bound to
    /// (anything else is not-found). A non-null <paramref name="displayName"/> refreshes the stored one.
    /// </summary>
    Task<Guid> EnsureAsync(Guid tenantId, string issuer, string subject, string? displayName = null, CancellationToken cancellationToken = default);

    /// <summary>The identity for <c>(iss, sub)</c> if one exists; never creates.</summary>
    Task<Guid?> FindAsync(string issuer, string subject, CancellationToken cancellationToken = default);

    /// <summary>The names readers are shown for <paramref name="identityIds"/>; an unknown id is absent.</summary>
    Task<IReadOnlyDictionary<Guid, SupportIdentityName>> GetNamesAsync(
        IReadOnlyCollection<Guid> identityIds, CancellationToken cancellationToken = default);
}

/// <summary>One <c>support_categories</c> row.</summary>
public sealed record SupportCategoryRecord
{
    public required Guid Id { get; init; }
    public required string Name { get; init; }
    public string? Description { get; init; }
    public string? Emoji { get; init; }
    public required bool IsActive { get; init; }
    public required int SortOrder { get; init; }
    public required string DefaultPriority { get; init; }
    public required bool AcceptsIntake { get; init; }
}

/// <summary>A category write. On update a null member is "don't change"; strings take "" to clear.</summary>
public sealed record SupportCategoryChange
{
    public string? Name { get; init; }
    public string? Description { get; init; }
    public string? Emoji { get; init; }
    public int? SortOrder { get; init; }
    public string? DefaultPriority { get; init; }
    public bool? AcceptsIntake { get; init; }
    public bool? IsActive { get; init; }
}

/// <summary>Categories (soft delete only).</summary>
public interface ISupportCategoryStore
{
    Task<IReadOnlyList<SupportCategoryRecord>> ListAsync(Guid tenantId, bool includeInactive, CancellationToken cancellationToken = default);

    Task<SupportCategoryRecord?> GetAsync(Guid tenantId, Guid categoryId, CancellationToken cancellationToken = default);

    /// <summary>Creates; a name the tenant already has is refused 409 <c>category_name_taken</c>.</summary>
    Task<Guid> CreateAsync(Guid tenantId, SupportCategoryChange category, CancellationToken cancellationToken = default);

    /// <summary>Changes only the members set.</summary>
    Task UpdateAsync(Guid tenantId, Guid categoryId, SupportCategoryChange change, CancellationToken cancellationToken = default);

    Task<bool> DeactivateAsync(Guid tenantId, Guid categoryId, CancellationToken cancellationToken = default);
}

/// <summary>A message to add.</summary>
public sealed record NewSupportMessage
{
    /// <summary>NULL only for <see cref="MessageAuthorRole.System"/>.</summary>
    public Guid? AuthorIdentityId { get; init; }
    public required MessageAuthorRole AuthorRole { get; init; }
    public required MessageVisibility Visibility { get; init; }
    public bool StaffMasked { get; init; }
    public bool IsAssistant { get; init; }
    public required string Content { get; init; }
    public required string Origin { get; init; }

    /// <summary>The idempotency key: a repeat answers the first message, <see cref="AddedMessage.Duplicate"/>.</summary>
    public string? ClientMessageId { get; init; }

    /// <summary>A captured Discord message: recorded once per tenant.</summary>
    public ulong? DiscordMessageId { get; init; }

    /// <summary>The staff composer's box; meaningless for any other author.</summary>
    public bool SetWaiting { get; init; }

    /// <summary>Files sealed for this message (seal at send): bound to it in the same transaction, or nothing is stored.</summary>
    public IReadOnlyList<SealedUpload> Attachments { get; init; } = [];
}

/// <summary>One upload sealed to its final key: the record it consumes, the copy's key, size and hash.</summary>
public sealed record SealedUpload(Guid UploadId, string ObjectKey, long SizeBytes, string Sha256);

/// <summary>A new ticket with its messages (one for a person's ticket, up to four for an intake filing) and its references.</summary>
public sealed record NewSupportTicket
{
    public required Guid RequesterIdentityId { get; init; }

    /// <summary>Who filed it when not the requester (staff, the system); null = the requester.</summary>
    public Guid? ActorIdentityId { get; init; }

    public Guid? CategoryId { get; init; }
    public required string Subject { get; init; }
    public required string Origin { get; init; }
    public required string CreatedVia { get; init; }

    /// <summary>The browser's <c>clientRequestId</c> or a filing's idempotency key: the same key yields the same ticket.</summary>
    public string? ClientRequestId { get; init; }

    public required IReadOnlyList<NewSupportMessage> Messages { get; init; }

    /// <summary>Canonical references (<see cref="References.EntityReference"/>), already validated by the adapter as the actor.</summary>
    public IReadOnlyList<References.EntityReference> Refs { get; init; } = [];

    public string? ViaCaller { get; init; }
}

/// <summary>The ticket a create answered: <see cref="Created"/> false when the request id matched an earlier one.</summary>
public sealed record CreatedTicket(Guid TicketId, long Number, bool Created);

/// <summary>A message add's answer.</summary>
public sealed record AddedMessage(Guid MessageId, long Seq, bool Duplicate, TicketStatus Status, bool StatusChanged);

/// <summary>A status-affecting write's answer: the status now and whether this call changed anything.</summary>
public sealed record StatusResult(TicketStatus Status, bool Changed);

/// <summary>Who a status change acts as (<c>fn_support_set_status</c>'s actor role).</summary>
public enum StatusActor
{
    Staff,
    Requester,

    /// <summary>A channel deleted outside the bot closes its ticket as the system.</summary>
    System,
}

/// <summary>A window of a ticket's messages, newest-anchored (today's admin windowing).</summary>
public sealed record SupportMessagePage(
    IReadOnlyList<SupportMessageRecord> Messages,
    IReadOnlyList<SupportAttachmentRecord> Attachments,
    IReadOnlyDictionary<Guid, SupportIdentityName> Names,
    bool HasMore,
    long? OldestSeq);

/// <summary>A page of ticket rows and the opaque cursor for the next.</summary>
public sealed record SupportTicketPage(IReadOnlyList<SupportTicketSummaryRecord> Items, IReadOnlyDictionary<Guid, SupportIdentityName> Names, string? NextCursor);

/// <summary>The inbox's orders (<c>sort</c>): each newest first, ties by number.</summary>
public enum TicketSort
{
    /// <summary>Last change first (the default).</summary>
    Updated,

    /// <summary>Newest ticket first.</summary>
    Created,

    /// <summary>Urgent, high, normal, low; within a priority, last change first.</summary>
    Priority,

    /// <summary>
    /// A requester's own list: last change they can see first (<see cref="SupportTicketRecord.RequesterUpdatedAt"/>). Its
    /// order and its cursor carry nothing of staff's work. Never offered to the inbox.
    /// </summary>
    RequesterUpdated,
}

/// <summary>Ticket counts per status, and how many closed tickets wait on a reopen request.</summary>
public sealed record SupportStatusCounts(int Open, int InProgress, int Waiting, int Resolved, int Closed, int Unassigned, int ReopenRequested)
{
    public int Total => Open + InProgress + Waiting + Resolved + Closed;
}

/// <summary>Today's <c>vw_support_ticket_summary</c> columns (<c>staff/summary</c>, <c>summary</c>).</summary>
public sealed record SupportSummaryRecord(
    int OpenCount,
    int UnassignedCount,
    int InProgressCount,
    int WaitingCount,
    int HighPriorityCount,
    int StaleCount,
    DateTimeOffset? OldestUnassignedAt,
    int ResolvedTodayCount);

/// <summary>A file loaded WITH its message: the message's visibility is the file's audience.</summary>
public sealed record SupportAttachmentLocation
{
    public required SupportAttachmentRecord Attachment { get; init; }
    public required MessageVisibility MessageVisibility { get; init; }
    public required string ObjectKey { get; init; }
    public required long TicketNumber { get; init; }
}

/// <summary>The inbox's filters, in <see cref="Sort"/> order.</summary>
public sealed record StaffTicketQuery
{
    public TicketSort Sort { get; init; } = TicketSort.Updated;

    /// <summary>Only this requester's tickets (the staff requester history).</summary>
    public Guid? RequesterIdentityId { get; init; }

    /// <summary>Only tickets filed this way (<c>intake</c> for <c>list_my_filed</c>).</summary>
    public string? CreatedVia { get; init; }

    /// <summary>Only tickets last changed before this instant (Today's and the webhook's "stale").</summary>
    public DateTimeOffset? UpdatedBefore { get; init; }

    public TicketStatus? Status { get; init; }
    public string? Priority { get; init; }
    public Guid? CategoryId { get; init; }
    public bool UnassignedOnly { get; init; }
    public Guid? AssigneeIdentityId { get; init; }

    /// <summary>A substring of the subject, or a ticket number.</summary>
    public string? Query { get; init; }

    public string? Origin { get; init; }
    public bool? ReopenRequested { get; init; }
    public string? Cursor { get; init; }
    public int Limit { get; init; } = 50;
}

/// <summary>Tickets, their messages, events and references.</summary>
public interface ISupportTicketStore
{
    Task<SupportTicketRecord?> GetAsync(Guid tenantId, long number, CancellationToken cancellationToken = default);

    /// <summary>The ticket with its events, references and the names they mention (messages come by <see cref="GetMessagesAsync"/>).</summary>
    Task<SupportTicketTranscript?> GetTranscriptAsync(Guid tenantId, long number, CancellationToken cancellationToken = default);

    /// <summary>
    /// Up to <paramref name="limit"/> messages before <paramref name="beforeSeq"/> (or the newest), oldest first, with
    /// their files. <paramref name="publicOnly"/> filters in SQL, so a requester's window is never short because
    /// internal notes filled it.
    /// </summary>
    Task<SupportMessagePage> GetMessagesAsync(
        Guid tenantId, long number, bool publicOnly, long? beforeSeq, int limit, CancellationToken cancellationToken = default);

    Task<SupportTicketPage> ListForRequesterAsync(
        Guid tenantId, Guid requesterIdentityId, TicketStatus? status, string? cursor, int limit, CancellationToken cancellationToken = default,
        string? createdVia = null);

    /// <summary>
    /// Tickets created after <paramref name="cursor"/> (or in the last <paramref name="initialWindow"/> without one), oldest
    /// first: the staff webhook's poll. The next cursor is the last row's, or the one passed in when nothing is new.
    /// </summary>
    Task<SupportTicketPage> ListCreatedSinceAsync(Guid tenantId, string? cursor, TimeSpan initialWindow, int limit, CancellationToken cancellationToken = default);

    /// <summary>The file with its message, or null (another ticket's id, a deleted file and a missing one read alike).</summary>
    Task<SupportAttachmentLocation?> GetAttachmentAsync(Guid tenantId, long number, Guid attachmentId, CancellationToken cancellationToken = default);

    /// <summary>Counts per status for the tenant, or for one requester.</summary>
    Task<SupportStatusCounts> CountsAsync(Guid tenantId, Guid? requesterIdentityId = null, CancellationToken cancellationToken = default);

    Task<SupportSummaryRecord> SummaryAsync(Guid tenantId, CancellationToken cancellationToken = default);

    Task<SupportTicketPage> ListForStaffAsync(Guid tenantId, StaffTicketQuery query, CancellationToken cancellationToken = default);

    /// <summary>The derived unread indicator over the requester's tickets.</summary>
    Task<bool> HasUnreadAsync(Guid tenantId, Guid requesterIdentityId, CancellationToken cancellationToken = default);

    /// <summary>Creates the ticket, its references and its messages in one transaction.</summary>
    Task<CreatedTicket> CreateAsync(Guid tenantId, NewSupportTicket ticket, CancellationToken cancellationToken = default);

    /// <summary>
    /// <see cref="CreateAsync(Guid, NewSupportTicket, CancellationToken)"/> whose first message's files are sealed inside the
    /// transaction, once the ticket's id exists (its files are keyed under it): <paramref name="sealFirstMessage"/> runs
    /// after the ticket is created and before its messages are added; its throw rolls everything back. It doesn't run for a
    /// repeated request id (the first request's ticket is answered).
    /// </summary>
    Task<CreatedTicket> CreateAsync(
        Guid tenantId, NewSupportTicket ticket, Func<CreatedTicket, CancellationToken, Task<IReadOnlyList<SealedUpload>>> sealFirstMessage,
        CancellationToken cancellationToken = default);

    /// <summary>The number of the requester's ticket an earlier create with <paramref name="clientRequestId"/> made, or null.</summary>
    Task<long?> FindByClientRequestAsync(Guid tenantId, Guid requesterIdentityId, string clientRequestId, CancellationToken cancellationToken = default);

    /// <summary>The seq of the message an earlier send with <paramref name="clientMessageId"/> stored on this ticket, or null.</summary>
    Task<long?> FindMessageByClientIdAsync(Guid tenantId, long number, string clientMessageId, CancellationToken cancellationToken = default);

    Task<AddedMessage> AddMessageAsync(Guid tenantId, long number, NewSupportMessage message, string? viaCaller = null, CancellationToken cancellationToken = default);

    Task<StatusResult> SetStatusAsync(
        Guid tenantId, long number, Guid? actorIdentityId, StatusActor actor, TicketStatus status, string? viaCaller = null, CancellationToken cancellationToken = default);

    Task<bool> SetPriorityAsync(Guid tenantId, long number, Guid actorIdentityId, string priority, string? viaCaller = null, CancellationToken cancellationToken = default);

    /// <summary>Null clears the category.</summary>
    Task<bool> SetCategoryAsync(Guid tenantId, long number, Guid actorIdentityId, Guid? categoryId, string? viaCaller = null, CancellationToken cancellationToken = default);

    /// <summary>Null unassigns; assigning an open ticket starts it.</summary>
    Task<StatusResult> AssignAsync(Guid tenantId, long number, Guid actorIdentityId, Guid? assigneeIdentityId, string? viaCaller = null, CancellationToken cancellationToken = default);

    Task ReopenAsync(Guid tenantId, long number, Guid actorIdentityId, string note, string? viaCaller = null, CancellationToken cancellationToken = default);

    Task RequestReopenAsync(Guid tenantId, long number, Guid requesterIdentityId, string? note, string? viaCaller = null, CancellationToken cancellationToken = default);

    Task DeclineReopenAsync(Guid tenantId, long number, Guid actorIdentityId, string note, string? viaCaller = null, CancellationToken cancellationToken = default);
}
