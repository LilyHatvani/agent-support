using System.Data;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentSupport.Core.Persistence;
using Dapper;
using Npgsql;

namespace AgentSupport.Core.Agents;

/// <summary>What an MCP call runs as, read fresh on every call (<c>fn_support_resolve_agent_connection</c>).</summary>
public sealed record AgentCaller(Guid ConnectionId, Guid TenantId, string TenantKey, Guid IdentityId, string Level, bool ReadsNotes,
    string AgentName, string Label);

public sealed record AgentConnection(
    Guid Id, Guid IdentityId, string Label, string AgentName, string ClientId, string Level, bool? ReadNotes, bool ReadsNotes,
    Guid CreatedByAccountId, string? CreatedByName, DateTimeOffset CreatedAt, DateTimeOffset? LastUsedAt, DateTimeOffset? RevokedAt);

public sealed record AgentSettings(int SendHoldSeconds, IReadOnlyList<Guid>? SendCategoryIds, bool HasLiveConnection)
{
    /// <summary>Whether Reply and Full send on their own in a ticket of this category (0006's scope by category).</summary>
    public bool SendsIn(Guid? categoryId) => SendCategoryIds is null || (categoryId is { } c && SendCategoryIds.Contains(c));
}

public sealed record AgentApproval
{
    public required Guid Id { get; init; }
    public required long Number { get; init; }
    public required Guid ConnectionId { get; init; }
    public required string ConnectionLabel { get; init; }
    public required string AgentName { get; init; }
    public required string Action { get; init; }
    public long? TicketNumber { get; init; }
    public string? TicketSubject { get; init; }
    public long? RequestNumber { get; init; }
    public required string PayloadJson { get; init; }
    public required string Needs { get; init; }
    public required string Why { get; init; }
    public long? PinnedSeq { get; init; }
    public string? PinnedStatus { get; init; }
    public Guid? PinnedCategoryId { get; init; }
    public required string State { get; init; }
    public string? Outcome { get; init; }
    public DateTimeOffset? DecidedAt { get; init; }
    public string? DecidedByName { get; init; }
    public string? DecisionNote { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }

    public JsonObject Payload => JsonNode.Parse(PayloadJson)?.AsObject() ?? [];
}

public sealed record AgentHeldReply
{
    public required Guid Id { get; init; }
    public required Guid ConnectionId { get; init; }
    public required string AgentName { get; init; }
    public Guid? ApprovalId { get; init; }
    public required string Kind { get; init; }
    public long? TicketNumber { get; init; }
    public long? RequestNumber { get; init; }
    public required string Content { get; init; }
    public string? SetStatus { get; init; }
    public required DateTimeOffset HoldUntil { get; init; }
    public required string State { get; init; }
    public Guid? MessageId { get; init; }
    public long? ReleasedTicketNumber { get; init; }
    public string? Outcome { get; init; }
    public string? StoppedByName { get; init; }
    public DateTimeOffset? DecidedAt { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
}

public sealed record AgentAction
{
    public required long Id { get; init; }
    public required Guid ConnectionId { get; init; }
    public required string AgentName { get; init; }
    public Guid? ApprovalId { get; init; }
    public required string Kind { get; init; }
    public long? TicketNumber { get; init; }
    public long? RequestNumber { get; init; }
    public Guid? MessageId { get; init; }
    public Guid? ReplyId { get; init; }
    public required string BeforeJson { get; init; }
    public required string AfterJson { get; init; }
    public required DateTimeOffset CreatedAt { get; init; }
    public string? ReversedHow { get; init; }
    public DateTimeOffset? ReversedAt { get; init; }
    public string? ReversedByName { get; init; }
}

/// <summary>What applying an agent's change did, for the fan-out and the agent's answer.</summary>
public sealed record AgentApplied
{
    public required string Kind { get; init; }
    public long? ActionId { get; init; }
    public long? TicketNumber { get; init; }
    public long? RequestNumber { get; init; }
    public Guid? MessageId { get; init; }
    public long? Seq { get; init; }
    public Guid? ReplyId { get; init; }
    public DateTimeOffset? HoldUntil { get; init; }
    public bool StatusChanged { get; init; }
    public string? TicketStatus { get; init; }
    public int DiscordCopies { get; init; }
    public int InFlight { get; init; }
}

public sealed record AgentApprovalDecision(string State, string Action, string? Outcome, long? TicketNumber, long? RequestNumber, AgentApplied? Applied);

public sealed record AgentReleaseResult(string State, long? TicketNumber, Guid? MessageId, string? Outcome);

public sealed record AgentReverseResult(string How, long? TicketNumber, bool StatusChanged, long? RequestNumber);

public sealed record AgentRetractDelivery(string State, string? LastError, DateTimeOffset UpdatedAt);

/// <summary>
/// The MCP door's store (0006_mcp.sql): connections, the community's agent settings, approval requests, held replies,
/// the agent action log and its reversals, ticket tags, retraction and "Talk to a person". Every write is one
/// <c>fn_*</c> call (or, for an approval, the decision and its change in one transaction); every read a <c>vw_*</c>.
/// </summary>
public sealed class SupportAgentStore(NpgsqlDataSource dataSource)
{
    // ===== Connections =====

