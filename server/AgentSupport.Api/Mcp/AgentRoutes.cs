using AgentKit.McpOAuth;
using AgentSupport.Api.Auth;
using AgentSupport.Api.Fanout;
using AgentSupport.Api.Http;
using AgentSupport.Api.Standalone;
using AgentSupport.Core.Agents;
using AgentSupport.Core.Authorization;
using AgentSupport.Core.Persistence;
using AgentSupport.Core.Standalone;
using AgentSupport.Core.Tenants;
using AgentSupport.Core.Tickets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace AgentSupport.Api.Mcp;

/// <summary>
/// The people's side of the MCP door: what only a person does, never a tool.
/// <list type="bullet">
/// <item>Staff (<c>…/staff/agent/…</c>, ticket.act to write): approve or decline an approval request, Stop a held reply,
/// retract an agent's message, reverse an agent's action, set a ticket's tags.</item>
/// <item>The requester: "Talk to a person" on their own ticket.</item>
/// <item>A community's managers (<c>/api/communities/{key}/agents</c>): a connection's level (Full only with its plain-words
/// confirmation), its Read internal notes switch, revoking it; the send hold and where agents send on their own.</item>
/// </list>
/// Every route is keyed by (tenant, id): another community's request, reply or action is "not found".
/// </summary>
public static class AgentRoutes
{
    public static IEndpointRouteBuilder MapAgentRoutes(this IEndpointRouteBuilder app)
    {
        var staff = app.MapGroup(PersonGate.BrowserPrefix + "/tenants/{tenantKey}/staff")
            .ForAudience(SupportAudience.Staff)
            .AddEndpointFilter(ApiResults.RefusalFilter)
            .AddEndpointFilter(SentenceFilter);
        staff.MapPost("/agent/approvals/{number:long}/approve", Approve);
        staff.MapPost("/agent/approvals/{number:long}/decline", Decline);
        staff.MapPost("/agent/replies/{replyId:guid}/stop", Stop);
        staff.MapPost("/agent/actions/{actionId:long}/reverse", Reverse);
        staff.MapPost("/tickets/{number:long}/messages/{messageId:guid}/retract", Retract);
        staff.MapPut("/tickets/{number:long}/tags", SetTags);

        var me = app.MapGroup(PersonGate.BrowserPrefix + "/tenants/{tenantKey}/me")
            .ForAudience(SupportAudience.Requester)
            .AddEndpointFilter(ApiResults.RefusalFilter)
            .AddEndpointFilter(SentenceFilter);
        me.MapPost("/tickets/{number:long}/person", AskForPerson);

        var community = app.MapGroup("/api/communities/{key}").AddEndpointFilter(StandaloneSignIn.RequireSessionAsync)
            .AddEndpointFilter(ApiResults.RefusalFilter).AddEndpointFilter(SentenceFilter);
        community.MapPatch("/agents/{connectionId:guid}", SetConnection);
        community.MapDelete("/agents/{connectionId:guid}", Revoke);
        community.MapPut("/agent-settings", SetSettings);
        return app;
    }

    /// <summary>
    /// The door's refusals in words a person reads: the database's own sentence (its DETAIL) doesn't reach the page, since
    /// the driver withholds it, so each code the door's functions raise is said here. Anything else passes on unchanged.
    /// </summary>
    private static async ValueTask<object?> SentenceFilter(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        try
        {
            return await next(context);
        }
        catch (SupportRefusalException refusal) when (Sentence(refusal.DatabaseCode) is { } sentence)
        {
            return ApiResults.Error(refusal.Status, refusal.Code, sentence);
        }
    }

