using AgentSupport.Client;
using AgentSupport.Client.Wire;
using AgentSupport.Core.Authorization;
using AgentSupport.Core.Persistence;
using AgentSupport.Core.Projection;
using AgentSupport.Core.References;
using AgentSupport.Core.Tickets;
using AgentSupport.Api.Adapter;
using AgentSupport.Api.Auth;
using AgentSupport.Api.Fanout;
using AgentSupport.Api.Http;
using AgentSupport.Api.Workers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace AgentSupport.Api.Routes;

/// <summary>
/// the <c>platform</c> caller's routes (the platform, the platform, the platform, the platform): intake and
/// security-report filings, a person's unread state and filed tickets, the staff summaries, and erasure. The caller may
/// assert a person (<c>actorSub</c>) — on the integrated tenant only, which is the only tenant this gate admits — and every
/// event its writes cause records <c>via_caller = platform</c>.
/// </summary>
public static class PlatformRoutes
{
    public static IEndpointRouteBuilder MapPlatformRoutes(this IEndpointRouteBuilder app)
    {
        var t = app.MapGroup(HelpdeskServicePaths.ServicePrefix + "/tenants/{tenantKey}").AddEndpointFilter(ApiResults.RefusalFilter);
        t.MapPost("/filings", File).ForService(ServiceRoute.Filings);
        t.MapGet("/people/{sub}/unread", Unread).ForService(ServiceRoute.PersonUnread);
        t.MapGet("/people/{sub}/tickets", PersonTickets).ForService(ServiceRoute.PersonTickets);
        t.MapGet("/summary", Summary).ForService(ServiceRoute.Summary);
        t.MapGet("/tickets", Tickets).ForService(ServiceRoute.TicketList);
        t.MapGet("/tickets/created-since", CreatedSince).ForService(ServiceRoute.TicketsCreatedSince);
        t.MapGet("/tickets/{number:long}/status", Status).ForService(ServiceRoute.PlatformTicketStatus);
        t.MapPost("/identities/merge", Merge).ForService(ServiceRoute.IdentityMerge);
        t.MapPost("/erasures", RequestErasure).ForService(ServiceRoute.ErasureCreate);
        t.MapGet("/erasures/{jobId:guid}", GetErasure).ForService(ServiceRoute.ErasureGet);
        return app;
    }

