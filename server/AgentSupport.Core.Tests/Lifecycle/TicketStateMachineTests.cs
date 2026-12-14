using AgentSupport.Core.Lifecycle;
using AgentSupport.Core.Tickets;
using Xunit;

namespace AgentSupport.Core.Tests.Lifecycle;

/// <summary>
/// The status machine against : every listed transition allowed,
/// every other refused 409 with the current status, each applied transition writing exactly one event.
/// </summary>
public sealed class TicketStateMachineTests
{
    private static readonly Guid Staffer = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid Other = Guid.Parse("22222222-2222-2222-2222-222222222222");

    // 's staff column, written out independently of the machine's own table.
    private static readonly Dictionary<TicketStatus, TicketStatus[]> Listed = new()
    {
        [TicketStatus.Open] = [TicketStatus.InProgress, TicketStatus.Resolved, TicketStatus.Closed],
        [TicketStatus.InProgress] = [TicketStatus.Waiting, TicketStatus.Resolved, TicketStatus.Closed],
        [TicketStatus.Waiting] = [TicketStatus.InProgress, TicketStatus.Resolved, TicketStatus.Closed],
        [TicketStatus.Resolved] = [TicketStatus.Open, TicketStatus.InProgress, TicketStatus.Closed],
        [TicketStatus.Closed] = [],
    };

    public static TheoryData<TicketStatus, TicketStatus> EveryPair()
    {
        var data = new TheoryData<TicketStatus, TicketStatus>();
        foreach (var from in Enum.GetValues<TicketStatus>())
            foreach (var to in Enum.GetValues<TicketStatus>())
                data.Add(from, to);
        return data;
    }

    private static TicketLifecycle At(TicketStatus status, Guid? assignee = null, bool reopenPending = false, bool redacted = false) =>
        new(status, assignee, reopenPending, redacted);

    [Theory]
    [MemberData(nameof(EveryPair))]
    public void A_staff_status_change_is_allowed_exactly_as_listed(TicketStatus from, TicketStatus to)
    {
        var outcome = TicketStateMachine.Apply(At(from, Staffer), new LifecycleAction.SetStatus(to));

        if (Listed[from].Contains(to))
        {
            var applied = Assert.IsType<LifecycleOutcome.Applied>(outcome);
            Assert.Equal(to, applied.State.Status);
            Assert.Equal(Staffer, applied.State.AssigneeIdentityId);
            var evt = Assert.Single(applied.Events);
            Assert.Equal(TicketEventKind.Status, evt.Kind);
            Assert.Equal(from.ToWire(), evt.FromValue);
            Assert.Equal(to.ToWire(), evt.ToValue);
            Assert.Equal(SupportAudience.Requester, evt.Audience);
        }
        else
        {
            var refused = Assert.IsType<LifecycleOutcome.Refused>(outcome);
            Assert.Equal(409, refused.HttpStatus);
            Assert.Equal(from == TicketStatus.Closed ? LifecycleCodes.TicketClosed : LifecycleCodes.InvalidTransition, refused.Code);
            Assert.Equal(from, refused.CurrentStatus);
        }
    }

    [Theory]
    [InlineData(TicketStatus.Open)]
    [InlineData(TicketStatus.InProgress)]
    [InlineData(TicketStatus.Waiting)]
    [InlineData(TicketStatus.Resolved)]
    public void The_requester_closes_from_any_open_state(TicketStatus from)
    {
        var applied = Assert.IsType<LifecycleOutcome.Applied>(TicketStateMachine.Apply(At(from), new LifecycleAction.RequesterClose()));

        Assert.Equal(TicketStatus.Closed, applied.State.Status);
        Assert.Equal(TicketEventKind.Status, Assert.Single(applied.Events).Kind);
    }

    [Fact]
    public void Closing_a_closed_ticket_is_refused_with_its_status()
    {
        var refused = Assert.IsType<LifecycleOutcome.Refused>(TicketStateMachine.Apply(At(TicketStatus.Closed), new LifecycleAction.RequesterClose()));
        Assert.Equal((409, TicketStatus.Closed), (refused.HttpStatus, refused.CurrentStatus));
    }