    internal static string? Sentence(string code) => code switch
    {
        "full_needs_confirmation" => AgentLevels.FullConfirmation + " Tick the box to confirm.",
        "level_invalid" => "A level is Propose, Reply or Full.",
        "hold_invalid" => "The hold is 0 to 600 seconds.",
        "category_invalid" => "That category isn't this community's.",
        "requester_wrote_since" => "The requester wrote since the agent asked. Read it first; the page now shows it.",
        "approval_decided" => "Someone decided this request already.",
        "already_reversed" => "This was undone already.",
        "changed_since" => "The ticket changed since the agent's change, so Undo would overwrite someone. Set it by hand.",
        "reply_delivered" => "It has gone out: retract it instead, which says it may have been read.",
        "reply_not_sent" => "It never went out: there is nothing to undo.",
        "not_reversible" => "This can't be undone here.",
        "not_retractable" => "Only an AI agent's message can be retracted; a person's words are theirs.",
        "tags_invalid" => "Up to 10 tags, each up to 32 letters, digits, - and _.",
        "ticket_closed" => "The ticket is closed.",
        "ticket_redacted" => "The ticket's requester was erased: nothing more goes to them.",
        "request_changed_since" => "The request changed since the agent's change, so Undo would overwrite someone. Set it by hand.",
        _ => null,
    };

    public sealed record DecisionBody(string State, string Action, string? Outcome, long? Ticket, string? Message);

    private static Guid? Account(PersonContext person) => Guid.TryParse(person.Caller.Subject, out var a) ? a : null;

    /// <summary>A whole number sent as a JSON number or as a form's string.</summary>
    private static long? LooseLong(JsonBody body, string name) => body.Element(name) switch
    {
        null => null,
        { ValueKind: System.Text.Json.JsonValueKind.Number } n when n.TryGetInt64(out var v) => v,
        { ValueKind: System.Text.Json.JsonValueKind.String } t when t.GetString() is { Length: 0 } => null,
        { ValueKind: System.Text.Json.JsonValueKind.String } t when long.TryParse(t.GetString(), System.Globalization.NumberStyles.AllowLeadingSign,
            System.Globalization.CultureInfo.InvariantCulture, out var v) => v,
        _ => throw new BadBodyException($"'{name}' must be a whole number."),
    };

    /// <summary>true / false sent as JSON or as a form's "true" / "false".</summary>
    private static bool? LooseBool(JsonBody body, string name) => body.Element(name) switch
    {
        null => null,
        { ValueKind: System.Text.Json.JsonValueKind.True } => true,
        { ValueKind: System.Text.Json.JsonValueKind.False } => false,
        { ValueKind: System.Text.Json.JsonValueKind.String } t when t.GetString() is "true" or "false" => t.GetString() == "true",
        _ => throw new BadBodyException($"'{name}' must be true or false."),
    };

    private static async Task<IResult> Approve(HttpContext http, long number, SupportAgentStore agents, AgentDesk desk)
    {
        var person = http.Person();
        var body = await JsonBody.ReadAsync(http.Request, emptyAllowed: true, "seenSeq", "note");
        var seen = LooseLong(body, "seenSeq");
        var decision = await agents.DecideAsync(person.Tenant.Id, number, Account(person) ?? Guid.Empty, person.Caller.IdentityId, approve: true,
            seen, body.String("note", 2000), http.RequestAborted);
        if (decision.Applied is { } applied) await desk.AfterAppliedAsync(person.Tenant.Id, applied, http.RequestAborted);
        return ApiResults.Ok(new DecisionBody(decision.State, decision.Action, decision.Outcome, decision.TicketNumber, decision.State switch
        {
            "approved" when decision.Applied?.ReplyId is not null => "Approved: the reply waits out the send hold, then goes with its AI label.",
            "approved" => "Approved and applied.",
            "stale" => decision.Outcome switch
            {
                "ticket_closed" => "The ticket closed since the agent asked, so nothing applied.",
                "ticket_moved" => "The ticket moved to another category since the agent asked, so nothing applied.",
                "request_moved" => "The request changed since the agent asked, so nothing applied.",
                "connection_revoked" => "The agent's connection was revoked, so nothing applied.",
                "connector_left" => "The person who connected the agent no longer manages the community, so nothing applied.",
                _ => "Something changed since the agent asked, so nothing applied.",
            },
            _ => null,
        }));
    }