    private static async Task<IResult> File(
        HttpContext http, ISupportTicketStore tickets, ISupportIdentityStore identities, ITenantAdapter adapter, SupportFanOut fanOut)
    {
        var service = http.Service();
        var ct = http.RequestAborted;
        var filing = await ServiceBodies.ReadAsync<FilingRequest>(http.Request);
        if (filing.CreatedVia is not ("intake" or "security_report" or "staff"))
            throw new BadBodyException("'createdVia' is intake, security_report or staff.");
        if (filing.Messages.Count is 0 or > 4) throw new BadBodyException("A filing carries one to four messages.");
        var staffFiling = filing.CreatedVia == "staff";
        if (staffFiling)
        {
            // "Ask the reporter" (today's fn_ask_filed_report_reporter): a ticket for the reporter whose one message is
            // the staffer's public question. It never appends, and carries no category or reference (the report links it).
            if (filing.TicketNumber is not null || filing.CategoryId is not null || filing.Refs is { Count: > 0 } || filing.Messages.Count != 1
                || filing.Messages[0] is not { AuthorRole: "staff", Visibility: "public", IsAssistant: false, AuthorSub: not null })
                throw new BadBodyException("A staff filing is one public staff message with its author's sub, and no ticket, category or references.");
        }
        else if (filing.Messages.Any(m => m.AuthorRole == "staff" || m.AuthorSub is not null))
        {
            throw new BadBodyException("Only a staff filing carries a staff message or an author.");
        }
        var actor = await ServiceBodies.IdentityAsync(service, identities, filing.ActorSub, ct);
        Guid? staffer = staffFiling ? await ServiceBodies.IdentityAsync(service, identities, filing.Messages[0].AuthorSub!, ct) : null;
        var messages = filing.Messages.Select(m => Message(m, actor, staffer)).ToArray();

        if (filing.TicketNumber is { } number)
        {
            // Appends only to the person's own filing (today's check; the function re-checks a requester's message under
            // the ticket's row lock), else the same 404 as a missing ticket.
            var ticket = await tickets.GetAsync(service.Tenant.Id, number, ct);
            if (!SupportAuthorizer.ActorOwns(ticket, actor)) return ApiResults.NotFound();
            if (ticket!.Status != TicketStatus.Closed)
            {
                foreach (var message in messages)
                {
                    var added = await tickets.AddMessageAsync(service.Tenant.Id, number, message, service.CallerId, ct);
                    if (!added.Duplicate && await tickets.GetAsync(service.Tenant.Id, number, ct) is { } after)
                        await FanOutAsync(tickets, fanOut, service, after, added, ct);
                }
                return ApiResults.Ok(new FilingResponse(number));
            }
            // Director decision: an append to a closed filing files a new ticket that names the old one.
            messages = [.. messages, new NewSupportMessage
            {
                AuthorRole = MessageAuthorRole.System,
                Visibility = MessageVisibility.Internal,
                Content = $"Follows ticket #{number}, which was closed.",
                Origin = "web",
                ClientMessageId = $"follows:{number}",
            }];
        }

        var refs = EntityReference.ParseAll(filing.Refs);
        if (refs.Count > 0)
        {
            var answer = await adapter.ResolveRefsAsync(filing.ActorSub, refs.Select(r => r.ToString()).ToArray(), ct);
            var ok = answer.Results.Where(r => r.Ok).Select(r => r.Ref).ToHashSet(StringComparer.Ordinal);
            if (refs.Any(r => !ok.Contains(r.ToString())))
                return ApiResults.Error(StatusCodes.Status422UnprocessableEntity, SupportErrorCodes.RefNotAllowed);
        }

        var created = await tickets.CreateAsync(service.Tenant.Id, new NewSupportTicket
        {
            RequesterIdentityId = actor,
            ActorIdentityId = staffer,
            CategoryId = filing.CategoryId,
            Subject = filing.Subject.Trim(),
            Origin = "web",
            CreatedVia = filing.CreatedVia,
            ClientRequestId = filing.TicketNumber is { } closed ? $"{filing.IdempotencyKey}:after:{closed}" : filing.IdempotencyKey,
            Refs = refs,
            Messages = messages,
            ViaCaller = service.CallerId,
        }, ct);
        if (created.Created) await fanOut.TicketCreatedAsync(service.Tenant.Id, created.Number);
        // The staffer's question is a staff reply: it tells the reporter, in their events and their inbox, as the platform's ask does
        // today ("the ticket tells them"). On a repeat too: the first answer may have been lost after the ticket committed,
        // and every enqueue is idempotent by the message's key, so a repeat adds nothing that is already there. Intake and
        // security filings stay as they were: the ticket is the notice.
        // Strict (third adversary, 2026-11-25): telling the reporter is the filing's point, so a fan-out that couldn't
        // write their notice answers 500, never a 200 that told nobody, and the platform's repeat (same key) completes it. A repeat
        // finds the question by its clientMessageId, which a repeat keeps (FilingRequest): one that doesn't is refused 400,
        // never a 200 that told nobody either.
        if (staffFiling && await tickets.GetAsync(service.Tenant.Id, created.Number, ct) is { } asked)
        {
            if (await tickets.FindMessageByClientIdAsync(service.Tenant.Id, created.Number, filing.Messages[0].ClientMessageId, ct) is not { } seq)
                throw new BadBodyException("A repeat of a staff filing carries its question's clientMessageId unchanged.");
            var page = await tickets.GetMessagesAsync(service.Tenant.Id, created.Number, publicOnly: false, beforeSeq: seq + 1, limit: 1, ct);
            if (page.Messages.FirstOrDefault(m => m.Seq == seq) is { } question)
                await fanOut.MessageAddedAsync(service.Tenant.Id, asked, question, page.Attachments, page.Names,
                    statusChanged: asked.Status != TicketStatus.Open, FanOutActor.Staff, strict: true);
        }
        return ApiResults.Ok(new FilingResponse(created.Number));
    }

