using System.Security.Cryptography;
using AgentSupport.Core.Logging;
using AgentSupport.Core.Persistence;
using AgentSupport.Api.Http;
using Microsoft.AspNetCore.Http;
using ILogger = AgentSupport.Core.Logging.ILogger;
using ILoggerFactory = AgentSupport.Core.Logging.ILoggerFactory;

namespace AgentSupport.Api.Storage;

/// <summary>A refusal of the attachment pipeline, answered as <see cref="Status"/> + <see cref="Code"/>.</summary>
public sealed class AttachmentRefusedException(int status, string code, string message) : Exception(message)
{
    public int Status { get; } = status;
    public string Code { get; } = code;
}

/// <summary>
/// A request body read into a temporary file (a seekable body for the bucket), hashed as it arrived and capped at a
/// ceiling (<see cref="AttachmentPipeline.BufferAsync"/>). Disposing deletes the file.
/// </summary>
public sealed class BufferedBody : IAsyncDisposable
{
    private readonly string _path;
    private readonly FileStream _file;

    internal BufferedBody(string path, FileStream file, long sizeBytes, string sha256, bool tooLarge)
    {
        _path = path;
        _file = file;
        SizeBytes = sizeBytes;
        Sha256 = sha256;
        TooLarge = tooLarge;
    }

    /// <summary>The bytes, from the start.</summary>
    public Stream Content => _file;

    public long SizeBytes { get; }

    /// <summary>Lowercase hex; empty when <see cref="TooLarge"/>.</summary>
    public string Sha256 { get; }

    /// <summary>The body ran past the ceiling: reading stopped there and nothing else is valid.</summary>
    public bool TooLarge { get; }

    public async ValueTask DisposeAsync()
    {
        await _file.DisposeAsync();
        File.Delete(_path);
    }
}

/// <summary>A file sealed to its final key, with the copy it may have staged through.</summary>
public sealed record SealedFile(SealedUpload Upload, string StagingKey, string? IntermediateKey);

/// <summary>A file read through to an intermediate key (a new ticket's: its final key needs the ticket's id).</summary>
public sealed record PreSealedFile(SupportUploadRecord Record, string IntermediateKey, ObjectDigest Digest);

/// <summary>
/// The attachment pipeline: mint → POST policy to the staging key → seal at send. Keys are
/// <c>t/{tenantId}/k/{ticketId}/{random128}</c> and staging <c>stg/{uploadId}</c>: no file name and no identity in a key
/// and a known key authorizes nothing (downloads are signed only after the projector admits the file).
/// </summary>
/// <remarks>
/// <para><b>Seal.</b> Each upload is copied server-side to a fresh final key the policy doesn't name; the copy's bytes are
/// read through for their size and SHA-256 and held to the record (non-empty, within the ceiling, the record's type);
/// then the message and its files insert in ONE transaction (<c>fn_support_add_message</c>). Any refusal deletes the
/// staging and sealed objects and stores nothing; after a send the staging object goes. A second POST through a policy
/// still valid only rewrites the staging key, which no row names.</para>
/// <para><b>A new ticket's first message</b> has no ticket id to key under until the ticket exists, and the ticket is
/// created in the same transaction as its message: so its files are read through (size, hash) into an intermediate
/// <c>seal/{uploadId}/{random}</c> key first, and inside the transaction only a server-side copy to the final key runs.</para>
/// </remarks>
public sealed class AttachmentPipeline(ISupportObjectStore objects, ISupportUploadStore uploads, ILoggerFactory loggerFactory)
{
    /// <summary>How long a POST policy lets the bytes be sent (15 minutes); the record itself lives 24 hours.</summary>
    public static readonly TimeSpan PolicyLifetime = TimeSpan.FromMinutes(15);

    /// <summary>A signed download's life (at most 5 minutes).</summary>
    public static readonly TimeSpan DownloadLifetime = TimeSpan.FromSeconds(290);

    /// <summary>
    /// The types the integrated tenant takes: today's top tier's (<c>tickets.allowed_attachment_types</c>), so nobody loses
    /// one (rule for the size).
    /// </summary>
    public static readonly IReadOnlySet<string> AllowedContentTypes = new HashSet<string>(StringComparer.Ordinal)
    {
        "image/png", "image/jpeg", "image/gif", "image/webp", "application/pdf", "text/plain", "text/csv", "application/zip",
        "application/json", "video/mp4",
    };

