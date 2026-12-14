using System.Net.Http.Json;
using System.Text.Json;
using AgentSupport.Client;
using AgentSupport.Client.Wire;
using AgentSupport.Core.Authorization;
using Microsoft.Extensions.Configuration;

namespace AgentSupport.Api.Adapter;

/// <summary>The adapter didn't give a usable answer: unreachable, timed out, refused us, or not its contract.</summary>
public sealed class TenantAdapterUnavailableException(string message, int? status = null, Exception? inner = null) : Exception(message, inner)
{
    /// <summary>The HTTP status the adapter answered, when it answered one.</summary>
    public int? Status { get; } = status;

    /// <summary>Whether trying again later may succeed (a 4xx other than 408 / 429 won't).</summary>
    public bool Retryable => Status is null or 408 or 429 or >= 500;
}

/// <summary>The adapter, as the service calls it. Every call is the adapter's live answer; none is cached here.</summary>
public interface ITenantAdapter
{
    /// <summary>Whether <c>SUPPORT_ADAPTER_URL</c> and <c>SUPPORT_ADAPTER_SECRET</c> are set: unset, the platform side is dark (nothing is posted).</summary>
    bool IsConfigured { get; }

    Task<CapabilitiesResponse> CapabilitiesAsync(string sub, CancellationToken cancellationToken);
    Task<EntityRefsResolveResponse> ResolveRefsAsync(string actorSub, IReadOnlyList<string> refs, CancellationToken cancellationToken);
    Task<IdentitiesProfileResponse> ProfilesAsync(IReadOnlyList<string> subs, CancellationToken cancellationToken);
    Task<StaffMembersResponse> StaffMembersAsync(CancellationToken cancellationToken);
    Task StaffEventAsync(StaffEventRequest request, CancellationToken cancellationToken);
    Task UserEventAsync(UserEventRequest request, CancellationToken cancellationToken);
    Task NotificationAsync(NotificationRequest request, string? idempotencyKey, CancellationToken cancellationToken);
}

/// <summary>
/// The adapter over HTTP: base URL <c>SUPPORT_ADAPTER_URL</c> (the platform's private endpoint), credential
/// <c>SUPPORT_ADAPTER_SECRET</c> in its own header (never the shared the platform secret, which this host never holds), 5 s, no
/// redirects, no proxy (the named client's handler, SupportApiComposition). Unconfigured, every call is unavailable:
/// staff routes answer 503 <c>capability_check_unavailable</c> and requester routes are unaffected.
/// </summary>
public sealed class TenantAdapterClient : ITenantAdapter, ICapabilitySource
{
    public const string HttpClientName = "tenant-adapter";
    public const string UrlVariable = "SUPPORT_ADAPTER_URL";

    private readonly IHttpClientFactory _clients;
    private readonly Uri? _base;
    private readonly string? _secret;

    public TenantAdapterClient(IHttpClientFactory clients, IConfiguration configuration)
    {
        _clients = clients;
        if (configuration[UrlVariable] is { Length: > 0 } url
            && Uri.TryCreate(url.Trim().TrimEnd('/') + HelpdeskServicePaths.AdapterPrefix, UriKind.Absolute, out var parsed)
            && (parsed.Scheme == Uri.UriSchemeHttp || parsed.Scheme == Uri.UriSchemeHttps))
            _base = parsed;
        _secret = configuration[SupportAdapter.SecretVariable] is { Length: >= 32 } secret ? secret : null;
    }

    public bool IsConfigured => _base is not null && _secret is not null;

    async Task<CapabilitySnapshot> ICapabilitySource.GetAsync(string subject, CancellationToken cancellationToken)
    {
        CapabilitiesResponse answer;
        try
        {
            answer = await CapabilitiesAsync(subject, cancellationToken);
        }
        catch (TenantAdapterUnavailableException ex)
        {
            throw new CapabilitySourceUnavailableException(ex.Message, ex);
        }
        var standing = answer.Standing switch
        {
            SupportAdapterVocabulary.StandingOk => AccountStanding.Ok,
            SupportAdapterVocabulary.StandingBanned => AccountStanding.Banned,
            SupportAdapterVocabulary.StandingDeleted => AccountStanding.Deleted,
            _ => AccountStanding.Unknown,
        };
        return new CapabilitySnapshot(standing, answer.Capabilities.ToHashSet(StringComparer.Ordinal), answer.DisplayName, answer.AvatarUrl);
    }

