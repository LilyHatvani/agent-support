namespace AgentSupport.Core.Requests;

/// <summary>One line of a reporter's timeline: what happened, as they read it.</summary>
public sealed record ReporterTimelineItem(string Kind, string? StatusLabel, string? Note, string? ShippedRef, DateTimeOffset At);

/// <summary>What a reporter's own filing shows them: exactly what they wrote, and their files.</summary>
public sealed record ReporterFilingView(
    Guid Id, long OriginNumber, string Title, string? Summary, RequestBugFields Bug, bool Redacted, DateTimeOffset FiledAt,
    IReadOnlyList<RequestFileRecord> Files);

/// <summary>A request as one of its reporters reads it.</summary>
public sealed record ReporterRequestView(
    long Number,
    string Kind,
    string KindLabel,
    string KindForm,
    string Status,
    string StatusLabel,
    string? ResolutionNote,
    string? ShippedRef,
    long? AskTicketNumber,
    IReadOnlyList<ReporterFilingView> MyFilings,
    IReadOnlyList<ReporterTimelineItem> Timeline,
    DateTimeOffset UpdatedAt);

/// <summary>
/// What a reporter may read of a request, decided in one place. After a merge a request carries several people's
/// filings; a reporter reads only their own: their title, summary, bug fields and files, never the request's working
/// title (staff's, made from someone's filing) or a co-reporter's words. The timeline is the reporter view's events
/// (no actor, no staff note), less the ones about other people's filings and the ones from before their filing arrived
/// on this request. Only the reporter a question went to reads
/// "We need more from you" and the ticket to answer in; a co-reporter reads "Being looked at".
/// </summary>
public static class RequestAudience
{
    public static ReporterRequestView? ForReporter(
        Guid reporterIdentityId,
        SupportRequestRecord request,
        IReadOnlyList<RequestFilingRecord> filings,
        IReadOnlyList<RequestFileRecord> files,
        IReadOnlyList<ReporterEventRecord> events,
        IReadOnlyList<RequestLinkRecord> links)
    {
        ArgumentNullException.ThrowIfNull(request);
        var mine = filings.Where(f => f.ReporterIdentityId == reporterIdentityId && f.RequestId == request.Id).ToArray();
        if (mine.Length == 0) return null;
        var myIds = mine.Select(f => f.Id).ToHashSet();

        var askedMe = links.Where(l => l.TicketRequesterIdentityId == reporterIdentityId).ToArray();
        var askedSomeoneElse = links.Count > 0 && askedMe.Length == 0;
        // The ticket to answer in, while the request still waits on them: once staff move it on, the question is history.
        var openAsk = request.Status != RequestVocabulary.NeedsInfo ? null
            : askedMe.Where(l => l.TicketStatus is not ("closed" or "resolved")).OrderByDescending(l => l.CreatedAt).FirstOrDefault();

        // A reporter reads the request's own history from when a filing of theirs arrived on it (filed here, or merged in):
        // what staff told its reporters before that was said to other people.
        var arrived = mine.Select(f => events.Where(e => e.FilingIds?.Contains(f.Id) == true && e.Kind is "filed" or "merged_in" or "unmerged")
                .Select(e => e.Id).DefaultIfEmpty(long.MaxValue).Max())
            .Min();

        var timeline = new List<ReporterTimelineItem>();
        foreach (var e in events)
        {
            if (e.FilingIds is { } concerns ? !concerns.Any(myIds.Contains) : e.Id < arrived) continue;
            var label = e.ToStatus is { } to ? RequestVocabulary.ReporterLabel(to, request.KindForm, askedSomeoneElse) : null;
            timeline.Add(e.Kind switch
            {
                "filed" => new ReporterTimelineItem("filed", RequestVocabulary.ReporterLabel(RequestVocabulary.New, request.KindForm), null, null, e.CreatedAt),
                "merged_in" => new ReporterTimelineItem("merged", null, e.Note, null, e.CreatedAt),
                "unmerged" => new ReporterTimelineItem("unmerged", null, null, null, e.CreatedAt),
                "shipped" => new ReporterTimelineItem("shipped", label, e.Note, e.ShippedRef, e.CreatedAt),
                _ => new ReporterTimelineItem(e.Kind, label, e.Note, null, e.CreatedAt),
            });
        }

        return new ReporterRequestView(
            request.Number,
            request.Kind,
            request.KindLabel,
            request.KindForm,
            request.Status,
            RequestVocabulary.ReporterLabel(request.Status, request.KindForm, askedSomeoneElse),
            request.ResolutionNote,
            request.ShippedRef,
            openAsk?.TicketNumber,
            mine.Select(f => new ReporterFilingView(f.Id, f.OriginNumber, f.Title, f.Summary, f.Bug, f.RedactedAt is not null, f.FiledAt,
                files.Where(x => x.FilingId == f.Id).ToArray())).ToArray(),
            timeline,
            request.UpdatedAt);
    }
}
