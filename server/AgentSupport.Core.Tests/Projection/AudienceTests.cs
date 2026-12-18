using System.Text.Json;
using AgentSupport.Core.Projection;
using AgentSupport.Core.Tickets;
using Xunit;

namespace AgentSupport.Core.Tests.Projection;

/// <summary>
/// The audience projector against: what the requester sees is checked on the SERIALIZED view,
/// the way a browser receives it, so a field that leaks through any member fails here.
/// </summary>
public sealed class AudienceTests
{
    private static readonly Guid TenantId = Guid.Parse("00000000-0000-0000-0000-0000000000e0");
    private static readonly Guid TicketId = Guid.Parse("00000000-0000-0000-0000-0000000000a1");
    private static readonly Guid Requester = Guid.Parse("aaaaaaaa-0000-0000-0000-000000000001");
    private static readonly Guid Assignee = Guid.Parse("bbbbbbbb-0000-0000-0000-000000000002");
    private static readonly Guid OtherStaff = Guid.Parse("cccccccc-0000-0000-0000-000000000003");
    private static readonly Guid Stranger = Guid.Parse("dddddddd-0000-0000-0000-000000000004");

    private static readonly Guid PublicRequesterMsg = Guid.Parse("10000000-0000-0000-0000-000000000001");
    private static readonly Guid PublicStaffMsg = Guid.Parse("10000000-0000-0000-0000-000000000002");
    private static readonly Guid MaskedStaffMsg = Guid.Parse("10000000-0000-0000-0000-000000000003");
    private static readonly Guid InternalNoteMsg = Guid.Parse("10000000-0000-0000-0000-000000000004");

    private static readonly Guid PublicFile = Guid.Parse("20000000-0000-0000-0000-000000000001");
    private static readonly Guid InternalFile = Guid.Parse("20000000-0000-0000-0000-000000000002");

    private static readonly DateTimeOffset T0 = new(2026, 11, 1, 12, 0, 0, TimeSpan.Zero);
    private static long _eventId;

    private const string AssigneeName = "Ava Assignee";
    private const string InternalText = "INTERNAL-NOTE-TEXT keep this from the requester";
    private const string HoldReason = "LEGAL-HOLD-REASON-X";
    private const string DeclineNote = "STAFF-DECLINE-NOTE";
    private const string StaffRef = "billing_record:SUB-ABCDE-12345";
    private const string RequesterRef = "character:0f8fad5b-d9cb-469f-a165-70867728950e";
    private const ulong ChannelId = 987_654_321_012_345_678;

    private static SupportTicketRecord Ticket(TicketStatus status = TicketStatus.Waiting) => new()
    {
        Id = TicketId,
        TenantId = TenantId,
        Number = 147,
        CategoryId = Guid.Parse("30000000-0000-0000-0000-000000000001"),
        CategoryName = "Account",
        RequesterIdentityId = Requester,
        AssigneeIdentityId = Assignee,
        Status = status,
        Priority = "urgent",
        Subject = "Can't sign in",
        Origin = "discord",
        CreatedVia = "web",
        DiscordTainted = true,
        LegalHoldUntil = T0.AddYears(1),
        LegalHoldReason = HoldReason,
        CreatedAt = T0,
        UpdatedAt = T0.AddHours(3),
        RequesterUpdatedAt = T0.AddHours(2),
        Binding = new SupportTransportBinding(111_222_333_444_555_666, 222_333_444_555_666_777, ChannelId, T0),
    };

    [Fact]
    public void The_requesters_updated_is_their_own_time_and_staffs_is_the_rows()
    {
        var forRequester = Assert.IsType<ProjectedTicket.ForRequester>(Audience.Project(Transcript(), SupportViewer.Requester(Requester)));
        var forStaff = Assert.IsType<ProjectedTicket.ForStaff>(Audience.Project(Transcript(), SupportViewer.Staff(OtherStaff)));

        Assert.Equal(T0.AddHours(2), forRequester.Ticket.UpdatedAt);
        Assert.Equal(T0.AddHours(3), forStaff.Ticket.UpdatedAt);
    }

    [Fact]
    public void A_ticket_read_without_the_requesters_time_is_never_shown_to_them_with_staffs()
    {
        var blind = Ticket() with { RequesterUpdatedAt = null };

        Assert.Throws<InvalidOperationException>(() => Audience.Project(Transcript() with { Ticket = blind }, SupportViewer.Requester(Requester)));
        Assert.Throws<InvalidOperationException>(() => Audience.RequesterSummary(new SupportTicketSummaryRecord { Ticket = blind }, Requester));
        Assert.IsType<ProjectedTicket.ForStaff>(Audience.Project(Transcript() with { Ticket = blind }, SupportViewer.Staff(OtherStaff)));
    }

