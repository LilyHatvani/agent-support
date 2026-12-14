using System.Text.Json;
using AgentSupport.Core.Persistence;
using Dapper;
using Npgsql;

namespace AgentSupport.Core.Requests;

/// <summary>A tenant's request kind (<c>support.vw_support_request_kinds</c>): a default or the tenant's own.</summary>
public sealed record RequestKind(string Kind, string Label, string? Description, string Form, bool IsActive, int SortOrder, bool IsDefault);

/// <summary>The bug form's fields, as the reporter wrote them (each optional).</summary>
public sealed record RequestBugFields(
    string? AffectedArea = null, string? ExpectedResult = null, string? ActualResult = null, string? Steps = null,
    string? Environment = null, string? Frequency = null)
{
    public bool IsEmpty =>
        AffectedArea is null && ExpectedResult is null && ActualResult is null && Steps is null && Environment is null && Frequency is null;
}

/// <summary>A filing to make (<c>fn_support_file_request</c>). <see cref="FilingId"/> is chosen first: its files' keys name it.</summary>
public sealed record NewRequestFiling
{
    public required Guid ReporterIdentityId { get; init; }
    public required Guid FilingId { get; init; }
    public required string Kind { get; init; }
    public required string Title { get; init; }
    public string? Summary { get; init; }
    public RequestBugFields? Bug { get; init; }
    public required string Source { get; init; }
    public string? ClientRequestId { get; init; }
    public IReadOnlyList<SealedUpload> Files { get; init; } = [];
    public string? ViaCaller { get; init; }
}

public sealed record FiledRequest(Guid RequestId, long Number, Guid FilingId, bool Created);

/// <summary>A request as staff read it (<c>support.vw_support_requests</c>).</summary>
public sealed record SupportRequestRecord
{
    public required Guid Id { get; init; }
    public required long Number { get; init; }
    public required string Kind { get; init; }
    public required string KindLabel { get; init; }
    public required string KindForm { get; init; }
    public required string Title { get; init; }
    public required string Status { get; init; }
    public required string Priority { get; init; }
    public string? Area { get; init; }
    public Guid? AssigneeIdentityId { get; init; }
    public string? AssigneeDisplayName { get; init; }
    public long? DuplicateOfNumber { get; init; }
    public string? ResolutionNote { get; init; }
    public string? ShippedRef { get; init; }
    public required DateTimeOffset StatusChangedAt { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public required DateTimeOffset UpdatedAt { get; init; }
    public required int FilingCount { get; init; }
    public required int ReporterCount { get; init; }

    /// <summary>When the reporter-facing outcome note was last written, if ever by an event.</summary>
    public DateTimeOffset? ResolutionSetAt { get; init; }
}

/// <summary>One filing: its reporter (as they are now) and their words (<c>support.vw_support_request_filings</c>).</summary>
public sealed record RequestFilingRecord
{
    public required Guid Id { get; init; }
    public required Guid RequestId { get; init; }
    public required long Number { get; init; }
    public required long OriginNumber { get; init; }
    public required Guid ReporterIdentityId { get; init; }
    public string? ReporterDisplayName { get; init; }
    public required bool ReporterErased { get; init; }
    public required string Source { get; init; }
    public required string Title { get; init; }
    public string? Summary { get; init; }
    public required RequestBugFields Bug { get; init; }
    public required DateTimeOffset FiledAt { get; init; }
    public DateTimeOffset? RedactedAt { get; init; }
    public required int FileCount { get; init; }
}

/// <summary>A filing's file (<c>support.vw_support_request_files</c>).</summary>
public sealed record RequestFileRecord(
    Guid Id, Guid FilingId, Guid RequestId, Guid UploaderIdentityId, string ObjectKey, string FileName, long SizeBytes, string ContentType);

/// <summary>One event as staff read it: both notes, the actor, what a revert needs.</summary>
public sealed record RequestEventRecord
{
    public required long Id { get; init; }
    public required string Kind { get; init; }
    public Guid? ActorIdentityId { get; init; }
    public string? ActorDisplayName { get; init; }
    public string? FromStatus { get; init; }
    public string? ToStatus { get; init; }
    public string? Note { get; init; }
    public string? StaffNote { get; init; }
    public string? Ref { get; init; }
    public Guid? FilingId { get; init; }
    public required string DetailJson { get; init; }
    public long? RevertsEventId { get; init; }
    public long? RevertedByEventId { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }

