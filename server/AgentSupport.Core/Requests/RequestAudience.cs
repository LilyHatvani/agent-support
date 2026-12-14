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

        // A question is live while its ticket waits on the reporter's answer. "We need more from you" is for a reporter whose
        // question is live, or for everyone when nobody was asked by ticket (the status note is the question); anyone else
        // (asked earlier and answered, or never asked while someone else was) reads the neutral label.
        var liveMine = links.Where(l => l.TicketRequesterIdentityId == reporterIdentityId && l.TicketStatus == "waiting" && !l.Answered).ToArray();
        var notWaitingOnMe = links.Count > 0 && liveMine.Length == 0;
        // The ticket to answer in, while the request still waits on them: once they answered or staff moved it on, it is history.
        var openAsk = request.Status != RequestVocabulary.NeedsInfo ? null : liveMine.OrderByDescending(l => l.CreatedAt).FirstOrDefault();

        // A reporter reads the request's own history from when a filing of theirs arrived on it (filed here, or merged in):
        // what staff told its reporters before that was said to other people.
        var arrivals = mine.Select(f => events.Where(e => e.FilingIds?.Contains(f.Id) == true && e.Kind is "filed" or "merged_in" or "unmerged")
                .OrderBy(e => e.Id).LastOrDefault())
            .ToArray();
        var arrived = arrivals.Select(e => e?.Id ?? long.MaxValue).Min();
        var arrivedAt = arrivals.Select(e => e?.CreatedAt ?? DateTimeOffset.MaxValue).Min();
        // The outcome staff wrote is the request's current word to its reporters, but not one written before they arrived
        // (a declined request a report was merged into later): it was said to other people. Written again, or the status
        // moved, after they arrived, it is theirs too.
        var resolution = request.StatusChangedAt >= arrivedAt || request.ResolutionSetAt >= arrivedAt ? request.ResolutionNote : null;

        var timeline = new List<ReporterTimelineItem>();
        foreach (var e in events)
        {
            if (e.FilingIds is { } concerns ? !concerns.Any(myIds.Contains) : e.Id < arrived) continue;
            var label = e.ToStatus is { } to ? RequestVocabulary.ReporterLabel(to, request.KindForm, notWaitingOnMe) : null;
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
            RequestVocabulary.ReporterLabel(request.Status, request.KindForm, notWaitingOnMe),
            resolution,
            request.ShippedRef,
            openAsk?.TicketNumber,
            mine.Select(f => new ReporterFilingView(f.Id, f.OriginNumber, f.Title, f.Summary, f.Bug, f.RedactedAt is not null, f.FiledAt,
                files.Where(x => x.FilingId == f.Id).ToArray())).ToArray(),
            timeline,
            request.UpdatedAt);
    }
}