    public Task CreateConnectionAsync(Guid tenantId, Guid connectionId, Guid accountId, string label, string agentName, string clientId,
        string authorizationId, CancellationToken cancellationToken) =>
        SupportDb.WriteAsync(dataSource, tenantId, (c, tx) => c.ExecuteAsync(new CommandDefinition(
            "SELECT support.fn_support_create_agent_connection(@tenantId, @connectionId, @accountId, @label, @agentName, @clientId, @authorizationId)",
            new { tenantId, connectionId, accountId, label, agentName, clientId, authorizationId }, tx, cancellationToken: cancellationToken)),
            cancellationToken);

    /// <summary>The live connection behind a grant, or null (revoked, its community or its person gone). Uncached.</summary>
    public async Task<AgentCaller?> ResolveAsync(Guid connectionId, string authorizationId, CancellationToken cancellationToken)
    {
        await using var c = await dataSource.OpenConnectionAsync(cancellationToken);
        var row = await c.QuerySingleOrDefaultAsync<CallerRow>(new CommandDefinition(
            "SELECT connection_id, tenant_id, tenant_key, identity_id, level, read_notes, agent_name, label " +
            "FROM support.fn_support_resolve_agent_connection(@connectionId, @authorizationId)",
            new { connectionId, authorizationId }, cancellationToken: cancellationToken));
        return row is null ? null : new AgentCaller(row.connection_id, row.tenant_id, row.tenant_key, row.identity_id, row.level, row.read_notes,
            row.agent_name, row.label);
    }

    /// <summary>Why a grant's connection refuses: connection_revoked, community_not_active, connector_left, or null.</summary>
    public async Task<string?> RefusalAsync(string authorizationId, CancellationToken cancellationToken)
    {
        await using var c = await dataSource.OpenConnectionAsync(cancellationToken);
        return await c.QuerySingleOrDefaultAsync<string?>(new CommandDefinition(
            "SELECT support.fn_support_agent_connection_refusal(@authorizationId)", new { authorizationId }, cancellationToken: cancellationToken));
    }

    public Task<IReadOnlyList<AgentConnection>> ConnectionsAsync(Guid tenantId, bool includeRevoked, CancellationToken cancellationToken) =>
        SupportDb.ReadAsync<IReadOnlyList<AgentConnection>>(dataSource, tenantId, async (c, tx) =>
            (await c.QueryAsync<ConnectionRow>(new CommandDefinition(
                "SELECT connection_id, identity_id, label, agent_name, client_id, level, read_notes, reads_notes, created_by_account_id, " +
                "created_by_name, created_at, last_used_at, revoked_at FROM support.vw_support_agent_connections WHERE tenant_id = @tenantId " +
                "AND (@includeRevoked OR revoked_at IS NULL) ORDER BY created_at",
                new { tenantId, includeRevoked }, tx, cancellationToken: cancellationToken)))
            .Select(r => new AgentConnection(r.connection_id, r.identity_id, r.label, r.agent_name, r.client_id, r.level, r.read_notes, r.reads_notes,
                r.created_by_account_id, r.created_by_name, SupportDb.Utc(r.created_at), SupportDb.Utc(r.last_used_at), SupportDb.Utc(r.revoked_at)))
            .ToArray(), cancellationToken);

    /// <summary>A manager sets a connection's level (Full needs <paramref name="confirmFull"/>), its notes switch, or its label.</summary>
    public Task<string> SetConnectionAsync(Guid tenantId, Guid accountId, Guid connectionId, string? level, bool confirmFull,
        bool? readNotes, bool setReadNotes, string? label, CancellationToken cancellationToken) =>
        SupportDb.WriteAsync(dataSource, tenantId, (c, tx) => c.QuerySingleAsync<string>(new CommandDefinition(
            "SELECT support.fn_support_set_agent_connection(@tenantId, @accountId, @connectionId, @level, @confirmFull, @readNotes, @setReadNotes, @label)",
            new { tenantId, accountId, connectionId, level, confirmFull, readNotes, setReadNotes, label }, tx, cancellationToken: cancellationToken)),
            cancellationToken);

    /// <summary>Revokes a connection; answers its OAuth authorization id, for the grant's tokens to be revoked too.</summary>
    public Task<string> RevokeAsync(Guid tenantId, Guid accountId, Guid connectionId, CancellationToken cancellationToken) =>
        SupportDb.WriteAsync(dataSource, tenantId, (c, tx) => c.QuerySingleAsync<string>(new CommandDefinition(
            "SELECT support.fn_support_revoke_agent_connection(@tenantId, @accountId, @connectionId)",
            new { tenantId, accountId, connectionId }, tx, cancellationToken: cancellationToken)), cancellationToken);

    public Task<AgentSettings> SettingsAsync(Guid tenantId, CancellationToken cancellationToken) =>
        SupportDb.ReadAsync(dataSource, tenantId, async (c, tx) =>
        {
            var row = await c.QuerySingleOrDefaultAsync<SettingsRow>(new CommandDefinition(
                "SELECT send_hold_seconds, send_category_ids, has_live_connection FROM support.vw_support_agent_settings WHERE tenant_id = @tenantId",
                new { tenantId }, tx, cancellationToken: cancellationToken));
            return row is null ? new AgentSettings(60, null, false) : new AgentSettings(row.send_hold_seconds, row.send_category_ids, row.has_live_connection);
        }, cancellationToken);

