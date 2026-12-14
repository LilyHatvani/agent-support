using Dapper;
using Npgsql;

namespace AgentSupport.Core.Persistence;

/// <summary><c>support_deliveries.owner_kind</c>.</summary>
public static class DeliveryOwnerKinds
{
    /// <summary>A Discord application relays it (the bot for the integrated tenant).</summary>
    public const string DiscordApp = "discord_app";

    /// <summary>The service's own outbox worker posts it to the adapter.</summary>
    public const string Adapter = "adapter";
}

/// <summary><c>support_deliveries.kind</c>.</summary>
public static class DeliveryKinds
{
    public const string ChannelMessage = "channel_message";
    public const string ChannelClose = "channel_close";
    public const string MessageRetract = "message_retract";
    public const string UserEvent = "user_event";
    public const string StaffEvent = "staff_event";
    public const string Notification = "notification";
}

/// <summary>A delivery to enqueue. Its payload is already projected for its audience, as JSON.</summary>
public sealed record NewSupportDelivery
{
    public required long TicketNumber { get; init; }
    public required string OwnerKind { get; init; }
    public required string Kind { get; init; }
    public required string PayloadJson { get; init; }
    public required string IdempotencyKey { get; init; }
    public Guid? MessageId { get; init; }
    public Guid? RecipientIdentityId { get; init; }
}

/// <summary>
/// One leased delivery. <see cref="ClaimedUntil"/> is the lease the row holds (<c>claimed_until</c>, the database's clock): the
/// relay is told exactly this, never a time computed beside it.
/// </summary>
public sealed record ClaimedSupportDelivery(
    Guid DeliveryId, Guid TicketId, long TicketNumber, Guid? MessageId, string Kind, string PayloadJson, int Attempts, DateTimeOffset ClaimedUntil);

/// <summary>One <c>support.vw_support_deliveries</c> row.</summary>
public sealed record SupportDeliveryRecord
{
    public required Guid DeliveryId { get; init; }
    public required long TicketNumber { get; init; }
    public Guid? MessageId { get; init; }
    public required string OwnerKind { get; init; }
    public ulong? OwnerApplicationId { get; init; }
    public required string Kind { get; init; }
    public required string State { get; init; }
    public required string PayloadJson { get; init; }
    public DateTimeOffset? ClaimedUntil { get; init; }
    public string? LastError { get; init; }
}

/// <summary>The outbox (<c>support_deliveries</c>, delivery semantics).</summary>
public interface ISupportOutboxStore
{
    /// <summary>Idempotent by key. Refusals: 409 <c>delivery_owner_not_set</c> (no Discord owner yet), 422 <c>message_internal</c>.</summary>
    Task<(Guid DeliveryId, bool Created)> EnqueueAsync(Guid tenantId, NewSupportDelivery delivery, CancellationToken cancellationToken = default);

    /// <summary>Leases up to <paramref name="limit"/>; a Discord claim returns only the tenant's delivery owner's rows.</summary>
    Task<IReadOnlyList<ClaimedSupportDelivery>> ClaimAsync(
        Guid tenantId, string ownerKind, ulong? applicationId, int limit, int leaseSeconds, CancellationToken cancellationToken = default);

    /// <summary>True when this call delivered it; false for a repeat. 404 for another owner's row or one not claimed.</summary>
    Task<bool> CompleteAsync(Guid tenantId, Guid deliveryId, string ownerKind, ulong? applicationId, string? deliveredRef, CancellationToken cancellationToken = default);

    /// <summary>
    /// The state the row went to: <c>pending</c> (retry after its wait) or <c>failed</c>. A Discord relay's
    /// <c>channel_gone</c> ends the ticket's binding and its waiting relays (<c>channel_deleted</c>); the ticket stays open.
    /// </summary>
    Task<string> FailAsync(Guid tenantId, Guid deliveryId, string ownerKind, ulong? applicationId, string reason, bool retryable, CancellationToken cancellationToken = default);

    /// <summary>
    /// The Discord relay defers a claimed delivery (<c>fn_support_defer_delivery</c>): no attempt spent, back to
    /// <c>pending</c> after its wait. <paramref name="wait"/> is <c>send</c> (no answer: no cap, holds the ticket's later
    /// relays), <c>pre_send_wait</c> (no answer before the send: no cap) or <c>pre_send</c> (counts as a retryable failure
    /// once the delivery has waited 30 minutes). 404 for another application's row or one not claimed; 422 for a reason
    /// that isn't a code or an unknown wait.
    /// </summary>
    Task<string> DeferAsync(Guid tenantId, Guid deliveryId, ulong applicationId, string reason, string wait, CancellationToken cancellationToken = default);