    public const string StagingPrefix = "stg/";
    public const string IntermediatePrefix = "seal/";
    public const string FinalPrefix = "t/";

    private readonly ILogger _logger = loggerFactory.Create<AttachmentPipeline>();

    public bool IsConfigured => objects.IsConfigured;

    public static string FinalKey(Guid tenantId, Guid ticketId) => $"t/{tenantId:D}/k/{ticketId:D}/{RandomSegment()}";

    /// <summary>
    /// Reads <paramref name="body"/> into a temporary file, hashing it as it arrives; stops at the first byte past
    /// <paramref name="ceilingBytes"/> (<see cref="BufferedBody.TooLarge"/>). The Discord capture and the migrator's
    /// attachment ingest stream bytes straight to a final key through it.
    /// </summary>
    public static async Task<BufferedBody> BufferAsync(Stream body, long ceilingBytes, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(body);
        var path = Path.GetTempFileName();
        FileStream? file = null;
        try
        {
            file = new FileStream(path, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 81920, FileOptions.Asynchronous);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[81920];
            long size = 0;
            int read;
            while ((read = await body.ReadAsync(buffer, cancellationToken)) > 0)
            {
                size += read;
                if (size > ceilingBytes) return new BufferedBody(path, file, size, "", tooLarge: true);
                hash.AppendData(buffer, 0, read);
                await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
            }
            file.Position = 0;
            return new BufferedBody(path, file, size, Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant(), tooLarge: false);
        }
        catch
        {
            if (file is not null) await file.DisposeAsync();
            File.Delete(path);
            throw;
        }
    }

    /// <summary>The tenant a final key belongs to, or null for a key of another shape.</summary>
    public static Guid? TenantOfKey(string key)
    {
        var parts = key.Split('/');
        // t/{tenant}/k/{ticket}/… is a ticket's attachment, t/{tenant}/f/{filing}/… a request filing's file.
        return parts.Length == 5 && parts[0] == "t" && parts[2] is "k" or "f" && Guid.TryParseExact(parts[1], "D", out var tenant) ? tenant : null;
    }

    /// <summary>Mints the record and its POST policy (<c>POST …/uploads</c>).</summary>
    public async Task<(SupportUploadMint Mint, PostPolicy Policy)> MintAsync(
        Guid tenantId, Guid uploaderIdentityId, string actorRole, string fileName, string contentType, long sizeBytes, long? ticketNumber,
        CancellationToken cancellationToken)
    {
        if (!AllowedContentTypes.Contains(contentType))
            throw new AttachmentRefusedException(StatusCodes.Status422UnprocessableEntity, HostCodes.ContentTypeNotAllowed,
                $"Files of type {contentType} can't be attached.");
        if (!objects.IsConfigured)
            throw new AttachmentRefusedException(StatusCodes.Status503ServiceUnavailable, HostCodes.StorageUnavailable, "Attachments aren't available right now.");

        var mint = await uploads.MintAsync(tenantId, uploaderIdentityId, actorRole, fileName.Trim(), contentType, sizeBytes, ticketNumber, cancellationToken);
        // The bucket enforces the ceiling itself (content-length-range): bytes over it are refused there.
        return (mint, objects.CreatePostPolicy(mint.StagingKey, contentType, mint.CeilingBytes, PolicyLifetime));
    }

    /// <summary>
    /// The uploader's open records for <paramref name="uploadIds"/>, each attachable to <paramref name="ticketId"/> (null:
    /// a new ticket). An id that isn't theirs is 404; one that lapsed or was used is 409 <c>upload_expired</c>.
    /// </summary>
    public async Task<IReadOnlyList<SupportUploadRecord>> RecordsAsync(
        Guid tenantId, Guid uploaderIdentityId, IReadOnlyList<Guid> uploadIds, Guid? ticketId, CancellationToken cancellationToken)
    {
        if (uploadIds.Count == 0) return [];
        if (uploadIds.Count > 10 || uploadIds.Distinct().Count() != uploadIds.Count)
            throw new AttachmentRefusedException(StatusCodes.Status422UnprocessableEntity, "attachments_invalid", "At most 10 files per message, each once.");
        if (!objects.IsConfigured)
            throw new AttachmentRefusedException(StatusCodes.Status503ServiceUnavailable, HostCodes.StorageUnavailable, "Attachments aren't available right now.");

        var records = await uploads.GetAsync(tenantId, uploaderIdentityId, uploadIds, cancellationToken);
        var byId = records.ToDictionary(r => r.UploadId);
        var ordered = new List<SupportUploadRecord>();
        foreach (var id in uploadIds)
        {
            if (!byId.TryGetValue(id, out var record) || (record.TicketId is { } bound && ticketId is { } target && bound != target)
                || (record.TicketId is not null && ticketId is null))
                throw new AttachmentRefusedException(StatusCodes.Status404NotFound, "not_found", "No such upload.");
            if (!record.IsOpen)
                throw new AttachmentRefusedException(StatusCodes.Status409Conflict, HostCodes.UploadExpired, "This file waited too long. Attach it again.");
            ordered.Add(record);
        }
        return ordered;
    }

