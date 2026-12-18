using System.Data;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Dapper;
using AgentSupport.Core.Tickets;
using Npgsql;

namespace AgentSupport.Core.Persistence;

/// <summary>
/// <see cref="ISupportTicketStore"/> over <c>support.vw_support_tickets</c> / <c>_ticket_messages</c> / <c>_attachments</c> /
/// <c>_ticket_events</c> / <c>_ticket_refs</c> / <c>_requester_unread</c> and the ticket functions. Every read runs in a
/// transaction scoped to the tenant (<see cref="SupportDb.ReadAsync"/>) and filters on <c>tenant_id</c> as well.
/// </summary>
public sealed class SupportTicketStore(NpgsqlDataSource dataSource) : ISupportTicketStore
{
    /// <summary>The longest window a messages read returns (limit ≤ 200).</summary>
    public const int MaxMessageWindow = 200;

    /// <summary>The longest page a list returns (limit ≤ 50).</summary>
    public const int MaxListPage = 50;

    private const string TicketColumns =
        "tenant_id, ticket_id, number, category_id, category_name, requester_identity_id, requester_display_name, requester_erased, " +
        "assignee_identity_id, assignee_display_name, status, priority, subject, origin, created_via, migrated, discord_tainted, " +
        "legal_hold_until, legal_hold_reason, closed_at, closed_by_identity_id, reopen_requested, created_at, updated_at, redacted_at, " +
        "public_message_count, internal_message_count, attachment_count, last_public_message_at, last_public_author_identity_id, " +
        "last_public_author_role, live_application_id, live_guild_id, live_channel_id";

    /// <summary>
    /// The requester's "updated" (<see cref="SupportTicketRecord.RequesterUpdatedAt"/>), over one ticket view row <c>t</c>: opened,
    /// closed, the last public message, the last event of the requester's audience (a status, a reopen and its answer), or the
    /// last category move (a staff event, but the requester reads the category). Never <c>updated_at</c>, which an internal
    /// note, a priority, an assignment, a legal hold and a channel binding move too. Read from the views as they are, so it
    /// needs no migration and no deploy order.
    /// </summary>
    private const string RequesterUpdatedAt =
        "GREATEST(t.created_at, t.closed_at, t.last_public_message_at, " +
        "(SELECT max(e.created_at) FROM support.vw_support_ticket_events e " +
        "WHERE e.tenant_id = t.tenant_id AND e.ticket_id = t.ticket_id AND (e.audience = 'requester' OR e.kind = 'category'))) AS requester_updated_at";

    private const string MessageColumns =
        "ticket_id, message_id, seq, author_identity_id, author_display_name, author_erased, author_role, visibility, staff_masked, " +
        "is_assistant, content, origin, discord_message_id, created_at, redacted_at";

    // ---- reads ----

    public Task<SupportTicketRecord?> GetAsync(Guid tenantId, long number, CancellationToken cancellationToken = default) =>
        SupportDb.ReadAsync(dataSource, tenantId, async (connection, transaction) =>
        {
            var row = await TicketRowAsync(connection, transaction, tenantId, number, cancellationToken);
            return row is null ? null : ToTicket(row);
        }, cancellationToken);

    public Task<SupportTicketTranscript?> GetTranscriptAsync(Guid tenantId, long number, CancellationToken cancellationToken = default) =>
        SupportDb.ReadAsync(dataSource, tenantId, async (connection, transaction) =>
        {
            var row = await TicketRowAsync(connection, transaction, tenantId, number, cancellationToken);
            if (row is null) return null;

            var events = (await connection.QueryAsync<EventRow>(new CommandDefinition(
                "SELECT ticket_id, event_id, kind, actor_identity_id, actor_display_name, via_caller, from_value, to_value, note, audience, created_at " +
                "FROM support.vw_support_ticket_events WHERE tenant_id = @tenant_id AND ticket_id = @ticket_id ORDER BY created_at, event_id",
                new { tenant_id = tenantId, ticket_id = row.ticket_id }, transaction, cancellationToken: cancellationToken))).ToArray();
            var refs = (await connection.QueryAsync<RefRow>(new CommandDefinition(
                "SELECT ref, added_by_identity_id, validated_at FROM support.vw_support_ticket_refs " +
                "WHERE tenant_id = @tenant_id AND ticket_id = @ticket_id ORDER BY created_at, ref_row_id",
                new { tenant_id = tenantId, ticket_id = row.ticket_id }, transaction, cancellationToken: cancellationToken))).ToArray();

            var ids = new[] { row.requester_identity_id, row.assignee_identity_id, row.closed_by_identity_id }
                .Concat(events.Select(e => e.actor_identity_id))
                .Concat(refs.Select(r => r.added_by_identity_id))
                .OfType<Guid>()
                .ToHashSet();
            var names = await NamesAsync(connection, transaction, ids, cancellationToken);

            return new SupportTicketTranscript
            {
                Ticket = ToTicket(row),
                Events = events.Select(ToEvent).ToArray(),
                Refs = refs.Select(r => new SupportTicketRefRecord { Ref = r.@ref, AddedByIdentityId = r.added_by_identity_id, ValidatedAt = SupportDb.Utc(r.validated_at) }).ToArray(),
                Names = names,
                Counts = new SupportTicketCounts((int)row.public_message_count, (int)row.internal_message_count, (int)row.attachment_count),
            };
        }, cancellationToken);

