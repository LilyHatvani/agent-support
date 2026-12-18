using AgentSupport.Core.Tickets;

namespace AgentSupport.Core.Projection;

/// <summary>Who is reading: the audience the route serves and the reader's own identity.</summary>
public sealed record SupportViewer(SupportAudience Audience, Guid IdentityId)
{
    public static SupportViewer Requester(Guid identityId) => new(SupportAudience.Requester, identityId);
    public static SupportViewer Staff(Guid identityId) => new(SupportAudience.Staff, identityId);
}

/// <summary>One ticket projected for one reader.</summary>
public abstract record ProjectedTicket
{
    private ProjectedTicket() { }

    public sealed record ForRequester(RequesterTicketView Ticket, IReadOnlyList<RequesterMessageView> Messages) : ProjectedTicket;

    public sealed record ForStaff(StaffTicketView Ticket, IReadOnlyList<StaffMessageView> Messages) : ProjectedTicket;

    /// <summary>Not this reader's to see: answered exactly like a missing ticket (404).</summary>
    public sealed record NotVisible : ProjectedTicket
    {
        public static NotVisible Instance { get; } = new();
    }
}

/// <summary>
/// The audience projector, the one place that decides what a reader sees of a ticket. Every reader goes through
/// it: browser views, outbox payloads (Discord relay, user events) and intake answers.
/// <code>
///                                     requester staff
/// Tickets listed own only the whole tenant
/// Messages visibility='public' only all
/// Staff author, masked "Support Team", no id, no avatar real name + "posted as Support Team"
/// Staff author, unmasked display name real name
/// Assignee, priority, internal never shown
///   counts, staff-added refs, legal
///   hold, transport binding ids
/// "Updated", and the list's order: the last thing they can see; staff: the last change of any kind
/// Attachments only on public messages all
/// Events created, status, reopened, all, with actors
///                                     reopen_requested, reopen_declined,
///                                     redacted; no actor names
/// </code>
/// Phase 1 projects <c>identity_mode = identified</c> only (the one mode it writes); the hidden modes are later work.
/// Staff notes on reopen and decline events are not shown to the requester: the note is for the team's record, and a
/// reply is how staff tell the requester why ('s reading, recorded). The requester's own reopen-request note is
/// theirs and is shown.
/// </summary>
public static class Audience
{
    /// <summary>What a masked staff reply is signed as, to the requester and in Discord.</summary>
    public const string SupportTeamName = "Support Team";

    private static readonly HashSet<TicketEventKind> RequesterEventKinds =
    [
        TicketEventKind.Created,
        TicketEventKind.Status,
        TicketEventKind.Reopened,
        TicketEventKind.ReopenRequested,
        TicketEventKind.ReopenDeclined,
        TicketEventKind.Redacted,
    ];

