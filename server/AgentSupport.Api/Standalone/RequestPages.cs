using System.Globalization;
using System.Text;
using AgentSupport.Api.Auth;
using AgentSupport.Api.Routes;
using AgentSupport.Api.Storage;
using AgentSupport.Api.Wire;
using AgentSupport.Core.Authorization;
using AgentSupport.Core.Tickets;
using AgentSupport.Core.Requests;
using AgentSupport.Core.Standalone;
using AgentSupport.Web;
using static AgentSupport.Web.Html;

namespace AgentSupport.Api.Standalone;

/// <summary>
/// The console's request pages (docs/ROADMAP.md AS4b), server-rendered in the desk's markup like the ticket pages, their
/// reads the same as the JSON routes' (<see cref="RequestRoutes.MineAsync"/>, <see cref="RequestRoutes.StaffAsync"/>) and
/// every write a form the page script sends to the request API:
/// <list type="bullet">
/// <item><c>/c/{key}/requests</c>, <c>/c/{key}/requests/new</c>, <c>/c/{key}/requests/{n}</c>: a reporter's own requests.</item>
/// <item><c>/c/{key}/triage</c>, <c>/c/{key}/triage/{n}</c>, <c>/c/{key}/triage/kinds</c>: staff's queue, a request's case
/// page, the community's kinds.</item>
/// </list>
/// </summary>
internal static class RequestPages
{
    public static void MapRequestPages(this WebApplication app)
    {
        app.MapGet("/c/{key}/requests", MyRequests);
        app.MapGet("/c/{key}/requests/new", NewRequest);
        app.MapGet("/c/{key}/requests/{number:long}", MyRequest);
        app.MapGet("/c/{key}/requests/{number:long}/files/{fileId:guid}", MyFile);
        app.MapGet("/c/{key}/triage", Queue);
        app.MapGet("/c/{key}/triage/kinds", Kinds);
        app.MapGet("/c/{key}/triage/{number:long}", Case);
        app.MapGet("/c/{key}/triage/{number:long}/files/{fileId:guid}", StaffFile);
    }

    // ===== The reporter's =====

    private static async Task<IResult> MyRequests(HttpContext http, string key, IConfiguration c, PersonSettler settler, SupportRequestStore requests,
        SupportCommunityStore communities, TenantCapabilities capabilities)
    {
        var (person, refused) = await ConsolePages.SettleAsync(http, settler, key, SupportAudience.Requester);
        if (person is null) return refused!;
        var mine = await requests.ReporterListAsync(person.Tenant.Id, person.Caller.IdentityId, 100, http.RequestAborted);
        var rows = new StringBuilder();
        foreach (var r in mine)
        {
            rows.Append($"""
                <li><a class="ticket-row" href="/c/{H(key)}/requests/{r.Number}">
                  <span class="num">R{r.Number}</span>
                  <span class="subject">{H(r.MyTitle)}</span>
                  <span class="meta">{H(r.KindLabel)}</span>
                  <span class="badges">{ReporterBadge(r.Status, RequestVocabulary.ReporterLabel(r.Status, r.KindForm))}</span>
                  <span class="meta right">{H(ConsolePages.When(WireText.At(r.UpdatedAt)))}</span>
                </a></li>
                """);
        }
        var list = rows.Length == 0
            ? "<p class=\"card meta\">You haven't sent a bug report, a feature request or feedback here yet.</p>"
            : $"<ul class=\"ticket-list\">{rows}</ul>";
        return await ConsolePages.DeskPageAsync(http, c, person, communities, capabilities, "My requests", $"""
            <div class="page-head"><h1>My requests</h1><a class="button primary" href="/c/{H(key)}/requests/new">New request</a></div>
            <p class="meta">Bug reports, feature requests and feedback you sent. Each one shows where it stands; when the team needs more
            from you, it links the ticket to answer in.</p>
            {list}
            """);
    }