    public Task<SupportMessagePage> GetMessagesAsync(
        Guid tenantId, long number, bool publicOnly, long? beforeSeq, int limit, CancellationToken cancellationToken = default)
    {
        var take = Math.Clamp(limit, 1, MaxMessageWindow);
        return SupportDb.ReadAsync(dataSource, tenantId, async (connection, transaction) =>
        {
            var rows = (await connection.QueryAsync<MessageRow>(new CommandDefinition(
                $"SELECT {MessageColumns} FROM support.vw_support_ticket_messages " +
                "WHERE tenant_id = @tenant_id AND number = @number AND (NOT @public_only OR visibility = 'public') " +
                "AND (@before::bigint IS NULL OR seq < @before::bigint) ORDER BY seq DESC LIMIT @take",
                new { tenant_id = tenantId, number, public_only = publicOnly, before = beforeSeq, take = take + 1 },
                transaction, cancellationToken: cancellationToken))).ToList();

            var hasMore = rows.Count > take;
            if (hasMore) rows.RemoveAt(rows.Count - 1);
            rows.Reverse();

            var attachments = await AttachmentsOfAsync(connection, transaction, tenantId, rows.Select(r => r.message_id).ToArray(), cancellationToken);

            var names = await NamesAsync(connection, transaction,
                rows.Select(r => r.author_identity_id).OfType<Guid>().ToHashSet(), cancellationToken);

            return new SupportMessagePage(rows.Select(ToMessage).ToArray(), attachments, names, hasMore, rows.Count == 0 ? null : rows[0].seq);
        }, cancellationToken);
    }

    public Task<SupportTicketPage> ListForRequesterAsync(
        Guid tenantId, Guid requesterIdentityId, TicketStatus? status, string? cursor, int limit, CancellationToken cancellationToken = default,
        string? createdVia = null)
    {
        var parameters = new DynamicParameters(new { requester = requesterIdentityId });
        var filter = "requester_identity_id = @requester";
        if (createdVia is not null)
        {
            filter += " AND created_via = @created_via";
            parameters.Add("created_via", createdVia);
        }
        return ListAsync(tenantId, filter, parameters, status, cursor, limit, TicketSort.RequesterUpdated, cancellationToken);
    }

    public Task<SupportTicketPage> ListCreatedSinceAsync(Guid tenantId, string? cursor, TimeSpan initialWindow, int limit, CancellationToken cancellationToken = default)
    {
        var take = Math.Clamp(limit, 1, MaxListPage);
        var after = DecodeCursor(cursor, TicketSort.Created) is { } decoded
            ? (At: decoded.At, Number: decoded.Number)
            : (At: DateTime.UtcNow - initialWindow, Number: 0L);
        return SupportDb.ReadAsync(dataSource, tenantId, async (connection, transaction) =>
        {
            var rows = (await connection.QueryAsync<TicketRow>(new CommandDefinition(
                $"SELECT {TicketColumns} FROM support.vw_support_tickets WHERE tenant_id = @tenant_id " +
                "AND (created_at, number) > (@after_at, @after_number) ORDER BY created_at, number LIMIT @take",
                new { tenant_id = tenantId, after_at = after.At, after_number = after.Number, take },
                transaction, cancellationToken: cancellationToken))).ToList();
            var names = await NamesAsync(connection, transaction,
                rows.SelectMany(r => new[] { (Guid?)r.requester_identity_id, r.assignee_identity_id }).OfType<Guid>().ToHashSet(), cancellationToken);
            // The poller keeps its place: the last row seen, else where it already was.
            var next = rows.Count > 0 ? EncodeCursor(TicketSort.Created, 0, rows[^1].created_at, rows[^1].number) : cursor ?? EncodeCursor(TicketSort.Created, 0, after.At, after.Number);
            return new SupportTicketPage(rows.Select(ToSummary).ToArray(), names, next);
        }, cancellationToken);
    }

    public Task<SupportAttachmentLocation?> GetAttachmentAsync(Guid tenantId, long number, Guid attachmentId, CancellationToken cancellationToken = default) =>
        SupportDb.ReadAsync(dataSource, tenantId, async (connection, transaction) =>
        {
            var row = await connection.QueryFirstOrDefaultAsync<AttachmentRow>(new CommandDefinition(
                "SELECT ticket_id, attachment_id, message_id, file_name, size_bytes, content_type, source, object_key, message_visibility, number, created_at " +
                "FROM support.vw_support_attachments WHERE tenant_id = @tenant_id AND number = @number AND attachment_id = @id AND deleted_at IS NULL",
                new { tenant_id = tenantId, number, id = attachmentId }, transaction, cancellationToken: cancellationToken));
            if (row is null || !SupportVocabulary.TryParseVisibility(row.message_visibility, out var visibility)) return null;
            return new SupportAttachmentLocation
            {
                Attachment = ToAttachment(row),
                MessageVisibility = visibility,
                ObjectKey = row.object_key,
                TicketNumber = row.number,
            };
        }, cancellationToken);

    public Task<SupportStatusCounts> CountsAsync(Guid tenantId, Guid? requesterIdentityId = null, CancellationToken cancellationToken = default) =>
        SupportDb.ReadAsync(dataSource, tenantId, async (connection, transaction) =>
        {
            var row = await connection.QuerySingleAsync<CountsRow>(new CommandDefinition(
                "SELECT count(*) FILTER (WHERE status = 'open') AS open, count(*) FILTER (WHERE status = 'in_progress') AS in_progress, " +
                "count(*) FILTER (WHERE status = 'waiting') AS waiting, count(*) FILTER (WHERE status = 'resolved') AS resolved, " +
                "count(*) FILTER (WHERE status = 'closed') AS closed, " +
                "count(*) FILTER (WHERE status <> 'closed' AND assignee_identity_id IS NULL) AS unassigned, " +
                "count(*) FILTER (WHERE reopen_requested) AS reopen_requested " +
                "FROM support.vw_support_tickets WHERE tenant_id = @tenant_id AND (@requester::uuid IS NULL OR requester_identity_id = @requester::uuid)",
                new { tenant_id = tenantId, requester = requesterIdentityId }, transaction, cancellationToken: cancellationToken));
            return new SupportStatusCounts((int)row.open, (int)row.in_progress, (int)row.waiting, (int)row.resolved, (int)row.closed,
                (int)row.unassigned, (int)row.reopen_requested);
        }, cancellationToken);

