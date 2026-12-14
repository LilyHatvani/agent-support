using System.Globalization;
using System.Text.Json;
using AgentSupport.Client;
using AgentSupport.Client.Wire;
using AgentSupport.Core.Authorization;
using AgentSupport.Core.Persistence;
using AgentSupport.Core.Projection;
using AgentSupport.Core.Tickets;
using AgentSupport.Api.Auth;
using AgentSupport.Api.Http;
using AgentSupport.Api.Storage;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace AgentSupport.Api.Routes;

/// <summary>
/// the <c>importer</c> caller's routes, for the migration window only (its secret is set only then). Ingest
/// runs while the tenant is <c>provisioning</c> and is refused once it is active (409 <c>tenant_active</c>); the
/// migrator never asserts a person.
/// </summary>
/// <remarks>
/// <c>ingest/batches</c> writes one batch in one transaction (<c>fn_support_ingest_batch</c> +
/// <c>fn_support_ingest_deliveries</c>): upserts keyed on the platform's legacy ids, so a re-run answers zeros. Its body
/// is the default service limit (<see cref="ServiceGate.DefaultMaxBodyBytes"/>, 4 MB). <c>ingest/attachments</c> takes one file per
/// request: its bytes are hashed as they arrive, refused on a mismatch with <c>X-Sha256</c> before anything is
/// stored, written to a final key, read back and hashed again, and only then does <c>fn_support_ingest_attachment</c>
/// switch the attachment's reference to it. A re-send of a file already stored and still in the bucket writes nothing.
/// </remarks>
public static class MigratorRoutes
{
    public static IEndpointRouteBuilder MapMigratorRoutes(this IEndpointRouteBuilder app)
    {
        var t = app.MapGroup(HelpdeskServicePaths.ServicePrefix + "/tenants/{tenantKey}").AddEndpointFilter(ApiResults.RefusalFilter);
        t.MapPost("/ingest/batches", Ingest).ForService(ServiceRoute.IngestBatch);
        // A legacy file is up to LegacyAttachmentUpload.MaxBytes (512 MB), plus slack for the transport; the gate raises the
        // request's body limit to it for this route only.
        t.MapPut("/ingest/attachments/{legacyAttachmentId:long}", IngestAttachment)
            .ForService(ServiceRoute.IngestAttachment, maxBodyBytes: LegacyAttachmentUpload.MaxBytes + 1024 * 1024);
        t.MapGet("/ingest/checkpoint", Checkpoint).ForService(ServiceRoute.IngestCheckpoint);
        t.MapPost("/activate", Activate).ForService(ServiceRoute.Activate);
        return app;
    }

