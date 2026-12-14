using AgentSupport.Core.Tickets;

namespace AgentSupport.Core.Lifecycle;

/// <summary>
/// The part of a ticket the status machine judges: its status, whether someone is assigned, whether a reopen request
/// is pending, and whether its requester was erased. Built from <see cref="SupportTicketRecord"/> by
/// <see cref="From(SupportTicketRecord)"/>; a write applies the outcome as a compare-and-set against exactly this state
/// (<c>ISupportTicketStore</c>), so a concurrent change is a conflict to re-judge, never a silent overwrite.
/// </summary>
public sealed record TicketLifecycle(
    TicketStatus Status,
    Guid? AssigneeIdentityId,
    bool ReopenRequestPending = false,
    bool IsRedacted = false)
{
    public static TicketLifecycle From(SupportTicketRecord ticket)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        return new TicketLifecycle(ticket.Status, ticket.AssigneeIdentityId, ticket.ReopenRequestPending, ticket.RedactedAt is not null);
    }
}

/// <summary>One thing that happens to a ticket. Who may do it is the authorization evaluator's; what it does is here.</summary>
public abstract record LifecycleAction
{
    private LifecycleAction() { }

    /// <summary>Staff (<c>ticket.act</c>) sets a status: <c>PATCH …/staff/tickets/{n}</c>, bulk close / resolve.</summary>
    public sealed record SetStatus(TicketStatus To) : LifecycleAction;

    /// <summary>Staff reopens a closed ticket, with a required note: <c>POST …/staff/tickets/{n}/reopen</c>.</summary>
    public sealed record Reopen(string Note) : LifecycleAction;

    /// <summary>Staff declines a pending reopen request, with a note: <c>POST …/reopen-request/decline</c>.</summary>
    public sealed record DeclineReopenRequest(string Note) : LifecycleAction;

    /// <summary>The requester closes their ticket: <c>POST …/me/tickets/{n}/close</c>.</summary>
    public sealed record RequesterClose : LifecycleAction;

    /// <summary>The requester asks to reopen a closed ticket: <c>POST …/me/tickets/{n}/reopen-request</c>.</summary>
    public sealed record RequestReopen(string? Note) : LifecycleAction;

    /// <summary>Staff assigns (or, with null, unassigns): <c>POST …/staff/tickets/{n}/assign</c>.</summary>
    public sealed record Assign(Guid? AssigneeIdentityId) : LifecycleAction;

    /// <summary>
    /// A message is added. <paramref name="SetWaiting"/> is the staff composer's box (default true for a public reply,
    /// today's <c>autoSetWaiting</c>); it means nothing for any other author.
    /// </summary>
    public sealed record PostMessage(
        MessageAuthorRole AuthorRole,
        MessageVisibility Visibility,
        bool IsAssistant = false,
        bool SetWaiting = false) : LifecycleAction;
}

/// <summary>An event row the transition writes in the same transaction (every transition writes one).</summary>
public sealed record LifecycleEvent(
    TicketEventKind Kind,
    string? FromValue,
    string? ToValue,
    string? Note,
    SupportAudience Audience);

/// <summary>
/// Whether a refusal is the caller's bad input (422, as every validation refusal of the support schema's functions and
/// 's ref_not_allowed) or the ticket's state (409, with the current status).
/// </summary>
public enum LifecycleRefusalKind
{
    Invalid,
    Conflict,
}

/// <summary>What <see cref="TicketStateMachine.Apply"/> decided.</summary>
public abstract record LifecycleOutcome
{
    private LifecycleOutcome() { }

    /// <summary>
    /// The action stands. <paramref name="State"/> is the ticket after it; <paramref name="Events"/> the rows to write
    /// (empty when nothing changed, e.g. an internal note, or an assign to the person already assigned).
    /// </summary>
    public sealed record Applied(TicketLifecycle State, IReadOnlyList<LifecycleEvent> Events) : LifecycleOutcome
    {
        public bool StatusChanged(TicketLifecycle before) => before.Status != State.Status;
    }