    public Task<SupportSummaryRecord> SummaryAsync(Guid tenantId, CancellationToken cancellationToken = default) =>
        SupportDb.ReadAsync(dataSource, tenantId, async (connection, transaction) =>
        {
            var row = await connection.QueryFirstOrDefaultAsync<SummaryRow>(new CommandDefinition(
                "SELECT open_count, unassigned_count, in_progress_count, waiting_count, high_priority_count, stale_count, " +
                "oldest_unassigned_at, resolved_today_count FROM support.vw_support_ticket_summary WHERE tenant_id = @tenant_id",
                new { tenant_id = tenantId }, transaction, cancellationToken: cancellationToken));
            return row is null
                ? new SupportSummaryRecord(0, 0, 0, 0, 0, 0, null, 0)
                : new SupportSummaryRecord((int)row.open_count, (int)row.unassigned_count, (int)row.in_progress_count, (int)row.waiting_count,
                    (int)row.high_priority_count, (int)row.stale_count, SupportDb.Utc(row.oldest_unassigned_at), (int)row.resolved_today_count);
        }, cancellationToken);

    public Task<SupportTicketPage> ListForStaffAsync(Guid tenantId, StaffTicketQuery query, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        var filters = new List<string>();
        var parameters = new DynamicParameters();
        if (query.RequesterIdentityId is { } requester) { filters.Add("requester_identity_id = @requester"); parameters.Add("requester", requester); }
        if (query.CreatedVia is { } createdVia) { filters.Add("created_via = @created_via"); parameters.Add("created_via", createdVia); }
        if (query.UpdatedBefore is { } before) { filters.Add("updated_at < @updated_before"); parameters.Add("updated_before", before.UtcDateTime); }
        if (query.Priority is { } priority) { filters.Add("priority = @priority"); parameters.Add("priority", priority); }
        if (query.CategoryId is { } category) { filters.Add("category_id = @category_id"); parameters.Add("category_id", category); }
        if (query.UnassignedOnly) filters.Add("assignee_identity_id IS NULL");
        else if (query.AssigneeIdentityId is { } assignee) { filters.Add("assignee_identity_id = @assignee"); parameters.Add("assignee", assignee); }
        if (query.Origin is { } origin) { filters.Add("origin = @origin"); parameters.Add("origin", origin); }
        if (query.ReopenRequested is { } reopen) { filters.Add("reopen_requested = @reopen_requested"); parameters.Add("reopen_requested", reopen); }
        if (!string.IsNullOrWhiteSpace(query.Query))
        {
            var text = query.Query.Trim();
            var byNumber = long.TryParse(text.TrimStart('#'), NumberStyles.None, CultureInfo.InvariantCulture, out var number);
            filters.Add(byNumber ? "(number = @q_number OR strpos(lower(subject), lower(@q)) > 0)" : "strpos(lower(subject), lower(@q)) > 0");
            parameters.Add("q", text);
            if (byNumber) parameters.Add("q_number", number);
        }
        var where = filters.Count == 0 ? "TRUE" : string.Join(" AND ", filters);
        return ListAsync(tenantId, where, parameters, query.Status, query.Cursor, query.Limit, query.Sort, cancellationToken);
    }

    public Task<bool> HasUnreadAsync(Guid tenantId, Guid requesterIdentityId, CancellationToken cancellationToken = default) =>
        SupportDb.ReadAsync(dataSource, tenantId, (connection, transaction) =>
            connection.QuerySingleAsync<bool>(new CommandDefinition(
                "SELECT COALESCE((SELECT has_unread FROM support.vw_support_requester_unread " +
                "WHERE tenant_id = @tenant_id AND requester_identity_id = @requester), FALSE)",
                new { tenant_id = tenantId, requester = requesterIdentityId }, transaction, cancellationToken: cancellationToken)), cancellationToken);

    // ---- writes ----

    public Task<CreatedTicket> CreateAsync(Guid tenantId, NewSupportTicket ticket, CancellationToken cancellationToken = default) =>
        CreateAsync(tenantId, ticket, null, cancellationToken);

