using System.Text;
using System.Text.Json.Nodes;
using AgentSupport.Api.Auth;
using AgentSupport.Api.Standalone;
using AgentSupport.Core.Agents;
using AgentSupport.Core.Authorization;
using AgentSupport.Core.Persistence;
using AgentSupport.Core.Standalone;
using AgentSupport.Core.Tickets;
using AgentSupport.Web;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using static AgentSupport.Web.Html;

namespace AgentSupport.Api.Mcp;

/// <summary>
/// The console's side of the MCP door, as parts the console's pages place (so its pages change by a line each) and one
/// page of its own: Settings → AI connections (connect, level, Read internal notes, revoke; the send hold and where agents
/// send), the Approvals page (approve, seeing what the requester wrote since, or decline), and on a ticket: the held
/// replies with their countdown and Stop, the agent's actions with Undo, Retract for a delivered agent reply (its dialog
/// says it may have been read), the ticket's tags, and the requester's "Talk to a person". Every write is a form the
/// page script sends to the JSON API (<see cref="AgentRoutes"/>).
/// </summary>
internal static class AgentPages
{
    public static void MapAgentPages(this WebApplication app) => app.MapGet("/c/{key}/approvals", ApprovalsPage);

    private static SupportAgentStore Agents(HttpContext http) => http.RequestServices.GetRequiredService<SupportAgentStore>();

    // ===================================================================================================== settings