    private static async Task<IResult> NewRequest(HttpContext http, string key, string? kind, IConfiguration c, PersonSettler settler,
        SupportRequestStore requests, ISupportObjectStore bucket, SupportCommunityStore communities, TenantCapabilities capabilities)
    {
        var (person, refused) = await ConsolePages.SettleAsync(http, settler, key, SupportAudience.Requester);
        if (person is null) return refused!;
        var kinds = (await requests.KindsAsync(person.Tenant.Id, http.RequestAborted)).Where(k => k.IsActive).ToArray();
        var chosen = kinds.FirstOrDefault(k => k.Kind == kind);
        string main;
        if (chosen is null)
        {
            var cards = kinds.Length == 0
                ? "<p class=\"card meta\">This desk takes no requests right now: its staff turned every kind off.</p>"
                : "<div class=\"grid-2\">" + string.Concat(kinds.Select(k => $"""
                    <a class="card kind-card" href="/c/{H(key)}/requests/new?kind={Uri.EscapeDataString(k.Kind)}">
                      <h2>{H(k.Label)}</h2><p class="meta">{H(k.Description ?? "")}</p></a>
                    """)) + "</div>";
            main = $"""
                <p><a href="/c/{H(key)}/requests">← My requests</a></p>
                <div class="page-head"><h1>New request</h1></div>
                <p class="meta">Something that needs a person's help is a <a href="/c/{H(key)}/tickets/new">ticket</a>.</p>
                {cards}
                """;
        }
        else
        {
            var bug = chosen.Form == RequestVocabulary.BugForm
                ? """
                  <label>Where in it?<input name="affectedArea" maxlength="120" placeholder="The page or feature, e.g. the editor"></label>
                  <label>Steps to make it happen<textarea name="steps" rows="4" maxlength="5000" placeholder="1. … 2. … 3. …"></textarea></label>
                  <div class="grid-2">
                    <label>What you expected<textarea name="expectedResult" rows="3" maxlength="5000"></textarea></label>
                    <label>What happened instead<textarea name="actualResult" rows="3" maxlength="5000"></textarea></label>
                  </div>
                  <div class="grid-2">
                    <label>Your device and browser<input name="environment" maxlength="300" placeholder="e.g. Windows 11, Firefox 140"></label>
                    <label>How often<input name="frequency" maxlength="120" placeholder="Every time, sometimes, once"></label>
                  </div>
                  """
                : "";
            main = $"""
                <p><a href="/c/{H(key)}/requests/new">← Choose another kind</a></p>
                <div class="page-head"><h1>{H(chosen.Label)}</h1></div>
                <form class="card fields narrow" method="post" data-api="POST /api/helpdesk/tenants/{H(key)}/me/requests" data-client-id="clientRequestId"
                      data-after="/c/{H(key)}/requests/:number">
                  <input type="hidden" name="kind" value="{H(chosen.Kind)}">
                  <label>Title<input name="title" required maxlength="{RequestRoutes.MaxTitle}" placeholder="In a few words"></label>
                  <label>{(chosen.Form == RequestVocabulary.BugForm ? "What's wrong?" : "Tell us more")}<textarea name="summary" rows="5" maxlength="{RequestRoutes.MaxSummary}"></textarea></label>
                  {bug}
                  {ConsolePages.Attach(key, person, bucket, $"/api/helpdesk/tenants/{key}/me/uploads")}
                  <p class="meta">The team sees what you write here. Other people who report the same thing never see your words.</p>
                  <div class="row end">{Desk.Refusal}<button class="button primary" type="submit">Send</button></div>
                </form>
                """;
        }
        return await ConsolePages.DeskPageAsync(http, c, person, communities, capabilities, "New request", main, bucket);
    }