    private static SupportMessageRecord Message(Guid id, long seq, Guid? author, MessageAuthorRole role, MessageVisibility visibility, string content, bool masked = false) => new()
    {
        Id = id,
        TicketId = TicketId,
        Seq = seq,
        AuthorIdentityId = author,
        AuthorRole = role,
        Visibility = visibility,
        StaffMasked = masked,
        Content = content,
        Origin = "web",
        CreatedAt = T0.AddMinutes(seq),
    };

    private static SupportEventRecord Event(TicketEventKind kind, SupportAudience audience, Guid? actor, string? from = null, string? to = null, string? note = null, int minute = 0) => new()
    {
        Id = Interlocked.Increment(ref _eventId),
        TicketId = TicketId,
        Kind = kind,
        ActorIdentityId = actor,
        FromValue = from,
        ToValue = to,
        Note = note,
        Audience = audience,
        CreatedAt = T0.AddMinutes(minute),
    };

    private static SupportTicketTranscript Transcript(TicketStatus status = TicketStatus.Waiting) => new()
    {
        Ticket = Ticket(status),
        Messages =
        [
            Message(PublicRequesterMsg, 1, Requester, MessageAuthorRole.Requester, MessageVisibility.Public, "It says my password is wrong."),
            Message(PublicStaffMsg, 2, OtherStaff, MessageAuthorRole.Staff, MessageVisibility.Public, "Which browser?"),
            Message(MaskedStaffMsg, 3, Assignee, MessageAuthorRole.Staff, MessageVisibility.Public, "We reset it for you.", masked: true),
            Message(InternalNoteMsg, 4, Assignee, MessageAuthorRole.Staff, MessageVisibility.Internal, InternalText),
        ],
        Attachments =
        [
            new SupportAttachmentRecord { Id = PublicFile, TicketId = TicketId, MessageId = PublicRequesterMsg, FileName = "screenshot.png", SizeBytes = 1200, ContentType = "image/png", CreatedAt = T0 },
            new SupportAttachmentRecord { Id = InternalFile, TicketId = TicketId, MessageId = InternalNoteMsg, FileName = "secret-dossier.png", SizeBytes = 900, ContentType = "image/png", CreatedAt = T0 },
        ],
        Events =
        [
            Event(TicketEventKind.Created, SupportAudience.Requester, Requester, minute: 0),
            Event(TicketEventKind.Assigned, SupportAudience.Staff, OtherStaff, null, Assignee.ToString(), minute: 1),
            Event(TicketEventKind.Status, SupportAudience.Requester, Assignee, "open", "in_progress", minute: 1),
            Event(TicketEventKind.Priority, SupportAudience.Staff, Assignee, "normal", "urgent", minute: 2),
            Event(TicketEventKind.LegalHold, SupportAudience.Staff, OtherStaff, note: HoldReason, minute: 3),
            Event(TicketEventKind.ReopenRequested, SupportAudience.Requester, Requester, note: "still broken", minute: 4),
            Event(TicketEventKind.ReopenDeclined, SupportAudience.Requester, Assignee, note: DeclineNote, minute: 5),
        ],
        Refs =
        [
            new SupportTicketRefRecord { Ref = RequesterRef, AddedByIdentityId = Requester },
            new SupportTicketRefRecord { Ref = StaffRef, AddedByIdentityId = OtherStaff },
        ],
        Names = new Dictionary<Guid, SupportIdentityName>
        {
            [Requester] = new("Rae Requester", "https://cdn.example/rae.png"),
            [Assignee] = new(AssigneeName, "https://cdn.example/ava.png"),
            [OtherStaff] = new("Sam Staff", "https://cdn.example/sam.png"),
        },
    };

    private static ProjectedTicket.ForRequester AsRequester(SupportTicketTranscript transcript) =>
        Assert.IsType<ProjectedTicket.ForRequester>(Audience.Project(transcript, SupportViewer.Requester(Requester)));

    private static string Json(object value) => JsonSerializer.Serialize(value, value.GetType(), new JsonSerializerOptions(JsonSerializerDefaults.Web));

