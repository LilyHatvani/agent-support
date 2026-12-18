using System.Globalization;
using System.Text.Json;
using AgentSupport.Client;
using AgentSupport.Client.Wire;
using AgentSupport.Core.Authorization;
using AgentSupport.Core.Lifecycle;
using AgentSupport.Core.Persistence;
using AgentSupport.Core.Standalone;
using AgentSupport.Core.Tenants;
using AgentSupport.Core.Tickets;
using AgentSupport.Api.Auth;
using AgentSupport.Api.Fanout;
using AgentSupport.Api.Http;
using AgentSupport.Api.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using ILoggerFactory = AgentSupport.Core.Logging.ILoggerFactory;
using LogLevel = AgentSupport.Core.Logging.LogLevel;

namespace AgentSupport.Api.Routes;

/// <summary>
/// The bot's Discord application id (<c>HELPDESK_BOT_APPLICATION_ID</c>): the only application whose
/// claims get the integrated tenant's deliveries, and the application its commands and captures bind under. Unset, the
/// bot's relay claims nothing and its open / capture routes refuse.
/// </summary>
public sealed class BotApplicationSetting(IConfiguration configuration)
{
    public const string Variable = "HELPDESK_BOT_APPLICATION_ID";

    public ulong? Id { get; } = ulong.TryParse(configuration[Variable], NumberStyles.None, CultureInfo.InvariantCulture, out var id) && id is > 0 and <= long.MaxValue
        ? id
        : null;
}

/// <summary>
/// the <c>bot</c> caller's routes (the platform): the relay (claim, files as bytes, delivered, failed),
/// today's <c>/ticket</c> and <c>/ticket-setup</c> commands, and the capture of a bound channel's messages and files.
/// Staff authority on Discord is: the server's Administrator or the support / admin role set for
/// that server, from the Discord facts the bot observed — the one trusted service claim, read on these routes only
/// (<see cref="ServiceCallers.DiscordFactRoutes"/>). It never grants a web capability.
/// </summary>
public static class BotRoutes
{
    public static IEndpointRouteBuilder MapBotRoutes(this IEndpointRouteBuilder app)
    {
        var t = app.MapGroup(HelpdeskServicePaths.ServicePrefix + "/tenants/{tenantKey}").AddEndpointFilter(ApiResults.RefusalFilter);
        t.MapPost("/deliveries/claim", Claim).ForService(ServiceRoute.DeliveryClaim);
        t.MapGet("/deliveries/{deliveryId:guid}/files/{attachmentId:guid}", DeliveryFile).ForService(ServiceRoute.DeliveryFile);
        t.MapPost("/deliveries/{deliveryId:guid}/delivered", Delivered).ForService(ServiceRoute.DeliveryDelivered);
        t.MapPost("/deliveries/{deliveryId:guid}/failed", Failed).ForService(ServiceRoute.DeliveryFailed);
        t.MapPost("/deliveries/{deliveryId:guid}/deferred", Deferred).ForService(ServiceRoute.DeliveryDeferred);

        t.MapPost("/discord/tickets", Open).ForService(ServiceRoute.DiscordTicketOpen);
        t.MapGet("/discord/tickets", List).ForService(ServiceRoute.DiscordTicketList);
        t.MapGet("/discord/channels/{channelId}", ChannelInfo).ForService(ServiceRoute.DiscordChannelInfo);
        t.MapPost("/discord/tickets/{number:long}/actions", Act).ForService(ServiceRoute.DiscordTicketAction);
        t.MapGet("/discord/categories", Categories).ForService(ServiceRoute.DiscordCategoryList);
        t.MapPost("/discord/categories", CreateCategory).ForService(ServiceRoute.DiscordCategoryCreate);
        t.MapPost("/discord/categories/{categoryId:guid}/deactivate", DeactivateCategory).ForService(ServiceRoute.DiscordCategoryDeactivate);
        t.MapGet("/discord/settings", GetSettings).ForService(ServiceRoute.DiscordSettingsGet);
        t.MapPut("/discord/settings", PutSettings).ForService(ServiceRoute.DiscordSettingsPut);

        t.MapPost("/discord/channels/{channelId}/messages", Capture).ForService(ServiceRoute.DiscordMessageCapture);
        // A captured file is bytes up to the ceiling (50 MB on the integrated tenant), plus slack for the transport.
        t.MapPut("/discord/channels/{channelId}/messages/{discordMessageId}/attachments", CaptureFile)
            .ForService(ServiceRoute.DiscordAttachmentCapture, maxBodyBytes: 51 * 1024 * 1024);
        t.MapPost("/discord/channels/{channelId}/destroyed", Destroyed).ForService(ServiceRoute.DiscordChannelDestroyed);
        return app;
    }

    // ---- the relay ----

