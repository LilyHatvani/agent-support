using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;
using AgentSupport.Client.Wire;

namespace AgentSupport.Discord;

/// <summary>
/// What the bot writes in Discord: the relayed web reply (with its author, staff and AI labels), the welcome, the panel,
/// log entries. Text the bot didn't write (a name, a reply, a subject) is escaped for Discord's markdown and never pings:
/// every message carries <c>allowed_mentions</c> naming exactly who may be pinged, usually nobody.
/// </summary>
public static class TicketText
{
    public const int MaxContent = 2000;
    public const int Blue = 0x5865F2, Green = 0x3BA55C, Red = 0xED4245, Gold = 0xFAA61A;

    /// <summary>Discord's markdown and mention characters, escaped, so a name or subject shows as written and does nothing.</summary>
    public static string Escape(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        var sb = new StringBuilder(text.Length + 8);
        foreach (var c in text)
        {
            if (c is '\\' or '*' or '_' or '~' or '`' or '|' or '>' or '#' or '-' or '[' or ']' or '(' or ')' or '<' or '@' or ':') sb.Append('\\');
            sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>No mention in the message pings anyone.</summary>
    public static JsonObject NoMentions() => new() { ["parse"] = new JsonArray() };

    /// <summary>Only these users and roles may be pinged.</summary>
    public static JsonObject Mentions(IEnumerable<ulong> users, IEnumerable<ulong> roles) => new()
    {
        ["parse"] = new JsonArray(),
        ["users"] = new JsonArray(users.Distinct().Select(u => (JsonNode)DiscordRest.Id(u)).ToArray()),
        ["roles"] = new JsonArray(roles.Distinct().Select(r => (JsonNode)DiscordRest.Id(r)).ToArray()),
    };

    /// <summary>
    /// A web reply as it appears in the ticket's channel: its author in bold, "Staff" for staff, "AI" for an agent's (which
    /// no setting removes), then the text as written (a reply's own markdown is kept; its mentions ping nobody). Over
    /// Discord's 2000 characters it ends with a pointer to the web ticket.
    /// </summary>
    public static string Relay(RelayChannelMessage m, string? ticketUrl)
    {
        var labels = new List<string>();
        if (m.AuthorRole == "staff") labels.Add("Staff");
        if (m.AuthorRole == "system") labels.Add("System");
        if (m.IsAssistant) labels.Add("AI");
        var who = Escape(m.AuthorName is { Length: > 0 } n ? n : m.AuthorRole == "staff" ? "Support Team" : "Member");
        var head = $"**{who}**" + (labels.Count > 0 ? " · " + string.Join(" · ", labels) : "") + "\n";
        // A mention in a reply pings nobody (allowed_mentions), and is broken so it can't add anyone to a private thread
        // either: "<@id>" shows as text.
        return Fit(head + m.Content.Replace("<@", "<\u200B@", StringComparison.Ordinal), ticketUrl);
    }

    /// <summary>Cut to Discord's limit, ending with where the rest is.</summary>
    public static string Fit(string text, string? ticketUrl)
    {
        if (text.Length <= MaxContent) return text;
        var tail = ticketUrl is null ? "\n… (The rest is on the web ticket.)" : $"\n… (The rest is on the web ticket: {ticketUrl})";
        return text[..(MaxContent - tail.Length)] + tail;
    }

    /// <summary>The welcome a new ticket's channel or thread opens with.</summary>
    public static JsonObject Welcome(long number, string subject, string? content, string? welcome, string? ticketUrl, ulong requester,
        IReadOnlyCollection<ulong> pingRoles)
    {
        var inv = CultureInfo.InvariantCulture;
        var lead = welcome is { Length: > 0 } w ? w : "Thanks for reaching out. Someone from the team will reply here soon.";
        var web = ticketUrl is null
            ? "This ticket is also on the web desk, where every reply from here and there is kept."
            : $"This ticket is also on the web: {ticketUrl}\nEvery reply, here or there, is the same ticket.";
        var ask = Escape(subject) + (content is { Length: > 0 } c && c != subject ? "\n\n" + Escape(c) : "");
        if (ask.Length > 1024) ask = ask[..1000] + "…";
        var components = new JsonArray();
        var row = new JsonArray
        {
            new JsonObject { ["type"] = 2, ["style"] = 4, ["label"] = "Close ticket", ["custom_id"] = $"ticket:close:{number.ToString(inv)}" },
        };
        if (ticketUrl is not null) row.Add(new JsonObject { ["type"] = 2, ["style"] = 5, ["label"] = "Open on the web", ["url"] = ticketUrl });
        components.Add(new JsonObject { ["type"] = 1, ["components"] = row });
        return new JsonObject
        {
            ["content"] = $"<@{DiscordRest.Id(requester)}>" + string.Concat(pingRoles.Select(r => $" <@&{DiscordRest.Id(r)}>")),
            ["allowed_mentions"] = Mentions([requester], pingRoles),
            ["embeds"] = new JsonArray(new JsonObject
            {
                ["title"] = Cut($"Ticket #{number.ToString(inv)}", 256),
                ["description"] = Cut(lead + "\n\n" + web, 4096),
                ["color"] = Blue,
                ["fields"] = new JsonArray(new JsonObject { ["name"] = "What you asked", ["value"] = ask.Length == 0 ? "—" : ask }),
            }),
            ["components"] = components,
        };
    }

    /// <summary>The panel: a button, and a link to the web desk for when the bot isn't answering.</summary>
    public static JsonObject Panel(string? title, string? description, string? buttonLabel, string? portalUrl)
    {
        var text = description is { Length: > 0 } d ? d : "Need help? Press the button to open a private ticket with the team.";
        if (portalUrl is not null) text += $"\n\nIf the button doesn't answer, open a ticket on the web: {portalUrl}";
        var row = new JsonArray
        {
            new JsonObject { ["type"] = 2, ["style"] = 1, ["label"] = Cut(buttonLabel is { Length: > 0 } b ? b : "Open a ticket", 80), ["custom_id"] = "ticket:open" },
        };
        if (portalUrl is not null) row.Add(new JsonObject { ["type"] = 2, ["style"] = 5, ["label"] = "Open on the web", ["url"] = portalUrl });
        return new JsonObject
        {
            ["allowed_mentions"] = NoMentions(),
            ["embeds"] = new JsonArray(new JsonObject
            {
                ["title"] = Cut(title is { Length: > 0 } t ? t : "Support tickets", 256),
                ["description"] = Cut(text, 4096),
                ["color"] = Blue,
            }),
            ["components"] = new JsonArray(new JsonObject { ["type"] = 1, ["components"] = row }),
        };
    }

    /// <summary>A log channel entry.</summary>
    public static JsonObject Log(string title, string description, int color) => new()
    {
        ["allowed_mentions"] = NoMentions(),
        ["embeds"] = new JsonArray(new JsonObject
        {
            ["title"] = Cut(title, 256),
            ["description"] = Cut(description, 4096),
            ["color"] = color,
            ["timestamp"] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
        }),
    };

    /// <summary>A plain message the bot writes (no embeds), pinging nobody.</summary>
    public static JsonObject Plain(string content) => new() { ["content"] = Cut(content, MaxContent), ["allowed_mentions"] = NoMentions() };

    /// <summary>An interaction's answer only its sender sees.</summary>
    public static JsonObject Ephemeral(string content) => new()
    {
        ["type"] = 4,
        ["data"] = new JsonObject { ["content"] = Cut(content, MaxContent), ["flags"] = 64, ["allowed_mentions"] = NoMentions() },
    };

    /// <summary>"Thinking…", only for the sender: the real answer follows by editing it (Discord allows 15 minutes).</summary>
    public static JsonObject Deferred() => new() { ["type"] = 5, ["data"] = new JsonObject { ["flags"] = 64 } };

    /// <summary>A channel name from a ticket: <c>ticket-12-sign-in-trouble</c>, lowercase letters, digits and '-'.</summary>
    public static string ChannelName(long? number, string subject)
    {
        var slug = new StringBuilder();
        foreach (var ch in subject.ToLowerInvariant())
        {
            if (char.IsLetterOrDigit(ch)) slug.Append(ch);
            else if (slug.Length > 0 && slug[^1] != '-') slug.Append('-');
            if (slug.Length >= 60) break;
        }
        var tail = slug.ToString().Trim('-');
        var head = number is { } n ? $"ticket-{n.ToString(CultureInfo.InvariantCulture)}" : "ticket";
        return Cut(head + (tail.Length > 0 ? "-" + tail : ""), 100);
    }

    public static string Cut(string text, int max) => text.Length <= max ? text : text[..(max - 1)] + "…";
}
