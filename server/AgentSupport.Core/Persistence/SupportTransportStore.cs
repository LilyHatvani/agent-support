using System.Text.Json;
using Dapper;
using AgentSupport.Core.Authorization;
using AgentSupport.Core.Tickets;
using Npgsql;

namespace AgentSupport.Core.Persistence;

/// <summary>A server's Discord ticket settings (<c>support_discord_settings</c>, today's <c>ticket_discord_settings</c>).</summary>
public sealed record SupportDiscordSettings
{
    public required ulong ApplicationId { get; init; }
    public required ulong GuildId { get; init; }
    public ulong? TicketChannelCategoryId { get; init; }
    public ulong? LogChannelId { get; init; }
    public ulong? AdminRoleId { get; init; }
    public ulong? SupportRoleId { get; init; }
    public required int MaxOpenPerRequester { get; init; }
    public string? WelcomeMessage { get; init; }

    /// <summary><c>channel</c> (a private channel per ticket, the default) or <c>thread</c> (a private thread, D-27).</summary>
    public string TicketMode { get; init; } = DiscordTicketModes.Channel;

    /// <summary>The staff roles rule reads.</summary>
    public DiscordStaffRoles StaffRoles => new(GuildId, AdminRoleId, SupportRoleId);
}

/// <summary>A server's ticket mode (<c>support_discord_settings.ticket_mode</c>).</summary>
public static class DiscordTicketModes
{
    public const string Channel = "channel";
    public const string Thread = "thread";

    public static bool IsMode(string? mode) => mode is Channel or Thread;
}

/// <summary>
/// A settings write. Null keeps the stored value (today's COALESCE); <c>0</c> clears an id and <c>""</c> clears the
/// welcome message (the function's rule).
/// </summary>
public sealed record SupportDiscordSettingsChange
{
    public ulong? TicketChannelCategoryId { get; init; }
    public ulong? LogChannelId { get; init; }
    public ulong? AdminRoleId { get; init; }
    public ulong? SupportRoleId { get; init; }
    public int? MaxOpenPerRequester { get; init; }
    public string? WelcomeMessage { get; init; }
}

/// <summary>A legacy web reply still undelivered at the freeze: delivered once by the new bot.</summary>
public sealed record SupportLegacyDelivery(long MessageLegacyId, int Attempts);

/// <summary>
/// What one migrator batch did: the rows written per kind, and what it asked for that Support left alone on purpose
/// (<c>deliveries</c>: a pending relay of a redacted message, of one on a redacted ticket, or of one the platform gave up on;
/// <c>attachments</c>: a file removal a legal hold refused), and the objects of the files it removed, for the caller to
/// delete once the batch has committed.
/// </summary>
public sealed record SupportIngestResult(
    IReadOnlyDictionary<string, int> Changed, IReadOnlyDictionary<string, int> Skipped, IReadOnlyList<string> RemovedObjectKeys);

/// <summary>
/// What the relay projection of one message reads (<c>Projection.Audience.RelayPayload</c>'s inputs): the ticket with its
/// live binding, the message, its live files and its author's name.
/// </summary>
public sealed record SupportRelaySource(
    SupportTicketRecord Ticket,
    SupportMessageRecord Message,
    IReadOnlyList<SupportAttachmentRecord> Attachments,
    IReadOnlyDictionary<Guid, SupportIdentityName> Names);

/// <summary>Discord channel bindings and server settings, and the migrator's checkpoint read and ingest.</summary>
public interface ISupportTransportStore
{
    Task<Guid> BindChannelAsync(Guid tenantId, long number, ulong applicationId, ulong guildId, ulong channelId, Guid? actorIdentityId, string? viaCaller, CancellationToken cancellationToken = default);

    /// <summary>False when the ticket had no live binding.</summary>
    Task<bool> UnbindChannelAsync(Guid tenantId, long number, string reason, Guid? actorIdentityId, string? viaCaller, CancellationToken cancellationToken = default);