    /// <summary>Settings → AI connections. Managers change it; staff see it.</summary>
    public static async Task<string> SettingsCardAsync(HttpContext http, string key, Guid tenantId, bool manage)
    {
        var ct = http.RequestAborted;
        var agents = Agents(http);
        var config = http.RequestServices.GetRequiredService<IConfiguration>();
        var publicUrl = config[StandaloneSettings.PublicUrlKey]?.TrimEnd('/');
        var connections = await agents.ConnectionsAsync(tenantId, includeRevoked: false, ct);
        var settings = await agents.SettingsAsync(tenantId, ct);
        var cats = await http.RequestServices.GetRequiredService<ISupportCategoryStore>().ListAsync(tenantId, includeInactive: false, ct);
        var why = manage ? "" : " disabled title=\"Only the community's owners change this.\"";

        var list = new StringBuilder();
        foreach (var c in connections)
        {
            var levels = string.Concat(AgentLevels.All.Select(l =>
                $"<option value=\"{l}\"{(l == c.Level ? " selected" : "")}>{H(Desk.Cap(l))}</option>"));
            list.Append($"""
                <li class="agent-connection">
                  <p><strong>{H(c.Label)}</strong> <span class="badge muted">{H(Desk.Cap(c.Level))}</span>
                    <span class="meta">signs as {H(c.AgentName)} · {H(ClientName(c.ClientId))} · connected by {H(c.CreatedByName ?? "a manager")}
                    · {(c.LastUsedAt is { } used ? "last used " + When(used) : "not used yet")}</span></p>
                  <form class="fields" method="post" data-api="PATCH /api/communities/{H(key)}/agents/{c.Id:D}" data-after="reload">
                    <label>Level<select name="level">{levels}</select></label>
                    <p class="meta">{H(AgentLevels.Means(c.Level))}</p>
                    <label class="inline"><input type="checkbox" name="confirmFull" value="true"> Choosing Full: {H(AgentLevels.FullConfirmation)}</label>
                    <div class="row end">{Desk.Refusal}<button class="button primary" type="submit"{why}>Save level</button></div>
                  </form>
                  <form class="row" method="post" data-api="PATCH /api/communities/{H(key)}/agents/{c.Id:D}" data-after="reload">
                    <input type="hidden" name="readNotes" value="{(c.ReadsNotes ? "false" : "true")}">
                    <span>{(c.ReadsNotes ? "Reads internal notes" : "Doesn't read internal notes")}{(c.ReadNotes is null ? " (the default at " + H(Desk.Cap(c.Level)) + ")" : "")}.</span>
                    <button class="button small" type="submit"{why}>{(c.ReadsNotes ? "Stop it reading notes" : "Let it read notes")}</button>{Desk.Refusal}
                  </form>
                  <p class="meta">An agent that reads a note can paraphrase it in a reply, as a person could. It never attaches a note or its files.</p>
                  <form method="post" data-api="DELETE /api/communities/{H(key)}/agents/{c.Id:D}" data-after="reload" class="row">
                    <button class="button small ghost" type="submit"{why}>Revoke</button>{Desk.Refusal}
                    <span class="meta">Its next call fails with "connection revoked". Everything it did stays, with its Undo.</span>
                  </form>
                </li>
                """);
        }
        var connect = publicUrl is null
            ? "<p class=\"meta\">Connecting an AI needs this desk's public address: its operator sets Support__PublicUrl.</p>"
            : $"""
              <p>Connect the AI you already use (claude.ai, ChatGPT, Claude Code) as a custom connector with this address:</p>
              <p><code id="mcp-url">{H(publicUrl)}/mcp</code> <button class="button small" type="button" data-copy="mcp-url" hidden>Copy</button></p>
              <p class="meta">claude.ai: Settings → Connectors → Add custom connector, paste the address. Its sign-in brings you here to
                pick this community; it starts at <strong>Propose</strong>. Claude Code: <code>claude mcp add --transport http support {H(publicUrl)}/mcp</code>.</p>
              """;
        var catBoxes = string.Concat(cats.Select(x =>
            $"<label class=\"inline\"><input type=\"checkbox\" name=\"categoryIds\" data-list value=\"{x.Id:D}\"{(settings.SendCategoryIds?.Contains(x.Id) == true ? " checked" : "")}> {H(x.Name)}</label>"));
        return $"""
            <div class="card" id="ai-connections"><h2>AI connections</h2>
              {connect}
              {(connections.Count == 0 ? "<p class=\"meta\">No AI is connected.</p>" : $"<ul class=\"plain-list\">{list}</ul>")}
              <h2>Replies an agent sends</h2>
              <form class="fields" method="post" data-api="PUT /api/communities/{H(key)}/agent-settings" data-after="reload">
                <label>Send hold, in seconds<input name="holdSeconds" inputmode="numeric" pattern="[0-9]*" value="{settings.SendHoldSeconds}"></label>
                <p class="meta">An agent's reply waits this long before anyone can see it; staff can stop it until then. 0 sends at once. A reply someone has read can be retracted, never undone.</p>
                <label class="inline"><input type="hidden" name="everyCategory" value="false"><input type="checkbox" name="everyCategory" value="true"{(settings.SendCategoryIds is null ? " checked" : "")}> Agents at Reply and Full send on their own in every category</label>
                <p class="meta">Otherwise only in these; elsewhere a person approves each reply:</p>
                <div class="row">{(cats.Count == 0 ? "<span class=\"meta\">No categories yet.</span>" : catBoxes)}</div>
                <div class="row end">{Desk.Refusal}<button class="button primary" type="submit"{why}>Save</button></div>
              </form>
            </div>
            """;
    }

    private static string ClientName(string clientId) => clientId switch
    {
        "claude-ai" => "claude.ai",
        "claude-code" => "Claude Code",
        _ when Uri.TryCreate(clientId, UriKind.Absolute, out var u) => u.Host,
        _ => clientId,
    };

    // ===================================================================================================== intake + requester

    /// <summary>Before a requester submits a ticket in a community with an agent connected: they're told, in those words.</summary>
    public static async Task<string> IntakeNoticeAsync(HttpContext http, Guid tenantId) =>
        (await Agents(http).SettingsAsync(tenantId, http.RequestAborted)).HasLiveConnection
            ? "<p class=\"card meta ai-notice\">An AI this community connected may read your ticket and help answer it. Its messages are labelled AI. You can ask for a person on any ticket.</p>"
            : "";

