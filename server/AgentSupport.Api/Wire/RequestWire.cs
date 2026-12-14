using AgentSupport.Core.Requests;

namespace AgentSupport.Api.Wire;

// The request wire (docs/ROADMAP.md AS4b), camelCase like the rest of the browser wire. The reporter's shapes are built
// from RequestAudience's view only: no member could carry the request's working title, a co-reporter, a staff note, an
// actor or a reverse.

public sealed record WireRequestKind(string Kind, string Label, string? Description, string Form, bool IsActive, int SortOrder, bool IsDefault);

public sealed record WireBugFields(string? AffectedArea, string? ExpectedResult, string? ActualResult, string? Steps, string? Environment, string? Frequency);

public sealed record WireRequestFile(string Id, string FileName, long SizeBytes, string ContentType);

// ----- the reporter's -----

public sealed record WireMyRequestSummary(
    long Number, string Kind, string KindLabel, string Status, string StatusLabel, string Title, string FiledAt, string UpdatedAt);

public sealed record WireMyFiling(
    string Id, long OriginNumber, string Title, string? Summary, WireBugFields Bug, bool Redacted, string FiledAt, IReadOnlyList<WireRequestFile> Files);

public sealed record WireMyTimelineItem(string Kind, string? StatusLabel, string? Note, string? ShippedRef, string At);

public sealed record WireMyRequest(
    long Number,
    string Kind,
    string KindLabel,
    string Form,
    string Status,
    string StatusLabel,
    string? ResolutionNote,
    string? ShippedRef,
    long? AskTicketNumber,
    IReadOnlyList<WireMyFiling> Filings,
    IReadOnlyList<WireMyTimelineItem> Timeline,
    string UpdatedAt);

// ----- the staff's -----

public sealed record WireStaffRequestSummary(
    long Number, string Kind, string KindLabel, string Title, string Status, string Priority, string? Area, WireStaffMember? Assignee,
    long? DuplicateOf, int Reporters, string CreatedAt, string UpdatedAt);

public sealed record WireRequestReporter(string IdentityId, string DisplayName, bool Erased);

public sealed record WireStaffFiling(
    string Id, long OriginNumber, WireRequestReporter Reporter, string Source, string Title, string? Summary, WireBugFields Bug, bool Redacted,
    string FiledAt, IReadOnlyList<WireRequestFile> Files);

public sealed record WireRequestEvent(
    string Id, string Kind, string? ActorDisplayName, string? FromStatus, string? ToStatus, string? Note, string? StaffNote, string? Ref,
    bool Revertible, string? RevertsEventId, string? RevertedByEventId, string At);

public sealed record WireRequestAsk(long TicketNumber, string TicketStatus, bool Answered, string? ReporterDisplayName, string At);

public sealed record WireStaffRequest(
    long Number,
    string Kind,
    string KindLabel,
    string Form,
    string Title,
    string Status,
    string Priority,
    string? Area,
    WireStaffMember? Assignee,
    long? DuplicateOf,
    string? ResolutionNote,
    string? ShippedRef,
    string CreatedAt,
    string UpdatedAt,
    string StatusChangedAt,
    IReadOnlyList<WireStaffFiling> Filings,
    IReadOnlyList<WireRequestEvent> Events,
    IReadOnlyList<WireRequestAsk> Asks,
    long? NextWaiting);

public sealed record WireRequestCount(string Kind, string Status, int Count);

public sealed record WireRequestCounts(IReadOnlyList<WireRequestCount> Counts, long? NextWaiting);

public static class RequestWire
{
    public static WireRequestKind Kind(RequestKind k) => new(k.Kind, k.Label, k.Description, k.Form, k.IsActive, k.SortOrder, k.IsDefault);

    public static WireBugFields Bug(RequestBugFields b) => new(b.AffectedArea, b.ExpectedResult, b.ActualResult, b.Steps, b.Environment, b.Frequency);