    public Task<CreatedTicket> CreateAsync(
        Guid tenantId, NewSupportTicket ticket, Func<CreatedTicket, CancellationToken, Task<IReadOnlyList<SealedUpload>>>? sealFirstMessage,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        if (ticket.Messages.Count == 0) throw new ArgumentException("A ticket is created with its first message.", nameof(ticket));
        var refs = JsonSerializer.Serialize(ticket.Refs.Select(r => new { kind = References.EntityReference.KindName(r.Kind), id = r.Id }));

        return SupportDb.WriteAsync(dataSource, tenantId, async (connection, transaction) =>
        {
            var created = await connection.QuerySingleAsync<CreatedRow>(new CommandDefinition(
                "SELECT ticket_id, number, created FROM support.fn_support_create_ticket(@tenant_id, @requester, @subject, @origin, " +
                "@created_via, @actor, @category_id, @client_request_id, @refs::jsonb, @via_caller)",
                new
                {
                    tenant_id = tenantId,
                    requester = ticket.RequesterIdentityId,
                    subject = ticket.Subject,
                    origin = ticket.Origin,
                    created_via = ticket.CreatedVia,
                    actor = ticket.ActorIdentityId,
                    category_id = ticket.CategoryId,
                    client_request_id = ticket.ClientRequestId,
                    refs,
                    via_caller = ticket.ViaCaller,
                }, transaction, cancellationToken: cancellationToken));

            // A repeated request id answers the ticket its first request made, messages and all: nothing is added twice.
            var result = new CreatedTicket(created.ticket_id, created.number, created.created);
            if (created.created)
            {
                var messages = ticket.Messages.ToList();
                if (sealFirstMessage is not null)
                    messages[0] = messages[0] with { Attachments = await sealFirstMessage(result, cancellationToken) };
                foreach (var message in messages)
                    await AddMessageAsync(connection, transaction, tenantId, created.number, message, ticket.ViaCaller, cancellationToken);
            }
            return result;
        }, cancellationToken);
    }

    public Task<long?> FindByClientRequestAsync(Guid tenantId, Guid requesterIdentityId, string clientRequestId, CancellationToken cancellationToken = default) =>
        SupportDb.ReadAsync(dataSource, tenantId, (connection, transaction) =>
            connection.QueryFirstOrDefaultAsync<long?>(new CommandDefinition(
                "SELECT number FROM support.vw_support_tickets WHERE tenant_id = @tenant_id AND requester_identity_id = @requester " +
                "AND client_request_id = @client_request_id",
                new { tenant_id = tenantId, requester = requesterIdentityId, client_request_id = clientRequestId },
                transaction, cancellationToken: cancellationToken)), cancellationToken);

    public Task<long?> FindMessageByClientIdAsync(Guid tenantId, long number, string clientMessageId, CancellationToken cancellationToken = default) =>
        SupportDb.ReadAsync(dataSource, tenantId, (connection, transaction) =>
            connection.QueryFirstOrDefaultAsync<long?>(new CommandDefinition(
                "SELECT seq FROM support.vw_support_ticket_messages WHERE tenant_id = @tenant_id AND number = @number " +
                "AND client_message_id = @client_message_id",
                new { tenant_id = tenantId, number, client_message_id = clientMessageId },
                transaction, cancellationToken: cancellationToken)), cancellationToken);

    public Task<AddedMessage> AddMessageAsync(Guid tenantId, long number, NewSupportMessage message, string? viaCaller = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(message);
        return SupportDb.WriteAsync(dataSource, tenantId,
            (connection, transaction) => AddMessageAsync(connection, transaction, tenantId, number, message, viaCaller, cancellationToken), cancellationToken);
    }

    public Task<StatusResult> SetStatusAsync(
        Guid tenantId, long number, Guid? actorIdentityId, StatusActor actor, TicketStatus status, string? viaCaller = null, CancellationToken cancellationToken = default) =>
        SupportDb.WriteAsync(dataSource, tenantId, async (connection, transaction) =>
        {
            var row = await connection.QuerySingleAsync<StatusRow>(new CommandDefinition(
                "SELECT ticket_status, changed FROM support.fn_support_set_status(@tenant_id, @number, @actor_id, @actor_role, @status, @via_caller)",
                new
                {
                    tenant_id = tenantId,
                    number,
                    actor_id = actorIdentityId,
                    actor_role = actor switch { StatusActor.Staff => "staff", StatusActor.Requester => "requester", _ => "system" },
                    status = status.ToWire(),
                    via_caller = viaCaller,
                }, transaction, cancellationToken: cancellationToken));
            return new StatusResult(ParseStatus(row.ticket_status), row.changed);
        }, cancellationToken);

    public Task<bool> SetPriorityAsync(Guid tenantId, long number, Guid actorIdentityId, string priority, string? viaCaller = null, CancellationToken cancellationToken = default) =>
        SupportDb.WriteAsync(dataSource, tenantId, (connection, transaction) =>
            connection.QuerySingleAsync<bool>(new CommandDefinition(
                "SELECT changed FROM support.fn_support_set_priority(@tenant_id, @number, @actor_id, @priority, @via_caller)",
                new { tenant_id = tenantId, number, actor_id = actorIdentityId, priority, via_caller = viaCaller },
                transaction, cancellationToken: cancellationToken)), cancellationToken);

    public Task<bool> SetCategoryAsync(Guid tenantId, long number, Guid actorIdentityId, Guid? categoryId, string? viaCaller = null, CancellationToken cancellationToken = default) =>
        SupportDb.WriteAsync(dataSource, tenantId, (connection, transaction) =>
            connection.QuerySingleAsync<bool>(new CommandDefinition(
                "SELECT changed FROM support.fn_support_set_category(@tenant_id, @number, @actor_id, @category_id, @via_caller)",
                new { tenant_id = tenantId, number, actor_id = actorIdentityId, category_id = categoryId, via_caller = viaCaller },
                transaction, cancellationToken: cancellationToken)), cancellationToken);

    public Task<StatusResult> AssignAsync(Guid tenantId, long number, Guid actorIdentityId, Guid? assigneeIdentityId, string? viaCaller = null, CancellationToken cancellationToken = default) =>
        SupportDb.WriteAsync(dataSource, tenantId, async (connection, transaction) =>
        {
            var row = await connection.QuerySingleAsync<StatusRow>(new CommandDefinition(
                "SELECT ticket_status, changed FROM support.fn_support_assign(@tenant_id, @number, @actor_id, @assignee_id, @via_caller)",
                new { tenant_id = tenantId, number, actor_id = actorIdentityId, assignee_id = assigneeIdentityId, via_caller = viaCaller },
                transaction, cancellationToken: cancellationToken));
            return new StatusResult(ParseStatus(row.ticket_status), row.changed);
        }, cancellationToken);

