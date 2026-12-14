using AgentSupport.Core.Lifecycle;
using AgentSupport.Core.Persistence;
using AgentSupport.Core.Tickets;
using AgentSupport.Api.Auth;
using AgentSupport.Api.Fanout;
using AgentSupport.Api.Http;
using AgentSupport.Api.Storage;
using Microsoft.AspNetCore.Http;

namespace AgentSupport.Api.Routes;

/// <summary>
/// One message send with its files, for either audience (<c>POST …/messages</c>, seal at send).
/// </summary>
/// <remarks>
/// Order: a repeat of a stored send answers that message and seals nothing → the status machine judges the
/// message (409 with the current status, before any copy) → the upload records (404 not theirs, 409 lapsed) → seal → one
/// insert of the message and its files → the staging objects go → the fan-out. A refusal at the insert deletes the
/// sealed copies and the staging objects and stores nothing.
/// </remarks>
internal static class MessageSender
{
    public static async Task<IResult> SendAsync(
        HttpContext http,
        PersonContext person,
        SupportTicketRecord ticket,
        JsonBody body,
        NewSupportMessage message,
        FanOutActor actor,
        ISupportTicketStore tickets,
        AttachmentPipeline attachments,
        TicketViews views,
        SupportFanOut fanOut)
    {
        var ct = http.RequestAborted;
        var uploadIds = body.Guids("uploadIds", 10) ?? [];

        if (message.ClientMessageId is { } clientId
            && await tickets.FindMessageByClientIdAsync(person.Tenant.Id, ticket.Number, clientId, ct) is { } storedSeq)
            return await Answer(views, person, ticket.Number, storedSeq, ct);

        var judged = TicketStateMachine.Apply(TicketLifecycle.From(ticket),
            new LifecycleAction.PostMessage(message.AuthorRole, message.Visibility, message.IsAssistant, message.SetWaiting));
        if (judged is LifecycleOutcome.Refused refused) return ApiResults.Refused(refused);
        if (string.IsNullOrWhiteSpace(message.Content) && uploadIds.Count == 0)
            return ApiResults.Error(StatusCodes.Status422UnprocessableEntity, "content_required", "Write a message or attach a file.");

        var records = await attachments.RecordsAsync(person.Tenant.Id, person.Caller.IdentityId, uploadIds, ticket.Id, ct);
        var sealedFiles = await attachments.SealAsync(person.Tenant.Id, ticket.Id, records, ct);

        AddedMessage added;
        try
        {
            added = await tickets.AddMessageAsync(person.Tenant.Id, ticket.Number,
                message with { Attachments = sealedFiles.Select(f => f.Upload).ToArray() }, cancellationToken: ct);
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

        if (added.Duplicate)
        {
            // A concurrent repeat stored first: these copies are nobody's.
            await attachments.AfterRefusedAsync(sealedFiles, records, includeStaging: false);
            return await Answer(views, person, ticket.Number, added.Seq, ct);
        }
        await attachments.AfterSentAsync(sealedFiles);

        var page = await tickets.GetMessagesAsync(person.Tenant.Id, ticket.Number, publicOnly: false, added.Seq + 1, 1, ct);
        var after = await tickets.GetAsync(person.Tenant.Id, ticket.Number, ct);
        if (after is not null && page.Messages.FirstOrDefault(m => m.Id == added.MessageId) is { } stored)
            await fanOut.MessageAddedAsync(person.Tenant.Id, after, stored, page.Attachments, page.Names, added.StatusChanged, actor);

        return await Answer(views, person, ticket.Number, added.Seq, ct, StatusCodes.Status201Created);
    }

    private static async Task<IResult> Answer(TicketViews views, PersonContext person, long number, long seq, CancellationToken ct, int status = StatusCodes.Status201Created) =>
        await views.MessageAsync(person, number, seq, ct) is { } view ? ApiResults.Ok(view, status) : ApiResults.NotFound();
}
