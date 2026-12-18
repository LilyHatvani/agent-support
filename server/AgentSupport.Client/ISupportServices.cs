using AgentSupport.Client.Wire;

namespace AgentSupport.Client;

/// <summary>
/// The <c>platform</c> caller's view of Support: the platform, the platform, the platform and the platform. Every call is
/// on the integrated tenant; a refusal is <see cref="SupportServiceException"/>, an outage
/// <see cref="SupportServiceUnavailableException"/>.
/// </summary>
public interface ISupportPlatformService
{
    /// <summary><c>POST filings</c>: files (or, with a ticket number, appends to) an intake or security-report ticket.</summary>
    Task<FilingResponse> FileAsync(FilingRequest filing, CancellationToken cancellationToken = default);

    /// <summary><c>GET people/{sub}/unread</c>.</summary>
    Task<bool> HasUnreadAsync(string sub, CancellationToken cancellationToken = default);

    /// <summary><c>GET people/{sub}/tickets</c>, optionally only those <paramref name="createdVia"/> (e.g. <c>intake</c>).</summary>
    Task<PersonTicketPage> ListPersonTicketsAsync(string sub, string? createdVia = null, string? cursor = null, CancellationToken cancellationToken = default);

    /// <summary><c>GET summary</c>.</summary>
    Task<SupportSummary> GetSummaryAsync(CancellationToken cancellationToken = default);

    /// <summary><c>GET tickets?status&amp;staleSince&amp;cursor</c> (Today's rows, the webhook's "newly stale").</summary>
    Task<ServiceTicketPage> ListTicketsAsync(string? status = null, DateTimeOffset? staleSince = null, string? cursor = null, CancellationToken cancellationToken = default);

    /// <summary><c>GET tickets/created-since?cursor</c> (the staff webhook).</summary>
    Task<ServiceTicketPage> ListTicketsCreatedSinceAsync(string? cursor = null, CancellationToken cancellationToken = default);

    /// <summary><c>POST identities/merge</c>.</summary>
    Task<IdentityMergeResponse> MergeIdentitiesAsync(IdentityMergeRequest merge, CancellationToken cancellationToken = default);

    /// <summary><c>POST erasures</c>: the job id to poll.</summary>
    Task<Guid> RequestErasureAsync(string sub, CancellationToken cancellationToken = default);

    /// <summary><c>GET erasures/{jobId}</c>; null when Support has no such job.</summary>
    Task<ErasureStatus?> GetErasureAsync(Guid jobId, CancellationToken cancellationToken = default);

    /// <summary>
    /// <c>GET tickets/{number}/status</c> ("Ask the reporter"'s ticket on the filed-report case page after the switch);
    /// null when Support has no such ticket.
    /// </summary>
    Task<PlatformTicketStatus?> GetTicketStatusAsync(long number, CancellationToken cancellationToken = default);
}

/// <summary>The <c>bot</c> caller's view of Support: the platform's relay, commands and capture.</summary>
public interface ISupportBotService
{
    Task<IReadOnlyList<ClaimedDelivery>> ClaimDeliveriesAsync(ulong applicationId, int limit, CancellationToken cancellationToken = default);

    /// <summary>The bytes of a delivery's file, streamed (dispose the answer).</summary>
    Task<SupportFileStream> OpenDeliveryFileAsync(Guid deliveryId, Guid attachmentId, CancellationToken cancellationToken = default);

    Task MarkDeliveredAsync(Guid deliveryId, ulong discordMessageId, CancellationToken cancellationToken = default);

    Task MarkFailedAsync(Guid deliveryId, string reason, bool retryable, CancellationToken cancellationToken = default);

    /// <summary>
    /// <c>POST deliveries/{id}/deferred</c>: no answer, or a failure before the send; no attempt is spent
    /// (<see cref="DeliveryDeferredRequest"/>). <paramref name="reason"/> is a deferral code
    /// (<see cref="DeliveryReasons.IsDeferralCode"/>); anything else throws before sending.
    /// </summary>
    Task DeferDeliveryAsync(Guid deliveryId, string reason, CancellationToken cancellationToken = default);

    Task<DiscordTicket> OpenDiscordTicketAsync(DiscordOpenTicketRequest request, CancellationToken cancellationToken = default);

    /// <summary><c>GET discord/tickets</c>: staff (per) see all, anyone else their own.</summary>
    Task<DiscordTicketPage> ListDiscordTicketsAsync(string? actorSub, DiscordActorFacts discord, string? status = null, string? cursor = null, CancellationToken cancellationToken = default);

    /// <summary>
    /// <c>GET discord/channels/{channelId}</c>; null when the channel isn't bound to a ticket. Priority and assignee are
    /// empty: asked this way, no one is known to be staff.
    /// </summary>
    Task<DiscordChannelInfo?> GetDiscordChannelAsync(ulong channelId, CancellationToken cancellationToken = default);