    public Task SetSettingsAsync(Guid tenantId, Guid accountId, int? holdSeconds, bool setCategories, IReadOnlyList<Guid>? categoryIds,
        CancellationToken cancellationToken) =>
        SupportDb.WriteAsync(dataSource, tenantId, (c, tx) => c.ExecuteAsync(new CommandDefinition(
            "SELECT support.fn_support_set_agent_settings(@tenantId, @accountId, @holdSeconds, @setCategories, @categoryIds)",
            new { tenantId, accountId, holdSeconds, setCategories, categoryIds = categoryIds?.ToArray() }, tx, cancellationToken: cancellationToken)),
            cancellationToken);

    // ===== Approvals =====

    public Task<(long Number, Guid Id, long? PinnedSeq)> CreateApprovalAsync(Guid tenantId, Guid connectionId, string action, long? ticketNumber,
        long? requestNumber, JsonObject payload, string needs, string why, long? readSeq, CancellationToken cancellationToken) =>
        SupportDb.WriteAsync(dataSource, tenantId, async (c, tx) =>
        {
            var row = await c.QuerySingleAsync<CreatedApprovalRow>(new CommandDefinition(
                "SELECT number, approval_id, pinned_seq FROM support.fn_support_create_agent_approval(@tenantId, @connectionId, @action, " +
                "@ticketNumber, @requestNumber, @payload::jsonb, @needs, @why, @readSeq)",
                new { tenantId, connectionId, action, ticketNumber, requestNumber, payload = payload.ToJsonString(), needs, why, readSeq },
                tx, cancellationToken: cancellationToken));
            return (row.number, row.approval_id, row.pinned_seq);
        }, cancellationToken);

    public Task<IReadOnlyList<AgentApproval>> ApprovalsAsync(Guid tenantId, string? state, long? ticketNumber, Guid? connectionId, int limit,
        CancellationToken cancellationToken) =>
        SupportDb.ReadAsync<IReadOnlyList<AgentApproval>>(dataSource, tenantId, async (c, tx) =>
            (await c.QueryAsync<ApprovalRow>(new CommandDefinition(
                $"SELECT {ApprovalColumns} FROM support.vw_support_agent_approvals WHERE tenant_id = @tenantId " +
                "AND (@state::text IS NULL OR state = @state) AND (@ticketNumber::bigint IS NULL OR ticket_number = @ticketNumber) " +
                "AND (@connectionId::uuid IS NULL OR connection_id = @connectionId) ORDER BY number DESC LIMIT @limit",
                new { tenantId, state, ticketNumber, connectionId, limit = Math.Clamp(limit, 1, 200) }, tx, cancellationToken: cancellationToken)))
            .Select(ToApproval).ToArray(), cancellationToken);

    public Task<AgentApproval?> ApprovalAsync(Guid tenantId, long number, CancellationToken cancellationToken) =>
        SupportDb.ReadAsync(dataSource, tenantId, async (c, tx) =>
            await c.QuerySingleOrDefaultAsync<ApprovalRow>(new CommandDefinition(
                $"SELECT {ApprovalColumns} FROM support.vw_support_agent_approvals WHERE tenant_id = @tenantId AND number = @number",
                new { tenantId, number }, tx, cancellationToken: cancellationToken)) is { } row ? ToApproval(row) : null, cancellationToken);

    /// <summary>
    /// A person decides an approval request. Approve: the pin is checked (stale says so and applies nothing; a requester
    /// message the person hasn't seen is 409 <c>requester_wrote_since</c>), then the stored change is applied as the agent's,
    /// in the same transaction, or nothing is.
    /// </summary>
    public Task<AgentApprovalDecision> DecideAsync(Guid tenantId, long number, Guid accountId, Guid approverIdentityId, bool approve, long? seenSeq,
        string? note, CancellationToken cancellationToken) =>
        SupportDb.WriteAsync(dataSource, tenantId, async (c, tx) =>
        {
            var row = await c.QuerySingleAsync<DecisionRow>(new CommandDefinition(
                "SELECT state, action, payload::text AS payload, connection_id, approval_id, ticket_number, request_number, outcome " +
                "FROM support.fn_support_decide_agent_approval(@tenantId, @number, @accountId, @approve, @seenSeq, @note)",
                new { tenantId, number, accountId, approve, seenSeq, note }, tx, cancellationToken: cancellationToken));
            AgentApplied? applied = null;
            if (row.state == "approved")
            {
                var payload = JsonNode.Parse(row.payload)!.AsObject();
                applied = await ApplyAsync(c, tx, tenantId, row.connection_id, row.approval_id, row.action, payload, approverIdentityId, null, cancellationToken);
            }
            return new AgentApprovalDecision(row.state, row.action, row.outcome, row.ticket_number, row.request_number, applied);
        }, cancellationToken);

    // ===== Applying an agent's change =====

    /// <summary>
    /// Applies an agent's change, at its level or approved: the one path both take. The payload is the tool's arguments as
    /// stored on an approval: reply and ask_reporter go into the hold, the rest apply now and are recorded as actions.
    /// </summary>
    /// <param name="readSeq">The ticket's last message the agent read: checked again under the ticket's lock (409 <c>stale_read</c>).</param>
    public Task<AgentApplied> ApplyAsync(Guid tenantId, Guid connectionId, string action, JsonObject payload, long? readSeq, CancellationToken cancellationToken) =>
        SupportDb.WriteAsync(dataSource, tenantId, (c, tx) => ApplyAsync(c, tx, tenantId, connectionId, null, action, payload, null, readSeq, cancellationToken),
            cancellationToken);