    [Fact]
    public void Reopen_returns_a_closed_ticket_to_open_keeping_its_assignee_and_records_the_note()
    {
        var before = At(TicketStatus.Closed, Staffer, reopenPending: true);

        var applied = Assert.IsType<LifecycleOutcome.Applied>(TicketStateMachine.Apply(before, new LifecycleAction.Reopen("  customer replied by email  ")));

        Assert.Equal(TicketStatus.Open, applied.State.Status);
        Assert.Equal(Staffer, applied.State.AssigneeIdentityId);
        Assert.False(applied.State.ReopenRequestPending);
        var evt = Assert.Single(applied.Events);
        Assert.Equal(TicketEventKind.Reopened, evt.Kind);
        Assert.Equal(("closed", "open", "customer replied by email"), (evt.FromValue, evt.ToValue, evt.Note));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Reopen_without_a_note_is_refused_as_bad_input(string note)
    {
        var refused = Assert.IsType<LifecycleOutcome.Refused>(TicketStateMachine.Apply(At(TicketStatus.Closed), new LifecycleAction.Reopen(note)));
        Assert.Equal((422, LifecycleCodes.NoteRequired), (refused.HttpStatus, refused.Code));
    }

    [Fact]
    public void A_redacted_ticket_is_never_reopened()
    {
        var refused = Assert.IsType<LifecycleOutcome.Refused>(
            TicketStateMachine.Apply(At(TicketStatus.Closed, redacted: true), new LifecycleAction.Reopen("please")));
        Assert.Equal((409, LifecycleCodes.TicketRedacted), (refused.HttpStatus, refused.Code));
    }

    [Theory]
    [InlineData(TicketStatus.Open)]
    [InlineData(TicketStatus.Resolved)]
    [InlineData(TicketStatus.Waiting)]
    public void Reopen_is_only_out_of_closed(TicketStatus from)
    {
        var refused = Assert.IsType<LifecycleOutcome.Refused>(TicketStateMachine.Apply(At(from), new LifecycleAction.Reopen("note")));
        Assert.Equal((LifecycleCodes.TicketNotClosed, from), (refused.Code, refused.CurrentStatus));
    }

    [Fact]
    public void One_reopen_request_is_pending_at_a_time()
    {
        var first = Assert.IsType<LifecycleOutcome.Applied>(
            TicketStateMachine.Apply(At(TicketStatus.Closed), new LifecycleAction.RequestReopen(" it broke again ")));
        Assert.True(first.State.ReopenRequestPending);
        Assert.Equal(TicketStatus.Closed, first.State.Status); // a request is not a reopen
        var evt = Assert.Single(first.Events);
        Assert.Equal((TicketEventKind.ReopenRequested, "it broke again"), (evt.Kind, evt.Note));

        var second = Assert.IsType<LifecycleOutcome.Refused>(TicketStateMachine.Apply(first.State, new LifecycleAction.RequestReopen(null)));
        Assert.Equal((409, LifecycleCodes.ReopenAlreadyRequested), (second.HttpStatus, second.Code));
    }

    [Fact]
    public void A_reopen_request_needs_a_closed_ticket()
    {
        var refused = Assert.IsType<LifecycleOutcome.Refused>(TicketStateMachine.Apply(At(TicketStatus.Resolved), new LifecycleAction.RequestReopen(null)));
        Assert.Equal((409, LifecycleCodes.TicketNotClosed, TicketStatus.Resolved), (refused.HttpStatus, refused.Code, refused.CurrentStatus));
    }

    [Fact]
    public void Declining_clears_the_request_and_leaves_the_ticket_closed()
    {
        var applied = Assert.IsType<LifecycleOutcome.Applied>(
            TicketStateMachine.Apply(At(TicketStatus.Closed, reopenPending: true), new LifecycleAction.DeclineReopenRequest("duplicate of #12")));

        Assert.Equal(TicketStatus.Closed, applied.State.Status);
        Assert.False(applied.State.ReopenRequestPending);
        Assert.Equal(TicketEventKind.ReopenDeclined, Assert.Single(applied.Events).Kind);

        // and a request can be made again afterwards
        Assert.IsType<LifecycleOutcome.Applied>(TicketStateMachine.Apply(applied.State, new LifecycleAction.RequestReopen(null)));
    }

    [Fact]
    public void Declining_with_no_request_pending_is_refused()
    {
        var refused = Assert.IsType<LifecycleOutcome.Refused>(
            TicketStateMachine.Apply(At(TicketStatus.Closed), new LifecycleAction.DeclineReopenRequest("no")));
        Assert.Equal((409, LifecycleCodes.NoReopenRequest), (refused.HttpStatus, refused.Code));
    }

    [Fact]
    public void Assigning_an_open_ticket_moves_it_to_in_progress_with_two_events()
    {
        var applied = Assert.IsType<LifecycleOutcome.Applied>(TicketStateMachine.Apply(At(TicketStatus.Open), new LifecycleAction.Assign(Staffer)));

        Assert.Equal((TicketStatus.InProgress, (Guid?)Staffer), (applied.State.Status, applied.State.AssigneeIdentityId));
        Assert.Collection(applied.Events,
            assigned =>
            {
                Assert.Equal(TicketEventKind.Assigned, assigned.Kind);
                Assert.Equal(SupportAudience.Staff, assigned.Audience); // the requester never learns who
            },
            status => Assert.Equal((TicketEventKind.Status, "open", "in_progress"), (status.Kind, status.FromValue, status.ToValue)));
    }

    [Fact]
    public void Reassigning_a_waiting_ticket_moves_only_the_assignee()
    {
        var applied = Assert.IsType<LifecycleOutcome.Applied>(
            TicketStateMachine.Apply(At(TicketStatus.Waiting, Staffer), new LifecycleAction.Assign(Other)));

        Assert.Equal((TicketStatus.Waiting, (Guid?)Other), (applied.State.Status, applied.State.AssigneeIdentityId));
        var evt = Assert.Single(applied.Events);
        Assert.Equal((Staffer.ToString(), Other.ToString()), (evt.FromValue, evt.ToValue));
    }

    [Fact]
    public void Unassigning_an_open_ticket_does_not_start_it()
    {
        var applied = Assert.IsType<LifecycleOutcome.Applied>(TicketStateMachine.Apply(At(TicketStatus.Open, Staffer), new LifecycleAction.Assign(null)));
        Assert.Equal((TicketStatus.Open, (Guid?)null), (applied.State.Status, applied.State.AssigneeIdentityId));
    }

    [Fact]
    public void Assigning_the_person_already_assigned_writes_nothing()
    {
        var applied = Assert.IsType<LifecycleOutcome.Applied>(
            TicketStateMachine.Apply(At(TicketStatus.InProgress, Staffer), new LifecycleAction.Assign(Staffer)));
        Assert.Empty(applied.Events);
    }

    [Fact]
    public void A_closed_ticket_cannot_be_assigned()
    {
        var refused = Assert.IsType<LifecycleOutcome.Refused>(TicketStateMachine.Apply(At(TicketStatus.Closed), new LifecycleAction.Assign(Staffer)));
        Assert.Equal((409, LifecycleCodes.TicketClosed, TicketStatus.Closed), (refused.HttpStatus, refused.Code, refused.CurrentStatus));
    }

    // Staff public replies: today's fn_add_ticket_message p_auto_set_waiting branch.
    [Theory]
    [InlineData(TicketStatus.Open, true, TicketStatus.Waiting)]
    [InlineData(TicketStatus.Open, false, TicketStatus.InProgress)]
    [InlineData(TicketStatus.InProgress, true, TicketStatus.Waiting)]
    [InlineData(TicketStatus.InProgress, false, TicketStatus.InProgress)]
    [InlineData(TicketStatus.Waiting, true, TicketStatus.Waiting)]
    [InlineData(TicketStatus.Waiting, false, TicketStatus.Waiting)]
    [InlineData(TicketStatus.Resolved, true, TicketStatus.Resolved)]
    [InlineData(TicketStatus.Resolved, false, TicketStatus.Resolved)]
    public void A_staff_public_reply_moves_status_by_the_set_waiting_box(TicketStatus from, bool setWaiting, TicketStatus expected)
    {
        var applied = Assert.IsType<LifecycleOutcome.Applied>(TicketStateMachine.Apply(
            At(from), new LifecycleAction.PostMessage(MessageAuthorRole.Staff, MessageVisibility.Public, SetWaiting: setWaiting)));

        Assert.Equal(expected, applied.State.Status);
        Assert.Equal(from == expected ? 0 : 1, applied.Events.Count);
    }

    [Theory]
    [InlineData(TicketStatus.Waiting, true, TicketStatus.InProgress)]
    [InlineData(TicketStatus.Waiting, false, TicketStatus.Open)]
    [InlineData(TicketStatus.Resolved, true, TicketStatus.InProgress)]
    [InlineData(TicketStatus.Resolved, false, TicketStatus.Open)]
    [InlineData(TicketStatus.Open, false, TicketStatus.Open)]
    [InlineData(TicketStatus.InProgress, true, TicketStatus.InProgress)]
    public void A_requester_reply_reopens_a_waiting_or_resolved_ticket_by_assignment(TicketStatus from, bool assigned, TicketStatus expected)
    {
        var applied = Assert.IsType<LifecycleOutcome.Applied>(TicketStateMachine.Apply(
            At(from, assigned ? Staffer : null), new LifecycleAction.PostMessage(MessageAuthorRole.Requester, MessageVisibility.Public)));

        Assert.Equal(expected, applied.State.Status);
    }

    [Fact]
    public void A_discord_participants_reply_moves_the_ticket_as_the_requesters_would()
    {
        var applied = Assert.IsType<LifecycleOutcome.Applied>(TicketStateMachine.Apply(
            At(TicketStatus.Waiting), new LifecycleAction.PostMessage(MessageAuthorRole.Participant, MessageVisibility.Public)));
        Assert.Equal(TicketStatus.Open, applied.State.Status);
    }

    [Theory]
    [InlineData(TicketStatus.Open)]
    [InlineData(TicketStatus.Waiting)]
    [InlineData(TicketStatus.Closed)]
    public void An_internal_note_never_moves_status_even_on_a_closed_ticket(TicketStatus from)
    {
        var applied = Assert.IsType<LifecycleOutcome.Applied>(TicketStateMachine.Apply(
            At(from), new LifecycleAction.PostMessage(MessageAuthorRole.Staff, MessageVisibility.Internal, SetWaiting: true)));

        Assert.Equal(from, applied.State.Status);
        Assert.Empty(applied.Events);
    }

    [Theory]
    [InlineData(MessageAuthorRole.Requester)]
    [InlineData(MessageAuthorRole.Participant)]
    public void Only_staff_or_the_system_post_internal_notes(MessageAuthorRole role)
    {
        var refused = Assert.IsType<LifecycleOutcome.Refused>(TicketStateMachine.Apply(
            At(TicketStatus.Open), new LifecycleAction.PostMessage(role, MessageVisibility.Internal)));
        Assert.Equal((422, LifecycleCodes.InternalRequiresStaff), (refused.HttpStatus, refused.Code));
    }

    [Fact]
    public void Assistant_and_system_messages_are_bookkeeping_and_move_nothing()
    {
        var assistant = Assert.IsType<LifecycleOutcome.Applied>(TicketStateMachine.Apply(
            At(TicketStatus.Waiting), new LifecycleAction.PostMessage(MessageAuthorRole.Requester, MessageVisibility.Public, IsAssistant: true)));
        var system = Assert.IsType<LifecycleOutcome.Applied>(TicketStateMachine.Apply(
            At(TicketStatus.Open), new LifecycleAction.PostMessage(MessageAuthorRole.System, MessageVisibility.Public)));

        Assert.Equal(TicketStatus.Waiting, assistant.State.Status);
        Assert.Equal(TicketStatus.Open, system.State.Status);
        Assert.Empty(assistant.Events);
        Assert.Empty(system.Events);
    }

    [Theory]
    [InlineData(MessageAuthorRole.Requester)]
    [InlineData(MessageAuthorRole.Staff)]
    [InlineData(MessageAuthorRole.Participant)]
    public void Public_replies_on_a_closed_ticket_are_refused(MessageAuthorRole role)
    {
        var refused = Assert.IsType<LifecycleOutcome.Refused>(TicketStateMachine.Apply(
            At(TicketStatus.Closed), new LifecycleAction.PostMessage(role, MessageVisibility.Public)));
        Assert.Equal((409, LifecycleCodes.TicketClosed, TicketStatus.Closed), (refused.HttpStatus, refused.Code, refused.CurrentStatus));
    }

    [Fact]
    public void Bulk_judges_each_ticket_on_its_own()
    {
        var results = TicketEdits.ApplyBulk(BulkAction.Resolve,
        [
            (1, At(TicketStatus.Open)),
            (2, At(TicketStatus.Closed)),
            (3, At(TicketStatus.Waiting)),
        ]);

        Assert.Equal([1L, 2L, 3L], results.Select(r => r.Number));
        Assert.Equal(TicketStatus.Resolved, Assert.IsType<LifecycleOutcome.Applied>(results[0].Outcome).State.Status);
        Assert.Equal(TicketStatus.Closed, Assert.IsType<LifecycleOutcome.Refused>(results[1].Outcome).CurrentStatus);
        Assert.Equal(TicketStatus.Resolved, Assert.IsType<LifecycleOutcome.Applied>(results[2].Outcome).State.Status);
    }

    [Fact]
    public void A_priority_change_is_a_staff_event_and_an_unknown_priority_is_refused()
    {
        var change = TicketEdits.PriorityChange("normal", "urgent");
        Assert.NotNull(change);
        Assert.Equal((TicketEventKind.Priority, "normal", "urgent", SupportAudience.Staff), (change.Kind, change.FromValue, change.ToValue, change.Audience));
        Assert.Null(TicketEdits.PriorityChange("high", "high"));

        var refused = Assert.Throws<SupportValidationException>(() => TicketEdits.PriorityChange("normal", "URGENT"));
        Assert.Equal(TicketEdits.InvalidPriority, refused.Code);
    }
}