    /// <summary>
    /// <c>PUT ingest/attachments/{legacyAttachmentId}</c>: one legacy file, its metadata in headers
    /// (<see cref="LegacyAttachmentUpload"/>). The SHA-256 is checked on the bytes received and again on the object read
    /// back from the bucket, BEFORE the reference switches; a mismatch stops this file alone (422
    /// <see cref="IngestRefusals.Sha256Mismatch"/>) and nothing is recorded. A file already stored with these bytes and
    /// still in the bucket writes no object and answers <see cref="IngestAttachmentResponse.Unchanged"/>, after the database has
    /// judged it like any other send.
    /// </summary>
    private static async Task<IResult> IngestAttachment(
        HttpContext http, long legacyAttachmentId, ISupportUploadStore uploads, ISupportObjectStore objects, AttachmentPipeline pipeline)
    {
        var ct = http.RequestAborted;
        var headers = http.Request.Headers;
        if (legacyAttachmentId <= 0) throw new BadBodyException("The legacy attachment id is a positive number.");
        var sha = headers[HttpSupportServiceClient.Sha256Header].ToString().Trim().ToLowerInvariant();
        if (!LegacyBatch.IsSha256(sha)) throw new BadBodyException($"{HttpSupportServiceClient.Sha256Header} is a SHA-256 in hex.");
        if (!long.TryParse(headers[HttpSupportServiceClient.LegacyMessageIdHeader].ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var messageLegacyId)
            || messageLegacyId <= 0)
            throw new BadBodyException($"{HttpSupportServiceClient.LegacyMessageIdHeader} is a positive legacy id.");
        string fileName;
        try
        {
            fileName = Uri.UnescapeDataString(headers[HttpSupportServiceClient.FileNameHeader].ToString()).Trim();
        }
        catch (UriFormatException)
        {
            throw new BadBodyException($"{HttpSupportServiceClient.FileNameHeader} isn't escaped text.");
        }
        if (fileName.Length is 0 or > 255 || fileName.Contains('\0', StringComparison.Ordinal))
            throw new BadBodyException($"{HttpSupportServiceClient.FileNameHeader} is 1 to 255 characters.");
        var contentType = http.Request.ContentType?.Split(';')[0].Trim() is { Length: > 0 } type ? type : "application/octet-stream";
        if (contentType.Length > 100) throw new BadBodyException("The Content-Type is too long.");
        var uploaderSub = headers[HttpSupportServiceClient.UploaderSubHeader].ToString() is { Length: > 0 } sub ? sub.Trim() : null;
        if (uploaderSub is not null && (uploaderSub.Length is 0 or > 200 || uploaderSub.StartsWith("erased:", StringComparison.Ordinal)))
            throw new BadBodyException($"{HttpSupportServiceClient.UploaderSubHeader} isn't a subject.");
        if (!objects.IsConfigured) return ApiResults.Error(StatusCodes.Status503ServiceUnavailable, HostCodes.StorageUnavailable);

        // One legacy file in flight per host: each buffers up to LegacyAttachmentUpload.MaxBytes to temporary disk. A second
        // send waits its turn; it is never refused for it.
        await OneFileInFlight.WaitAsync(ct);
        try
        {
            return await StoreAttachmentAsync(http, legacyAttachmentId, messageLegacyId, sha, fileName, contentType, uploaderSub, uploads, objects, pipeline);
        }
        finally
        {
            OneFileInFlight.Release();
        }
    }

    /// <summary>The one slot <c>ingest/attachments</c> runs in (per process).</summary>
    private static readonly SemaphoreSlim OneFileInFlight = new(1, 1);

