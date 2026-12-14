using AgentSupport.Client;
using AgentSupport.Core.Authorization;
using AgentSupport.Core.Lifecycle;
using AgentSupport.Core.Persistence;
using AgentSupport.Core.Projection;
using AgentSupport.Core.Tickets;
using AgentSupport.Core.Standalone;
using AgentSupport.Core.Tenants;
using AgentSupport.Api.Adapter;
using AgentSupport.Api.Auth;
using AgentSupport.Api.Fanout;
using AgentSupport.Api.Http;
using AgentSupport.Api.Storage;
using AgentSupport.Api.Wire;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace AgentSupport.Api.Routes;

/// <summary>
/// the staff routes (audience <c>staff</c>): <c>ticket.view</c> to read (an answer up to 30 s old), <c>ticket.act</c>
/// to write (asked of the adapter fresh, every time:). The person gate settles both before a route runs; a
/// View-only staffer's write is 403 <c>missing_capability</c>. There is no lead override in phase 1 (one queue).
/// </summary>
public static class StaffRoutes
{
    public const int MaxBulk = 100;

    public static IEndpointRouteBuilder MapStaffRoutes(this IEndpointRouteBuilder app)
    {
        var staff = app.MapGroup(PersonGate.BrowserPrefix + "/tenants/{tenantKey}/staff")
            .ForAudience(SupportAudience.Staff)
            .AddEndpointFilter(ApiResults.RefusalFilter);

        staff.MapGet("/tickets", List);
        staff.MapGet("/tickets/{number:long}", Get);
        staff.MapGet("/tickets/{number:long}/messages", Messages);
        staff.MapPost("/tickets/{number:long}/messages", Send);
        staff.MapPatch("/tickets/{number:long}", Update);
        staff.MapPost("/tickets/{number:long}/assign", Assign);
        staff.MapPost("/tickets/{number:long}/reopen", Reopen);
        staff.MapPost("/tickets/{number:long}/reopen-request/decline", Decline);
        staff.MapPost("/tickets/bulk", Bulk);
        staff.MapGet("/members", Members);
        staff.MapGet("/stream", StaffStream.RunAsync);
        staff.MapGet("/requesters/{identityId:guid}/tickets", RequesterHistory);
        staff.MapGet("/categories", Categories);
        staff.MapPost("/categories", CreateCategory);
        staff.MapPatch("/categories/{categoryId:guid}", UpdateCategory);
        staff.MapPost("/categories/{categoryId:guid}/deactivate", DeactivateCategory);
        staff.MapPost("/tickets/{number:long}/uploads", Upload);
        staff.MapGet("/tickets/{number:long}/attachments/{attachmentId:guid}/download", Download);
        staff.MapGet("/summary", Summary);
        return app;
    }

    private static async Task<IResult> List(HttpContext http, ISupportTicketStore tickets, TicketViews views)
    {
        var person = http.Person();
        var q = http.Request.Query;
        var (status, cursor, limit) = RequesterRoutes.ListQuery(http.Request);
        var query = new StaffTicketQuery
        {
            Status = status,
            Cursor = cursor,
            Limit = limit,
            Priority = q["priority"].ToString() is { Length: > 0 } p
                ? SupportVocabulary.IsPriority(p) ? p : throw new BadBodyException("'priority' isn't a priority.")
                : null,
            CategoryId = q["categoryId"].ToString() is { Length: > 0 } c
                ? Guid.TryParseExact(c, "D", out var category) ? category : throw new BadBodyException("'categoryId' must be an id.")
                : null,
            Query = q["q"].ToString() is { Length: > 0 } text ? text[..Math.Min(text.Length, 200)] : null,
            Origin = q["origin"].ToString() is { Length: > 0 } o
                ? o is "web" or "discord" ? o : throw new BadBodyException("'origin' is web or discord.")
                : null,
            ReopenRequested = q["reopenRequested"].ToString() is { Length: > 0 } r
                ? bool.TryParse(r, out var reopen) ? reopen : throw new BadBodyException("'reopenRequested' is true or false.")
                : null,
            Sort = q["sort"].ToString() switch
            {
                "" or "updated" => TicketSort.Updated,
                "created" => TicketSort.Created,
                "priority" => TicketSort.Priority,
                _ => throw new BadBodyException("'sort' is updated, created or priority."),
            },
        };
        query = q["assignee"].ToString() switch
        {
            "" => query,
            "me" => query with { AssigneeIdentityId = person.Caller.IdentityId },
            "none" => query with { UnassignedOnly = true },
            var id when Guid.TryParseExact(id, "D", out var assignee) => query with { AssigneeIdentityId = assignee },
            _ => throw new BadBodyException("'assignee' is me, none or an id."),
        };

        return ApiResults.Ok(await views.StaffListAsync(person, query, http.RequestAborted));
    }

