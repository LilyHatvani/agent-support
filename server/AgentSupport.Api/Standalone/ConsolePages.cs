using System.Globalization;
using System.Text;
using AgentKit.ProviderSignIn;
using AgentSupport.About;
using AgentSupport.Api.Adapter;
using AgentSupport.Api.Auth;
using AgentSupport.Api.Routes;
using AgentSupport.Api.Storage;
using AgentSupport.Api.Wire;
using AgentSupport.Core.Authorization;
using AgentSupport.Core.Persistence;
using AgentSupport.Core.Standalone;
using AgentSupport.Core.Tenants;
using AgentSupport.Core.Tickets;
using AgentSupport.Web;
using static AgentSupport.Web.Html;

namespace AgentSupport.Api.Standalone;

/// <summary>
/// The console: the desk's pages for this instance's own people, server-rendered from the same markup as the demo
/// (<see cref="Desk"/>), its reads through the same gate and views as the JSON routes (<see cref="PersonSettler"/>,
/// <see cref="TicketViews"/>), so a page shows exactly what the API would answer. Every write is a form the page script
/// sends to the JSON API with the session's CSRF header, so there is one write path. Pages:
/// <list type="bullet">
/// <item><c>/sign-in</c>, <c>/setup</c>: Discord or Google, and the setup token.</item>
/// <item><c>/console</c>: your communities; the instance's owner also makes them.</item>
/// <item><c>/c/{key}/tickets</c>, <c>/c/{key}/tickets/new</c>, <c>/c/{key}/tickets/{n}</c>: a requester's own tickets.</item>
/// <item><c>/c/{key}/inbox</c>, <c>/c/{key}/inbox/{n}</c>, <c>/c/{key}/settings</c>: the staff's inbox, a ticket, settings.</item>
/// </list>
/// </summary>
internal static class ConsolePages
{
    public static void MapConsolePages(this WebApplication app)
    {
        app.MapGet("/sign-in", SignIn);
        app.MapGet("/setup", Setup);
        app.MapGet("/console", Home);
        app.MapGet("/c/{key}", (string key) => Results.Redirect($"/c/{Uri.EscapeDataString(key)}/tickets"));
        app.MapGet("/c/{key}/tickets", MyTickets);
        app.MapGet("/c/{key}/tickets/new", NewTicket);
        app.MapGet("/c/{key}/tickets/{number:long}", MyTicket);
        app.MapGet("/c/{key}/tickets/{number:long}/files/{attachmentId:guid}", (HttpContext h, string key, long number, Guid attachmentId,
            PersonSettler s, ISupportTicketStore t, AttachmentPipeline a) => FileAsync(h, key, number, attachmentId, SupportAudience.Requester, s, t, a));
        app.MapGet("/c/{key}/tickets/{number:long}/transcript", (HttpContext h, string key, long number, PersonSettler settler, TicketViews views,
            AgentSupport.Api.Routes.Transcripts transcripts) => TranscriptAsync(h, key, number, SupportAudience.Requester, settler, views, transcripts));
        app.MapGet("/c/{key}/inbox", Inbox);
        app.MapGet("/c/{key}/inbox/{number:long}/transcript", (HttpContext h, string key, long number, PersonSettler settler, TicketViews views,
            AgentSupport.Api.Routes.Transcripts transcripts) => TranscriptAsync(h, key, number, SupportAudience.Staff, settler, views, transcripts));
        app.MapGet("/c/{key}/inbox/{number:long}", StaffTicket);
        app.MapGet("/c/{key}/inbox/{number:long}/files/{attachmentId:guid}", (HttpContext h, string key, long number, Guid attachmentId,
            PersonSettler s, ISupportTicketStore t, AttachmentPipeline a) => FileAsync(h, key, number, attachmentId, SupportAudience.Staff, s, t, a));
        app.MapGet("/c/{key}/settings", Settings);
    }

    // ===== Sign-in and setup =====

    private static IResult SignIn(HttpContext http, IConfiguration c, ProviderSignInFlow flow, string? returnTo, string? error)
    {
        var back = returnTo is { Length: > 0 } r && r.StartsWith('/') && !r.StartsWith("//", StringComparison.Ordinal) ? r : "/console";
        var buttons = flow.EnabledProviders.Count == 0
            ? "<p class=\"meta\">No sign-in is set up on this instance yet: its operator sets Support__Auth__Discord__ClientId and __ClientSecret (or the same for Google).</p>"
            : string.Concat(flow.EnabledProviders.Select(p =>
                $"<p><a class=\"button primary\" href=\"/api/auth/{H(p)}/start?returnTo={Uri.EscapeDataString(back)}\">Sign in with {H(ProviderName(p))}</a></p>"));
        return Plain(c, "Sign in", $"""
            <h1>Sign in</h1>
            {ErrorNote(error)}
            <p>Sign in to open a ticket and follow it, or to work your community's desk.</p>
            {buttons}
            """);
    }