    private static async Task<AgentApplied> ApplyAsync(NpgsqlConnection c, IDbTransaction tx, Guid tenantId, Guid connectionId, Guid? approvalId,
        string action, JsonObject p, Guid? approverIdentityId, long? readSeq, CancellationToken ct)
    {
        switch (action)
        {
            case AgentActions.Note:
            {
                var row = await c.QuerySingleAsync<NoteRow>(new CommandDefinition(
                    "SELECT message_id, seq, action_id FROM support.fn_support_agent_note(@tenantId, @connectionId, @approvalId, @number, @content, @readSeq)",
                    new { tenantId, connectionId, approvalId, number = Long(p, "ticket"), content = Str(p, "content"), readSeq }, tx, cancellationToken: ct));
                return new AgentApplied { Kind = action, ActionId = row.action_id, TicketNumber = Long(p, "ticket"), MessageId = row.message_id, Seq = row.seq };
            }
            case AgentActions.Reply:
            case AgentActions.AskReporter:
            {
                var reply = action == AgentActions.Reply;
                var row = await c.QuerySingleAsync<HoldRow>(new CommandDefinition(
                    "SELECT reply_id, hold_until, action_id FROM support.fn_support_hold_agent_reply(@tenantId, @connectionId, @approvalId, @kind, " +
                    "@ticket, @request, @content, @setStatus, @readSeq)",
                    new
                    {
                        tenantId, connectionId, approvalId, kind = reply ? "reply" : "ask",
                        ticket = reply ? Long(p, "ticket") : (long?)null, request = reply ? (long?)null : Long(p, "request"),
                        content = Str(p, "content"), setStatus = reply ? OptStr(p, "set_status") : null, readSeq = reply ? readSeq : null,
                    }, tx, cancellationToken: ct));
                return new AgentApplied
                {
                    Kind = action, ActionId = row.action_id, TicketNumber = reply ? Long(p, "ticket") : null, RequestNumber = reply ? null : (long?)Long(p, "request"),
                    ReplyId = row.reply_id, HoldUntil = SupportDb.Utc(row.hold_until),
                };
            }
            case AgentActions.TicketFields:
            case AgentActions.Close:
            case AgentActions.Reopen:
            {
                var status = action switch { AgentActions.Close => "closed", AgentActions.Reopen => OptStr(p, "status") ?? "open", _ => OptStr(p, "status") };
                var row = await c.QuerySingleAsync<FieldsRow>(new CommandDefinition(
                    "SELECT action_id, status_changed, ticket_status FROM support.fn_support_agent_ticket_fields(@tenantId, @connectionId, @approvalId, " +
                    "@number, @status, @priority, @setCategory, @categoryId, @tags, @setAssignee, @assignee, @readSeq)",
                    new
                    {
                        tenantId, connectionId, approvalId, number = Long(p, "ticket"), status, priority = OptStr(p, "priority"),
                        setCategory = p.ContainsKey("category_id"), categoryId = OptGuid(p, "category_id"),
                        tags = p["tags"] is JsonArray tags ? tags.Select(t => t!.GetValue<string>()).ToArray() : null,
                        setAssignee = p.ContainsKey("assignee_identity_id"), assignee = OptGuid(p, "assignee_identity_id"), readSeq,
                    }, tx, cancellationToken: ct));
                return new AgentApplied
                {
                    Kind = action, ActionId = row.action_id, TicketNumber = Long(p, "ticket"), StatusChanged = row.status_changed, TicketStatus = row.ticket_status,
                };
            }
            case AgentActions.Retract:
            {
                // A person's click: the approver retracts, never the agent.
                var row = await c.QuerySingleAsync<RetractRow>(new CommandDefinition(
                    "SELECT retracted, discord_copies, in_flight FROM support.fn_support_retract_message(@tenantId, @number, @messageId, @actor)",
                    new { tenantId, number = Long(p, "ticket"), messageId = Guid.Parse(Str(p, "message_id")), actor = approverIdentityId }, tx, cancellationToken: ct));
                return new AgentApplied
                {
                    Kind = action, TicketNumber = Long(p, "ticket"), MessageId = Guid.Parse(Str(p, "message_id")), DiscordCopies = row.discord_copies,
                    InFlight = row.in_flight,
                };
            }
            case AgentActions.FileRequest:
            {
                var bug = p["bug"] is JsonObject b ? b.ToJsonString() : null;
                var row = await c.QuerySingleAsync<FiledRow>(new CommandDefinition(
                    "SELECT number, request_id, action_id FROM support.fn_support_agent_file_request(@tenantId, @connectionId, @approvalId, @forTicket, " +
                    "@filingId, @kind, @title, @summary, @bug::jsonb)",
                    new
                    {
                        tenantId, connectionId, approvalId, forTicket = OptLong(p, "for_ticket"), filingId = Guid.Parse(Str(p, "filing_id")),
                        kind = Str(p, "kind"), title = Str(p, "title"), summary = OptStr(p, "summary"), bug,
                    }, tx, cancellationToken: ct));
                return new AgentApplied { Kind = action, ActionId = row.action_id, RequestNumber = row.number, TicketNumber = OptLong(p, "for_ticket") };
            }
            case AgentActions.TriageRequest:
            {
                var row = await c.QuerySingleAsync<TriageRow>(new CommandDefinition(
                    "SELECT action_id FROM support.fn_support_agent_triage_request(@tenantId, @connectionId, @approvalId, @number, @status, @note, " +
                    "@priority, @area, @setAssignee, @assignee)",
                    new
                    {
                        tenantId, connectionId, approvalId, number = Long(p, "request"), status = OptStr(p, "status"), note = OptStr(p, "note"),
                        priority = OptStr(p, "priority"), area = OptStr(p, "area"),
                        setAssignee = p.ContainsKey("assignee_identity_id"), assignee = OptGuid(p, "assignee_identity_id"),
                    }, tx, cancellationToken: ct));
                return new AgentApplied { Kind = action, ActionId = row.action_id, RequestNumber = Long(p, "request") };
            }
            default:
                throw new SupportRefusalException(422, "action_invalid", "action_invalid", null, new InvalidOperationException(action));
        }
    }