    public static WireRequestFile File(RequestFileRecord f) => new(WireText.Id(f.Id), f.FileName, f.SizeBytes, f.ContentType);

    public static WireMyRequest Mine(ReporterRequestView v) => new(
        v.Number, v.Kind, v.KindLabel, v.KindForm, v.Status, v.StatusLabel, v.ResolutionNote, v.ShippedRef, v.AskTicketNumber,
        v.MyFilings.Select(f => new WireMyFiling(WireText.Id(f.Id), f.OriginNumber, f.Title, f.Summary, Bug(f.Bug), f.Redacted, WireText.At(f.FiledAt),
            f.Files.Select(File).ToArray())).ToArray(),
        v.Timeline.Select(t => new WireMyTimelineItem(t.Kind, t.StatusLabel, t.Note, t.ShippedRef, WireText.At(t.At))).ToArray(),
        WireText.At(v.UpdatedAt));

    public static WireMyRequestSummary Mine(ReporterRequestSummary s) => new(
        s.Number, s.Kind, s.KindLabel, s.Status, RequestVocabulary.ReporterLabel(s.Status, s.KindForm), s.MyTitle, WireText.At(s.FiledAt),
        WireText.At(s.UpdatedAt));

    public static WireStaffRequestSummary Summary(SupportRequestRecord r) => new(
        r.Number, r.Kind, r.KindLabel, r.Title, r.Status, r.Priority, r.Area, Assignee(r), r.DuplicateOfNumber, r.ReporterCount,
        WireText.At(r.CreatedAt), WireText.At(r.UpdatedAt));

    public static WireStaffMember? Assignee(SupportRequestRecord r) =>
        r.AssigneeIdentityId is { } id ? new WireStaffMember(WireText.Id(id), r.AssigneeDisplayName ?? "Someone") : null;

    public static WireStaffRequest Staff(
        SupportRequestRecord r, IReadOnlyList<RequestFilingRecord> filings, IReadOnlyList<RequestFileRecord> files, IReadOnlyList<RequestEventRecord> events,
        IReadOnlyList<RequestLinkRecord> links, long? nextWaiting) => new(
        r.Number, r.Kind, r.KindLabel, r.KindForm, r.Title, r.Status, r.Priority, r.Area, Assignee(r), r.DuplicateOfNumber, r.ResolutionNote,
        r.ShippedRef, WireText.At(r.CreatedAt), WireText.At(r.UpdatedAt), WireText.At(r.StatusChangedAt),
        filings.Select(f => new WireStaffFiling(WireText.Id(f.Id), f.OriginNumber, Reporter(f), f.Source, f.Title, f.Summary, Bug(f.Bug),
            f.RedactedAt is not null, WireText.At(f.FiledAt), files.Where(x => x.FilingId == f.Id).Select(File).ToArray())).ToArray(),
        events.Select(e => new WireRequestEvent(e.Id.ToString(System.Globalization.CultureInfo.InvariantCulture), e.Kind, e.ActorDisplayName,
            e.FromStatus, e.ToStatus, e.Note, e.StaffNote, e.Ref, e.IsRevertible, Number(e.RevertsEventId), Number(e.RevertedByEventId),
            WireText.At(e.CreatedAt))).ToArray(),
        links.Select(l => new WireRequestAsk(l.TicketNumber, l.TicketStatus, l.Answered,
            filings.FirstOrDefault(f => f.Id == l.FilingId) is { } f ? Reporter(f).DisplayName : null, WireText.At(l.CreatedAt))).ToArray(),
        nextWaiting);

    private static WireRequestReporter Reporter(RequestFilingRecord f) =>
        new(WireText.Id(f.ReporterIdentityId), f.ReporterErased ? "Deleted user" : f.ReporterDisplayName ?? "Someone", f.ReporterErased);

    private static string? Number(long? id) => id?.ToString(System.Globalization.CultureInfo.InvariantCulture);
}
