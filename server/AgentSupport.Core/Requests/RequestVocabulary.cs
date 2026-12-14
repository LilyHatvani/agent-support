namespace AgentSupport.Core.Requests;

/// <summary>
/// A request's words (docs/ROADMAP.md AS4b): its statuses, what a reporter reads for each, and the kinds' forms. The
/// schema holds the same lists in its CHECKs (0005_requests.sql); a test holds the two equal.
/// </summary>
public static class RequestVocabulary
{
    public const string New = "new";
    public const string NeedsInfo = "needs_info";
    public const string Accepted = "accepted";
    public const string Planned = "planned";
    public const string InProgress = "in_progress";
    public const string Done = "done";
    public const string Declined = "declined";
    public const string Duplicate = "duplicate";

    /// <summary>Every status, in the order a request usually moves through them.</summary>
    public static readonly IReadOnlyList<string> Statuses = [New, NeedsInfo, Accepted, Planned, InProgress, Done, Declined, Duplicate];

    /// <summary>The statuses staff set by hand: every one but <see cref="Duplicate"/>, which only a merge sets.</summary>
    public static readonly IReadOnlyList<string> StaffStatuses = [New, NeedsInfo, Accepted, Planned, InProgress, Done, Declined];

    /// <summary>The statuses that end a request: the queue's "open" is every other one.</summary>
    public static readonly IReadOnlySet<string> Closed = new HashSet<string>(StringComparer.Ordinal) { Done, Declined, Duplicate };

    public static readonly IReadOnlyList<string> Priorities = ["low", "normal", "high", "urgent"];

    /// <summary>The bug form: the kinds whose filing carries the bug fields.</summary>
    public const string BugForm = "bug";
    public const string PlainForm = "plain";

    /// <summary>Where a filing came from: the console, the community's bot, an agent's tool.</summary>
    public static readonly IReadOnlyList<string> Sources = ["web", "discord", "agent"];

    public static bool IsStatus(string? status) => status is not null && Statuses.Contains(status);

    public static bool IsStaffStatus(string? status) => status is not null && StaffStatuses.Contains(status);

    public static bool IsPriority(string? priority) => priority is not null && Priorities.Contains(priority);

    /// <summary>What staff read for a status.</summary>
    public static string StaffLabel(string status) => status switch
    {
        New => "New",
        NeedsInfo => "Needs info",
        Accepted => "Accepted",
        Planned => "Planned",
        InProgress => "In progress",
        Done => "Done",
        Declined => "Declined",
        Duplicate => "Duplicate",
        _ => status,
    };

    /// <summary>
    /// What a reporter reads for a status. <see cref="Done"/> reads Fixed for a bug form, Shipped otherwise.
    /// <see cref="NeedsInfo"/> reads "We need more from you" for a reporter whose question still waits on them (or for
    /// everyone when nobody was asked by ticket), and the neutral "Being looked at" for anyone else
    /// (<paramref name="askedSomeoneElse"/>: asked earlier and answered, or the question went to another reporter).
    /// </summary>
    public static string ReporterLabel(string status, string form, bool askedSomeoneElse = false) => status switch
    {
        New => "Received",
        NeedsInfo => askedSomeoneElse ? "Being looked at" : "We need more from you",
        Accepted => "Confirmed",
        Planned => "Planned",
        InProgress => "Being worked on",
        Done => form == BugForm ? "Fixed" : "Shipped",
        Declined => "Not planned",
        Duplicate => "Merged into another request",
        _ => status,
    };
}