    private static async Task<IResult> StoreAttachmentAsync(
        HttpContext http, long legacyAttachmentId, long messageLegacyId, string sha, string fileName, string contentType, string? uploaderSub,
        ISupportUploadStore uploads, ISupportObjectStore objects, AttachmentPipeline pipeline)
    {
        var service = http.Service();
        var ct = http.RequestAborted;
        var target = await uploads.LegacyAttachmentTargetAsync(service.Tenant.Id, messageLegacyId, legacyAttachmentId, ct);
        if (target is null)
            return ApiResults.Error(StatusCodes.Status422UnprocessableEntity, "legacy_message_unknown", "No batch has sent this file's message.");

        // Sent again, already stored with these bytes, and still in the bucket: no object is written, but the database still
        // judges it (every refusal runs: the tenant's state, a redaction, an erasure) and reconciles its metadata (the
        // uploader follows the message's author). It reuses exactly the key read here: if a removal or a replace committed
        // since (legacy_attachment_retry), nothing was written and the bytes, still unread, are stored in full below. The
        // bucket has no HEAD call here, so an open probes it.
        if (target is { ObjectKey: { } storedKey, SizeBytes: { } storedSize }
            && target.AttachmentMessageId == target.MessageId && string.Equals(target.Sha256, sha, StringComparison.Ordinal)
            && storedSize <= LegacyAttachmentUpload.MaxBytes)
        {
            bool present;
            await using (var existing = await objects.OpenAsync(storedKey, ct)) present = existing is not null;
            if (present)
            {
                try
                {
                    var kept = await uploads.IngestLegacyAttachmentAsync(service.Tenant.Id,
                        new LegacyAttachmentWrite(legacyAttachmentId, messageLegacyId, uploaderSub, storedKey, fileName, contentType, storedSize, sha, Reuse: true), ct);
                    return ApiResults.Ok(new IngestAttachmentResponse(kept.AttachmentId, storedSize, sha, IngestAttachmentResponse.Unchanged));
                }
                catch (SupportRefusalException retry) when (retry.DatabaseCode == "legacy_attachment_retry")
                {
                    // Fall through: store it in full.
                }
            }
        }

        // Legacy files have their own ceiling (Discord's captures had none), buffered to temporary disk while hashed.
        await using var body = await AttachmentPipeline.BufferAsync(http.Request.Body, LegacyAttachmentUpload.MaxBytes, ct);
        if (body.TooLarge) return ApiResults.Error(StatusCodes.Status413PayloadTooLarge, "file_too_large");
        if (!string.Equals(body.Sha256, sha, StringComparison.Ordinal))
            return ApiResults.Error(StatusCodes.Status422UnprocessableEntity, IngestRefusals.Sha256Mismatch, "The bytes received don't match X-Sha256.");

        var key = AttachmentPipeline.FinalKey(service.Tenant.Id, target.TicketId);
        await objects.PutAsync(key, body.Content, contentType, ct);
        LegacyAttachmentRecorded recorded;
        try
        {
            // The stored object, read back: the reference switches only to bytes the bucket holds as sent.
            var stored = await objects.DigestAsync(key, ct);
            if (stored is null || stored.SizeBytes != body.SizeBytes || !string.Equals(stored.Sha256, sha, StringComparison.Ordinal))
            {
                await pipeline.DeleteQuietlyAsync([key]);
                return stored is null
                    ? ApiResults.Error(StatusCodes.Status503ServiceUnavailable, HostCodes.StorageUnavailable, "The stored file couldn't be read back.")
                    : ApiResults.Error(StatusCodes.Status422UnprocessableEntity, IngestRefusals.Sha256Mismatch, "The stored file doesn't match X-Sha256.");
            }
            recorded = await uploads.IngestLegacyAttachmentAsync(service.Tenant.Id,
                new LegacyAttachmentWrite(legacyAttachmentId, messageLegacyId, uploaderSub, key, fileName, contentType, body.SizeBytes, sha), ct);
        }
        catch
        {
            // Any failure deletes the new object. On an ambiguous commit (the switch committed, the answer was lost) this
            // deletes the object the row now names: the next send finds the row's object gone, skips the shortcut and stores
            // it again under a fresh key ("replaced"). The migrator retries every failed file, so that heals it.
            await pipeline.DeleteQuietlyAsync([key]);
            throw;
        }
        if (recorded.ReplacedObjectKey is { } replaced) await pipeline.DeleteQuietlyAsync([replaced]);
        return ApiResults.Ok(new IngestAttachmentResponse(recorded.AttachmentId, body.SizeBytes, sha,
            recorded.Created ? IngestAttachmentResponse.Created : IngestAttachmentResponse.Replaced));
    }