    private static async Task<IResult> Get(HttpContext http, long number, TicketViews views) =>
        await views.StaffTicketAsync(http.Person(), number, http.RequestAborted) is { } ticket ? ApiResults.Ok(ticket) : ApiResults.NotFound();

    private static async Task<IResult> Messages(HttpContext http, long number, TicketViews views)
    {
        var (before, limit) = RequesterRoutes.WindowQuery(http.Request);
        return await views.MessagesAsync(http.Person(), number, before, limit, http.RequestAborted) is { } page ? ApiResults.Ok(page) : ApiResults.NotFound();
    }

    private static async Task<IResult> Send(
        HttpContext http, long number, ISupportTicketStore tickets, AttachmentPipeline attachments, TicketViews views, SupportFanOut fanOut)
    {
        var person = http.Person();
        var body = await JsonBody.ReadAsync(http.Request, emptyAllowed: false, "content", "visibility", "staffMasked", "setWaiting", "uploadIds", "clientMessageId");
        var ticket = await tickets.GetAsync(person.Tenant.Id, number, http.RequestAborted);
        if (ticket is null) return ApiResults.NotFound();

        var visibility = body.RequiredString("visibility", 16) switch
        {
            "public" => MessageVisibility.Public,
            "internal" => MessageVisibility.Internal,
            _ => throw new BadBodyException("'visibility' is public or internal."),
        };
        return await MessageSender.SendAsync(http, person, ticket, body, new NewSupportMessage
        {
            AuthorIdentityId = person.Caller.IdentityId,
            AuthorRole = MessageAuthorRole.Staff,
            Visibility = visibility,
            StaffMasked = body.Bool("staffMasked") ?? false,
            // Today's admin composer: a public reply sets waiting unless the box is unticked; a note never moves status.
            SetWaiting = visibility == MessageVisibility.Public && (body.Bool("setWaiting") ?? true),
            Content = body.String("content", RequesterRoutes.MaxContent) ?? "",
            Origin = "web",
            ClientMessageId = body.RequiredString("clientMessageId", 128),
        }, FanOutActor.Staff, tickets, attachments, views, fanOut);
    }

    private static async Task<IResult> Update(HttpContext http, long number, ISupportTicketStore tickets, TicketViews views, SupportFanOut fanOut)
    {
        var person = http.Person();
        var body = await JsonBody.ReadAsync(http.Request, emptyAllowed: false, "status", "priority", "categoryId");
        var ticket = await tickets.GetAsync(person.Tenant.Id, number, http.RequestAborted);
        if (ticket is null) return ApiResults.NotFound();

        TicketStatus? status = body.String("status", 16) is { } s
            ? SupportVocabulary.TryParseStatus(s, out var parsed) ? parsed : throw new BadBodyException("'status' isn't a ticket status.")
            : null;
        if (status is { } to && to != ticket.Status
            && TicketStateMachine.Apply(TicketLifecycle.From(ticket), new LifecycleAction.SetStatus(to)) is LifecycleOutcome.Refused refused)
            return ApiResults.Refused(refused);
        var priority = body.String("priority", 16);
        if (priority is not null) TicketEdits.PriorityChange(ticket.Priority, priority);

        // Three states: absent = keep, null = clear, an id = set.
        if (body.Has("categoryId"))
            await tickets.SetCategoryAsync(person.Tenant.Id, number, person.Caller.IdentityId, body.Guid("categoryId"), cancellationToken: http.RequestAborted);
        if (priority is not null)
            await tickets.SetPriorityAsync(person.Tenant.Id, number, person.Caller.IdentityId, priority, cancellationToken: http.RequestAborted);
        var statusChanged = status is { } target
            && (await tickets.SetStatusAsync(person.Tenant.Id, number, person.Caller.IdentityId, StatusActor.Staff, target, cancellationToken: http.RequestAborted)).Changed;

        if (await tickets.GetAsync(person.Tenant.Id, number, http.RequestAborted) is { } after)
        {
            if (statusChanged) await fanOut.StatusChangedAsync(person.Tenant.Id, after, FanOutActor.Staff);
            else await fanOut.StaffChangeAsync(person.Tenant.Id, after);
        }
        return await StaffTicket(views, person, number, http);
    }