    /// <summary>"Talk to a person" on the requester's own ticket, while an agent is connected or has answered.</summary>
    public static async Task<string> RequesterPartAsync(HttpContext http, string key, Guid tenantId, long number, bool closed, bool anyAiMessage)
    {
        var agents = Agents(http);
        var ct = http.RequestAborted;
        if (closed) return "";
        if (await agents.PersonRequestedAsync(tenantId, number, ct) is not null)
            return "<p class=\"card meta\">You asked for a person: someone from the team will reply. The AI won't answer here until they have.</p>";
        if (!anyAiMessage && !(await agents.SettingsAsync(tenantId, ct)).HasLiveConnection) return "";
        return $"""
            <form class="card row" method="post" data-api="POST /api/helpdesk/tenants/{H(key)}/me/tickets/{number}/person" data-after="reload">
              <span>Rather talk to a person?</span>
              <button class="button" type="submit">Talk to a person</button>{Desk.Refusal}
            </form>
            """;
    }

    // ===================================================================================================== a ticket, for staff

    /// <summary>
    /// On a ticket, for staff: "asked for a person", held replies (countdown, Stop), approval requests waiting here, and
    /// the agents' actions with Undo, Retract for a delivered reply, and how the Discord side of a retract went.
    /// </summary>
    public static async Task<string> StaffTicketPartAsync(HttpContext http, string key, Guid tenantId, long number, bool canAct)
    {
        var agents = Agents(http);
        var ct = http.RequestAborted;
        var why = canAct ? "" : " disabled title=\"You can read tickets here but not change them.\"";
        var sb = new StringBuilder();
        if (await agents.PersonRequestedAsync(tenantId, number, ct) is { } asked)
            sb.Append($"<p class=\"card warn-card\">The requester asked for a person ({H(When(asked))}). Agents don't send here until a person replies.</p>");

        foreach (var h in (await agents.RepliesAsync(tenantId, number, "held", 20, ct)).OrderBy(h => h.HoldUntil))
        {
            sb.Append($"""
                <div class="card warn-card held-reply">
                  <p><strong>{H(h.AgentName)}</strong> <span class="badge muted">AI</span> reply on hold · sends
                    <span data-countdown="{H(h.HoldUntil.UtcDateTime.ToString("O"))}">at {H(When(h.HoldUntil))}</span></p>
                  <blockquote>{H(h.Content)}</blockquote>
                  <form method="post" data-api="POST /api/helpdesk/tenants/{H(key)}/staff/agent/replies/{h.Id:D}/stop" data-after="reload" class="row">
                    <button class="button primary" type="submit"{why}>Stop</button>{Desk.Refusal}
                    <span class="meta">Stopped, it is never delivered anywhere and stays here as a draft.</span>
                  </form>
                </div>
                """);
        }

        var waiting = await agents.ApprovalsAsync(tenantId, "waiting", number, null, 20, ct);
        if (waiting.Count > 0)
            sb.Append($"<p class=\"card\">{waiting.Count} agent request{(waiting.Count == 1 ? " is" : "s are")} waiting for a person on this ticket: <a href=\"/c/{H(key)}/approvals#t{number}\">Approvals</a>.</p>");

        var actions = await agents.ActionsAsync(tenantId, number, 30, ct);
        var replies = await agents.RepliesAsync(tenantId, number, null, 50, ct);
        if (actions.Count > 0 || replies.Count > 0)
        {
            sb.Append("<div class=\"card agent-activity\"><h2>What agents did here</h2><ul class=\"plain-list\">");
            // A question an agent asked a request's reporter opened this ticket: its action is the request's, its message here.
            foreach (var ask in replies.Where(r => r.Kind == "ask" && r.ReleasedTicketNumber == number && r is { State: "released", MessageId: not null }))
                sb.Append($"<li><span>{H(ask.AgentName)} <span class=\"badge muted\">AI</span> asked request #{ask.RequestNumber}'s reporter</span> <span class=\"meta\">{H(When(ask.CreatedAt))}</span> ")
                  .Append(await RetractPartAsync(http, key, tenantId, number, ask.MessageId!.Value, why)).Append("</li>");
            foreach (var a in actions)
            {
                var reply = a.ReplyId is { } rid ? replies.FirstOrDefault(r => r.Id == rid) : null;
                sb.Append($"<li><span>{H(a.AgentName)} <span class=\"badge muted\">AI</span> {H(Describe(a, reply))}</span> <span class=\"meta\">{H(When(a.CreatedAt))}</span> ");
                if (a.ReversedHow is { } how)
                    sb.Append($"<span class=\"badge muted\">{H(how switch { "stopped" => "Stopped", "retracted" => "Retracted", _ => "Undone" })}{(a.ReversedByName is { } by ? " by " + H(by) : "")}</span>");
                else if (reply is { State: "released", MessageId: { } messageId })
                    sb.Append(await RetractPartAsync(http, key, tenantId, number, messageId, why));
                else if (reply is { State: "stopped" or "failed" })
                    sb.Append($"<span class=\"badge muted\">{H(reply.State == "stopped" ? "Stopped" + (reply.StoppedByName is { } s ? " by " + s : "") : "Not sent: " + reply.Outcome)}</span>");
                else if (reply is not { State: "held" })
                    sb.Append($"""
                        <form class="inline" method="post" data-api="POST /api/helpdesk/tenants/{H(key)}/staff/agent/actions/{a.Id}/reverse" data-after="reload">
                          <button class="button small ghost" type="submit"{why}>Undo</button>{Desk.Refusal}</form>
                        """);
                sb.Append("</li>");
            }
            sb.Append("</ul></div>");
        }
        return sb.ToString();
    }

