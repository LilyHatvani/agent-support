using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using AgentSupport.Client.Wire;

namespace AgentSupport.Client;

/// <summary>
/// One the platform caller's configuration: its caller id (<see cref="SupportServiceCallers"/>), its own secret (its text never
/// prints), and the tenant every route names (the integrated tenant for every the platform caller).
/// </summary>
public sealed class SupportServiceClientOptions(string callerId, string secret, string tenantKey)
{
    public string CallerId { get; } = callerId;
    public string Secret { get; } = secret;
    public string TenantKey { get; } = tenantKey;

    public override string ToString() => $"SupportServiceClientOptions {{ CallerId = {CallerId}, Secret = ***, TenantKey = {TenantKey} }}";
}

/// <summary>
/// Support's service routes over HTTP, for the platform's callers. The <see cref="HttpClient"/> carries the service's
/// private base address ending in the service-route prefix (with its trailing slash) and the timeout; every request
/// carries <see cref="SupportServiceCallers.CallerHeader"/> and <see cref="SupportServiceCallers.SecretHeader"/>.
/// One instance is one caller: it implements every caller's interface so a host registers one type, and a method of
/// another caller's set is refused here (a misconfiguration, not an opaque 401 from the gate).
/// </summary>
/// <remarks>
/// Build the <see cref="HttpClient"/> on <see cref="CreateHttpHandler"/>: <see cref="HttpClient"/> forwards custom
/// headers on a redirect, so following one would carry the secret to wherever it points.
/// </remarks>
public sealed class HttpSupportServiceClient : ISupportPlatformService, ISupportBotService, ISupportMigratorService
{
    private readonly HttpClient _http;
    private readonly SupportServiceClientOptions _options;
    private readonly string? _tenant;

