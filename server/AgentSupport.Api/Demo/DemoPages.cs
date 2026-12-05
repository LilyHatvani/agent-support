using System.Text;
using AgentSupport.About;
using static AgentSupport.Web.Html;

namespace AgentSupport.Demo;

/// <summary>
/// The demo's pages: the sample community's desk as its staff guest sees it and as its member guest sees it. The
/// console arrives with AS3; until then these server-rendered pages show the sample, and every control on them posts
/// to the server, which refuses it (the guard in <see cref="DemoSession"/>). Each page answers only its own guest:
/// to anyone else, every page and file here is "not found".
/// </summary>
internal static class DemoPages
{
    private static DemoSample S => DemoSample.Current;

    public static void MapDemoPages(this WebApplication app)
    {
        app.MapGet("/demo/inbox", (HttpContext ctx, IConfiguration c) => Staff(ctx, () => Inbox(c)));
        app.MapGet("/demo/inbox/{number:int}", (HttpContext ctx, IConfiguration c, int number) =>
            Staff(ctx, () => S.Ticket(number) is { } t ? StaffTicket(c, t) : null));
        app.MapGet("/demo/settings", (HttpContext ctx, IConfiguration c) => Staff(ctx, () => Settings(c)));

        app.MapGet("/demo/member/tickets", (HttpContext ctx, IConfiguration c) => Member(ctx, () => MyTickets(c)));
        app.MapGet("/demo/member/tickets/{number:int}", (HttpContext ctx, IConfiguration c, int number) =>
            Member(ctx, () => S.Ticket(number) is { RequesterId: DemoSample.MemberGuestId } t ? MemberTicket(c, t) : null));
        app.MapGet("/demo/member/new", (HttpContext ctx, IConfiguration c) => Member(ctx, () => NewTicket(c)));

        app.MapGet("/demo/files/{number:int}/{file}", (HttpContext ctx, int number, string file) =>
        {
            var guest = DemoSession.GuestOf(ctx);
            var attachment = guest is null ? null : VisibleAttachment(guest, number, file);
            if (attachment is null) return Results.NotFound();
            var stream = typeof(DemoPages).Assembly.GetManifestResourceStream($"AgentSupport.Demo.Files.{attachment.File}");
            if (stream is null) return Results.NotFound();
            ctx.Response.Headers.XContentTypeOptions = "nosniff";
            return Results.Stream(stream, attachment.ContentType, attachment.File);
        });
    }

    /// <summary>A file of the sample, if this guest may see it: staff see every file, the member only files on their
    /// own tickets' messages that aren't internal notes.</summary>
    internal static DemoAttachment? VisibleAttachment(string guest, int number, string file)
    {
        if (S.Ticket(number) is not { } t) return null;
        if (guest == DemoSample.MemberGuestId && t.RequesterId != DemoSample.MemberGuestId) return null;
        return t.Messages
            .Where(m => guest == DemoSample.StaffGuestId || m.Kind != DemoMessageKind.InternalNote)
            .SelectMany(m => m.Attachments)
            .FirstOrDefault(a => a.File == file);
    }

    private static IResult Staff(HttpContext ctx, Func<string?> page) => For(ctx, DemoSample.StaffGuestId, page);
    private static IResult Member(HttpContext ctx, Func<string?> page) => For(ctx, DemoSample.MemberGuestId, page);

    private static IResult For(HttpContext ctx, string guest, Func<string?> page)
    {
        if (DemoSession.GuestOf(ctx) != guest) return Results.NotFound();
        return page() is { } html ? Result(html) : Results.NotFound();
    }

    // ===== Staff =====

    private static string Inbox(IConfiguration c)
    {
        var rows = new StringBuilder();
        foreach (var t in S.Tickets.OrderBy(t => t.UpdatedHoursAgo))
        {
            rows.Append($"""
                <li><a class="ticket-row" href="/demo/inbox/{t.Number}">
                  <span class="num">#{t.Number}</span>
                  <span class="subject">{H(t.Subject)}</span>
                  <span class="meta">{H(S.Person(t.RequesterId).Name)} · {H(S.Category(t.CategorySlug).Name)} · {Source(t)}</span>
                  <span class="badges">{StatusBadge(t)}{PriorityBadge(t)}</span>
                  <span class="meta right">{(t.AssigneeId is { } a ? H(S.Person(a).Name) : "Unassigned")} · {Ago(t.UpdatedHoursAgo)}</span>
                </a></li>
                """);
        }
        var open = S.Tickets.Count(t => t.Status is "open" or "in_progress" or "waiting" || t.ReopenRequested);
        return Layout(c, staff: true, "Inbox", $"""
            <div class="page-head"><h1>Inbox</h1><p class="meta">{open} need attention · {S.Tickets.Count} in all</p></div>
            <ul class="ticket-list">{rows}</ul>
            """);
    }

