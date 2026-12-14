using AgentSupport.Client;
using AgentSupport.Core.Lifecycle;
using AgentSupport.Core.Persistence;
using AgentSupport.Core.References;
using AgentSupport.Core.Tickets;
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
/// the requester routes (audience <c>requester</c>): a person's own tickets in the tenant their token's issuer
/// names. Every ticket route answers a number that isn't the caller's exactly like a missing one.
/// </summary>
public static class RequesterRoutes
{
    /// <summary>The longest subject (the table's CHECK) and message.</summary>
    public const int MaxSubject = 300;
    public const int MaxContent = 20_000;

    public static IEndpointRouteBuilder MapRequesterRoutes(this IEndpointRouteBuilder app)
    {
        var tenant = app.MapGroup(PersonGate.BrowserPrefix + "/tenants/{tenantKey}")
            .ForAudience(SupportAudience.Requester)
            .AddEndpointFilter(ApiResults.RefusalFilter);

        tenant.MapGet("/categories", Categories);
        var me = tenant.MapGroup("/me");
        me.MapGet("/tickets", List);
        me.MapPost("/tickets", Create);
        me.MapGet("/tickets/{number:long}", Get);
        me.MapGet("/tickets/{number:long}/messages", Messages);
        me.MapGet("/tickets/{number:long}/transcript", Transcript);
        me.MapPost("/tickets/{number:long}/messages", Send);
        me.MapPost("/tickets/{number:long}/close", Close);
        me.MapPost("/tickets/{number:long}/reopen-request", RequestReopen);
        me.MapPost("/uploads", Upload);
        me.MapGet("/tickets/{number:long}/attachments/{attachmentId:guid}/download", Download);
        me.MapGet("/unread", Unread);
        return app;
    }

    private static async Task<IResult> Categories(HttpContext http, ISupportCategoryStore categories)
    {
        var person = http.Person();
        var list = await categories.ListAsync(person.Tenant.Id, includeInactive: false, http.RequestAborted);
        // Web tickets go only where the category takes them (filed-report categories don't).
        return ApiResults.Ok<IReadOnlyList<WireCategoryOption>>(list.Where(c => c.AcceptsIntake).Select(BrowserWire.Option).ToArray());
    }

    private static async Task<IResult> List(HttpContext http, TicketViews views)
    {
        var (status, cursor, limit) = ListQuery(http.Request);
        return ApiResults.Ok(await views.RequesterListAsync(http.Person(), status, cursor, limit, http.RequestAborted));
    }

    private static async Task<IResult> Get(HttpContext http, long number, TicketViews views) =>
        await views.RequesterTicketAsync(http.Person(), number, http.RequestAborted) is { } ticket ? ApiResults.Ok(ticket) : ApiResults.NotFound();

    /// <summary>The requester's own ticket as a TXT transcript (D-28); another's number is the uniform not-found.</summary>
    private static async Task<IResult> Transcript(HttpContext http, long number, TicketViews views, Transcripts transcripts)
    {
        var person = http.Person();
        if (await views.RequesterTicketAsync(person, number, http.RequestAborted) is null) return ApiResults.NotFound();
        return await transcripts.TextAsync(person.Tenant, number, http.RequestAborted) is { } text ? Transcripts.File(number, text) : ApiResults.NotFound();
    }

    private static async Task<IResult> Messages(HttpContext http, long number, TicketViews views)
    {
        var (before, limit) = WindowQuery(http.Request);
        return await views.MessagesAsync(http.Person(), number, before, limit, http.RequestAborted) is { } page ? ApiResults.Ok(page) : ApiResults.NotFound();
    }