    private static async Task<IResult> MyRequest(HttpContext http, string key, long number, IConfiguration c, PersonSettler settler,
        SupportRequestStore requests, SupportCommunityStore communities, TenantCapabilities capabilities, ISupportObjectStore bucket)
    {
        var (person, refused) = await ConsolePages.SettleAsync(http, settler, key, SupportAudience.Requester);
        if (person is null) return refused!;
        if (await RequestRoutes.MineAsync(person, number, requests, http.RequestAborted) is not { } v) return ConsolePages.NotFoundPage(c);
        // A request of theirs that was merged away: its page is the one it lives on now.
        if (v.Number != number) return Results.Redirect($"/c/{Uri.EscapeDataString(key)}/requests/{v.Number}");

        var ask = v.AskTicketNumber is { } ticket
            ? $"<p class=\"card warn-card\">The team asked you a question. <a href=\"/c/{H(key)}/tickets/{ticket}\">Answer it in ticket #{ticket}</a>.</p>"
            : "";
        var outcome = (v.ResolutionNote is { Length: > 0 } note ? $"<p>{H(note)}</p>" : "")
            + (v.ShippedRef is { Length: > 0 } shipped ? $"<p class=\"meta\">Shipped in {Ref(shipped)}</p>" : "");
        var filings = string.Concat(v.MyFilings.Select(f => $"""
            <div class="card">
              <h2>{(v.MyFilings.Count > 1 ? "What you sent on " + H(ConsolePages.When(WireText.At(f.FiledAt))) : "What you sent")}</h2>
              {(f.Redacted ? "<p class=\"meta\">Removed.</p>" : $"<p><strong>{H(f.Title)}</strong></p>{Paragraph(f.Summary)}{BugList(f.Bug)}")}
              {Files(f.Files.Select(x => ($"/c/{key}/requests/{v.Number}/files/{x.Id:D}", x.FileName, x.ContentType, x.SizeBytes)))}
            </div>
            """));
        var timeline = "<ol class=\"timeline\">" + string.Concat(v.Timeline.Select(t => $"""
            <li><span class="meta">{H(ConsolePages.When(WireText.At(t.At)))}</span> {H(TimelineText(t))}{(t.Note is { Length: > 0 } n ? $"<p>{H(n)}</p>" : "")}</li>
            """)) + "</ol>";
        return await ConsolePages.DeskPageAsync(http, c, person, communities, capabilities, $"Request R{v.Number}", $"""
            <p><a href="/c/{H(key)}/requests">← My requests</a></p>
            <div class="page-head">
              <h1><span class="num">R{v.Number}</span> {H(v.MyFilings.FirstOrDefault(f => !f.Redacted)?.Title ?? v.KindLabel)}</h1>
              <p class="meta">{H(v.KindLabel)} {ReporterBadge(v.Status, v.StatusLabel)}</p>
            </div>
            <div class="ticket-main narrow">
              {ask}
              {(outcome.Length > 0 ? $"<div class=\"card\"><h2>From the team</h2>{outcome}</div>" : "")}
              {filings}
              <div class="card"><h2>What happened</h2>{timeline}</div>
            </div>
            """, bucket);
    }

    private static async Task<IResult> MyFile(HttpContext http, string key, long number, Guid fileId, PersonSettler settler, SupportRequestStore requests,
        AttachmentPipeline attachments)
    {
        var (person, refused) = await ConsolePages.SettleAsync(http, settler, key, SupportAudience.Requester);
        if (person is null) return refused!;
        if (await RequestRoutes.MineAsync(person, number, requests, http.RequestAborted) is not { } v
            || v.MyFilings.SelectMany(f => f.Files).FirstOrDefault(f => f.Id == fileId) is not { } file)
            return Results.NotFound();
        return Results.Redirect((await attachments.DownloadAsync(file)).Url);
    }

    // ===== The staff's =====