    private static string StaffTicket(IConfiguration c, DemoTicket t)
    {
        var thread = Thread(t, staff: true);
        var others = S.Tickets.Where(o => o.RequesterId == t.RequesterId && o.Number != t.Number).ToList();
        var otherList = others.Count == 0
            ? "<p class=\"meta\">No other tickets.</p>"
            : "<ul class=\"plain-list\">" + string.Concat(others.Select(o =>
                $"<li><a href=\"/demo/inbox/{o.Number}\">#{o.Number} {H(o.Subject)}</a> {StatusBadge(o)}</li>")) + "</ul>";

        var options = new StringBuilder();
        string Select(string name, string label, IEnumerable<(string Value, string Text)> items, string? selected)
        {
            var sb = new StringBuilder($"<label>{label}<select name=\"{name}\">");
            foreach (var (v, text) in items)
                sb.Append($"<option value=\"{H(v)}\"{(v == selected ? " selected" : "")}>{H(text)}</option>");
            return sb.Append("</select></label>").ToString();
        }
        options.Append(Select("status", "Status", Statuses.Select(s => (s.Key, s.Value)), t.Status))
            .Append(Select("priority", "Priority", Priorities.Select(p => (p, Cap(p))), t.Priority))
            .Append(Select("category", "Category", S.Categories.Select(x => (x.Slug, x.Name + (x.Active ? "" : " (inactive)"))), t.CategorySlug))
            .Append(Select("assignee", "Assignee", new[] { ("", "Unassigned") }.Concat(S.People.Where(p => p.Staff).Select(p => (p.Id, p.Name))), t.AssigneeId ?? ""));

        var canned = string.Concat(S.Canned.Select(x => $"<option>{H(x.Title)}</option>"));

        return Layout(c, staff: true, $"#{t.Number} {t.Subject}", $"""
            <p><a href="/demo/inbox">← Inbox</a></p>
            <div class="page-head">
              <h1><span class="num">#{t.Number}</span> {H(t.Subject)}</h1>
              <p class="meta">{H(S.Person(t.RequesterId).Name)} · {Source(t)} {StatusBadge(t)}{PriorityBadge(t)}</p>
            </div>
            <div class="ticket">
              <div class="ticket-main">
                {thread}
                <form class="card compose" method="post" action="/demo/inbox/{t.Number}/replies" data-demo-write>
                  <label for="reply">Reply to {H(S.Person(t.RequesterId).Name)}</label>
                  <textarea id="reply" name="text" rows="4" placeholder="Write a reply"></textarea>
                  <div class="row">
                    <label class="inline">Canned text <select name="canned"><option value="">None</option>{canned}</select></label>
                    <label class="inline"><input type="checkbox" name="as_team" value="1"> Post as Support Team</label>
                  </div>
                  <div class="row end"><p class="refusal" data-refusal role="status" aria-live="polite"></p><button class="button primary" type="submit">Send reply</button></div>
                </form>
                <form class="card compose note" method="post" action="/demo/inbox/{t.Number}/notes" data-demo-write>
                  <label for="note">Internal note (staff only)</label>
                  <textarea id="note" name="text" rows="2" placeholder="Write a note for the team"></textarea>
                  <div class="row end"><p class="refusal" data-refusal role="status" aria-live="polite"></p><button class="button" type="submit">Add note</button></div>
                </form>
              </div>
              <aside class="ticket-side">
                <form class="card fields" method="post" action="/demo/inbox/{t.Number}" data-demo-write>
                  {options}
                  <div class="row end"><p class="refusal" data-refusal role="status" aria-live="polite"></p><button class="button primary" type="submit">Save</button></div>
                </form>
                <div class="card">
                  <h2>{H(S.Person(t.RequesterId).Name)}'s other tickets</h2>
                  {otherList}
                </div>
              </aside>
            </div>
            """);
    }

