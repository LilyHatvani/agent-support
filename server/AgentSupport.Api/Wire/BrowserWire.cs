using System.Globalization;
using AgentSupport.Core.Persistence;
using AgentSupport.Core.Projection;

namespace AgentSupport.Api.Wire;

// The browser wire: the shapes shared/src/api/support.ts reads, written camelCase. Every one is
// built from the projector's output (Support.Core Audience), never from a stored row directly, so what a reader may see
// is still decided in one place; this file only spells it. Snowflakes travel as strings (a browser number loses
// digits). The requester shapes have no member that could carry an assignee, a priority, an internal count, a
// staff-added reference, legal-hold data or a binding id.

public sealed record WireCategoryRef(string Id, string Name);

public sealed record WireCategoryOption(string Id, string Name, string? Description, string? Emoji);

public sealed record WireCategory(
    string Id, string Name, string? Description, string? Emoji, bool IsActive, int SortOrder, string DefaultPriority, bool AcceptsIntake);

public sealed record WireAttachment(string Id, string FileName, long SizeBytes, string ContentType, string Source);

public sealed record WireAuthor(string? IdentityId, string DisplayName, string? AvatarUrl);

public sealed record WireMessage(
    string Id,
    long Seq,
    string AuthorRole,
    WireAuthor? Author,
    bool IsMine,
    string Visibility,
    bool StaffMasked,
    bool IsAssistant,
    string Content,
    string Origin,
    string CreatedAt,
    string? RedactedAt,
    IReadOnlyList<WireAttachment> Attachments,
    string? DiscordDelivery = null,
    string? RetractedAt = null);

public sealed record WireMessagePage(IReadOnlyList<WireMessage> Messages, bool HasMore, long? OldestSeq);

public sealed record WireEvent(string Id, string Kind, string? ActorDisplayName, string? FromValue, string? ToValue, string? Note, string CreatedAt);

/// <summary>The reopen request and its outcome, derived from the latest reopen event.</summary>
public sealed record WireReopenRequest(string State, string RequestedAt, string? Note, string? DecidedAt, string? DeclineNote);

public sealed record WireRequesterTicket(
    long Number,
    string Subject,
    string Status,
    WireCategoryRef? Category,
    string Origin,
    string CreatedVia,
    string CreatedAt,
    string UpdatedAt,
    string? ClosedAt,
    string? RedactedAt,
    WireReopenRequest? ReopenRequest,
    IReadOnlyList<WireEvent> Events,
    IReadOnlyList<string> Refs);

public sealed record WireRequesterTicketSummary(
    long Number, string Subject, string Status, WireCategoryRef? Category, string CreatedAt, string UpdatedAt, bool HasUnread, bool ReopenRequested);

public sealed record WirePage<T>(IReadOnlyList<T> Items, string? NextCursor);

public sealed record WireStaffMember(string IdentityId, string DisplayName);

public sealed record WireRequesterIdentity(string IdentityId, string DisplayName, string? Subject);

public sealed record WireRef(string Ref, bool AddedByStaff);

public sealed record WireTransport(string GuildId, string ChannelId, string? BoundAt, string? UnboundAt, string? UnboundReason);

public sealed record WireLegalHold(string Until, string? Reason);

public sealed record WireCounts(int PublicMessages, int InternalNotes, int Attachments);

public sealed record WireStaffTicket(
    long Number,
    string Subject,
    string Status,
    string Priority,
    WireCategoryRef? Category,
    string Origin,
    string CreatedVia,
    string CreatedAt,
    string UpdatedAt,
    string? ClosedAt,
    string? RedactedAt,
    WireReopenRequest? ReopenRequest,
    IReadOnlyList<WireEvent> Events,
    WireRequesterIdentity Requester,
    WireStaffMember? Assignee,
    IReadOnlyList<WireRef> Refs,
    WireTransport? Transport,
    WireLegalHold? LegalHold,
    WireCounts Counts);

public sealed record WireStaffTicketSummary(
    long Number,
    string Subject,
    string Status,
    string Priority,
    WireCategoryRef? Category,
    WireRequesterIdentity Requester,
    WireStaffMember? Assignee,
    string Origin,
    string CreatedVia,
    string CreatedAt,
    string UpdatedAt,
    bool ReopenRequested);