    public Task ReopenAsync(Guid tenantId, long number, Guid actorIdentityId, string note, string? viaCaller = null, CancellationToken cancellationToken = default) =>
        SupportDb.WriteAsync(dataSource, tenantId, (connection, transaction) =>
            connection.ExecuteScalarAsync(new CommandDefinition(
                "SELECT ticket_status FROM support.fn_support_reopen(@tenant_id, @number, @actor_id, @note, @via_caller)",
                new { tenant_id = tenantId, number, actor_id = actorIdentityId, note, via_caller = viaCaller },
                transaction, cancellationToken: cancellationToken)), cancellationToken);

    public Task RequestReopenAsync(Guid tenantId, long number, Guid requesterIdentityId, string? note, string? viaCaller = null, CancellationToken cancellationToken = default) =>
        SupportDb.WriteAsync(dataSource, tenantId, (connection, transaction) =>
            connection.ExecuteScalarAsync(new CommandDefinition(
                "SELECT support.fn_support_request_reopen(@tenant_id, @number, @requester, @note, @via_caller)",
                new { tenant_id = tenantId, number, requester = requesterIdentityId, note, via_caller = viaCaller },
                transaction, cancellationToken: cancellationToken)), cancellationToken);

    public Task DeclineReopenAsync(Guid tenantId, long number, Guid actorIdentityId, string note, string? viaCaller = null, CancellationToken cancellationToken = default) =>
        SupportDb.WriteAsync(dataSource, tenantId, (connection, transaction) =>
            connection.ExecuteScalarAsync(new CommandDefinition(
                "SELECT support.fn_support_decline_reopen(@tenant_id, @number, @actor_id, @note, @via_caller)",
                new { tenant_id = tenantId, number, actor_id = actorIdentityId, note, via_caller = viaCaller },
                transaction, cancellationToken: cancellationToken)), cancellationToken);

    // ---- plumbing ----

    private static async Task<AddedMessage> AddMessageAsync(
        NpgsqlConnection connection, IDbTransaction transaction, Guid tenantId, long number, NewSupportMessage message, string? viaCaller,
        CancellationToken cancellationToken)
    {
        var attachments = JsonSerializer.Serialize(message.Attachments.Select(a => new
        {
            uploadId = a.UploadId,
            objectKey = a.ObjectKey,
            sizeBytes = a.SizeBytes,
            sha256 = a.Sha256,
        }));
        var row = await connection.QuerySingleAsync<AddedRow>(new CommandDefinition(
            "SELECT message_id, seq, duplicate, ticket_status, status_changed FROM support.fn_support_add_message(@tenant_id, @number, " +
            "@author_id, @author_role, @visibility, @content, @origin, @client_message_id, @staff_masked, @is_assistant, @set_waiting, " +
            "@discord_message_id, @attachments::jsonb, @via_caller)",
            new
            {
                tenant_id = tenantId,
                number,
                author_id = message.AuthorIdentityId,
                author_role = message.AuthorRole.ToWire(),
                visibility = message.Visibility.ToWire(),
                content = message.Content,
                origin = message.Origin,
                client_message_id = message.ClientMessageId,
                staff_masked = message.StaffMasked,
                is_assistant = message.IsAssistant,
                set_waiting = message.SetWaiting,
                discord_message_id = SupportDb.ToDb(message.DiscordMessageId),
                attachments,
                via_caller = viaCaller,
            }, transaction, cancellationToken: cancellationToken));
        return new AddedMessage(row.message_id, row.seq, row.duplicate, ParseStatus(row.ticket_status), row.status_changed);
    }

    private async Task<SupportTicketPage> ListAsync(
        Guid tenantId, string filter, DynamicParameters parameters, TicketStatus? status, string? cursor, int limit, TicketSort sort,
        CancellationToken cancellationToken)
    {
        var take = Math.Clamp(limit, 1, MaxListPage);
        parameters.Add("tenant_id", tenantId);
        parameters.Add("take", take + 1);
        parameters.Add("status", status?.ToWire());
        var (orderBy, keysetColumns) = sort switch
        {
            TicketSort.Created => ("created_at DESC, number DESC", "(created_at, number) < (@after_at, @after_number)"),
            TicketSort.Priority => ($"{PriorityRank} DESC, updated_at DESC, number DESC",
                $"({PriorityRank}, updated_at, number) < (@after_rank, @after_at, @after_number)"),
            TicketSort.RequesterUpdated => ("requester_updated_at DESC, number DESC", "(requester_updated_at, number) < (@after_at, @after_number)"),
            _ => ("updated_at DESC, number DESC", "(updated_at, number) < (@after_at, @after_number)"),
        };
        // Only a requester's list reads (and pays for) their time.
        var forRequester = sort == TicketSort.RequesterUpdated;
        var (columns, source) = forRequester
            ? (TicketColumns + ", requester_updated_at", $"(SELECT t.*, {RequesterUpdatedAt} FROM support.vw_support_tickets t) k")
            : (TicketColumns, "support.vw_support_tickets");
        var keyset = "";
        if (DecodeCursor(cursor, sort) is { } after)
        {
            keyset = " AND " + keysetColumns;
            parameters.Add("after_rank", after.Rank);
            parameters.Add("after_at", after.At);
            parameters.Add("after_number", after.Number);
        }

        return await SupportDb.ReadAsync(dataSource, tenantId, async (connection, transaction) =>
        {
            var rows = (await connection.QueryAsync<TicketRow>(new CommandDefinition(
                $"SELECT {columns} FROM {source} WHERE tenant_id = @tenant_id AND ({filter}) " +
                $"AND (@status::text IS NULL OR status = @status::text){keyset} ORDER BY {orderBy} LIMIT @take",
                parameters, transaction, cancellationToken: cancellationToken))).ToList();

            var hasMore = rows.Count > take;
            if (hasMore) rows.RemoveAt(rows.Count - 1);
            var names = await NamesAsync(connection, transaction,
                rows.SelectMany(r => new[] { (Guid?)r.requester_identity_id, r.assignee_identity_id }).OfType<Guid>().ToHashSet(), cancellationToken);

            var items = rows.Select(ToSummary).ToArray();
            string? next = null;
            if (hasMore)
            {
                var last = rows[^1];
                // The cursor is opaque, not secret: a requester's carries their own time, and no priority.
                next = forRequester
                    ? EncodeCursor(sort, 0, last.requester_updated_at!.Value, last.number)
                    : EncodeCursor(sort, Rank(last.priority), sort == TicketSort.Created ? last.created_at : last.updated_at, last.number);
            }
            return new SupportTicketPage(items, names, next);
        }, cancellationToken);
    }