    private static async Task<IResult> Claim(
        HttpContext http, ISupportOutboxStore outbox, ISupportTicketStore tickets, BotApplicationSetting bot, ILoggerFactory loggerFactory)
    {
        var service = http.Service();
        var request = await ServiceBodies.ReadAsync<DeliveryClaimRequest>(http.Request);
        // Bound to one application: a claim naming any other id gets nothing — not this tenant's owner's rows.
        if (bot.Id is not { } app || request.ApplicationId != app) return ApiResults.Ok(new DeliveryClaimResponse([]));

        const int leaseSeconds = 60;
        var claimed = await outbox.ClaimAsync(service.Tenant.Id, DeliveryOwnerKinds.DiscordApp, app, Math.Clamp(request.Limit, 1, 50), leaseSeconds, http.RequestAborted);
        var answer = new List<ClaimedDelivery>();
        foreach (var d in claimed)
        {
            // One row at a time: a row that can't be answered never costs the batch. A report about a row
            // that went back to pending meanwhile (a stale holder's late report, at the lease's end) is refused 404: that row
            // isn't this claim's, so it is left out. A payload that doesn't read can never be sent by this build: it ends
            // failed "payload_unreadable" (staff see it undelivered) and is logged at Error once. Left claimed, it would come
            // back every lease and hold its ticket's later relays and its close for good (the final adversary).
            try
            {
                if (await ClaimedAsync(d) is { } ready)
                    answer.Add(ready);
            }
            catch (SupportRefusalException refused) when (refused.Status == StatusCodes.Status404NotFound)
            {
            }
            catch (JsonException unreadable)
            {
                loggerFactory.Create<BotApplicationSetting>().Log(LogLevel.Error, unreadable,
                    $"Delivery {d.DeliveryId:D} ({d.Kind}) has a payload this build can't read; it ends failed payload_unreadable.");
                try
                {
                    await outbox.FailAsync(service.Tenant.Id, d.DeliveryId, DeliveryOwnerKinds.DiscordApp, app, "payload_unreadable",
                        retryable: false, http.RequestAborted);
                }
                catch (SupportRefusalException refused) when (refused.Status == StatusCodes.Status404NotFound)
                {
                    // A late holder's report moved it on meanwhile: not this claim's.
                }
            }
        }
        return ApiResults.Ok(new DeliveryClaimResponse(answer));

        async Task<ClaimedDelivery?> ClaimedAsync(ClaimedSupportDelivery d)
        {
            if (d.Kind == DeliveryKinds.ChannelMessage && IsRedacted(d.PayloadJson))
            {
                // An erasure redacted the relay while it was out (fn_support_run_erasure): there is nothing left to send,
                // ever. An answer, so it ends here, never a 500 that would hold every later claim.
                await outbox.FailAsync(service.Tenant.Id, d.DeliveryId, DeliveryOwnerKinds.DiscordApp, app, "erased", retryable: false, http.RequestAborted);
                return null;
            }
            var ticket = await tickets.GetAsync(service.Tenant.Id, d.TicketNumber, http.RequestAborted);
            ulong? channel = ticket?.Binding is { } binding && binding.ApplicationId == app ? binding.ChannelId : null;
            var close = d.Kind == DeliveryKinds.ChannelClose
                ? JsonSerializer.Deserialize<RelayChannelClose>(d.PayloadJson, SupportJson.Options)
                : null;
            // A close an erasure handed its channel to (its binding's ids are cleared) still deletes that channel.
            channel ??= close?.ChannelId;
            if (channel is null && close is not null)
            {
                // Claimed just before an erasure committed: the claim's payload predates the ids the erasure wrote into the
                // row, and the binding read above already has them cleared. The row has them now.
                var fresh = await outbox.GetAsync(service.Tenant.Id, d.DeliveryId, http.RequestAborted);
                if (fresh is not null)
                {
                    close = JsonSerializer.Deserialize<RelayChannelClose>(fresh.PayloadJson, SupportJson.Options);
                    channel = close?.ChannelId;
                }
            }
            if (channel is not { } channelId)
            {
                // The channel went (deleted, unbound): nothing to deliver to, ever. The staff view shows it.
                await outbox.FailAsync(service.Tenant.Id, d.DeliveryId, DeliveryOwnerKinds.DiscordApp, app, "unbound", retryable: false, http.RequestAborted);
                return null;
            }
            return d.Kind switch
            {
                DeliveryKinds.ChannelMessage => new ClaimedDelivery(d.DeliveryId, d.Kind, channelId, d.ClaimedUntil, SupportDeliveryNonce.For(d.DeliveryId),
                    ChannelMessage: JsonSerializer.Deserialize<RelayChannelMessage>(d.PayloadJson, SupportJson.Options)
                                    ?? throw new JsonException("A relay payload read as null.")),
                _ => new ClaimedDelivery(d.DeliveryId, d.Kind, channelId, d.ClaimedUntil, SupportDeliveryNonce.For(d.DeliveryId),
                    ChannelClose: close),
            };
        }
    }

    private static async Task DeliveryFile(
        HttpContext http, Guid deliveryId, Guid attachmentId, ISupportOutboxStore outbox, ISupportTicketStore tickets, ISupportObjectStore objects,
        BotApplicationSetting bot)
    {
        var service = http.Service();
        var delivery = await outbox.GetAsync(service.Tenant.Id, deliveryId, http.RequestAborted);
        if (bot.Id is { } holder && delivery is { State: "claimed" } && delivery.OwnerApplicationId == holder
            && delivery.Kind == DeliveryKinds.ChannelMessage && IsRedacted(delivery.PayloadJson))
        {
            // An erasure redacted the relay while the bot held it: not "the file isn't there" (a relay would then send its
            // text without the file: the erased person's words), but "this delivery is gone". The bot reads it as no answer
            // and defers, and the next claim ends the relay erased.
            await ApiResults.Error(StatusCodes.Status409Conflict, "delivery_redacted").ExecuteAsync(http);
            return;
        }
        // Only a file the delivery names, of a delivery this application holds now: the payload is already the requester
        // projection (public messages only), so an internal note's file is never reachable here.
        if (bot.Id is not { } app || delivery is null || delivery.OwnerApplicationId != app || delivery.Kind != DeliveryKinds.ChannelMessage
            || delivery.State != "claimed"
            || JsonSerializer.Deserialize<RelayChannelMessage>(delivery.PayloadJson, SupportJson.Options) is not { } payload
            || !payload.AttachmentIds.Contains(attachmentId))
        {
            await ApiResults.NotFound().ExecuteAsync(http);
            return;
        }
        var file = await tickets.GetAttachmentAsync(service.Tenant.Id, delivery.TicketNumber, attachmentId, http.RequestAborted);
        if (file is null || file.MessageVisibility != MessageVisibility.Public)
        {
            await ApiResults.NotFound().ExecuteAsync(http);
            return;
        }
        await using var read = await objects.OpenAsync(file.ObjectKey, http.RequestAborted);
        if (read is null)
        {
            await ApiResults.NotFound().ExecuteAsync(http);
            return;
        }
        http.Response.ContentType = file.Attachment.ContentType;
        http.Response.Headers.ContentDisposition = S3SupportObjectStore.ContentDispositionFor(file.Attachment.FileName);
        http.Response.Headers.XContentTypeOptions = "nosniff";
        if (read.Length is { } length) http.Response.ContentLength = length;
        await read.Content.CopyToAsync(http.Response.Body, http.RequestAborted);
    }

