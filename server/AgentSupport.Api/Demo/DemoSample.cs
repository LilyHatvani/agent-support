using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AgentSupport.Demo;

public enum DemoMessageKind { Requester, Staff, SupportTeam, InternalNote }

public sealed record DemoPerson(string Id, string Name, bool Staff);

public sealed record DemoCategory(string Slug, string Name, bool Active);

/// <summary>A file in the sample, served from the image (no bucket needed).</summary>
public sealed record DemoAttachment(string File, string ContentType, string Size);

public sealed record DemoMessage(string AuthorId, DemoMessageKind Kind, string Text, double HoursAgo, IReadOnlyList<DemoAttachment> Attachments);

public sealed record DemoTicket(
    int Number, string Subject, string RequesterId, string CategorySlug, string Status, string Priority,
    string? AssigneeId, string Source, bool ReopenRequested, IReadOnlyList<DemoMessage> Messages)
{
    public double UpdatedHoursAgo => Messages.Min(m => m.HoursAgo);
}

public sealed record DemoCanned(string Title, string Text);

/// <summary>Discord settings as they'd be filled in. The ids are not Discord snowflakes, so no bot could ever match them.</summary>
public sealed record DemoDiscord(string ServerName, string PanelChannel, string PanelChannelId, string SupportRole, string SupportRoleId);

/// <summary>
/// The sample community the demo shows (docs/specs/demo.md, "The sample"): fixed, made by the service from code, never
/// by a migration, and never written to. Its times are relative to now, so it doesn't age. Nothing in it points at a
/// real server, person or address.
/// </summary>
public sealed class DemoSample
{
    /// <summary>Changes whenever the sample does; a session opened on an older sample is signed out with the reason.</summary>
    public const string Version = "2026-11-25.1";

    public const string StaffGuestId = "staff-guest";
    public const string MemberGuestId = "member-guest";

    public string Community { get; } = "The Workbench";
    public required IReadOnlyList<DemoPerson> People { get; init; }
    public required IReadOnlyList<DemoCategory> Categories { get; init; }
    public required IReadOnlyList<DemoTicket> Tickets { get; init; }
    public required IReadOnlyList<DemoCanned> Canned { get; init; }
    public required DemoDiscord Discord { get; init; }

    public DemoPerson Person(string id) => People.First(p => p.Id == id);
    public DemoCategory Category(string slug) => Categories.First(c => c.Slug == slug);
    public DemoTicket? Ticket(int number) => Tickets.FirstOrDefault(t => t.Number == number);

    /// <summary>A hash of the whole sample, so a test can show that reading every page changed nothing.</summary>
    public static string Fingerprint() =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(Current))));

    private static DemoMessage M(string author, DemoMessageKind kind, double hoursAgo, string text, params DemoAttachment[] files) =>
        new(author, kind, text, hoursAgo, files);

    public static DemoSample Current { get; } = new()
    {
        People =
        [
            new(StaffGuestId, "Sam", true),
            new("rowan", "Rowan", true),
            new(MemberGuestId, "Alex", false),
            new("jun", "Jun", false),
            new("priya", "Priya", false),
        ],
        Categories =
        [
            new("account-help", "Account help", true),
            new("bug-report", "Bug report", true),
            new("server-rules", "Server rules", false),
        ],
        Canned =
        [
            new("Looking into it", "Thanks for the report. We're looking into it and will write back here."),
            new("Need a screenshot", "Could you add a screenshot of what you see? It helps us find it faster."),
        ],
        Discord = new("The Workbench", "#help-desk", "demo-channel-1", "Bench Crew", "demo-role-1"),
        Tickets =
        [
            new(101, "Can't link my account to the server", MemberGuestId, "account-help", "open", "normal", null, "web", false,
            [
                M(MemberGuestId, DemoMessageKind.Requester, 2.5,
                    "I signed in on the website but the server still shows me as unverified. I tried twice."),
            ]),
            new(102, "Event bot posts twice in #showcase", "jun", "bug-report", "in_progress", "high", StaffGuestId, "discord", false,
            [
                M("jun", DemoMessageKind.Requester, 30, "Every showcase post from the event bot appears twice since yesterday."),
                M(StaffGuestId, DemoMessageKind.Staff, 26, "Thanks Jun, I can see it too. Checking the bot's settings now."),
                M(StaffGuestId, DemoMessageKind.InternalNote, 25, "Two copies of the bot are running after the restart. Stopping one tonight.",
                    new DemoAttachment("bot-log.txt", "text/plain", "1 KB")),
            ]),
            new(103, "Gallery upload stalls at 90%", MemberGuestId, "bug-report", "waiting", "normal", "rowan", "web", false,
            [
                M(MemberGuestId, DemoMessageKind.Requester, 50, "Uploading my workbench photos stops at 90% every time. Smaller ones work.",
                    new DemoAttachment("screenshot.png", "image/png", "5 KB")),
                M("rowan", DemoMessageKind.InternalNote, 46, "Upload proxy times out on files over 8 MB. Raising the limit needs the host's settings.",
                    new DemoAttachment("upload-log.txt", "text/plain", "1 KB")),
                M("rowan", DemoMessageKind.SupportTeam, 45,
                    "Thanks for the screenshot. Photos over 8 MB stop at the moment. Could you try one under 8 MB and tell us if it goes through?"),
            ]),
            new(104, "Is selling finished pieces allowed in #market?", "priya", "server-rules", "resolved", "normal", "rowan", "discord", false,
            [
                M("priya", DemoMessageKind.Requester, 120, "Can I post a table I built for sale in #market, or only tools?"),
                M("rowan", DemoMessageKind.Staff, 118, "Finished pieces are fine in #market, one post a week. Have fun!"),
            ]),
            new(105, "Someone is impersonating a moderator", "priya", "account-help", "closed", "urgent", StaffGuestId, "discord", false,
            [
                M("priya", DemoMessageKind.Requester, 300, "An account with a moderator's name and avatar is messaging new members."),
                M(StaffGuestId, DemoMessageKind.Staff, 299, "Thank you. The account is banned and we've warned new members in #welcome."),
            ]),
            new(106, "Nickname change didn't stick", MemberGuestId, "account-help", "resolved", "normal", StaffGuestId, "web", true,
            [
                M(MemberGuestId, DemoMessageKind.Requester, 200, "I changed my nickname but the server shows the old one."),
                M(StaffGuestId, DemoMessageKind.Staff, 190, "Fixed: the server's nickname sync was paused. It should show now."),
                M(MemberGuestId, DemoMessageKind.Requester, 20, "It went back to the old one today. Could you look again?"),
            ]),
        ],
    };
}