    /// <summary>Retract for a delivered agent reply: the dialog's words before the button; after, how its Discord copy went.</summary>
    private static async Task<string> RetractPartAsync(HttpContext http, string key, Guid tenantId, long number, Guid messageId, string why)
    {
        var page = await http.RequestServices.GetRequiredService<ISupportTicketStore>().GetMessagesAsync(tenantId, number, publicOnly: false, null, 200, http.RequestAborted);
        if (page.Messages.FirstOrDefault(m => m.Id == messageId) is not { } message) return "";
        if (message.RetractedAt is { } at)
        {
            var discord = await Agents(http).RetractDeliveriesAsync(tenantId, messageId, http.RequestAborted);
            var side = discord.Count == 0 ? "" : discord.All(d => d.State == "delivered") ? " · its Discord copy was deleted"
                : discord.Any(d => d.State == "failed") ? " · the Discord side couldn't be changed: " + DiscordWhy(discord.First(d => d.State == "failed").LastError)
                : " · the bot is deleting its Discord copy";
            return $"<span class=\"badge muted\">Retracted {H(When(at))}{H(side)}</span>";
        }
        return $"""
            <details class="retract"><summary>Retract…</summary>
              <form method="post" data-api="POST /api/helpdesk/tenants/{H(key)}/staff/tickets/{number}/messages/{messageId:D}/retract" data-after="reload">
                <p>This reply has gone out. The requester may already have read it, seen a notification preview or downloaded it:
                  retracting can't take that back. It replaces the reply with "A reply was retracted" for both sides, and the bot
                  deletes its Discord message.</p>
                <label class="inline"><input type="checkbox" name="confirm" value="true" required> I understand it may have been read</label>
                <div class="row end">{Desk.Refusal}<button class="button primary" type="submit"{why}>Retract</button></div>
              </form>
            </details>
            """;
    }

    private static string DiscordWhy(string? error) => error switch
    {
        "unbound" or "channel_gone" or "channel_deleted" => "the ticket's channel is gone",
        "payload_unreadable" => "this bot can't retract yet (update the bot)",
        "forbidden" or "missing_access" => "the bot lost access to the channel",
        null or "" => "no reason given",
        _ => error,
    };

    private static string Describe(AgentAction a, AgentHeldReply? reply) => a.Kind switch
    {
        "note" => "wrote an internal note",
        "reply" => reply?.State switch
        {
            "held" => "sent a reply (on hold)",
            "released" => "sent a reply",
            "stopped" => "sent a reply, stopped before it went",
            _ => "sent a reply",
        },
        "ask_reporter" => $"asked request #{a.RequestNumber}'s reporter a question",
        "close" => "closed the ticket",
        "reopen" => "reopened the ticket",
        "file_request" => $"filed request #{a.RequestNumber}",
        "triage_request" => $"triaged request #{a.RequestNumber}",
        _ => "changed " + FieldChanges(a),
    } + (a.ApprovalId is not null ? " (approved by a person)" : "");

