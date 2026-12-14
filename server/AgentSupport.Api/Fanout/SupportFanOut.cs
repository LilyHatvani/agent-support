using System.Text.Json;
using AgentSupport.Core.Logging;
using AgentSupport.Client;
using AgentSupport.Client.Wire;
using AgentSupport.Core.Persistence;
using AgentSupport.Core.Projection;
using AgentSupport.Core.Tickets;
using ILogger = AgentSupport.Core.Logging.ILogger;
using ILoggerFactory = AgentSupport.Core.Logging.ILoggerFactory;

namespace AgentSupport.Api.Fanout;

/// <summary>Who caused a status change: the requester's own close needs no notification of it.</summary>
public enum FanOutActor
{
    Requester,
    Staff,
    System,
}

/// <summary>
/// The outbox writes that follow a ticket write (<c>support_deliveries</c>): the requester's the platform event stream and
/// notification inbox (<c>user-events</c>, <c>notifications</c>), the staff re-publish (<c>staff-events</c>, so
/// Today keeps updating live), and the Discord relay for a bound ticket (<c>channel_message</c>, <c>channel_close</c>).
/// Every payload is projected before it is written: ids and the requester's subject only, a masked staff reply
/// carries no author, and an internal note reaches nothing but the staff re-publish (the schema refuses
/// the rest too, <c>message_internal</c>).
/// </summary>
/// <remarks>
/// The write it follows has committed: a failure here is logged and never fails the person's request. A Discord relay
/// before the integrated tenant has its delivery owner (set at) is expected and logged at Debug.
/// </remarks>
public sealed class SupportFanOut(ISupportOutboxStore outbox, ISupportIdentityStore identities, ISupportTenantStore tenants, ILoggerFactory loggerFactory)
{
    private readonly ILogger _logger = loggerFactory.Create<SupportFanOut>();

    /// <summary>Per tenant, whether its people are the adapter's (a tenant's capability source never changes).</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, bool> _adapterTenants = new();

    /// <summary>A ticket was opened.</summary>
    public Task TicketCreatedAsync(Guid tenantId, long number) =>
        StaffEventAsync(tenantId, number, SupportAdapterVocabulary.EventTicketStatus, "open", $"c:{number}");

    /// <summary>
    /// A message was stored (not a repeat), with the ticket as it now stands. <paramref name="strict"/>: what tells the
    /// requester (their event and notification, and the read of who they are) throws instead of being logged, so a caller
    /// whose whole point is telling them ("Ask the reporter") answers no success while nobody was told, and its idempotent
    /// repeat completes it (third adversary, 2026-11-25).
    /// </summary>
    public async Task MessageAddedAsync(
        Guid tenantId, SupportTicketRecord ticket, SupportMessageRecord message, IReadOnlyList<SupportAttachmentRecord> attachments,
        IReadOnlyDictionary<Guid, SupportIdentityName> names, bool statusChanged, FanOutActor actor, bool strict = false)
    {
        var key = $"m:{message.Id:N}";
        await StaffEventAsync(tenantId, ticket.Number, SupportAdapterVocabulary.EventTicketMessage, ticket.Status.ToWire(), key);
        if (message.Visibility != MessageVisibility.Public) return;

        if (message.AuthorRole is MessageAuthorRole.Staff or MessageAuthorRole.System && Audience.RequesterMessageEvent(ticket, message) is { } toRequester)
        {
            var requester = await RequesterSubjectAsync(ticket, strict);
            if (requester is not null)
            {
                await EnqueueAsync(tenantId, ticket.Number, DeliveryKinds.UserEvent, new UserEventRequest(requester, toRequester.Kind, ticket.Number),
                    key + ":ue", recipient: ticket.RequesterIdentityId, messageId: message.Id, strict: strict);
                if (message.AuthorRole == MessageAuthorRole.Staff)
                {
                    // A masked reply names nobody: the notification is from "Support", never the staffer.
                    var triggeredBy = message.StaffMasked || message.AuthorIdentityId is not { } author ? null : names.GetValueOrDefault(author)?.Subject;
                    await EnqueueAsync(tenantId, ticket.Number, DeliveryKinds.Notification,
                        new NotificationRequest(requester, SupportAdapterVocabulary.NotifyStaffReply, ticket.Number, ticket.Status.ToWire(), triggeredBy),
                        key + ":nt", recipient: ticket.RequesterIdentityId, messageId: message.Id, strict: strict);
                }
            }
        }

        // A message that came from Discord is already there; a web one goes to the bound channel, as the requester sees it.
        if (ticket.Binding is not null && message.Origin == "web"
            && Audience.RelayPayload(ticket, message, attachments, names) is { } relay)
        {
            await EnqueueDiscordAsync(tenantId, ticket.Number, DeliveryKinds.ChannelMessage, JsonSerializer.Serialize(relay), key + ":dc", message.Id);
        }

        // The status a staff reply moved rides on the reply's own notification (one per reply, as today); its event still goes.
        if (statusChanged) await StatusChangedAsync(tenantId, ticket, actor, key, notify: message.AuthorRole != MessageAuthorRole.Staff);
    }

