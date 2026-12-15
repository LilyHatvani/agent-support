using System.Collections.Frozen;
using System.Text.Json;
using AgentSupport.Core.Logging;
using Microsoft.IdentityModel.Tokens;
using ILogger = AgentSupport.Core.Logging.ILogger;
using ILoggerFactory = AgentSupport.Core.Logging.ILoggerFactory;

namespace AgentSupport.Api.Auth;

/// <summary>
/// The platform's support-token public keys, cached (the community copy, which this family cannot reference): a fetched set is used for
/// <see cref="FreshFor"/>; a <c>kid</c> the set doesn't hold triggers a fetch, so a key rotated in is picked up on
/// its first token. Every fetch, for any reason, is at least <see cref="MinFetchSpacing"/> after the previous attempt,
/// so a flood of tokens naming an unknown <c>kid</c> costs the platform one request per 30 seconds, not one per token.
/// A request whose <c>kid</c> isn't in a usable set waits for a fetch already running and reads what it brought (a cold
/// start or a rotation refuses nobody whose key the fetch brings); a request whose key is in a stale-but-usable set
/// never waits for someone else's fetch.
/// </summary>
/// <remarks>
/// Only P-256 signing keys for ES256 are kept: a JWKS entry of any other type, curve or algorithm is ignored, so a
/// symmetric or RSA key in the set can never verify a support token. When a fetch fails the last good set stays in
/// use until it is <see cref="UsableFor"/> old (tokens live five minutes; past that, an unreachable issuer means no
/// key and every token is refused).
/// </remarks>
public sealed class SupportJwks
{
    /// <summary>The named <see cref="HttpClient"/> the keys are fetched with.</summary>
    public const string HttpClientName = "support-token-jwks";

    public static readonly TimeSpan FreshFor = TimeSpan.FromMinutes(5);
    public static readonly TimeSpan MinFetchSpacing = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan UsableFor = TimeSpan.FromMinutes(10);

    /// <summary>The largest key set read (a real one is well under 1 KB); a bigger response is a failed fetch.</summary>
    public const int MaxDocumentBytes = 64 * 1024;

    /// <summary>
    /// Who is asking, on every key fetch. The edge worker refuses a request with no User-Agent (and a list of scraper
    /// tokens), and the deployed JWKS is reached through it: without this, every fetch would be a 403 and every token refused.
    /// </summary>
    public const string UserAgent = "AgentSupport/1.0 (support token keys)";

    private readonly IHttpClientFactory _httpClients;
    private readonly Uri? _jwksUri;
    private readonly TimeProvider _clock;
    private readonly ILogger _logger;
    private readonly SemaphoreSlim _fetchGate = new(1, 1);

    private KeySet? _keys;
    // Monotonic (TimeProvider timestamps), so a wall-clock step can neither stall fetches nor stretch a set's life.
    private long? _lastAttempt; // only touched under _fetchGate

    public SupportJwks(IHttpClientFactory httpClients, SupportTokenSettings settings, TimeProvider clock, ILoggerFactory loggerFactory)
    {
        _httpClients = httpClients;
        _jwksUri = settings.JwksUri;
        _clock = clock;
        _logger = loggerFactory.Create<SupportJwks>();
    }

    /// <summary>The ES256 key with this <c>kid</c>, fetching the set when it is due; null when there is none.</summary>
    public async ValueTask<SecurityKey?> FindAsync(string kid, CancellationToken cancellationToken)
    {
        if (_jwksUri is null) return null; // no trusted issuer configured: no key, so no token
        var keys = Volatile.Read(ref _keys);
        if (keys is not null && keys.ByKid.TryGetValue(kid, out var known))
        {
            var age = _clock.GetElapsedTime(keys.FetchedAt);
            if (age < FreshFor) return known;

            // Stale but still usable, and this kid is in it. Refresh — but only if no fetch is running: a request whose
            // key we already hold never queues behind the platform (a slow or hung JWKS would stall every request).
            if (age < UsableFor)
            {
                if (!_fetchGate.Wait(0)) return known;
                try
                {
                    await RefreshIfAllowedAsync();
                }
                finally
                {
                    _fetchGate.Release();
                }
                return Lookup(kid);
            }
        }

        // Never fetched, past usable, or this kid is unknown: wait for a running fetch (a cold start or a rotation must not
        // refuse the tokens that arrive while the fetch that brings their key is in flight), then fetch if one is due.
        await _fetchGate.WaitAsync(cancellationToken);
        try
        {
            keys = Volatile.Read(ref _keys);
            if (keys is not null && _clock.GetElapsedTime(keys.FetchedAt) < FreshFor && keys.ByKid.TryGetValue(kid, out var justFetched))
                return justFetched; // the request ahead of this one fetched it

            await RefreshIfAllowedAsync();
        }
        finally
        {
            _fetchGate.Release();
        }

        return Lookup(kid);
    }

