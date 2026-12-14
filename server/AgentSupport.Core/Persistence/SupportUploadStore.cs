using Dapper;
using Npgsql;

namespace AgentSupport.Core.Persistence;

/// <summary>A minted upload record: its staging key, the ceiling it was minted under and when it lapses.</summary>
public sealed record SupportUploadMint(Guid UploadId, string StagingKey, long CeilingBytes, DateTimeOffset ExpiresAt);

/// <summary>One <c>support_upload_records</c> row, as <c>support.vw_support_upload_records</c> reads it.</summary>
public sealed record SupportUploadRecord
{
    public required Guid UploadId { get; init; }
    public Guid? TicketId { get; init; }
    public long? TicketNumber { get; init; }
    public required Guid UploaderIdentityId { get; init; }
    public required string StagingKey { get; init; }
    public required string FileName { get; init; }
    public required string ContentType { get; init; }
    public required long CeilingBytes { get; init; }
    public required DateTimeOffset ExpiresAt { get; init; }
    public DateTimeOffset? ConsumedAt { get; init; }

    /// <summary>Unconsumed and unexpired: still attachable.</summary>
    public required bool IsOpen { get; init; }
}

/// <summary>A captured Discord file's row (exactly once per Discord attachment id).</summary>
public sealed record DiscordAttachmentWrite(
    ulong DiscordMessageId, string ObjectKey, string FileName, long SizeBytes, string ContentType, ulong DiscordAttachmentId, string Sha256);

/// <summary>The migrated message a legacy attachment goes on, and the attachment already recorded under its legacy id (null fields when none).</summary>
public sealed record SupportLegacyAttachmentTarget(
    Guid TicketId, Guid MessageId, Guid? AttachmentId, Guid? AttachmentMessageId, string? ObjectKey, string? Sha256, long? SizeBytes);

/// <summary>
/// A legacy attachment whose bytes are already at <see cref="ObjectKey"/>, verified against <see cref="Sha256"/>. With
/// <see cref="Reuse"/>, <see cref="ObjectKey"/> is the stored key read before (no new object): refused 409
/// <c>legacy_attachment_retry</c> unless the file is still recorded under exactly that key.
/// </summary>
public sealed record LegacyAttachmentWrite(
    long LegacyAttachmentId, long MessageLegacyId, string? UploaderSub, string ObjectKey, string FileName, string ContentType, long SizeBytes, string Sha256,
    bool Reuse = false);

/// <summary>What recording it did: created, or replaced (the old object is the caller's to delete).</summary>
public sealed record LegacyAttachmentRecorded(Guid AttachmentId, bool Created, string? ReplacedObjectKey);

/// <summary>Uploads: the 24 h records, their sweep, the Discord capture's straight-to-final files, and the migrator's legacy files.</summary>
public interface ISupportUploadStore
{
    /// <summary>
    /// Mints a record. <paramref name="actorRole"/> is <c>requester</c> (only their own ticket) or <c>staff</c> (any in the
    /// tenant). Refusals: 413 <c>file_too_large</c>, 429 <c>upload_limit_reached</c>, 404 for a ticket not theirs.
    /// </summary>
    Task<SupportUploadMint> MintAsync(
        Guid tenantId, Guid uploaderIdentityId, string actorRole, string fileName, string contentType, long sizeBytes, long? ticketNumber,
        CancellationToken cancellationToken = default);

    /// <summary>The uploader's records among <paramref name="uploadIds"/>, open or not (a missing id is absent).</summary>
    Task<IReadOnlyList<SupportUploadRecord>> GetAsync(Guid tenantId, Guid uploaderIdentityId, IReadOnlyCollection<Guid> uploadIds, CancellationToken cancellationToken = default);

    /// <summary>Deletes expired unconsumed records and returns their staging keys (the objects are the caller's to delete).</summary>
    Task<IReadOnlyList<string>> SweepExpiredAsync(Guid tenantId, int limit, CancellationToken cancellationToken = default);

