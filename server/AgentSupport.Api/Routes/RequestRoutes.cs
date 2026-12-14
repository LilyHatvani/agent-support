using AgentSupport.Api.Auth;
using AgentSupport.Api.Fanout;
using AgentSupport.Api.Http;
using AgentSupport.Api.Storage;
using AgentSupport.Api.Wire;
using AgentSupport.Client;
using AgentSupport.Core.Persistence;
using AgentSupport.Core.Requests;
using AgentSupport.Core.Tickets;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace AgentSupport.Api.Routes;

/// <summary>
/// Requests (docs/ROADMAP.md AS4b): bug reports, feature requests and feedback beside tickets, behind the same person gate.
/// <list type="bullet">
/// <item>A reporter (audience <c>requester</c>) files one of the tenant's kinds and follows their own under
/// <c>/me/requests</c>: what they wrote, the status as they read it, the reporter-facing notes, and the ticket to answer in
/// when staff asked them. A request that isn't theirs is "not found", exactly like a missing one.</item>
/// <item>Staff (audience <c>staff</c>: <c>ticket.view</c> to read, <c>ticket.act</c> to change) triage the queue: status,
/// the fields, a merge, the shipped mark, asking the reporter, and the reverse of each change.</item>
/// </list>
/// The bot (<c>/request</c>) and an agent's tool file through <see cref="SupportRequestStore.FileAsync"/> with their own source.
/// </summary>
public static class RequestRoutes
{
    public const int MaxTitle = 300;
    public const int MaxSummary = 20_000;
    public const int MaxNote = 2000;

    public static IEndpointRouteBuilder MapRequestRoutes(this IEndpointRouteBuilder app)
    {
        var tenant = app.MapGroup(PersonGate.BrowserPrefix + "/tenants/{tenantKey}")
            .ForAudience(SupportAudience.Requester)
            .AddEndpointFilter(ApiResults.RefusalFilter);
        tenant.MapGet("/request-kinds", Kinds);
        tenant.MapGet("/me/requests", MyList);
        tenant.MapPost("/me/requests", File);
        tenant.MapGet("/me/requests/{number:long}", Mine);
        tenant.MapGet("/me/requests/{number:long}/files/{fileId:guid}/download", MyFile);

        var staff = app.MapGroup(PersonGate.BrowserPrefix + "/tenants/{tenantKey}/staff")
            .ForAudience(SupportAudience.Staff)
            .AddEndpointFilter(ApiResults.RefusalFilter);
        staff.MapGet("/requests", Queue);
        staff.MapGet("/requests/counts", Counts);
        staff.MapGet("/requests/{number:long}", Get);
        staff.MapPatch("/requests/{number:long}", Update);
        staff.MapPost("/requests/{number:long}/status", Status);
        staff.MapPost("/requests/{number:long}/merge", Merge);
        staff.MapPost("/requests/{number:long}/ship", Ship);
        staff.MapPost("/requests/{number:long}/ask", Ask);
        staff.MapPost("/requests/{number:long}/events/{eventId:long}/revert", Revert);
        staff.MapGet("/requests/{number:long}/files/{fileId:guid}/download", StaffFile);
        staff.MapGet("/request-kinds", StaffKinds);
        staff.MapPost("/request-kinds", AddKind);
        staff.MapPatch("/request-kinds/{kind}", UpdateKind);
        return app;
    }

    // ===== The reporter's =====

    private static async Task<IResult> Kinds(HttpContext http, SupportRequestStore requests) =>
        ApiResults.Ok<IReadOnlyList<WireRequestKind>>((await requests.KindsAsync(http.Person().Tenant.Id, http.RequestAborted))
            .Where(k => k.IsActive).Select(RequestWire.Kind).ToArray());

