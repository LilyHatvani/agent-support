namespace AgentSupport.Core.Agents;

/// <summary>
/// The agent levels (decision 0001): what a connection may do without a person's click. Propose is the default; Full is
/// given only with the owner's confirmation. The level belongs to the connection and is read fresh on every call.
/// </summary>
public static class AgentLevels
{
    public const string Propose = "propose";
    public const string Reply = "reply";
    public const string Full = "full";

    /// <summary>Not a level: what no level does on its own (a retract): every call becomes an approval request.</summary>
    public const string Person = "person";

    public static readonly string[] All = [Propose, Reply, Full];

    /// <summary>The order of the levels; <see cref="Person"/> is above every one.</summary>
    public static int Rank(string level) => level switch
    {
        Propose => 0,
        Reply => 1,
        Full => 2,
        _ => 3,
    };

    /// <summary>Whether a connection at <paramref name="level"/> does what <paramref name="needs"/> on its own.</summary>
    public static bool Allows(string level, string needs) => Rank(level) >= Rank(needs);

    public static bool IsLevel(string? value) => value is Propose or Reply or Full;

    /// <summary>What a level lets the agent do, in the owner's words: shown at consent, in settings, and to the agent.</summary>
    public static string Means(string level) => level switch
    {
        Propose => "It reads tickets as staff do, searches, drafts replies, writes internal notes and suggests status, category, priority, tags and assignee. A person sends and changes.",
        Reply => "It also sends replies (after the community's send hold, with Stop) and marks a ticket it answered waiting or resolved. Closing, assigning and sorting still wait for a person.",
        Full => "It also closes, reopens, assigns and sorts tickets and triages requests without asking. You can stop a reply during the hold, and undo everything except a reply someone has already read.",
        _ => "",
    };

    /// <summary>The plain-words confirmation choosing Full asks for once.</summary>
    public const string FullConfirmation =
        "This agent will send replies, close and assign tickets without asking you. You can stop a reply during the hold, and undo everything except a reply someone has already read.";

    /// <summary>The label every agent-sent message carries on every surface; no appearance setting removes it.</summary>
    public const string AiLabel = "AI";

    /// <summary>What a retracted message reads as, for every reader.</summary>
    public static string Tombstone(bool isPublic) => isPublic ? "A reply was retracted." : "A note was retracted.";
}