    [Fact]
    public void The_requester_view_carries_no_internal_note_assignee_priority_hold_binding_or_staff_ref()
    {
        var projected = AsRequester(Transcript());
        var wire = Json(projected.Ticket) + Json(projected.Messages);

        foreach (var hidden in new[]
                 {
                     InternalText, "secret-dossier.png", InternalFile.ToString(), AssigneeName, "ava.png", Assignee.ToString(),
                     OtherStaff.ToString(), "urgent", HoldReason, ChannelId.ToString(), "111222333444555666", StaffRef, DeclineNote,
                     "\"internal\"", "\"assigned\"", "\"priority\"", "\"legal_hold\"",
                 })
        {
            Assert.DoesNotContain(hidden, wire, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void The_requester_sees_public_messages_only_with_masked_staff_signed_as_the_team()
    {
        var messages = AsRequester(Transcript()).Messages;

        Assert.Equal([1L, 2L, 3L], messages.Select(m => m.Seq));
        var own = messages[0].Author;
        Assert.True(own.IsMine);
        Assert.Equal("Rae Requester", own.DisplayName);

        var unmasked = messages[1].Author;
        Assert.Equal(("staff", "Sam Staff", false), (unmasked.Role, unmasked.DisplayName, unmasked.IsMine));

        var masked = messages[2].Author;
        Assert.Equal((Audience.SupportTeamName, (string?)null), (masked.DisplayName, masked.AvatarUrl));
        Assert.False(masked.IsMine);
    }

    [Fact]
    public void The_requester_gets_files_of_public_messages_only()
    {
        var messages = AsRequester(Transcript()).Messages;

        var files = messages.SelectMany(m => m.Attachments).Select(a => a.Id).ToArray();
        Assert.Equal([PublicFile], files);
        Assert.Equal("screenshot.png", Assert.Single(messages[0].Attachments).FileName);
    }

    [Fact]
    public void The_requester_timeline_is_the_requester_subset_with_no_actor_and_only_their_own_note()
    {
        var timeline = AsRequester(Transcript()).Ticket.Timeline;

        Assert.Equal(["created", "status", "reopen_requested", "reopen_declined"], timeline.Select(e => e.Kind));
        Assert.Equal("still broken", timeline.Single(e => e.Kind == "reopen_requested").Note);
        Assert.Null(timeline.Single(e => e.Kind == "reopen_declined").Note);
        Assert.Equal(("open", "in_progress"), (timeline[1].From, timeline[1].To));
    }

    [Fact]
    public void The_requester_sees_only_references_they_attached()
    {
        Assert.Equal([RequesterRef], AsRequester(Transcript()).Ticket.Refs);
    }

    [Fact]
    public void A_staff_audience_kind_never_reaches_the_requester_even_if_mislabelled()
    {
        // Defense in depth: an `assigned` row stored with the requester audience still isn't a requester kind.
        var transcript = Transcript() with
        {
            Events = [Event(TicketEventKind.Assigned, SupportAudience.Requester, OtherStaff, null, Assignee.ToString())],
        };

        Assert.Empty(AsRequester(transcript).Ticket.Timeline);
    }

    [Fact]
    public void Another_persons_ticket_is_not_visible_to_a_requester()
    {
        Assert.Same(ProjectedTicket.NotVisible.Instance, Audience.Project(Transcript(), SupportViewer.Requester(Stranger)));
    }

    [Fact]
    public void Staff_see_everything_with_real_authors_and_the_masked_flag()
    {
        var staff = Assert.IsType<ProjectedTicket.ForStaff>(Audience.Project(Transcript(), SupportViewer.Staff(OtherStaff)));

        Assert.Equal(4, staff.Messages.Count);
        var masked = staff.Messages.Single(m => m.Seq == 3);
        Assert.True(masked.StaffMasked);
        Assert.Equal((Assignee, AssigneeName), (masked.Author!.IdentityId, masked.Author.DisplayName));
        Assert.Equal("internal", staff.Messages.Single(m => m.Seq == 4).Visibility);
        Assert.Equal([InternalFile], staff.Messages.Single(m => m.Seq == 4).Attachments.Select(a => a.Id));

        var ticket = staff.Ticket;
        Assert.Equal(("urgent", AssigneeName), (ticket.Priority, ticket.Assignee!.DisplayName));
        Assert.Equal(HoldReason, ticket.LegalHold!.Reason);
        Assert.Equal(ChannelId, ticket.Binding!.ChannelId);
        Assert.Equal((3, 1, 2), (ticket.PublicMessageCount, ticket.InternalNoteCount, ticket.AttachmentCount));
        Assert.Equal([RequesterRef, StaffRef], ticket.Refs.Select(r => r.Ref));
        Assert.Equal(7, ticket.Timeline.Count);
        Assert.Equal(DeclineNote, ticket.Timeline.Single(e => e.Kind == "reopen_declined").Note);
        Assert.Equal("Sam Staff", ticket.Timeline.Single(e => e.Kind == "assigned").Actor!.DisplayName);
    }

    [Fact]
    public void A_file_is_downloadable_by_the_audience_of_its_message()
    {
        var transcript = Transcript();
        var ticket = transcript.Ticket;
        SupportMessageRecord Msg(Guid id) => transcript.Messages.Single(m => m.Id == id);
        SupportAttachmentRecord File(Guid id) => transcript.Attachments.Single(a => a.Id == id);

        Assert.True(Audience.MayDownload(ticket, Msg(PublicRequesterMsg), File(PublicFile), SupportViewer.Requester(Requester)));
        Assert.False(Audience.MayDownload(ticket, Msg(InternalNoteMsg), File(InternalFile), SupportViewer.Requester(Requester)));
        Assert.False(Audience.MayDownload(ticket, Msg(PublicRequesterMsg), File(PublicFile), SupportViewer.Requester(Stranger)));
        Assert.True(Audience.MayDownload(ticket, Msg(InternalNoteMsg), File(InternalFile), SupportViewer.Staff(OtherStaff)));

        // A public message presented with an internal note's file (ids that don't belong together) is refused.
        Assert.False(Audience.MayDownload(ticket, Msg(PublicRequesterMsg), File(InternalFile), SupportViewer.Requester(Requester)));
    }

    [Fact]
    public void The_relay_payload_is_the_requester_projection_and_internal_notes_are_never_relayed()
    {
        var transcript = Transcript();
        var ticket = transcript.Ticket;

        Assert.Null(Audience.RelayPayload(ticket, transcript.Messages.Single(m => m.Id == InternalNoteMsg), transcript.Attachments, transcript.Names));

        var masked = Audience.RelayPayload(ticket, transcript.Messages.Single(m => m.Id == MaskedStaffMsg), transcript.Attachments, transcript.Names);
        Assert.NotNull(masked);
        Assert.Equal(Audience.SupportTeamName, masked.AuthorName);
        Assert.DoesNotContain(AssigneeName, Json(masked), StringComparison.Ordinal);

        var withFile = Audience.RelayPayload(ticket, transcript.Messages.Single(m => m.Id == PublicRequesterMsg), transcript.Attachments, transcript.Names);
        Assert.Equal([PublicFile], withFile!.AttachmentIds);
        Assert.Equal(147, withFile.TicketNumber);
    }

    [Fact]
    public void A_requester_event_is_raised_for_public_messages_only()
    {
        var transcript = Transcript();

        Assert.Null(Audience.RequesterMessageEvent(transcript.Ticket, transcript.Messages.Single(m => m.Id == InternalNoteMsg)));
        var evt = Audience.RequesterMessageEvent(transcript.Ticket, transcript.Messages.Single(m => m.Id == PublicStaffMsg));
        Assert.Equal(("ticket_message", 147L), (evt!.Kind, evt.Number));
        Assert.Equal(("ticket_status", "waiting"), (Audience.RequesterStatusEvent(transcript.Ticket).Kind, Audience.RequesterStatusEvent(transcript.Ticket).Status));
    }

    [Theory]
    [InlineData(TicketStatus.Waiting, "staff", true)]
    [InlineData(TicketStatus.Waiting, "requester", false)]
    [InlineData(TicketStatus.Closed, "staff", false)]
    [InlineData(TicketStatus.Open, "none", false)]
    public void Unread_means_a_reply_is_waiting_on_an_open_ticket(TicketStatus status, string lastAuthor, bool expected)
    {
        var row = new SupportTicketSummaryRecord
        {
            Ticket = Ticket(status),
            PublicMessageCount = lastAuthor == "none" ? 0 : 2,
            InternalNoteCount = 5,
            LastPublicMessageAt = lastAuthor == "none" ? null : T0,
            LastPublicMessageAuthorIdentityId = lastAuthor switch { "staff" => OtherStaff, "requester" => Requester, _ => null },
        };

        var summary = Audience.RequesterSummary(row, Requester);

        Assert.NotNull(summary);
        Assert.Equal(expected, summary.HasUnreadReply);
        Assert.DoesNotContain("internalNote", Json(summary), StringComparison.OrdinalIgnoreCase);
        Assert.Null(Audience.RequesterSummary(row, Stranger));
    }
}