    /// <summary>Refused: nothing is written. 409s carry the ticket's current status.</summary>
    public sealed record Refused(LifecycleRefusalKind Kind, string Code, TicketStatus CurrentStatus) : LifecycleOutcome
    {
        public int HttpStatus => Kind == LifecycleRefusalKind.Invalid ? 422 : 409;
    }
}

/// <summary>
/// The machine's refusal codes (the 409 / 422 <c>code</c> the API answers). Where the plan names no code, the support
/// schema's functions' code is used (the schema migrations), so both answer alike.
/// </summary>
public static class LifecycleCodes
{
    /// <summary>409: not a transition lists from the current status.</summary>
    public const string InvalidTransition = "transition_not_allowed";

    /// <summary>
    /// 409: a public message on a closed ticket (replies are disabled; staff may still add internal notes), or an
    /// assignment on a closed ticket (today's "Cannot assign a closed ticket").
    /// </summary>
    public const string TicketClosed = "ticket_closed";

    /// <summary>409: the requester was erased; the ticket is never reopened.</summary>
    public const string TicketRedacted = "ticket_redacted";

    /// <summary>409: a reopen, or a reopen request, on a ticket that isn't closed.</summary>
    public const string TicketNotClosed = "ticket_not_closed";

    /// <summary>409: one reopen request is pending already.</summary>
    public const string ReopenAlreadyRequested = "reopen_already_requested";

    /// <summary>409: a decline with no pending reopen request.</summary>
    public const string NoReopenRequest = "reopen_not_requested";

    /// <summary>422: a reopen or a decline without its required note.</summary>
    public const string NoteRequired = "note_required";

    /// <summary>422: an internal message from anyone but staff or the system (the table's CHECK).</summary>
    public const string InternalRequiresStaff = "internal_requires_staff";
}

/// <summary>
/// The status machine of, as one pure function. The table it implements:
/// <code>
/// From Staff (ticket.act) Requester Automatic
/// open in_progress, resolved, closed close assign -> in_progress; staff public reply ->
///                                                                   waiting with setWaiting, else in_progress
/// in_progress waiting, resolved, closed close staff public reply with setWaiting -> waiting
/// waiting in_progress, resolved, closed close requester reply -> in_progress if assigned, else open
/// resolved open, in_progress, closed close requester reply -> as above
/// closed Reopen -> open (assignee kept, Request reopen -
///              required note; event reopened) (one pending)
/// </code>
/// Internal notes never move status. Two rows of today's <c>fn_add_ticket_message</c> that doesn't spell out are
/// kept, as recorded: an assistant-authored message (intake's transcript, <c>is_assistant</c>) and a
/// system-authored one are bookkeeping and move nothing; a Discord <c>participant</c>'s public reply moves the ticket as
/// the requester's would (today it is recorded as a non-staff reply).
/// </summary>
public static class TicketStateMachine
{
    private static readonly IReadOnlyDictionary<TicketStatus, TicketStatus[]> StaffTransitions =
        new Dictionary<TicketStatus, TicketStatus[]>
        {
            [TicketStatus.Open] = [TicketStatus.InProgress, TicketStatus.Resolved, TicketStatus.Closed],
            [TicketStatus.InProgress] = [TicketStatus.Waiting, TicketStatus.Resolved, TicketStatus.Closed],
            [TicketStatus.Waiting] = [TicketStatus.InProgress, TicketStatus.Resolved, TicketStatus.Closed],
            [TicketStatus.Resolved] = [TicketStatus.Open, TicketStatus.InProgress, TicketStatus.Closed],
            // Out of closed only through Reopen, which carries the required note.
            [TicketStatus.Closed] = [],
        };

    /// <summary>The statuses staff may set from <paramref name="from"/> (the PATCH / bulk door).</summary>
    public static IReadOnlyList<TicketStatus> StaffTargets(TicketStatus from) => StaffTransitions[from];