    /// <summary>The priority order as SQL over the ticket view: urgent 3, high 2, normal 1, low 0.</summary>
    private const string PriorityRank = "(CASE priority WHEN 'urgent' THEN 3 WHEN 'high' THEN 2 WHEN 'normal' THEN 1 ELSE 0 END)";

    private static int Rank(string priority) => priority switch { "urgent" => 3, "high" => 2, "normal" => 1, _ => 0 };

    private static SupportTicketSummaryRecord ToSummary(TicketRow r) => new()
    {
        Ticket = ToTicket(r),
        PublicMessageCount = (int)r.public_message_count,
        InternalNoteCount = (int)r.internal_message_count,
        AttachmentCount = (int)r.attachment_count,
        LastPublicMessageAt = SupportDb.Utc(r.last_public_message_at),
        LastPublicMessageAuthorIdentityId = r.last_public_author_identity_id,
        LastPublicMessageAuthorRole = r.last_public_author_role is { } role && SupportVocabulary.TryParseAuthorRole(role, out var parsed) ? parsed : null,
    };

    private static SupportAttachmentRecord ToAttachment(AttachmentRow a) => new()
    {
        Id = a.attachment_id,
        TicketId = a.ticket_id,
        MessageId = a.message_id,
        FileName = a.file_name,
        SizeBytes = a.size_bytes,
        ContentType = a.content_type,
        CreatedAt = SupportDb.Utc(a.created_at),
        Source = a.source,
    };

    private static Task<TicketRow?> TicketRowAsync(NpgsqlConnection connection, IDbTransaction transaction, Guid tenantId, long number, CancellationToken cancellationToken) =>
        connection.QueryFirstOrDefaultAsync<TicketRow?>(new CommandDefinition(
            $"SELECT {TicketColumns}, {RequesterUpdatedAt} FROM support.vw_support_tickets t WHERE t.tenant_id = @tenant_id AND t.number = @number",
            new { tenant_id = tenantId, number }, transaction, cancellationToken: cancellationToken));

    /// <summary>The live files of <paramref name="messageIds"/>, oldest first.</summary>
    private static async Task<IReadOnlyList<SupportAttachmentRecord>> AttachmentsOfAsync(
        NpgsqlConnection connection, IDbTransaction transaction, Guid tenantId, Guid[] messageIds, CancellationToken cancellationToken)
    {
        if (messageIds.Length == 0) return [];
        var rows = await connection.QueryAsync<AttachmentRow>(new CommandDefinition(
            "SELECT ticket_id, attachment_id, message_id, file_name, size_bytes, content_type, source, object_key, message_visibility, number, created_at " +
            "FROM support.vw_support_attachments " +
            "WHERE tenant_id = @tenant_id AND message_id = ANY(@ids) AND deleted_at IS NULL ORDER BY created_at, attachment_id",
            new { tenant_id = tenantId, ids = messageIds }, transaction, cancellationToken: cancellationToken));
        return rows.Select(ToAttachment).ToArray();
    }

    /// <summary>
    /// What the relay projection of one message reads (<c>Audience.RelayPayload</c>'s inputs: the ticket with its live
    /// binding, the message, its files, its author's name), read inside the caller's own transaction, so it sees rows that
    /// transaction wrote and hasn't committed: the migrator's ingest projects a legacy reply it has just written. Null when
    /// the tenant has no such message.
    /// </summary>
    internal static async Task<SupportRelaySource?> RelaySourceAsync(
        NpgsqlConnection connection, IDbTransaction transaction, Guid tenantId, Guid messageId, CancellationToken cancellationToken)
    {
        var message = await connection.QueryFirstOrDefaultAsync<MessageRow?>(new CommandDefinition(
            $"SELECT {MessageColumns} FROM support.vw_support_ticket_messages WHERE tenant_id = @tenant_id AND message_id = @message_id",
            new { tenant_id = tenantId, message_id = messageId }, transaction, cancellationToken: cancellationToken));
        if (message is null) return null;
        var ticket = await connection.QueryFirstOrDefaultAsync<TicketRow?>(new CommandDefinition(
            $"SELECT {TicketColumns} FROM support.vw_support_tickets WHERE tenant_id = @tenant_id AND ticket_id = @ticket_id",
            new { tenant_id = tenantId, ticket_id = message.ticket_id }, transaction, cancellationToken: cancellationToken));
        if (ticket is null) return null;
        var attachments = await AttachmentsOfAsync(connection, transaction, tenantId, [message.message_id], cancellationToken);
        var names = await NamesAsync(connection, transaction, new[] { message.author_identity_id }.OfType<Guid>().ToArray(), cancellationToken);
        return new SupportRelaySource(ToTicket(ticket), ToMessage(message), attachments, names);
    }