    private static async Task<IResult> Queue(HttpContext http, string key, string? kind, string? status, IConfiguration c, PersonSettler settler,
        SupportRequestStore requests, SupportCommunityStore communities, TenantCapabilities capabilities)
    {
        var (person, refused) = await ConsolePages.SettleAsync(http, settler, key, SupportAudience.Staff);
        if (person is null) return refused!;
        var kinds = await requests.KindsAsync(person.Tenant.Id, http.RequestAborted);
        var counts = await requests.CountsAsync(person.Tenant.Id, http.RequestAborted);
        var statusFilter = status switch
        {
            null or "" => "open",
            "all" => null,
            var s when RequestVocabulary.IsStatus(s) => s,
            _ => "open",
        };
        var kindFilter = kinds.Any(k => k.Kind == kind) ? kind : null;
        var items = await requests.QueueAsync(person.Tenant.Id, new RequestQueueQuery { Kind = kindFilter, Status = statusFilter, Limit = 100 },
            http.RequestAborted);
        var next = await requests.NextWaitingAsync(person.Tenant.Id, null, kindFilter, http.RequestAborted);

        string Link(string? k, string? s) =>
            $"/c/{H(key)}/triage?" + string.Join("&", new[] { k is null ? null : "kind=" + Uri.EscapeDataString(k), "status=" + (s ?? "all") }.OfType<string>());
        int Count(string? k, string? s) => counts.Where(x => (k is null || x.Kind == k) && (s is null || (s == "open" ? !RequestVocabulary.Closed.Contains(x.Status) : x.Status == s)))
            .Sum(x => x.Count);
        var kindTabs = string.Concat(new[] { ((string?)null, "Every kind") }.Concat(kinds.Select(k => ((string?)k.Kind, k.Label))).Select(t =>
            $"<a class=\"button small{(kindFilter == t.Item1 ? " primary" : "")}\" href=\"{Link(t.Item1, statusFilter)}\">{H(t.Item2)} <span class=\"meta\">{Count(t.Item1, "open")}</span></a>"));
        var statusTabs = string.Concat(new[] { ("open", "Open"), ((string?)null, "All") }.Concat(RequestVocabulary.Statuses.Select(s => ((string?)s, RequestVocabulary.StaffLabel(s))))
            .Select(t => $"<a class=\"button small{(statusFilter == t.Item1 ? " primary" : "")}\" href=\"{Link(kindFilter, t.Item1)}\">{H(t.Item2)} <span class=\"meta\">{Count(kindFilter, t.Item1)}</span></a>"));
        var rows = new StringBuilder();
        foreach (var r in items)
        {
            rows.Append($"""
                <li><a class="ticket-row" href="/c/{H(key)}/triage/{r.Number}">
                  <span class="num">R{r.Number}</span>
                  <span class="subject">{H(r.Title)}</span>
                  <span class="meta">{H(r.KindLabel)}{(r.Area is { } a ? " · " + H(a) : "")} · {r.ReporterCount} {(r.ReporterCount == 1 ? "reporter" : "reporters")}</span>
                  <span class="badges">{StaffBadge(r.Status)}{Desk.PriorityBadge(r.Priority)}</span>
                  <span class="meta right">{H(r.AssigneeDisplayName ?? "Unassigned")} · {H(ConsolePages.When(WireText.At(r.UpdatedAt)))}</span>
                </a></li>
                """);
        }
        var list = rows.Length == 0 ? "<p class=\"card meta\">No requests here.</p>" : $"<ul class=\"ticket-list\">{rows}</ul>";
        return await ConsolePages.DeskPageAsync(http, c, person, communities, capabilities, "Requests", $"""
            <div class="page-head"><h1>Requests</h1>
              <p class="row">{(next is { } n ? $"<a class=\"button primary\" href=\"/c/{H(key)}/triage/{n}\">Next waiting: R{n}</a>" : "<span class=\"meta\">Nothing new waits.</span>")}
                <a class="button small ghost" href="/c/{H(key)}/triage/kinds">Kinds</a></p></div>
            <p class="row">{kindTabs}</p>
            <p class="row">{statusTabs}</p>
            {list}
            """);
    }