    /// <summary>Whether this kind of change has a one-click reverse (a revert of a revert too, except an un-merge).</summary>
    public bool IsRevertible =>
        RevertedByEventId is null && Kind switch
        {
            "merged_into" or "merged_in" or "shipped" => true,
            "status" => FromStatus is not null && FromStatus != ToStatus && !DetailJson.Contains("\"unshipped\"", StringComparison.Ordinal),
            "fields" => DetailJson.Contains("\"after\"", StringComparison.Ordinal)
                        && !DetailJson.Contains("[removed - account removed]", StringComparison.Ordinal),
            _ => false,
        };
}

/// <summary>
/// One event as a reporter may read it (<c>support.vw_support_request_reporter_events</c>): no actor, no staff note, no
/// detail. <see cref="FilingIds"/> names the filings it is about (null: the whole request's).
/// </summary>
public sealed record ReporterEventRecord(
    long Id, string Kind, string? FromStatus, string? ToStatus, string? Note, string? ShippedRef, IReadOnlyList<Guid>? FilingIds,
    DateTimeOffset CreatedAt);

/// <summary>A ticket a request opened to ask its reporter, and where it stands (<c>support.vw_support_request_links</c>).</summary>
public sealed record RequestLinkRecord(
    Guid FilingId, long TicketNumber, string TicketStatus, Guid TicketRequesterIdentityId, bool Answered, DateTimeOffset CreatedAt);

/// <summary>The staff queue's filters. <see cref="Status"/>: null every status, "open" every one not closed, else one.</summary>
public sealed record RequestQueueQuery
{
    public string? Kind { get; init; }
    public string? Status { get; init; }
    public Guid? AssigneeIdentityId { get; init; }
    public bool UnassignedOnly { get; init; }

    /// <summary>Only requests numbered below this (the next page).</summary>
    public long? BeforeNumber { get; init; }

    public int Limit { get; init; } = 50;
}

/// <summary>A count of requests of one kind in one status.</summary>
public sealed record RequestCount(string Kind, string Status, int Count);

/// <summary>What a reporter's list shows of one of their requests: where it lives now, and their own first filing there.</summary>
public sealed record ReporterRequestSummary(
    long Number, string Kind, string KindLabel, string KindForm, string Status, string MyTitle, DateTimeOffset FiledAt, DateTimeOffset UpdatedAt,
    bool AskedSomeoneElse = false)
{
    /// <summary>The status as this reporter reads it (<see cref="RequestVocabulary.ReporterLabel"/>).</summary>
    public string StatusLabel => RequestVocabulary.ReporterLabel(Status, KindForm, AskedSomeoneElse);
}

public sealed record RequestStatusChange(long Number, string FromStatus, string ToStatus, long? EventId, bool Changed);

public sealed record RequestMerge(long Number, long IntoNumber, int MovedFilings, long EventId);

public sealed record RequestAsked(long Number, long TicketNumber, Guid ReporterIdentityId, bool Created);

/// <summary>
/// Requests (<c>0005_requests.sql</c>): writes are its <c>fn_*</c>, reads its tenant-scoped <c>vw_*</c>, each in a transaction
/// scoped to the tenant (<see cref="SupportDb"/>). Who may call what is the routes' (staff's capabilities, a reporter's own
/// filings); what a reporter may read of a request is <see cref="RequestAudience"/>'s.
/// </summary>
public sealed class SupportRequestStore(NpgsqlDataSource dataSource)
{
    public const int MaxQueuePage = 100;

    // ===== Kinds =====

    public Task<IReadOnlyList<RequestKind>> KindsAsync(Guid tenantId, CancellationToken cancellationToken) =>
        SupportDb.ReadAsync<IReadOnlyList<RequestKind>>(dataSource, tenantId, async (c, tx) =>
            (await c.QueryAsync<KindRow>(new CommandDefinition(
                "SELECT kind, label, description, form, is_active, sort_order, is_default FROM support.vw_support_request_kinds " +
                "WHERE tenant_id = @tenantId ORDER BY sort_order, label, kind", new { tenantId }, tx, cancellationToken: cancellationToken)))
            .Select(r => new RequestKind(r.kind, r.label, r.description, r.form, r.is_active, r.sort_order, r.is_default)).ToArray(),
            cancellationToken);

    /// <summary>Adds or changes a kind (a default's too); null keeps a field. 422 <c>request_kind_invalid</c>.</summary>
    public Task UpsertKindAsync(Guid tenantId, string kind, string? label, string? description, string? form, bool? isActive, int? sortOrder,
        CancellationToken cancellationToken) =>
        SupportDb.WriteAsync(dataSource, tenantId, (c, tx) => c.ExecuteAsync(new CommandDefinition(
            "SELECT support.fn_support_upsert_request_kind(@tenantId, @kind, @label, @description, @form, @isActive, @sortOrder)",
            new { tenantId, kind, label, description, form, isActive, sortOrder }, tx, cancellationToken: cancellationToken)), cancellationToken);