    /// <summary>The number of the ticket a live binding ties to this channel, or null.</summary>
    Task<long?> TicketForChannelAsync(Guid tenantId, ulong applicationId, ulong channelId, CancellationToken cancellationToken = default);

    Task<SupportDiscordSettings?> GetSettingsAsync(Guid tenantId, ulong applicationId, ulong guildId, CancellationToken cancellationToken = default);

    Task UpsertSettingsAsync(Guid tenantId, ulong applicationId, ulong guildId, SupportDiscordSettingsChange change, CancellationToken cancellationToken = default);

    /// <summary>The highest committed checkpoint batch and the migrated row counts per legacy kind (<c>vw_support_legacy_map</c>).</summary>
    Task<(long? Checkpoint, IReadOnlyDictionary<string, long> Counts)> LegacyCheckpointAsync(Guid tenantId, CancellationToken cancellationToken = default);

    /// <summary>
    /// One migrator batch, in one transaction, while the tenant is provisioning: <c>fn_support_ingest_batch</c> writes
    /// <paramref name="batchJson"/> (the wire's <c>IngestBatchRequest</c> without its deliveries, camelCase, ids already
    /// checked to fit a bigint); then each of <paramref name="deliveries"/> is projected by <paramref name="relayPayload"/>
    /// from its message as that transaction now holds it (the audience rules are Support.Core's) and
    /// <c>fn_support_ingest_deliveries</c> enqueues it once. Answers the rows written per kind (<c>categories</c>,
    /// <c>tickets</c>, <c>messages</c>, <c>bindings</c>, <c>settings</c>, <c>deliveries</c>; a re-run answers zeros) and the
    /// deliveries skipped (redacted, or already given up on).
    /// Refusals: 409 <c>tenant_active</c>, <c>checkpoint_behind</c>, <c>legacy_ticket_immutable</c>,
    /// <c>legacy_message_immutable</c>, a name, number, Discord id or channel taken; 422 <c>legacy_*_unknown</c>,
    /// <c>legacy_ticket_unbound</c>, <c>message_internal</c>, <c>&lt;kind&gt;_invalid</c>.
    /// </summary>
    /// <param name="relayPayload">The relay payload JSON of a message, or null when it has none (an internal note).</param>
    Task<SupportIngestResult> IngestBatchAsync(
        Guid tenantId, long checkpoint, string batchJson, IReadOnlyList<SupportLegacyDelivery> deliveries,
        Func<SupportRelaySource, string?> relayPayload, CancellationToken cancellationToken = default);

    /// <summary>
    /// <c>fn_support_activate_tenant</c>: provisioning → active; numbering continues after the last ingested number. Only on
    /// the migrator's attestation item 5): <paramref name="sourceStore"/> <c>support</c> and
    /// <paramref name="finalDeltaChanges"/> 0, else 409 <c>activation_unattested</c>.
    /// </summary>
    Task<(string State, long NextNumber)> ActivateTenantAsync(
        Guid tenantId, string sourceStore, int finalDeltaChanges, CancellationToken cancellationToken = default);
}

public sealed class SupportTransportStore(NpgsqlDataSource dataSource) : ISupportTransportStore
{
    public Task<Guid> BindChannelAsync(Guid tenantId, long number, ulong applicationId, ulong guildId, ulong channelId, Guid? actorIdentityId, string? viaCaller, CancellationToken cancellationToken = default) =>
        SupportDb.WriteAsync(dataSource, tenantId, (connection, transaction) =>
            connection.QuerySingleAsync<Guid>(new CommandDefinition(
                "SELECT support.fn_support_bind_transport(@tenant_id, @number, @application_id, @guild_id, @channel_id, @actor, @via_caller)",
                new
                {
                    tenant_id = tenantId,
                    number,
                    application_id = SupportDb.ToDb(applicationId),
                    guild_id = SupportDb.ToDb(guildId),
                    channel_id = SupportDb.ToDb(channelId),
                    actor = actorIdentityId,
                    via_caller = viaCaller,
                }, transaction, cancellationToken: cancellationToken)), cancellationToken);