    private static string Settings(IConfiguration c)
    {
        var cats = string.Concat(S.Categories.Select(x =>
            $"<li><span>{H(x.Name)}</span> {(x.Active ? "<span class=\"badge ok\">Active</span>" : "<span class=\"badge muted\">Inactive</span>")}</li>"));
        var canned = string.Concat(S.Canned.Select(x => $"<li><strong>{H(x.Title)}</strong><br><span class=\"meta\">{H(x.Text)}</span></li>"));
        var d = S.Discord;
        return Layout(c, staff: true, "Settings", $"""
            <div class="page-head"><h1>Settings</h1></div>
            <div class="grid-2">
              <div class="card"><h2>Categories</h2><ul class="plain-list">{cats}</ul>
                <form method="post" action="/demo/settings/categories" data-demo-write class="row">
                  <input name="name" aria-label="New category" placeholder="New category">
                  <button class="button" type="submit">Add</button>
                  <p class="refusal" data-refusal role="status" aria-live="polite"></p>
                </form>
              </div>
              <div class="card"><h2>Canned texts</h2><ul class="plain-list">{canned}</ul></div>
              <form class="card fields" method="post" action="/demo/settings/discord" data-demo-write>
                <h2>Discord</h2>
                <p class="meta">Server: {H(d.ServerName)}. The bot isn't connected in the demo.</p>
                <label>Ticket panel channel<input name="panel_channel" value="{H(d.PanelChannel)}"></label>
                <label>Support role<input name="support_role" value="{H(d.SupportRole)}"></label>
                <div class="row end"><p class="refusal" data-refusal role="status" aria-live="polite"></p><button class="button primary" type="submit">Save</button></div>
              </form>
            </div>
            """);
    }

    // ===== Member =====

    private static string MyTickets(IConfiguration c)
    {
        var rows = new StringBuilder();
        foreach (var t in S.Tickets.Where(t => t.RequesterId == DemoSample.MemberGuestId).OrderBy(t => t.UpdatedHoursAgo))
        {
            rows.Append($"""
                <li><a class="ticket-row" href="/demo/member/tickets/{t.Number}">
                  <span class="num">#{t.Number}</span>
                  <span class="subject">{H(t.Subject)}</span>
                  <span class="meta">{H(S.Category(t.CategorySlug).Name)}</span>
                  <span class="badges">{StatusBadge(t)}</span>
                  <span class="meta right">{Ago(t.UpdatedHoursAgo)}</span>
                </a></li>
                """);
        }
        return Layout(c, staff: false, "My tickets", $"""
            <div class="page-head"><h1>My tickets</h1><a class="button primary" href="/demo/member/new">New ticket</a></div>
            <ul class="ticket-list">{rows}</ul>
            """);
    }

    private static string MemberTicket(IConfiguration c, DemoTicket t)
    {
        var closed = t.Status is "resolved" or "closed";
        var action = t.ReopenRequested
            ? "<p class=\"card meta\">You asked to reopen this ticket. The team will look at it again.</p>"
            : closed
                ? $"""
                  <form class="card compose" method="post" action="/demo/member/tickets/{t.Number}/reopen" data-demo-write>
                    <p>Not solved after all?</p>
                    <div class="row end"><p class="refusal" data-refusal role="status" aria-live="polite"></p><button class="button" type="submit">Ask to reopen</button></div>
                  </form>
                  """
                : $"""
                  <form class="card compose" method="post" action="/demo/member/tickets/{t.Number}/replies" data-demo-write>
                    <label for="reply">Your reply</label>
                    <textarea id="reply" name="text" rows="4" placeholder="Write a reply"></textarea>
                    <div class="row end"><p class="refusal" data-refusal role="status" aria-live="polite"></p><button class="button primary" type="submit">Send</button></div>
                  </form>
                  """;
        return Layout(c, staff: false, $"#{t.Number} {t.Subject}", $"""
            <p><a href="/demo/member/tickets">← My tickets</a></p>
            <div class="page-head">
              <h1><span class="num">#{t.Number}</span> {H(t.Subject)}</h1>
              <p class="meta">{H(S.Category(t.CategorySlug).Name)} {StatusBadge(t)}</p>
            </div>
            <div class="ticket-main narrow">{Thread(t, staff: false)}{action}</div>
            """);
    }

    private static string NewTicket(IConfiguration c)
    {
        var cats = string.Concat(S.Categories.Where(x => x.Active).Select(x => $"<option value=\"{H(x.Slug)}\">{H(x.Name)}</option>"));
        return Layout(c, staff: false, "New ticket", $"""
            <p><a href="/demo/member/tickets">← My tickets</a></p>
            <div class="page-head"><h1>New ticket</h1></div>
            <form class="card fields narrow" method="post" action="/demo/member/tickets" data-demo-write>
              <label>Subject<input name="subject" required maxlength="120" placeholder="What's it about?"></label>
              <label>Category<select name="category" required><option value="">Choose one</option>{cats}</select></label>
              <label>What happened?<textarea name="text" rows="6" required placeholder="Tell the team what you need"></textarea></label>
              <p class="meta">The team of {H(S.Community)} reads this here and, if you opened it from Discord, in your ticket channel.</p>
              <div class="row end"><p class="refusal" data-refusal role="status" aria-live="polite"></p><button class="button primary" type="submit">Submit</button></div>
            </form>
            """);
    }