    // ===== Filing =====

    /// <summary>The request this reporter already filed under <paramref name="clientRequestId"/>, if any (a repeat's answer).</summary>
    public Task<long?> FindByClientRequestAsync(Guid tenantId, Guid reporterIdentityId, string clientRequestId, CancellationToken cancellationToken) =>
        SupportDb.ReadAsync(dataSource, tenantId, (c, tx) => c.QuerySingleOrDefaultAsync<long?>(new CommandDefinition(
            "SELECT number FROM support.vw_support_request_filings WHERE tenant_id = @tenantId AND reporter_identity_id = @reporterIdentityId " +
            "AND client_request_id = @clientRequestId", new { tenantId, reporterIdentityId, clientRequestId }, tx, cancellationToken: cancellationToken)),
            cancellationToken);

    public Task<FiledRequest> FileAsync(Guid tenantId, NewRequestFiling filing, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filing);
        var bug = filing.Bug is { IsEmpty: false } b
            ? JsonSerializer.Serialize(new
            {
                affectedArea = b.AffectedArea, expectedResult = b.ExpectedResult, actualResult = b.ActualResult,
                steps = b.Steps, environment = b.Environment, frequency = b.Frequency,
            })
            : null;
        var files = JsonSerializer.Serialize(filing.Files.Select(f => new { uploadId = f.UploadId, objectKey = f.ObjectKey, sizeBytes = f.SizeBytes, sha256 = f.Sha256 }));
        return SupportDb.WriteAsync(dataSource, tenantId, async (c, tx) =>
        {
            var row = await c.QuerySingleAsync<FiledRow>(new CommandDefinition(
                "SELECT request_id, number, filing_id, created FROM support.fn_support_file_request(@tenantId, @reporter, @filingId, @kind, @title, " +
                "@summary, @bug::jsonb, @source, @clientRequestId, @files::jsonb, @viaCaller)",
                new
                {
                    tenantId, reporter = filing.ReporterIdentityId, filingId = filing.FilingId, kind = filing.Kind, title = filing.Title,
                    summary = filing.Summary, bug, source = filing.Source, clientRequestId = filing.ClientRequestId, files, viaCaller = filing.ViaCaller,
                }, tx, cancellationToken: cancellationToken));
            return new FiledRequest(row.request_id, row.number, row.filing_id, row.created);
        }, cancellationToken);
    }

    // ===== Staff reads =====

    public Task<IReadOnlyList<SupportRequestRecord>> QueueAsync(Guid tenantId, RequestQueueQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var limit = Math.Clamp(query.Limit, 1, MaxQueuePage);
        return SupportDb.ReadAsync<IReadOnlyList<SupportRequestRecord>>(dataSource, tenantId, async (c, tx) =>
            (await c.QueryAsync<RequestRow>(new CommandDefinition(
                $"""
                SELECT {RequestColumns} FROM support.vw_support_requests
                WHERE tenant_id = @tenantId
                  AND (@kind::text IS NULL OR kind = @kind)
                  AND (@status::text IS NULL OR (@status = 'open' AND status NOT IN ('done', 'declined', 'duplicate')) OR status = @status)
                  AND (@assignee::uuid IS NULL OR assignee_identity_id = @assignee)
                  AND (NOT @unassigned OR assignee_identity_id IS NULL)
                  AND (@before::bigint IS NULL OR number < @before)
                ORDER BY number DESC
                LIMIT @limit
                """,
                new
                {
                    tenantId, kind = query.Kind, status = query.Status, assignee = query.AssigneeIdentityId, unassigned = query.UnassignedOnly,
                    before = query.BeforeNumber, limit,
                }, tx, cancellationToken: cancellationToken))).Select(ToRequest).ToArray(), cancellationToken);
    }

    public Task<IReadOnlyList<RequestCount>> CountsAsync(Guid tenantId, CancellationToken cancellationToken) =>
        SupportDb.ReadAsync<IReadOnlyList<RequestCount>>(dataSource, tenantId, async (c, tx) =>
            (await c.QueryAsync<CountRow>(new CommandDefinition(
                "SELECT kind, status, count(*)::int AS n FROM support.vw_support_requests WHERE tenant_id = @tenantId GROUP BY kind, status",
                new { tenantId }, tx, cancellationToken: cancellationToken))).Select(r => new RequestCount(r.kind, r.status, r.n)).ToArray(),
            cancellationToken);