    public Task<bool> UnbindChannelAsync(Guid tenantId, long number, string reason, Guid? actorIdentityId, string? viaCaller, CancellationToken cancellationToken = default) =>
        SupportDb.WriteAsync(dataSource, tenantId, (connection, transaction) =>
            connection.QuerySingleAsync<bool>(new CommandDefinition(
                "SELECT support.fn_support_unbind_transport(@tenant_id, @number, @reason, @actor, @via_caller)",
                new { tenant_id = tenantId, number, reason, actor = actorIdentityId, via_caller = viaCaller },
                transaction, cancellationToken: cancellationToken)), cancellationToken);

    public Task<long?> TicketForChannelAsync(Guid tenantId, ulong applicationId, ulong channelId, CancellationToken cancellationToken = default) =>
        SupportDb.ReadAsync(dataSource, tenantId, (connection, transaction) =>
            connection.QueryFirstOrDefaultAsync<long?>(new CommandDefinition(
                "SELECT number FROM support.vw_support_transport_bindings WHERE tenant_id = @tenant_id AND is_live " +
                "AND application_id = @application_id AND channel_id = @channel_id",
                new { tenant_id = tenantId, application_id = SupportDb.ToDb(applicationId), channel_id = SupportDb.ToDb(channelId) },
                transaction, cancellationToken: cancellationToken)), cancellationToken);

    public Task<SupportDiscordSettings?> GetSettingsAsync(Guid tenantId, ulong applicationId, ulong guildId, CancellationToken cancellationToken = default) =>
        SupportDb.ReadAsync(dataSource, tenantId, async (connection, transaction) =>
        {
            var row = await connection.QueryFirstOrDefaultAsync<SettingsRow>(new CommandDefinition(
                "SELECT application_id, guild_id, ticket_channel_category_id, log_channel_id, admin_role_id, support_role_id, " +
                "max_open_per_requester, welcome_message, ticket_mode FROM support.vw_support_discord_settings " +
                "WHERE tenant_id = @tenant_id AND application_id = @application_id AND guild_id = @guild_id",
                new { tenant_id = tenantId, application_id = SupportDb.ToDb(applicationId), guild_id = SupportDb.ToDb(guildId) },
                transaction, cancellationToken: cancellationToken));
            return row is null ? null : new SupportDiscordSettings
            {
                ApplicationId = unchecked((ulong)row.application_id),
                GuildId = unchecked((ulong)row.guild_id),
                TicketChannelCategoryId = SupportDb.FromDb(row.ticket_channel_category_id),
                LogChannelId = SupportDb.FromDb(row.log_channel_id),
                AdminRoleId = SupportDb.FromDb(row.admin_role_id),
                SupportRoleId = SupportDb.FromDb(row.support_role_id),
                MaxOpenPerRequester = row.max_open_per_requester,
                WelcomeMessage = row.welcome_message,
                TicketMode = row.ticket_mode,
            };
        }, cancellationToken);

    public Task UpsertSettingsAsync(Guid tenantId, ulong applicationId, ulong guildId, SupportDiscordSettingsChange change, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(change);
        return SupportDb.WriteAsync(dataSource, tenantId, (connection, transaction) =>
            connection.ExecuteScalarAsync(new CommandDefinition(
                "SELECT support.fn_support_upsert_discord_settings(@tenant_id, @application_id, @guild_id, @category, @log, @admin, " +
                "@support_role, @max_open, @welcome)",
                new
                {
                    tenant_id = tenantId,
                    application_id = SupportDb.ToDb(applicationId),
                    guild_id = SupportDb.ToDb(guildId),
                    category = SupportDb.ToDb(change.TicketChannelCategoryId),
                    log = SupportDb.ToDb(change.LogChannelId),
                    admin = SupportDb.ToDb(change.AdminRoleId),
                    support_role = SupportDb.ToDb(change.SupportRoleId),
                    max_open = change.MaxOpenPerRequester,
                    welcome = change.WelcomeMessage,
                }, transaction, cancellationToken: cancellationToken)), cancellationToken);
    }