    private static NewSupportMessage Message(FilingMessage m, Guid actor, Guid? staffer)
    {
        var role = m.AuthorRole switch
        {
            "requester" => MessageAuthorRole.Requester,
            "system" => MessageAuthorRole.System,
            "staff" when staffer is not null => MessageAuthorRole.Staff,
            _ => throw new BadBodyException("A filing's message is requester or system (staff on a staff filing)."),
        };
        var visibility = m.Visibility switch
        {
            "public" => MessageVisibility.Public,
            "internal" => MessageVisibility.Internal,
            _ => throw new BadBodyException("A filing's message is public or internal."),
        };
        if (m.Content.Length > RequesterRoutes.MaxContent * 5) throw new BadBodyException("A filing's message is too long.");
        return new NewSupportMessage
        {
            AuthorIdentityId = role switch
            {
                MessageAuthorRole.System => null,
                MessageAuthorRole.Staff => staffer,
                _ => actor,
            },
            AuthorRole = role,
            Visibility = visibility,
            IsAssistant = m.IsAssistant,
            Content = m.Content,
            Origin = "web",
            ClientMessageId = m.ClientMessageId,
            // The question waits on the reporter (today's ask sets the ticket waiting).
            SetWaiting = role == MessageAuthorRole.Staff,
        };
    }

    private static async Task FanOutAsync(ISupportTicketStore tickets, SupportFanOut fanOut, ServiceContext service, SupportTicketRecord ticket, AddedMessage added, CancellationToken ct)
    {
        var page = await tickets.GetMessagesAsync(service.Tenant.Id, ticket.Number, publicOnly: false, added.Seq + 1, 1, ct);
        if (page.Messages.FirstOrDefault(m => m.Id == added.MessageId) is { } stored)
            await fanOut.MessageAddedAsync(service.Tenant.Id, ticket, stored, page.Attachments, page.Names, added.StatusChanged, FanOutActor.System);
    }

    private static async Task<IResult> Unread(HttpContext http, string sub, ISupportTicketStore tickets, ISupportIdentityStore identities)
    {
        var service = http.Service();
        var identity = await ServiceBodies.FindIdentityAsync(service, identities, sub, http.RequestAborted);
        var hasUnread = identity is { } id && await tickets.HasUnreadAsync(service.Tenant.Id, id, http.RequestAborted);
        return ApiResults.Ok(new UnreadResponse(hasUnread));
    }

    private static async Task<IResult> PersonTickets(HttpContext http, string sub, ISupportTicketStore tickets, ISupportIdentityStore identities)
    {
        var service = http.Service();
        var identity = await ServiceBodies.FindIdentityAsync(service, identities, sub, http.RequestAborted);
        if (identity is not { } id) return ApiResults.Ok(new PersonTicketPage([], null));
        var createdVia = http.Request.Query["createdVia"].ToString() is { Length: > 0 } v ? v : null;
        var cursor = http.Request.Query["cursor"].ToString() is { Length: > 0 } c ? c : null;
        var page = await tickets.ListForRequesterAsync(service.Tenant.Id, id, null, cursor, SupportTicketStore.MaxListPage, http.RequestAborted, createdVia);
        // The requester projection: what the person would see on support. themselves.
        var items = page.Items
            .Select(row => (Row: row, View: Audience.RequesterSummary(row, id)))
            .Where(x => x.View is not null)
            .Select(x => new PersonTicketSummary(x.View!.Number, x.View.Subject, x.View.Status, x.Row.Ticket.CreatedVia, x.View.CreatedAt, x.View.UpdatedAt, x.View.HasUnreadReply))
            .ToArray();
        return ApiResults.Ok(new PersonTicketPage(items, page.NextCursor));
    }

    private static async Task<IResult> Summary(HttpContext http, ISupportTicketStore tickets)
    {
        var s = await tickets.SummaryAsync(http.Service().Tenant.Id, http.RequestAborted);
        return ApiResults.Ok(new SupportSummary(s.OpenCount, s.UnassignedCount, s.InProgressCount, s.WaitingCount, s.HighPriorityCount,
            s.StaleCount, s.OldestUnassignedAt, s.ResolvedTodayCount));
    }

    private static async Task<IResult> Tickets(HttpContext http, ISupportTicketStore tickets)
    {
        var service = http.Service();
        var (status, cursor, limit) = RequesterRoutes.ListQuery(http.Request);
        DateTimeOffset? staleSince = null;
        if (http.Request.Query["staleSince"].ToString() is { Length: > 0 } text)
            staleSince = DateTimeOffset.TryParse(text, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var at)
                ? at
                : throw new BadBodyException("'staleSince' must be an ISO instant.");
        var page = await tickets.ListForStaffAsync(service.Tenant.Id,
            new StaffTicketQuery { Status = status, Cursor = cursor, Limit = limit, UpdatedBefore = staleSince }, http.RequestAborted);
        return ApiResults.Ok(new ServiceTicketPage(page.Items.Select(Row).ToArray(), page.NextCursor));
    }