    private static async Task<IResult> Setup(HttpContext http, IConfiguration c, ProviderSignInFlow flow, StandaloneSettings settings,
        SupportAccountStore accounts, string? error)
    {
        var configured = settings.SetupToken is not null;
        var spent = configured && await accounts.SetupSpentAsync(StandaloneSettings.Hash(settings.SetupToken!), http.RequestAborted);
        string body;
        if (!configured)
            body = $"<p>Setup is closed: Support__SetupToken isn't set on the server (at least {StandaloneSettings.SetupTokenMinLength} characters). Set it, then come back here.</p>";
        else if (spent)
            body = "<p>Setup is done: this instance has its owner. <a href=\"/sign-in\">Sign in</a>. Lost access? Set a new Support__SetupToken and come back here.</p>";
        else if (flow.EnabledProviders.Count == 0)
            body = "<p>Set up Discord or Google sign-in first (Support__Auth__Discord__ClientId and __ClientSecret), then come back here.</p>";
        else
            body = $"""
                <form class="card fields narrow" method="post" data-api="POST /api/auth/setup" data-navigate="url">
                  <label>Setup token<input name="token" type="password" required autocomplete="off" minlength="{StandaloneSettings.SetupTokenMinLength}"
                    placeholder="The value of Support__SetupToken"></label>
                  <div class="row end">{Desk.Refusal}{string.Concat(flow.EnabledProviders.Select(p =>
                      $"<button class=\"button primary\" type=\"submit\" name=\"provider\" value=\"{H(p)}\">Claim with {H(ProviderName(p))}</button>"))}</div>
                </form>
                """;
        return Plain(c, "Set up this desk", $"""
            <h1>Set up this desk</h1>
            {ErrorNote(error)}
            <p>Paste the setup token and sign in: you become this instance's owner and make its first community.</p>
            {body}
            """);
    }

    // ===== Home =====

    private static async Task<IResult> Home(HttpContext http, IConfiguration c, SupportSessions sessions, SupportAccountStore accounts,
        SupportCommunityStore communities, ProviderSignInFlow flow, BotApplicationSetting bot, string? error, string? bound)
    {
        if (await sessions.AuthenticateAsync(http, http.RequestAborted) is not { } session) return ToSignIn(http);
        var me = await accounts.AccountAsync(session.AccountId, http.RequestAborted);
        var owner = (await accounts.InstanceAsync(http.RequestAborted)).OwnerAccountId == session.AccountId;
        var mine = await communities.ListForAccountAsync(session.AccountId, http.RequestAborted);

        var list = mine.Count == 0
            ? "<p class=\"meta\">You aren't staff of a community here yet. A community's own link (from its Discord server) opens its desk.</p>"
            : "<ul class=\"plain-list\">" + string.Concat(mine.Select(m =>
                $"<li><a href=\"/c/{H(m.Community.Key)}/inbox\">{H(m.Community.Name)}</a> <span class=\"badge muted\">{H(Desk.Cap(m.Role ?? "staff"))}</span></li>")) + "</ul>";

        var ownerPart = "";
        if (owner)
        {
            var all = await communities.ListAsync(http.RequestAborted);
            var invite = bot.Id is { } app
                ? $"""
                  <div class="card">
                    <h2>The ticket bot</h2>
                    <p><a class="button primary" href="{H(BotInviteUrl(app))}" rel="noopener">Invite the bot to a server</a></p>
                    <p class="meta">You need Manage Server there. The bot asks for only what tickets need. Then, in that server, run
                    <code>/ticket-setup config</code> to connect it (as you, the desk's owner), and <code>/ticket-panel</code> where members should open tickets.</p>
                  </div>
                  """
                : "<div class=\"card\"><h2>The ticket bot</h2><p class=\"meta\">Not set up: set HELPDESK_BOT_APPLICATION_ID on this service, and the bot service's own variables, to invite it.</p></div>";
            ownerPart = invite + $"""
                <div class="card">
                  <h2>This instance's communities</h2>
                  {(all.Count == 0 ? "<p class=\"meta\">None yet: make the first one below.</p>" : "<ul class=\"plain-list\">" + string.Concat(all.Select(x =>
                      $"<li><a href=\"/c/{H(x.Key)}/settings\">{H(x.Name)}</a> <span class=\"meta\">/c/{H(x.Key)} · server {x.GuildId}</span></li>")) + "</ul>")}
                </div>
                <form class="card fields" method="post" data-api="POST /api/instance/communities" data-after="/c/:key/settings">
                  <h2>Make a community</h2>
                  <label>Name<input name="name" required maxlength="100" placeholder="My server"></label>
                  <label>Address<input name="key" required maxlength="32" pattern="[a-z0-9][a-z0-9\-]*" placeholder="my-server"></label>
                  <p class="meta">Lowercase letters, digits and dashes: its desk is at /c/<em>address</em>.</p>
                  <label>Discord server id<input name="guildId" required inputmode="numeric" pattern="[0-9]+" placeholder="123456789012345678"></label>
                  <p class="meta">In Discord, with Developer Mode on: right-click the server, Copy Server ID. One community per server.</p>
                  <div class="row end">{Desk.Refusal}<button class="button primary" type="submit">Make it</button></div>
                </form>
                """;
        }

        var other = flow.EnabledProviders.Where(p => me?.Logins.Any(l => l.Provider == p) != true).ToArray();
        var bind = other.Length == 0 ? "" : string.Concat(other.Select(p => $"""
            <form method="post" data-api="POST /api/auth/identities/{H(p)}" data-navigate="url" class="row">
              <button class="button small" type="submit">Also sign in with {H(ProviderName(p))}</button>{Desk.Refusal}
            </form>
            """));
        var notes = (error is { Length: > 0 } ? ErrorNote(error) : "")
            + (bound is { Length: > 0 } ? $"<p class=\"card meta\">You can now also sign in with {H(ProviderName(bound))}.</p>" : "");
        return Page(http, c, "Your desks", null, $"""
            <div class="page-head"><h1>Hello{(me?.DisplayName is { Length: > 0 } n ? ", " + H(n) : "")}</h1></div>
            {notes}
            <div class="grid-2">
              <div class="card"><h2>Your communities</h2>{list}</div>
              <div class="card"><h2>Your sign-in</h2>
                <ul class="plain-list">{string.Concat((me?.Logins ?? []).Select(l => $"<li>{H(ProviderName(l.Provider))} <span class=\"meta\">{H(l.DisplayName ?? l.ProviderAccountId)}</span></li>"))}</ul>
                {bind}
              </div>
              {ownerPart}
            </div>
            """);
    }