    public Task<(long? Checkpoint, IReadOnlyDictionary<string, long> Counts)> LegacyCheckpointAsync(Guid tenantId, CancellationToken cancellationToken = default) =>
        SupportDb.ReadAsync(dataSource, tenantId, async (connection, transaction) =>
        {
            var rows = (await connection.QueryAsync<CountRow>(new CommandDefinition(
                "SELECT legacy_kind, count(*) AS rows, max(checkpoint_batch) AS checkpoint FROM support.vw_support_legacy_map " +
                "WHERE tenant_id = @tenant_id GROUP BY legacy_kind",
                new { tenant_id = tenantId }, transaction, cancellationToken: cancellationToken))).ToArray();
            var checkpoint = rows.Max(r => r.checkpoint); // null when nothing was ingested
            return (checkpoint, (IReadOnlyDictionary<string, long>)rows.ToDictionary(r => r.legacy_kind, r => r.rows, StringComparer.Ordinal));
        }, cancellationToken);

    public Task<SupportIngestResult> IngestBatchAsync(
        Guid tenantId, long checkpoint, string batchJson, IReadOnlyList<SupportLegacyDelivery> deliveries,
        Func<SupportRelaySource, string?> relayPayload, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(batchJson);
        ArgumentNullException.ThrowIfNull(deliveries);
        ArgumentNullException.ThrowIfNull(relayPayload);
        return SupportDb.WriteAsync(dataSource, tenantId, async (connection, transaction) =>
        {
            var written = await connection.QuerySingleAsync<string>(new CommandDefinition(
                "SELECT support.fn_support_ingest_batch(@tenant_id, @checkpoint, @batch::jsonb)::text",
                new { tenant_id = tenantId, checkpoint, batch = batchJson },
                transaction, commandTimeout: IngestCommandTimeoutSeconds, cancellationToken: cancellationToken));
            var (changed, skipped, removed) = ReadBatchOutcome(written);
            if (deliveries.Count == 0) return new SupportIngestResult(changed, skipped, removed);

            // Projected from the rows this transaction holds (a reply and its delivery may share a batch). A message the
            // map doesn't know, or one with no payload, goes without one: the function refuses it with its reason.
            var items = new List<LegacyDeliveryItem>(deliveries.Count);
            foreach (var delivery in deliveries)
            {
                var messageId = await connection.QueryFirstOrDefaultAsync<Guid?>(new CommandDefinition(
                    "SELECT support_id FROM support.vw_support_legacy_map " +
                    "WHERE tenant_id = @tenant_id AND source = 'import' AND legacy_kind = 'message' AND legacy_id = @legacy_id",
                    new { tenant_id = tenantId, legacy_id = delivery.MessageLegacyId }, transaction, cancellationToken: cancellationToken));
                var source = messageId is { } id
                    ? await SupportTicketStore.RelaySourceAsync(connection, transaction, tenantId, id, cancellationToken)
                    : null;
                items.Add(new LegacyDeliveryItem(delivery.MessageLegacyId, delivery.Attempts, source is null ? null : relayPayload(source)));
            }
            var outcome = await connection.QuerySingleAsync<DeliveriesRow>(new CommandDefinition(
                "SELECT enqueued, skipped FROM support.fn_support_ingest_deliveries(@tenant_id, @checkpoint, @deliveries::jsonb)",
                new { tenant_id = tenantId, checkpoint, deliveries = JsonSerializer.Serialize(items, IngestJson) },
                transaction, commandTimeout: IngestCommandTimeoutSeconds, cancellationToken: cancellationToken));
            changed[DeliveriesKind] = changed.GetValueOrDefault(DeliveriesKind) + outcome.enqueued;
            skipped[DeliveriesKind] = outcome.skipped;
            return new SupportIngestResult(changed, skipped, removed);
        }, cancellationToken);
    }