    private static string FieldChanges(AgentAction a)
    {
        var before = JsonNode.Parse(a.BeforeJson)?.AsObject() ?? [];
        var after = JsonNode.Parse(a.AfterJson)?.AsObject() ?? [];
        var parts = new List<string>();
        foreach (var (k, label) in new[] { ("status", "status"), ("priority", "priority"), ("category_id", "category"), ("tags", "tags"), ("assignee_identity_id", "assignee") })
        {
            var b = before[k]?.ToJsonString();
            var x = after[k]?.ToJsonString();
            if (b != x) parts.Add(k is "status" or "priority" ? $"{label} {before[k]} → {after[k]}" : label);
        }
        return parts.Count == 0 ? "nothing" : string.Join(", ", parts);
    }

    /// <summary>The ticket's tags, for staff to set (agents suggest them).</summary>
    public static async Task<string> TagsCardAsync(HttpContext http, string key, Guid tenantId, long number, bool canAct)
    {
        var tags = (await Agents(http).TagsAsync(tenantId, [number], http.RequestAborted)).GetValueOrDefault(number) ?? [];
        var why = canAct ? "" : " disabled title=\"You can read tickets here but not change them.\"";
        return $"""
            <form class="card fields" method="post" data-api="PUT /api/helpdesk/tenants/{H(key)}/staff/tickets/{number}/tags" data-after="reload">
              <label>Tags<input name="tags" maxlength="400" value="{H(string.Join(", ", tags))}" placeholder="billing, bug"></label>
              <p class="meta">Separated by commas: up to 10, each up to 32 letters, digits, - and _.</p>
              <div class="row end">{Desk.Refusal}<button class="button" type="submit"{why}>Save tags</button></div>
            </form>
            """;
    }

    // ===================================================================================================== the Approvals page

    private static async Task<IResult> ApprovalsPage(HttpContext http, string key, IConfiguration c, PersonSettler settler, SupportCommunityStore communities,
        TenantCapabilities capabilities, ISupportTicketStore tickets, SupportAgentStore agents)
    {
        var (person, refused) = await ConsolePages.SettleAsync(http, settler, key, SupportAudience.Staff);
        if (person is null) return refused!;
        var ct = http.RequestAborted;
        var canAct = person.Capabilities?.Grants(SupportCapabilities.TicketAct) == true;
        var why = canAct ? "" : " disabled title=\"You can read tickets here but not change them.\"";
        var waiting = await agents.ApprovalsAsync(person.Tenant.Id, "waiting", null, null, 100, ct);
        var decided = (await agents.ApprovalsAsync(person.Tenant.Id, null, null, null, 30, ct)).Where(a => a.State != "waiting").ToArray();

        var sb = new StringBuilder();
        foreach (var a in waiting.OrderBy(a => a.Number))
        {
            // What the requester wrote since the agent asked: shown here, and the approval names the last one seen, so a
            // newer message stops it applying silently.
            long seen = a.PinnedSeq ?? 0;
            var since = new StringBuilder();
            if (a.TicketNumber is { } n)
            {
                var page = await tickets.GetMessagesAsync(person.Tenant.Id, n, publicOnly: true, null, 50, ct);
                seen = Math.Max(seen, page.Messages.Count == 0 ? 0 : page.Messages.Max(m => m.Seq));
                foreach (var m in page.Messages.Where(m => m.Seq > (a.PinnedSeq ?? 0) && m.AuthorRole is MessageAuthorRole.Requester or MessageAuthorRole.Participant)
                             .OrderBy(m => m.Seq))
                    since.Append($"<blockquote class=\"since\">{H(m.Content)}</blockquote>");
            }
            var target = a.TicketNumber is { } t ? $"<a href=\"/c/{H(key)}/inbox/{t}\">#{t} {H(a.TicketSubject)}</a>"
                : a.RequestNumber is { } r ? $"<a href=\"/c/{H(key)}/triage/{r}\">request #{r}</a>" : "a new request";
            sb.Append($"""
                <li class="card approval" id="t{a.TicketNumber}">
                  <p><strong>#{a.Number}</strong> {H(a.AgentName)} <span class="badge muted">AI</span> asks to {H(Verb(a.Action))} · {target}</p>
                  <p class="meta">Why it waits: {H(a.Why)}. Asked {H(When(a.CreatedAt))}.</p>
                  {Change(a)}
                  {(since.Length > 0 ? $"<div class=\"warn-card card\"><p><strong>The requester wrote since the agent asked:</strong></p>{since}<p class=\"meta\">Read it before you approve: the change is exactly the one above.</p></div>" : "")}
                  <form class="row" method="post" data-api="POST /api/helpdesk/tenants/{H(key)}/staff/agent/approvals/{a.Number}/approve" data-after="reload">
                    <input type="hidden" name="seenSeq" value="{seen}">
                    <button class="button primary" type="submit"{why}>Approve</button>{Desk.Refusal}
                  </form>
                  <form class="row" method="post" data-api="POST /api/helpdesk/tenants/{H(key)}/staff/agent/approvals/{a.Number}/decline" data-after="reload">
                    <input name="note" maxlength="2000" aria-label="Why not (the agent reads it)" placeholder="Why not (the agent reads it)">
                    <button class="button" type="submit"{why}>Decline</button>{Desk.Refusal}
                  </form>
                </li>
                """);
        }
        var history = string.Concat(decided.Select(a =>
            $"<li>#{a.Number} {H(a.AgentName)}: {H(Verb(a.Action))} <span class=\"badge muted\">{H(Desk.Cap(a.State))}</span> {H(a.Outcome is { } o ? "(" + o.Replace('_', ' ') + ")" : "")} <span class=\"meta\">{(a.DecidedByName is { } by ? H(by) + ", " : "")}{H(a.DecidedAt is { } d ? When(d) : "")}</span></li>"));
        return await ConsolePages.DeskPageAsync(http, c, person, communities, capabilities, "Approvals", $"""
            <div class="page-head"><h1>Approvals</h1><p class="meta">What connected AI agents asked to do above their level. Nothing applies until a person approves.</p></div>
            {(waiting.Count == 0 ? "<p class=\"card meta\">Nothing is waiting.</p>" : $"<ul class=\"plain-list\">{sb}</ul>")}
            {(decided.Length == 0 ? "" : $"<div class=\"card\"><h2>Decided</h2><ul class=\"plain-list\">{history}</ul></div>")}
            """);
    }