public sealed record WireBulkItem(long Number, bool Ok, string? Code, string? Status);

public sealed record WireBulkResult(IReadOnlyList<WireBulkItem> Results);

public sealed record WireRequesterStats(int Total, int Open, int Closed);

public sealed record WireRequesterHistory(IReadOnlyList<WireStaffTicketSummary> Tickets, WireRequesterStats Stats);

/// <summary>
///  <c>staff/summary</c>: today's summary columns, the per-status counts the console header shows, and the
/// caller's capabilities (so the console disables, never hides, every write for View-only staff:).
/// </summary>
public sealed record WireStaffSummary(
    int Open,
    int InProgress,
    int Waiting,
    int Resolved,
    int Closed,
    int Unassigned,
    int ReopenRequested,
    int HighPriority,
    int Stale,
    string? OldestUnassignedAt,
    int ResolvedToday,
    IReadOnlyList<string> Capabilities);

public sealed record WireUploadPolicy(string Url, IReadOnlyDictionary<string, string> Fields);

public sealed record WireUploadMint(string UploadId, WireUploadPolicy Post, long CeilingBytes, string ExpiresAt);

public sealed record WireDownload(string Url, string ExpiresAt);

public sealed record WireUnread(bool HasUnread);

/// <summary>Spelling helpers: ISO-8601 UTC instants, decimal snowflakes, D-form ids.</summary>
public static class WireText
{
    public static string At(DateTimeOffset value) => value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);

    public static string? At(DateTimeOffset? value) => value is { } v ? At(v) : null;

    public static string Id(Guid value) => value.ToString("D", CultureInfo.InvariantCulture);

    public static string Snowflake(ulong value) => value.ToString(CultureInfo.InvariantCulture);
}

/// <summary>The projector's views, spelled for the browser.</summary>
public static class BrowserWire
{
    public static WireCategoryRef? Category(CategoryView? category) => category is null ? null : new(WireText.Id(category.Id), category.Name);

    public static WireCategory Category(SupportCategoryRecord c) =>
        new(WireText.Id(c.Id), c.Name, c.Description, c.Emoji, c.IsActive, c.SortOrder, c.DefaultPriority, c.AcceptsIntake);

    public static WireCategoryOption Option(SupportCategoryRecord c) => new(WireText.Id(c.Id), c.Name, c.Description, c.Emoji);

    private static WireAttachment Attachment(AttachmentView a) => new(WireText.Id(a.Id), a.FileName, a.SizeBytes, a.ContentType, a.Source);

    public static WireMessage Message(RequesterMessageView m) => new(
        WireText.Id(m.Id),
        m.Seq,
        m.Author.Role,
        m.Author.Role == "system" && m.Author.DisplayName is null ? null : new WireAuthor(null, m.Author.DisplayName ?? "", m.Author.AvatarUrl),
        m.Author.IsMine,
        "public",
        // A masked reply already reads "Support Team"; the requester learns nothing more from a flag.
        StaffMasked: false,
        m.IsAssistant,
        m.Content,
        m.Origin,
        WireText.At(m.CreatedAt),
        RedactedAt: null,
        m.Attachments.Select(Attachment).ToArray(),
        RetractedAt: WireText.At(m.RetractedAt));

    public static WireMessage Message(StaffMessageView m, Guid viewer, string? discordDelivery) => new(
        WireText.Id(m.Id),
        m.Seq,
        m.AuthorRole,
        m.Author is { } a ? new WireAuthor(WireText.Id(a.IdentityId), a.DisplayName ?? (a.Erased ? "Deleted account" : ""), a.AvatarUrl) : null,
        m.Author?.IdentityId == viewer,
        m.Visibility,
        m.StaffMasked,
        m.IsAssistant,
        m.Content,
        m.Origin,
        WireText.At(m.CreatedAt),
        WireText.At(m.RedactedAt),
        m.Attachments.Select(Attachment).ToArray(),
        discordDelivery,
        WireText.At(m.RetractedAt));