    /// <summary>The oldest new (untriaged) request other than <paramref name="excludeNumber"/>, optionally of one kind.</summary>
    public Task<long?> NextWaitingAsync(Guid tenantId, long? excludeNumber, string? kind, CancellationToken cancellationToken) =>
        SupportDb.ReadAsync(dataSource, tenantId, (c, tx) => c.QuerySingleOrDefaultAsync<long?>(new CommandDefinition(
            "SELECT number FROM support.vw_support_requests WHERE tenant_id = @tenantId AND status = 'new' " +
            "AND (@exclude::bigint IS NULL OR number <> @exclude) AND (@kind::text IS NULL OR kind = @kind) ORDER BY created_at, number LIMIT 1",
            new { tenantId, exclude = excludeNumber, kind }, tx, cancellationToken: cancellationToken)), cancellationToken);

    public Task<SupportRequestRecord?> GetAsync(Guid tenantId, long number, CancellationToken cancellationToken) =>
        SupportDb.ReadAsync(dataSource, tenantId, async (c, tx) =>
            await c.QuerySingleOrDefaultAsync<RequestRow>(new CommandDefinition(
                $"SELECT {RequestColumns} FROM support.vw_support_requests WHERE tenant_id = @tenantId AND number = @number",
                new { tenantId, number }, tx, cancellationToken: cancellationToken)) is { } row ? ToRequest(row) : null, cancellationToken);

    /// <summary>The filings on a request now (a merge's included), oldest first.</summary>
    public Task<IReadOnlyList<RequestFilingRecord>> FilingsAsync(Guid tenantId, Guid requestId, CancellationToken cancellationToken) =>
        SupportDb.ReadAsync<IReadOnlyList<RequestFilingRecord>>(dataSource, tenantId, async (c, tx) =>
            (await c.QueryAsync<FilingRow>(new CommandDefinition(
                $"SELECT {FilingColumns} FROM support.vw_support_request_filings WHERE tenant_id = @tenantId AND request_id = @requestId ORDER BY filed_at, filing_id",
                new { tenantId, requestId }, tx, cancellationToken: cancellationToken))).Select(ToFiling).ToArray(), cancellationToken);

    public Task<IReadOnlyList<RequestFileRecord>> FilesAsync(Guid tenantId, IReadOnlyCollection<Guid> filingIds, CancellationToken cancellationToken) =>
        filingIds.Count == 0
            ? Task.FromResult<IReadOnlyList<RequestFileRecord>>([])
            : SupportDb.ReadAsync<IReadOnlyList<RequestFileRecord>>(dataSource, tenantId, async (c, tx) =>
                (await c.QueryAsync<FileRow>(new CommandDefinition(
                    $"SELECT {FileColumns} FROM support.vw_support_request_files WHERE tenant_id = @tenantId AND filing_id = ANY(@ids) ORDER BY created_at, file_id",
                    new { tenantId, ids = filingIds.ToArray() }, tx, cancellationToken: cancellationToken))).Select(ToFile).ToArray(), cancellationToken);

    public Task<RequestFileRecord?> GetFileAsync(Guid tenantId, Guid fileId, CancellationToken cancellationToken) =>
        SupportDb.ReadAsync(dataSource, tenantId, async (c, tx) =>
            await c.QuerySingleOrDefaultAsync<FileRow>(new CommandDefinition(
                $"SELECT {FileColumns} FROM support.vw_support_request_files WHERE tenant_id = @tenantId AND file_id = @fileId",
                new { tenantId, fileId }, tx, cancellationToken: cancellationToken)) is { } row ? ToFile(row) : null, cancellationToken);

    public Task<IReadOnlyList<RequestEventRecord>> EventsAsync(Guid tenantId, Guid requestId, CancellationToken cancellationToken) =>
        SupportDb.ReadAsync<IReadOnlyList<RequestEventRecord>>(dataSource, tenantId, async (c, tx) =>
            (await c.QueryAsync<EventRow>(new CommandDefinition(
                "SELECT event_id, kind, actor_identity_id, actor_display_name, from_status, to_status, note, staff_note, ref, filing_id, " +
                "detail::text AS detail, reverts_event_id, reverted_by_event_id, created_at " +
                "FROM support.vw_support_request_events WHERE tenant_id = @tenantId AND request_id = @requestId ORDER BY event_id",
                new { tenantId, requestId }, tx, cancellationToken: cancellationToken))).Select(r => new RequestEventRecord
                {
                    Id = r.event_id, Kind = r.kind, ActorIdentityId = r.actor_identity_id, ActorDisplayName = r.actor_display_name,
                    FromStatus = r.from_status, ToStatus = r.to_status, Note = r.note, StaffNote = r.staff_note, Ref = r.@ref,
                    FilingId = r.filing_id, DetailJson = r.detail, RevertsEventId = r.reverts_event_id, RevertedByEventId = r.reverted_by_event_id,
                    CreatedAt = SupportDb.Utc(r.created_at),
                }).ToArray(), cancellationToken);