    private static async Task<IResult> Create(
        HttpContext http, ISupportTicketStore tickets, AttachmentPipeline attachments, ITenantAdapter adapter, TicketViews views, SupportFanOut fanOut)
    {
        var person = http.Person();
        var body = await JsonBody.ReadAsync(http.Request, emptyAllowed: false, "categoryId", "subject", "content", "refs", "uploadIds", "clientRequestId");
        var subject = body.RequiredString("subject", MaxSubject).Trim();
        var content = body.String("content", MaxContent) ?? "";
        var clientRequestId = body.RequiredString("clientRequestId", 128);
        var uploadIds = body.Guids("uploadIds", 10) ?? [];
        var refs = EntityReference.ParseAll(body.Strings("refs", EntityReference.MaxPerTicket + 1, EntityReference.MaxLength));
        if (subject.Length == 0) throw new BadBodyException("'subject' is required.");

        // A repeat of a create already made answers that ticket: nothing is checked, sealed or filed twice.
        if (await tickets.FindByClientRequestAsync(person.Tenant.Id, person.Caller.IdentityId, clientRequestId, http.RequestAborted) is { } existing)
            return await views.RequesterTicketAsync(person, existing, http.RequestAborted) is { } again
                ? ApiResults.Ok(again, StatusCodes.Status201Created)
                : ApiResults.NotFound();

        // each reference judged by the platform as this person, now; one they can't see stops the filing.
        if (refs.Count > 0 && person.Tenant.CapabilitySource != AgentSupport.Core.Tenants.SupportCapabilitySource.Adapter)
            return ApiResults.Error(StatusCodes.Status422UnprocessableEntity, SupportErrorCodes.RefNotAllowed, "This desk takes no linked items.");
        if (refs.Count > 0)
        {
            var answer = await adapter.ResolveRefsAsync(person.Caller.Subject, refs.Select(r => r.ToString()).ToArray(), http.RequestAborted);
            var ok = answer.Results.Where(r => r.Ok).Select(r => r.Ref).ToHashSet(StringComparer.Ordinal);
            if (refs.Any(r => !ok.Contains(r.ToString())))
                return ApiResults.Error(StatusCodes.Status422UnprocessableEntity, SupportErrorCodes.RefNotAllowed, "You can't attach one of these items.");
        }

        var records = await attachments.RecordsAsync(person.Tenant.Id, person.Caller.IdentityId, uploadIds, ticketId: null, http.RequestAborted);
        var preSealed = await attachments.PreSealAsync(records, http.RequestAborted);
        IReadOnlyList<SealedFile> sealedFiles = [];
        CreatedTicket created;
        try
        {
            created = await tickets.CreateAsync(person.Tenant.Id, new NewSupportTicket
            {
                RequesterIdentityId = person.Caller.IdentityId,
                CategoryId = body.Guid("categoryId"),
                Subject = subject,
                Origin = "web",
                CreatedVia = "web",
                ClientRequestId = clientRequestId,
                Refs = refs,
                Messages =
                [
                    new NewSupportMessage
                    {
                        AuthorIdentityId = person.Caller.IdentityId,
                        AuthorRole = MessageAuthorRole.Requester,
                        Visibility = MessageVisibility.Public,
                        Content = content,
                        Origin = "web",
                        ClientMessageId = clientRequestId,
                    },
                ],
            }, async (ticket, ct) =>
            {
                sealedFiles = await attachments.FinishPreSealAsync(person.Tenant.Id, ticket.TicketId, preSealed, ct);
                return sealedFiles.Select(f => f.Upload).ToArray();
            }, http.RequestAborted);
        }
        catch (Exception ex) when (IsRefusal(ex))
        {
            await attachments.AfterRefusedAsync(sealedFiles, records, includeStaging: true);
            await attachments.DiscardPreSealAsync(preSealed, includeStaging: true);
            throw;
        }
        catch
        {
            await attachments.AfterRefusedAsync(sealedFiles, records, includeStaging: false);
            await attachments.DiscardPreSealAsync(preSealed, includeStaging: false);
            throw;
        }

        if (created.Created)
        {
            await attachments.AfterSentAsync(sealedFiles);
            await fanOut.TicketCreatedAsync(person.Tenant.Id, created.Number);
        }
        else
        {
            // A concurrent repeat won the race: its files are the ticket's, these copies are nobody's.
            await attachments.AfterRefusedAsync(sealedFiles, records, includeStaging: false);
            await attachments.DiscardPreSealAsync(preSealed, includeStaging: false);
        }

        return await views.RequesterTicketAsync(person, created.Number, http.RequestAborted) is { } view
            ? ApiResults.Ok(view, StatusCodes.Status201Created)
            : ApiResults.NotFound();
    }