    private static async Task<IReadOnlyDictionary<Guid, SupportIdentityName>> NamesAsync(
        NpgsqlConnection connection, IDbTransaction transaction, IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
    {
        if (ids.Count == 0) return new Dictionary<Guid, SupportIdentityName>();
        var rows = await connection.QueryAsync<NameRow>(new CommandDefinition(
            "SELECT identity_id, display_name, is_erased, subject, display_refreshed_at FROM support.vw_support_identities WHERE identity_id = ANY(@ids)",
            new { ids = ids.ToArray() }, transaction, cancellationToken: cancellationToken));
        return rows.ToDictionary(r => r.identity_id, ToName);
    }

    private static SupportIdentityName ToName(NameRow r) => new(r.display_name, Erased: r.is_erased)
    {
        Subject = r.is_erased ? null : r.subject,
        RefreshedAt = SupportDb.Utc(r.display_refreshed_at),
    };

    /// <summary>
    /// The keyset cursor: opaque to callers, base64url of the sort it was minted under and the last row's key (priority
    /// rank, the sort's instant in UTC ticks, number). A cursor minted under another sort is ignored (start from the top).
    /// </summary>
    internal static string EncodeCursor(TicketSort sort, int rank, DateTime at, long number)
    {
        var text = string.Create(CultureInfo.InvariantCulture, $"{(int)sort}.{rank}.{SupportDb.Utc(at).UtcTicks}.{number}");
        return Convert.ToBase64String(Encoding.ASCII.GetBytes(text)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    internal static (int Rank, DateTime At, long Number)? DecodeCursor(string? cursor, TicketSort sort)
    {
        if (string.IsNullOrEmpty(cursor) || cursor.Length > 96) return null;
        try
        {
            var padded = cursor.Replace('-', '+').Replace('_', '/');
            padded += new string('=', (4 - padded.Length % 4) % 4);
            var parts = Encoding.ASCII.GetString(Convert.FromBase64String(padded)).Split('.');
            if (parts.Length == 4
                && int.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var minted) && minted == (int)sort
                && int.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var rank)
                && long.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var ticks)
                && long.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out var number)
                && ticks is > 0 && ticks <= DateTime.MaxValue.Ticks)
                return (rank, new DateTime(ticks, DateTimeKind.Utc), number);
        }
        catch (FormatException)
        {
            // A cursor we didn't mint: start from the top.
        }
        return null;
    }

    private static TicketStatus ParseStatus(string value) =>
        SupportVocabulary.TryParseStatus(value, out var status) ? status : throw new InvalidOperationException($"Unknown ticket status '{value}'.");

    private static SupportTicketRecord ToTicket(TicketRow r) => new()
    {
        Id = r.ticket_id,
        TenantId = r.tenant_id,
        Number = r.number,
        CategoryId = r.category_id,
        CategoryName = r.category_name,
        RequesterIdentityId = r.requester_identity_id,
        AssigneeIdentityId = r.assignee_identity_id,
        Status = ParseStatus(r.status),
        Priority = r.priority,
        Subject = r.subject,
        Origin = r.origin,
        CreatedVia = r.created_via,
        Migrated = r.migrated,
        DiscordTainted = r.discord_tainted,
        LegalHoldUntil = SupportDb.Utc(r.legal_hold_until),
        LegalHoldReason = r.legal_hold_reason,
        ClosedAt = SupportDb.Utc(r.closed_at),
        ClosedByIdentityId = r.closed_by_identity_id,
        CreatedAt = SupportDb.Utc(r.created_at),
        UpdatedAt = SupportDb.Utc(r.updated_at),
        RequesterUpdatedAt = SupportDb.Utc(r.requester_updated_at),
        RedactedAt = SupportDb.Utc(r.redacted_at),
        ReopenRequestPending = r.reopen_requested,
        Binding = r.live_channel_id is { } channel && r.live_application_id is { } app && r.live_guild_id is { } guild
            ? new SupportTransportBinding(unchecked((ulong)app), unchecked((ulong)guild), unchecked((ulong)channel))
            : null,
    };

    private static SupportMessageRecord ToMessage(MessageRow r) => new()
    {
        Id = r.message_id,
        TicketId = r.ticket_id,
        Seq = r.seq,
        AuthorIdentityId = r.author_identity_id,
        AuthorRole = SupportVocabulary.TryParseAuthorRole(r.author_role, out var role) ? role : throw new InvalidOperationException($"Unknown author role '{r.author_role}'."),
        Visibility = SupportVocabulary.TryParseVisibility(r.visibility, out var visibility) ? visibility : throw new InvalidOperationException($"Unknown visibility '{r.visibility}'."),
        StaffMasked = r.staff_masked,
        IsAssistant = r.is_assistant,
        Content = r.content,
        Origin = r.origin,
        DiscordMessageId = SupportDb.FromDb(r.discord_message_id),
        CreatedAt = SupportDb.Utc(r.created_at),
        RedactedAt = SupportDb.Utc(r.redacted_at),
    };

    private static SupportEventRecord ToEvent(EventRow r) => new()
    {
        Id = r.event_id,
        TicketId = r.ticket_id,
        Kind = SupportVocabulary.TryParseEventKind(r.kind, out var kind) ? kind : throw new InvalidOperationException($"Unknown event kind '{r.kind}'."),
        ActorIdentityId = r.actor_identity_id,
        ViaCaller = r.via_caller,
        FromValue = r.from_value,
        ToValue = r.to_value,
        Note = r.note,
        Audience = SupportVocabulary.TryParseAudience(r.audience, out var audience) ? audience : throw new InvalidOperationException($"Unknown audience '{r.audience}'."),
        CreatedAt = SupportDb.Utc(r.created_at),
    };