    private static async Task<IResult> Ingest(HttpContext http, ISupportTransportStore transport, AttachmentPipeline pipeline)
    {
        var batch = await ServiceBodies.ReadAsync<IngestBatchRequest>(http.Request);
        var checkpoint = LegacyBatch.Checkpoint(batch.Checkpoint);
        LegacyBatch.Validate(batch);
        var deliveries = (batch.Deliveries ?? []).Select(d => new SupportLegacyDelivery(d.MessageLegacyId, d.Attempts)).ToArray();
        var result = await transport.IngestBatchAsync(
            http.Service().Tenant.Id, checkpoint, JsonSerializer.Serialize(batch with { Deliveries = null }, SupportJson.Options),
            deliveries, LegacyBatch.RelayPayload, http.RequestAborted);
        var changed = IngestKinds.All.ToDictionary(kind => kind, kind => result.Changed.GetValueOrDefault(kind), StringComparer.Ordinal);
        var skipped = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            [IngestKinds.Deliveries] = result.Skipped.GetValueOrDefault(IngestKinds.Deliveries),
            [IngestKinds.Attachments] = result.Skipped.GetValueOrDefault(IngestKinds.Attachments),
        };
        // The removed files' objects, once their rows are gone (committed): a failed delete is the orphan sweep's.
        await pipeline.DeleteQuietlyAsync(result.RemovedObjectKeys);
        return ApiResults.Ok(new IngestBatchResponse(checkpoint.ToString(CultureInfo.InvariantCulture), changed, skipped));
    }

    private static async Task<IResult> Checkpoint(HttpContext http, ISupportTransportStore transport)
    {
        var (checkpoint, counts) = await transport.LegacyCheckpointAsync(http.Service().Tenant.Id, http.RequestAborted);
        return ApiResults.Ok(new IngestCheckpoint(checkpoint?.ToString(CultureInfo.InvariantCulture), counts));
    }

    /// <summary>
    /// <c>activate</c> (step 5) on the migrator's freeze attestation item 5): a body without it is 400;
    /// the database refuses anything but the platform's store <c>support</c> and a final delta of 0 (409 <c>activation_unattested</c>).
    /// </summary>
    private static async Task<IResult> Activate(HttpContext http, ISupportTransportStore transport)
    {
        var attestation = await ServiceBodies.ReadAsync<ActivationRequest>(http.Request);
        var (state, next) = await transport.ActivateTenantAsync(
            http.Service().Tenant.Id, attestation.SourceStore, attestation.FinalDeltaChanges, http.RequestAborted);
        return ApiResults.Ok(new ActivationResponse(state, next));
    }
}

/// <summary>
/// The shape checks of an ingest batch that are the caller's 400 (a malformed checkpoint, a value outside a vocabulary,
/// an id the database can't hold); what only the stored rows can judge (an unknown parent, a taken name, a checkpoint
/// behind the stored one) is the schema's 409 / 422.
/// </summary>
internal static class LegacyBatch
{
    /// <summary>A SHA-256 as lowercase hex (64 characters).</summary>
    public static bool IsSha256(string value) => value.Length == 64 && value.All(char.IsAsciiHexDigitLower);

    /// <summary>A whole number, digits only: the batch sequence the checkpoint read reports back.</summary>
    public static long Checkpoint(string checkpoint) =>
        long.TryParse(checkpoint, NumberStyles.None, CultureInfo.InvariantCulture, out var value)
            ? value
            : throw new BadBodyException("'checkpoint' is a whole number.");