    private static async Task<IResult> Assign(
        HttpContext http, long number, ISupportTicketStore tickets, ISupportIdentityStore identities, TenantCapabilities capabilities,
        TicketViews views, SupportFanOut fanOut)
    {
        var person = http.Person();
        var body = await JsonBody.ReadAsync(http.Request, emptyAllowed: false, "assignee");
        if (!body.Has("assignee")) throw new BadBodyException("'assignee' is required (me, an id, or null).");
        var ticket = await tickets.GetAsync(person.Tenant.Id, number, http.RequestAborted);
        if (ticket is null) return ApiResults.NotFound();

        Guid? assignee = body.IsNull("assignee") ? null : body.String("assignee", 64) switch
        {
            "me" => person.Caller.IdentityId,
            var id when Guid.TryParseExact(id, "D", out var other) => other,
            _ => throw new BadBodyException("'assignee' is me, an id, or null."),
        };

        if (assignee is { } target && await AssigneeRefusalAsync(person, target, identities, capabilities, http.RequestAborted) is { } notStaff)
            return notStaff;

        if (TicketStateMachine.Apply(TicketLifecycle.From(ticket), new LifecycleAction.Assign(assignee)) is LifecycleOutcome.Refused refused)
            return ApiResults.Refused(refused);
        var result = await tickets.AssignAsync(person.Tenant.Id, number, person.Caller.IdentityId, assignee, cancellationToken: http.RequestAborted);
        if (await tickets.GetAsync(person.Tenant.Id, number, http.RequestAborted) is { } after)
        {
            if (after.Status != ticket.Status) await fanOut.StatusChangedAsync(person.Tenant.Id, after, FanOutActor.Staff);
            else if (result.Changed || after.AssigneeIdentityId != ticket.AssigneeIdentityId) await fanOut.StaffChangeAsync(person.Tenant.Id, after);
        }
        return await StaffTicket(views, person, number, http);
    }

    /// <summary>
    /// Why <paramref name="target"/> can't be given work here, or null when they can: someone else is assignable only while
    /// they can act on tickets now (asked fresh, as every write is). A ticket's assignee and a request's alike.
    /// </summary>
    internal static async Task<IResult?> AssigneeRefusalAsync(PersonContext person, Guid target, ISupportIdentityStore identities,
        TenantCapabilities capabilities, CancellationToken cancellationToken)
    {
        if (target == person.Caller.IdentityId) return null;
        var name = (await identities.GetNamesAsync([target], cancellationToken)).GetValueOrDefault(target);
        if (name?.Subject is not { } sub) return ApiResults.Error(StatusCodes.Status409Conflict, HostCodes.AssigneeNotStaff);
        // Only a person of this tenant: another tenant's identity is never looked up here, so a community's account
        // is never asked of the adapter, nor the adapter's people of a community.
        if (person.Tenant.IdentityIssuer is not { } issuer || await identities.FindAsync(issuer, sub, cancellationToken) != target)
            return ApiResults.Error(StatusCodes.Status409Conflict, HostCodes.AssigneeNotStaff, "That person can't take tickets.");
        return await capabilities.GetAsync(person.Tenant, sub, AccessKind.Write, cancellationToken) switch
        {
            CapabilityLookup.Fresh { Snapshot: var snapshot } when snapshot.Grants(SupportCapabilities.TicketAct) => null,
            CapabilityLookup.Unavailable => ApiResults.Error(StatusCodes.Status503ServiceUnavailable, SupportErrorCodes.CapabilityCheckUnavailable),
            _ => ApiResults.Error(StatusCodes.Status409Conflict, HostCodes.AssigneeNotStaff, "That person can't take tickets."),
        };
    }