    // ===== Shared pieces =====

    private static string Thread(DemoTicket t, bool staff)
    {
        var sb = new StringBuilder("<ol class=\"thread\">");
        foreach (var m in t.Messages.OrderByDescending(m => m.HoursAgo))
        {
            if (!staff && m.Kind == DemoMessageKind.InternalNote) continue;
            var author = S.Person(m.AuthorId);
            var (who, cls) = m.Kind switch
            {
                DemoMessageKind.Requester => (staff ? author.Name : "You", "msg requester"),
                DemoMessageKind.Staff => (author.Name + " · Staff", "msg staff"),
                DemoMessageKind.SupportTeam => (staff ? $"Support Team (posted by {author.Name})" : "Support Team", "msg staff"),
                _ => ($"Internal note · {author.Name}", "msg note"),
            };
            sb.Append($"<li class=\"{cls}\"><div class=\"msg-head\"><strong>{H(who)}</strong><span class=\"meta\">{Ago(m.HoursAgo)}</span></div>")
                .Append($"<p>{H(m.Text)}</p>");
            foreach (var a in m.Attachments)
            {
                var href = $"/demo/files/{t.Number}/{H(a.File)}";
                sb.Append("<p class=\"attachment\">");
                if (a.ContentType.StartsWith("image/", StringComparison.Ordinal))
                    sb.Append($"<a href=\"{href}\"><img src=\"{href}\" alt=\"{H(a.File)}, attached\" width=\"240\"></a><br>");
                sb.Append($"<a href=\"{href}\">{H(a.File)}</a> <span class=\"meta\">{H(a.Size)}</span></p>");
            }
            sb.Append("</li>");
        }
        return sb.Append("</ol>").ToString();
    }

    private static readonly Dictionary<string, string> Statuses = new()
    {
        ["open"] = "Open", ["in_progress"] = "In progress", ["waiting"] = "Waiting", ["resolved"] = "Resolved", ["closed"] = "Closed",
    };

    private static readonly string[] Priorities = ["low", "normal", "high", "urgent"];

    private static string Cap(string s) => char.ToUpperInvariant(s[0]) + s[1..];

    private static string StatusBadge(DemoTicket t) =>
        $"<span class=\"badge status-{t.Status}\">{Statuses[t.Status]}</span>"
        + (t.ReopenRequested ? "<span class=\"badge warn\">Reopen requested</span>" : "");

    private static string PriorityBadge(DemoTicket t) =>
        t.Priority is "high" or "urgent" ? $"<span class=\"badge prio-{t.Priority}\">{Cap(t.Priority)}</span>" : "";

    private static string Source(DemoTicket t) => t.Source == "discord" ? "from Discord" : "from the web";

    private static string Layout(IConfiguration c, bool staff, string title, string main)
    {
        var nav = staff
            ? "<a href=\"/demo/inbox\">Inbox</a><a href=\"/demo/settings\">Settings</a>"
            : "<a href=\"/demo/member/tickets\">My tickets</a><a href=\"/demo/member/new\">New ticket</a>";
        var other = staff
            ? "<a class=\"button small\" href=\"/demo/member\">See the member's side</a>"
            : "<a class=\"button small\" href=\"/demo\">See the staff side</a>";
        var who = staff ? "You're staff (Sam)" : "You're a member (Alex)";
        var body = $"""
            <div class="demo-banner" role="region" aria-label="Demo">
              <p><strong>Demo</strong> · {who} of a sample community. Nothing here can be sent or changed. These pages
              preview the console, which is still being built.</p>
              <div class="demo-actions">{other}
                <form method="post" action="{DemoSession.LeavePath}"><button class="button small ghost" type="submit">Leave the demo</button></form>
              </div>
            </div>
            <header class="site-header desk">
              <span class="brand">{H(S.Community)} <span class="meta">help desk</span></span>
              <nav class="desk-nav">{nav}</nav>
              {ThemeSwitch}
            </header>
            <main class="desk-main">{main}</main>
            <footer class="site-footer"><p><a href="{H(AboutPage.FooterHref(c))}">Runs Agent Support</a></p></footer>
            """;
        return Page($"{title} · Demo", "The Agent Support demo: a sample community's help desk.", body, null, "desk-page");
    }
}