    private static string Verb(string action) => action switch
    {
        "reply" => "send a reply",
        "ticket_fields" => "change the ticket",
        "close" => "close the ticket",
        "reopen" => "reopen the ticket",
        "retract" => "retract its reply",
        "file_request" => "file a request",
        "triage_request" => "triage a request",
        "ask_reporter" => "ask a reporter",
        _ => action,
    };

    /// <summary>The exact change, as it will apply.</summary>
    private static string Change(AgentApproval a)
    {
        var p = a.Payload;
        string? S(string k) => p[k] is JsonValue v && v.TryGetValue<string>(out var s) ? s : p[k]?.ToJsonString();
        return a.Action switch
        {
            "reply" or "ask_reporter" => $"<blockquote>{H(S("content"))}</blockquote>"
                + (S("set_status") is { } st ? $"<p class=\"meta\">Then marks the ticket {H(st)}.</p>" : "")
                + "<p class=\"meta\">Approved, it waits out the send hold (with Stop), then goes with its AI label.</p>",
            "retract" => "<p>Retract its delivered reply: it may already have been read; both sides then see \"A reply was retracted\".</p>",
            "file_request" => $"<p>{H(S("kind"))}: <strong>{H(S("title"))}</strong>{(S("for_ticket") is { } ft ? $" for ticket #{H(ft)}'s requester" : "")}</p>"
                + (S("summary") is { } sm ? $"<blockquote>{H(sm)}</blockquote>" : ""),
            _ => "<ul class=\"plain-list\">" + string.Concat(p.Where(kv => kv.Key is not ("ticket" or "request")).Select(kv =>
                $"<li>{H(kv.Key.Replace('_', ' '))}: {H(kv.Value is JsonValue v && v.TryGetValue<string>(out var s) ? s : kv.Value?.ToJsonString() ?? "none")}</li>")) + "</ul>",
        };
    }

    private static string When(DateTimeOffset at) => at.UtcDateTime.ToString("d MMM yyyy, HH:mm:ss 'UTC'", System.Globalization.CultureInfo.InvariantCulture);
}