    /// <summary>
    /// <c>GET discord/channels/{channelId}</c> as the member in <paramref name="discord"/>: priority and assignee only when
    /// they are the server's staff.
    /// </summary>
    Task<DiscordChannelInfo?> GetDiscordChannelAsync(ulong channelId, DiscordActorFacts discord, CancellationToken cancellationToken = default);

    Task<DiscordTicket> ActOnDiscordTicketAsync(long number, DiscordTicketActionRequest action, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<DiscordCategory>> ListDiscordCategoriesAsync(CancellationToken cancellationToken = default);

    Task<DiscordCategory> CreateDiscordCategoryAsync(DiscordCategoryCreateRequest request, CancellationToken cancellationToken = default);

    Task DeactivateDiscordCategoryAsync(Guid categoryId, DiscordActorRequest actor, CancellationToken cancellationToken = default);

    /// <summary><c>GET discord/settings</c>; null when the guild has none.</summary>
    Task<DiscordTicketSettings?> GetDiscordSettingsAsync(ulong guildId, string? actorSub, DiscordActorFacts discord, CancellationToken cancellationToken = default);

    Task<DiscordTicketSettings> PutDiscordSettingsAsync(DiscordSettingsPutRequest request, CancellationToken cancellationToken = default);

    Task<DiscordMessageCaptureResponse> CaptureDiscordMessageAsync(ulong channelId, DiscordMessageCaptureRequest capture, CancellationToken cancellationToken = default);

    /// <summary><c>PUT discord/channels/{channelId}/messages/{discordMessageId}/attachments</c>: the file's bytes.</summary>
    Task CaptureDiscordAttachmentAsync(
        ulong channelId, ulong discordMessageId, ulong discordAttachmentId, Stream content, string contentType, string fileName, CancellationToken cancellationToken = default);

    /// <summary><c>POST discord/channels/{channelId}/destroyed</c>: deleted outside the bot; the ticket closes as <c>system</c>.</summary>
    Task ReportChannelDestroyedAsync(ulong channelId, CancellationToken cancellationToken = default);

    /// <summary><c>POST discord/guilds/{guildId}/resolve</c> (no tenant): the community this server is; null when it is none.</summary>
    Task<DiscordGuildResolution?> ResolveGuildAsync(ulong guildId, ulong applicationId, CancellationToken cancellationToken = default);

    /// <summary><c>POST discord/guilds/{guildId}/community</c> (no tenant): makes the server a community, for the instance's owner only.</summary>
    Task<DiscordGuildCommunityResponse> RegisterCommunityAsync(ulong guildId, DiscordGuildCommunityRequest request, CancellationToken cancellationToken = default);

    /// <summary><c>GET discord/catchup</c>: the live ticket channels to catch up after an outage.</summary>
    Task<IReadOnlyList<DiscordCatchupChannel>> CatchupAsync(ulong applicationId, CancellationToken cancellationToken = default);

    /// <summary><c>POST discord/members/facts</c>: facts seen outside a command; only known people are recorded.</summary>
    Task<DiscordMemberFactsResponse> ReportMemberFactsAsync(DiscordMemberFactsRequest request, CancellationToken cancellationToken = default);

    /// <summary><c>GET discord/members/facts</c>: who the community holds staff-like facts for.</summary>
    Task<DiscordFactHolders> GetFactHoldersAsync(CancellationToken cancellationToken = default);

    /// <summary><c>POST discord/status</c>: the bot serves this server; its open problems.</summary>
    Task ReportStatusAsync(DiscordStatusRequest request, CancellationToken cancellationToken = default);

    /// <summary><c>GET discord/tickets/{n}/transcript</c>: the TXT transcript; null when there is no such ticket.</summary>
    Task<string?> GetTranscriptAsync(long number, CancellationToken cancellationToken = default);
}

/// <summary>The <c>importer</c> caller's view of Support, set only for the migration window.</summary>
public interface ISupportMigratorService
{
    Task<IngestBatchResponse> IngestBatchAsync(IngestBatchRequest batch, CancellationToken cancellationToken = default);

    Task<IngestAttachmentResponse> IngestAttachmentAsync(LegacyAttachmentUpload attachment, Stream content, CancellationToken cancellationToken = default);

    Task<IngestCheckpoint> GetCheckpointAsync(CancellationToken cancellationToken = default);

    /// <summary><c>POST activate</c> with the migrator's freeze attestation (<see cref="ActivationRequest"/>, item 5).</summary>
    Task<ActivationResponse> ActivateAsync(ActivationRequest attestation, CancellationToken cancellationToken = default);
}

/// <summary>A streamed file answer; disposing it releases the connection.</summary>
public sealed class SupportFileStream(Stream content, string contentType, string? fileName, long? length, IDisposable owner) : IAsyncDisposable, IDisposable
{
    public Stream Content { get; } = content;
    public string ContentType { get; } = contentType;
    public string? FileName { get; } = fileName;
    public long? Length { get; } = length;

    public void Dispose()
    {
        Content.Dispose();
        owner.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        await Content.DisposeAsync();
        owner.Dispose();
    }
}