    /// <summary>Which of <paramref name="objectKeys"/> a live attachment row still names (the orphan rule).</summary>
    Task<IReadOnlySet<string>> ReferencedObjectKeysAsync(Guid tenantId, IReadOnlyCollection<string> objectKeys, CancellationToken cancellationToken = default);

    /// <summary>Records a captured Discord file; <c>Duplicate</c> when that Discord attachment was recorded before.</summary>
    Task<(Guid AttachmentId, bool Duplicate)> AddDiscordAttachmentAsync(Guid tenantId, DiscordAttachmentWrite file, CancellationToken cancellationToken = default);

    /// <summary>
    /// Where a legacy attachment goes: its migrated message (by legacy id) and ticket, and what is already recorded for
    /// <paramref name="legacyAttachmentId"/>. Null when no batch has sent the message.
    /// </summary>
    Task<SupportLegacyAttachmentTarget?> LegacyAttachmentTargetAsync(Guid tenantId, long messageLegacyId, long legacyAttachmentId, CancellationToken cancellationToken = default);

    /// <summary>
    /// <c>fn_support_ingest_attachment</c>: switches the legacy attachment's reference to the verified object. Refusals: 409
    /// <c>tenant_active</c>, <c>legacy_attachment_erased</c>, <c>legacy_attachment_immutable</c>, <c>legacy_attachment_retry</c> (a reuse that no longer holds);
    /// 413 <c>file_too_large</c>; 422 <c>legacy_message_unknown</c>, <c>attachment_invalid</c>.
    /// </summary>
    Task<LegacyAttachmentRecorded> IngestLegacyAttachmentAsync(Guid tenantId, LegacyAttachmentWrite file, CancellationToken cancellationToken = default);
}

public sealed class SupportUploadStore(NpgsqlDataSource dataSource) : ISupportUploadStore
{
    public Task<SupportUploadMint> MintAsync(
        Guid tenantId, Guid uploaderIdentityId, string actorRole, string fileName, string contentType, long sizeBytes, long? ticketNumber,
        CancellationToken cancellationToken = default) =>
        SupportDb.WriteAsync(dataSource, tenantId, async (connection, transaction) =>
        {
            var row = await connection.QuerySingleAsync<MintRow>(new CommandDefinition(
                "SELECT upload_id, staging_key, ceiling_bytes, expires_at FROM support.fn_support_mint_upload(@tenant_id, @uploader, " +
                "@actor_role, @file_name, @content_type, @size_bytes, @ticket_number)",
                new
                {
                    tenant_id = tenantId,
                    uploader = uploaderIdentityId,
                    actor_role = actorRole,
                    file_name = fileName,
                    content_type = contentType,
                    size_bytes = sizeBytes,
                    ticket_number = ticketNumber,
                }, transaction, cancellationToken: cancellationToken));
            return new SupportUploadMint(row.upload_id, row.staging_key, row.ceiling_bytes, SupportDb.Utc(row.expires_at));
        }, cancellationToken);

    public Task<IReadOnlyList<SupportUploadRecord>> GetAsync(
        Guid tenantId, Guid uploaderIdentityId, IReadOnlyCollection<Guid> uploadIds, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(uploadIds);
        if (uploadIds.Count == 0) return Task.FromResult<IReadOnlyList<SupportUploadRecord>>([]);
        return SupportDb.ReadAsync<IReadOnlyList<SupportUploadRecord>>(dataSource, tenantId, async (connection, transaction) =>
            (await connection.QueryAsync<RecordRow>(new CommandDefinition(
                "SELECT upload_id, ticket_id, number, uploader_identity_id, staging_key, file_name, content_type, ceiling_bytes, " +
                "expires_at, consumed_at, is_open FROM support.vw_support_upload_records " +
                "WHERE tenant_id = @tenant_id AND uploader_identity_id = @uploader AND upload_id = ANY(@ids)",
                new { tenant_id = tenantId, uploader = uploaderIdentityId, ids = uploadIds.Distinct().ToArray() },
                transaction, cancellationToken: cancellationToken)))
            .Select(r => new SupportUploadRecord
            {
                UploadId = r.upload_id,
                TicketId = r.ticket_id,
                TicketNumber = r.number,
                UploaderIdentityId = r.uploader_identity_id,
                StagingKey = r.staging_key,
                FileName = r.file_name,
                ContentType = r.content_type,
                CeilingBytes = r.ceiling_bytes,
                ExpiresAt = SupportDb.Utc(r.expires_at),
                ConsumedAt = SupportDb.Utc(r.consumed_at),
                IsOpen = r.is_open,
            })
            .ToArray(), cancellationToken);
    }