    private static async Task<IResult> CreatedSince(HttpContext http, ISupportTicketStore tickets)
    {
        var service = http.Service();
        var cursor = http.Request.Query["cursor"].ToString() is { Length: > 0 } c ? c : null;
        var page = await tickets.ListCreatedSinceAsync(service.Tenant.Id, cursor, TimeSpan.FromHours(24), SupportTicketStore.MaxListPage, http.RequestAborted);
        return ApiResults.Ok(new ServiceTicketPage(page.Items.Select(Row).ToArray(), page.NextCursor));
    }

    private static ServiceTicketRow Row(SupportTicketSummaryRecord row) => new(
        row.Ticket.Number, row.Ticket.Subject, row.Ticket.Status.ToWire(), row.Ticket.Priority, row.Ticket.CategoryName,
        row.Ticket.AssigneeIdentityId is not null, row.Ticket.CreatedAt, row.Ticket.UpdatedAt);

    /// <summary>
    /// The platform's orphan-account merge: <c>fromSub</c> becomes <c>toSub</c> under the tenant's issuer. The director's
    /// decision, as built (<c>fn_support_merge_identities</c>): the from identity gains <c>merged_into</c>, reads resolve
    /// through it, the tenant's tickets change requester (the ownership), and messages and events are never rewritten.
    /// Idempotent for the platform outbox: a subject never seen, or a merge already done, answers 0.
    /// </summary>
    private static async Task<IResult> Merge(HttpContext http, ISupportJobStore jobs)
    {
        var service = http.Service();
        var request = await ServiceBodies.ReadAsync<IdentityMergeRequest>(http.Request);
        if (string.IsNullOrWhiteSpace(request.FromSub) || request.FromSub.Length > 200) throw new BadBodyException("'fromSub' isn't a subject.");
        if (string.IsNullOrWhiteSpace(request.ToSub) || request.ToSub.Length > 200) throw new BadBodyException("'toSub' isn't a subject.");
        var issuer = service.Tenant.IdentityIssuer ?? throw new BadBodyException("The tenant has no issuer yet.");
        var moved = await jobs.MergeIdentitiesAsync(service.Tenant.Id, issuer, request.FromSub, request.ToSub, http.RequestAborted);
        return ApiResults.Ok(new IdentityMergeResponse(moved));
    }

    private static async Task<IResult> RequestErasure(HttpContext http, ISupportJobStore jobs, ErasureWorker worker)
    {
        var service = http.Service();
        var request = await ServiceBodies.ReadAsync<ErasureRequest>(http.Request);
        var (jobId, _) = await jobs.RequestErasureAsync(service.Tenant.Id, request.Sub, service.CallerId, http.RequestAborted);
        worker.Wake();
        return ApiResults.Ok(new ErasureCreated(jobId));
    }

    private static async Task<IResult> GetErasure(HttpContext http, Guid jobId, ISupportJobStore jobs)
    {
        var job = await jobs.GetAsync(http.Service().Tenant.Id, jobId, http.RequestAborted);
        if (job is null || job.Kind != "identity_erasure") return ApiResults.NotFound();
        return ApiResults.Ok(new ErasureStatus(job.JobId, job.State,
            job.Targets.Select(t => new ErasureTarget(t.Kind, t.Key ?? t.TicketNumber?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? t.Kind,
                t.State, t.Reason, t.HoldUntil, t.Error)).ToArray(),
            job.CompletedAt));
    }

    /// <summary>
    /// Where a ticket stands (the filed-report case page reads its "Ask the reporter" ticket after the switch). The
    /// platform caller is trusted with every ticket of the integrated tenant; the answer carries no subject and no text.
    /// </summary>
    private static async Task<IResult> Status(HttpContext http, long number, ISupportTicketStore tickets)
    {
        var ticket = await tickets.GetAsync(http.Service().Tenant.Id, number, http.RequestAborted);
        return ticket is null
            ? ApiResults.NotFound()
            : ApiResults.Ok(new PlatformTicketStatus(ticket.Number, ticket.Status.ToWire(), ticket.UpdatedAt, ticket.ClosedAt));
    }
}