    // ===== Held replies =====

    public Task<IReadOnlyList<AgentHeldReply>> RepliesAsync(Guid tenantId, long? ticketNumber, string? state, int limit, CancellationToken cancellationToken) =>
        SupportDb.ReadAsync<IReadOnlyList<AgentHeldReply>>(dataSource, tenantId, async (c, tx) =>
            (await c.QueryAsync<ReplyRow>(new CommandDefinition(
                $"SELECT {ReplyColumns} FROM support.vw_support_agent_replies WHERE tenant_id = @tenantId " +
                "AND (@ticketNumber::bigint IS NULL OR ticket_number = @ticketNumber OR released_ticket_number = @ticketNumber) " +
                "AND (@state::text IS NULL OR state = @state) " +
                "ORDER BY created_at DESC LIMIT @limit",
                new { tenantId, ticketNumber, state, limit = Math.Clamp(limit, 1, 200) }, tx, cancellationToken: cancellationToken)))
            .Select(ToReply).ToArray(), cancellationToken);

    public Task<AgentHeldReply?> ReplyAsync(Guid tenantId, Guid replyId, CancellationToken cancellationToken) =>
        SupportDb.ReadAsync(dataSource, tenantId, async (c, tx) =>
            await c.QuerySingleOrDefaultAsync<ReplyRow>(new CommandDefinition(
                $"SELECT {ReplyColumns} FROM support.vw_support_agent_replies WHERE tenant_id = @tenantId AND reply_id = @replyId",
                new { tenantId, replyId }, tx, cancellationToken: cancellationToken)) is { } row ? ToReply(row) : null, cancellationToken);

    /// <summary>Stop: the reply's state after the call ('stopped', or 'released' / 'failed' when it had already ended).</summary>
    public Task<string> StopAsync(Guid tenantId, Guid replyId, Guid actorIdentityId, Guid? accountId, CancellationToken cancellationToken) =>
        SupportDb.WriteAsync(dataSource, tenantId, (c, tx) => c.QuerySingleAsync<string>(new CommandDefinition(
            "SELECT support.fn_support_stop_agent_reply(@tenantId, @replyId, @actorIdentityId, @accountId)",
            new { tenantId, replyId, actorIdentityId, accountId }, tx, cancellationToken: cancellationToken)), cancellationToken);

    public Task<AgentReleaseResult> ReleaseAsync(Guid tenantId, Guid replyId, CancellationToken cancellationToken) =>
        SupportDb.WriteAsync(dataSource, tenantId, async (c, tx) =>
        {
            var row = await c.QuerySingleAsync<ReleaseRow>(new CommandDefinition(
                "SELECT state, ticket_number, message_id, outcome FROM support.fn_support_release_agent_reply(@tenantId, @replyId)",
                new { tenantId, replyId }, tx, cancellationToken: cancellationToken));
            return new AgentReleaseResult(row.state, row.ticket_number, row.message_id, row.outcome);
        }, cancellationToken);

    /// <summary>The release worker's list, across communities: due held replies, and released ones not yet fanned out.</summary>
    public async Task<IReadOnlyList<(Guid TenantId, Guid ReplyId, bool Released)>> DueAsync(int limit, CancellationToken cancellationToken)
    {
        await using var c = await dataSource.OpenConnectionAsync(cancellationToken);
        return (await c.QueryAsync<DueRow>(new CommandDefinition(
                "SELECT tenant_id, reply_id, released FROM support.fn_support_due_agent_replies(@limit)", new { limit }, cancellationToken: cancellationToken)))
            .Select(r => (r.tenant_id, r.reply_id, r.released)).ToArray();
    }

    public Task MarkFannedOutAsync(Guid tenantId, Guid replyId, CancellationToken cancellationToken) =>
        SupportDb.WriteAsync(dataSource, tenantId, (c, tx) => c.ExecuteAsync(new CommandDefinition(
            "SELECT support.fn_support_mark_agent_reply_fanned_out(@tenantId, @replyId)", new { tenantId, replyId }, tx,
            cancellationToken: cancellationToken)), cancellationToken);

    // ===== Actions and reversals =====