    public Task<IReadOnlyList<string>> SweepExpiredAsync(Guid tenantId, int limit, CancellationToken cancellationToken = default) =>
        SupportDb.WriteAsync<IReadOnlyList<string>>(dataSource, tenantId, async (connection, transaction) =>
            (await connection.QueryAsync<string>(new CommandDefinition(
                "SELECT staging_key FROM support.fn_support_sweep_upload_records(@tenant_id, @limit)",
                new { tenant_id = tenantId, limit }, transaction, cancellationToken: cancellationToken))).ToArray(), cancellationToken);

    public Task<IReadOnlySet<string>> ReferencedObjectKeysAsync(Guid tenantId, IReadOnlyCollection<string> objectKeys, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(objectKeys);
        if (objectKeys.Count == 0) return Task.FromResult<IReadOnlySet<string>>(new HashSet<string>(StringComparer.Ordinal));
        return SupportDb.ReadAsync<IReadOnlySet<string>>(dataSource, tenantId, async (connection, transaction) =>
            (await connection.QueryAsync<string>(new CommandDefinition(
                // A ticket's attachments and a request filing's files (0005_requests.sql) both live under t/{tenant}/.
                "SELECT object_key FROM support.vw_support_attachments WHERE tenant_id = @tenant_id AND object_key = ANY(@keys) " +
                "UNION SELECT object_key FROM support.vw_support_request_files WHERE tenant_id = @tenant_id AND object_key = ANY(@keys)",
                new { tenant_id = tenantId, keys = objectKeys.Distinct(StringComparer.Ordinal).ToArray() },
                transaction, cancellationToken: cancellationToken))).ToHashSet(StringComparer.Ordinal), cancellationToken);
    }

    public Task<(Guid AttachmentId, bool Duplicate)> AddDiscordAttachmentAsync(Guid tenantId, DiscordAttachmentWrite file, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(file);
        return SupportDb.WriteAsync(dataSource, tenantId, async (connection, transaction) =>
        {
            var row = await connection.QuerySingleAsync<DiscordRow>(new CommandDefinition(
                "SELECT attachment_id, duplicate FROM support.fn_support_add_discord_attachment(@tenant_id, @discord_message_id, " +
                "@object_key, @file_name, @size_bytes, @content_type, @discord_attachment_id, @sha256)",
                new
                {
                    tenant_id = tenantId,
                    discord_message_id = SupportDb.ToDb(file.DiscordMessageId),
                    object_key = file.ObjectKey,
                    file_name = file.FileName,
                    size_bytes = file.SizeBytes,
                    content_type = file.ContentType,
                    discord_attachment_id = SupportDb.ToDb(file.DiscordAttachmentId),
                    sha256 = file.Sha256,
                }, transaction, cancellationToken: cancellationToken));
            return (row.attachment_id, row.duplicate);
        }, cancellationToken);
    }

