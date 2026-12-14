namespace AgentSupport.Client.Wire;

// The importer caller's routes: upserts keyed on the platform's legacy ids, so a second run changes nothing and a
// killed run resumes from its checkpoint. People are named by the platform user id (the token sub), which Support
// files under the trusted issuer. The importer may widen these; the keys and the shape of a
// batch are pinned here first so both sides build against one contract.

public sealed record LegacyCategory(
    long LegacyId,
    string Name,
    string? Description,
    string? Emoji,
    bool IsActive,
    int SortOrder,
    string DefaultPriority,
    bool AcceptsIntake);

public sealed record LegacyTicket(
    long LegacyId,
    long? CategoryLegacyId,
    string RequesterSub,
    string? AssigneeSub,
    string Status,
    string Priority,
    string Subject,
    string Origin,
    string CreatedVia,
    bool DiscordTainted,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt,
    DateTimeOffset? ClosedAt = null,
    string? ClosedBySub = null,
    DateTimeOffset? LegalHoldUntil = null,
    string? LegalHoldReason = null,
    DateTimeOffset? RedactedAt = null,
    IReadOnlyList<string>? Refs = null,
    string? ChannelState = null,
    DateTimeOffset? ChannelDeletedAt = null)
{
    /// <summary><see cref="ChannelState"/>: the ticket's channel is live (its binding comes in <c>bindings</c>).</summary>
    public const string ChannelBound = "bound";

    /// <summary><see cref="ChannelState"/>: the platform holds no channel for it any more (its ids cleared).</summary>
    public const string ChannelUnbound = "unbound";

    /// <summary><see cref="ChannelState"/>: the channel was deleted (the platform's <c>discord_channel_deleted_at</c>, sent as <see cref="ChannelDeletedAt"/>).</summary>
    public const string ChannelDeleted = "deleted";
}

/// <summary>
/// <see cref="AuthorSub"/> null only for a system-authored message. <see cref="SyncFailedAt"/> is the platform's
/// <c>sync_failed_at</c>: the old relay gave up on it, so it is never sent to Discord again.
/// The platform keeps no redaction stamp on a message (account deletion, step 4b, rewrites the text and hands it to user 0), so
/// <see cref="RedactedAt"/> is usually null and Support derives it: a message whose <see cref="AuthorSub"/> is
/// <see cref="LegacySubjects.DeletedAccount"/> is redacted when its <see cref="Content"/> is
/// <see cref="LegacySubjects.RedactedContent"/> or its ticket has no live legal hold (a live person quoting the
/// placeholder is left alone). A redacted message is stored with that placeholder and no Discord id, its
/// redaction time the ticket's <c>updatedAt</c> or its own time, whichever is later; it is never relayed, and no later
/// batch brings its words back.
/// </summary>
public sealed record LegacyMessage(
    long LegacyId,
    long TicketLegacyId,
    string AuthorRole,
    string Visibility,
    bool StaffMasked,
    bool IsAssistant,
    string Content,
    string Origin,
    DateTimeOffset CreatedAt,
    string? AuthorSub = null,
    ulong? DiscordMessageId = null,
    DateTimeOffset? RedactedAt = null,
    DateTimeOffset? SyncFailedAt = null);

public sealed record LegacyBinding(long TicketLegacyId, ulong ApplicationId, ulong GuildId, ulong ChannelId, DateTimeOffset BoundAt);

public sealed record LegacyDiscordSettings(ulong ApplicationId, DiscordTicketSettings Settings);

/// <summary>A legacy web reply still undelivered at the freeze: delivered once by the new bot.</summary>
public sealed record LegacyPendingDelivery(long MessageLegacyId, int Attempts);