    public Task<IReadOnlyList<AgentAction>> ActionsAsync(Guid tenantId, long? ticketNumber, int limit, CancellationToken cancellationToken) =>
        SupportDb.ReadAsync<IReadOnlyList<AgentAction>>(dataSource, tenantId, async (c, tx) =>
            (await c.QueryAsync<ActionRow>(new CommandDefinition(
                "SELECT action_id, connection_id, agent_name, approval_id, kind, ticket_number, request_number, message_id, reply_id, before::text AS before, " +
                "after::text AS after, created_at, reversed_how, reversed_at, reversed_by_name FROM support.vw_support_agent_actions WHERE tenant_id = @tenantId " +
                "AND (@ticketNumber::bigint IS NULL OR ticket_number = @ticketNumber) ORDER BY action_id DESC LIMIT @limit",
                new { tenantId, ticketNumber, limit = Math.Clamp(limit, 1, 200) }, tx, cancellationToken: cancellationToken)))
            .Select(r => new AgentAction
            {
                Id = r.action_id, ConnectionId = r.connection_id, AgentName = r.agent_name, ApprovalId = r.approval_id, Kind = r.kind,
                TicketNumber = r.ticket_number, RequestNumber = r.request_number, MessageId = r.message_id, ReplyId = r.reply_id, BeforeJson = r.before,
                AfterJson = r.after, CreatedAt = SupportDb.Utc(r.created_at), ReversedHow = r.reversed_how, ReversedAt = SupportDb.Utc(r.reversed_at),
                ReversedByName = r.reversed_by_name,
            }).ToArray(), cancellationToken);

    public Task<AgentReverseResult> ReverseAsync(Guid tenantId, long actionId, Guid actorIdentityId, Guid? accountId, CancellationToken cancellationToken) =>
        SupportDb.WriteAsync(dataSource, tenantId, async (c, tx) =>
        {
            var row = await c.QuerySingleAsync<ReverseRow>(new CommandDefinition(
                "SELECT how, ticket_number, status_changed, request_number FROM support.fn_support_reverse_agent_action(@tenantId, @actionId, @actorIdentityId, @accountId)",
                new { tenantId, actionId, actorIdentityId, accountId }, tx, cancellationToken: cancellationToken));
            return new AgentReverseResult(row.how, row.ticket_number, row.status_changed, row.request_number);
        }, cancellationToken);

    // ===== Retract, tags, "Talk to a person" =====

    /// <summary>A person retracts an agent's message. (Retracted now?, Discord copies to delete, relays in flight.)</summary>
    public Task<(bool Retracted, int DiscordCopies, int InFlight)> RetractAsync(Guid tenantId, long number, Guid messageId, Guid actorIdentityId,
        CancellationToken cancellationToken) =>
        SupportDb.WriteAsync(dataSource, tenantId, async (c, tx) =>
        {
            var row = await c.QuerySingleAsync<RetractRow>(new CommandDefinition(
                "SELECT retracted, discord_copies, in_flight FROM support.fn_support_retract_message(@tenantId, @number, @messageId, @actorIdentityId)",
                new { tenantId, number, messageId, actorIdentityId }, tx, cancellationToken: cancellationToken));
            return (row.retracted, row.discord_copies, row.in_flight);
        }, cancellationToken);

    /// <summary>The Discord side of a message's retraction: each message_retract delivery's state and why it failed.</summary>
    public Task<IReadOnlyList<AgentRetractDelivery>> RetractDeliveriesAsync(Guid tenantId, Guid messageId, CancellationToken cancellationToken) =>
        SupportDb.ReadAsync<IReadOnlyList<AgentRetractDelivery>>(dataSource, tenantId, async (c, tx) =>
            (await c.QueryAsync<RetractDeliveryRow>(new CommandDefinition(
                "SELECT state, last_error, updated_at FROM support.vw_support_deliveries WHERE tenant_id = @tenantId AND message_id = @messageId " +
                "AND kind = 'message_retract' ORDER BY seq", new { tenantId, messageId }, tx, cancellationToken: cancellationToken)))
            .Select(r => new AgentRetractDelivery(r.state, r.last_error, SupportDb.Utc(r.updated_at))).ToArray(), cancellationToken);

    public Task<(IReadOnlyList<string> Tags, bool Changed)> SetTagsAsync(Guid tenantId, long number, Guid actorIdentityId, IReadOnlyList<string> tags,
        CancellationToken cancellationToken) =>
        SupportDb.WriteAsync(dataSource, tenantId, async (c, tx) =>
        {
            var row = await c.QuerySingleAsync<TagsRow>(new CommandDefinition(
                "SELECT tags, changed FROM support.fn_support_set_ticket_tags(@tenantId, @number, @actorIdentityId, @tags, NULL)",
                new { tenantId, number, actorIdentityId, tags = tags.ToArray() }, tx, cancellationToken: cancellationToken));
            return ((IReadOnlyList<string>)row.tags, row.changed);
        }, cancellationToken);

    /// <summary>Tags of the given tickets (one read for a whole page).</summary>
    public Task<IReadOnlyDictionary<long, IReadOnlyList<string>>> TagsAsync(Guid tenantId, IReadOnlyCollection<long> numbers, CancellationToken cancellationToken) =>
        SupportDb.ReadAsync<IReadOnlyDictionary<long, IReadOnlyList<string>>>(dataSource, tenantId, async (c, tx) =>
            (await c.QueryAsync<(long number, string tag)>(new CommandDefinition(
                "SELECT number, tag FROM support.vw_support_ticket_tags WHERE tenant_id = @tenantId AND number = ANY(@numbers) ORDER BY tag",
                new { tenantId, numbers = numbers.ToArray() }, tx, cancellationToken: cancellationToken)))
            .GroupBy(r => r.number).ToDictionary(g => g.Key, g => (IReadOnlyList<string>)g.Select(r => r.tag).ToArray()), cancellationToken);