    public Task<IReadOnlyList<RequestLinkRecord>> LinksAsync(Guid tenantId, Guid requestId, CancellationToken cancellationToken) =>
        SupportDb.ReadAsync<IReadOnlyList<RequestLinkRecord>>(dataSource, tenantId, async (c, tx) =>
            (await c.QueryAsync<LinkRow>(new CommandDefinition(
                "SELECT filing_id, ticket_number, ticket_status, ticket_requester_identity_id, answered, created_at " +
                "FROM support.vw_support_request_links WHERE tenant_id = @tenantId AND request_id = @requestId ORDER BY created_at, link_id",
                new { tenantId, requestId }, tx, cancellationToken: cancellationToken)))
            .Select(r => new RequestLinkRecord(r.filing_id, r.ticket_number, r.ticket_status, r.ticket_requester_identity_id, r.answered,
                SupportDb.Utc(r.created_at))).ToArray(), cancellationToken);

    // ===== The reporter's reads =====

    /// <summary>
    /// The requests a reporter filed (merged identities resolved), each where it lives now, newest activity first. The title
    /// is the one they filed, never the request's working title or a co-reporter's.
    /// </summary>
    public Task<IReadOnlyList<ReporterRequestSummary>> ReporterListAsync(Guid tenantId, Guid reporterIdentityId, int limit,
        CancellationToken cancellationToken) =>
        SupportDb.ReadAsync<IReadOnlyList<ReporterRequestSummary>>(dataSource, tenantId, async (c, tx) =>
            (await c.QueryAsync<ReporterRow>(new CommandDefinition(
                """
                SELECT * FROM (
                    SELECT DISTINCT ON (r.request_id)
                           r.number, r.kind, r.kind_label, r.kind_form, r.status, f.title AS my_title, f.filed_at, r.updated_at,
                           -- Someone was asked by ticket and no question to this reporter still waits on them: the neutral
                           -- label (RequestAudience's rule).
                           (EXISTS (SELECT 1 FROM support.vw_support_request_links l WHERE l.request_id = r.request_id)
                            AND NOT EXISTS (SELECT 1 FROM support.vw_support_request_links l
                                            WHERE l.request_id = r.request_id AND l.ticket_requester_identity_id = @reporterIdentityId
                                              AND l.ticket_status = 'waiting' AND NOT l.answered))
                               AS asked_someone_else
                    FROM support.vw_support_request_filings f
                    JOIN support.vw_support_requests r ON r.request_id = f.request_id
                    WHERE f.tenant_id = @tenantId AND f.reporter_identity_id = @reporterIdentityId
                    ORDER BY r.request_id, f.filed_at, f.filing_id
                ) mine
                ORDER BY mine.updated_at DESC, mine.number DESC
                LIMIT @limit
                """, new { tenantId, reporterIdentityId, limit = Math.Clamp(limit, 1, MaxQueuePage) }, tx, cancellationToken: cancellationToken)))
            .Select(r => new ReporterRequestSummary(r.number, r.kind, r.kind_label, r.kind_form, r.status, r.my_title, SupportDb.Utc(r.filed_at),
                SupportDb.Utc(r.updated_at), r.asked_someone_else)).ToArray(), cancellationToken);

    /// <summary>
    /// The request a reporter's link to <paramref name="number"/> reaches: that request when a filing of theirs is on it, the
    /// request it lives on now when one of theirs was filed there and merged away, else null (not theirs and not there read
    /// alike).
    /// </summary>
    public Task<long?> ReporterResolveAsync(Guid tenantId, Guid reporterIdentityId, long number, CancellationToken cancellationToken) =>
        SupportDb.ReadAsync(dataSource, tenantId, (c, tx) => c.QuerySingleOrDefaultAsync<long?>(new CommandDefinition(
            """
            SELECT f.number FROM support.vw_support_request_filings f
            WHERE f.tenant_id = @tenantId AND f.reporter_identity_id = @reporterIdentityId AND (f.number = @number OR f.origin_number = @number)
            ORDER BY (f.number = @number) DESC, f.filed_at
            LIMIT 1
            """, new { tenantId, reporterIdentityId, number }, tx, cancellationToken: cancellationToken)), cancellationToken);