    /// <summary>
    /// Exactly the payload an erasure leaves on a relay it redacted (<c>{"redacted": true}</c>, fn_support_run_erasure). Only
    /// that: any other payload that doesn't read is a fault to see (a 500), never a message counted as gone.
    /// </summary>
    internal static bool IsRedacted(string payloadJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(payloadJson);
            return doc.RootElement is { ValueKind: JsonValueKind.Object } root
                   && root.EnumerateObject().Count() == 1
                   && root.TryGetProperty("redacted", out var redacted) && redacted.ValueKind == JsonValueKind.True;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static async Task<IResult> Delivered(HttpContext http, Guid deliveryId, ISupportOutboxStore outbox, BotApplicationSetting bot)
    {
        var service = http.Service();
        var request = await ServiceBodies.ReadAsync<DeliveryDeliveredRequest>(http.Request);
        if (bot.Id is not { } app) return ApiResults.NotFound();
        await outbox.CompleteAsync(service.Tenant.Id, deliveryId, DeliveryOwnerKinds.DiscordApp, app,
            request.DiscordMessageId.ToString(CultureInfo.InvariantCulture), http.RequestAborted);
        return Results.NoContent();
    }

    private static async Task<IResult> Failed(HttpContext http, Guid deliveryId, ISupportOutboxStore outbox, BotApplicationSetting bot)
    {
        var service = http.Service();
        var request = await ServiceBodies.ReadAsync<DeliveryFailedRequest>(http.Request);
        if (bot.Id is not { } app) return ApiResults.NotFound();
        await outbox.FailAsync(service.Tenant.Id, deliveryId, DeliveryOwnerKinds.DiscordApp, app, request.Reason, request.Retryable, http.RequestAborted);
        return Results.NoContent();
    }

    /// <summary>
    /// No answer, or a failure before the send: the claim's attempt is given back and the delivery
    /// waits. Support reads the code (<see cref="DeliveryReasons.WaitOf"/>): a send with no answer waits with no cap and
    /// holds the ticket's later relays; a step before the send with no answer waits with no cap; any other failure before
    /// the send counts once the delivery has waited 30 minutes (<c>fn_support_defer_delivery</c>).
    /// </summary>
    private static async Task<IResult> Deferred(HttpContext http, Guid deliveryId, ISupportOutboxStore outbox, BotApplicationSetting bot)
    {
        var service = http.Service();
        var request = await ServiceBodies.ReadAsync<DeliveryDeferredRequest>(http.Request);
        if (!DeliveryReasons.IsDeferralCode(request.Reason))
            throw new BadBodyException($"'reason' is a code of 1 to {DeliveryReasons.MaxDeferralCodeLength} characters, a-z and '_'.");
        if (bot.Id is not { } app) return ApiResults.NotFound();
        await outbox.DeferAsync(service.Tenant.Id, deliveryId, app, request.Reason, DeliveryReasons.WaitOf(request.Reason), http.RequestAborted);
        return Results.NoContent();
    }

    // ---- the commands ----

    private static async Task<IResult> Open(
        HttpContext http, ISupportTicketStore tickets, BotActors actors, ISupportTransportStore transport, BotApplicationSetting bot,
        SupportFanOut fanOut, SupportAccountStore accounts)
    {
        var service = http.Service();
        var ct = http.RequestAborted;
        var request = await ServiceBodies.ReadAsync<DiscordOpenTicketRequest>(http.Request);
        if (bot.Id is not { } app || request.ApplicationId != app || request.Discord.GuildId != request.GuildId) return ApiResults.NotFound();
        var actor = await actors.ActorAsync(service, request.ActorSub, request.Discord, ct);

        // Today's per-server cap on open tickets per person (ticket_discord_settings.max_open_per_requester); 0 is no cap.
        var settings = await transport.GetSettingsAsync(service.Tenant.Id, app, request.GuildId, ct);
        var counts = await tickets.CountsAsync(service.Tenant.Id, actor, ct);
        var cap = settings?.MaxOpenPerRequester ?? 3;
        if (cap > 0 && counts.Total - counts.Closed >= cap)
            return ApiResults.Error(StatusCodes.Status409Conflict, "too_many_open_tickets",
                $"You have {cap.ToString(CultureInfo.InvariantCulture)} open tickets here. Close one before opening another.");

        var subject = request.Subject.Trim();
        if (subject.Length is 0 or > RequesterRoutes.MaxSubject) throw new BadBodyException("'subject' is 1 to 300 characters.");
        var firstMessage = request.Content?.Trim() is { Length: > 0 } content ? content : subject;
        if (firstMessage.Length > RequesterRoutes.MaxContent) throw new BadBodyException("'content' is too long.");
        var created = await tickets.CreateAsync(service.Tenant.Id, new NewSupportTicket
        {
            RequesterIdentityId = actor,
            CategoryId = request.CategoryId,
            Subject = subject,
            Origin = "discord",
            CreatedVia = "discord",
            ClientRequestId = $"discord:{request.ChannelId}",
            ViaCaller = service.CallerId,
            Messages =
            [
                new NewSupportMessage
                {
                    AuthorIdentityId = actor,
                    AuthorRole = MessageAuthorRole.Requester,
                    Visibility = MessageVisibility.Public,
                    Content = firstMessage,
                    Origin = "discord",
                    ClientMessageId = $"discord-open:{request.ChannelId}",
                },
            ],
        }, ct);
        if (created.Created)
        {
            await transport.BindChannelAsync(service.Tenant.Id, created.Number, app, request.GuildId, request.ChannelId, actor, service.CallerId, ct);
            await fanOut.TicketCreatedAsync(service.Tenant.Id, created.Number);
        }
        return await DiscordTicketAsync(tickets, service, created.Number, ct, staff: false, accounts) is { } view ? ApiResults.Ok(view) : ApiResults.NotFound();
    }

    private static async Task<IResult> List(
        HttpContext http, ISupportTicketStore tickets, ISupportIdentityStore identities, BotActors actors, ISupportTransportStore transport, BotApplicationSetting bot)
    {
        var service = http.Service();
        var ct = http.RequestAborted;
        var actorSub = http.Request.Query["actorSub"].ToString();
        var actorFacts = ActorFactsFromQuery(http.Request);
        var facts = BotActors.Facts(service, actorFacts);
        var cursor = http.Request.Query["cursor"].ToString() is { Length: > 0 } c ? c : null;
        var (status, _, _) = RequesterRoutes.ListQuery(http.Request);

        var staff = await IsDiscordStaffAsync(service, facts, transport, bot, ct);
        Guid? actor = service.Tenant.Kind == SupportTenantKind.Community
            ? await actors.ActorAsync(service, null, actorFacts, ct)
            : await ServiceBodies.FindIdentityAsync(service, identities, actorSub, ct);
        SupportTicketPage page;
        if (staff)
            page = await tickets.ListForStaffAsync(service.Tenant.Id, new StaffTicketQuery { Status = status, Cursor = cursor }, ct);
        else if (actor is { } own)
            page = await tickets.ListForRequesterAsync(service.Tenant.Id, own, status, cursor, SupportTicketStore.MaxListPage, ct);
        else
            return ApiResults.Ok(new DiscordTicketPage([], null));

        return ApiResults.Ok(new DiscordTicketPage(page.Items.Select(row => DiscordView(row.Ticket, page.Names, staff)).ToArray(), page.NextCursor));
    }

    private static async Task<IResult> ChannelInfo(HttpContext http, string channelId, ISupportTicketStore tickets, ISupportTransportStore transport, BotApplicationSetting bot)
    {
        var service = http.Service();
        if (bot.Id is not { } app || !TrySnowflake(channelId, out var channel)) return ApiResults.NotFound();
        if (await transport.TicketForChannelAsync(service.Tenant.Id, app, channel, http.RequestAborted) is not { } number) return ApiResults.NotFound();
        var transcript = await tickets.GetTranscriptAsync(service.Tenant.Id, number, http.RequestAborted);
        if (transcript is null) return ApiResults.NotFound();
        var t = transcript.Ticket;
        // Priority and assignee are staff's (the Audience rule DiscordView keeps): shown only when the asker's Discord facts
        // say staff. Asked without facts (the bot finding a channel's ticket number), they are left out.
        var staff = http.Request.Query.ContainsKey("guildId")
            && await IsDiscordStaffAsync(service, BotActors.Facts(service, ActorFactsFromQuery(http.Request)), transport, bot, http.RequestAborted);
        var assignee = staff && t.AssigneeIdentityId is { } a ? transcript.Names.GetValueOrDefault(a)?.DisplayName : null;
        return ApiResults.Ok(new DiscordChannelInfo(t.Number, t.Subject, t.Status.ToWire(), staff ? t.Priority : "", t.CategoryName, assignee, t.CreatedAt));
    }

    private static async Task<IResult> Act(
        HttpContext http, long number, ISupportTicketStore tickets, ISupportIdentityStore identities, BotActors actors, ISupportTransportStore transport,
        BotApplicationSetting bot, SupportFanOut fanOut, TenantCapabilities capabilities, SupportAccountStore accounts)
    {
        var service = http.Service();
        var ct = http.RequestAborted;
        var request = await ServiceBodies.ReadAsync<DiscordTicketActionRequest>(http.Request);
        var facts = BotActors.Facts(service, request.Discord);
        var ticket = await tickets.GetAsync(service.Tenant.Id, number, ct);
        if (ticket is null) return ApiResults.NotFound();
        var actor = await actors.ActorAsync(service, request.ActorSub, request.Discord, ct);
        var staff = await IsDiscordStaffAsync(service, facts, transport, bot, ct);
        var isRequester = ticket.RequesterIdentityId == actor;
        if (!staff && !(isRequester && request.Action == "close")) return ApiResults.Error(StatusCodes.Status403Forbidden, SupportErrorCodes.MissingCapability);

        switch (request.Action)
        {
            case "close":
                await StatusAsync(tickets, fanOut, service, number, actor, staff ? StatusActor.Staff : StatusActor.Requester, TicketStatus.Closed, ct);
                break;
            case "status":
                if (request.Status is null || !SupportVocabulary.TryParseStatus(request.Status, out var to)) throw new BadBodyException("'status' isn't a ticket status.");
                await StatusAsync(tickets, fanOut, service, number, actor, StatusActor.Staff, to, ct);
                break;
            case "reopen":
            {
                var note = string.IsNullOrWhiteSpace(request.Reason) ? "Reopened from Discord." : request.Reason.Trim();
                if (note.Length > 2000) throw new BadBodyException("'reason' is at most 2000 characters.");
                if (TicketStateMachine.Apply(TicketLifecycle.From(ticket), new LifecycleAction.Reopen(note)) is LifecycleOutcome.Refused refused)
                    return ApiResults.Refused(refused);
                await tickets.ReopenAsync(service.Tenant.Id, number, actor, note, service.CallerId, ct);
                // The bot made a channel (or brought its thread back) for the reopened ticket: it carries the replies again.
                if (request.ChannelId is { } channel && bot.Id is { } reopenApp && ticket.Binding is null)
                {
                    if (!TrySnowflake(BotActors.Id(channel), out _)) throw new BadBodyException("'channelId' is a Discord id.");
                    await transport.BindChannelAsync(service.Tenant.Id, number, reopenApp, facts.GuildId, channel, actor, service.CallerId, ct);
                }
                if (await tickets.GetAsync(service.Tenant.Id, number, ct) is { } reopened)
                    await fanOut.StatusChangedAsync(service.Tenant.Id, reopened, FanOutActor.Staff);
                break;
            }
            case "bind":
            {
                // A reopened ticket whose channel went: the bot made it a new one.
                if (!staff) return ApiResults.Error(StatusCodes.Status403Forbidden, SupportErrorCodes.MissingCapability);
                if (request.ChannelId is not { } bindChannel || !BotActors.IsSnowflake(bindChannel) || bot.Id is not { } bindApp)
                    throw new BadBodyException("'channelId' is required for bind.");
                if (ticket.Status == TicketStatus.Closed) return ApiResults.Error(StatusCodes.Status409Conflict, "ticket_closed", "Reopen the ticket first.");
                if (ticket.Binding is not null) return ApiResults.Error(StatusCodes.Status409Conflict, "already_bound", "The ticket already has a channel.");
                await transport.BindChannelAsync(service.Tenant.Id, number, bindApp, facts.GuildId, bindChannel, actor, service.CallerId, ct);
                break;
            }
            case "assign":
                Guid? assignee = null;
                if (service.Tenant.Kind == SupportTenantKind.Community)
                {
                    if (request.AssigneeSub is not null) throw new BadBodyException("A community's assignee is 'assigneeDiscordUserId'.");
                    if (request.AssigneeDiscordUserId is { } assigneeUser)
                    {
                        if (!BotActors.IsSnowflake(assigneeUser)) throw new BadBodyException("'assigneeDiscordUserId' is a Discord id.");
                        if (request.AssigneeFacts is { } seen && (seen.UserId != assigneeUser || seen.RoleIds.Count > 250 || seen.RoleIds.Any(r => !BotActors.IsSnowflake(r))))
                            throw new BadBodyException("'assigneeFacts' are the assignee's.");
                        assignee = await actors.MemberAsync(service, assigneeUser, null,
                            request.AssigneeFacts is { Present: true } f ? new DiscordStaffFacts(facts.GuildId, f.IsAdministrator, f.RoleIds.ToArray()) : null, ct);
                        // Only someone who works this community's tickets (a role given here, or the server's rule from
                        // what the bot last saw of them) is assigned one.
                        var names = await identities.GetNamesAsync([assignee.Value], ct);
                        var assigneeCaps = names.GetValueOrDefault(assignee.Value)?.Subject is { } subject
                            ? await capabilities.CommunityAsync(service.Tenant, subject, ct)
                            : null;
                        if (assigneeCaps?.Grants(SupportCapabilities.TicketAct) != true)
                            return ApiResults.Error(StatusCodes.Status409Conflict, "assignee_not_staff", "Only a staff member can be assigned a ticket.");
                    }
                }
                else
                {
                    // The integrated tenant. Asked before the person gets an identity row here, so a refused name leaves
                    // nothing behind. Asked of the person the ticket would go to: a merged subject is assigned as the one it
                    // was merged into, so that one's subject is the one asked, and the ticket goes only to the identity that
                    // was asked about.
                    // An assignee named the community's way would otherwise read as "unassign".
                    if (request.AssigneeDiscordUserId is not null) throw new BadBodyException("This tenant's assignee is 'assigneeSub'.");
                    Guid? asked = null;
                    string? askedSubject = null;
                    if (request.AssigneeSub is { } someone && someone != request.ActorSub)
                    {
                        askedSubject = someone;
                        if (await ServiceBodies.FindIdentityAsync(service, identities, someone, ct) is { } known)
                        {
                            asked = known;
                            // An identity with no subject is erased: no one to ask, so no one to give it to.
                            askedSubject = (await identities.GetNamesAsync([known], ct)).GetValueOrDefault(known)?.Subject;
                        }
                        if (await AssigneeRule.RefusalAsync(capabilities, service.Tenant, askedSubject, ct) is { } notStaff) return notStaff;
                    }
                    assignee = request.AssigneeSub is { } sub ? await ServiceBodies.IdentityAsync(service, identities, sub, ct) : null;
                    // A merge that landed while the adapter was asked moves the subject to someone no one asked about.
                    if (askedSubject is not null && assignee is { } resolved
                        && (asked is { } pinned ? resolved != pinned
                            : (await identities.GetNamesAsync([resolved], ct)).GetValueOrDefault(resolved)?.Subject != askedSubject))
                        return ApiResults.Error(StatusCodes.Status409Conflict, HostCodes.AssigneeNotStaff, "That person can't take tickets.");
                }
                await tickets.AssignAsync(service.Tenant.Id, number, actor, assignee, service.CallerId, ct);
                if (await tickets.GetAsync(service.Tenant.Id, number, ct) is { } assigned)
                {
                    if (assigned.Status != ticket.Status) await fanOut.StatusChangedAsync(service.Tenant.Id, assigned, FanOutActor.System);
                    else await fanOut.StaffChangeAsync(service.Tenant.Id, assigned);
                }
                break;
            case "note":
                if (string.IsNullOrWhiteSpace(request.Content)) throw new BadBodyException("'content' is required for a note.");
                await tickets.AddMessageAsync(service.Tenant.Id, number, new NewSupportMessage
                {
                    AuthorIdentityId = actor,
                    AuthorRole = MessageAuthorRole.Staff,
                    Visibility = MessageVisibility.Internal,
                    Content = request.Content,
                    Origin = "discord",
                }, service.CallerId, ct);
                if (await tickets.GetAsync(service.Tenant.Id, number, ct) is { } noted) await fanOut.StaffChangeAsync(service.Tenant.Id, noted);
                break;
            default:
                throw new BadBodyException("'action' is close, reopen, bind, status, assign or note.");
        }
        return await DiscordTicketAsync(tickets, service, number, ct, staff, accounts) is { } view ? ApiResults.Ok(view) : ApiResults.NotFound();
    }

    private static async Task<IResult> Categories(HttpContext http, ISupportCategoryStore categories)
    {
        var list = await categories.ListAsync(http.Service().Tenant.Id, includeInactive: false, http.RequestAborted);
        return ApiResults.Ok<IReadOnlyList<DiscordCategory>>(list.Where(c => c.AcceptsIntake).Select(Category).ToArray());
    }

    private static async Task<IResult> CreateCategory(HttpContext http, ISupportCategoryStore categories, ISupportTransportStore transport, BotApplicationSetting bot, BotActors actors)
    {
        var service = http.Service();
        var request = await ServiceBodies.ReadAsync<DiscordCategoryCreateRequest>(http.Request);
        await actors.ActorAsync(service, request.ActorSub, request.Discord, http.RequestAborted);
        if (!await IsDiscordStaffAsync(service, BotActors.Facts(service, request.Discord), transport, bot, http.RequestAborted))
            return ApiResults.Error(StatusCodes.Status403Forbidden, SupportErrorCodes.MissingCapability);
        if (!SupportVocabulary.IsPriority(request.DefaultPriority)) throw new BadBodyException("'defaultPriority' isn't a priority.");
        var id = await categories.CreateAsync(service.Tenant.Id, new SupportCategoryChange
        {
            Name = request.Name.Trim(),
            Description = request.Description,
            Emoji = request.Emoji,
            DefaultPriority = request.DefaultPriority,
        }, http.RequestAborted);
        return await categories.GetAsync(service.Tenant.Id, id, http.RequestAborted) is { } created ? ApiResults.Ok(Category(created)) : ApiResults.NotFound();
    }

    private static async Task<IResult> DeactivateCategory(HttpContext http, Guid categoryId, ISupportCategoryStore categories, ISupportTransportStore transport, BotApplicationSetting bot, BotActors actors)
    {
        var service = http.Service();
        var request = await ServiceBodies.ReadAsync<DiscordActorRequest>(http.Request);
        await actors.ActorAsync(service, request.ActorSub, request.Discord, http.RequestAborted);
        if (!await IsDiscordStaffAsync(service, BotActors.Facts(service, request.Discord), transport, bot, http.RequestAborted))
            return ApiResults.Error(StatusCodes.Status403Forbidden, SupportErrorCodes.MissingCapability);
        if (await categories.GetAsync(service.Tenant.Id, categoryId, http.RequestAborted) is null) return ApiResults.NotFound();
        await categories.DeactivateAsync(service.Tenant.Id, categoryId, http.RequestAborted);
        return Results.NoContent();
    }

    private static async Task<IResult> GetSettings(HttpContext http, ISupportTransportStore transport, BotApplicationSetting bot)
    {
        var service = http.Service();
        var facts = BotActors.Facts(service, ActorFactsFromQuery(http.Request));
        if (!TrySnowflake(http.Request.Query["guildId"].ToString(), out var guild) || facts.GuildId != guild) throw new BadBodyException("'guildId' is required.");
        if (!await IsDiscordStaffAsync(service, facts, transport, bot, http.RequestAborted))
            return ApiResults.Error(StatusCodes.Status403Forbidden, SupportErrorCodes.MissingCapability);
        if (bot.Id is not { } app || await transport.GetSettingsAsync(service.Tenant.Id, app, guild, http.RequestAborted) is not { } settings)
            return ApiResults.NotFound();
        return ApiResults.Ok(Settings(settings));
    }

    private static async Task<IResult> PutSettings(HttpContext http, ISupportTransportStore transport, BotApplicationSetting bot, BotActors actors,
        SupportDiscordBotStore botStore, SupportAccountStore accounts)
    {
        var service = http.Service();
        var request = await ServiceBodies.ReadAsync<DiscordSettingsPutRequest>(http.Request);
        if (request.Discord.GuildId != request.Settings.GuildId) throw new BadBodyException("The facts and the settings name different servers.");
        await actors.ActorAsync(service, request.ActorSub, request.Discord, http.RequestAborted);
        if (!await IsDiscordStaffAsync(service, BotActors.Facts(service, request.Discord), transport, bot, http.RequestAborted))
            return ApiResults.Error(StatusCodes.Status403Forbidden, SupportErrorCodes.MissingCapability);
        if (bot.Id is not { } app) return ApiResults.NotFound();
        var s = request.Settings;
        if (!DiscordTicketModes.IsMode(s.TicketMode)) throw new BadBodyException("'ticketMode' is channel or thread.");
        if (s.WelcomeMessage is { Length: > 2000 }) throw new BadBodyException("'welcomeMessage' is at most 2000 characters.");
        // @everyone's role id is the server's own: as a staff role it would make every member staff, on the web desk too.
        if (s.SupportRoleId == s.GuildId || s.AdminRoleId == s.GuildId) throw new BadBodyException("@everyone can't be a staff role.");
        var rolesChange = false;
        if (service.Tenant.Kind == SupportTenantKind.Community)
        {
            // On a community the staff roles are the web desk's staff rule too: changing them from Discord is the server's
            // Administrators' (as the console's is its managers'), never any staffer's, and it is logged like the console's.
            var before = await transport.GetSettingsAsync(service.Tenant.Id, app, s.GuildId, http.RequestAborted);
            rolesChange = before?.SupportRoleId != s.SupportRoleId || before?.AdminRoleId != s.AdminRoleId;
            if (rolesChange && !request.Discord.IsAdministrator)
                return ApiResults.Error(StatusCodes.Status403Forbidden, "staff_roles_admin_only", "Only the server's Administrators change which roles are staff.");
        }
        // A PUT is the whole configuration: an id left null is cleared (the function's 0), a missing welcome too ("").
        await transport.UpsertSettingsAsync(service.Tenant.Id, app, s.GuildId, new SupportDiscordSettingsChange
        {
            TicketChannelCategoryId = s.TicketChannelCategoryId ?? 0,
            LogChannelId = s.LogChannelId ?? 0,
            AdminRoleId = s.AdminRoleId ?? 0,
            SupportRoleId = s.SupportRoleId ?? 0,
            MaxOpenPerRequester = s.MaxOpenPerRequester,
            WelcomeMessage = s.WelcomeMessage ?? "",
        }, http.RequestAborted);
        await botStore.SetTicketModeAsync(service.Tenant.Id, app, s.GuildId, s.TicketMode, http.RequestAborted);
        if (rolesChange && request.Discord.UserId is { } changer)
            await botStore.LogStaffRolesAsync(service.Tenant.Id, await accounts.AccountForDiscordAsync(changer, BotActors.Name(request.Discord.DisplayName), http.RequestAborted),
                s.SupportRoleId, s.AdminRoleId, http.RequestAborted);
        return await transport.GetSettingsAsync(service.Tenant.Id, app, s.GuildId, http.RequestAborted) is { } stored
            ? ApiResults.Ok(Settings(stored))
            : ApiResults.NotFound();
    }

    // ---- capture ----

    private static async Task<IResult> Capture(
        HttpContext http, string channelId, ISupportTicketStore tickets, ISupportIdentityStore identities, BotActors actors, ISupportTransportStore transport,
        BotApplicationSetting bot, SupportFanOut fanOut)
    {
        var service = http.Service();
        var ct = http.RequestAborted;
        var request = await ServiceBodies.ReadAsync<DiscordMessageCaptureRequest>(http.Request);
        var facts = BotActors.Facts(service, request.Discord);
        if (bot.Id is not { } app || !TrySnowflake(channelId, out var channel)) return ApiResults.NotFound();
        if (await transport.TicketForChannelAsync(service.Tenant.Id, app, channel, ct) is not { } number) return ApiResults.NotFound();
        var ticket = await tickets.GetAsync(service.Tenant.Id, number, ct);
        if (ticket is null) return ApiResults.NotFound();

        Guid author;
        if (service.Tenant.Kind == SupportTenantKind.Community)
        {
            // Every Discord member is someone in a community: their account is met here if it wasn't before.
            if (request.ActorSub is not null) throw new BadBodyException("A community's author is 'discordUserId'; 'actorSub' is not taken.");
            if (!BotActors.IsSnowflake(request.DiscordUserId) || request.Discord.UserId is { } said && said != request.DiscordUserId)
                throw new BadBodyException("'discordUserId' is the author's Discord id.");
            author = await actors.MemberAsync(service, request.DiscordUserId, request.Discord.DisplayName, facts, ct);
        }
        else
        {
            // An unlinked Discord author has no platform identity: today's bot drops the message, and so does Support.
            if (request.ActorSub is not { } sub) return ApiResults.Ok(new DiscordMessageCaptureResponse(false));
            author = await ServiceBodies.IdentityAsync(service, identities, sub, ct);
        }
        var settings = await transport.GetSettingsAsync(service.Tenant.Id, app, request.Discord.GuildId, ct);
        var caller = new SupportCaller.Service(service.CallerId, null, facts);
        var role = SupportAuthorizer.DiscordAuthorRole(caller, settings?.StaffRoles, ticket, author);
        if (role is not { } authorRole) return ApiResults.Ok(new DiscordMessageCaptureResponse(false));

        var added = await tickets.AddMessageAsync(service.Tenant.Id, number, new NewSupportMessage
        {
            AuthorIdentityId = author,
            AuthorRole = authorRole,
            Visibility = MessageVisibility.Public,
            Content = request.Content,
            Origin = "discord",
            DiscordMessageId = request.DiscordMessageId,
        }, service.CallerId, ct);
        if (!added.Duplicate && await tickets.GetAsync(service.Tenant.Id, number, ct) is { } after)
        {
            var page = await tickets.GetMessagesAsync(service.Tenant.Id, number, publicOnly: false, added.Seq + 1, 1, ct);
            if (page.Messages.FirstOrDefault(m => m.Id == added.MessageId) is { } stored)
                await fanOut.MessageAddedAsync(service.Tenant.Id, after, stored, page.Attachments, page.Names, added.StatusChanged,
                    authorRole == MessageAuthorRole.Staff ? FanOutActor.Staff : FanOutActor.Requester);
        }
        return ApiResults.Ok(new DiscordMessageCaptureResponse(!added.Duplicate, authorRole.ToWire()));
    }

    private static async Task<IResult> CaptureFile(
        HttpContext http, string channelId, string discordMessageId, ISupportTicketStore tickets, ISupportTransportStore transport,
        ISupportUploadStore uploads, ISupportObjectStore objects, AttachmentPipeline pipeline, BotApplicationSetting bot)
    {
        var service = http.Service();
        var ct = http.RequestAborted;
        if (bot.Id is not { } app || !TrySnowflake(channelId, out var channel) || !TrySnowflake(discordMessageId, out var messageId))
            return ApiResults.NotFound();
        if (!TrySnowflake(http.Request.Headers[HttpSupportServiceClient.DiscordAttachmentIdHeader].ToString(), out var discordAttachmentId))
            throw new BadBodyException($"{HttpSupportServiceClient.DiscordAttachmentIdHeader} is required.");
        var fileName = Uri.UnescapeDataString(http.Request.Headers[HttpSupportServiceClient.FileNameHeader].ToString()).Trim();
        if (fileName.Length is 0 or > 255) throw new BadBodyException($"{HttpSupportServiceClient.FileNameHeader} is required.");
        var contentType = http.Request.ContentType?.Split(';')[0].Trim() ?? "application/octet-stream";
        if (contentType.Length > 100) throw new BadBodyException("The Content-Type is too long.");
        if (!objects.IsConfigured) return ApiResults.Error(StatusCodes.Status503ServiceUnavailable, HostCodes.StorageUnavailable);

        if (await transport.TicketForChannelAsync(service.Tenant.Id, app, channel, ct) is not { } number
            || await tickets.GetAsync(service.Tenant.Id, number, ct) is not { } ticket)
            return ApiResults.NotFound();

        // The bytes, hashed as they arrive, into a temporary file (a seekable body for the bucket), capped at the ceiling.
        await using var body = await AttachmentPipeline.BufferAsync(http.Request.Body, service.Tenant.AttachmentCeilingBytes, ct);
        if (body.TooLarge) return ApiResults.Error(StatusCodes.Status413PayloadTooLarge, "file_too_large");

        // Written straight to a final key: no policy ever named it, so no seal is needed (Discord files).
        var key = AttachmentPipeline.FinalKey(service.Tenant.Id, ticket.Id);
        await objects.PutAsync(key, body.Content, contentType, ct);
        try
        {
            var (_, duplicate) = await uploads.AddDiscordAttachmentAsync(service.Tenant.Id,
                new DiscordAttachmentWrite(messageId, key, fileName, body.SizeBytes, contentType, discordAttachmentId, body.Sha256), ct);
            if (duplicate) await pipeline.DeleteQuietlyAsync([key]);
        }
        catch
        {
            await pipeline.DeleteQuietlyAsync([key]);
            throw;
        }
        return Results.NoContent();
    }

    private static async Task<IResult> Destroyed(HttpContext http, string channelId, ISupportTicketStore tickets, ISupportTransportStore transport,
        BotApplicationSetting bot, SupportFanOut fanOut)
    {
        var service = http.Service();
        var ct = http.RequestAborted;
        if (bot.Id is not { } app || !TrySnowflake(channelId, out var channel)) return Results.NoContent();
        if (await transport.TicketForChannelAsync(service.Tenant.Id, app, channel, ct) is not { } number) return Results.NoContent();
        // Today's behaviour: a channel deleted outside the bot closes its ticket as system.
        var result = await tickets.SetStatusAsync(service.Tenant.Id, number, null, StatusActor.System, TicketStatus.Closed, service.CallerId, ct);
        await transport.UnbindChannelAsync(service.Tenant.Id, number, "channel_deleted", null, service.CallerId, ct);
        if (result.Changed && await tickets.GetAsync(service.Tenant.Id, number, ct) is { } after)
            await fanOut.StatusChangedAsync(service.Tenant.Id, after, FanOutActor.System);
        return Results.NoContent();
    }

    // ---- plumbing ----

    private static async Task StatusAsync(ISupportTicketStore tickets, SupportFanOut fanOut, ServiceContext service, long number, Guid actor,
        StatusActor role, TicketStatus to, CancellationToken ct)
    {
        var result = await tickets.SetStatusAsync(service.Tenant.Id, number, actor, role, to, service.CallerId, ct);
        // The bot removes its own channel on a Discord close; the fan-out's channel_close is for a close made elsewhere.
        if (result.Changed && await tickets.GetAsync(service.Tenant.Id, number, ct) is { } after)
            await fanOut.StatusChangedAsync(service.Tenant.Id, after, FanOutActor.System);
    }

    private static async Task<bool> IsDiscordStaffAsync(ServiceContext service, DiscordStaffFacts facts, ISupportTransportStore transport, BotApplicationSetting bot, CancellationToken ct)
    {
        if (bot.Id is not { } app) return false;
        var settings = await transport.GetSettingsAsync(service.Tenant.Id, app, facts.GuildId, ct);
        return SupportAuthorizer.IsDiscordStaff(new SupportCaller.Service(service.CallerId, null, facts), service.Route, settings?.StaffRoles);
    }

    private static DiscordActorFacts ActorFactsFromQuery(HttpRequest request)
    {
        var q = request.Query;
        if (!TrySnowflake(q["guildId"].ToString(), out var guild)) throw new BadBodyException("'guildId' is required.");
        var roles = q["roles"].ToString() is { Length: > 0 } list
            ? list.Split(',').Select(r => TrySnowflake(r, out var id) ? id : throw new BadBodyException("'roles' must be Discord ids.")).ToArray()
            : [];
        ulong? user = q["userId"].ToString() is { Length: > 0 } u
            ? TrySnowflake(u, out var userId) ? userId : throw new BadBodyException("'userId' is a Discord id.")
            : null;
        return new DiscordActorFacts(guild, string.Equals(q["administrator"].ToString(), "true", StringComparison.Ordinal), roles, user,
            q["name"].ToString() is { Length: > 0 } name ? name : null);
    }

    private static async Task<DiscordTicket?> DiscordTicketAsync(ISupportTicketStore tickets, ServiceContext service, long number, CancellationToken ct,
        bool staff, SupportAccountStore? accounts = null)
    {
        var transcript = await tickets.GetTranscriptAsync(service.Tenant.Id, number, ct);
        if (transcript is null) return null;
        var view = DiscordView(transcript.Ticket, transcript.Names, staff);
        // On a community the requester is an account; its Discord login is who the bot gives a reopened ticket's channel.
        if (accounts is not null && service.Tenant.Kind == SupportTenantKind.Community
            && transcript.Names.GetValueOrDefault(transcript.Ticket.RequesterIdentityId)?.Subject is { } subject
            && Guid.TryParseExact(subject, "D", out var account)
            && (await accounts.AccountAsync(account, ct))?.Logins.FirstOrDefault(l => l.Provider == "discord") is { } login
            && ulong.TryParse(login.ProviderAccountId, NumberStyles.None, CultureInfo.InvariantCulture, out var discordUser))
            view = view with { RequesterDiscordUserId = discordUser };
        return view;
    }

    private static DiscordTicket DiscordView(SupportTicketRecord t, IReadOnlyDictionary<Guid, SupportIdentityName> names, bool staff) => new(
        // A requester on Discord sees what the site shows them: no priority and no assignee.
        t.Number, t.Subject, t.Status.ToWire(), staff ? t.Priority : "", t.CategoryName,
        staff && t.AssigneeIdentityId is { } a ? names.GetValueOrDefault(a)?.DisplayName : null,
        t.CreatedAt, t.Binding?.ChannelId);

    private static DiscordCategory Category(SupportCategoryRecord c) => new(c.Id, c.Name, c.Description, c.Emoji, c.IsActive, c.DefaultPriority);

    internal static DiscordTicketSettings Settings(SupportDiscordSettings s) =>
        new(s.GuildId, s.TicketChannelCategoryId, s.LogChannelId, s.AdminRoleId, s.SupportRoleId, s.MaxOpenPerRequester, s.WelcomeMessage, s.TicketMode);

    private static bool TrySnowflake(string? text, out ulong id) =>
        ulong.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out id) && id is > 0 and <= long.MaxValue;
}