    /// <summary>The key from the current set while it is usable.</summary>
    private SecurityKey? Lookup(string kid)
    {
        var keys = Volatile.Read(ref _keys);
        return keys is not null && _clock.GetElapsedTime(keys.FetchedAt) < UsableFor && keys.ByKid.TryGetValue(kid, out var key)
            ? key
            : null;
    }

    /// <summary>Fetches the set unless an attempt was made in the last 30 seconds. Call holding <see cref="_fetchGate"/>.</summary>
    private async Task RefreshIfAllowedAsync()
    {
        if (!FetchAllowed()) return;
        _lastAttempt = _clock.GetTimestamp();
        // Not the caller's token: a client that hangs up mid-fetch must not cancel the fetch the next 30 seconds rely on.
        var fetched = await FetchAsync();
        if (fetched is not null) Volatile.Write(ref _keys, fetched);
    }

    private bool FetchAllowed() => _lastAttempt is not { } last || _clock.GetElapsedTime(last) >= MinFetchSpacing;

    private async Task<KeySet?> FetchAsync()
    {
        try
        {
            using var client = _httpClients.CreateClient(HttpClientName);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var response = await client.GetAsync(_jwksUri, timeout.Token);
            if (!response.IsSuccessStatusCode)
            {
                _logger.Log(LogLevel.Warning, $"Support token JWKS fetch from {_jwksUri} answered {(int)response.StatusCode}; keeping the previous keys.");
                return null;
            }

            var json = await response.Content.ReadAsStringAsync(timeout.Token);
            // A JWKS has a "keys" array of JWK objects (RFC 7517 §5). Anything else (an error page, {}, {"keys":[1]}) is a
            // failed fetch that keeps the last good set; the library would skip a non-object entry, so such a set would read
            // as empty. A real set replaces the keys even when it holds none this cache keeps ({"keys":[]}, the platform without
            // a key, or JWKs it ignores: another type, or no kty, which RFC 7517 §5 says to ignore).
            using (var document = JsonDocument.Parse(json))
            {
                if (document.RootElement.ValueKind != JsonValueKind.Object
                    || !document.RootElement.TryGetProperty("keys", out var keysMember)
                    || keysMember.ValueKind != JsonValueKind.Array
                    || keysMember.EnumerateArray().Any(entry => entry.ValueKind != JsonValueKind.Object))
                {
                    _logger.Log(LogLevel.Warning, $"Support token JWKS at {_jwksUri} isn't a key set (no \"keys\" array of objects); keeping the previous keys.");
                    return null;
                }
            }

            var set = new JsonWebKeySet(json);
            var keys = set.Keys
                .Where(IsEs256SigningKey)
                .GroupBy(key => key.Kid, StringComparer.Ordinal)
                .ToFrozenDictionary(group => group.Key, group => (SecurityKey)group.First(), StringComparer.Ordinal);
            if (keys.Count == 0)
                _logger.Log(LogLevel.Warning, $"Support token JWKS at {_jwksUri} holds no ES256 key; every support token is refused until it does.");
            return new KeySet(keys, _clock.GetTimestamp());
        }
        // InvalidOperationException: a body that can't be read as text (an unknown charset). IOException: a body cut short.
        // HttpRequestException also covers a body past MaxDocumentBytes (the client's buffer limit).
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or ArgumentException or JsonException
                                       or InvalidOperationException or IOException)
        {
            _logger.Log(LogLevel.Warning, ex, $"Support token JWKS fetch from {_jwksUri} failed; keeping the previous keys.");
            return null;
        }
    }

    // A key published with its private part ("d") is compromised by being published: anyone could mint with it, so it
    // verifies nothing (fail closed).
    private static bool IsEs256SigningKey(JsonWebKey key) =>
        string.IsNullOrEmpty(key.D)
        && key.Kty == JsonWebAlgorithmsKeyTypes.EllipticCurve
        && key.Crv == JsonWebKeyECTypes.P256
        && !string.IsNullOrEmpty(key.Kid)
        && !string.IsNullOrEmpty(key.X)
        && !string.IsNullOrEmpty(key.Y)
        && (string.IsNullOrEmpty(key.Use) || key.Use == JsonWebKeyUseNames.Sig)
        && (string.IsNullOrEmpty(key.Alg) || key.Alg == SecurityAlgorithms.EcdsaSha256);

    /// <param name="FetchedAt">A <see cref="TimeProvider.GetTimestamp"/> value.</param>
    private sealed record KeySet(FrozenDictionary<string, SecurityKey> ByKid, long FetchedAt);
}