    public static void Validate(IngestBatchRequest batch)
    {
        foreach (var (c, i) in (batch.Categories ?? []).Select((x, n) => (x, n)))
        {
            LegacyId(c.LegacyId, $"categories[{i}].legacyId");
            if (!SupportVocabulary.IsPriority(c.DefaultPriority)) throw Bad($"categories[{i}].defaultPriority", "a priority");
        }

        foreach (var (k, i) in (batch.Tickets ?? []).Select((x, n) => (x, n)))
        {
            var at = $"tickets[{i}]";
            LegacyId(k.LegacyId, at + ".legacyId");
            if (k.CategoryLegacyId is { } category) LegacyId(category, at + ".categoryLegacyId");
            Subject(k.RequesterSub, at + ".requesterSub");
            if (k.AssigneeSub is { } assignee) Subject(assignee, at + ".assigneeSub");
            if (k.ClosedBySub is { } closer) Subject(closer, at + ".closedBySub");
            if (!SupportVocabulary.TryParseStatus(k.Status, out _)) throw Bad(at + ".status", "a ticket status");
            if (!SupportVocabulary.IsPriority(k.Priority)) throw Bad(at + ".priority", "a priority");
            if (k.Origin is not ("web" or "discord")) throw Bad(at + ".origin", "web or discord");
            if (k.CreatedVia is not ("web" or "discord" or "intake" or "security_report" or "staff")) throw Bad(at + ".createdVia", "web, discord, intake, security_report or staff");
            if (k.ChannelState is not (null or LegacyTicket.ChannelBound or LegacyTicket.ChannelUnbound or LegacyTicket.ChannelDeleted))
                throw Bad(at + ".channelState", "bound, unbound or deleted");
        }

        foreach (var (m, i) in (batch.Messages ?? []).Select((x, n) => (x, n)))
        {
            var at = $"messages[{i}]";
            LegacyId(m.LegacyId, at + ".legacyId");
            LegacyId(m.TicketLegacyId, at + ".ticketLegacyId");
            if (m.AuthorSub is { } author) Subject(author, at + ".authorSub");
            if (!SupportVocabulary.TryParseAuthorRole(m.AuthorRole, out _)) throw Bad(at + ".authorRole", "requester, staff, participant or system");
            if (!SupportVocabulary.TryParseVisibility(m.Visibility, out _)) throw Bad(at + ".visibility", "public or internal");
            if (m.Origin is not ("web" or "discord")) throw Bad(at + ".origin", "web or discord");
            if (m.DiscordMessageId is { } discord) Snowflake(discord, at + ".discordMessageId");
        }

        foreach (var (b, i) in (batch.Bindings ?? []).Select((x, n) => (x, n)))
        {
            var at = $"bindings[{i}]";
            LegacyId(b.TicketLegacyId, at + ".ticketLegacyId");
            Snowflake(b.ApplicationId, at + ".applicationId");
            Snowflake(b.GuildId, at + ".guildId");
            Snowflake(b.ChannelId, at + ".channelId");
        }

        foreach (var (s, i) in (batch.Settings ?? []).Select((x, n) => (x, n)))
        {
            var at = $"settings[{i}]";
            Snowflake(s.ApplicationId, at + ".applicationId");
            Snowflake(s.Settings.GuildId, at + ".settings.guildId");
            // 0 clears an id, as on the bot's settings route.
            foreach (var (id, name) in new[]
                     {
                         (s.Settings.TicketChannelCategoryId, "ticketChannelCategoryId"), (s.Settings.LogChannelId, "logChannelId"),
                         (s.Settings.AdminRoleId, "adminRoleId"), (s.Settings.SupportRoleId, "supportRoleId"),
                     })
            {
                if (id is > long.MaxValue) throw Bad($"{at}.settings.{name}", "a Discord id");
            }
        }

        foreach (var (d, i) in (batch.Deliveries ?? []).Select((x, n) => (x, n)))
        {
            LegacyId(d.MessageLegacyId, $"deliveries[{i}].messageLegacyId");
            if (d.Attempts < 0) throw Bad($"deliveries[{i}].attempts", "zero or more");
        }

        foreach (var (id, i) in (batch.RemovedAttachments ?? []).Select((x, n) => (x, n)))
            LegacyId(id, $"removedAttachments[{i}]");
    }

    /// <summary>The relay projection of a legacy reply, exactly as a live one is enqueued (SupportFanOut).</summary>
    public static string? RelayPayload(SupportRelaySource source) =>
        Audience.RelayPayload(source.Ticket, source.Message, source.Attachments, source.Names) is { } relay
            ? JsonSerializer.Serialize(relay)
            : null;

    private static void LegacyId(long id, string name)
    {
        if (id <= 0) throw Bad(name, "a positive legacy id");
    }

    /// <summary>A platform user id, or <see cref="LegacySubjects.DeletedAccount"/>: what <c>fn_support_ensure_identity</c> takes.</summary>
    private static void Subject(string sub, string name)
    {
        if (string.IsNullOrWhiteSpace(sub) || sub.Length > 200 || sub.StartsWith("erased:", StringComparison.Ordinal)) throw Bad(name, "a subject");
    }

    /// <summary>A Discord id the database's bigint holds (every one Discord has issued).</summary>
    private static void Snowflake(ulong id, string name)
    {
        if (id is 0 or > long.MaxValue) throw Bad(name, "a Discord id");
    }

    private static BadBodyException Bad(string name, string what) => new($"'{name}' isn't {what}.");
}