    public Task<CapabilitiesResponse> CapabilitiesAsync(string sub, CancellationToken cancellationToken) =>
        PostAsync<CapabilitiesRequest, CapabilitiesResponse>("capabilities", new CapabilitiesRequest(sub), null, cancellationToken);

    public Task<EntityRefsResolveResponse> ResolveRefsAsync(string actorSub, IReadOnlyList<string> refs, CancellationToken cancellationToken) =>
        PostAsync<EntityRefsResolveRequest, EntityRefsResolveResponse>("entity-refs/resolve", new EntityRefsResolveRequest(actorSub, refs), null, cancellationToken);

    public Task<IdentitiesProfileResponse> ProfilesAsync(IReadOnlyList<string> subs, CancellationToken cancellationToken) =>
        PostAsync<IdentitiesProfileRequest, IdentitiesProfileResponse>("identities/profile", new IdentitiesProfileRequest(subs), null, cancellationToken);

    public Task<StaffMembersResponse> StaffMembersAsync(CancellationToken cancellationToken) =>
        PostAsync<EmptyRequest, StaffMembersResponse>("staff-members", new EmptyRequest(), null, cancellationToken);

    public Task StaffEventAsync(StaffEventRequest request, CancellationToken cancellationToken) =>
        SendAsync("staff-events", request, null, cancellationToken);

    public Task UserEventAsync(UserEventRequest request, CancellationToken cancellationToken) =>
        SendAsync("user-events", request, null, cancellationToken);

    public Task NotificationAsync(NotificationRequest request, string? idempotencyKey, CancellationToken cancellationToken) =>
        SendAsync("notifications", request, idempotencyKey, cancellationToken);

    private sealed record EmptyRequest;

    private async Task<TResponse> PostAsync<TRequest, TResponse>(string route, TRequest body, string? idempotencyKey, CancellationToken cancellationToken)
    {
        using var response = await PostRawAsync(route, body, idempotencyKey, cancellationToken);
        try
        {
            return await response.Content.ReadFromJsonAsync<TResponse>(SupportJson.Options, cancellationToken)
                   ?? throw new TenantAdapterUnavailableException($"The adapter answered an empty {typeof(TResponse).Name} on {route}.", (int)response.StatusCode);
        }
        catch (Exception ex) when (ex is JsonException or NotSupportedException)
        {
            throw new TenantAdapterUnavailableException($"The adapter's {route} answer isn't its contract.", (int)response.StatusCode, ex);
        }
    }

    private async Task SendAsync<TRequest>(string route, TRequest body, string? idempotencyKey, CancellationToken cancellationToken)
    {
        using var _ = await PostRawAsync(route, body, idempotencyKey, cancellationToken);
    }

    private async Task<HttpResponseMessage> PostRawAsync<TRequest>(string route, TRequest body, string? idempotencyKey, CancellationToken cancellationToken)
    {
        if (_base is null || _secret is null)
            throw new TenantAdapterUnavailableException($"The adapter isn't configured ({UrlVariable}, {SupportAdapter.SecretVariable}).");

        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(_base, route))
        {
            Content = JsonContent.Create(body, options: SupportJson.Options),
        };
        request.Headers.Add(SupportAdapter.SecretHeader, _secret);
        if (idempotencyKey is not null) request.Headers.Add(SupportAdapter.IdempotencyKeyHeader, idempotencyKey);

        HttpResponseMessage response;
        try
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            deadline.CancelAfter(SupportAdapter.Timeout);
            response = await _clients.CreateClient(HttpClientName).SendAsync(request, deadline.Token);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !cancellationToken.IsCancellationRequested)
        {
            throw new TenantAdapterUnavailableException($"The adapter didn't answer {route}.", null, ex);
        }

        if (!response.IsSuccessStatusCode)
        {
            var status = (int)response.StatusCode;
            response.Dispose();
            throw new TenantAdapterUnavailableException($"The adapter answered {status} on {route}.", status);
        }
        return response;
    }
}