    /// <summary>
    /// The reporter-shaped events of a request, plus the filed events of <paramref name="filingIds"/> wherever they were
    /// filed (a filing merged in keeps its "received" line). <see cref="RequestAudience"/> keeps a reader's own.
    /// </summary>
    public Task<IReadOnlyList<ReporterEventRecord>> ReporterEventsAsync(Guid tenantId, Guid requestId, IReadOnlyCollection<Guid> filingIds,
        CancellationToken cancellationToken) =>
        SupportDb.ReadAsync<IReadOnlyList<ReporterEventRecord>>(dataSource, tenantId, async (c, tx) =>
            (await c.QueryAsync<ReporterEventRow>(new CommandDefinition(
                "SELECT event_id, kind, from_status, to_status, note, shipped_ref, filing_ids, created_at " +
                "FROM support.vw_support_request_reporter_events WHERE tenant_id = @tenantId " +
                "AND (request_id = @requestId OR (kind = 'filed' AND filing_ids && @ids)) ORDER BY event_id",
                new { tenantId, requestId, ids = filingIds.ToArray() }, tx, cancellationToken: cancellationToken)))
            .Select(r => new ReporterEventRecord(r.event_id, r.kind, r.from_status, r.to_status, r.note, r.shipped_ref, r.filing_ids,
                SupportDb.Utc(r.created_at))).ToArray(), cancellationToken);

    // ===== Staff writes =====

    public Task<RequestStatusChange> SetStatusAsync(Guid tenantId, long number, Guid actorIdentityId, string status, string? note, string? staffNote,
        string? resolutionNote, string? viaCaller, CancellationToken cancellationToken) =>
        SupportDb.WriteAsync(dataSource, tenantId, async (c, tx) =>
        {
            var r = await c.QuerySingleAsync<StatusRow>(new CommandDefinition(
                "SELECT number, from_status, to_status, event_id, changed FROM support.fn_support_set_request_status(@tenantId, @number, @actor, " +
                "@status, @note, @staffNote, @resolutionNote, @viaCaller)",
                new { tenantId, number, actor = actorIdentityId, status, note, staffNote, resolutionNote, viaCaller }, tx, cancellationToken: cancellationToken));
            return new RequestStatusChange(r.number, r.from_status, r.to_status, r.event_id, r.changed);
        }, cancellationToken);

    /// <summary>The triage fields: null keeps; <paramref name="area"/> "" clears; <paramref name="clearAssignee"/> clears.</summary>
    public Task<bool> UpdateAsync(Guid tenantId, long number, Guid actorIdentityId, string? title, string? priority, string? area,
        Guid? assigneeIdentityId, bool clearAssignee, string? staffNote, string? viaCaller, CancellationToken cancellationToken) =>
        SupportDb.WriteAsync(dataSource, tenantId, (c, tx) => c.QuerySingleAsync<bool>(new CommandDefinition(
            "SELECT changed FROM support.fn_support_update_request(@tenantId, @number, @actor, @title, @priority, @area, @assignee, @clear, @staffNote, @viaCaller)",
            new { tenantId, number, actor = actorIdentityId, title, priority, area, assignee = assigneeIdentityId, clear = clearAssignee, staffNote, viaCaller },
            tx, cancellationToken: cancellationToken)), cancellationToken);

    public Task<RequestMerge> MergeAsync(Guid tenantId, long number, long intoNumber, Guid actorIdentityId, string? note, string? staffNote,
        string? viaCaller, CancellationToken cancellationToken) =>
        SupportDb.WriteAsync(dataSource, tenantId, async (c, tx) =>
        {
            var r = await c.QuerySingleAsync<MergeRow>(new CommandDefinition(
                "SELECT number, into_number, moved_filings, event_id FROM support.fn_support_merge_request(@tenantId, @number, @intoNumber, @actor, " +
                "@note, @staffNote, @viaCaller)",
                new { tenantId, number, intoNumber, actor = actorIdentityId, note, staffNote, viaCaller }, tx, cancellationToken: cancellationToken));
            return new RequestMerge(r.number, r.into_number, r.moved_filings, r.event_id);
        }, cancellationToken);

    public Task<long> MarkShippedAsync(Guid tenantId, long number, Guid actorIdentityId, string shippedRef, string? note, string? staffNote,
        string? viaCaller, CancellationToken cancellationToken) =>
        SupportDb.WriteAsync(dataSource, tenantId, (c, tx) => c.QuerySingleAsync<long>(new CommandDefinition(
            "SELECT event_id FROM support.fn_support_mark_request_shipped(@tenantId, @number, @actor, @ref, @note, @staffNote, @viaCaller)",
            new { tenantId, number, actor = actorIdentityId, @ref = shippedRef, note, staffNote, viaCaller }, tx, cancellationToken: cancellationToken)),
            cancellationToken);