    public Task<bool> RequestPersonAsync(Guid tenantId, long number, Guid requesterIdentityId, CancellationToken cancellationToken) =>
        SupportDb.WriteAsync(dataSource, tenantId, (c, tx) => c.QuerySingleAsync<bool>(new CommandDefinition(
            "SELECT support.fn_support_request_person(@tenantId, @number, @requesterIdentityId)",
            new { tenantId, number, requesterIdentityId }, tx, cancellationToken: cancellationToken)), cancellationToken);

    /// <summary>Whether the requester's "Talk to a person" stands on this ticket, and since when.</summary>
    public Task<DateTimeOffset?> PersonRequestedAsync(Guid tenantId, long number, CancellationToken cancellationToken) =>
        SupportDb.ReadAsync(dataSource, tenantId, async (c, tx) =>
        {
            var row = await c.QuerySingleOrDefaultAsync<PersonRow>(new CommandDefinition(
                "SELECT asked_at, standing FROM support.vw_support_person_requests WHERE tenant_id = @tenantId AND number = @number",
                new { tenantId, number }, tx, cancellationToken: cancellationToken));
            return row is { standing: true } ? SupportDb.Utc(row.asked_at) : (DateTimeOffset?)null;
        }, cancellationToken);

    /// <summary>Whether this connection has written a reply (released) on the ticket: Reply's "a ticket it replied to".</summary>
    public Task<bool> RepliedOnAsync(Guid tenantId, Guid connectionId, long number, CancellationToken cancellationToken) =>
        SupportDb.ReadAsync(dataSource, tenantId, (c, tx) => c.QuerySingleAsync<bool>(new CommandDefinition(
            "SELECT EXISTS (SELECT 1 FROM support.vw_support_agent_replies WHERE tenant_id = @tenantId AND connection_id = @connectionId " +
            "AND ticket_number = @number AND kind = 'reply' AND state = 'released')",
            new { tenantId, connectionId, number }, tx, cancellationToken: cancellationToken)), cancellationToken);

    // ===== Payload readers =====

    private static long Long(JsonObject p, string key) =>
        OptLong(p, key) ?? throw new SupportRefusalException(422, "payload_invalid", "payload_invalid", key, new InvalidOperationException(key));

    private static long? OptLong(JsonObject p, string key) => p[key] is JsonValue v && v.TryGetValue<long>(out var l) ? l : null;

    private static string Str(JsonObject p, string key) =>
        OptStr(p, key) ?? throw new SupportRefusalException(422, "payload_invalid", "payload_invalid", key, new InvalidOperationException(key));