    // ===== Requester =====

    private static async Task<IResult> MyTickets(HttpContext http, string key, IConfiguration c, PersonSettler settler, TicketViews views,
        SupportCommunityStore communities, TenantCapabilities capabilities)
    {
        var (person, refused) = await SettleAsync(http, settler, key, SupportAudience.Requester);
        if (person is null) return refused!;
        var page = await views.RequesterListAsync(person, null, null, 50, http.RequestAborted);
        var rows = page.Items.Select(t => new DeskRow($"/c/{key}/tickets/{t.Number}", t.Number, t.Subject, t.Category?.Name ?? "",
            t.Status, t.ReopenRequested, null, When(t.UpdatedAt)));
        return await DeskPageAsync(http, c, person, communities, capabilities, "My tickets", $"""
            <div class="page-head"><h1>My tickets</h1><a class="button primary" href="/c/{H(key)}/tickets/new">New ticket</a></div>
            {Desk.TicketList(rows, "You haven't opened a ticket here yet.")}
            """);
    }

    private static async Task<IResult> NewTicket(HttpContext http, string key, IConfiguration c, PersonSettler settler,
        ISupportCategoryStore categories, ISupportObjectStore bucket, SupportCommunityStore communities, TenantCapabilities capabilities)
    {
        var (person, refused) = await SettleAsync(http, settler, key, SupportAudience.Requester);
        if (person is null) return refused!;
        var cats = (await categories.ListAsync(person.Tenant.Id, includeInactive: false, http.RequestAborted)).Where(x => x.AcceptsIntake).ToArray();
        var options = string.Concat(cats.Select(x => $"<option value=\"{x.Id:D}\">{H(x.Name)}</option>"));
        var form = cats.Length == 0
            ? "<p class=\"card meta\">This desk takes no tickets yet: its staff haven't made a category. Try again later.</p>"
            : $"""
                <form class="card fields narrow" method="post" data-api="POST /api/helpdesk/tenants/{H(key)}/me/tickets" data-client-id="clientRequestId"
                      data-after="/c/{H(key)}/tickets/:number">
                  <label>Subject<input name="subject" required maxlength="300" placeholder="What's it about?"></label>
                  <label>Category<select name="categoryId" required><option value="">Choose one</option>{options}</select></label>
                  <label>What happened?<textarea name="content" rows="6" required maxlength="20000" placeholder="Tell the team what you need"></textarea></label>
                  {Attach(key, person, bucket, $"/api/helpdesk/tenants/{key}/me/uploads")}
                  <div class="row end">{Desk.Refusal}<button class="button primary" type="submit">Submit</button></div>
                </form>
                """;
        return await DeskPageAsync(http, c, person, communities, capabilities, "New ticket", $"""
            <p><a href="/c/{H(key)}/tickets">← My tickets</a></p>
            <div class="page-head"><h1>New ticket</h1></div>
            {form}
            """, bucket);
    }

    private static async Task<IResult> MyTicket(HttpContext http, string key, long number, IConfiguration c, PersonSettler settler,
        TicketViews views, ISupportObjectStore bucket, SupportCommunityStore communities, TenantCapabilities capabilities)
    {
        var (person, refused) = await SettleAsync(http, settler, key, SupportAudience.Requester);
        if (person is null) return refused!;
        if (await views.RequesterTicketAsync(person, number, http.RequestAborted) is not { } t
            || await views.MessagesAsync(person, number, null, 100, http.RequestAborted) is not { } page)
            return NotFoundPage(c);
        var thread = Desk.Thread(page.Messages.Select(m => Message(m, staff: false, $"/c/{key}/tickets/{number}/files")));
        var closed = t.Status is "resolved" or "closed";
        var action = t.ReopenRequest is { State: "pending" }
            ? "<p class=\"card meta\">You asked to reopen this ticket. The team will look at it again.</p>"
            : closed
                ? $"""
                  <form class="card compose" method="post" data-api="POST /api/helpdesk/tenants/{H(key)}/me/tickets/{number}/reopen-request" data-after="reload">
                    <p>Not solved after all?</p>
                    <div class="row end">{Desk.Refusal}<button class="button" type="submit">Ask to reopen</button></div>
                  </form>
                  """
                : $"""
                  <form class="card compose" method="post" data-api="POST /api/helpdesk/tenants/{H(key)}/me/tickets/{number}/messages" data-client-id="clientMessageId" data-after="reload">
                    <label for="reply">Your reply</label>
                    <textarea id="reply" name="content" rows="4" required maxlength="20000" placeholder="Write a reply"></textarea>
                    {Attach(key, person, bucket, $"/api/helpdesk/tenants/{key}/me/uploads", number)}
                    <div class="row end">{Desk.Refusal}<button class="button primary" type="submit">Send</button></div>
                  </form>
                  """;
        return await DeskPageAsync(http, c, person, communities, capabilities, $"#{t.Number} {t.Subject}", $"""
            <p><a href="/c/{H(key)}/tickets">← My tickets</a></p>
            <div class="page-head">
              <h1><span class="num">#{t.Number}</span> {H(t.Subject)}</h1>
              <p class="meta">{H(t.Category?.Name ?? "")} {Desk.StatusBadge(t.Status, t.ReopenRequest is { State: "pending" })} · <a href="/c/{H(key)}/tickets/{number}/transcript">Download transcript</a></p>
            </div>
            <div class="ticket-main narrow">{thread}{action}</div>
            """, bucket);
    }