    Task<SupportDeliveryRecord?> GetAsync(Guid tenantId, Guid deliveryId, CancellationToken cancellationToken = default);

    /// <summary>The latest Discord relay state per message ("Not delivered to Discord").</summary>
    Task<IReadOnlyDictionary<Guid, string>> ChannelStatesAsync(Guid tenantId, IReadOnlyCollection<Guid> messageIds, CancellationToken cancellationToken = default);

    /// <summary>The application that delivers the tenant's <paramref name="transport"/> outbox, if one is set.</summary>
    Task<ulong?> GetDeliveryOwnerAsync(Guid tenantId, string transport, CancellationToken cancellationToken = default);
}

public sealed class SupportOutboxStore(NpgsqlDataSource dataSource) : ISupportOutboxStore
{
    public Task<(Guid DeliveryId, bool Created)> EnqueueAsync(Guid tenantId, NewSupportDelivery delivery, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(delivery);
        return SupportDb.WriteAsync(dataSource, tenantId, async (connection, transaction) =>
        {
            var row = await connection.QuerySingleAsync<EnqueueRow>(new CommandDefinition(
                "SELECT delivery_id, created FROM support.fn_support_enqueue_delivery(@tenant_id, @number, @owner_kind, @kind, " +
                "@payload::jsonb, @idempotency_key, @message_id, @recipient)",
                new
                {
                    tenant_id = tenantId,
                    number = delivery.TicketNumber,
                    owner_kind = delivery.OwnerKind,
                    kind = delivery.Kind,
                    payload = delivery.PayloadJson,
                    idempotency_key = delivery.IdempotencyKey,
                    message_id = delivery.MessageId,
                    recipient = delivery.RecipientIdentityId,
                }, transaction, cancellationToken: cancellationToken));
            return (row.delivery_id, row.created);
        }, cancellationToken);
    }

    public Task<IReadOnlyList<ClaimedSupportDelivery>> ClaimAsync(
        Guid tenantId, string ownerKind, ulong? applicationId, int limit, int leaseSeconds, CancellationToken cancellationToken = default) =>
        SupportDb.WriteAsync<IReadOnlyList<ClaimedSupportDelivery>>(dataSource, tenantId, async (connection, transaction) =>
            (await connection.QueryAsync<ClaimRow>(new CommandDefinition(
                "SELECT delivery_id, ticket_id, number, message_id, kind, payload::text AS payload, attempts, claimed_until " +
                "FROM support.fn_support_claim_deliveries(@tenant_id, @owner_kind, @application_id, @limit, @lease)",
                new { tenant_id = tenantId, owner_kind = ownerKind, application_id = SupportDb.ToDb(applicationId), limit, lease = leaseSeconds },
                transaction, cancellationToken: cancellationToken)))
            .Select(r => new ClaimedSupportDelivery(r.delivery_id, r.ticket_id, r.number, r.message_id, r.kind, r.payload, r.attempts,
                SupportDb.Utc(r.claimed_until)))
            .ToArray(), cancellationToken);

    public Task<bool> CompleteAsync(Guid tenantId, Guid deliveryId, string ownerKind, ulong? applicationId, string? deliveredRef, CancellationToken cancellationToken = default) =>
        SupportDb.WriteAsync(dataSource, tenantId, (connection, transaction) =>
            connection.QuerySingleAsync<bool>(new CommandDefinition(
                "SELECT support.fn_support_complete_delivery(@tenant_id, @delivery_id, @owner_kind, @application_id, @delivered_ref)",
                new { tenant_id = tenantId, delivery_id = deliveryId, owner_kind = ownerKind, application_id = SupportDb.ToDb(applicationId), delivered_ref = deliveredRef },
                transaction, cancellationToken: cancellationToken)), cancellationToken);

    public Task<string> FailAsync(Guid tenantId, Guid deliveryId, string ownerKind, ulong? applicationId, string reason, bool retryable, CancellationToken cancellationToken = default) =>
        SupportDb.WriteAsync(dataSource, tenantId, (connection, transaction) =>
            connection.QuerySingleAsync<string>(new CommandDefinition(
                "SELECT support.fn_support_fail_delivery(@tenant_id, @delivery_id, @owner_kind, @application_id, @reason, @retryable)",
                new { tenant_id = tenantId, delivery_id = deliveryId, owner_kind = ownerKind, application_id = SupportDb.ToDb(applicationId), reason, retryable },
                transaction, cancellationToken: cancellationToken)), cancellationToken);