    public Task<SupportLegacyAttachmentTarget?> LegacyAttachmentTargetAsync(
        Guid tenantId, long messageLegacyId, long legacyAttachmentId, CancellationToken cancellationToken = default) =>
        SupportDb.ReadAsync<SupportLegacyAttachmentTarget?>(dataSource, tenantId, async (connection, transaction) =>
        {
            var message = await connection.QueryFirstOrDefaultAsync<LegacyMessageRow?>(new CommandDefinition(
                "SELECT m.ticket_id, m.message_id FROM support.vw_support_legacy_map l " +
                "JOIN support.vw_support_ticket_messages m ON m.message_id = l.support_id " +
                "WHERE l.tenant_id = @tenant_id AND l.source = 'import' AND l.legacy_kind = 'message' AND l.legacy_id = @legacy_id",
                new { tenant_id = tenantId, legacy_id = messageLegacyId }, transaction, cancellationToken: cancellationToken));
            if (message is null) return null;
            var stored = await connection.QueryFirstOrDefaultAsync<LegacyAttachmentRow?>(new CommandDefinition(
                "SELECT a.attachment_id, a.message_id, a.object_key, a.sha256, a.size_bytes FROM support.vw_support_legacy_map l " +
                "JOIN support.vw_support_attachments a ON a.attachment_id = l.support_id " +
                "WHERE l.tenant_id = @tenant_id AND l.source = 'import' AND l.legacy_kind = 'attachment' AND l.legacy_id = @legacy_id " +
                "AND a.deleted_at IS NULL",
                new { tenant_id = tenantId, legacy_id = legacyAttachmentId }, transaction, cancellationToken: cancellationToken));
            return new SupportLegacyAttachmentTarget(message.ticket_id, message.message_id, stored?.attachment_id, stored?.message_id,
                stored?.object_key, stored?.sha256, stored?.size_bytes);
        }, cancellationToken);

    public Task<LegacyAttachmentRecorded> IngestLegacyAttachmentAsync(Guid tenantId, LegacyAttachmentWrite file, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(file);
        return SupportDb.WriteAsync(dataSource, tenantId, async (connection, transaction) =>
        {
            var row = await connection.QuerySingleAsync<IngestedRow>(new CommandDefinition(
                "SELECT attachment_id, created, replaced_object_key FROM support.fn_support_ingest_attachment(@tenant_id, " +
                "@legacy_attachment_id, @message_legacy_id, @uploader_sub, @object_key, @file_name, @content_type, @size_bytes, @sha256, @reuse)",
                new
                {
                    tenant_id = tenantId,
                    legacy_attachment_id = file.LegacyAttachmentId,
                    message_legacy_id = file.MessageLegacyId,
                    uploader_sub = file.UploaderSub,
                    object_key = file.ObjectKey,
                    file_name = file.FileName,
                    content_type = file.ContentType,
                    size_bytes = file.SizeBytes,
                    sha256 = file.Sha256,
                    reuse = file.Reuse,
                }, transaction, cancellationToken: cancellationToken));
            return new LegacyAttachmentRecorded(row.attachment_id, row.created, row.replaced_object_key);
        }, cancellationToken);
    }

#pragma warning disable IDE1006 // snake_case mirrors the functions' and views' columns
    private sealed class LegacyMessageRow
    {
        public Guid ticket_id { get; init; }
        public Guid message_id { get; init; }
    }

    private sealed class LegacyAttachmentRow
    {
        public Guid attachment_id { get; init; }
        public Guid message_id { get; init; }
        public string object_key { get; init; } = "";
        public string sha256 { get; init; } = "";
        public long size_bytes { get; init; }
    }

    private sealed class IngestedRow
    {
        public Guid attachment_id { get; init; }
        public bool created { get; init; }
        public string? replaced_object_key { get; init; }
    }

    private sealed class MintRow
    {
        public Guid upload_id { get; init; }
        public string staging_key { get; init; } = "";
        public long ceiling_bytes { get; init; }
        public DateTime expires_at { get; init; }
    }

    private sealed class RecordRow
    {
        public Guid upload_id { get; init; }
        public Guid? ticket_id { get; init; }
        public long? number { get; init; }
        public Guid uploader_identity_id { get; init; }
        public string staging_key { get; init; } = "";
        public string file_name { get; init; } = "";
        public string content_type { get; init; } = "";
        public long ceiling_bytes { get; init; }
        public DateTime expires_at { get; init; }
        public DateTime? consumed_at { get; init; }
        public bool is_open { get; init; }
    }

    private sealed class DiscordRow
    {
        public Guid attachment_id { get; init; }
        public bool duplicate { get; init; }
    }
#pragma warning restore IDE1006
}