#pragma warning disable IDE1006 // snake_case mirrors the views' columns
    private sealed class TicketRow
    {
        public Guid tenant_id { get; init; }
        public Guid ticket_id { get; init; }
        public long number { get; init; }
        public Guid? category_id { get; init; }
        public string? category_name { get; init; }
        public Guid requester_identity_id { get; init; }
        public string? requester_display_name { get; init; }
        public bool requester_erased { get; init; }
        public Guid? assignee_identity_id { get; init; }
        public string? assignee_display_name { get; init; }
        public string status { get; init; } = "";
        public string priority { get; init; } = "";
        public string subject { get; init; } = "";
        public string origin { get; init; } = "";
        public string created_via { get; init; } = "";
        public bool migrated { get; init; }
        public bool discord_tainted { get; init; }
        public DateTime? legal_hold_until { get; init; }
        public string? legal_hold_reason { get; init; }
        public DateTime? closed_at { get; init; }
        public Guid? closed_by_identity_id { get; init; }
        public bool reopen_requested { get; init; }
        public DateTime created_at { get; init; }
        public DateTime updated_at { get; init; }
        public DateTime? requester_updated_at { get; init; }
        public DateTime? redacted_at { get; init; }
        public long public_message_count { get; init; }
        public long internal_message_count { get; init; }
        public long attachment_count { get; init; }
        public DateTime? last_public_message_at { get; init; }
        public Guid? last_public_author_identity_id { get; init; }
        public string? last_public_author_role { get; init; }
        public long? live_application_id { get; init; }
        public long? live_guild_id { get; init; }
        public long? live_channel_id { get; init; }
    }

    private sealed class MessageRow
    {
        public Guid ticket_id { get; init; }
        public Guid message_id { get; init; }
        public long seq { get; init; }
        public Guid? author_identity_id { get; init; }
        public string? author_display_name { get; init; }
        public bool author_erased { get; init; }
        public string author_role { get; init; } = "";
        public string visibility { get; init; } = "";
        public bool staff_masked { get; init; }
        public bool is_assistant { get; init; }
        public string content { get; init; } = "";
        public string origin { get; init; } = "";
        public long? discord_message_id { get; init; }
        public DateTime created_at { get; init; }
        public DateTime? redacted_at { get; init; }
    }

    private sealed class AttachmentRow
    {
        public Guid ticket_id { get; init; }
        public Guid attachment_id { get; init; }
        public Guid message_id { get; init; }
        public string file_name { get; init; } = "";
        public long size_bytes { get; init; }
        public string content_type { get; init; } = "";
        public string source { get; init; } = "web";
        public string object_key { get; init; } = "";
        public string message_visibility { get; init; } = "";
        public long number { get; init; }
        public DateTime created_at { get; init; }
    }

    private sealed class CountsRow
    {
        public long open { get; init; }
        public long in_progress { get; init; }
        public long waiting { get; init; }
        public long resolved { get; init; }
        public long closed { get; init; }
        public long unassigned { get; init; }
        public long reopen_requested { get; init; }
    }

    private sealed class SummaryRow
    {
        public long open_count { get; init; }
        public long unassigned_count { get; init; }
        public long in_progress_count { get; init; }
        public long waiting_count { get; init; }
        public long high_priority_count { get; init; }
        public long stale_count { get; init; }
        public DateTime? oldest_unassigned_at { get; init; }
        public long resolved_today_count { get; init; }
    }

    private sealed class EventRow
    {
        public Guid ticket_id { get; init; }
        public long event_id { get; init; }
        public string kind { get; init; } = "";
        public Guid? actor_identity_id { get; init; }
        public string? actor_display_name { get; init; }
        public string? via_caller { get; init; }
        public string? from_value { get; init; }
        public string? to_value { get; init; }
        public string? note { get; init; }
        public string audience { get; init; } = "";
        public DateTime created_at { get; init; }
    }

    private sealed class RefRow
    {
        public string @ref { get; init; } = "";
        public Guid? added_by_identity_id { get; init; }
        public DateTime? validated_at { get; init; }
    }

    private sealed class NameRow
    {
        public Guid identity_id { get; init; }
        public string? display_name { get; init; }
        public bool is_erased { get; init; }
        public string subject { get; init; } = "";
        public DateTime? display_refreshed_at { get; init; }
    }

    private sealed class CreatedRow
    {
        public Guid ticket_id { get; init; }
        public long number { get; init; }
        public bool created { get; init; }
    }

    private sealed class AddedRow
    {
        public Guid message_id { get; init; }
        public long seq { get; init; }
        public bool duplicate { get; init; }
        public string ticket_status { get; init; } = "";
        public bool status_changed { get; init; }
    }

    private sealed class StatusRow
    {
        public string ticket_status { get; init; } = "";
        public bool changed { get; init; }
    }
#pragma warning restore IDE1006
}