    public Task<string> DeferAsync(Guid tenantId, Guid deliveryId, ulong applicationId, string reason, string wait, CancellationToken cancellationToken = default) =>
        SupportDb.WriteAsync(dataSource, tenantId, (connection, transaction) =>
            connection.QuerySingleAsync<string>(new CommandDefinition(
                "SELECT support.fn_support_defer_delivery(@tenant_id, @delivery_id, @application_id, @reason, @wait)",
                new { tenant_id = tenantId, delivery_id = deliveryId, application_id = SupportDb.ToDb(applicationId), reason, wait },
                transaction, cancellationToken: cancellationToken)), cancellationToken);

    public Task<SupportDeliveryRecord?> GetAsync(Guid tenantId, Guid deliveryId, CancellationToken cancellationToken = default) =>
        SupportDb.ReadAsync(dataSource, tenantId, async (connection, transaction) =>
        {
            var row = await connection.QueryFirstOrDefaultAsync<DeliveryRow>(new CommandDefinition(
                "SELECT delivery_id, number, message_id, owner_kind, owner_application_id, kind, state, payload::text AS payload, " +
                "claimed_until, last_error FROM support.vw_support_deliveries WHERE tenant_id = @tenant_id AND delivery_id = @id",
                new { tenant_id = tenantId, id = deliveryId }, transaction, cancellationToken: cancellationToken));
            return row is null ? null : new SupportDeliveryRecord
            {
                DeliveryId = row.delivery_id,
                TicketNumber = row.number,
                MessageId = row.message_id,
                OwnerKind = row.owner_kind,
                OwnerApplicationId = SupportDb.FromDb(row.owner_application_id),
                Kind = row.kind,
                State = row.state,
                PayloadJson = row.payload,
                ClaimedUntil = SupportDb.Utc(row.claimed_until),
                LastError = row.last_error,
            };
        }, cancellationToken);

    public Task<IReadOnlyDictionary<Guid, string>> ChannelStatesAsync(Guid tenantId, IReadOnlyCollection<Guid> messageIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(messageIds);
        if (messageIds.Count == 0) return Task.FromResult<IReadOnlyDictionary<Guid, string>>(new Dictionary<Guid, string>());
        return SupportDb.ReadAsync<IReadOnlyDictionary<Guid, string>>(dataSource, tenantId, async (connection, transaction) =>
            (await connection.QueryAsync<StateRow>(new CommandDefinition(
                "SELECT DISTINCT ON (message_id) message_id, state FROM support.vw_support_deliveries " +
                "WHERE tenant_id = @tenant_id AND kind = 'channel_message' AND message_id = ANY(@ids) ORDER BY message_id, seq DESC",
                new { tenant_id = tenantId, ids = messageIds.Distinct().ToArray() }, transaction, cancellationToken: cancellationToken)))
            .ToDictionary(r => r.message_id, r => r.state), cancellationToken);
    }

    public Task<ulong?> GetDeliveryOwnerAsync(Guid tenantId, string transport, CancellationToken cancellationToken = default) =>
        SupportDb.ReadAsync(dataSource, tenantId, async (connection, transaction) =>
            SupportDb.FromDb(await connection.QueryFirstOrDefaultAsync<long?>(new CommandDefinition(
                "SELECT application_id FROM support.vw_support_delivery_owners WHERE tenant_id = @tenant_id AND transport = @transport",
                new { tenant_id = tenantId, transport }, transaction, cancellationToken: cancellationToken))), cancellationToken);

#pragma warning disable IDE1006 // snake_case mirrors the functions' and views' columns
    private sealed class EnqueueRow
    {
        public Guid delivery_id { get; init; }
        public bool created { get; init; }
    }

    private sealed class ClaimRow
    {
        public Guid delivery_id { get; init; }
        public Guid ticket_id { get; init; }
        public long number { get; init; }
        public Guid? message_id { get; init; }
        public string kind { get; init; } = "";
        public string payload { get; init; } = "{}";
        public int attempts { get; init; }
        public DateTime claimed_until { get; init; }
    }

    private sealed class DeliveryRow
    {
        public Guid delivery_id { get; init; }
        public long number { get; init; }
        public Guid? message_id { get; init; }
        public string owner_kind { get; init; } = "";
        public long? owner_application_id { get; init; }
        public string kind { get; init; } = "";
        public string state { get; init; } = "";
        public string payload { get; init; } = "{}";
        public DateTime? claimed_until { get; init; }
        public string? last_error { get; init; }
    }

    private sealed class StateRow
    {
        public Guid message_id { get; init; }
        public string state { get; init; } = "";
    }
#pragma warning restore IDE1006
}