    private static async Task<IResult> Case(HttpContext http, string key, long number, IConfiguration c, PersonSettler settler, SupportRequestStore requests,
        SupportCommunityStore communities, TenantCapabilities capabilities, Core.Persistence.ISupportIdentityStore identities, Adapter.ITenantAdapter adapter)
    {
        var (person, refused) = await ConsolePages.SettleAsync(http, settler, key, SupportAudience.Staff);
        if (person is null) return refused!;
        if (await RequestRoutes.StaffAsync(person, number, requests, http.RequestAborted) is not { } r) return ConsolePages.NotFoundPage(c);
        var canAct = person.Capabilities?.Grants(SupportCapabilities.TicketAct) == true;
        var why = canAct ? "" : " disabled title=\"You can read requests here but not change them.\"";
        var merged = r.Status == RequestVocabulary.Duplicate;
        var whyMerged = merged ? $" disabled title=\"Merged into R{r.DuplicateOf}: change that one.\"" : why;
        var api = $"/api/helpdesk/tenants/{H(key)}/staff/requests/{number}";
        var staff = await StaffRoutes.MembersAsync(person, adapter, identities, communities, capabilities, http.RequestAborted) ?? [];

        var filings = string.Concat(r.Filings.Select(f => $"""
            <div class="card">
              <div class="msg-head"><strong>{H(f.Reporter.DisplayName)}</strong>
                <span class="meta">{H(ConsolePages.When(f.FiledAt))} · {H(Source(f.Source))}{(f.OriginNumber != r.Number ? $" · merged from <a href=\"/c/{H(key)}/triage/{f.OriginNumber}\">R{f.OriginNumber}</a>" : "")}</span></div>
              {(f.Redacted ? "<p class=\"meta\">Removed: the reporter's account was erased.</p>" : $"<p><strong>{H(f.Title)}</strong></p>{Paragraph(f.Summary)}{BugList(new RequestBugFields(f.Bug.AffectedArea, f.Bug.ExpectedResult, f.Bug.ActualResult, f.Bug.Steps, f.Bug.Environment, f.Bug.Frequency))}")}
              {Files(f.Files.Select(x => ($"/c/{key}/triage/{number}/files/{x.Id}", x.FileName, x.ContentType, x.SizeBytes)))}
            </div>
            """));

        var events = new StringBuilder("<ol class=\"timeline\">");
        foreach (var e in r.Events)
        {
            events.Append($"<li><span class=\"meta\">{H(ConsolePages.When(e.At))} · {H(e.ActorDisplayName ?? "Someone")}</span> {H(StaffEventText(e))}");
            if (e.Note is { Length: > 0 } note) events.Append($"<p>To reporters: {H(note)}</p>");
            if (e.StaffNote is { Length: > 0 } staffNote) events.Append($"<p class=\"meta\">Staff note: {H(staffNote)}</p>");
            if (e.RevertedByEventId is not null) events.Append(" <span class=\"badge muted\">Reverted</span>");
            else if (e.Revertible)
                events.Append($"""
                    <form class="inline" method="post" data-api="POST {api}/events/{H(e.Id)}/revert" data-after="/c/{H(key)}/triage/:number">
                      <button class="button small ghost" type="submit"{why}>Undo</button>{Desk.Refusal}</form>
                    """);
            events.Append("</li>");
        }
        events.Append("</ol>");

        var asks = r.Asks.Count == 0 ? "" : "<ul class=\"plain-list\">" + string.Concat(r.Asks.Select(a => $"""
            <li><a href="/c/{H(key)}/inbox/{a.TicketNumber}">Ticket #{a.TicketNumber}</a> to {H(a.ReporterDisplayName ?? "the reporter")}
              {(a.Answered ? "<span class=\"badge ok\">Answered</span>" : a.TicketStatus == "waiting" ? "<span class=\"badge warn\">Waiting for their answer</span>" : $"<span class=\"badge muted\">{H(Desk.Statuses.GetValueOrDefault(a.TicketStatus, a.TicketStatus))}</span>")}</li>
            """)) + "</ul>";
        var reporters = r.Filings.Where(f => !f.Redacted && !f.Reporter.Erased).ToArray();

        var side = $"""
            <form class="card fields" method="post" data-api="POST {api}/status" data-after="reload">
              <h2>Status</h2>
              {Desk.Select("status", "Status", RequestVocabulary.StaffStatuses.Select(s => (s, RequestVocabulary.StaffLabel(s))), merged ? null : r.Status)}
              <label>Note to the reporters<textarea name="note" rows="2" maxlength="{RequestRoutes.MaxNote}" placeholder="Every reporter reads this"></textarea></label>
              <label>Outcome the reporters read<textarea name="resolutionNote" rows="2" maxlength="{RequestRoutes.MaxNote}">{H(r.ResolutionNote)}</textarea></label>
              <label>Staff note<input name="staffNote" maxlength="{RequestRoutes.MaxNote}" placeholder="Only staff read this"></label>
              <div class="row end">{Desk.Refusal}<button class="button primary" type="submit"{whyMerged}>Save</button></div>
            </form>
            <form class="card fields" method="post" data-api="PATCH {api}" data-changed-only data-after="reload">
              <h2>Triage</h2>
              <label>Title (staff's)<input name="title" maxlength="{RequestRoutes.MaxTitle}" value="{H(r.Title)}"></label>
              {Desk.Select("priority", "Priority", RequestVocabulary.Priorities.Select(p => (p, Desk.Cap(p))), r.Priority)}
              <label>Area<input name="area" maxlength="120" value="{H(r.Area)}" placeholder="Which part it's about"></label>
              {Desk.Select("assignee", "Assignee", new[] { ("", "Unassigned") }.Concat(staff.Select(m => (m.IdentityId, m.DisplayName))), r.Assignee?.IdentityId ?? "")}
              <div class="row end">{Desk.Refusal}<button class="button primary" type="submit"{whyMerged}>Save</button></div>
            </form>
            <form class="card fields" method="post" data-api="POST {api}/ask" data-client-id="clientRequestId" data-after="reload">
              <h2>Ask the reporter</h2>
              {(reporters.Length > 1 ? Desk.Select("filingId", "Who", reporters.Select(f => (f.Id, f.Reporter.DisplayName)), reporters[0].Id) : "")}
              <label>Your question<textarea name="question" rows="3" required maxlength="{RequesterRoutes.MaxContent}" placeholder="It opens a ticket for them, waiting on their answer"></textarea></label>
              {asks}
              <div class="row end">{Desk.Refusal}<button class="button" type="submit"{(reporters.Length == 0 ? " disabled title=\"Nobody who filed this can be asked any more.\"" : whyMerged)}>Ask</button></div>
            </form>
            <form class="card fields" method="post" data-api="POST {api}/ship" data-after="reload">
              <h2>Shipped</h2>
              <label>Shipped in<input name="ref" required maxlength="200" value="{H(r.ShippedRef)}" placeholder="A version, a release or a link"></label>
              <label>Note to the reporters<input name="note" maxlength="{RequestRoutes.MaxNote}"></label>
              <p class="meta">Marks it done and tells every reporter. Undo puts the status back; it can't unsay what they read.</p>
              <div class="row end">{Desk.Refusal}<button class="button" type="submit"{whyMerged}>Mark shipped</button></div>
            </form>
            <form class="card fields" method="post" data-api="POST {api}/merge" data-after="/c/{H(key)}/triage/:number">
              <h2>Duplicate of</h2>
              <label>Request number<input name="into" required inputmode="numeric" pattern="R?[0-9]+" placeholder="e.g. 12"></label>
              <label>Note to the reporters<input name="note" maxlength="{RequestRoutes.MaxNote}" placeholder="Shown to the reporters moved over"></label>
              <p class="meta">Its reporters move to that request and follow it from now on. Undo moves them back.</p>
              <div class="row end">{Desk.Refusal}<button class="button" type="submit"{whyMerged}>Merge</button></div>
            </form>
            """;

        return await ConsolePages.DeskPageAsync(http, c, person, communities, capabilities, $"R{r.Number} {r.Title}", $"""
            <p class="row"><a href="/c/{H(key)}/triage">← Requests</a>{(r.NextWaiting is { } n ? $" <a class=\"button small\" href=\"/c/{H(key)}/triage/{n}\">Next waiting: R{n}</a>" : "")}</p>
            <div class="page-head">
              <h1><span class="num">R{r.Number}</span> {H(r.Title)}</h1>
              <p class="meta">{H(r.KindLabel)} · {r.Filings.Count} {(r.Filings.Count == 1 ? "filing" : "filings")} {StaffBadge(r.Status)}{Desk.PriorityBadge(r.Priority)}
                {(merged ? $" · merged into <a href=\"/c/{H(key)}/triage/{r.DuplicateOf}\">R{r.DuplicateOf}</a>" : "")}
                {(r.ShippedRef is { } s ? " · shipped in " + Ref(s) : "")}</p>
            </div>
            <div class="ticket">
              <div class="ticket-main">
                {filings}
                <div class="card"><h2>History</h2>{events}</div>
              </div>
              <aside class="ticket-side">{side}</aside>
            </div>
            """);
    }