    public Task<RequestAsked> AskReporterAsync(Guid tenantId, long number, Guid actorIdentityId, string question, string idempotencyKey,
        Guid? filingId, string? subject, string? viaCaller, CancellationToken cancellationToken) =>
        SupportDb.WriteAsync(dataSource, tenantId, async (c, tx) =>
        {
            var r = await c.QuerySingleAsync<AskRow>(new CommandDefinition(
                "SELECT number, ticket_number, reporter_identity_id, created FROM support.fn_support_ask_request_reporter(@tenantId, @number, @actor, " +
                "@question, @key, @filingId, @subject, @viaCaller)",
                new { tenantId, number, actor = actorIdentityId, question, key = idempotencyKey, filingId, subject, viaCaller }, tx,
                cancellationToken: cancellationToken));
            return new RequestAsked(r.number, r.ticket_number, r.reporter_identity_id, r.created);
        }, cancellationToken);

    /// <summary>Reverses one change as a new event; returns the request it applied to (a merge's: the one it restored).</summary>
    public Task<long> RevertAsync(Guid tenantId, long number, long eventId, Guid actorIdentityId, string? viaCaller, CancellationToken cancellationToken) =>
        SupportDb.WriteAsync(dataSource, tenantId, (c, tx) => c.QuerySingleAsync<long>(new CommandDefinition(
            "SELECT number FROM support.fn_support_revert_request_event(@tenantId, @number, @eventId, @actor, @viaCaller)",
            new { tenantId, number, eventId, actor = actorIdentityId, viaCaller }, tx, cancellationToken: cancellationToken)), cancellationToken);

    // ===== rows =====

    private const string RequestColumns =
        "request_id, number, kind, kind_label, kind_form, title, status, priority, area, assignee_identity_id, assignee_display_name, " +
        "duplicate_of_number, resolution_note, shipped_ref, status_changed_at, created_at, updated_at, filing_count, reporter_count, resolution_set_at";

    private const string FilingColumns =
        "filing_id, request_id, number, origin_number, reporter_identity_id, reporter_display_name, reporter_erased, source, title, summary, " +
        "affected_area, expected_result, actual_result, steps, environment, frequency, filed_at, redacted_at, file_count";

    private const string FileColumns = "file_id, filing_id, request_id, uploader_identity_id, object_key, file_name, size_bytes, content_type";

    private static SupportRequestRecord ToRequest(RequestRow r) => new()
    {
        Id = r.request_id, Number = r.number, Kind = r.kind, KindLabel = r.kind_label, KindForm = r.kind_form, Title = r.title,
        Status = r.status, Priority = r.priority, Area = r.area, AssigneeIdentityId = r.assignee_identity_id,
        AssigneeDisplayName = r.assignee_display_name, DuplicateOfNumber = r.duplicate_of_number, ResolutionNote = r.resolution_note,
        ShippedRef = r.shipped_ref, StatusChangedAt = SupportDb.Utc(r.status_changed_at), CreatedAt = SupportDb.Utc(r.created_at),
        UpdatedAt = SupportDb.Utc(r.updated_at), FilingCount = (int)r.filing_count, ReporterCount = (int)r.reporter_count,
        ResolutionSetAt = SupportDb.Utc(r.resolution_set_at),
    };

    private static RequestFilingRecord ToFiling(FilingRow r) => new()
    {
        Id = r.filing_id, RequestId = r.request_id, Number = r.number, OriginNumber = r.origin_number, ReporterIdentityId = r.reporter_identity_id,
        ReporterDisplayName = r.reporter_display_name, ReporterErased = r.reporter_erased, Source = r.source, Title = r.title, Summary = r.summary,
        Bug = new RequestBugFields(r.affected_area, r.expected_result, r.actual_result, r.steps, r.environment, r.frequency),
        FiledAt = SupportDb.Utc(r.filed_at), RedactedAt = SupportDb.Utc(r.redacted_at), FileCount = (int)r.file_count,
    };

    private static RequestFileRecord ToFile(FileRow r) =>
        new(r.file_id, r.filing_id, r.request_id, r.uploader_identity_id, r.object_key, r.file_name, r.size_bytes, r.content_type);

#pragma warning disable IDE1006 // snake_case mirrors the views' columns
    private sealed class KindRow
    {
        public string kind { get; init; } = "";
        public string label { get; init; } = "";
        public string? description { get; init; }
        public string form { get; init; } = "";
        public bool is_active { get; init; }
        public int sort_order { get; init; }
        public bool is_default { get; init; }
    }