    private static async Task<IResult> Reopen(HttpContext http, long number, ISupportTicketStore tickets, TicketViews views, SupportFanOut fanOut)
    {
        var person = http.Person();
        var body = await JsonBody.ReadAsync(http.Request, emptyAllowed: false, "note");
        var note = body.String("note", 2000)?.Trim() ?? "";
        var ticket = await tickets.GetAsync(person.Tenant.Id, number, http.RequestAborted);
        if (ticket is null) return ApiResults.NotFound();
        if (TicketStateMachine.Apply(TicketLifecycle.From(ticket), new LifecycleAction.Reopen(note)) is LifecycleOutcome.Refused refused)
            return ApiResults.Refused(refused);

        await tickets.ReopenAsync(person.Tenant.Id, number, person.Caller.IdentityId, note, cancellationToken: http.RequestAborted);
        if (await tickets.GetAsync(person.Tenant.Id, number, http.RequestAborted) is { } after)
            await fanOut.StatusChangedAsync(person.Tenant.Id, after, FanOutActor.Staff);
        return await StaffTicket(views, person, number, http);
    }

    private static async Task<IResult> Decline(HttpContext http, long number, ISupportTicketStore tickets, TicketViews views, SupportFanOut fanOut)
    {
        var person = http.Person();
        var body = await JsonBody.ReadAsync(http.Request, emptyAllowed: false, "note");
        var note = body.String("note", 2000)?.Trim() ?? "";
        var ticket = await tickets.GetAsync(person.Tenant.Id, number, http.RequestAborted);
        if (ticket is null) return ApiResults.NotFound();
        if (TicketStateMachine.Apply(TicketLifecycle.From(ticket), new LifecycleAction.DeclineReopenRequest(note)) is LifecycleOutcome.Refused refused)
            return ApiResults.Refused(refused);

        await tickets.DeclineReopenAsync(person.Tenant.Id, number, person.Caller.IdentityId, note, cancellationToken: http.RequestAborted);
        if (await tickets.GetAsync(person.Tenant.Id, number, http.RequestAborted) is { } after)
            await fanOut.StaffChangeAsync(person.Tenant.Id, after);
        return await StaffTicket(views, person, number, http);
    }

    private static async Task<IResult> Bulk(HttpContext http, ISupportTicketStore tickets, SupportFanOut fanOut)
    {
        var person = http.Person();
        var body = await JsonBody.ReadAsync(http.Request, emptyAllowed: false, "numbers", "action");
        var numbers = body.Longs("numbers", MaxBulk) ?? throw new BadBodyException("'numbers' is required.");
        var action = body.RequiredString("action", 16) switch
        {
            "close" => BulkAction.Close,
            "resolve" => BulkAction.Resolve,
            _ => throw new BadBodyException("'action' is close or resolve."),
        };
        var to = action == BulkAction.Close ? TicketStatus.Closed : TicketStatus.Resolved;

        // the same rules per ticket, one refusal never stopping the rest.
        var results = new List<WireBulkItem>();
        foreach (var number in numbers.Distinct())
        {
            var ticket = await tickets.GetAsync(person.Tenant.Id, number, http.RequestAborted);
            if (ticket is null)
            {
                results.Add(new WireBulkItem(number, false, SupportErrorCodes.NotFound, null));
                continue;
            }
            if (TicketStateMachine.Apply(TicketLifecycle.From(ticket), new LifecycleAction.SetStatus(to)) is LifecycleOutcome.Refused refused)
            {
                results.Add(new WireBulkItem(number, false, refused.Code, ticket.Status.ToWire()));
                continue;
            }
            try
            {
                var outcome = await tickets.SetStatusAsync(person.Tenant.Id, number, person.Caller.IdentityId, StatusActor.Staff, to, cancellationToken: http.RequestAborted);
                results.Add(new WireBulkItem(number, true, null, outcome.Status.ToWire()));
                if (outcome.Changed && await tickets.GetAsync(person.Tenant.Id, number, http.RequestAborted) is { } after)
                    await fanOut.StatusChangedAsync(person.Tenant.Id, after, FanOutActor.Staff);
            }
            catch (SupportRefusalException refusal)
            {
                results.Add(new WireBulkItem(number, false, refusal.Code, null));
            }
        }
        return ApiResults.Ok(new WireBulkResult(results));
    }

    private static async Task<IResult> Members(
        HttpContext http, ITenantAdapter adapter, ISupportIdentityStore identities, SupportCommunityStore communities, TenantCapabilities capabilities) =>
        await MembersAsync(http.Person(), adapter, identities, communities, capabilities, http.RequestAborted) is { } members
            ? ApiResults.Ok<IReadOnlyList<WireStaffMember>>(members)
            : ApiResults.NotFound();