    private static async Task<IResult> StaffFile(HttpContext http, string key, long number, Guid fileId, PersonSettler settler, SupportRequestStore requests,
        AttachmentPipeline attachments)
    {
        var (person, refused) = await ConsolePages.SettleAsync(http, settler, key, SupportAudience.Staff);
        if (person is null) return refused!;
        var request = await requests.GetAsync(person.Tenant.Id, number, http.RequestAborted);
        var file = await requests.GetFileAsync(person.Tenant.Id, fileId, http.RequestAborted);
        if (request is null || file is null || file.RequestId != request.Id) return Results.NotFound();
        return Results.Redirect((await attachments.DownloadAsync(file)).Url);
    }

    private static async Task<IResult> Kinds(HttpContext http, string key, IConfiguration c, PersonSettler settler, SupportRequestStore requests,
        SupportCommunityStore communities, TenantCapabilities capabilities)
    {
        var (person, refused) = await ConsolePages.SettleAsync(http, settler, key, SupportAudience.Staff);
        if (person is null) return refused!;
        var canAct = person.Capabilities?.Grants(SupportCapabilities.TicketAct) == true;
        var why = canAct ? "" : " disabled title=\"Only the community's staff change kinds.\"";
        var kinds = await requests.KindsAsync(person.Tenant.Id, http.RequestAborted);
        var api = $"/api/helpdesk/tenants/{H(key)}/staff/request-kinds";
        var list = "<ul class=\"plain-list\">" + string.Concat(kinds.Select(k => $"""
            <li><strong>{H(k.Label)}</strong> <span class="meta">{H(k.Description ?? "")}{(k.Form == RequestVocabulary.BugForm ? " · bug form" : "")}</span>
              {(k.IsActive ? "<span class=\"badge ok\">On</span>" : "<span class=\"badge muted\">Off</span>")}
              <form class="inline" method="post" data-api="PATCH {api}/{H(k.Kind)}" data-after="reload">
                <button class="button small ghost" type="submit" name="isActive" value="{(k.IsActive ? "false" : "true")}"{why}>{(k.IsActive ? "Turn off" : "Turn on")}</button>{Desk.Refusal}</form></li>
            """)) + "</ul>";
        return await ConsolePages.DeskPageAsync(http, c, person, communities, capabilities, "Request kinds", $"""
            <p><a href="/c/{H(key)}/triage">← Requests</a></p>
            <div class="page-head"><h1>Request kinds</h1></div>
            <div class="grid-2">
              <div class="card"><h2>What people can send</h2>{list}
                <p class="meta">A kind turned off takes no new requests; the ones sent keep it.</p></div>
              <form class="card fields" method="post" data-api="POST {api}" data-after="reload">
                <h2>Add a kind</h2>
                <label>Name<input name="label" required maxlength="60" placeholder="e.g. Question"></label>
                <label>What it's for<input name="description" maxlength="300"></label>
                {Desk.Select("form", "Form", [("plain", "A title and a text"), ("bug", "The bug form: steps, expected, actual, device")], "plain")}
                <div class="row end">{Desk.Refusal}<button class="button primary" type="submit"{why}>Add</button></div>
              </form>
            </div>
            """);
    }