    private static string? OptStr(JsonObject p, string key) => p[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static Guid? OptGuid(JsonObject p, string key) => OptStr(p, key) is { } s && Guid.TryParse(s, out var g) ? g : null;

    // ===== Rows =====

    private const string ApprovalColumns =
        "approval_id, number, connection_id, connection_label, agent_name, action, ticket_number, ticket_subject, request_number, payload::text AS payload, " +
        "needs, why, pinned_seq, pinned_status, pinned_category_id, state, outcome, decided_at, decided_by_name, decision_note, created_at";

    private const string ReplyColumns =
        "reply_id, connection_id, agent_name, approval_id, kind, ticket_number, request_number, content, set_status, hold_until, state, message_id, " +
        "released_ticket_number, outcome, stopped_by_name, decided_at, created_at";

    private static AgentApproval ToApproval(ApprovalRow r) => new()
    {
        Id = r.approval_id, Number = r.number, ConnectionId = r.connection_id, ConnectionLabel = r.connection_label, AgentName = r.agent_name,
        Action = r.action, TicketNumber = r.ticket_number, TicketSubject = r.ticket_subject, RequestNumber = r.request_number, PayloadJson = r.payload,
        Needs = r.needs, Why = r.why, PinnedSeq = r.pinned_seq, PinnedStatus = r.pinned_status, PinnedCategoryId = r.pinned_category_id, State = r.state,
        Outcome = r.outcome, DecidedAt = SupportDb.Utc(r.decided_at), DecidedByName = r.decided_by_name, DecisionNote = r.decision_note,
        CreatedAt = SupportDb.Utc(r.created_at),
    };

    private static AgentHeldReply ToReply(ReplyRow r) => new()
    {
        Id = r.reply_id, ConnectionId = r.connection_id, AgentName = r.agent_name, ApprovalId = r.approval_id, Kind = r.kind, TicketNumber = r.ticket_number,
        RequestNumber = r.request_number, Content = r.content, SetStatus = r.set_status, HoldUntil = SupportDb.Utc(r.hold_until), State = r.state,
        MessageId = r.message_id, ReleasedTicketNumber = r.released_ticket_number, Outcome = r.outcome, StoppedByName = r.stopped_by_name,
        DecidedAt = SupportDb.Utc(r.decided_at), CreatedAt = SupportDb.Utc(r.created_at),
    };

#pragma warning disable IDE1006 // Dapper rows: the columns' own names
    private sealed record CallerRow(Guid connection_id, Guid tenant_id, string tenant_key, Guid identity_id, string level, bool read_notes, string agent_name, string label);
    private sealed class ConnectionRow
    {
        public Guid connection_id { get; init; }
        public Guid identity_id { get; init; }
        public string label { get; init; } = "";
        public string agent_name { get; init; } = "";
        public string client_id { get; init; } = "";
        public string level { get; init; } = "";
        public bool? read_notes { get; init; }
        public bool reads_notes { get; init; }
        public Guid created_by_account_id { get; init; }
        public string? created_by_name { get; init; }
        public DateTime created_at { get; init; }
        public DateTime? last_used_at { get; init; }
        public DateTime? revoked_at { get; init; }
    }
    private sealed class SettingsRow
    {
        public int send_hold_seconds { get; init; }
        public Guid[]? send_category_ids { get; init; }
        public bool has_live_connection { get; init; }
    }
    private sealed record CreatedApprovalRow(long number, Guid approval_id, long? pinned_seq);
    private sealed class ApprovalRow
    {
        public Guid approval_id { get; init; }
        public long number { get; init; }
        public Guid connection_id { get; init; }
        public string connection_label { get; init; } = "";
        public string agent_name { get; init; } = "";
        public string action { get; init; } = "";
        public long? ticket_number { get; init; }
        public string? ticket_subject { get; init; }
        public long? request_number { get; init; }
        public string payload { get; init; } = "{}";
        public string needs { get; init; } = "";
        public string why { get; init; } = "";
        public long? pinned_seq { get; init; }
        public string? pinned_status { get; init; }
        public Guid? pinned_category_id { get; init; }
        public string state { get; init; } = "";
        public string? outcome { get; init; }
        public DateTime? decided_at { get; init; }
        public string? decided_by_name { get; init; }
        public string? decision_note { get; init; }
        public DateTime created_at { get; init; }
    }
    private sealed class DecisionRow
    {
        public string state { get; init; } = "";
        public string action { get; init; } = "";
        public string payload { get; init; } = "{}";
        public Guid connection_id { get; init; }
        public Guid approval_id { get; init; }
        public long? ticket_number { get; init; }
        public long? request_number { get; init; }
        public string? outcome { get; init; }
    }
    private sealed record NoteRow(Guid message_id, long seq, long action_id);
    private sealed record HoldRow(Guid reply_id, DateTime hold_until, long action_id);
    private sealed record FieldsRow(long action_id, bool status_changed, string ticket_status);
    private sealed record RetractRow(bool retracted, int discord_copies, int in_flight);
    private sealed record FiledRow(long number, Guid request_id, long action_id);
    private sealed record TriageRow(long action_id);
    private sealed class ReplyRow
    {
        public Guid reply_id { get; init; }
        public Guid connection_id { get; init; }
        public string agent_name { get; init; } = "";
        public Guid? approval_id { get; init; }
        public string kind { get; init; } = "";
        public long? ticket_number { get; init; }
        public long? request_number { get; init; }
        public string content { get; init; } = "";
        public string? set_status { get; init; }
        public DateTime hold_until { get; init; }
        public string state { get; init; } = "";
        public Guid? message_id { get; init; }
        public long? released_ticket_number { get; init; }
        public string? outcome { get; init; }
        public string? stopped_by_name { get; init; }
        public DateTime? decided_at { get; init; }
        public DateTime created_at { get; init; }
    }
    private sealed class ReleaseRow
    {
        public string state { get; init; } = "";
        public long? ticket_number { get; init; }
        public Guid? message_id { get; init; }
        public string? outcome { get; init; }
    }
    private sealed record DueRow(Guid tenant_id, Guid reply_id, bool released);
    private sealed class ActionRow
    {
        public long action_id { get; init; }
        public Guid connection_id { get; init; }
        public string agent_name { get; init; } = "";
        public Guid? approval_id { get; init; }
        public string kind { get; init; } = "";
        public long? ticket_number { get; init; }
        public long? request_number { get; init; }
        public Guid? message_id { get; init; }
        public Guid? reply_id { get; init; }
        public string before { get; init; } = "{}";
        public string after { get; init; } = "{}";
        public DateTime created_at { get; init; }
        public string? reversed_how { get; init; }
        public DateTime? reversed_at { get; init; }
        public string? reversed_by_name { get; init; }
    }
    private sealed class ReverseRow
    {
        public string how { get; init; } = "";
        public long? ticket_number { get; init; }
        public bool status_changed { get; init; }
        public long? request_number { get; init; }
    }
    private sealed class RetractDeliveryRow
    {
        public string state { get; init; } = "";
        public string? last_error { get; init; }
        public DateTime updated_at { get; init; }
    }
    private sealed record TagsRow(string[] tags, bool changed);
    private sealed class PersonRow
    {
        public DateTime asked_at { get; init; }
        public bool standing { get; init; }
    }
#pragma warning restore IDE1006
}

/// <summary>The agent's change kinds, as approvals and the action log name them.</summary>
public static class AgentActions
{
    public const string Note = "note";
    public const string Reply = "reply";
    public const string TicketFields = "ticket_fields";
    public const string Close = "close";
    public const string Reopen = "reopen";
    public const string Retract = "retract";
    public const string FileRequest = "file_request";
    public const string TriageRequest = "triage_request";
    public const string AskReporter = "ask_reporter";
}