    /// <summary>A request filing's file: <c>t/{tenantId}/f/{filingId}/{random128}</c> (0005_requests.sql's key shape).</summary>
    public static string FilingKey(Guid tenantId, Guid filingId) => $"t/{tenantId:D}/f/{filingId:D}/{RandomSegment()}";

    /// <summary>Seals each record onto <paramref name="ticketId"/>'s keys. On any refusal every copy made is deleted.</summary>
    public Task<IReadOnlyList<SealedFile>> SealAsync(Guid tenantId, Guid ticketId, IReadOnlyList<SupportUploadRecord> records, CancellationToken cancellationToken) =>
        SealToAsync(records, () => FinalKey(tenantId, ticketId), cancellationToken);

    /// <summary>
    /// Seals each record onto a request filing's keys, before the filing exists (its id is chosen first, so its keys can be
    /// made): a refusal deletes the copies; a crash between leaves them to the orphan rule.
    /// </summary>
    public Task<IReadOnlyList<SealedFile>> SealForFilingAsync(Guid tenantId, Guid filingId, IReadOnlyList<SupportUploadRecord> records,
        CancellationToken cancellationToken) =>
        SealToAsync(records, () => FilingKey(tenantId, filingId), cancellationToken);

    private async Task<IReadOnlyList<SealedFile>> SealToAsync(IReadOnlyList<SupportUploadRecord> records, Func<string> keyFor, CancellationToken cancellationToken)
    {
        var sealedFiles = new List<SealedFile>();
        try
        {
            foreach (var record in records)
            {
                var key = keyFor();
                if (!await objects.CopyAsync(record.StagingKey, key, cancellationToken))
                    throw new AttachmentRefusedException(StatusCodes.Status409Conflict, HostCodes.UploadExpired, "The file never reached storage. Attach it again.");
                var digest = await objects.DigestAsync(key, cancellationToken)
                             ?? throw new AttachmentRefusedException(StatusCodes.Status409Conflict, HostCodes.UploadExpired, "The file never reached storage. Attach it again.");
                sealedFiles.Add(new SealedFile(new SealedUpload(record.UploadId, key, digest.SizeBytes, digest.Sha256), record.StagingKey, null));
                Check(record, digest);
            }
            return sealedFiles;
        }
        catch
        {
            await DeleteQuietlyAsync(sealedFiles.Select(f => f.Upload.ObjectKey));
            throw;
        }
    }

    /// <summary>A new ticket's files, read through to intermediate keys (outside any transaction).</summary>
    public async Task<IReadOnlyList<PreSealedFile>> PreSealAsync(IReadOnlyList<SupportUploadRecord> records, CancellationToken cancellationToken)
    {
        var done = new List<PreSealedFile>();
        try
        {
            foreach (var record in records)
            {
                var key = $"{IntermediatePrefix}{record.UploadId:D}/{RandomSegment()}";
                if (!await objects.CopyAsync(record.StagingKey, key, cancellationToken))
                    throw new AttachmentRefusedException(StatusCodes.Status409Conflict, HostCodes.UploadExpired, "The file never reached storage. Attach it again.");
                var digest = await objects.DigestAsync(key, cancellationToken)
                             ?? throw new AttachmentRefusedException(StatusCodes.Status409Conflict, HostCodes.UploadExpired, "The file never reached storage. Attach it again.");
                done.Add(new PreSealedFile(record, key, digest));
                Check(record, digest);
            }
            return done;
        }
        catch
        {
            await DeleteQuietlyAsync(done.Select(f => f.IntermediateKey));
            throw;
        }
    }