    // ===== Shared =====

    private static string StaffBadge(string status) =>
        $"<span class=\"badge rq-{H(status)}\">{H(RequestVocabulary.StaffLabel(status))}</span>";

    private static string ReporterBadge(string status, string label) => $"<span class=\"badge rq-{H(status)}\">{H(label)}</span>";

    /// <summary>A shipped reference: a link when it is one (http or https), else its text.</summary>
    private static string Ref(string reference) =>
        SafeHref(reference) is { } href && (href.StartsWith("https://", StringComparison.Ordinal) || href.StartsWith("http://", StringComparison.Ordinal))
            ? $"<a href=\"{H(href)}\" rel=\"noopener noreferrer\">{H(reference)}</a>"
            : H(reference);

    private static string Paragraph(string? text) => text is { Length: > 0 } t ? $"<p class=\"pre\">{H(t)}</p>" : "";

    private static string BugList(RequestBugFields bug)
    {
        var rows = new[]
        {
            ("Where", bug.AffectedArea), ("Steps", bug.Steps), ("Expected", bug.ExpectedResult), ("Actual", bug.ActualResult),
            ("Device", bug.Environment), ("How often", bug.Frequency),
        }.Where(r => r.Item2 is { Length: > 0 }).ToArray();
        return rows.Length == 0 ? "" : "<dl class=\"bug-fields\">" + string.Concat(rows.Select(r => $"<dt>{H(r.Item1)}</dt><dd class=\"pre\">{H(r.Item2)}</dd>")) + "</dl>";
    }