    /// <summary>Who can take tickets in the person's tenant, by name (the route's list and the console's assignee picker).</summary>
    internal static Task<IReadOnlyList<WireStaffMember>?> MembersAsync(
        PersonContext person, ITenantAdapter adapter, ISupportIdentityStore identities, SupportCommunityStore communities,
        TenantCapabilities capabilities, CancellationToken ct) =>
        MembersAsync(person.Tenant, adapter, identities, communities, capabilities, ct);

    /// <summary>Who can take tickets in <paramref name="tenant"/> (the MCP door's staff list too).</summary>
    internal static async Task<IReadOnlyList<WireStaffMember>?> MembersAsync(
        SupportTenant tenant, ITenantAdapter adapter, ISupportIdentityStore identities, SupportCommunityStore communities,
        TenantCapabilities capabilities, CancellationToken ct)
    {
        if (tenant.IdentityIssuer is not { } issuer) return null;
        // Who can take tickets: the adapter's list for the integrated tenant, the community's own staff for a community.
        IEnumerable<(string Sub, string? DisplayName)> staff;
        if (tenant.CapabilitySource == SupportCapabilitySource.Adapter)
        {
            staff = (await adapter.StaffMembersAsync(ct)).Members.Select(m => (m.Sub, m.DisplayName));
        }
        else
        {
            var roles = await capabilities.RolesAsync(tenant, ct);
            var everyone = await communities.MembersAsync(tenant.Id, ct);
            staff = everyone
                .Where(m => CommunityCapabilities.For(m, tenant.GuildId ?? 0, roles, isInstanceOwner: false).Grants(SupportCapabilities.TicketAct))
                .Select(m => (m.AccountId.ToString("D"), m.DisplayName));
        }
        var members = new List<WireStaffMember>();
        foreach (var (sub, displayName) in staff.Take(500))
        {
            var id = await identities.EnsureAsync(tenant.Id, issuer, sub, displayName, ct);
            members.Add(new WireStaffMember(WireText.Id(id), displayName ?? "Support staff"));
        }
        return members.OrderBy(m => m.DisplayName, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    private static async Task<IResult> RequesterHistory(HttpContext http, Guid identityId, ISupportTicketStore tickets, TicketViews views)
    {
        var person = http.Person();
        var page = await tickets.ListForStaffAsync(person.Tenant.Id, new StaffTicketQuery { RequesterIdentityId = identityId, Limit = SupportTicketStore.MaxListPage }, http.RequestAborted);
        var names = await views.FreshNamesAsync(person.Tenant, page.Names, http.RequestAborted);
        var counts = await tickets.CountsAsync(person.Tenant.Id, identityId, http.RequestAborted);
        return ApiResults.Ok(new WireRequesterHistory(
            page.Items.Select(row => BrowserWire.Summary(Audience.StaffSummary(row, names), row.Ticket.CreatedVia)).ToArray(),
            new WireRequesterStats(counts.Total, counts.Total - counts.Closed, counts.Closed)));
    }

    private static async Task<IResult> Categories(HttpContext http, ISupportCategoryStore categories)
    {
        var person = http.Person();
        var list = await categories.ListAsync(person.Tenant.Id, includeInactive: true, http.RequestAborted);
        return ApiResults.Ok<IReadOnlyList<WireCategory>>(list.Select(BrowserWire.Category).ToArray());
    }

    private static readonly string[] CategoryFields = ["name", "description", "emoji", "sortOrder", "defaultPriority", "acceptsIntake", "isActive"];

    private static async Task<IResult> CreateCategory(HttpContext http, ISupportCategoryStore categories)
    {
        var person = http.Person();
        var body = await JsonBody.ReadAsync(http.Request, emptyAllowed: false, CategoryFields[..6]);
        var change = CategoryChange(body);
        if (string.IsNullOrWhiteSpace(change.Name)) throw new BadBodyException("'name' is required.");
        var id = await categories.CreateAsync(person.Tenant.Id, change, http.RequestAborted);
        return await categories.GetAsync(person.Tenant.Id, id, http.RequestAborted) is { } created
            ? ApiResults.Ok(BrowserWire.Category(created), StatusCodes.Status201Created)
            : ApiResults.NotFound();
    }

    private static async Task<IResult> UpdateCategory(HttpContext http, Guid categoryId, ISupportCategoryStore categories)
    {
        var person = http.Person();
        var body = await JsonBody.ReadAsync(http.Request, emptyAllowed: false, CategoryFields);
        if (await categories.GetAsync(person.Tenant.Id, categoryId, http.RequestAborted) is null) return ApiResults.NotFound();
        await categories.UpdateAsync(person.Tenant.Id, categoryId, CategoryChange(body), http.RequestAborted);
        return await categories.GetAsync(person.Tenant.Id, categoryId, http.RequestAborted) is { } updated
            ? ApiResults.Ok(BrowserWire.Category(updated))
            : ApiResults.NotFound();
    }

    private static async Task<IResult> DeactivateCategory(HttpContext http, Guid categoryId, ISupportCategoryStore categories)
    {
        var person = http.Person();
        if (await categories.GetAsync(person.Tenant.Id, categoryId, http.RequestAborted) is null) return ApiResults.NotFound();
        await categories.DeactivateAsync(person.Tenant.Id, categoryId, http.RequestAborted);
        return await categories.GetAsync(person.Tenant.Id, categoryId, http.RequestAborted) is { } updated
            ? ApiResults.Ok(BrowserWire.Category(updated))
            : ApiResults.NotFound();
    }

    /// <summary>Only what was sent: an absent field keeps the stored value, <c>""</c> clears a description or an emoji.</summary>
    private static SupportCategoryChange CategoryChange(JsonBody body)
    {
        var priority = body.String("defaultPriority", 16);
        if (priority is not null && !SupportVocabulary.IsPriority(priority)) throw new BadBodyException("'defaultPriority' isn't a priority.");
        return new SupportCategoryChange
        {
            Name = body.String("name", 100)?.Trim(),
            Description = body.String("description", 500),
            Emoji = body.String("emoji", 32),
            SortOrder = body.Int("sortOrder"),
            DefaultPriority = priority,
            AcceptsIntake = body.Bool("acceptsIntake"),
            IsActive = body.Bool("isActive"),
        };
    }

    private static async Task<IResult> Upload(HttpContext http, long number, AttachmentPipeline attachments, SupportRateLimiter limiter)
    {
        var person = http.Person();
        if (!limiter.TryAcquireUpload(person.Token.Issuer + "|" + person.Token.Subject, out _))
            return ApiResults.Error(StatusCodes.Status429TooManyRequests, HostCodes.RateLimited, "Too many files at once; wait a few minutes.");
        var body = await JsonBody.ReadAsync(http.Request, emptyAllowed: false, "fileName", "contentType", "sizeBytes");
        var (mint, policy) = await attachments.MintAsync(person.Tenant.Id, person.Caller.IdentityId, "staff",
            body.RequiredString("fileName", 255), body.RequiredString("contentType", 100),
            body.Long("sizeBytes") ?? throw new BadBodyException("'sizeBytes' is required."), number, http.RequestAborted);
        return ApiResults.Ok(RequesterRoutes.UploadAnswer(mint, policy));
    }

    private static async Task<IResult> Download(HttpContext http, long number, Guid attachmentId, ISupportTicketStore tickets, AttachmentPipeline attachments)
    {
        var person = http.Person();
        var file = await tickets.GetAttachmentAsync(person.Tenant.Id, number, attachmentId, http.RequestAborted);
        if (file is null) return ApiResults.NotFound();
        var (url, expiresAt) = await attachments.DownloadAsync(file);
        return ApiResults.Ok(new WireDownload(url, WireText.At(expiresAt)));
    }

    private static async Task<IResult> Summary(HttpContext http, ISupportTicketStore tickets)
    {
        var person = http.Person();
        var summary = await tickets.SummaryAsync(person.Tenant.Id, http.RequestAborted);
        var counts = await tickets.CountsAsync(person.Tenant.Id, cancellationToken: http.RequestAborted);
        var granted = new[] { SupportCapabilities.TicketView, SupportCapabilities.TicketAct }
            .Where(c => person.Capabilities?.Grants(c) == true).ToArray();
        return ApiResults.Ok(new WireStaffSummary(
            counts.Open, counts.InProgress, counts.Waiting, counts.Resolved, counts.Closed, summary.UnassignedCount, counts.ReopenRequested,
            summary.HighPriorityCount, summary.StaleCount, WireText.At(summary.OldestUnassignedAt), summary.ResolvedTodayCount, granted));
    }

    private static async Task<IResult> StaffTicket(TicketViews views, PersonContext person, long number, HttpContext http) =>
        await views.StaffTicketAsync(person, number, http.RequestAborted) is { } view ? ApiResults.Ok(view) : ApiResults.NotFound();
}