    public static WireRequesterTicket Ticket(RequesterTicketView t) => new(
        t.Number,
        t.Subject,
        t.Status,
        Category(t.Category),
        t.Origin,
        t.CreatedVia,
        WireText.At(t.CreatedAt),
        WireText.At(t.UpdatedAt),
        WireText.At(t.ClosedAt),
        WireText.At(t.RedactedAt),
        Reopen(t.Timeline.Select(e => (e.Kind, e.Note, e.At)).ToArray(), t.ReopenRequestPending, staffNotes: false),
        t.Timeline.Select(e => new WireEvent(e.Id.ToString(CultureInfo.InvariantCulture), e.Kind, null, e.From, e.To, e.Note, WireText.At(e.At))).ToArray(),
        t.Refs);

    public static WireStaffTicket Ticket(StaffTicketView t) => new(
        t.Number,
        t.Subject,
        t.Status,
        t.Priority,
        Category(t.Category),
        t.Origin,
        t.CreatedVia,
        WireText.At(t.CreatedAt),
        WireText.At(t.UpdatedAt),
        WireText.At(t.ClosedAt),
        WireText.At(t.RedactedAt),
        Reopen(t.Timeline.Select(e => (e.Kind, e.Note, e.At)).ToArray(), t.ReopenRequestPending, staffNotes: true),
        t.Timeline.Select(e => new WireEvent(e.Id.ToString(CultureInfo.InvariantCulture), e.Kind, e.Actor?.DisplayName, e.From, e.To, e.Note, WireText.At(e.At))).ToArray(),
        Requester(t.Requester),
        t.Assignee is { } a ? Member(a) : null,
        t.Refs.Select(r => new WireRef(r.Ref, r.AddedBy is { } by && by.IdentityId != t.Requester.IdentityId)).ToArray(),
        t.Binding is { } b ? new WireTransport(WireText.Snowflake(b.GuildId), WireText.Snowflake(b.ChannelId), WireText.At(b.BoundAt), null, null) : null,
        t.LegalHold is { } h ? new WireLegalHold(WireText.At(h.Until), h.Reason) : null,
        new WireCounts(t.PublicMessageCount, t.InternalNoteCount, t.AttachmentCount));

    public static WireRequesterTicketSummary Summary(RequesterTicketSummaryView s) =>
        new(s.Number, s.Subject, s.Status, Category(s.Category), WireText.At(s.CreatedAt), WireText.At(s.UpdatedAt), s.HasUnreadReply, s.ReopenRequestPending);

    public static WireStaffTicketSummary Summary(StaffTicketSummaryView s, string createdVia) => new(
        s.Number, s.Subject, s.Status, s.Priority, Category(s.Category), Requester(s.Requester), s.Assignee is { } a ? Member(a) : null,
        s.Origin, createdVia, WireText.At(s.CreatedAt), WireText.At(s.UpdatedAt), s.ReopenRequestPending);

    public static WireStaffMember Member(StaffIdentityView a) => new(WireText.Id(a.IdentityId), a.DisplayName ?? (a.Erased ? "Deleted account" : "Support staff"));

    public static WireRequesterIdentity Requester(StaffIdentityView r) =>
        new(WireText.Id(r.IdentityId), r.DisplayName ?? (r.Erased ? "Deleted account" : "Unknown account"), r.Subject);

    /// <summary>
    /// The latest of <c>reopen_requested</c> / <c>reopen_declined</c> / <c>reopened</c>: a pending request, a declined one
    /// (the requester sees that it was declined; the staff note on it stays with staff, the projector's rule — staff tell
    /// the requester why in a reply), or none.
    /// </summary>
    private static WireReopenRequest? Reopen(IReadOnlyList<(string Kind, string? Note, DateTimeOffset At)> timeline, bool pending, bool staffNotes)
    {
        var reopenEvents = timeline.Where(e => e.Kind is "reopen_requested" or "reopen_declined" or "reopened").ToArray();
        if (reopenEvents.Length == 0) return null;
        var last = reopenEvents[^1];
        var request = reopenEvents.LastOrDefault(e => e.Kind == "reopen_requested");
        if (last.Kind == "reopen_requested" && pending)
            return new WireReopenRequest("pending", WireText.At(last.At), last.Note, null, null);
        if (last.Kind == "reopen_declined" && request.Kind is not null)
            return new WireReopenRequest("declined", WireText.At(request.At), request.Note, WireText.At(last.At), staffNotes ? last.Note : null);
        return null;
    }
}
