using System.Text;
using static AgentSupport.Web.Html;

namespace AgentSupport.Web;

/// <summary>A link in the desk's header.</summary>
public sealed record DeskLink(string Href, string Label);

/// <summary>What frames a desk page: whose desk it is, the header's links and actions, an optional banner, the footer link.</summary>
public sealed record DeskChrome(string Brand, IReadOnlyList<DeskLink> Nav, string FooterHref, string? BannerHtml = null, string? ActionsHtml = null);

/// <summary>One row of a ticket list. <see cref="Meta"/> and <see cref="RightMeta"/> are plain text.</summary>
public sealed record DeskRow(string Href, long Number, string Subject, string Meta, string Status, bool ReopenRequested, string? Priority, string RightMeta);

/// <summary>A file on a message, linked where its reader downloads it.</summary>
public sealed record DeskFile(string Href, string Name, string ContentType, string Size);

/// <summary>One message of a thread: who wrote it as this reader sees them, its kind's class (requester, staff, note), when.</summary>
public sealed record DeskMessage(string Who, string Kind, string When, string Text, IReadOnlyList<DeskFile> Files, string? Label = null);

/// <summary>
/// The desk's pages, as the demo shows its sample and the console shows a community's real tickets: the same markup and
/// stylesheet (site.css), so the demo is the console over a sample, not a second look.
/// </summary>
internal static class Desk
{
    public static readonly IReadOnlyDictionary<string, string> Statuses = new Dictionary<string, string>
    {
        ["open"] = "Open", ["in_progress"] = "In progress", ["waiting"] = "Waiting", ["resolved"] = "Resolved", ["closed"] = "Closed",
    };

    public static readonly string[] Priorities = ["low", "normal", "high", "urgent"];

    public static string Cap(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    public static string StatusBadge(string status, bool reopenRequested) =>
        $"<span class=\"badge status-{H(status)}\">{H(Statuses.GetValueOrDefault(status, status))}</span>"
        + (reopenRequested ? "<span class=\"badge warn\">Reopen requested</span>" : "");

    public static string PriorityBadge(string? priority) =>
        priority is "high" or "urgent" ? $"<span class=\"badge prio-{priority}\">{Cap(priority)}</span>" : "";

    /// <summary>The live region a form's refusal or result is written into.</summary>
    public const string Refusal = "<p class=\"refusal\" data-refusal role=\"status\" aria-live=\"polite\"></p>";

    public static string TicketList(IEnumerable<DeskRow> rows, string empty)
    {
        var sb = new StringBuilder();
        foreach (var t in rows)
        {
            sb.Append($"""
                <li><a class="ticket-row" href="{H(t.Href)}">
                  <span class="num">#{t.Number}</span>
                  <span class="subject">{H(t.Subject)}</span>
                  <span class="meta">{H(t.Meta)}</span>
                  <span class="badges">{StatusBadge(t.Status, t.ReopenRequested)}{PriorityBadge(t.Priority)}</span>
                  <span class="meta right">{H(t.RightMeta)}</span>
                </a></li>
                """);
        }
        return sb.Length == 0 ? $"<p class=\"card meta\">{H(empty)}</p>" : $"<ul class=\"ticket-list\">{sb}</ul>";
    }

    public static string Thread(IEnumerable<DeskMessage> messages)
    {
        var sb = new StringBuilder("<ol class=\"thread\">");
        foreach (var m in messages)
        {
            sb.Append($"<li class=\"msg {H(m.Kind)}\"><div class=\"msg-head\"><strong>{H(m.Who)}</strong>")
                .Append(m.Label is { } label ? $" <span class=\"badge muted\">{H(label)}</span>" : "")
                .Append($"<span class=\"meta\">{H(m.When)}</span></div>")
                .Append($"<p>{H(m.Text)}</p>");
            foreach (var a in m.Files)
            {
                var href = H(a.Href);
                sb.Append("<p class=\"attachment\">");
                if (a.ContentType.StartsWith("image/", StringComparison.Ordinal))
                    sb.Append($"<a href=\"{href}\"><img src=\"{href}\" alt=\"{H(a.Name)}, attached\" width=\"240\"></a><br>");
                sb.Append($"<a href=\"{href}\">{H(a.Name)}</a> <span class=\"meta\">{H(a.Size)}</span></p>");
            }
            sb.Append("</li>");
        }
        return sb.Append("</ol>").ToString();
    }

    public static string Select(string name, string label, IEnumerable<(string Value, string Text)> items, string? selected)
    {
        var sb = new StringBuilder($"<label>{H(label)}<select name=\"{H(name)}\">");
        foreach (var (v, text) in items)
            sb.Append($"<option value=\"{H(v)}\"{(v == selected ? " selected" : "")}>{H(text)}</option>");
        return sb.Append("</select></label>").ToString();
    }

    /// <summary>"3 KB", "1.2 MB".</summary>
    public static string Size(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024} KB",
        _ => $"{bytes / (1024.0 * 1024.0):0.#} MB",
    };

    /// <summary>A whole desk page.</summary>
    public static string Layout(DeskChrome chrome, string title, string main, string description)
    {
        var nav = string.Concat(chrome.Nav.Select(l => $"<a href=\"{H(l.Href)}\">{H(l.Label)}</a>"));
        var body = $"""
            {chrome.BannerHtml}
            <header class="site-header desk">
              <span class="brand">{H(chrome.Brand)} <span class="meta">help desk</span></span>
              <nav class="desk-nav">{nav}</nav>
              {chrome.ActionsHtml}
              {ThemeSwitch}
            </header>
            <main class="desk-main">{main}</main>
            <footer class="site-footer"><p><a href="{H(chrome.FooterHref)}">Runs Agent Support</a></p></footer>
            """;
        return Page(title, description, body, null, "desk-page");
    }
}