    // ===== Staff =====

    private static async Task<IResult> Inbox(HttpContext http, string key, IConfiguration c, PersonSettler settler, TicketViews views,
        SupportCommunityStore communities, TenantCapabilities capabilities, string? status)
    {
        var (person, refused) = await SettleAsync(http, settler, key, SupportAudience.Staff);
        if (person is null) return refused!;
        var filter = status is { Length: > 0 } s && SupportVocabulary.TryParseStatus(s, out var parsed) ? parsed : (TicketStatus?)null;
        var page = await views.StaffListAsync(person, new StaffTicketQuery { Status = filter, Limit = 50 }, http.RequestAborted);
        var rows = page.Items.Select(t => new DeskRow($"/c/{key}/inbox/{t.Number}", t.Number, t.Subject,
            $"{t.Requester.DisplayName} · {t.Category?.Name ?? "No category"} · {(t.Origin == "discord" ? "from Discord" : "from the web")}",
            t.Status, t.ReopenRequested, t.Priority, $"{t.Assignee?.DisplayName ?? "Unassigned"} · {When(t.UpdatedAt)}"));
        var filters = string.Concat(new[] { ("", "All") }.Concat(Desk.Statuses.Select(x => (x.Key, x.Value))).Select(f =>
            $"<a class=\"button small{((status ?? "") == f.Item1 ? " primary" : "")}\" href=\"/c/{H(key)}/inbox{(f.Item1.Length > 0 ? "?status=" + f.Item1 : "")}\">{H(f.Item2)}</a>"));
        return await DeskPageAsync(http, c, person, communities, capabilities, "Inbox", $"""
            <div class="page-head"><h1>Inbox</h1><p class="row">{filters}</p></div>
            {Desk.TicketList(rows, "No tickets here.")}
            """);
    }