    private static async Task<IResult> Decline(HttpContext http, long number, SupportAgentStore agents)
    {
        var person = http.Person();
        var body = await JsonBody.ReadAsync(http.Request, emptyAllowed: true, "note");
        var decision = await agents.DecideAsync(person.Tenant.Id, number, Account(person) ?? Guid.Empty, person.Caller.IdentityId, approve: false,
            null, body.String("note", 2000), http.RequestAborted);
        return ApiResults.Ok(new DecisionBody(decision.State, decision.Action, null, decision.TicketNumber, "Declined. Nothing changed."));
    }

    public sealed record StopBody(string State, string Message);

    /// <summary>Stop: never delivered, on any surface; or, if the hold had ended, the reply had gone (one outcome).</summary>
    private static async Task<IResult> Stop(HttpContext http, Guid replyId, SupportAgentStore agents)
    {
        var person = http.Person();
        var state = await agents.StopAsync(person.Tenant.Id, replyId, person.Caller.IdentityId, Account(person), http.RequestAborted);
        return state == "stopped"
            ? ApiResults.Ok(new StopBody(state, "Stopped: it was never delivered and stays here as a draft."))
            : ApiResults.Error(StatusCodes.Status409Conflict, state == "released" ? "reply_sent" : "reply_ended",
                state == "released" ? "Too late: the hold had ended and the reply went out. You can retract it." : "It had already ended: " + state + ".");
    }

    public sealed record ReverseBody(string How, long? Ticket);

    private static async Task<IResult> Reverse(HttpContext http, long actionId, SupportAgentStore agents, ISupportTicketStore tickets, SupportFanOut fanOut)
    {
        var person = http.Person();
        var result = await agents.ReverseAsync(person.Tenant.Id, actionId, person.Caller.IdentityId, Account(person), http.RequestAborted);
        if (result.TicketNumber is { } number && await tickets.GetAsync(person.Tenant.Id, number, http.RequestAborted) is { } after)
        {
            if (result.StatusChanged) await fanOut.StatusChangedAsync(person.Tenant.Id, after, FanOutActor.Staff);
            else await fanOut.StaffChangeAsync(person.Tenant.Id, after);
        }
        return ApiResults.Ok(new ReverseBody(result.How, result.TicketNumber));
    }

    public sealed record RetractBody(bool Retracted, int DiscordCopies, int InFlight, string Message);

    /// <summary>
    /// Retract an agent's message, after the dialog that says it may already have been read (<c>confirm</c>: true). The
    /// tombstone applies on every surface at once; the bot deletes the Discord copy (the console shows how that went).
    /// </summary>
    private static async Task<IResult> Retract(HttpContext http, long number, Guid messageId, SupportAgentStore agents)
    {
        var person = http.Person();
        var body = await JsonBody.ReadAsync(http.Request, emptyAllowed: false, "confirm");
        if (LooseBool(body, "confirm") != true)
            return ApiResults.Error(StatusCodes.Status409Conflict, "confirm_retract",
                "The requester may already have read it, seen a notification or downloaded it. Retracting replaces it with \"A reply was retracted\" everywhere; confirm to go on.");
        var (retracted, copies, inFlight) = await agents.RetractAsync(person.Tenant.Id, number, messageId, person.Caller.IdentityId, http.RequestAborted);
        return ApiResults.Ok(new RetractBody(retracted, copies, inFlight, !retracted ? "It was retracted already."
            : inFlight > 0 ? "Retracted. Its Discord copy was being posted as you retracted it: if it appeared, delete it in Discord."
            : copies > 0 ? "Retracted. The bot deletes its Discord copy; this page shows when it has." : "Retracted."));
    }

    public sealed record TagsBody(IReadOnlyList<string> Tags);