    private sealed class FiledRow
    {
        public Guid request_id { get; init; }
        public long number { get; init; }
        public Guid filing_id { get; init; }
        public bool created { get; init; }
    }

    private sealed class RequestRow
    {
        public Guid request_id { get; init; }
        public long number { get; init; }
        public string kind { get; init; } = "";
        public string kind_label { get; init; } = "";
        public string kind_form { get; init; } = "";
        public string title { get; init; } = "";
        public string status { get; init; } = "";
        public string priority { get; init; } = "";
        public string? area { get; init; }
        public Guid? assignee_identity_id { get; init; }
        public string? assignee_display_name { get; init; }
        public long? duplicate_of_number { get; init; }
        public string? resolution_note { get; init; }
        public string? shipped_ref { get; init; }
        public DateTime status_changed_at { get; init; }
        public DateTime created_at { get; init; }
        public DateTime updated_at { get; init; }
        public long filing_count { get; init; }
        public long reporter_count { get; init; }
        public DateTime? resolution_set_at { get; init; }
    }

    private sealed class FilingRow
    {
        public Guid filing_id { get; init; }
        public Guid request_id { get; init; }
        public long number { get; init; }
        public long origin_number { get; init; }
        public Guid reporter_identity_id { get; init; }
        public string? reporter_display_name { get; init; }
        public bool reporter_erased { get; init; }
        public string source { get; init; } = "";
        public string title { get; init; } = "";
        public string? summary { get; init; }
        public string? affected_area { get; init; }
        public string? expected_result { get; init; }
        public string? actual_result { get; init; }
        public string? steps { get; init; }
        public string? environment { get; init; }
        public string? frequency { get; init; }
        public DateTime filed_at { get; init; }
        public DateTime? redacted_at { get; init; }
        public long file_count { get; init; }
    }

    private sealed class FileRow
    {
        public Guid file_id { get; init; }
        public Guid filing_id { get; init; }
        public Guid request_id { get; init; }
        public Guid uploader_identity_id { get; init; }
        public string object_key { get; init; } = "";
        public string file_name { get; init; } = "";
        public long size_bytes { get; init; }
        public string content_type { get; init; } = "";
    }

    private sealed class EventRow
    {
        public long event_id { get; init; }
        public string kind { get; init; } = "";
        public Guid? actor_identity_id { get; init; }
        public string? actor_display_name { get; init; }
        public string? from_status { get; init; }
        public string? to_status { get; init; }
        public string? note { get; init; }
        public string? staff_note { get; init; }
        public string? @ref { get; init; }
        public Guid? filing_id { get; init; }
        public string detail { get; init; } = "{}";
        public long? reverts_event_id { get; init; }
        public long? reverted_by_event_id { get; init; }
        public DateTime created_at { get; init; }
    }

    private sealed class ReporterEventRow
    {
        public long event_id { get; init; }
        public string kind { get; init; } = "";
        public string? from_status { get; init; }
        public string? to_status { get; init; }
        public string? note { get; init; }
        public string? shipped_ref { get; init; }
        public Guid[]? filing_ids { get; init; }
        public DateTime created_at { get; init; }
    }

    private sealed class LinkRow
    {
        public Guid filing_id { get; init; }
        public long ticket_number { get; init; }
        public string ticket_status { get; init; } = "";
        public Guid ticket_requester_identity_id { get; init; }
        public bool answered { get; init; }
        public DateTime created_at { get; init; }
    }

    private sealed class CountRow
    {
        public string kind { get; init; } = "";
        public string status { get; init; } = "";
        public int n { get; init; }
    }

    private sealed class ReporterRow
    {
        public long number { get; init; }
        public string kind { get; init; } = "";
        public string kind_label { get; init; } = "";
        public string kind_form { get; init; } = "";
        public string status { get; init; } = "";
        public string my_title { get; init; } = "";
        public DateTime filed_at { get; init; }
        public DateTime updated_at { get; init; }
        public bool asked_someone_else { get; init; }
    }

    private sealed class StatusRow
    {
        public long number { get; init; }
        public string from_status { get; init; } = "";
        public string to_status { get; init; } = "";
        public long? event_id { get; init; }
        public bool changed { get; init; }
    }

    private sealed class MergeRow
    {
        public long number { get; init; }
        public long into_number { get; init; }
        public int moved_filings { get; init; }
        public long event_id { get; init; }
    }

    private sealed class AskRow
    {
        public long number { get; init; }
        public long ticket_number { get; init; }
        public Guid reporter_identity_id { get; init; }
        public bool created { get; init; }
    }
#pragma warning restore IDE1006
}