/// <summary>
/// <c>POST ingest/batches</c>: everything optional but the checkpoint, written in one transaction (a refusal writes
/// nothing). <see cref="Checkpoint"/> is a whole number that never goes back: one older than the stored one is 409
/// <c>checkpoint_behind</c>, an equal one is a retry, so a full run and its deltas count on from the last stored one
/// (<c>GET ingest/checkpoint</c>); 409 <see cref="IngestRefusals.IdentityErasedRetry"/> asks for exactly that retry.
/// Within a batch the kinds land in member order; across batches the migrator sends a row's parents first (a message
/// after its ticket), messages oldest first (their order is the conversation's cursor), and a delivery after its
/// message's attachments (the payload names them). A batch carrying only settings stamps no checkpoint (settings have
/// no legacy map row). <see cref="RemovedAttachments"/> is the delta's anti-join for files: legacy attachment ids the platform no
/// longer has; their Support rows go and their objects are deleted after commit, except a file on a ticket under a live
/// legal hold (counted in <see cref="IngestBatchResponse.Skipped"/> under <see cref="IngestKinds.Attachments"/>).
/// </summary>
public sealed record IngestBatchRequest(
    string Checkpoint,
    IReadOnlyList<LegacyCategory>? Categories = null,
    IReadOnlyList<LegacyTicket>? Tickets = null,
    IReadOnlyList<LegacyMessage>? Messages = null,
    IReadOnlyList<LegacyBinding>? Bindings = null,
    IReadOnlyList<LegacyDiscordSettings>? Settings = null,
    IReadOnlyList<LegacyPendingDelivery>? Deliveries = null,
    IReadOnlyList<long>? RemovedAttachments = null);

/// <summary>
/// Rows written (inserted or changed) per kind, keyed by <see cref="IngestKinds"/>; a re-run of the same batch answers
/// zeros. <see cref="Checkpoint"/> is the batch's own, as stored. <see cref="Skipped"/> counts what the batch asked for
/// and Support left alone on purpose (key <see cref="IngestKinds.Deliveries"/>: a pending relay of a message that is
/// redacted, on a redacted ticket, or one the platform already gave up on; <see cref="IngestKinds.Attachments"/>: a file removal a legal
/// hold refused), so the counts never lie.
/// </summary>
public sealed record IngestBatchResponse(
    string Checkpoint,
    IReadOnlyDictionary<string, int> Changed,
    IReadOnlyDictionary<string, int>? Skipped = null);

/// <summary>The keys of <see cref="IngestBatchResponse.Changed"/>: the batch's own member names.</summary>
public static class IngestKinds
{
    public const string Categories = "categories";
    public const string Tickets = "tickets";
    public const string Messages = "messages";
    public const string Bindings = "bindings";
    public const string Settings = "settings";

    /// <summary>Pending deliveries enqueued, plus earlier ones closed because the old bot has since delivered the message.</summary>
    public const string Deliveries = "deliveries";

    /// <summary>Files removed (<see cref="IngestBatchRequest.RemovedAttachments"/>); skipped ones are held.</summary>
    public const string Attachments = "attachments";

    public static IReadOnlyList<string> All { get; } = [Categories, Tickets, Messages, Bindings, Settings, Deliveries, Attachments];
}

/// <summary>
/// Subjects with a meaning of their own in a batch. The platform's account deletion hands a deleted person's tickets, messages and
/// files to its sentinel user 0 (<c>UserDeletionConstants.SentinelUserId</c>, <c>53_user_deletion_functions.sql</c>
/// step 4) and keeps no trace of who they were: sent as a requester, author, assignee or closer, Support files it under
/// the tenant's one erased identity ("deleted-sentinel requesters mapped to an erased identity"), which can
/// never act and is never asked about.
/// </summary>
public static class LegacySubjects
{
    public const string DeletedAccount = "0";

    /// <summary>The text the platform's account deletion (and Support's erasure) leaves in place of a deleted person's message.</summary>
    public const string RedactedContent = "[message deleted - account removed]";
}

/// <summary>The ingest refusals the migrator acts on, per batch or per file.</summary>
public static class IngestRefusals
{
    /// <summary>
    /// 409, retry: a person the batch (or a file's uploader) names was erased while it ran (an erasure job committed
    /// between resolving them and locking them). Nothing was written; send the same batch (an equal checkpoint is a retry)
    /// or file again, and the next attempt files their rows under a fresh identity.
    /// </summary>
    public const string IdentityErasedRetry = "identity_erased_retry";

    /// <summary>
    /// 422, this file only: the bytes received, or the object read back from the bucket, don't hash to the
    /// <c>X-Sha256</c> sent. Nothing was recorded and no reference switched; report it and re-read the file from the platform.
    /// </summary>
    public const string Sha256Mismatch = "sha256_mismatch";