    private static async Task<IResult> Send(
        HttpContext http, long number, ISupportTicketStore tickets, AttachmentPipeline attachments, TicketViews views, SupportFanOut fanOut)
    {
        var person = http.Person();
        var body = await JsonBody.ReadAsync(http.Request, emptyAllowed: false, "content", "uploadIds", "clientMessageId");
        var ticket = await tickets.GetAsync(person.Tenant.Id, number, http.RequestAborted);
        if (ticket is null || ticket.RequesterIdentityId != person.Caller.IdentityId) return ApiResults.NotFound();

        return await MessageSender.SendAsync(http, person, ticket, body, new NewSupportMessage
        {
            AuthorIdentityId = person.Caller.IdentityId,
            AuthorRole = MessageAuthorRole.Requester,
            Visibility = MessageVisibility.Public,
            Content = body.String("content", MaxContent) ?? "",
            Origin = "web",
            ClientMessageId = body.RequiredString("clientMessageId", 128),
        }, FanOutActor.Requester, tickets, attachments, views, fanOut);
    }

    private static async Task<IResult> Close(HttpContext http, long number, ISupportTicketStore tickets, TicketViews views, SupportFanOut fanOut)
    {
        var person = http.Person();
        var ticket = await tickets.GetAsync(person.Tenant.Id, number, http.RequestAborted);
        if (ticket is null || ticket.RequesterIdentityId != person.Caller.IdentityId) return ApiResults.NotFound();
        if (TicketStateMachine.Apply(TicketLifecycle.From(ticket), new LifecycleAction.RequesterClose()) is LifecycleOutcome.Refused refused)
            return ApiResults.Refused(refused);

        var result = await tickets.SetStatusAsync(person.Tenant.Id, number, person.Caller.IdentityId, StatusActor.Requester, TicketStatus.Closed,
            cancellationToken: http.RequestAborted);
        if (result.Changed && await tickets.GetAsync(person.Tenant.Id, number, http.RequestAborted) is { } after)
            await fanOut.StatusChangedAsync(person.Tenant.Id, after, FanOutActor.Requester);
        return await views.RequesterTicketAsync(person, number, http.RequestAborted) is { } view ? ApiResults.Ok(view) : ApiResults.NotFound();
    }

    private static async Task<IResult> RequestReopen(HttpContext http, long number, ISupportTicketStore tickets, SupportFanOut fanOut)
    {
        var person = http.Person();
        var body = await JsonBody.ReadAsync(http.Request, emptyAllowed: true, "note");
        var ticket = await tickets.GetAsync(person.Tenant.Id, number, http.RequestAborted);
        if (ticket is null || ticket.RequesterIdentityId != person.Caller.IdentityId) return ApiResults.NotFound();
        var note = body.String("note", 2000)?.Trim();
        if (TicketStateMachine.Apply(TicketLifecycle.From(ticket), new LifecycleAction.RequestReopen(note)) is LifecycleOutcome.Refused refused)
            return ApiResults.Refused(refused);

        await tickets.RequestReopenAsync(person.Tenant.Id, number, person.Caller.IdentityId, string.IsNullOrEmpty(note) ? null : note,
            cancellationToken: http.RequestAborted);
        if (await tickets.GetAsync(person.Tenant.Id, number, http.RequestAborted) is { } after)
            await fanOut.StaffChangeAsync(person.Tenant.Id, after);
        return Results.StatusCode(StatusCodes.Status202Accepted);
    }