    private static async Task<IResult> StaffTicket(HttpContext http, string key, long number, IConfiguration c, PersonSettler settler,
        TicketViews views, ISupportCategoryStore categories, ITenantAdapter adapter, ISupportIdentityStore identities,
        SupportCommunityStore communities, TenantCapabilities capabilities, ISupportObjectStore bucket)
    {
        var (person, refused) = await SettleAsync(http, settler, key, SupportAudience.Staff);
        if (person is null) return refused!;
        if (await views.StaffTicketAsync(person, number, http.RequestAborted) is not { } t
            || await views.MessagesAsync(person, number, null, 100, http.RequestAborted) is not { } page)
            return NotFoundPage(c);
        var canAct = person.Capabilities?.Grants(SupportCapabilities.TicketAct) == true;
        var why = canAct ? "" : " disabled title=\"You can read tickets here but not change them.\"";
        var cats = await categories.ListAsync(person.Tenant.Id, includeInactive: true, http.RequestAborted);
        var staff = await StaffRoutes.MembersAsync(person, adapter, identities, communities, capabilities, http.RequestAborted) ?? [];
        var thread = Desk.Thread(page.Messages.Select(m => Message(m, staff: true, $"/c/{key}/inbox/{number}/files")));
        var others = await views.StaffListAsync(person, new StaffTicketQuery { RequesterIdentityId = Guid.Parse(t.Requester.IdentityId), Limit = 20 }, http.RequestAborted);
        var otherList = others.Items.Where(o => o.Number != t.Number).ToArray() is { Length: > 0 } list
            ? "<ul class=\"plain-list\">" + string.Concat(list.Select(o => $"<li><a href=\"/c/{H(key)}/inbox/{o.Number}\">#{o.Number} {H(o.Subject)}</a> {Desk.StatusBadge(o.Status, o.ReopenRequested)}</li>")) + "</ul>"
            : "<p class=\"meta\">No other tickets.</p>";
        var fields = new StringBuilder()
            .Append(Desk.Select("status", "Status", Desk.Statuses.Select(s => (s.Key, s.Value)), t.Status))
            .Append(Desk.Select("priority", "Priority", Desk.Priorities.Select(p => (p, Desk.Cap(p))), t.Priority))
            .Append(Desk.Select("categoryId", "Category",
                (t.Category is null ? new[] { ("", "No category") } : []).Concat(cats.Select(x => (x.Id.ToString("D"), x.Name + (x.IsActive ? "" : " (inactive)")))),
                t.Category?.Id ?? ""));
        var assignees = new[] { ("", "Unassigned") }.Concat(staff.Select(m => (m.IdentityId, m.DisplayName)));
        var reopen = t.ReopenRequest is { State: "pending" }
            ? $"""
              <div class="card"><p>{H(t.Requester.DisplayName)} asked to reopen this ticket{(t.ReopenRequest.Note is { Length: > 0 } note ? ": " + H(note) : ".")}</p>
                <form method="post" data-api="POST /api/helpdesk/tenants/{H(key)}/staff/tickets/{number}/reopen" data-after="reload" class="row">
                  <button class="button primary" type="submit"{why}>Reopen</button>{Desk.Refusal}</form>
                <form method="post" data-api="POST /api/helpdesk/tenants/{H(key)}/staff/tickets/{number}/reopen-request/decline" data-after="reload" class="row">
                  <input name="note" required aria-label="Why not" placeholder="Why not">
                  <button class="button" type="submit"{why}>Decline</button>{Desk.Refusal}</form>
              </div>
              """
            : "";
        return await DeskPageAsync(http, c, person, communities, capabilities, $"#{t.Number} {t.Subject}", $"""
            <p><a href="/c/{H(key)}/inbox">← Inbox</a></p>
            <div class="page-head">
              <h1><span class="num">#{t.Number}</span> {H(t.Subject)}</h1>
              <p class="meta">{H(t.Requester.DisplayName)} · {(t.Origin == "discord" ? "from Discord" : "from the web")} {Desk.StatusBadge(t.Status, t.ReopenRequest is { State: "pending" })}{Desk.PriorityBadge(t.Priority)} · <a href="/c/{H(key)}/inbox/{number}/transcript">Download transcript</a></p>
            </div>
            <div class="ticket">
              <div class="ticket-main">
                {reopen}
                {thread}
                <form class="card compose" method="post" data-api="POST /api/helpdesk/tenants/{H(key)}/staff/tickets/{number}/messages" data-client-id="clientMessageId" data-after="reload">
                  <label for="reply">Reply to {H(t.Requester.DisplayName)}</label>
                  <textarea id="reply" name="content" rows="4" required maxlength="20000" placeholder="Write a reply"></textarea>
                  <input type="hidden" name="visibility" value="public">
                  <div class="row">
                    <label class="inline"><input type="checkbox" name="staffMasked" value="true"> Post as Support Team</label>
                    <label class="inline"><input type="checkbox" name="setWaiting" value="true"> Waiting for their answer</label>
                  </div>
                  {Attach(key, person, bucket, $"/api/helpdesk/tenants/{key}/staff/tickets/{number}/uploads")}
                  <div class="row end">{Desk.Refusal}<button class="button primary" type="submit"{why}>Send reply</button></div>
                </form>
                <form class="card compose note" method="post" data-api="POST /api/helpdesk/tenants/{H(key)}/staff/tickets/{number}/messages" data-client-id="clientMessageId" data-after="reload">
                  <label for="note">Internal note (staff only)</label>
                  <textarea id="note" name="content" rows="2" required maxlength="20000" placeholder="Write a note for the team"></textarea>
                  <input type="hidden" name="visibility" value="internal">
                  <div class="row end">{Desk.Refusal}<button class="button" type="submit"{why}>Add note</button></div>
                </form>
              </div>
              <aside class="ticket-side">
                <form class="card fields" method="post" data-api="PATCH /api/helpdesk/tenants/{H(key)}/staff/tickets/{number}" data-changed-only data-after="reload">
                  {fields}
                  <div class="row end">{Desk.Refusal}<button class="button primary" type="submit"{why}>Save</button></div>
                </form>
                <form class="card fields" method="post" data-api="POST /api/helpdesk/tenants/{H(key)}/staff/tickets/{number}/assign" data-after="reload">
                  {Desk.Select("assignee", "Assignee", assignees, t.Assignee?.IdentityId ?? "")}
                  <div class="row end">{Desk.Refusal}<button class="button" type="submit"{why}>Assign</button></div>
                </form>
                <div class="card">
                  <h2>{H(t.Requester.DisplayName)}'s other tickets</h2>
                  {otherList}
                </div>
              </aside>
            </div>
            """, bucket);
    }