    /// <summary>
    /// 409, this file only, final: its message or ticket is redacted, or its person is erased or has an erasure pending
    /// (and no legal hold keeps the file). Support won't hold it; nothing was recorded.
    /// </summary>
    public const string AttachmentErased = "legacy_attachment_erased";

    /// <summary>
    /// 422, this file only: <c>X-Uploader-Sub</c> names someone other than the file's message's author. A file's uploader IS
    /// its message's author (the platform files a capture under it and its deletion moves both); leave the header out to mean that.
    /// </summary>
    public const string UploaderMismatch = "legacy_uploader_mismatch";
}

/// <summary><c>GET ingest/checkpoint</c>: the last committed checkpoint and the migrated counts per kind.</summary>
public sealed record IngestCheckpoint(string? Checkpoint, IReadOnlyDictionary<string, long> Counts);

/// <summary>
/// The metadata of <c>PUT ingest/attachments/{legacyAttachmentId}</c>, sent as headers beside the bytes. Answered 200
/// only once the bytes received AND the stored object read back hash to <see cref="Sha256"/>: the attachment's
/// reference switches only after that. Each file is its own request, so a mismatch (422
/// <see cref="IngestRefusals.Sha256Mismatch"/>) or an erased file (409 <see cref="IngestRefusals.AttachmentErased"/>) stops
/// that file alone. Send a file after its message's batch; a re-send of one already stored with these bytes and still in the
/// bucket writes no object (answered <see cref="IngestAttachmentResponse.Unchanged"/>), but is still judged: its refusals run
/// and its metadata is reconciled. <see cref="UploaderSub"/> is optional and, when sent, must be the message's author
/// (422 <see cref="IngestRefusals.UploaderMismatch"/>). Up to <see cref="MaxBytes"/>.
/// </summary>
public sealed record LegacyAttachmentUpload(
    long LegacyAttachmentId,
    long MessageLegacyId,
    string FileName,
    string ContentType,
    string Sha256,
    string? UploaderSub = null)
{
    /// <summary>
    /// The largest legacy file Support takes: 512 MB (Discord's largest upload is 500 MB, and the platform's Discord capture had no
    /// cap), so nobody loses a file they have. Live uploads keep the tenant's ceiling (50 MB on the integrated tenant).
    /// The service buffers a file to its temporary disk while it hashes it, and takes one legacy file at a time (a second
    /// send waits its turn, it is never refused for it), so it needs this much free temporary disk. Give the migrator's
    /// HttpClient a timeout well past its 100 s default: a 512 MB upload plus the read-back can take longer, and a send
    /// that timed out is simply sent again (the stored file answers <see cref="IngestAttachmentResponse.Unchanged"/> or is
    /// stored again, <see cref="IngestAttachmentResponse.Replaced"/>).
    /// </summary>
    public const long MaxBytes = 512L * 1024 * 1024;
}

/// <summary>A stored legacy file and what this request did to it (<see cref="Outcome"/>).</summary>
public sealed record IngestAttachmentResponse(Guid AttachmentId, long SizeBytes, string Sha256, string Outcome = "created")
{
    /// <summary>First stored.</summary>
    public const string Created = "created";

    /// <summary>Stored again under a fresh key (its object was gone, or the platform's bytes changed); the old object deleted.</summary>
    public const string Replaced = "replaced";

    /// <summary>Already stored with these bytes: nothing written.</summary>
    public const string Unchanged = "unchanged";
}

/// <summary>
/// <c>POST activate</c>'s attestation item 5): what the migrator read in one the platform snapshot just before it
/// asked. Support refuses (409 <see cref="SupportErrorCodes.ActivationUnattested"/>) unless <see cref="SourceStore"/> is
/// <see cref="FrozenStore"/> and <see cref="FinalDeltaChanges"/> is 0. A body without both members is 400.
/// </summary>
/// <param name="SourceStore">the platform's <c>ticket_store_state.store</c>, as read.</param>
/// <param name="FinalDeltaChanges">The rows a final delta against that same snapshot found to send.</param>
public sealed record ActivationRequest(string SourceStore, int FinalDeltaChanges)
{
    /// <summary>The store value that says the platform's ticket writes are frozen (the cutover wrote it).</summary>
    public const string FrozenStore = "support";
}

/// <summary><c>POST activate</c>: the tenant goes active and numbering continues after the last legacy number.</summary>
public sealed record ActivationResponse(string State, long NextNumber);