    private static async Task<IResult> MyList(HttpContext http, SupportRequestStore requests)
    {
        var person = http.Person();
        var limit = RequesterRoutes.IntQuery(http.Request, "limit", 1, SupportRequestStore.MaxQueuePage, 50);
        var list = await requests.ReporterListAsync(person.Tenant.Id, person.Caller.IdentityId, limit, http.RequestAborted);
        return ApiResults.Ok(new WirePage<WireMyRequestSummary>(list.Select(RequestWire.Mine).ToArray(), null));
    }

    private static async Task<IResult> Mine(HttpContext http, long number, SupportRequestStore requests) =>
        await MineAsync(http.Person(), number, requests, http.RequestAborted) is { } view ? ApiResults.Ok(RequestWire.Mine(view)) : ApiResults.NotFound();

    /// <summary>
    /// One of the reporter's requests as they read it, or null (not theirs and not there read alike). A number they filed
    /// that was merged away answers the request it lives on now (the view's number says which).
    /// </summary>
    public static async Task<ReporterRequestView?> MineAsync(PersonContext person, long number, SupportRequestStore requests, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(person);
        var me = person.Caller.IdentityId;
        if (await requests.ReporterResolveAsync(person.Tenant.Id, me, number, ct) is not { } current) return null;
        if (await requests.GetAsync(person.Tenant.Id, current, ct) is not { } request) return null;
        var filings = await requests.FilingsAsync(person.Tenant.Id, request.Id, ct);
        var mine = filings.Where(f => f.ReporterIdentityId == me).Select(f => f.Id).ToArray();
        return RequestAudience.ForReporter(me, request, filings, await requests.FilesAsync(person.Tenant.Id, mine, ct),
            await requests.ReporterEventsAsync(person.Tenant.Id, request.Id, mine, ct), await requests.LinksAsync(person.Tenant.Id, request.Id, ct));
    }

    private static async Task<IResult> File(HttpContext http, SupportRequestStore requests, AttachmentPipeline attachments)
    {
        var person = http.Person();
        var body = await JsonBody.ReadAsync(http.Request, emptyAllowed: false, "kind", "title", "summary", "affectedArea", "expectedResult",
            "actualResult", "steps", "environment", "frequency", "uploadIds", "clientRequestId");
        var clientRequestId = body.RequiredString("clientRequestId", 128);
        // A repeat of a filing already made answers it: nothing is checked, sealed or filed twice.
        if (await requests.FindByClientRequestAsync(person.Tenant.Id, person.Caller.IdentityId, clientRequestId, http.RequestAborted) is { } existing)
            return await MineAsync(person, existing, requests, http.RequestAborted) is { } again
                ? ApiResults.Ok(RequestWire.Mine(again), StatusCodes.Status201Created)
                : ApiResults.NotFound();

        var kind = body.RequiredString("kind", 32);
        var title = body.RequiredString("title", MaxTitle).Trim();
        if (title.Length == 0) throw new BadBodyException("'title' is required.");
        var bug = new RequestBugFields(Trimmed(body.String("affectedArea", 120)), Trimmed(body.String("expectedResult", 5000)),
            Trimmed(body.String("actualResult", 5000)), Trimmed(body.String("steps", 5000)), Trimmed(body.String("environment", 300)),
            Trimmed(body.String("frequency", 120)));
        var uploadIds = body.Guids("uploadIds", 10) ?? [];
        var filingId = Guid.NewGuid();

        var records = await attachments.RecordsAsync(person.Tenant.Id, person.Caller.IdentityId, uploadIds, ticketId: null, http.RequestAborted);
        IReadOnlyList<SealedFile> sealedFiles = [];
        FiledRequest filed;
        try
        {
            sealedFiles = records.Count == 0 ? [] : await attachments.SealForFilingAsync(person.Tenant.Id, filingId, records, http.RequestAborted);
            filed = await requests.FileAsync(person.Tenant.Id, new NewRequestFiling
            {
                ReporterIdentityId = person.Caller.IdentityId,
                FilingId = filingId,
                Kind = kind,
                Title = title,
                Summary = Trimmed(body.String("summary", MaxSummary)),
                Bug = bug.IsEmpty ? null : bug,
                Source = "web",
                ClientRequestId = clientRequestId,
                Files = sealedFiles.Select(f => f.Upload).ToArray(),
            }, http.RequestAborted);
        }
        catch (Exception ex) when (RequesterRoutes.IsRefusal(ex))
        {
            await attachments.AfterRefusedAsync(sealedFiles, records, includeStaging: true);
            throw;
        }
        catch
        {
            await attachments.AfterRefusedAsync(sealedFiles, records, includeStaging: false);
            throw;
        }

        if (filed.Created) await attachments.AfterSentAsync(sealedFiles);
        else await attachments.AfterRefusedAsync(sealedFiles, records, includeStaging: false);

        return await MineAsync(person, filed.Number, requests, http.RequestAborted) is { } view
            ? ApiResults.Ok(RequestWire.Mine(view), StatusCodes.Status201Created)
            : ApiResults.NotFound();
    }