    private static async Task<IResult> Settings(HttpContext http, string key, IConfiguration c, PersonSettler settler,
        ISupportCategoryStore categories, SupportCommunityStore communities, TenantCapabilities capabilities, SupportAccountStore accounts,
        ISupportTransportStore transport, BotApplicationSetting bot, SupportDiscordBotStore botStore)
    {
        // Staff, and the community's managers (its owners, and the instance's owner even with no role here: a recovered
        // owner gives themselves one from this page).
        var (person, refused) = await SettleAsync(http, settler, key, SupportAudience.Requester);
        if (person is null) return refused!;
        var caps = await capabilities.CommunityAsync(person.Tenant, person.Caller.Subject, http.RequestAborted);
        var manage = caps.Grants(CommunityCapabilities.Manage);
        if (!manage && !caps.Grants(SupportCapabilities.TicketView))
            return Result(Plainly(c, "This is the staff's side",
                $"<h1>This is the staff's side</h1><p>You aren't staff of this community. <a href=\"/c/{H(key)}/tickets\">Your tickets here</a>.</p>"), 403);
        var community = await communities.GetAsync(person.Tenant.Id, http.RequestAborted);
        var manageWhy = manage ? "" : " disabled title=\"Only the community's owners change this.\"";
        var actWhy = caps.Grants(SupportCapabilities.TicketAct) ? "" : " disabled title=\"Only the community's staff change categories.\"";

        var cats = await categories.ListAsync(person.Tenant.Id, includeInactive: true, http.RequestAborted);
        var catList = cats.Count == 0 ? "<p class=\"meta\">No categories yet: people can open tickets once there is one.</p>"
            : "<ul class=\"plain-list\">" + string.Concat(cats.Select(x => $"""
                <li><span>{H(x.Name)}</span> {(x.IsActive ? "<span class=\"badge ok\">Active</span>" : "<span class=\"badge muted\">Inactive</span>")}
                {(x.IsActive ? $"<form class=\"inline\" method=\"post\" data-api=\"POST /api/helpdesk/tenants/{H(key)}/staff/categories/{x.Id:D}/deactivate\" data-after=\"reload\"><button class=\"button small ghost\" type=\"submit\"{actWhy}>Deactivate</button>{Desk.Refusal}</form>" : "")}</li>
                """)) + "</ul>";

        var staffPart = "";
        if (manage)
        {
            var holders = await communities.RoleHoldersAsync(person.Tenant.Id, http.RequestAborted);
            var rows = new StringBuilder();
            foreach (var m in holders)
            {
                var discord = (await accounts.AccountAsync(m.AccountId, http.RequestAborted))?.Logins.FirstOrDefault(l => l.Provider == "discord");
                rows.Append($"""
                    <li><span>{H(m.DisplayName ?? (discord is null ? "Someone" : "Discord user " + discord.ProviderAccountId))}</span>
                    <span class="badge muted">{H(Desk.Cap(m.Role!))}</span>
                    <form class="inline" method="post" data-api="DELETE /api/communities/{H(key)}/staff/{m.AccountId:D}" data-after="reload">
                      <button class="button small ghost" type="submit">Remove</button>{Desk.Refusal}</form></li>
                    """);
            }
            var d = bot.Id is { } app && community is not null
                ? await CommunityRoutes.DiscordStateAsync(person.Tenant, community.GuildId, app, transport, botStore, http.RequestAborted)
                : null;
            var discordForm = d is null
                ? "<p class=\"meta\">Staff by Discord role come with the community's bot: once it's set up (HELPDESK_BOT_APPLICATION_ID), its server's Administrators and the support role you pick here are staff too.</p>"
                : $"""
                  {BotStatus(d)}
                  <form class="fields" method="post" data-api="PUT /api/communities/{H(key)}/discord" data-after="reload" data-changed-only>
                    <label>Support role id<input name="supportRoleId" inputmode="numeric" pattern="[0-9]*" value="{d.SupportRoleId}"></label>
                    <label>Admin role id<input name="adminRoleId" inputmode="numeric" pattern="[0-9]*" value="{d.AdminRoleId}"></label>
                    <p class="meta">The server's Administrators and members with either role are staff here, as on Discord. Empty clears a role.</p>
                    {Desk.Select("ticketMode", "Each ticket gets", [("channel", "A private channel"), ("thread", "A private thread")], d.TicketMode)}
                    <p class="meta">A thread keeps a busy server's channel list short. Anyone who can manage threads in the panel's channel can read every ticket thread there.</p>
                    <label>Channel category id for ticket channels<input name="ticketChannelCategoryId" inputmode="numeric" pattern="[0-9]*" value="{d.TicketChannelCategoryId}"></label>
                    <label>Log channel id<input name="logChannelId" inputmode="numeric" pattern="[0-9]*" value="{d.LogChannelId}"></label>
                    <label>Open tickets per person (0 is no cap)<input name="maxOpenPerRequester" inputmode="numeric" pattern="[0-9]*" value="{d.MaxOpenPerRequester}"></label>
                    <label>Welcome message<textarea name="welcomeMessage" maxlength="2000" rows="3">{H(d.WelcomeMessage)}</textarea></label>
                    <p class="meta">The same settings as /ticket-setup config in Discord. The log channel gets each opened and closed ticket, with its transcript.</p>
                    <div class="row end">{Desk.Refusal}<button class="button primary" type="submit">Save</button></div>
                  </form>
                  """;
            staffPart = $"""
                <div class="card"><h2>Staff</h2>
                  <ul class="plain-list">{rows}</ul>
                  <form class="fields" method="post" data-api="POST /api/communities/{H(key)}/staff" data-after="reload">
                    <label>Discord user id<input name="discordUserId" required inputmode="numeric" pattern="[0-9]+" placeholder="Right-click them in Discord, Copy User ID"></label>
                    {Desk.Select("role", "Role", [("staff", "Staff: works tickets"), ("owner", "Owner: also runs this page")], "staff")}
                    <div class="row end">{Desk.Refusal}<button class="button" type="submit">Add</button></div>
                  </form>
                  <h2>Staff by Discord role</h2>
                  {discordForm}
                </div>
                """;
        }

        return await DeskPageAsync(http, c, person, communities, capabilities, "Settings", $"""
            <div class="page-head"><h1>Settings</h1></div>
            <div class="grid-2">
              <form class="card fields" method="post" data-api="PATCH /api/communities/{H(key)}" data-after="reload">
                <h2>Community</h2>
                <label>Name<input name="name" required maxlength="100" value="{H(community?.Name)}"></label>
                <p class="meta">Its desk: /c/{H(key)} · Discord server {community?.GuildId}</p>
                <div class="row end">{Desk.Refusal}<button class="button primary" type="submit"{manageWhy}>Save</button></div>
              </form>
              <div class="card"><h2>Categories</h2>{catList}
                <form method="post" data-api="POST /api/helpdesk/tenants/{H(key)}/staff/categories" data-after="reload" class="row">
                  <input name="name" required maxlength="100" aria-label="New category" placeholder="New category">
                  <button class="button" type="submit"{actWhy}>Add</button>{Desk.Refusal}
                </form>
              </div>
              {staffPart}
            </div>
            """);
    }