    public HttpSupportServiceClient(HttpClient http, SupportServiceClientOptions options)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentException.ThrowIfNullOrEmpty(options.CallerId, nameof(options));
        ArgumentException.ThrowIfNullOrEmpty(options.Secret, nameof(options));
        ArgumentException.ThrowIfNullOrEmpty(options.TenantKey, nameof(options));
        if (options.CallerId is not (SupportServiceCallers.Platform or SupportServiceCallers.Bot or SupportServiceCallers.Importer))
            throw new ArgumentException($"Unknown Support caller '{options.CallerId}'.", nameof(options));
        _http = http;
        _options = options;
        _tenant = $"tenants/{Uri.EscapeDataString(options.TenantKey)}/";
    }

    private HttpSupportServiceClient(HttpClient http, SupportServiceClientOptions options, string? tenantKey)
    {
        _http = http;
        _options = options;
        _tenant = tenantKey is null ? null : $"tenants/{Uri.EscapeDataString(tenantKey)}/";
    }

    /// <summary>
    /// The bot of a standalone instance, serving many communities: no tenant of its own. Its server-level calls
    /// (<see cref="ResolveGuildAsync"/>, <see cref="RegisterCommunityAsync"/>) name none; every other call goes through
    /// <see cref="WithTenant"/> with the community's key those answer.
    /// </summary>
    public static HttpSupportServiceClient ForCommunityBot(HttpClient http, string secret)
    {
        ArgumentNullException.ThrowIfNull(http);
        ArgumentException.ThrowIfNullOrEmpty(secret);
        return new HttpSupportServiceClient(http, new SupportServiceClientOptions(SupportServiceCallers.Bot, secret, "-"), tenantKey: null);
    }

    /// <summary>The same caller and connection, naming <paramref name="tenantKey"/> on every tenant route.</summary>
    public HttpSupportServiceClient WithTenant(string tenantKey)
    {
        ArgumentException.ThrowIfNullOrEmpty(tenantKey);
        return new HttpSupportServiceClient(_http, _options, tenantKey);
    }

    /// <summary>No redirects (they'd forward the secret), no automatic decompression, connections recycled every few minutes.</summary>
    public static SocketsHttpHandler CreateHttpHandler() => new()
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.None,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        UseProxy = false,
    };

    // ---- platform ----

    public async Task<FilingResponse> FileAsync(FilingRequest filing, CancellationToken cancellationToken = default)
    {
        Require(SupportServiceCallers.Platform);
        ArgumentNullException.ThrowIfNull(filing);
        using var response = await SendAsync(HttpMethod.Post, "filings", Json(filing), cancellationToken);
        return await ReadAsync<FilingResponse>(response, cancellationToken);
    }

    public async Task<bool> HasUnreadAsync(string sub, CancellationToken cancellationToken = default)
    {
        Require(SupportServiceCallers.Platform);
        ArgumentException.ThrowIfNullOrEmpty(sub);
        using var response = await SendAsync(HttpMethod.Get, $"people/{Uri.EscapeDataString(sub)}/unread", null, cancellationToken);
        return (await ReadAsync<UnreadResponse>(response, cancellationToken)).HasUnread;
    }

    public async Task<PersonTicketPage> ListPersonTicketsAsync(string sub, string? createdVia = null, string? cursor = null, CancellationToken cancellationToken = default)
    {
        Require(SupportServiceCallers.Platform);
        ArgumentException.ThrowIfNullOrEmpty(sub);
        var url = $"people/{Uri.EscapeDataString(sub)}/tickets" + Query(("createdVia", createdVia), ("cursor", cursor));
        using var response = await SendAsync(HttpMethod.Get, url, null, cancellationToken);
        return await ReadAsync<PersonTicketPage>(response, cancellationToken);
    }

    public async Task<SupportSummary> GetSummaryAsync(CancellationToken cancellationToken = default)
    {
        Require(SupportServiceCallers.Platform);
        using var response = await SendAsync(HttpMethod.Get, "summary", null, cancellationToken);
        return await ReadAsync<SupportSummary>(response, cancellationToken);
    }

    public async Task<ServiceTicketPage> ListTicketsAsync(string? status = null, DateTimeOffset? staleSince = null, string? cursor = null, CancellationToken cancellationToken = default)
    {
        Require(SupportServiceCallers.Platform);
        var url = "tickets" + Query(
            ("status", status),
            ("staleSince", staleSince?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)),
            ("cursor", cursor));
        using var response = await SendAsync(HttpMethod.Get, url, null, cancellationToken);
        return await ReadAsync<ServiceTicketPage>(response, cancellationToken);
    }

    public async Task<ServiceTicketPage> ListTicketsCreatedSinceAsync(string? cursor = null, CancellationToken cancellationToken = default)
    {
        Require(SupportServiceCallers.Platform);
        using var response = await SendAsync(HttpMethod.Get, "tickets/created-since" + Query(("cursor", cursor)), null, cancellationToken);
        return await ReadAsync<ServiceTicketPage>(response, cancellationToken);
    }

    public async Task<IdentityMergeResponse> MergeIdentitiesAsync(IdentityMergeRequest merge, CancellationToken cancellationToken = default)
    {
        Require(SupportServiceCallers.Platform);
        ArgumentNullException.ThrowIfNull(merge);
        using var response = await SendAsync(HttpMethod.Post, "identities/merge", Json(merge), cancellationToken);
        return await ReadAsync<IdentityMergeResponse>(response, cancellationToken);
    }

    public async Task<Guid> RequestErasureAsync(string sub, CancellationToken cancellationToken = default)
    {
        Require(SupportServiceCallers.Platform);
        ArgumentException.ThrowIfNullOrEmpty(sub);
        using var response = await SendAsync(HttpMethod.Post, "erasures", Json(new ErasureRequest(sub)), cancellationToken);
        return (await ReadAsync<ErasureCreated>(response, cancellationToken)).JobId;
    }

    public async Task<ErasureStatus?> GetErasureAsync(Guid jobId, CancellationToken cancellationToken = default)
    {
        Require(SupportServiceCallers.Platform);
        using var response = await SendAsync(HttpMethod.Get, $"erasures/{jobId:D}", null, cancellationToken);
        return await ReadOrNullOnNotFoundAsync<ErasureStatus>(response, cancellationToken);
    }

    public async Task<PlatformTicketStatus?> GetTicketStatusAsync(long number, CancellationToken cancellationToken = default)
    {
        Require(SupportServiceCallers.Platform);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(number);
        using var response = await SendAsync(HttpMethod.Get, $"tickets/{number.ToString(CultureInfo.InvariantCulture)}/status", null, cancellationToken);
        return await ReadOrNullOnNotFoundAsync<PlatformTicketStatus>(response, cancellationToken);
    }

    // ---- bot ----

    public async Task<IReadOnlyList<ClaimedDelivery>> ClaimDeliveriesAsync(ulong applicationId, int limit, CancellationToken cancellationToken = default)
    {
        Require(SupportServiceCallers.Bot);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);
        using var response = await SendAsync(HttpMethod.Post, "deliveries/claim", Json(new DeliveryClaimRequest(applicationId, limit)), cancellationToken);
        return (await ReadAsync<DeliveryClaimResponse>(response, cancellationToken)).Deliveries;
    }

    public async Task<SupportFileStream> OpenDeliveryFileAsync(Guid deliveryId, Guid attachmentId, CancellationToken cancellationToken = default)
    {
        Require(SupportServiceCallers.Bot);
        var response = await SendAsync(HttpMethod.Get, $"deliveries/{deliveryId:D}/files/{attachmentId:D}", null, cancellationToken, streamBody: true);
        try
        {
            await EnsureSuccessAsync(response, cancellationToken);
            var content = await response.Content.ReadAsStreamAsync(cancellationToken);
            var headers = response.Content.Headers;
            var name = headers.ContentDisposition?.FileNameStar ?? headers.ContentDisposition?.FileName?.Trim('"');
            return new SupportFileStream(content, headers.ContentType?.ToString() ?? "application/octet-stream", name, headers.ContentLength, response);
        }
        catch
        {
            response.Dispose();
            throw;
        }
    }

    public async Task MarkDeliveredAsync(Guid deliveryId, ulong discordMessageId, CancellationToken cancellationToken = default)
    {
        Require(SupportServiceCallers.Bot);
        using var response = await SendAsync(HttpMethod.Post, $"deliveries/{deliveryId:D}/delivered", Json(new DeliveryDeliveredRequest(discordMessageId)), cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    public async Task MarkFailedAsync(Guid deliveryId, string reason, bool retryable, CancellationToken cancellationToken = default)
    {
        Require(SupportServiceCallers.Bot);
        ArgumentException.ThrowIfNullOrEmpty(reason);
        using var response = await SendAsync(HttpMethod.Post, $"deliveries/{deliveryId:D}/failed", Json(new DeliveryFailedRequest(reason, retryable)), cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    public async Task DeferDeliveryAsync(Guid deliveryId, string reason, CancellationToken cancellationToken = default)
    {
        Require(SupportServiceCallers.Bot);
        if (!DeliveryReasons.IsDeferralCode(reason))
            throw new ArgumentException(
                $"A deferral reason is a code of 1 to {DeliveryReasons.MaxDeferralCodeLength} characters, a-z and '_'.", nameof(reason));
        using var response = await SendAsync(HttpMethod.Post, $"deliveries/{deliveryId:D}/deferred", Json(new DeliveryDeferredRequest(reason)), cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    public async Task<DiscordTicket> OpenDiscordTicketAsync(DiscordOpenTicketRequest request, CancellationToken cancellationToken = default)
    {
        Require(SupportServiceCallers.Bot);
        ArgumentNullException.ThrowIfNull(request);
        using var response = await SendAsync(HttpMethod.Post, "discord/tickets", Json(request), cancellationToken);
        return await ReadAsync<DiscordTicket>(response, cancellationToken);
    }

    public async Task<DiscordTicketPage> ListDiscordTicketsAsync(
        string? actorSub, DiscordActorFacts discord, string? status = null, string? cursor = null, CancellationToken cancellationToken = default)
    {
        Require(SupportServiceCallers.Bot);
        ArgumentNullException.ThrowIfNull(discord);
        var url = "discord/tickets" + Query([("actorSub", actorSub), .. FactsQuery(discord), ("status", status), ("cursor", cursor)]);
        using var response = await SendAsync(HttpMethod.Get, url, null, cancellationToken);
        return await ReadAsync<DiscordTicketPage>(response, cancellationToken);
    }

    public async Task<DiscordChannelInfo?> GetDiscordChannelAsync(ulong channelId, CancellationToken cancellationToken = default)
    {
        Require(SupportServiceCallers.Bot);
        using var response = await SendAsync(HttpMethod.Get, $"discord/channels/{Id(channelId)}", null, cancellationToken);
        return await ReadOrNullOnNotFoundAsync<DiscordChannelInfo>(response, cancellationToken);
    }

    public async Task<DiscordChannelInfo?> GetDiscordChannelAsync(ulong channelId, DiscordActorFacts discord, CancellationToken cancellationToken = default)
    {
        Require(SupportServiceCallers.Bot);
        ArgumentNullException.ThrowIfNull(discord);
        using var response = await SendAsync(HttpMethod.Get, $"discord/channels/{Id(channelId)}" + Query([.. FactsQuery(discord)]), null, cancellationToken);
        return await ReadOrNullOnNotFoundAsync<DiscordChannelInfo>(response, cancellationToken);
    }

    public async Task<DiscordTicket> ActOnDiscordTicketAsync(long number, DiscordTicketActionRequest action, CancellationToken cancellationToken = default)
    {
        Require(SupportServiceCallers.Bot);
        ArgumentNullException.ThrowIfNull(action);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(number);
        using var response = await SendAsync(HttpMethod.Post, $"discord/tickets/{number.ToString(CultureInfo.InvariantCulture)}/actions", Json(action), cancellationToken);
        return await ReadAsync<DiscordTicket>(response, cancellationToken);
    }

    public async Task<IReadOnlyList<DiscordCategory>> ListDiscordCategoriesAsync(CancellationToken cancellationToken = default)
    {
        Require(SupportServiceCallers.Bot);
        using var response = await SendAsync(HttpMethod.Get, "discord/categories", null, cancellationToken);
        return await ReadAsync<IReadOnlyList<DiscordCategory>>(response, cancellationToken);
    }

    public async Task<DiscordCategory> CreateDiscordCategoryAsync(DiscordCategoryCreateRequest request, CancellationToken cancellationToken = default)
    {
        Require(SupportServiceCallers.Bot);
        ArgumentNullException.ThrowIfNull(request);
        using var response = await SendAsync(HttpMethod.Post, "discord/categories", Json(request), cancellationToken);
        return await ReadAsync<DiscordCategory>(response, cancellationToken);
    }

    public async Task DeactivateDiscordCategoryAsync(Guid categoryId, DiscordActorRequest actor, CancellationToken cancellationToken = default)
    {
        Require(SupportServiceCallers.Bot);
        ArgumentNullException.ThrowIfNull(actor);
        using var response = await SendAsync(HttpMethod.Post, $"discord/categories/{categoryId:D}/deactivate", Json(actor), cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    public async Task<DiscordTicketSettings?> GetDiscordSettingsAsync(ulong guildId, string? actorSub, DiscordActorFacts discord, CancellationToken cancellationToken = default)
    {
        Require(SupportServiceCallers.Bot);
        ArgumentNullException.ThrowIfNull(discord);
        // The facts carry the server (guildId): one parameter, never two (a repeated one reads as "a,b" and is refused).
        if (discord.GuildId != guildId) throw new ArgumentException("The facts name another server than the settings asked for.", nameof(discord));
        var url = "discord/settings" + Query([("actorSub", actorSub), .. FactsQuery(discord)]);
        using var response = await SendAsync(HttpMethod.Get, url, null, cancellationToken);
        return await ReadOrNullOnNotFoundAsync<DiscordTicketSettings>(response, cancellationToken);
    }

    public async Task<DiscordTicketSettings> PutDiscordSettingsAsync(DiscordSettingsPutRequest request, CancellationToken cancellationToken = default)
    {
        Require(SupportServiceCallers.Bot);
        ArgumentNullException.ThrowIfNull(request);
        using var response = await SendAsync(HttpMethod.Put, "discord/settings", Json(request), cancellationToken);
        return await ReadAsync<DiscordTicketSettings>(response, cancellationToken);
    }

    public async Task<DiscordMessageCaptureResponse> CaptureDiscordMessageAsync(ulong channelId, DiscordMessageCaptureRequest capture, CancellationToken cancellationToken = default)
    {
        Require(SupportServiceCallers.Bot);
        ArgumentNullException.ThrowIfNull(capture);
        using var response = await SendAsync(HttpMethod.Post, $"discord/channels/{Id(channelId)}/messages", Json(capture), cancellationToken);
        return await ReadAsync<DiscordMessageCaptureResponse>(response, cancellationToken);
    }

    public async Task CaptureDiscordAttachmentAsync(
        ulong channelId, ulong discordMessageId, ulong discordAttachmentId, Stream content, string contentType, string fileName, CancellationToken cancellationToken = default)
    {
        Require(SupportServiceCallers.Bot);
        ArgumentNullException.ThrowIfNull(content);
        ArgumentException.ThrowIfNullOrEmpty(contentType);
        ArgumentException.ThrowIfNullOrEmpty(fileName);
        var body = Bytes(content, contentType);
        body.Headers.Add(FileNameHeader, Uri.EscapeDataString(fileName));
        body.Headers.Add(DiscordAttachmentIdHeader, Id(discordAttachmentId));
        using var response = await SendAsync(HttpMethod.Put, $"discord/channels/{Id(channelId)}/messages/{Id(discordMessageId)}/attachments", body, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    public async Task ReportChannelDestroyedAsync(ulong channelId, CancellationToken cancellationToken = default)
    {
        Require(SupportServiceCallers.Bot);
        using var response = await SendAsync(HttpMethod.Post, $"discord/channels/{Id(channelId)}/destroyed", null, cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    // ---- the standalone Ticket Bot ----

    public async Task<DiscordGuildResolution?> ResolveGuildAsync(ulong guildId, ulong applicationId, CancellationToken cancellationToken = default)
    {
        Require(SupportServiceCallers.Bot);
        using var response = await SendAsync(HttpMethod.Post, $"discord/guilds/{Id(guildId)}/resolve", Json(new DiscordGuildResolveRequest(applicationId)),
            cancellationToken, tenantLess: true);
        return await ReadOrNullOnNotFoundAsync<DiscordGuildResolution>(response, cancellationToken);
    }

    public async Task<DiscordGuildCommunityResponse> RegisterCommunityAsync(ulong guildId, DiscordGuildCommunityRequest request, CancellationToken cancellationToken = default)
    {
        Require(SupportServiceCallers.Bot);
        ArgumentNullException.ThrowIfNull(request);
        using var response = await SendAsync(HttpMethod.Post, $"discord/guilds/{Id(guildId)}/community", Json(request), cancellationToken, tenantLess: true);
        return await ReadAsync<DiscordGuildCommunityResponse>(response, cancellationToken);
    }

    public async Task<IReadOnlyList<DiscordCatchupChannel>> CatchupAsync(ulong applicationId, CancellationToken cancellationToken = default)
    {
        Require(SupportServiceCallers.Bot);
        using var response = await SendAsync(HttpMethod.Get, "discord/catchup" + Query(("applicationId", Id(applicationId))), null, cancellationToken);
        return await ReadAsync<IReadOnlyList<DiscordCatchupChannel>>(response, cancellationToken);
    }

    public async Task<DiscordMemberFactsResponse> ReportMemberFactsAsync(DiscordMemberFactsRequest request, CancellationToken cancellationToken = default)
    {
        Require(SupportServiceCallers.Bot);
        ArgumentNullException.ThrowIfNull(request);
        using var response = await SendAsync(HttpMethod.Post, "discord/members/facts", Json(request), cancellationToken);
        return await ReadAsync<DiscordMemberFactsResponse>(response, cancellationToken);
    }

    public async Task<DiscordFactHolders> GetFactHoldersAsync(CancellationToken cancellationToken = default)
    {
        Require(SupportServiceCallers.Bot);
        using var response = await SendAsync(HttpMethod.Get, "discord/members/facts", null, cancellationToken);
        return await ReadAsync<DiscordFactHolders>(response, cancellationToken);
    }

    public async Task ReportStatusAsync(DiscordStatusRequest request, CancellationToken cancellationToken = default)
    {
        Require(SupportServiceCallers.Bot);
        ArgumentNullException.ThrowIfNull(request);
        using var response = await SendAsync(HttpMethod.Post, "discord/status", Json(request), cancellationToken);
        await EnsureSuccessAsync(response, cancellationToken);
    }

    /// <summary><c>GET discord/tickets/{n}/transcript</c>: the TXT transcript (the public thread only); null when there is no such ticket.</summary>
    public async Task<string?> GetTranscriptAsync(long number, CancellationToken cancellationToken = default)
    {
        Require(SupportServiceCallers.Bot);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(number);
        using var response = await SendAsync(HttpMethod.Get, $"discord/tickets/{number.ToString(CultureInfo.InvariantCulture)}/transcript", null, cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            var problem = await ReadProblemAsync(response, cancellationToken);
            if (problem.Code == SupportErrorCodes.NotFound) return null;
            throw ToException((int)response.StatusCode, problem);
        }
        await EnsureSuccessAsync(response, cancellationToken);
        return await response.Content.ReadAsStringAsync(cancellationToken);
    }

    // ---- importer ----

    public async Task<IngestBatchResponse> IngestBatchAsync(IngestBatchRequest batch, CancellationToken cancellationToken = default)
    {
        Require(SupportServiceCallers.Importer);
        ArgumentNullException.ThrowIfNull(batch);
        using var response = await SendAsync(HttpMethod.Post, "ingest/batches", Json(batch), cancellationToken);
        return await ReadAsync<IngestBatchResponse>(response, cancellationToken);
    }

    public async Task<IngestAttachmentResponse> IngestAttachmentAsync(LegacyAttachmentUpload attachment, Stream content, CancellationToken cancellationToken = default)
    {
        Require(SupportServiceCallers.Importer);
        ArgumentNullException.ThrowIfNull(attachment);
        ArgumentNullException.ThrowIfNull(content);
        var body = Bytes(content, attachment.ContentType);
        body.Headers.Add(Sha256Header, attachment.Sha256);
        body.Headers.Add(FileNameHeader, Uri.EscapeDataString(attachment.FileName));
        body.Headers.Add(LegacyMessageIdHeader, attachment.MessageLegacyId.ToString(CultureInfo.InvariantCulture));
        if (attachment.UploaderSub is { } uploader) body.Headers.Add(UploaderSubHeader, uploader);
        var url = $"ingest/attachments/{attachment.LegacyAttachmentId.ToString(CultureInfo.InvariantCulture)}";
        using var response = await SendAsync(HttpMethod.Put, url, body, cancellationToken);
        return await ReadAsync<IngestAttachmentResponse>(response, cancellationToken);
    }

    public async Task<IngestCheckpoint> GetCheckpointAsync(CancellationToken cancellationToken = default)
    {
        Require(SupportServiceCallers.Importer);
        using var response = await SendAsync(HttpMethod.Get, "ingest/checkpoint", null, cancellationToken);
        return await ReadAsync<IngestCheckpoint>(response, cancellationToken);
    }

    public async Task<ActivationResponse> ActivateAsync(ActivationRequest attestation, CancellationToken cancellationToken = default)
    {
        Require(SupportServiceCallers.Importer);
        ArgumentNullException.ThrowIfNull(attestation);
        using var response = await SendAsync(HttpMethod.Post, "activate", Json(attestation), cancellationToken);
        return await ReadAsync<ActivationResponse>(response, cancellationToken);
    }

    // ---- the byte routes' headers ----

    /// <summary>The file name of a bytes upload, percent-encoded (a header carries ASCII only).</summary>
    public const string FileNameHeader = "X-File-Name";

    /// <summary>The captured file's Discord attachment id: Support records each one once (<c>fn_support_add_discord_attachment</c>).</summary>
    public const string DiscordAttachmentIdHeader = "X-Discord-Attachment-Id";

    /// <summary>The migrator's SHA-256 (lowercase hex) of the bytes it sends; Support answers 200 only once the sealed copy matches.</summary>
    public const string Sha256Header = "X-Sha256";

    public const string LegacyMessageIdHeader = "X-Legacy-Message-Id";
    public const string UploaderSubHeader = "X-Uploader-Sub";

    // ---- plumbing ----

    private void Require(string callerId)
    {
        if (!string.Equals(_options.CallerId, callerId, StringComparison.Ordinal))
            throw new InvalidOperationException(
                $"This Support client is configured as '{_options.CallerId}'; the route belongs to '{callerId}', whose secret it doesn't hold.");
    }

    private static IEnumerable<(string Name, string? Value)> FactsQuery(DiscordActorFacts discord) =>
    [
        ("guildId", Id(discord.GuildId)),
        ("administrator", discord.IsAdministrator ? "true" : "false"),
        ("roles", discord.RoleIds.Count == 0 ? null : string.Join(',', discord.RoleIds.Select(Id))),
        ("userId", discord.UserId is { } user ? Id(user) : null),
        ("name", discord.DisplayName),
    ];

    private static string Id(ulong snowflake) => snowflake.ToString(CultureInfo.InvariantCulture);

    private static string Query(params IEnumerable<(string Name, string? Value)> parameters)
    {
        var query = new StringBuilder();
        foreach (var (name, value) in parameters)
        {
            if (value is null) continue;
            query.Append(query.Length == 0 ? '?' : '&').Append(name).Append('=').Append(Uri.EscapeDataString(value));
        }
        return query.ToString();
    }

    private static JsonContent Json<T>(T value) => JsonContent.Create(value, options: SupportJson.Options);

    private static StreamContent Bytes(Stream content, string contentType)
    {
        var body = new StreamContent(content);
        body.Headers.ContentType = MediaTypeHeaderValue.Parse(contentType);
        return body;
    }

    /// <summary>
    /// Sends one request. A transport failure or the <see cref="HttpClient"/>'s timeout is
    /// <see cref="SupportServiceUnavailableException"/>; the caller's own cancellation stays a cancellation.
    /// </summary>
    private async Task<HttpResponseMessage> SendAsync(
        HttpMethod method, string relative, HttpContent? content, CancellationToken cancellationToken, bool streamBody = false, bool tenantLess = false)
    {
        var path = tenantLess
            ? relative
            : (_tenant ?? throw new InvalidOperationException("This bot client names no community yet: call WithTenant first.")) + relative;
        using var request = new HttpRequestMessage(method, path) { Content = content };
        request.Headers.Add(SupportServiceCallers.CallerHeader, _options.CallerId);
        request.Headers.Add(SupportServiceCallers.SecretHeader, _options.Secret);
        try
        {
            return await _http.SendAsync(
                request, streamBody ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead, cancellationToken);
        }
        catch (HttpRequestException ex)
        {
            throw new SupportServiceUnavailableException(0, "unreachable", $"Support can't be reached ({method} {Redact(relative)}).", ex);
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            throw new SupportServiceUnavailableException(0, "timeout", $"Support didn't answer in time ({method} {Redact(relative)}).", ex);
        }
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        await EnsureSuccessAsync(response, cancellationToken);
        try
        {
            return await response.Content.ReadFromJsonAsync<T>(SupportJson.Options, cancellationToken)
                ?? throw new SupportServiceException((int)response.StatusCode, "invalid_response", $"Support answered an empty {typeof(T).Name}.");
        }
        catch (JsonException ex)
        {
            throw new SupportServiceException((int)response.StatusCode, "invalid_response", $"Support's {typeof(T).Name} didn't parse.", null, ex);
        }
    }

    /// <summary>A lookup's answer, or null for Support's own <c>not_found</c> (a proxy's 404 is still an error).</summary>
    private static async Task<T?> ReadOrNullOnNotFoundAsync<T>(HttpResponseMessage response, CancellationToken cancellationToken) where T : class
    {
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            var problem = await ReadProblemAsync(response, cancellationToken);
            if (problem.Code == SupportErrorCodes.NotFound) return null;
            throw ToException((int)response.StatusCode, problem);
        }
        return await ReadAsync<T>(response, cancellationToken);
    }

    private static async Task EnsureSuccessAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        if (response.IsSuccessStatusCode) return;
        throw ToException((int)response.StatusCode, await ReadProblemAsync(response, cancellationToken));
    }

    private static SupportServiceException ToException(int status, SupportErrorBody body)
    {
        var message = body.Message ?? $"Support refused the request ({status.ToString(CultureInfo.InvariantCulture)} {body.Code}).";
        return status == 503
            ? new SupportServiceUnavailableException(status, body.Code, message)
            : new SupportServiceException(status, body.Code, message, body.CurrentStatus);
    }

    /// <summary>The refusal's body; one that isn't Support's error shape (a proxy's page) keeps the status and says so.</summary>
    private static async Task<SupportErrorBody> ReadProblemAsync(HttpResponseMessage response, CancellationToken cancellationToken)
    {
        var status = (int)response.StatusCode;
        try
        {
            var body = await response.Content.ReadFromJsonAsync<SupportErrorBody>(SupportJson.Options, cancellationToken);
            if (body is not null && !string.IsNullOrEmpty(body.Code)) return body;
        }
        catch (JsonException)
        {
            // Not Support's error shape: answered by something in between.
        }
        catch (NotSupportedException)
        {
            // Not JSON at all.
        }
        return new SupportErrorBody
        {
            Code = $"http_{status.ToString(CultureInfo.InvariantCulture)}",
            Message = $"Support answered {status.ToString(CultureInfo.InvariantCulture)} without an error body.",
        };
    }

    /// <summary>The route without its query and without a person's subject: both name people.</summary>
    private static string Redact(string url)
    {
        var query = url.IndexOf('?', StringComparison.Ordinal);
        var path = query < 0 ? url : url[..query];
        return path.StartsWith("people/", StringComparison.Ordinal) ? "people/…" + path[(path.IndexOf('/', 7) is var slash and >= 0 ? slash : path.Length)..] : path;
    }
}