    /// <summary>Inside the create transaction: the intermediate copies onto the new ticket's final keys.</summary>
    public async Task<IReadOnlyList<SealedFile>> FinishPreSealAsync(Guid tenantId, Guid ticketId, IReadOnlyList<PreSealedFile> files, CancellationToken cancellationToken)
    {
        var finished = new List<SealedFile>();
        try
        {
            foreach (var file in files)
            {
                var key = FinalKey(tenantId, ticketId);
                if (!await objects.CopyAsync(file.IntermediateKey, key, cancellationToken))
                    throw new SupportStorageException("An intermediate copy vanished before its seal.");
                finished.Add(new SealedFile(new SealedUpload(file.Record.UploadId, key, file.Digest.SizeBytes, file.Digest.Sha256), file.Record.StagingKey, file.IntermediateKey));
            }
            return finished;
        }
        catch
        {
            await DeleteQuietlyAsync(finished.Select(f => f.Upload.ObjectKey));
            throw;
        }
    }

    /// <summary>After the message committed: its staging (and intermediate) objects go. A failure leaves them to the sweep.</summary>
    public Task AfterSentAsync(IEnumerable<SealedFile> files) =>
        DeleteQuietlyAsync(files.SelectMany(f => new[] { f.StagingKey, f.IntermediateKey }).OfType<string>());

    /// <summary>
    /// After a refusal: the sealed copies (and intermediates) go, and with <paramref name="includeStaging"/> the staging
    /// objects too; an unexpected failure keeps staging so the
    /// person's retry still has the file.
    /// </summary>
    public Task AfterRefusedAsync(IEnumerable<SealedFile> files, IEnumerable<SupportUploadRecord> records, bool includeStaging) =>
        DeleteQuietlyAsync(files.SelectMany(f => new[] { f.Upload.ObjectKey, f.IntermediateKey }).OfType<string>()
            .Concat(includeStaging ? records.Select(r => r.StagingKey) : []));

    public Task DiscardPreSealAsync(IEnumerable<PreSealedFile> files, bool includeStaging) =>
        DeleteQuietlyAsync(files.SelectMany(f => includeStaging ? new[] { f.IntermediateKey, f.Record.StagingKey } : [f.IntermediateKey]));

    /// <summary>A signed, short download for an attachment the projector admitted.</summary>
    public Task<(string Url, DateTimeOffset ExpiresAt)> DownloadAsync(SupportAttachmentLocation file) =>
        objects.PresignDownloadAsync(file.ObjectKey, file.Attachment.FileName, file.Attachment.ContentType, DownloadLifetime);

    /// <summary>A signed, short download for a request filing's file its reader was admitted to.</summary>
    public Task<(string Url, DateTimeOffset ExpiresAt)> DownloadAsync(AgentSupport.Core.Requests.RequestFileRecord file) =>
        objects.PresignDownloadAsync(file.ObjectKey, file.FileName, file.ContentType, DownloadLifetime);

    public async Task DeleteQuietlyAsync(IEnumerable<string> keys)
    {
        foreach (var key in keys.Distinct(StringComparer.Ordinal))
        {
            try
            {
                await objects.DeleteAsync(key, CancellationToken.None);
            }
            catch (SupportStorageException ex)
            {
                // The sweep's orphan rule takes what a failed delete left.
                _logger.Log(LogLevel.Warning, ex, $"Couldn't delete a support object ({KeyKind(key)}); the sweep will.");
            }
        }
    }

    private static void Check(SupportUploadRecord record, ObjectDigest digest)
    {
        if (digest.SizeBytes <= 0 || digest.SizeBytes > record.CeilingBytes)
            throw new AttachmentRefusedException(StatusCodes.Status422UnprocessableEntity, HostCodes.UploadRejected, "The file is empty or over the size limit.");
        if (digest.ContentType is { } stored && !string.Equals(stored.Split(';')[0].Trim(), record.ContentType, StringComparison.OrdinalIgnoreCase))
            throw new AttachmentRefusedException(StatusCodes.Status422UnprocessableEntity, HostCodes.UploadRejected, "The file isn't the type it was attached as.");
    }

    private static string KeyKind(string key) => key.Split('/')[0];

    private static string RandomSegment() =>
        Convert.ToBase64String(RandomNumberGenerator.GetBytes(16)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
