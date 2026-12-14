using AgentSupport.Core.Tickets;

namespace AgentSupport.Core.Lifecycle;

/// <summary>The staff bulk door's two actions (<c>POST …/staff/tickets/bulk</c>).</summary>
public enum BulkAction
{
    Close,
    Resolve,
}

/// <summary>One ticket's answer in a bulk request.</summary>
public sealed record BulkItemOutcome(long Number, LifecycleOutcome Outcome);

/// <summary>
/// Staff edits that aren't status moves: bulk close / resolve (the same rules per ticket) and the
/// priority / category fields of <c>PATCH …/staff/tickets/{n}</c>. Priority and category may change on a closed ticket,
/// as today (<c>fn_update_ticket_priority</c> has no closed check); each change is a staff-audience event.
/// </summary>
public static class TicketEdits
{
    public const string InvalidPriority = "invalid_priority";

    /// <summary>Each ticket judged on its own; one refusal never stops the rest.</summary>
    public static IReadOnlyList<BulkItemOutcome> ApplyBulk(BulkAction action, IEnumerable<(long Number, TicketLifecycle State)> tickets)
    {
        ArgumentNullException.ThrowIfNull(tickets);
        var to = action switch
        {
            BulkAction.Close => TicketStatus.Closed,
            BulkAction.Resolve => TicketStatus.Resolved,
            _ => throw new ArgumentOutOfRangeException(nameof(action), action, null),
        };
        return tickets
            .Select(ticket => new BulkItemOutcome(ticket.Number, TicketStateMachine.Apply(ticket.State, new LifecycleAction.SetStatus(to))))
            .ToArray();
    }

    /// <summary>
    /// A priority change: null when nothing changes, else the event to write. An unknown priority is refused before
    /// anything is judged (422 <see cref="InvalidPriority"/>).
    /// </summary>
    public static LifecycleEvent? PriorityChange(string current, string requested)
    {
        if (!SupportVocabulary.IsPriority(requested))
            throw new SupportValidationException(InvalidPriority, $"Priority must be one of {string.Join(", ", SupportVocabulary.Priorities)}.");
        return string.Equals(current, requested, StringComparison.Ordinal)
            ? null
            : new LifecycleEvent(TicketEventKind.Priority, current, requested, null, SupportAudience.Staff);
    }

    /// <summary>A category change (null clears it): null when nothing changes, else the event to write.</summary>
    public static LifecycleEvent? CategoryChange(Guid? current, Guid? requested) =>
        current == requested
            ? null
            : new LifecycleEvent(TicketEventKind.Category, current?.ToString(), requested?.ToString(), null, SupportAudience.Staff);
}