    private static string Files(IEnumerable<(string Href, string Name, string ContentType, long Size)> files)
    {
        var sb = new StringBuilder();
        foreach (var f in files)
        {
            var href = H(f.Href);
            sb.Append("<p class=\"attachment\">");
            if (f.ContentType.StartsWith("image/", StringComparison.Ordinal))
                sb.Append($"<a href=\"{href}\"><img src=\"{href}\" alt=\"{H(f.Name)}, attached\" width=\"240\"></a><br>");
            sb.Append($"<a href=\"{href}\">{H(f.Name)}</a> <span class=\"meta\">{H(Desk.Size(f.Size))}</span></p>");
        }
        return sb.ToString();
    }

    private static string Source(string source) => source switch
    {
        "discord" => "from Discord",
        "agent" => "through an agent",
        _ => "from the web",
    };

    private static string TimelineText(ReporterTimelineItem t) => t.Kind switch
    {
        "filed" => "You sent it.",
        "merged" => "Your report was merged with another report about the same thing; you follow that one now.",
        "unmerged" => "Your report stands on its own again.",
        "shipped" => $"{t.StatusLabel}: shipped in {t.ShippedRef}.",
        _ => t.StatusLabel is { } label ? label + "." : "Updated.",
    };

    private static string StaffEventText(WireRequestEvent e) => e.Kind switch
    {
        "filed" => "Filed.",
        "status" when e.FromStatus == e.ToStatus => "A note to the reporters.",
        "status" => $"{RequestVocabulary.StaffLabel(e.FromStatus ?? "")} → {RequestVocabulary.StaffLabel(e.ToStatus ?? "")}{(e.RevertsEventId is null ? "" : " (undo)")}{(e.Ref is { } r && r.StartsWith("ticket:", StringComparison.Ordinal) ? $", asking in ticket #{r[7..]}" : "")}.",
        "fields" when e.RevertsEventId is not null => "Triage fields put back.",
        "fields" => "Triage fields changed.",
        "merged_into" => $"Merged into {RefText(e.Ref)}.",
        "merged_in" => $"{RefText(e.Ref)} merged in; its reporters follow this one.",
        "unmerged" => $"Merge with {RefText(e.Ref)} undone.",
        "shipped" => $"Marked shipped in {e.Ref}.",
        "asked_reporter" => $"Asked the reporter in ticket #{e.Ref?.Replace("ticket:", "", StringComparison.Ordinal)}.",
        _ => e.Kind,
    };

    private static string RefText(string? r) => r is null ? "" : r.StartsWith("request:", StringComparison.Ordinal) ? "R" + r[8..] : r;
}