    private static async Task<IResult> MyFile(HttpContext http, long number, Guid fileId, SupportRequestStore requests, AttachmentPipeline attachments)
    {
        var person = http.Person();
        // A reporter gets a file only of their own filing, on the request they reach by this number: a co-reporter's
        // file after a merge answers exactly like a missing id.
        if (await MineAsync(person, number, requests, http.RequestAborted) is not { } view
            || view.MyFilings.SelectMany(f => f.Files).FirstOrDefault(f => f.Id == fileId) is not { } file)
            return ApiResults.NotFound();
        var (url, expiresAt) = await attachments.DownloadAsync(file);
        return ApiResults.Ok(new WireDownload(url, WireText.At(expiresAt)));
    }

    // ===== The staff's =====

    private static async Task<IResult> Queue(HttpContext http, SupportRequestStore requests)
    {
        var person = http.Person();
        var q = http.Request.Query;
        var query = new RequestQueueQuery
        {
            Kind = q["kind"].ToString() is { Length: > 0 } k ? k : null,
            Status = q["status"].ToString() switch
            {
                "" => null,
                "open" => "open",
                var s when RequestVocabulary.IsStatus(s) => s,
                _ => throw new BadBodyException("'status' is open or a request status."),
            },
            BeforeNumber = q["before"].ToString() is { Length: > 0 } b
                ? long.TryParse(b, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n
                    : throw new BadBodyException("'before' must be a request number.")
                : null,
            Limit = RequesterRoutes.IntQuery(http.Request, "limit", 1, SupportRequestStore.MaxQueuePage, 50),
        };
        query = q["assignee"].ToString() switch
        {
            "" => query,
            "me" => query with { AssigneeIdentityId = person.Caller.IdentityId },
            "none" => query with { UnassignedOnly = true },
            var id when Guid.TryParseExact(id, "D", out var assignee) => query with { AssigneeIdentityId = assignee },
            _ => throw new BadBodyException("'assignee' is me, none or an id."),
        };
        var items = await requests.QueueAsync(person.Tenant.Id, query, http.RequestAborted);
        var next = items.Count == query.Limit ? items[^1].Number.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
        return ApiResults.Ok(new WirePage<WireStaffRequestSummary>(items.Select(RequestWire.Summary).ToArray(), next));
    }

    private static async Task<IResult> Counts(HttpContext http, SupportRequestStore requests)
    {
        var person = http.Person();
        var counts = await requests.CountsAsync(person.Tenant.Id, http.RequestAborted);
        return ApiResults.Ok(new WireRequestCounts(counts.Select(c => new WireRequestCount(c.Kind, c.Status, c.Count)).ToArray(),
            await requests.NextWaitingAsync(person.Tenant.Id, null, null, http.RequestAborted)));
    }

    private static async Task<IResult> Get(HttpContext http, long number, SupportRequestStore requests) =>
        await StaffAsync(http.Person(), number, requests, http.RequestAborted) is { } view ? ApiResults.Ok(view) : ApiResults.NotFound();

    /// <summary>A request as staff read it: every filing, every event with its reverse, the questions asked; null when not there.</summary>
    public static async Task<WireStaffRequest?> StaffAsync(PersonContext person, long number, SupportRequestStore requests, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(person);
        if (await requests.GetAsync(person.Tenant.Id, number, ct) is not { } request) return null;
        var filings = await requests.FilingsAsync(person.Tenant.Id, request.Id, ct);
        return RequestWire.Staff(request, filings, await requests.FilesAsync(person.Tenant.Id, filings.Select(f => f.Id).ToArray(), ct),
            await requests.EventsAsync(person.Tenant.Id, request.Id, ct), await requests.LinksAsync(person.Tenant.Id, request.Id, ct),
            await requests.NextWaitingAsync(person.Tenant.Id, number, null, ct));
    }

    private static async Task<IResult> Update(HttpContext http, long number, SupportRequestStore requests, Core.Persistence.ISupportIdentityStore identities,
        TenantCapabilities capabilities)
    {
        var person = http.Person();
        var body = await JsonBody.ReadAsync(http.Request, emptyAllowed: false, "title", "priority", "area", "assignee", "staffNote");
        var priority = body.String("priority", 16);
        if (priority is not null && !RequestVocabulary.IsPriority(priority)) throw new BadBodyException("'priority' is low, normal, high or urgent.");
        Guid? assignee = null;
        var clear = false;
        if (body.Has("assignee"))
        {
            if (body.IsNull("assignee") || body.String("assignee", 64) is "") clear = true;
            else assignee = body.String("assignee", 64) switch
            {
                "me" => person.Caller.IdentityId,
                var id when Guid.TryParseExact(id, "D", out var other) => other,
                _ => throw new BadBodyException("'assignee' is me, an id, or null."),
            };
        }
        if (assignee is { } target && await StaffRoutes.AssigneeRefusalAsync(person, target, identities, capabilities, http.RequestAborted) is { } notStaff)
            return notStaff;

        await requests.UpdateAsync(person.Tenant.Id, number, person.Caller.IdentityId, body.String("title", MaxTitle)?.Trim(), priority,
            body.String("area", 120), assignee, clear, body.String("staffNote", MaxNote), null, http.RequestAborted);
        return await AfterAsync(person, number, requests, http);
    }

    private static async Task<IResult> Status(HttpContext http, long number, SupportRequestStore requests)
    {
        var person = http.Person();
        var body = await JsonBody.ReadAsync(http.Request, emptyAllowed: false, "status", "note", "staffNote", "resolutionNote");
        var status = body.RequiredString("status", 16);
        if (!RequestVocabulary.IsStatus(status)) throw new BadBodyException("'status' isn't a request status.");
        await requests.SetStatusAsync(person.Tenant.Id, number, person.Caller.IdentityId, status, body.String("note", MaxNote),
            body.String("staffNote", MaxNote), body.Has("resolutionNote") ? body.String("resolutionNote", MaxNote) ?? "" : null, null, http.RequestAborted);
        return await AfterAsync(person, number, requests, http);
    }

    private static async Task<IResult> Merge(HttpContext http, long number, SupportRequestStore requests)
    {
        var person = http.Person();
        var body = await JsonBody.ReadAsync(http.Request, emptyAllowed: false, "into", "note", "staffNote");
        var into = Number(body, "into") ?? throw new BadBodyException("'into' is the number of the request this duplicates.");
        var merged = await requests.MergeAsync(person.Tenant.Id, number, into, person.Caller.IdentityId, body.String("note", MaxNote),
            body.String("staffNote", MaxNote), null, http.RequestAborted);
        return await AfterAsync(person, merged.IntoNumber, requests, http);
    }

    private static async Task<IResult> Ship(HttpContext http, long number, SupportRequestStore requests)
    {
        var person = http.Person();
        var body = await JsonBody.ReadAsync(http.Request, emptyAllowed: false, "ref", "note", "staffNote");
        await requests.MarkShippedAsync(person.Tenant.Id, number, person.Caller.IdentityId, body.RequiredString("ref", 200), body.String("note", MaxNote),
            body.String("staffNote", MaxNote), null, http.RequestAborted);
        return await AfterAsync(person, number, requests, http);
    }

    private static async Task<IResult> Ask(HttpContext http, long number, SupportRequestStore requests, ISupportTicketStore tickets, SupportFanOut fanOut)
    {
        var person = http.Person();
        var body = await JsonBody.ReadAsync(http.Request, emptyAllowed: false, "question", "filingId", "subject", "clientRequestId");
        var key = body.RequiredString("clientRequestId", 100);
        var asked = await requests.AskReporterAsync(person.Tenant.Id, number, person.Caller.IdentityId, body.RequiredString("question", RequesterRoutes.MaxContent),
            key, body.Guid("filingId"), body.String("subject", RequesterRoutes.MaxSubject), null, http.RequestAborted);

        // The question is a staff reply on the reporter's new ticket: it tells them as one does (where the tenant's people are the
        // adapter's; a community's ticket posts nothing). On a repeat too, as the platform's ask does: every enqueue is
        // idempotent by the message's key, so a first answer lost after the commit is completed here.
        if (asked.Created) await fanOut.TicketCreatedAsync(person.Tenant.Id, asked.TicketNumber);
        if (await tickets.GetAsync(person.Tenant.Id, asked.TicketNumber, http.RequestAborted) is { } ticket
            && await tickets.FindMessageByClientIdAsync(person.Tenant.Id, asked.TicketNumber, "ask:" + key, http.RequestAborted) is { } seq)
        {
            var page = await tickets.GetMessagesAsync(person.Tenant.Id, asked.TicketNumber, publicOnly: false, beforeSeq: seq + 1, limit: 1, http.RequestAborted);
            if (page.Messages.FirstOrDefault(m => m.Seq == seq) is { } question)
                await fanOut.MessageAddedAsync(person.Tenant.Id, ticket, question, page.Attachments, page.Names,
                    statusChanged: ticket.Status != TicketStatus.Open, FanOutActor.Staff, strict: true);
        }
        return await AfterAsync(person, number, requests, http);
    }

    private static async Task<IResult> Revert(HttpContext http, long number, long eventId, SupportRequestStore requests)
    {
        var person = http.Person();
        _ = await JsonBody.ReadAsync(http.Request, emptyAllowed: true);
        var applied = await requests.RevertAsync(person.Tenant.Id, number, eventId, person.Caller.IdentityId, null, http.RequestAborted);
        return await AfterAsync(person, applied, requests, http);
    }

    private static async Task<IResult> StaffFile(HttpContext http, long number, Guid fileId, SupportRequestStore requests, AttachmentPipeline attachments)
    {
        var person = http.Person();
        var request = await requests.GetAsync(person.Tenant.Id, number, http.RequestAborted);
        var file = await requests.GetFileAsync(person.Tenant.Id, fileId, http.RequestAborted);
        if (request is null || file is null || file.RequestId != request.Id) return ApiResults.NotFound();
        var (url, expiresAt) = await attachments.DownloadAsync(file);
        return ApiResults.Ok(new WireDownload(url, WireText.At(expiresAt)));
    }

    private static async Task<IResult> StaffKinds(HttpContext http, SupportRequestStore requests) =>
        ApiResults.Ok<IReadOnlyList<WireRequestKind>>((await requests.KindsAsync(http.Person().Tenant.Id, http.RequestAborted)).Select(RequestWire.Kind).ToArray());

    private static async Task<IResult> AddKind(HttpContext http, SupportRequestStore requests)
    {
        var person = http.Person();
        var body = await JsonBody.ReadAsync(http.Request, emptyAllowed: false, "kind", "label", "description", "form", "sortOrder");
        var label = body.RequiredString("label", 60).Trim();
        var kind = body.String("kind", 32) ?? KindKey(label);
        var known = await requests.KindsAsync(person.Tenant.Id, http.RequestAborted);
        if (known.Any(k => k.Kind == kind)) return ApiResults.Error(StatusCodes.Status409Conflict, "request_kind_taken", "There is a kind with that name already.");
        var form = body.String("form", 8) ?? RequestVocabulary.PlainForm;
        if (form is not (RequestVocabulary.PlainForm or RequestVocabulary.BugForm)) throw new BadBodyException("'form' is plain or bug.");
        await requests.UpsertKindAsync(person.Tenant.Id, kind, label, body.String("description", 300) ?? "", form, true, (int?)Number(body, "sortOrder"), http.RequestAborted);
        return ApiResults.Ok<IReadOnlyList<WireRequestKind>>((await requests.KindsAsync(person.Tenant.Id, http.RequestAborted)).Select(RequestWire.Kind).ToArray(),
            StatusCodes.Status201Created);
    }

    private static async Task<IResult> UpdateKind(HttpContext http, string kind, SupportRequestStore requests)
    {
        var person = http.Person();
        var body = await JsonBody.ReadAsync(http.Request, emptyAllowed: false, "label", "description", "form", "isActive", "sortOrder");
        if ((await requests.KindsAsync(person.Tenant.Id, http.RequestAborted)).All(k => k.Kind != kind)) return ApiResults.NotFound();
        var form = body.String("form", 8);
        if (form is not (null or RequestVocabulary.PlainForm or RequestVocabulary.BugForm)) throw new BadBodyException("'form' is plain or bug.");
        await requests.UpsertKindAsync(person.Tenant.Id, kind, body.String("label", 60), body.String("description", 300), form, Flag(body, "isActive"),
            (int?)Number(body, "sortOrder"), http.RequestAborted);
        return ApiResults.Ok<IReadOnlyList<WireRequestKind>>((await requests.KindsAsync(person.Tenant.Id, http.RequestAborted)).Select(RequestWire.Kind).ToArray());
    }

    // ===== Shared =====

    private static async Task<IResult> AfterAsync(PersonContext person, long number, SupportRequestStore requests, HttpContext http) =>
        await StaffAsync(person, number, requests, http.RequestAborted) is { } view ? ApiResults.Ok(view) : ApiResults.NotFound();

    /// <summary>A whole number sent as a JSON number or, from a console form, as its digits ("#12" too).</summary>
    private static long? Number(JsonBody body, string name) => body.Element(name) switch
    {
        null => null,
        { ValueKind: System.Text.Json.JsonValueKind.Null } => null,
        { ValueKind: System.Text.Json.JsonValueKind.String } e when long.TryParse(e.GetString()!.Trim().TrimStart('#', 'R', 'r'),
            System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var typed) && typed is >= 0 and <= int.MaxValue => typed,
        { ValueKind: System.Text.Json.JsonValueKind.Number } e when e.TryGetInt64(out var n) && n is >= 0 and <= int.MaxValue => n,
        _ => throw new BadBodyException($"'{name}' must be a whole number."),
    };

    /// <summary>true or false, as JSON or as a console button's "true" / "false".</summary>
    private static bool? Flag(JsonBody body, string name) => body.Element(name) switch
    {
        null => null,
        { ValueKind: System.Text.Json.JsonValueKind.Null } => null,
        { ValueKind: System.Text.Json.JsonValueKind.String } e when e.GetString() is "true" or "false" => e.GetString() == "true",
        _ => body.Bool(name),
    };

    private static string? Trimmed(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    /// <summary>A kind's key from its label: lowercase letters, digits and underscores, starting with a letter.</summary>
    internal static string KindKey(string label)
    {
        var chars = label.Trim().ToLowerInvariant().Select(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' ? c : '_').ToArray();
        var key = string.Join('_', new string(chars).Split('_', StringSplitOptions.RemoveEmptyEntries));
        if (key.Length == 0 || key[0] is < 'a' or > 'z') key = "k_" + key;
        return key.Length > 32 ? key[..32].TrimEnd('_') : key;
    }
}