    /// <summary>A batch is up to the 4 MB body limit of rows written one by one: more than a request's usual 30 s.</summary>
    private const int IngestCommandTimeoutSeconds = 300;

    /// <summary>The count key of the deliveries (Support.Client <c>IngestKinds.Deliveries</c>).</summary>
    private const string DeliveriesKind = "deliveries";

    /// <summary>The count key of the files (Support.Client <c>IngestKinds.Attachments</c>).</summary>
    private const string AttachmentsKind = "attachments";

    /// <summary>
    /// fn_support_ingest_batch's answer: an integer per kind, <c>skippedAttachments</c> (removals a hold refused) and
    /// <c>removedObjectKeys</c>.
    /// </summary>
    private static (Dictionary<string, int> Changed, Dictionary<string, int> Skipped, string[] Removed) ReadBatchOutcome(string json)
    {
        using var document = JsonDocument.Parse(json);
        var changed = new Dictionary<string, int>(StringComparer.Ordinal);
        var skipped = new Dictionary<string, int>(StringComparer.Ordinal) { [DeliveriesKind] = 0, [AttachmentsKind] = 0 };
        var removed = new List<string>();
        foreach (var member in document.RootElement.EnumerateObject())
        {
            switch (member.Name)
            {
                case "skippedAttachments":
                    skipped[AttachmentsKind] = member.Value.GetInt32();
                    break;
                case "removedObjectKeys":
                    removed.AddRange(member.Value.EnumerateArray().Select(k => k.GetString()).OfType<string>());
                    break;
                default:
                    changed[member.Name] = member.Value.GetInt32();
                    break;
            }
        }
        return (changed, skipped, removed.ToArray());
    }

    /// <summary>fn_support_ingest_deliveries reads camelCase members.</summary>
    private static readonly JsonSerializerOptions IngestJson = new(JsonSerializerDefaults.Web);

    /// <summary>One element of fn_support_ingest_deliveries' list; <see cref="Payload"/> is the relay payload as JSON text.</summary>
    private sealed record LegacyDeliveryItem(long MessageLegacyId, int Attempts, string? Payload);

    public Task<(string State, long NextNumber)> ActivateTenantAsync(
        Guid tenantId, string sourceStore, int finalDeltaChanges, CancellationToken cancellationToken = default) =>
        SupportDb.CallAsync(async () =>
        {
            await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
            var row = await connection.QuerySingleAsync<ActivateRow>(new CommandDefinition(
                "SELECT state, next_number FROM support.fn_support_activate_tenant(@tenant_id, @store, @changes)",
                new { tenant_id = tenantId, store = sourceStore, changes = finalDeltaChanges }, cancellationToken: cancellationToken));
            return (row.state, row.next_number);
        });

#pragma warning disable IDE1006 // snake_case mirrors the functions' and views' columns
    private sealed class SettingsRow
    {
        public long application_id { get; init; }
        public long guild_id { get; init; }
        public long? ticket_channel_category_id { get; init; }
        public long? log_channel_id { get; init; }
        public long? admin_role_id { get; init; }
        public long? support_role_id { get; init; }
        public int max_open_per_requester { get; init; }
        public string? welcome_message { get; init; }
        public string ticket_mode { get; init; } = DiscordTicketModes.Channel;
    }

    private sealed class CountRow
    {
        public string legacy_kind { get; init; } = "";
        public long rows { get; init; }
        public long? checkpoint { get; init; }
    }

    private sealed class DeliveriesRow
    {
        public int enqueued { get; init; }
        public int skipped { get; init; }
    }

    private sealed class ActivateRow
    {
        public string state { get; init; } = "";
        public long next_number { get; init; }
    }
#pragma warning restore IDE1006
}