    private static async Task<IResult> SetTags(HttpContext http, long number, SupportAgentStore agents, ISupportTicketStore tickets, SupportFanOut fanOut)
    {
        var person = http.Person();
        var body = await JsonBody.ReadAsync(http.Request, emptyAllowed: false, "tags");
        // A list, or (from the console's field) the tags separated by commas.
        var tags = body.Element("tags") is { ValueKind: System.Text.Json.JsonValueKind.Array }
            ? body.Strings("tags", 20, 64)!.ToArray()
            : (body.String("tags", 400) ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var (result, changed) = await agents.SetTagsAsync(person.Tenant.Id, number, person.Caller.IdentityId, tags, http.RequestAborted);
        if (changed && await tickets.GetAsync(person.Tenant.Id, number, http.RequestAborted) is { } after) await fanOut.StaffChangeAsync(person.Tenant.Id, after);
        return ApiResults.Ok(new TagsBody(result));
    }

    public sealed record PersonBody(bool Asked, string Message);

    /// <summary>"Talk to a person": staff see it, and agents stop sending on the ticket until a person replies.</summary>
    private static async Task<IResult> AskForPerson(HttpContext http, long number, SupportAgentStore agents)
    {
        var person = http.Person();
        var asked = await agents.RequestPersonAsync(person.Tenant.Id, number, person.Caller.IdentityId, http.RequestAborted);
        return ApiResults.Ok(new PersonBody(asked, "A person from the team will reply. The AI won't answer this ticket until they have."));
    }

    // ===== Managers =====

    public sealed record ConnectionBody(string Level);

    private static async Task<IResult> SetConnection(HttpContext http, string key, Guid connectionId, ISupportTenantStore tenants, SupportAgentStore agents)
    {
        if (await tenants.GetByKeyAsync(key, http.RequestAborted) is not { Kind: SupportTenantKind.Community } tenant) return ApiResults.NotFound();
        var body = await JsonBody.ReadAsync(http.Request, emptyAllowed: false, "level", "confirmFull", "readNotes", "label");
        var level = body.String("level", 16);
        if (level is not null && !AgentLevels.IsLevel(level)) throw new BadBodyException("'level' is propose, reply or full.");
        var setReadNotes = body.Has("readNotes");
        var readNotes = setReadNotes ? LooseBool(body, "readNotes") : null;
        var now = await agents.SetConnectionAsync(tenant.Id, StandaloneSignIn.Current(http).AccountId, connectionId, level,
            LooseBool(body, "confirmFull") == true, readNotes, setReadNotes, body.String("label", 100), http.RequestAborted);
        return ApiResults.Ok(new ConnectionBody(now));
    }

    private static async Task<IResult> Revoke(HttpContext http, string key, Guid connectionId, ISupportTenantStore tenants, SupportAgentStore agents,
        IMcpOAuthGrants grants)
    {
        if (await tenants.GetByKeyAsync(key, http.RequestAborted) is not { Kind: SupportTenantKind.Community } tenant) return ApiResults.NotFound();
        var authorization = await agents.RevokeAsync(tenant.Id, StandaloneSignIn.Current(http).AccountId, connectionId, http.RequestAborted);
        // The connection first (the gate reads it on every call), then the grant and its tokens, so it can't refresh back in.
        await grants.RevokeAsync(authorization, CancellationToken.None);
        return Results.NoContent();
    }

    private static async Task<IResult> SetSettings(HttpContext http, string key, ISupportTenantStore tenants, SupportAgentStore agents)
    {
        if (await tenants.GetByKeyAsync(key, http.RequestAborted) is not { Kind: SupportTenantKind.Community } tenant) return ApiResults.NotFound();
        var body = await JsonBody.ReadAsync(http.Request, emptyAllowed: false, "holdSeconds", "everyCategory", "categoryIds");
        int? hold = LooseLong(body, "holdSeconds") is { } l ? (int)Math.Clamp(l, -1, 100_000) : null;
        var setCategories = body.Has("everyCategory") || body.Has("categoryIds");
        IReadOnlyList<Guid>? ids = null;
        if (setCategories && LooseBool(body, "everyCategory") != true)
            ids = body.Element("categoryIds") is { ValueKind: System.Text.Json.JsonValueKind.String } one
                ? (Guid.TryParseExact(one.GetString(), "D", out var single) ? [single] : throw new BadBodyException("'categoryIds' must be a list of ids."))
                : body.Guids("categoryIds", 100) ?? [];
        await agents.SetSettingsAsync(tenant.Id, StandaloneSignIn.Current(http).AccountId, hold, setCategories, ids, http.RequestAborted);
        return Results.NoContent();
    }
}