    /// <summary>Whether <paramref name="viewer"/> may see this ticket at all (requester: their own; staff: any in the tenant).</summary>
    public static bool CanSee(SupportTicketRecord ticket, SupportViewer viewer)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        ArgumentNullException.ThrowIfNull(viewer);
        return viewer.Audience == SupportAudience.Staff || ticket.RequesterIdentityId == viewer.IdentityId;
    }

    /// <summary>The plan's <c>Audience.Project(ticket, message[], audience)</c>.</summary>
    public static ProjectedTicket Project(SupportTicketTranscript transcript, SupportViewer viewer)
    {
        ArgumentNullException.ThrowIfNull(transcript);
        ArgumentNullException.ThrowIfNull(viewer);
        if (!CanSee(transcript.Ticket, viewer)) return ProjectedTicket.NotVisible.Instance;

        return viewer.Audience == SupportAudience.Staff
            ? new ProjectedTicket.ForStaff(StaffTicket(transcript), StaffMessages(transcript))
            : new ProjectedTicket.ForRequester(RequesterTicket(transcript), RequesterMessages(transcript, viewer.IdentityId));
    }

    /// <summary>
    /// Whether <paramref name="viewer"/> may download <paramref name="attachment"/>: the file is loaded with its
    /// message and judged by the message's visibility. False for a requester on an internal note's file, on someone
    /// else's ticket, or on rows that don't belong together; the route answers all of them with the same 404.
    /// </summary>
    public static bool MayDownload(
        SupportTicketRecord ticket, SupportMessageRecord message, SupportAttachmentRecord attachment, SupportViewer viewer)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(attachment);
        ArgumentNullException.ThrowIfNull(viewer);

        if (attachment.MessageId != message.Id || attachment.TicketId != ticket.Id || message.TicketId != ticket.Id)
            return false;
        if (!CanSee(ticket, viewer)) return false;
        return viewer.Audience == SupportAudience.Staff || message.Visibility == MessageVisibility.Public;
    }

    /// <summary>
    /// The Discord relay's payload for one message: the requester projection. Null for an internal message, which is
    /// never enqueued (<c>fn_support_enqueue_delivery</c> refuses one too).
    /// </summary>
    public static RelayMessagePayload? RelayPayload(
        SupportTicketRecord ticket,
        SupportMessageRecord message,
        IReadOnlyList<SupportAttachmentRecord> attachments,
        IReadOnlyDictionary<Guid, SupportIdentityName> names)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(attachments);
        ArgumentNullException.ThrowIfNull(names);
        if (message.Visibility != MessageVisibility.Public || message.TicketId != ticket.Id) return null;

        return new RelayMessagePayload
        {
            TicketNumber = ticket.Number,
            MessageSeq = message.Seq,
            AuthorRole = message.AuthorRole.ToWire(),
            AuthorName = RequesterFacingName(message, names),
            IsAssistant = message.IsAssistant,
            Content = message.Content,
            AttachmentIds = attachments.Where(a => a.MessageId == message.Id && a.TicketId == ticket.Id).Select(a => a.Id).ToArray(),
        };
    }

    /// <summary>
    /// A ticket's TXT transcript (D-28): its public thread as the requester sees it, oldest first, with every file named.
    /// Internal notes and their files are never in it, whoever asks: a staff copy is the same text, so the log channel, the
    /// portal and the console all hand out one projection. A masked staff reply reads "Support Team"; an agent's reply
    /// carries the AI label. <paramref name="messages"/> and <paramref name="attachments"/> may hold anything of the
    /// ticket; only the public ones are written.
    /// </summary>
    public static string TranscriptText(
        SupportTicketRecord ticket,
        IReadOnlyList<SupportMessageRecord> messages,
        IReadOnlyList<SupportAttachmentRecord> attachments,
        IReadOnlyDictionary<Guid, SupportIdentityName> names,
        string? communityName = null)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        ArgumentNullException.ThrowIfNull(messages);
        ArgumentNullException.ThrowIfNull(attachments);
        ArgumentNullException.ThrowIfNull(names);
        var text = new System.Text.StringBuilder();
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        text.Append(inv, $"Ticket #{ticket.Number}: {OneLine(ticket.Subject)}\n");
        if (!string.IsNullOrWhiteSpace(communityName)) text.Append(inv, $"Community: {OneLine(communityName)}\n");
        if (ticket.CategoryName is { } category) text.Append(inv, $"Category: {OneLine(category)}\n");
        text.Append(inv, $"Status: {ticket.Status.ToWire()}\n");
        text.Append(inv, $"Opened: {Stamp(ticket.CreatedAt)}\n");
        if (ticket.ClosedAt is { } closed) text.Append(inv, $"Closed: {Stamp(closed)}\n");
        text.Append("Internal notes are not part of this transcript.\n");
        foreach (var m in messages.Where(m => m.TicketId == ticket.Id && m.Visibility == MessageVisibility.Public).OrderBy(m => m.Seq))
        {
            var who = m.AuthorRole switch
            {
                MessageAuthorRole.System => "System",
                _ => RequesterFacingName(m, names) ?? (m.AuthorRole == MessageAuthorRole.Staff ? "Staff" : "Member"),
            };
            var role = m.AuthorRole switch
            {
                MessageAuthorRole.Staff => " (staff)",
                MessageAuthorRole.Requester => " (requester)",
                _ => "",
            };
            var label = m.IsAssistant ? " [AI]" : "";
            text.Append(inv, $"\n[{Stamp(m.CreatedAt)}] {OneLine(who)}{role}{label}");
            if (m.Origin == "discord") text.Append(" via Discord");
            text.Append('\n');
            text.Append(m.RedactedAt is null ? m.Content.Replace("\r\n", "\n", StringComparison.Ordinal) : "[removed]");
            text.Append('\n');
            foreach (var a in attachments.Where(a => a.MessageId == m.Id && a.TicketId == ticket.Id).OrderBy(a => a.CreatedAt))
                text.Append(inv, $"  Attached: {OneLine(a.FileName)} ({a.SizeBytes} bytes)\n");
        }
        return text.ToString();

        static string Stamp(DateTimeOffset at) => at.ToUniversalTime().ToString("yyyy-MM-dd HH:mm 'UTC'", System.Globalization.CultureInfo.InvariantCulture);
        static string OneLine(string value) => value.ReplaceLineEndings(" ");
    }

    /// <summary>The requester's event for a new message: none for an internal note.</summary>
    public static RequesterEventPayload? RequesterMessageEvent(SupportTicketRecord ticket, SupportMessageRecord message)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        ArgumentNullException.ThrowIfNull(message);
        if (message.Visibility != MessageVisibility.Public || message.TicketId != ticket.Id) return null;
        return new RequesterEventPayload { Kind = "ticket_message", Number = ticket.Number };
    }

    /// <summary>The requester's event for a status change.</summary>
    public static RequesterEventPayload RequesterStatusEvent(SupportTicketRecord ticket)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        return new RequesterEventPayload { Kind = "ticket_status", Number = ticket.Number, Status = ticket.Status.ToWire() };
    }

    /// <summary>One row of My tickets; null when the row isn't the viewer's (a store that answered loosely).</summary>
    public static RequesterTicketSummaryView? RequesterSummary(SupportTicketSummaryRecord row, Guid viewerIdentityId)
    {
        ArgumentNullException.ThrowIfNull(row);
        var ticket = row.Ticket;
        if (ticket.RequesterIdentityId != viewerIdentityId) return null;

        return new RequesterTicketSummaryView
        {
            Number = ticket.Number,
            Subject = ticket.Subject,
            Status = ticket.Status.ToWire(),
            Category = Category(ticket),
            CreatedAt = ticket.CreatedAt,
            UpdatedAt = ticket.RequireRequesterUpdatedAt(),
            LastMessageAt = row.LastPublicMessageAt,
            HasUnreadReply = HasUnreadReply(ticket, row.LastPublicMessageAt is not null, row.LastPublicMessageAuthorIdentityId),
            ReopenRequestPending = ticket.ReopenRequestPending,
        };
    }

    /// <summary>One inbox row.</summary>
    public static StaffTicketSummaryView StaffSummary(SupportTicketSummaryRecord row, IReadOnlyDictionary<Guid, SupportIdentityName> names)
    {
        ArgumentNullException.ThrowIfNull(row);
        ArgumentNullException.ThrowIfNull(names);
        var ticket = row.Ticket;
        return new StaffTicketSummaryView
        {
            Number = ticket.Number,
            Subject = ticket.Subject,
            Status = ticket.Status.ToWire(),
            Priority = ticket.Priority,
            Category = Category(ticket),
            Origin = ticket.Origin,
            Requester = Identity(ticket.RequesterIdentityId, names),
            Assignee = ticket.AssigneeIdentityId is { } assignee ? Identity(assignee, names) : null,
            CreatedAt = ticket.CreatedAt,
            UpdatedAt = ticket.UpdatedAt,
            LastMessageAt = row.LastPublicMessageAt,
            ReopenRequestPending = ticket.ReopenRequestPending,
            PublicMessageCount = row.PublicMessageCount,
            InternalNoteCount = row.InternalNoteCount,
            AttachmentCount = row.AttachmentCount,
        };
    }

    /// <summary>
    /// The derived unread indicator (today's <c>fn_has_unread_ticket_activity</c>): a non-closed ticket whose
    /// latest public message is not the requester's.
    /// </summary>
    public static bool HasUnreadReply(SupportTicketRecord ticket, bool hasPublicMessage, Guid? lastPublicAuthorIdentityId)
    {
        ArgumentNullException.ThrowIfNull(ticket);
        return ticket.Status != TicketStatus.Closed
               && hasPublicMessage
               && lastPublicAuthorIdentityId != ticket.RequesterIdentityId;
    }

    private static RequesterTicketView RequesterTicket(SupportTicketTranscript transcript)
    {
        var ticket = transcript.Ticket;
        return new RequesterTicketView
        {
            Number = ticket.Number,
            Subject = ticket.Subject,
            Status = ticket.Status.ToWire(),
            Category = Category(ticket),
            Origin = ticket.Origin,
            CreatedVia = ticket.CreatedVia,
            CreatedAt = ticket.CreatedAt,
            UpdatedAt = ticket.RequireRequesterUpdatedAt(),
            ClosedAt = ticket.ClosedAt,
            RedactedAt = ticket.RedactedAt,
            ReopenRequestPending = ticket.ReopenRequestPending,
            Refs = transcript.Refs
                .Where(r => r.AddedByIdentityId == ticket.RequesterIdentityId)
                .Select(r => r.Ref)
                .ToArray(),
            Timeline = transcript.Events
                .Where(e => e.TicketId == ticket.Id && e.Audience == SupportAudience.Requester && RequesterEventKinds.Contains(e.Kind))
                .OrderBy(e => e.CreatedAt)
                .Select(e => new RequesterEventView(
                    e.Kind.ToWire(),
                    e.FromValue,
                    e.ToValue,
                    // The requester's own words only (see the class remarks).
                    e.Kind == TicketEventKind.ReopenRequested ? e.Note : null,
                    e.CreatedAt) { Id = e.Id })
                .ToArray(),
        };
    }

    private static IReadOnlyList<RequesterMessageView> RequesterMessages(SupportTicketTranscript transcript, Guid viewer)
    {
        var ticket = transcript.Ticket;
        return transcript.Messages
            .Where(m => m.TicketId == ticket.Id && m.Visibility == MessageVisibility.Public)
            .OrderBy(m => m.Seq)
            .Select(m => new RequesterMessageView
            {
                Id = m.Id,
                Seq = m.Seq,
                Author = RequesterAuthor(m, transcript.Names, viewer),
                IsAssistant = m.IsAssistant,
                Content = m.Content,
                Origin = m.Origin,
                CreatedAt = m.CreatedAt,
                Attachments = AttachmentsOf(m, transcript),
            })
            .ToArray();
    }

    private static StaffTicketView StaffTicket(SupportTicketTranscript transcript)
    {
        var ticket = transcript.Ticket;
        var names = transcript.Names;
        var messages = transcript.Messages.Where(m => m.TicketId == ticket.Id).ToArray();
        return new StaffTicketView
        {
            Number = ticket.Number,
            Subject = ticket.Subject,
            Status = ticket.Status.ToWire(),
            Priority = ticket.Priority,
            Category = Category(ticket),
            Origin = ticket.Origin,
            CreatedVia = ticket.CreatedVia,
            Migrated = ticket.Migrated,
            DiscordTainted = ticket.DiscordTainted,
            Requester = Identity(ticket.RequesterIdentityId, names),
            Assignee = ticket.AssigneeIdentityId is { } assignee ? Identity(assignee, names) : null,
            CreatedAt = ticket.CreatedAt,
            UpdatedAt = ticket.UpdatedAt,
            ClosedAt = ticket.ClosedAt,
            ClosedBy = ticket.ClosedByIdentityId is { } closer ? Identity(closer, names) : null,
            RedactedAt = ticket.RedactedAt,
            ReopenRequestPending = ticket.ReopenRequestPending,
            LegalHold = ticket.LegalHoldUntil is { } until ? new LegalHoldView(until, ticket.LegalHoldReason) : null,
            Binding = ticket.Binding is { } b ? new StaffBindingView(b.ApplicationId, b.GuildId, b.ChannelId, b.BoundAt) : null,
            PublicMessageCount = transcript.Counts?.PublicMessages ?? messages.Count(m => m.Visibility == MessageVisibility.Public),
            InternalNoteCount = transcript.Counts?.InternalNotes ?? messages.Count(m => m.Visibility == MessageVisibility.Internal),
            AttachmentCount = transcript.Counts?.Attachments ?? transcript.Attachments.Count(a => a.TicketId == ticket.Id),
            Refs = transcript.Refs.Select(r => new StaffRefView(r.Ref, r.AddedByIdentityId is { } adder ? Identity(adder, names) : null, r.ValidatedAt)).ToArray(),
            Timeline = transcript.Events
                .Where(e => e.TicketId == ticket.Id)
                .OrderBy(e => e.CreatedAt)
                .Select(e => new StaffEventView
                {
                    Id = e.Id,
                    Kind = e.Kind.ToWire(),
                    Actor = e.ActorIdentityId is { } actor ? Identity(actor, names) : null,
                    ViaCaller = e.ViaCaller,
                    From = e.FromValue,
                    To = e.ToValue,
                    Note = e.Note,
                    Audience = e.Audience.ToWire(),
                    At = e.CreatedAt,
                })
                .ToArray(),
        };
    }

    private static IReadOnlyList<StaffMessageView> StaffMessages(SupportTicketTranscript transcript)
    {
        var ticket = transcript.Ticket;
        return transcript.Messages
            .Where(m => m.TicketId == ticket.Id)
            .OrderBy(m => m.Seq)
            .Select(m => new StaffMessageView
            {
                Id = m.Id,
                Seq = m.Seq,
                AuthorRole = m.AuthorRole.ToWire(),
                Author = m.AuthorIdentityId is { } author ? Identity(author, transcript.Names) : null,
                StaffMasked = m.StaffMasked,
                Visibility = m.Visibility.ToWire(),
                IsAssistant = m.IsAssistant,
                Content = m.Content,
                Origin = m.Origin,
                DiscordMessageId = m.DiscordMessageId,
                CreatedAt = m.CreatedAt,
                RedactedAt = m.RedactedAt,
                Attachments = AttachmentsOf(m, transcript),
            })
            .ToArray();
    }

    private static RequesterAuthorView RequesterAuthor(SupportMessageRecord message, IReadOnlyDictionary<Guid, SupportIdentityName> names, Guid viewer)
    {
        var role = message.AuthorRole.ToWire();
        if (message.AuthorRole == MessageAuthorRole.Staff && message.StaffMasked)
            return new RequesterAuthorView(role, SupportTeamName, AvatarUrl: null, IsMine: false);
        if (message.AuthorIdentityId is not { } author)
            return new RequesterAuthorView(role, DisplayName: null, AvatarUrl: null, IsMine: false);

        var name = names.GetValueOrDefault(author);
        return new RequesterAuthorView(role, name?.DisplayName, name?.AvatarUrl, IsMine: author == viewer);
    }

    private static string? RequesterFacingName(SupportMessageRecord message, IReadOnlyDictionary<Guid, SupportIdentityName> names)
    {
        if (message.AuthorRole == MessageAuthorRole.Staff && message.StaffMasked) return SupportTeamName;
        return message.AuthorIdentityId is { } author ? names.GetValueOrDefault(author)?.DisplayName : null;
    }

    private static IReadOnlyList<AttachmentView> AttachmentsOf(SupportMessageRecord message, SupportTicketTranscript transcript) =>
        transcript.Attachments
            .Where(a => a.MessageId == message.Id && a.TicketId == message.TicketId)
            .OrderBy(a => a.CreatedAt)
            .Select(a => new AttachmentView(a.Id, a.FileName, a.SizeBytes, a.ContentType, a.CreatedAt) { Source = a.Source })
            .ToArray();

    private static StaffIdentityView Identity(Guid id, IReadOnlyDictionary<Guid, SupportIdentityName> names)
    {
        var name = names.GetValueOrDefault(id);
        return new StaffIdentityView(id, name?.DisplayName, name?.AvatarUrl, name?.Erased ?? false) { Subject = name?.Subject };
    }

    private static CategoryView? Category(SupportTicketRecord ticket) =>
        ticket.CategoryId is { } id && ticket.CategoryName is { } name ? new CategoryView(id, name, ticket.CategoryEmoji) : null;
}