    public static LifecycleOutcome Apply(TicketLifecycle state, LifecycleAction action)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(action);

        return action switch
        {
            LifecycleAction.SetStatus set => SetStatus(state, set.To),
            LifecycleAction.Reopen reopen => Reopen(state, reopen.Note),
            LifecycleAction.DeclineReopenRequest decline => Decline(state, decline.Note),
            LifecycleAction.RequesterClose => RequesterClose(state),
            LifecycleAction.RequestReopen request => RequestReopen(state, request.Note),
            LifecycleAction.Assign assign => Assign(state, assign.AssigneeIdentityId),
            LifecycleAction.PostMessage message => PostMessage(state, message),
            _ => throw new ArgumentOutOfRangeException(nameof(action), action, "Unknown lifecycle action."),
        };
    }

    private static LifecycleOutcome SetStatus(TicketLifecycle state, TicketStatus to)
    {
        // Out of closed only through Reopen: the same code the support schema answers (fn_support_set_status).
        if (state.Status == TicketStatus.Closed) return Conflict(LifecycleCodes.TicketClosed, state);
        if (!StaffTransitions[state.Status].Contains(to))
            return Conflict(LifecycleCodes.InvalidTransition, state);
        return Moved(state, to);
    }

    private static LifecycleOutcome Reopen(TicketLifecycle state, string note)
    {
        if (string.IsNullOrWhiteSpace(note)) return Invalid(LifecycleCodes.NoteRequired, state);
        if (state.IsRedacted) return Conflict(LifecycleCodes.TicketRedacted, state);
        // Today's fn_reopen_ticket falls through to a plain move to 'open' on a ticket that isn't closed; grants
        // Reopen out of closed only (an open move from resolved is SetStatus), so anything else is refused with the
        // current status.
        if (state.Status != TicketStatus.Closed) return Conflict(LifecycleCodes.TicketNotClosed, state);

        var after = state with { Status = TicketStatus.Open, ReopenRequestPending = false };
        return new LifecycleOutcome.Applied(after,
        [
            new LifecycleEvent(TicketEventKind.Reopened, Wire(TicketStatus.Closed), Wire(TicketStatus.Open), note.Trim(), SupportAudience.Requester),
        ]);
    }

    private static LifecycleOutcome Decline(TicketLifecycle state, string note)
    {
        if (string.IsNullOrWhiteSpace(note)) return Invalid(LifecycleCodes.NoteRequired, state);
        if (state.Status != TicketStatus.Closed) return Conflict(LifecycleCodes.TicketNotClosed, state);
        if (!state.ReopenRequestPending) return Conflict(LifecycleCodes.NoReopenRequest, state);

        return new LifecycleOutcome.Applied(state with { ReopenRequestPending = false },
        [
            new LifecycleEvent(TicketEventKind.ReopenDeclined, null, null, note.Trim(), SupportAudience.Requester),
        ]);
    }

    private static LifecycleOutcome RequesterClose(TicketLifecycle state) =>
        state.Status == TicketStatus.Closed
            ? Conflict(LifecycleCodes.InvalidTransition, state)
            : Moved(state, TicketStatus.Closed);

    private static LifecycleOutcome RequestReopen(TicketLifecycle state, string? note)
    {
        if (state.IsRedacted) return Conflict(LifecycleCodes.TicketRedacted, state);
        if (state.Status != TicketStatus.Closed) return Conflict(LifecycleCodes.TicketNotClosed, state);
        if (state.ReopenRequestPending) return Conflict(LifecycleCodes.ReopenAlreadyRequested, state);

        var trimmed = string.IsNullOrWhiteSpace(note) ? null : note.Trim();
        return new LifecycleOutcome.Applied(state with { ReopenRequestPending = true },
        [
            new LifecycleEvent(TicketEventKind.ReopenRequested, null, null, trimmed, SupportAudience.Requester),
        ]);
    }

    private static LifecycleOutcome Assign(TicketLifecycle state, Guid? assignee)
    {
        // Today's fn_assign_ticket: "Cannot assign a closed ticket."
        if (state.Status == TicketStatus.Closed) return Conflict(LifecycleCodes.TicketClosed, state);
        if (state.AssigneeIdentityId == assignee) return new LifecycleOutcome.Applied(state, []);

        var events = new List<LifecycleEvent>(2)
        {
            new(TicketEventKind.Assigned, state.AssigneeIdentityId?.ToString(), assignee?.ToString(), null, SupportAudience.Staff),
        };
        var after = state with { AssigneeIdentityId = assignee };
        if (assignee is not null && state.Status == TicketStatus.Open)
        {
            events.Add(StatusEvent(TicketStatus.Open, TicketStatus.InProgress));
            after = after with { Status = TicketStatus.InProgress };
        }
        return new LifecycleOutcome.Applied(after, events);
    }

    private static LifecycleOutcome PostMessage(TicketLifecycle state, LifecycleAction.PostMessage message)
    {
        if (message.Visibility == MessageVisibility.Internal)
        {
            // Internal notes never move status, closed tickets included (the staff composer sends one on a closed ticket).
            return message.AuthorRole is MessageAuthorRole.Staff or MessageAuthorRole.System
                ? new LifecycleOutcome.Applied(state, [])
                : Invalid(LifecycleCodes.InternalRequiresStaff, state);
        }

        // Assistant- and system-authored messages are bookkeeping (today's fn_add_ticket_message: "they never reopen a
        // waiting/resolved ticket and never fake a staff move"). Intake may append its transcript to a filing whatever
        // the filing's status, so they are not refused on a closed ticket either.
        if (message.IsAssistant || message.AuthorRole == MessageAuthorRole.System)
            return new LifecycleOutcome.Applied(state, []);

        // A person's public message on a closed ticket: replies are disabled; the requester asks to reopen.
        if (state.Status == TicketStatus.Closed) return Conflict(LifecycleCodes.TicketClosed, state);

        return message.AuthorRole switch
        {
            MessageAuthorRole.Staff => StaffReply(state, message.SetWaiting),
            MessageAuthorRole.Requester or MessageAuthorRole.Participant => RequesterReply(state),
            _ => throw new ArgumentOutOfRangeException(nameof(message), message.AuthorRole, null),
        };
    }

    private static LifecycleOutcome StaffReply(TicketLifecycle state, bool setWaiting)
    {
        if (setWaiting && state.Status is TicketStatus.Open or TicketStatus.InProgress)
            return Moved(state, TicketStatus.Waiting);
        if (!setWaiting && state.Status == TicketStatus.Open)
            return Moved(state, TicketStatus.InProgress);
        return new LifecycleOutcome.Applied(state, []);
    }

    private static LifecycleOutcome RequesterReply(TicketLifecycle state)
    {
        if (state.Status is not (TicketStatus.Waiting or TicketStatus.Resolved))
            return new LifecycleOutcome.Applied(state, []);
        return Moved(state, state.AssigneeIdentityId is not null ? TicketStatus.InProgress : TicketStatus.Open);
    }

    private static LifecycleOutcome.Applied Moved(TicketLifecycle state, TicketStatus to) =>
        new(state with { Status = to }, [StatusEvent(state.Status, to)]);

    private static LifecycleEvent StatusEvent(TicketStatus from, TicketStatus to) =>
        new(TicketEventKind.Status, Wire(from), Wire(to), null, SupportAudience.Requester);

    private static string Wire(TicketStatus status) => status.ToWire();

    private static LifecycleOutcome.Refused Conflict(string code, TicketLifecycle state) =>
        new(LifecycleRefusalKind.Conflict, code, state.Status);

    private static LifecycleOutcome.Refused Invalid(string code, TicketLifecycle state) =>
        new(LifecycleRefusalKind.Invalid, code, state.Status);
}