    /// <summary>A status changed by hand (or by a reopen), with the ticket as it now stands.</summary>
    public async Task StatusChangedAsync(Guid tenantId, SupportTicketRecord ticket, FanOutActor actor, string? cause = null, bool notify = true)
    {
        var key = cause is null ? $"s:{Guid.NewGuid():N}" : cause + ":s";
        var status = ticket.Status.ToWire();
        await StaffEventAsync(tenantId, ticket.Number, SupportAdapterVocabulary.EventTicketStatus, status, key);

        var requester = await RequesterSubjectAsync(ticket);
        if (requester is not null)
        {
            await EnqueueAsync(tenantId, ticket.Number, DeliveryKinds.UserEvent,
                new UserEventRequest(requester, SupportAdapterVocabulary.EventTicketStatus, ticket.Number, status), key + ":ue",
                recipient: ticket.RequesterIdentityId);
            if (notify && actor != FanOutActor.Requester)
                await EnqueueAsync(tenantId, ticket.Number, DeliveryKinds.Notification,
                    new NotificationRequest(requester, SupportAdapterVocabulary.NotifyStatusChange, ticket.Number, status), key + ":nt",
                    recipient: ticket.RequesterIdentityId);
        }

        // Closing on the web removes the Discord channel, as today (the previous relay.CleanupClosedChannelsAsync).
        if (ticket.Status == TicketStatus.Closed && ticket.Binding is not null && actor != FanOutActor.System)
        {
            var close = JsonSerializer.Serialize(new RelayChannelClose { TicketNumber = ticket.Number, Reason = "closed" });
            await EnqueueDiscordAsync(tenantId, ticket.Number, DeliveryKinds.ChannelClose, close, key + ":dx", messageId: null);
        }
    }

    /// <summary>An assignment or another staff-only change: Today and the inbox re-read the ticket.</summary>
    public Task StaffChangeAsync(Guid tenantId, SupportTicketRecord ticket) =>
        StaffEventAsync(tenantId, ticket.Number, SupportAdapterVocabulary.EventTicketStatus, ticket.Status.ToWire(), $"x:{Guid.NewGuid():N}");

    private Task StaffEventAsync(Guid tenantId, long number, string kind, string? status, string key) =>
        EnqueueAsync(tenantId, number, DeliveryKinds.StaffEvent, new StaffEventRequest(kind, number, status), key + ":se", recipient: null);

    private async Task<string?> RequesterSubjectAsync(SupportTicketRecord ticket, bool strict = false)
    {
        try
        {
            var names = await identities.GetNamesAsync([ticket.RequesterIdentityId]);
            return names.GetValueOrDefault(ticket.RequesterIdentityId)?.Subject;
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !strict)
        {
            _logger.Log(LogLevel.Warning, ex, $"Couldn't read ticket #{ticket.Number}'s requester for its events.");
            return null;
        }
    }

    private async Task EnqueueAsync<T>(Guid tenantId, long number, string kind, T payload, string key, Guid? recipient, Guid? messageId = null, bool strict = false)
    {
        // Events and notifications go to the adapter, which serves the integrated tenant's people only: a community's
        // tickets tell it nothing.
        if (!await AdapterTenantAsync(tenantId, strict)) return;
        await WriteAsync(tenantId, new NewSupportDelivery
        {
            TicketNumber = number,
            OwnerKind = DeliveryOwnerKinds.Adapter,
            Kind = kind,
            PayloadJson = JsonSerializer.Serialize(payload, SupportJson.Options),
            IdempotencyKey = key,
            RecipientIdentityId = recipient,
            MessageId = messageId,
        }, strict);
    }

    private async Task<bool> AdapterTenantAsync(Guid tenantId, bool strict)
    {
        if (_adapterTenants.TryGetValue(tenantId, out var known)) return known;
        try
        {
            // No such tenant: nothing to tell anyone (the enqueue would be refused too).
            if (await tenants.GetByIdAsync(tenantId) is not { } tenant) return false;
            return _adapterTenants[tenantId] = tenant.CapabilitySource == AgentSupport.Core.Tenants.SupportCapabilitySource.Adapter;
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !strict)
        {
            // Unknown: written for nobody rather than for the adapter, so a community's ticket never reaches it. The
            // integrated tenant's event is lost with it, as any fan-out failure is: logged, never failing the request.
            _logger.Log(LogLevel.Warning, ex, $"Couldn't read tenant {tenantId:D}; its events and notifications for this change were not enqueued.");
            return false;
        }
    }

    private Task EnqueueDiscordAsync(Guid tenantId, long number, string kind, string payload, string key, Guid? messageId) =>
        WriteAsync(tenantId, new NewSupportDelivery
        {
            TicketNumber = number,
            OwnerKind = DeliveryOwnerKinds.DiscordApp,
            Kind = kind,
            PayloadJson = payload,
            IdempotencyKey = key,
            MessageId = messageId,
        });

    private async Task WriteAsync(Guid tenantId, NewSupportDelivery delivery, bool strict = false)
    {
        try
        {
            await outbox.EnqueueAsync(tenantId, delivery, CancellationToken.None);
        }
        catch (SupportRefusalException refusal) when (refusal.DatabaseCode == "delivery_owner_not_set")
        {
            _logger.Log(LogLevel.Debug, $"Ticket #{delivery.TicketNumber}: no Discord delivery owner yet; {delivery.Kind} not relayed.");
        }
        catch (Exception ex) when (!strict)
        {
            _logger.Log(LogLevel.Warning, ex, $"Couldn't enqueue {delivery.Kind} for ticket #{delivery.TicketNumber}.");
        }
    }
}
