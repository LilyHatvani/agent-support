using System.Text.Json.Nodes;
using AgentSupport.Api.Fanout;
using AgentSupport.Core.Agents;
using AgentSupport.Core.Persistence;
using AgentSupport.Core.Requests;
using AgentSupport.Core.Standalone;
using AgentSupport.Core.Tickets;
using ILogger = AgentSupport.Core.Logging.ILogger;
using ILoggerFactory = AgentSupport.Core.Logging.ILoggerFactory;
using LogLevel = AgentSupport.Core.Logging.LogLevel;

namespace AgentSupport.Api.Mcp;

/// <summary>A refusal an agent can act on: a stable code and a sentence naming the real reason.</summary>
public sealed class AgentRefusal(string code, string message, JsonObject? details = null) : Exception(message)
{
    public string Code { get; } = code;
    public JsonObject? Details { get; } = details;
}

/// <summary>
/// The agent's desk: what each MCP tool does, as the connection it runs as (<see cref="AgentCaller"/>, resolved fresh on
/// this very request). Reads are an allow-list projection of staff's view: no identity id or subject of a requester, no
/// internal note unless the connection reads notes, ticket text as data. Every change goes through
/// <see cref="ChangeAsync"/>, the one place the level is judged: at or above what the change needs, it applies (as the
/// agent's own identity, recorded with its before and after); below, it becomes an approval request pinned to the
/// ticket's last message, and the agent hears "waiting for a person" with the request's number.
/// </summary>
public sealed class AgentDesk(
    SupportAgentStore agents, ISupportTicketStore tickets, ISupportCategoryStore categories, ISupportIdentityStore identities,
    ISupportTenantStore tenants, SupportRequestStore requests, SupportCommunityStore communities, SupportFanOut fanOut,
    AgentSupport.Api.Auth.TenantCapabilities capabilities, AgentSupport.Api.Adapter.ITenantAdapter adapter, TimeProvider clock,
    ILoggerFactory loggerFactory)
{
    private readonly ILogger _log = loggerFactory.Create<AgentDesk>();

    public const int MaxContent = 20000;

    // ===================================================================================================== reads

    public async Task<JsonObject> DeskAsync(AgentCaller caller, CancellationToken ct)
    {
        var community = await communities.GetAsync(caller.TenantId, ct);
        var settings = await agents.SettingsAsync(caller.TenantId, ct);
        var cats = await categories.ListAsync(caller.TenantId, includeInactive: false, ct);
        var counts = await tickets.CountsAsync(caller.TenantId, null, ct);
        var waiting = await agents.ApprovalsAsync(caller.TenantId, "waiting", null, caller.ConnectionId, 200, ct);
        return new JsonObject
        {
            ["community"] = new JsonObject { ["name"] = community?.Name, ["key"] = caller.TenantKey },
            ["you"] = new JsonObject
            {
                ["name"] = caller.AgentName,
                ["level"] = caller.Level,
                ["level_means"] = AgentLevels.Means(caller.Level),
                ["reads_internal_notes"] = caller.ReadsNotes,
            },
            ["send_hold_seconds"] = settings.SendHoldSeconds,
            ["sends_on_its_own_in"] = settings.SendCategoryIds is null ? "every category"
                : new JsonArray([.. cats.Where(c => settings.SendCategoryIds.Contains(c.Id)).Select(c => (JsonNode?)c.Name)]),
            ["categories"] = new JsonArray([.. cats.Select(c => (JsonNode?)new JsonObject { ["id"] = c.Id.ToString("D"), ["name"] = c.Name })]),
            ["staff"] = new JsonArray([.. (await StaffAsync(caller, ct)).Select(s => (JsonNode?)new JsonObject { ["id"] = s.Id.ToString("D"), ["name"] = s.Name })]),
            ["tickets"] = new JsonObject
            {
                ["open"] = counts.Open, ["in_progress"] = counts.InProgress, ["waiting"] = counts.Waiting, ["resolved"] = counts.Resolved,
                ["closed"] = counts.Closed, ["unassigned"] = counts.Unassigned,
            },
            ["your_requests_waiting_for_a_person"] = waiting.Count,
        };
    }

    public async Task<JsonObject> ListTicketsAsync(AgentCaller caller, string? status, string? text, string? category, string? assignee, string? tag,
        string? cursor, int limit, CancellationToken ct)
    {
        TicketStatus? parsed = status is { Length: > 0 }
            ? SupportVocabulary.TryParseStatus(status, out var s) ? s : throw new AgentRefusal("invalid_argument", "status is open, in_progress, waiting, resolved or closed.")
            : null;
        Guid? categoryId = null;
        if (category is { Length: > 0 })
        {
            var cats = await categories.ListAsync(caller.TenantId, includeInactive: true, ct);
            categoryId = cats.FirstOrDefault(c => c.Id.ToString("D") == category || string.Equals(c.Name, category, StringComparison.OrdinalIgnoreCase))?.Id
                         ?? throw new AgentRefusal("not_found", "No such category here: get_desk lists them.");
        }
        var query = new StaffTicketQuery
        {
            Status = parsed,
            Query = text is { Length: > 0 } ? text[..Math.Min(text.Length, 200)] : null,
            CategoryId = categoryId,
            Cursor = cursor,
            Limit = Math.Clamp(limit, 1, 50),
        };
        query = assignee switch
        {
            null or "" => query,
            "none" => query with { UnassignedOnly = true },
            _ when Guid.TryParse(assignee, out var a) => query with { AssigneeIdentityId = a },
            _ => throw new AgentRefusal("invalid_argument", "assignee is none or a staff id from get_desk."),
        };
        var page = await tickets.ListForStaffAsync(caller.TenantId, query, ct);
        var tags = await agents.TagsAsync(caller.TenantId, page.Items.Select(i => i.Ticket.Number).ToArray(), ct);
        var rows = page.Items.Where(i => tag is not { Length: > 0 } || tags.GetValueOrDefault(i.Ticket.Number)?.Contains(tag.ToLowerInvariant()) == true);
        return new JsonObject
        {
            ["tickets"] = new JsonArray([.. rows.Select(i => (JsonNode?)new JsonObject
            {
                ["number"] = i.Ticket.Number,
                ["subject"] = i.Ticket.Subject,
                ["status"] = i.Ticket.Status.ToWire(),
                ["priority"] = i.Ticket.Priority,
                ["category"] = i.Ticket.CategoryName,
                ["tags"] = Strings(tags.GetValueOrDefault(i.Ticket.Number) ?? []),
                ["assigned"] = i.Ticket.AssigneeIdentityId is not null,
                ["origin"] = i.Ticket.Origin,
                ["requester"] = Name(page.Names, i.Ticket.RequesterIdentityId, "Requester"),
                ["updated_at"] = i.Ticket.UpdatedAt,
                ["last_public_message_at"] = i.LastPublicMessageAt,
            })]),
            ["next_cursor"] = page.NextCursor,
        };
    }

    public async Task<JsonObject> ReadTicketAsync(AgentCaller caller, long number, long? before, int limit, CancellationToken ct)
    {
        var ticket = await TicketAsync(caller, number, ct);
        var page = await tickets.GetMessagesAsync(caller.TenantId, number, publicOnly: !caller.ReadsNotes, before, Math.Clamp(limit, 1, 100), ct);
        var lastSeq = await LastSeqAsync(caller, number, ct);
        var tags = (await agents.TagsAsync(caller.TenantId, [number], ct)).GetValueOrDefault(number) ?? [];
        var staffIds = (await StaffAsync(caller, ct)).ToDictionary(s => s.Id, s => s.Name);
        var agentIdentities = (await agents.ConnectionsAsync(caller.TenantId, includeRevoked: true, ct)).Select(c => c.IdentityId).ToHashSet();
        var held = await agents.RepliesAsync(caller.TenantId, number, "held", 20, ct);
        var waiting = await agents.ApprovalsAsync(caller.TenantId, "waiting", number, null, 50, ct);
        var person = await agents.PersonRequestedAsync(caller.TenantId, number, ct);
        return new JsonObject
        {
            ["number"] = ticket.Number,
            ["subject"] = ticket.Subject,
            ["status"] = ticket.Status.ToWire(),
            ["priority"] = ticket.Priority,
            ["category"] = ticket.CategoryId is { } cid ? new JsonObject { ["id"] = cid.ToString("D"), ["name"] = ticket.CategoryName } : null,
            ["tags"] = Strings(tags),
            ["assignee"] = ticket.AssigneeIdentityId is { } aid
                ? new JsonObject { ["id"] = staffIds.ContainsKey(aid) ? aid.ToString("D") : null, ["name"] = staffIds.GetValueOrDefault(aid) ?? "Staff" }
                : null,
            ["origin"] = ticket.Origin,
            ["requester"] = Name(page.Names, ticket.RequesterIdentityId, "Requester"),
            ["requester_asked_for_a_person"] = person is not null,
            ["created_at"] = ticket.CreatedAt,
            ["updated_at"] = ticket.UpdatedAt,
            ["last_seq"] = lastSeq,
            ["messages"] = new JsonArray([.. page.Messages.OrderBy(m => m.Seq).Select(m => (JsonNode?)Message(m, page, agentIdentities))]),
            ["older_messages"] = page.HasMore,
            ["your_replies_on_hold"] = new JsonArray([.. held.Where(h => h.ConnectionId == caller.ConnectionId).Select(h => (JsonNode?)new JsonObject
            {
                ["id"] = h.Id.ToString("D"), ["sends_at"] = h.HoldUntil, ["content"] = h.Content,
            })]),
            ["waiting_for_a_person"] = new JsonArray([.. waiting.Select(a => (JsonNode?)new JsonObject
            {
                ["request"] = a.Number, ["action"] = a.Action, ["yours"] = a.ConnectionId == caller.ConnectionId,
            })]),
        };
    }

    private static JsonObject Message(SupportMessageRecord m, SupportMessagePage page, HashSet<Guid> agentIdentities)
    {
        var who = m.AuthorRole switch
        {
            MessageAuthorRole.Staff when m.IsAssistant && m.AuthorIdentityId is { } a && agentIdentities.Contains(a) => "agent",
            MessageAuthorRole.Staff => "staff",
            MessageAuthorRole.System => "system",
            MessageAuthorRole.Participant => "participant",
            _ => "requester",
        };
        var retracted = m.RetractedAt is not null;
        return new JsonObject
        {
            ["seq"] = m.Seq,
            ["id"] = m.Id.ToString("D"),
            ["from"] = who,
            ["name"] = m.AuthorIdentityId is { } id ? page.Names.GetValueOrDefault(id)?.DisplayName : null,
            ["ai"] = m.IsAssistant,
            ["internal_note"] = m.Visibility == MessageVisibility.Internal,
            ["at"] = m.CreatedAt,
            ["text"] = m.RedactedAt is not null ? "This message was removed." : retracted ? AgentLevels.Tombstone(m.Visibility == MessageVisibility.Public) : m.Content,
            ["files"] = retracted || m.RedactedAt is not null ? new JsonArray() : new JsonArray([.. page.Attachments.Where(f => f.MessageId == m.Id)
                .Select(f => (JsonNode?)new JsonObject { ["name"] = f.FileName, ["type"] = f.ContentType, ["bytes"] = f.SizeBytes })]),
        };
    }

    public async Task<JsonObject> ListRequestsAsync(AgentCaller caller, string? kind, string? status, int limit, CancellationToken ct)
    {
        if (status is { Length: > 0 } && !RequestVocabulary.IsStatus(status))
            throw new AgentRefusal("invalid_argument", "status is " + string.Join(", ", RequestVocabulary.Statuses) + ".");
        var rows = await requests.QueueAsync(caller.TenantId, new RequestQueueQuery
        {
            Kind = kind is { Length: > 0 } ? kind : null, Status = status is { Length: > 0 } ? status : null, Limit = Math.Clamp(limit, 1, 100),
        }, ct);
        return new JsonObject
        {
            ["requests"] = new JsonArray([.. rows.Select(r => (JsonNode?)new JsonObject
            {
                ["number"] = r.Number, ["kind"] = r.Kind, ["title"] = r.Title, ["status"] = r.Status, ["priority"] = r.Priority, ["area"] = r.Area,
                ["reporters"] = r.ReporterCount, ["duplicate_of"] = r.DuplicateOfNumber, ["updated_at"] = r.UpdatedAt,
            })]),
        };
    }

    public async Task<JsonObject> ReadRequestAsync(AgentCaller caller, long number, CancellationToken ct)
    {
        var r = await requests.GetAsync(caller.TenantId, number, ct) ?? throw new AgentRefusal("not_found", "No such request in this community.");
        var filings = await requests.FilingsAsync(caller.TenantId, r.Id, ct);
        var events = await requests.EventsAsync(caller.TenantId, r.Id, ct);
        return new JsonObject
        {
            ["number"] = r.Number, ["kind"] = r.Kind, ["title"] = r.Title, ["status"] = r.Status, ["priority"] = r.Priority, ["area"] = r.Area,
            ["duplicate_of"] = r.DuplicateOfNumber, ["shipped_ref"] = r.ShippedRef, ["resolution_note"] = r.ResolutionNote,
            ["created_at"] = r.CreatedAt, ["updated_at"] = r.UpdatedAt,
            ["filings"] = new JsonArray([.. filings.Select(f => (JsonNode?)new JsonObject
            {
                ["filed_at"] = f.FiledAt, ["source"] = f.Source, ["reporter"] = f.ReporterErased ? "Someone (erased)" : f.ReporterDisplayName ?? "Someone",
                ["title"] = f.RedactedAt is null ? f.Title : "[removed]", ["summary"] = f.RedactedAt is null ? f.Summary : null,
                ["bug"] = f.Bug.IsEmpty || f.RedactedAt is not null ? null : new JsonObject
                {
                    ["affected_area"] = f.Bug.AffectedArea, ["expected"] = f.Bug.ExpectedResult, ["actual"] = f.Bug.ActualResult,
                    ["steps"] = f.Bug.Steps, ["environment"] = f.Bug.Environment, ["frequency"] = f.Bug.Frequency,
                },
                ["files"] = f.FileCount,
            })]),
            ["timeline"] = new JsonArray([.. events.Select(e => (JsonNode?)new JsonObject
            {
                ["kind"] = e.Kind, ["from"] = e.FromStatus, ["to"] = e.ToStatus, ["note"] = e.Note,
                // A staff note is the team's, an internal note's kin: shown only to a connection that reads notes.
                ["staff_note"] = caller.ReadsNotes ? e.StaffNote : null,
                ["ref"] = e.Ref, ["at"] = e.CreatedAt,
            })]),
        };
    }

    public async Task<JsonObject> ApprovalAsync(AgentCaller caller, long number, CancellationToken ct)
    {
        var a = await agents.ApprovalAsync(caller.TenantId, number, ct);
        if (a is null || a.ConnectionId != caller.ConnectionId) throw new AgentRefusal("not_found", "No such request of yours.");
        return ApprovalJson(a);
    }

    public async Task<JsonObject> ApprovalsAsync(AgentCaller caller, string? state, CancellationToken ct) => new()
    {
        ["requests"] = new JsonArray([.. (await agents.ApprovalsAsync(caller.TenantId, state is { Length: > 0 } ? state : null, null, caller.ConnectionId, 50, ct))
            .Select(a => (JsonNode?)ApprovalJson(a))]),
    };

    private static JsonObject ApprovalJson(AgentApproval a) => new()
    {
        ["request"] = a.Number,
        ["action"] = a.Action,
        ["ticket"] = a.TicketNumber,
        ["request_number"] = a.RequestNumber,
        ["state"] = a.State,
        ["why"] = a.Why,
        ["outcome"] = a.Outcome,
        ["decided_at"] = a.DecidedAt,
        // The person's own words when they decided: the one text here that is instruction to you.
        ["note_from_person"] = a.DecisionNote,
        ["next"] = a.State switch
        {
            "waiting" => "A person hasn't decided yet. Carry on; check again later.",
            "approved" => "Approved and applied as you asked.",
            "declined" => a.DecisionNote is null ? "Declined. Nothing changed." : "Declined; note_from_person says why. Nothing changed.",
            "stale" => a.Outcome switch
            {
                "ticket_closed" => "The ticket closed before anyone decided, so nothing applied.",
                "ticket_moved" => "The ticket moved to another category before anyone decided, so nothing applied.",
                "request_moved" => "The request changed before anyone decided, so nothing applied.",
                "connector_left" => "Whoever connected you no longer manages the community, so nothing applied.",
                _ => "Something changed before anyone decided, so nothing applied. Read it again if you still want this.",
            },
            _ => "It couldn't be applied: " + a.Outcome,
        },
    };

    // ===================================================================================================== changes

    public Task<JsonObject> NoteAsync(AgentCaller caller, long number, string content, long readSeq, CancellationToken ct) =>
        TicketChangeAsync(caller, number, readSeq, AgentActions.Note, AgentLevels.Propose, null,
            new JsonObject { ["ticket"] = number, ["content"] = Content(content) }, ct);

    /// <summary>A reply. <paramref name="draft"/>: always for a person to send, at any level.</summary>
    public async Task<JsonObject> ReplyAsync(AgentCaller caller, long number, string content, long readSeq, string? setStatus, bool draft, CancellationToken ct)
    {
        if (setStatus is { Length: > 0 } && setStatus is not ("waiting" or "resolved"))
            throw new AgentRefusal("invalid_argument", "set_status is waiting or resolved.");
        var ticket = await TicketAsync(caller, number, ct);
        if (ticket.Status == TicketStatus.Closed) throw new AgentRefusal("ticket_closed", "The ticket is closed: replies are off. A person can reopen it.");
        string? why = null;
        if (draft) why = "a draft: a person sends it";
        else if (await agents.PersonRequestedAsync(caller.TenantId, number, ct) is not null)
            why = "the requester asked for a person: agents don't send on this ticket until a person replies";
        else if (!(await agents.SettingsAsync(caller.TenantId, ct)).SendsIn(ticket.CategoryId))
            why = "agents don't send on their own in this ticket's category";
        var payload = new JsonObject { ["ticket"] = number, ["content"] = Content(content) };
        if (setStatus is { Length: > 0 }) payload["set_status"] = setStatus;
        return await TicketChangeAsync(caller, number, readSeq, AgentActions.Reply, why is null ? AgentLevels.Reply : AgentLevels.Person, why, payload, ct,
            approvalNeeds: AgentLevels.Reply);
    }

    public async Task<JsonObject> UpdateTicketAsync(AgentCaller caller, long number, long readSeq, string? status, string? priority, string? category,
        IReadOnlyList<string>? tags, string? assignee, CancellationToken ct)
    {
        var ticket = await TicketAsync(caller, number, ct);
        var payload = new JsonObject { ["ticket"] = number };
        var needs = AgentLevels.Propose;
        if (status is { Length: > 0 })
        {
            if (!SupportVocabulary.TryParseStatus(status, out var s) || s == TicketStatus.Closed)
                throw new AgentRefusal("invalid_argument", "status is open, in_progress, waiting or resolved (close_ticket closes).");
            if (s != ticket.Status)
            {
                payload["status"] = status;
                // Reply: waiting or resolved on a ticket it replied to. Anything else is Full's.
                var replyLevel = status is "waiting" or "resolved" && await agents.RepliedOnAsync(caller.TenantId, caller.ConnectionId, number, ct);
                needs = Max(needs, ticket.Status == TicketStatus.Closed ? AgentLevels.Full : replyLevel ? AgentLevels.Reply : AgentLevels.Full);
            }
        }
        if (priority is { Length: > 0 })
        {
            if (!SupportVocabulary.IsPriority(priority)) throw new AgentRefusal("invalid_argument", "priority is low, normal, high or urgent.");
            if (priority != ticket.Priority) { payload["priority"] = priority; needs = Max(needs, AgentLevels.Full); }
        }
        if (category is not null)
        {
            Guid? id = null;
            if (category is not ("" or "none"))
            {
                var cats = await categories.ListAsync(caller.TenantId, includeInactive: false, ct);
                id = cats.FirstOrDefault(c => c.Id.ToString("D") == category || string.Equals(c.Name, category, StringComparison.OrdinalIgnoreCase))?.Id
                     ?? throw new AgentRefusal("not_found", "No such category here: get_desk lists them.");
            }
            if (id != ticket.CategoryId) { payload["category_id"] = id?.ToString("D"); needs = Max(needs, AgentLevels.Full); }
        }
        if (tags is not null)
        {
            var clean = tags.Select(t => t.Trim().ToLowerInvariant()).Where(t => t.Length > 0).Distinct().Order(StringComparer.Ordinal).ToArray();
            if (clean.Length > 10 || clean.Any(t => !System.Text.RegularExpressions.Regex.IsMatch(t, "^[a-z0-9][a-z0-9_-]{0,31}$")))
                throw new AgentRefusal("invalid_argument", "At most 10 tags, each up to 32 letters, digits, - and _.");
            var current = (await agents.TagsAsync(caller.TenantId, [number], ct)).GetValueOrDefault(number) ?? [];
            if (!clean.SequenceEqual(current)) { payload["tags"] = new JsonArray([.. clean.Select(t => (JsonNode?)t)]); needs = Max(needs, AgentLevels.Full); }
        }
        if (assignee is not null)
        {
            Guid? id = assignee is "" or "none" ? null
                : Guid.TryParse(assignee, out var a) && (await StaffAsync(caller, ct)).Any(s => s.Id == a) ? a
                : throw new AgentRefusal("not_found", "No such staff member: get_desk lists them with their ids.");
            if (id != ticket.AssigneeIdentityId) { payload["assignee_identity_id"] = id?.ToString("D"); needs = Max(needs, AgentLevels.Full); }
        }
        if (payload.Count == 1) throw new AgentRefusal("nothing_to_change", "Nothing to change: every field already holds that.");
        return await TicketChangeAsync(caller, number, readSeq, AgentActions.TicketFields, needs, null, payload, ct);
    }

    public async Task<JsonObject> CloseAsync(AgentCaller caller, long number, long readSeq, CancellationToken ct)
    {
        var ticket = await TicketAsync(caller, number, ct);
        if (ticket.Status == TicketStatus.Closed) throw new AgentRefusal("nothing_to_change", "It's closed already.");
        return await TicketChangeAsync(caller, number, readSeq, AgentActions.Close, AgentLevels.Full, null, new JsonObject { ["ticket"] = number }, ct);
    }

    public async Task<JsonObject> ReopenAsync(AgentCaller caller, long number, long readSeq, CancellationToken ct)
    {
        var ticket = await TicketAsync(caller, number, ct);
        if (ticket.Status != TicketStatus.Closed) throw new AgentRefusal("nothing_to_change", "It isn't closed.");
        return await TicketChangeAsync(caller, number, readSeq, AgentActions.Reopen, AgentLevels.Full, null, new JsonObject { ["ticket"] = number }, ct);
    }

    /// <summary>Retracting a delivered reply is always a person's click (0006): the agent asks, a person retracts.</summary>
    public async Task<JsonObject> RetractAsync(AgentCaller caller, long number, long seq, CancellationToken ct)
    {
        await TicketAsync(caller, number, ct);
        var page = await tickets.GetMessagesAsync(caller.TenantId, number, publicOnly: true, seq + 1, 1, ct);
        var message = page.Messages.FirstOrDefault(m => m.Seq == seq && m.AuthorIdentityId == caller.IdentityId)
                      ?? throw new AgentRefusal("not_found", "No reply of yours with that seq on this ticket.");
        if (message.RetractedAt is not null) throw new AgentRefusal("nothing_to_change", "It's retracted already.");
        var lastSeq = await LastSeqAsync(caller, number, ct);
        return await TicketChangeAsync(caller, number, lastSeq, AgentActions.Retract, AgentLevels.Person,
            "a delivered reply can't be unread: a person retracts it", new JsonObject { ["ticket"] = number, ["message_id"] = message.Id.ToString("D") }, ct);
    }

    public async Task<JsonObject> FileRequestAsync(AgentCaller caller, string kind, string title, string? summary, RequestBugFields? bug, long? forTicket,
        CancellationToken ct)
    {
        if (forTicket is { } n) await TicketAsync(caller, n, ct);
        if (string.IsNullOrWhiteSpace(title) || title.Length > 300) throw new AgentRefusal("invalid_argument", "title is 1 to 300 characters.");
        var payload = new JsonObject
        {
            ["filing_id"] = Guid.NewGuid().ToString("D"), ["kind"] = kind, ["title"] = title.Trim(),
        };
        if (summary is { Length: > 0 }) payload["summary"] = summary.Length > MaxContent ? throw new AgentRefusal("invalid_argument", "summary is at most 20000 characters.") : summary;
        if (bug is { IsEmpty: false } b)
            payload["bug"] = new JsonObject
            {
                ["affectedArea"] = b.AffectedArea, ["expectedResult"] = b.ExpectedResult, ["actualResult"] = b.ActualResult,
                ["steps"] = b.Steps, ["environment"] = b.Environment, ["frequency"] = b.Frequency,
            };
        if (forTicket is { } t) payload["for_ticket"] = t;
        // For a ticket's requester it shows in their My requests (a thing they see): Reply. As the agent itself: Propose.
        return await ChangeAsync(caller, AgentActions.FileRequest, forTicket is null ? AgentLevels.Propose : AgentLevels.Reply, null, forTicket, null, payload, ct);
    }

    public async Task<JsonObject> TriageRequestAsync(AgentCaller caller, long number, string? status, string? note, string? priority, string? area,
        string? assignee, CancellationToken ct)
    {
        var r = await requests.GetAsync(caller.TenantId, number, ct) ?? throw new AgentRefusal("not_found", "No such request in this community.");
        var payload = new JsonObject { ["request"] = number };
        if (status is { Length: > 0 } && status != r.Status)
        {
            if (!RequestVocabulary.StaffStatuses.Contains(status))
                throw new AgentRefusal("invalid_argument", "status is " + string.Join(", ", RequestVocabulary.StaffStatuses) + " (a duplicate is a person's merge).");
            payload["status"] = status;
            if (note is { Length: > 0 }) payload["note"] = note.Length > 2000 ? throw new AgentRefusal("invalid_argument", "note is at most 2000 characters.") : note;
        }
        if (priority is { Length: > 0 } && priority != r.Priority)
        {
            if (!RequestVocabulary.Priorities.Contains(priority)) throw new AgentRefusal("invalid_argument", "priority is low, normal, high or urgent.");
            payload["priority"] = priority;
        }
        if (area is { Length: > 0 } && area != r.Area) payload["area"] = area.Length > 200 ? throw new AgentRefusal("invalid_argument", "area is at most 200 characters.") : area;
        if (assignee is not null)
        {
            Guid? id = assignee is "" or "none" ? null
                : Guid.TryParse(assignee, out var a) && (await StaffAsync(caller, ct)).Any(s => s.Id == a) ? a
                : throw new AgentRefusal("not_found", "No such staff member: get_desk lists them with their ids.");
            if (id != r.AssigneeIdentityId) payload["assignee_identity_id"] = id?.ToString("D");
        }
        if (payload.Count == 1) throw new AgentRefusal("nothing_to_change", "Nothing to change: every field already holds that.");
        return await ChangeAsync(caller, AgentActions.TriageRequest, AgentLevels.Full, null, null, number, payload, ct);
    }

    public async Task<JsonObject> AskReporterAsync(AgentCaller caller, long number, string question, CancellationToken ct)
    {
        _ = await requests.GetAsync(caller.TenantId, number, ct) ?? throw new AgentRefusal("not_found", "No such request in this community.");
        // A question opens a ticket in no category: with the send scope narrowed to some categories, it waits for a person.
        var scoped = (await agents.SettingsAsync(caller.TenantId, ct)).SendCategoryIds is not null;
        return await ChangeAsync(caller, AgentActions.AskReporter, scoped ? AgentLevels.Person : AgentLevels.Reply,
            scoped ? "agents don't send on their own outside the categories the community picked" : null, null, number,
            new JsonObject { ["request"] = number, ["content"] = Content(question) }, ct, approvalNeeds: AgentLevels.Reply);
    }

    // ===================================================================================================== the choke point

    /// <summary>A ticket change: the seq the agent read must still be the ticket's last it can see, then the level decides.</summary>
    private async Task<JsonObject> TicketChangeAsync(AgentCaller caller, long number, long readSeq, string action, string needs, string? why,
        JsonObject payload, CancellationToken ct, string? approvalNeeds = null)
    {
        var lastSeq = await LastSeqAsync(caller, number, ct);
        if (readSeq < lastSeq)
            throw new AgentRefusal("stale_read", $"The ticket has messages after seq {readSeq}: read it again (read_ticket) and pass last_seq {lastSeq}.",
                new JsonObject { ["last_seq"] = lastSeq });
        try
        {
            return await ChangeAsync(caller, action, needs, why, number, null, payload, ct, approvalNeeds: approvalNeeds, readSeq: readSeq);
        }
        catch (SupportRefusalException refusal) when (refusal.DatabaseCode == "stale_read")
        {
            // A message arrived between the read check above and the write (checked again under the ticket's lock).
            var now = await LastSeqAsync(caller, number, ct);
            throw new AgentRefusal("stale_read", $"The ticket has messages after seq {readSeq}: read it again (read_ticket) and pass last_seq {now}.",
                new JsonObject { ["last_seq"] = now });
        }
    }

    /// <summary>
    /// The one place a change is judged: at the connection's level (read fresh for this call) it applies, as the agent;
    /// below it, the change is stored verbatim as an approval request a person decides.
    /// </summary>
    private async Task<JsonObject> ChangeAsync(AgentCaller caller, string action, string needs, string? why, long? ticketNumber, long? requestNumber,
        JsonObject payload, CancellationToken ct, string? approvalNeeds = null, long? readSeq = null)
    {
        if (AgentLevels.Allows(caller.Level, needs))
        {
            var applied = await agents.ApplyAsync(caller.TenantId, caller.ConnectionId, action, payload, readSeq, ct);
            await AfterAppliedAsync(caller.TenantId, applied, ct);
            return AppliedJson(applied);
        }
        var recorded = needs == AgentLevels.Person ? approvalNeeds ?? AgentLevels.Person : needs;
        var reason = why ?? $"this needs {Cap(needs)}; your connection is {Cap(caller.Level)}";
        var (number, _, pinned) = await agents.CreateApprovalAsync(caller.TenantId, caller.ConnectionId, action, ticketNumber, requestNumber, payload,
            recorded, reason, readSeq, ct);
        return new JsonObject
        {
            ["waiting_for_person"] = true,
            ["request"] = number,
            ["why"] = $"{Cap(reason)}; request #{number} is waiting for a person.",
            ["pinned_seq"] = pinned,
            ["next"] = "Not an error: carry on, and check it later with get_approval.",
        };
    }

    private static JsonObject AppliedJson(AgentApplied a)
    {
        var o = new JsonObject { ["done"] = true, ["action"] = a.Kind };
        if (a.TicketNumber is { } t) o["ticket"] = t;
        if (a.RequestNumber is { } r) o["request_number"] = r;
        if (a.Seq is { } s) o["seq"] = s;
        if (a.TicketStatus is { } st) o["status"] = st;
        if (a.ReplyId is { } h)
        {
            o["reply_id"] = h.ToString("D");
            o["sends_at"] = a.HoldUntil;
            o["note"] = "It waits out the community's send hold; staff can stop it until then. It carries an AI label.";
        }
        if (a.ActionId is { } id) o["undo"] = $"A person can undo this in one click (action {id}).";
        return o;
    }

    /// <summary>
    /// What follows a change that committed: a reply with no hold goes now; status changes reach the transports. A
    /// failure here is logged and never fails the agent's call: the release worker retries the reply.
    /// </summary>
    internal async Task AfterAppliedAsync(Guid tenantId, AgentApplied applied, CancellationToken ct)
    {
        try
        {
            if (applied.ReplyId is { } replyId && applied.HoldUntil is { } until && until <= clock.GetUtcNow())
                await ReleaseAsync(tenantId, replyId, ct);
            else if (applied.TicketNumber is { } number && applied.Kind is AgentActions.TicketFields or AgentActions.Close or AgentActions.Reopen
                     && await tickets.GetAsync(tenantId, number, ct) is { } after)
            {
                if (applied.StatusChanged) await fanOut.StatusChangedAsync(tenantId, after, FanOutActor.Staff);
                else await fanOut.StaffChangeAsync(tenantId, after);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Log(LogLevel.Warning, ex, $"An agent change's follow-up failed ({applied.Kind}).");
        }
    }

    /// <summary>Releases a held reply whose hold has ended, then its fan-out (the Discord relay), then marks it fanned out.</summary>
    public async Task<AgentReleaseResult> ReleaseAsync(Guid tenantId, Guid replyId, CancellationToken ct)
    {
        var result = await agents.ReleaseAsync(tenantId, replyId, ct);
        if (result.State == "released") await FanOutReleasedAsync(tenantId, replyId, result, ct);
        return result;
    }

    internal async Task FanOutReleasedAsync(Guid tenantId, Guid replyId, AgentReleaseResult result, CancellationToken ct)
    {
        if (result.TicketNumber is { } number && result.MessageId is { } messageId && await tickets.GetAsync(tenantId, number, ct) is { } ticket)
        {
            var page = await tickets.GetMessagesAsync(tenantId, number, publicOnly: false, null, 50, ct);
            if (page.Messages.FirstOrDefault(m => m.Id == messageId) is { } message)
            {
                if (ticket.CreatedVia == "staff" && page.Messages.Count == 1) await fanOut.TicketCreatedAsync(tenantId, number);
                await fanOut.MessageAddedAsync(tenantId, ticket, message, page.Attachments, page.Names, statusChanged: false, FanOutActor.Staff);
            }
        }
        await agents.MarkFannedOutAsync(tenantId, replyId, ct);
    }

    // ===================================================================================================== helpers

    private async Task<SupportTicketRecord> TicketAsync(AgentCaller caller, long number, CancellationToken ct) =>
        await tickets.GetAsync(caller.TenantId, number, ct) ?? throw new AgentRefusal("not_found", "No such ticket in this community.");

    /// <summary>The ticket's last message this connection can see (public only, unless it reads notes).</summary>
    private async Task<long> LastSeqAsync(AgentCaller caller, long number, CancellationToken ct)
    {
        var page = await tickets.GetMessagesAsync(caller.TenantId, number, publicOnly: !caller.ReadsNotes, null, 1, ct);
        return page.Messages.Count == 0 ? 0 : page.Messages.Max(m => m.Seq);
    }

    /// <summary>Who can take tickets here: their identity ids (staff's, never a requester's) and names.</summary>
    private async Task<IReadOnlyList<(Guid Id, string Name)>> StaffAsync(AgentCaller caller, CancellationToken ct)
    {
        if (await tenants.GetByIdAsync(caller.TenantId, ct) is not { } tenant) return [];
        var members = await AgentSupport.Api.Routes.StaffRoutes.MembersAsync(tenant, adapter, identities, communities, capabilities, ct) ?? [];
        return [.. members.Select(m => (Guid.Parse(m.IdentityId), m.DisplayName))];
    }

    private static string Content(string content)
    {
        if (string.IsNullOrWhiteSpace(content)) throw new AgentRefusal("invalid_argument", "Write something.");
        if (content.Length > MaxContent) throw new AgentRefusal("invalid_argument", $"At most {MaxContent} characters.");
        return content.Trim();
    }

    private static string Max(string a, string b) => AgentLevels.Rank(a) >= AgentLevels.Rank(b) ? a : b;

    private static string Cap(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    private static JsonArray Strings(IEnumerable<string> values) => new([.. values.Select(v => (JsonNode?)v)]);

    private static string Name(IReadOnlyDictionary<Guid, SupportIdentityName> names, Guid id, string fallback) =>
        names.GetValueOrDefault(id) is { } n ? n.Erased ? "Someone (erased)" : n.DisplayName ?? fallback : fallback;
}