    private static async Task<IResult> Upload(HttpContext http, AttachmentPipeline attachments, SupportRateLimiter limiter)
    {
        var person = http.Person();
        if (!limiter.TryAcquireUpload(person.Token.Issuer + "|" + person.Token.Subject, out _))
            return ApiResults.Error(StatusCodes.Status429TooManyRequests, HostCodes.RateLimited, "Too many files at once; wait a few minutes.");
        var body = await JsonBody.ReadAsync(http.Request, emptyAllowed: false, "fileName", "contentType", "sizeBytes", "ticketNumber");
        var (mint, policy) = await attachments.MintAsync(person.Tenant.Id, person.Caller.IdentityId, "requester",
            body.RequiredString("fileName", 255), body.RequiredString("contentType", 100),
            body.Long("sizeBytes") ?? throw new BadBodyException("'sizeBytes' is required."), body.Long("ticketNumber"), http.RequestAborted);
        return ApiResults.Ok(UploadAnswer(mint, policy));
    }

    private static async Task<IResult> Download(HttpContext http, long number, Guid attachmentId, ISupportTicketStore tickets, AttachmentPipeline attachments)
    {
        var person = http.Person();
        var ticket = await tickets.GetAsync(person.Tenant.Id, number, http.RequestAborted);
        var file = await tickets.GetAttachmentAsync(person.Tenant.Id, number, attachmentId, http.RequestAborted);
        // A requester gets a file only on their own ticket and only on a public message: an internal note's file
        // answers exactly like a missing id.
        if (ticket is null || file is null || ticket.RequesterIdentityId != person.Caller.IdentityId
            || file.MessageVisibility != MessageVisibility.Public || file.Attachment.TicketId != ticket.Id)
            return ApiResults.NotFound();
        var (url, expiresAt) = await attachments.DownloadAsync(file);
        return ApiResults.Ok(new WireDownload(url, WireText.At(expiresAt)));
    }

    private static async Task<IResult> Unread(HttpContext http, ISupportTicketStore tickets)
    {
        var person = http.Person();
        return ApiResults.Ok(new WireUnread(await tickets.HasUnreadAsync(person.Tenant.Id, person.Caller.IdentityId, http.RequestAborted)));
    }

    internal static WireUploadMint UploadAnswer(SupportUploadMint mint, PostPolicy policy) =>
        new(WireText.Id(mint.UploadId), new WireUploadPolicy(policy.Url, policy.Fields), mint.CeilingBytes, WireText.At(mint.ExpiresAt));

    internal static bool IsRefusal(Exception ex) =>
        ex is SupportRefusalException or AgentSupport.Core.SupportValidationException or AttachmentRefusedException;

    internal static (TicketStatus? Status, string? Cursor, int Limit) ListQuery(HttpRequest request)
    {
        TicketStatus? status = null;
        if (request.Query["status"].ToString() is { Length: > 0 } s)
            status = SupportVocabulary.TryParseStatus(s, out var parsed) ? parsed : throw new BadBodyException("'status' isn't a ticket status.");
        var cursor = request.Query["cursor"].ToString() is { Length: > 0 } c ? c : null;
        return (status, cursor, IntQuery(request, "limit", 1, SupportTicketStore.MaxListPage, SupportTicketStore.MaxListPage));
    }

    internal static (long? Before, int Limit) WindowQuery(HttpRequest request)
    {
        long? before = null;
        if (request.Query["before"].ToString() is { Length: > 0 } b)
            before = long.TryParse(b, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var seq)
                ? seq
                : throw new BadBodyException("'before' must be a message seq.");
        return (before, IntQuery(request, "limit", 1, SupportTicketStore.MaxMessageWindow, 50));
    }

    internal static int IntQuery(HttpRequest request, string name, int min, int max, int fallback)
    {
        if (request.Query[name].ToString() is not { Length: > 0 } text) return fallback;
        return int.TryParse(text, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) && n >= min
            ? Math.Min(n, max)
            : throw new BadBodyException($"'{name}' must be a number from {min}.");
    }
}