    /// <summary>Discord's invite for this instance's own bot, asking for exactly the permissions its ticket features use.</summary>
    internal static string BotInviteUrl(ulong applicationId) =>
        "https://discord.com/oauth2/authorize?client_id=" + applicationId.ToString(System.Globalization.CultureInfo.InvariantCulture)
        + "&scope=bot%20applications.commands&permissions=" + AgentSupport.Discord.DiscordPermissions.Invite.ToString(System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>What the bot last said about the server: never silent about a problem it can't fix, or about a bot never seen.</summary>
    private static string BotStatus(CommunityRoutes.DiscordBody d)
    {
        var lines = new StringBuilder();
        if (d.DeliveriesOwnedElsewhere)
            lines.Append("<p class=\"notice warn\">This community's Discord messages belong to another bot application than the one this desk runs (HELPDESK_BOT_APPLICATION_ID changed). Web replies aren't sent to Discord until it's set back.</p>");
        if (d.BotSeenAt is not { } seen)
            lines.Append("<p class=\"meta\">The bot hasn't reported from this server yet. Invite it, and check it's running.</p>");
        else
            lines.Append($"<p class=\"meta\">The bot last reported from this server {H(seen.ToUniversalTime().ToString("yyyy-MM-dd HH:mm 'UTC'", System.Globalization.CultureInfo.InvariantCulture))}.</p>");
        foreach (var p in d.Problems)
            lines.Append($"<p class=\"notice warn\">{H(p.Detail ?? p.Code)}</p>");
        return lines.ToString();
    }

    // ===== Transcripts =====

    /// <summary>
    /// A ticket's TXT transcript for its reader (D-28): the requester's own ticket, or any of the community's for staff; the
    /// same public-thread text either way. Anything else is the not-found page.
    /// </summary>
    private static async Task<IResult> TranscriptAsync(HttpContext http, string key, long number, SupportAudience audience, PersonSettler settler,
        TicketViews views, AgentSupport.Api.Routes.Transcripts transcripts)
    {
        var (person, refused) = await SettleAsync(http, settler, key, audience);
        if (person is null) return refused!;
        var visible = audience == SupportAudience.Staff
            ? await views.StaffTicketAsync(person, number, http.RequestAborted) is not null
            : await views.RequesterTicketAsync(person, number, http.RequestAborted) is not null;
        if (!visible || await transcripts.TextAsync(person.Tenant, number, http.RequestAborted) is not { } text)
            return NotFoundPage(http.RequestServices.GetRequiredService<IConfiguration>());
        return AgentSupport.Api.Routes.Transcripts.File(number, text);
    }

    // ===== Files =====

    /// <summary>A file of a ticket, for its reader: the same checks as the API's download, then the bucket's signed address.</summary>
    private static async Task<IResult> FileAsync(HttpContext http, string key, long number, Guid attachmentId, SupportAudience audience,
        PersonSettler settler, ISupportTicketStore tickets, AttachmentPipeline attachments)
    {
        var (person, refused) = await SettleAsync(http, settler, key, audience);
        if (person is null) return refused!;
        var ticket = await tickets.GetAsync(person.Tenant.Id, number, http.RequestAborted);
        var file = await tickets.GetAttachmentAsync(person.Tenant.Id, number, attachmentId, http.RequestAborted);
        if (ticket is null || file is null || file.Attachment.TicketId != ticket.Id) return Results.NotFound();
        // A requester gets a file only on their own ticket and only on a public message, as the API decides.
        if (audience == SupportAudience.Requester
            && (ticket.RequesterIdentityId != person.Caller.IdentityId || file.MessageVisibility != MessageVisibility.Public))
            return Results.NotFound();
        var (url, _) = await attachments.DownloadAsync(file);
        return Results.Redirect(url);
    }

    // ===== Shared =====

    /// <summary>The person for a desk page, or the answer instead: sign in, "not found", or "not staff here".</summary>
    private static async Task<(PersonContext? Person, IResult? Refused)> SettleAsync(HttpContext http, PersonSettler settler, string key, SupportAudience audience)
    {
        var sessions = http.RequestServices.GetRequiredService<SupportSessions>();
        if (!sessions.HasCookie(http) || await sessions.AuthenticateAsync(http, http.RequestAborted) is null) return (null, ToSignIn(http));
        var settled = await settler.SettleAsync(http, new PersonRoute(audience), key, AccessKind.Read);
        if (settled.Person is { } person) return (person, null);
        var c = http.RequestServices.GetRequiredService<IConfiguration>();
        return settled.Status switch
        {
            StatusCodes.Status401Unauthorized => (null, ToSignIn(http)),
            StatusCodes.Status403Forbidden => (null, Result(Plainly(c, "This is the staff's side",
                $"<h1>This is the staff's side</h1><p>You aren't staff of this community. <a href=\"/c/{H(key)}/tickets\">Your tickets here</a>.</p>"), 403)),
            StatusCodes.Status429TooManyRequests => (null, Result(Plainly(c, "Slow down",
                "<h1>Slow down</h1><p>Too many requests from you in a short time. Try again in a minute.</p>"), 429)),
            _ => (null, NotFoundPage(c)),
        };
    }

    private static IResult ToSignIn(HttpContext http) =>
        Results.Redirect("/sign-in?returnTo=" + Uri.EscapeDataString(http.Request.Path + http.Request.QueryString));

    private static IResult NotFoundPage(IConfiguration c) =>
        Result(Plainly(c, "Not found", "<h1>Not found</h1><p>There's nothing here, or it isn't yours to see. <a href=\"/console\">Your desks</a>.</p>"), 404);

    private static async Task<IResult> DeskPageAsync(HttpContext http, IConfiguration c, PersonContext person, SupportCommunityStore communities,
        TenantCapabilities capabilities, string title, string main, ISupportObjectStore? bucket = null)
    {
        var community = await communities.GetAsync(person.Tenant.Id, http.RequestAborted);
        var key = person.Tenant.Key;
        // The header links what this person may open: staff see the inbox and settings, everyone their own tickets.
        var caps = await capabilities.CommunityAsync(person.Tenant, person.Caller.Subject, http.RequestAborted);
        var staff = caps.Grants(SupportCapabilities.TicketView);
        var nav = new List<DeskLink>();
        if (staff) nav.Add(new($"/c/{key}/inbox", "Inbox"));
        if (staff || caps.Grants(CommunityCapabilities.Manage)) nav.Add(new($"/c/{key}/settings", "Settings"));
        nav.Add(new($"/c/{key}/tickets", "My tickets"));
        nav.Add(new($"/c/{key}/tickets/new", "New ticket"));
        return Page(http, c, title, community?.Name ?? key, main, nav, bucket);
    }

    private static IResult Page(HttpContext http, IConfiguration c, string title, string? brand, string main,
        IReadOnlyList<DeskLink>? nav = null, ISupportObjectStore? bucket = null)
    {
        var actions = """
            <form method="post" data-api="POST /api/auth/sign-out" data-after="/sign-in" class="inline"><button class="button small ghost" type="submit">Sign out</button></form>
            """;
        var html = Desk.Layout(new DeskChrome(brand ?? "Agent Support", [new("/console", "Your desks"), .. nav ?? []], AboutPage.FooterHref(c), null, actions),
            title, main, "A community's help desk.");
        return Result(html, StatusCodes.Status200OK, PolicyAllowing(bucket is { IsConfigured: true } ? BucketOrigin(c) : null));
    }

    private static IResult Plain(IConfiguration c, string title, string main) => Result(Plainly(c, title, main));

    private static string Plainly(IConfiguration c, string title, string main) =>
        Html.Page(title, "Agent Support", $"<main class=\"plain\">{main}<p class=\"meta\"><a href=\"{H(AboutPage.FooterHref(c))}\">Runs Agent Support</a></p></main>");

    /// <summary>The file field, or why files are off: shown where people would attach.</summary>
    private static string Attach(string key, PersonContext person, ISupportObjectStore bucket, string mintPath, long? ticketNumber = null) =>
        bucket.IsConfigured
            ? $"""
              <label>Files<input type="file" name="files" multiple data-upload="{H(mintPath)}"{(ticketNumber is { } n ? $" data-upload-ticket=\"{n}\"" : "")}></label>
              <p class="meta">Up to {Desk.Size(person.Tenant.AttachmentCeilingBytes)} each.</p>
              """
            : "<p class=\"meta\">Files can't be attached: this desk has no file storage set up. Tickets work without them.</p>";

    private static DeskMessage Message(WireMessage m, bool staff, string filesBase)
    {
        var name = m.Author?.DisplayName ?? "Someone";
        var (who, kind) = (m.Visibility, m.AuthorRole) switch
        {
            ("internal", _) => ($"Internal note · {name}", "note"),
            (_, "staff") when m.StaffMasked => (staff ? $"Support Team (posted by {name})" : "Support Team", "staff"),
            (_, "staff") => ($"{name} · Staff", "staff"),
            (_, "system") => ("Support", "staff"),
            _ => (m.IsMine ? "You" : name, "requester"),
        };
        var text = m.RedactedAt is not null ? "This message was removed." : m.Content;
        return new DeskMessage(who, kind, When(m.CreatedAt), text,
            m.Attachments.Select(a => new DeskFile($"{filesBase}/{a.Id}", a.FileName, a.ContentType, Desk.Size(a.SizeBytes))).ToArray(),
            m.IsAssistant ? "AI" : null);
    }

    private static string When(string iso) =>
        DateTimeOffset.TryParse(iso, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var at)
            ? at.UtcDateTime.ToString("d MMM yyyy, HH:mm 'UTC'", CultureInfo.InvariantCulture)
            : iso;

    private static string ProviderName(string provider) => provider switch
    {
        SignInProviders.Discord => "Discord",
        SignInProviders.Google => "Google",
        _ => provider,
    };

    private static string ErrorNote(string? error) => error switch
    {
        null or "" => "",
        "setup_done" => "<p class=\"card refusal\">Setup is already done. Sign in instead.</p>",
        "setup_closed" => "<p class=\"card refusal\">The setup token changed while you were signing in. Try again.</p>",
        "session_ended" => "<p class=\"card refusal\">Your session ended. Sign in again.</p>",
        "login_taken" => "<p class=\"card refusal\">That account already signs someone else in here.</p>",
        "denied" => "<p class=\"card refusal\">You cancelled at the provider. Nothing changed.</p>",
        _ => "<p class=\"card refusal\">Signing in didn't work. Try again; if it keeps failing, tell this desk's operator.</p>",
    };

    /// <summary>The bucket's origin, from its configured endpoint: where the console's browser upload posts.</summary>
    private static string? BucketOrigin(IConfiguration c) =>
        Uri.TryCreate(c[S3SupportObjectStore.EndpointVariable]?.Trim(), UriKind.Absolute, out var u) ? u.GetLeftPart(UriPartial.Authority) : null;
}
