using System.Security.Cryptography;
using System.Text;
using AgentSupport.Core.Standalone;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;

namespace AgentSupport.Api.Standalone;

/// <summary>The standalone instance's own settings: its public address and its setup token.</summary>
public sealed class StandaloneSettings
{
    public const string PublicUrlKey = "Support:PublicUrl";
    public const string SetupTokenKey = "Support:SetupToken";
    public const int SetupTokenMinLength = 32;

    /// <summary>
    /// The header every cookie-authenticated write must carry. A cross-site form can't set it, and a cross-site fetch with
    /// it needs a CORS preflight this server never grants.
    /// </summary>
    public const string CsrfHeader = "X-Support-Request";

    private readonly IConfiguration _configuration;

    public StandaloneSettings(IConfiguration configuration)
    {
        _configuration = configuration;
        PublicUri = Uri.TryCreate(configuration[PublicUrlKey]?.Trim(), UriKind.Absolute, out var uri) ? uri : null;
    }

    public Uri? PublicUri { get; }

    /// <summary>Secure cookies, unless the configured public address is plain http (a local run).</summary>
    public bool SecureCookies => PublicUri is not { Scheme: "http" };

    /// <summary>The configured setup token, read on every use (a new one reopens setup), or null when unset or too short.</summary>
    public string? SetupToken => _configuration[SetupTokenKey] is { Length: >= SetupTokenMinLength } token ? token : null;

    public static byte[] Hash(string value) => SHA256.HashData(Encoding.UTF8.GetBytes(value));

    public static bool SameSecret(string given, string expected) =>
        CryptographicOperations.FixedTimeEquals(Hash(given), Hash(expected));
}

/// <summary>A signed-in browser: its id (the hex SHA-256 of the cookie), whose it is, and the login that began it.</summary>
public sealed record SupportSession(string Id, Guid AccountId, string Provider, string ProviderAccountId, DateTimeOffset ExpiresAt);

/// <summary>
/// Signed-in browsers: a random cookie value of which only the SHA-256 is stored, good for 30 days and pushed out at most
/// once a day while it's used. The cookie is HttpOnly, SameSite=Lax, host-only (<c>__Host-</c> on https), and Secure
/// unless the instance's public address is plain http. Shaped after agent-blog's sessions (docs/REUSE.md).
/// </summary>
public sealed class SupportSessions(SupportAccountStore accounts, StandaloneSettings settings, TimeProvider clock)
{
    public static readonly TimeSpan Lifetime = TimeSpan.FromDays(30);
    private static readonly TimeSpan RenewAfter = TimeSpan.FromDays(1);
    private static readonly object ItemKey = new();

    public string CookieName => settings.SecureCookies ? "__Host-support_session" : "support_session";

    /// <summary>Whether the request carries this instance's session cookie at all (it may still be dead).</summary>
    public bool HasCookie(HttpContext http) => http.Request.Cookies.ContainsKey(CookieName);

    public async Task<SupportSession> StartAsync(HttpContext http, Guid accountId, string provider, string providerAccountId, CancellationToken ct)
    {
        var value = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var hash = StandaloneSettings.Hash(value);
        var expires = clock.GetUtcNow() + Lifetime;
        await accounts.StartSessionAsync(hash, accountId, provider, providerAccountId, expires, ct);
        http.Response.Cookies.Append(CookieName, value, Options(Lifetime));
        var session = new SupportSession(Convert.ToHexStringLower(hash), accountId, provider, providerAccountId, expires);
        http.Items[ItemKey] = session;
        return session;
    }

    /// <summary>The session this request's authentication already settled, or null.</summary>
    public static SupportSession? Settled(HttpContext http) => http.Items.TryGetValue(ItemKey, out var value) ? value as SupportSession : null;

    /// <summary>The live session behind this request's cookie (renewed when a day has passed), or null.</summary>
    public async Task<SupportSession?> AuthenticateAsync(HttpContext http, CancellationToken ct)
    {
        if (http.Items.TryGetValue(ItemKey, out var cached)) return cached as SupportSession;
        SupportSession? session = null;
        if (http.Request.Cookies[CookieName] is { Length: > 0 and <= 100 } value)
        {
            var hash = StandaloneSettings.Hash(value);
            if (await accounts.SessionAsync(hash, ct) is { } row)
            {
                var expires = row.ExpiresAt;
                var now = clock.GetUtcNow();
                if (expires - now < Lifetime - RenewAfter && !http.Response.HasStarted)
                {
                    expires = now + Lifetime;
                    await accounts.RenewSessionAsync(hash, expires, ct);
                    http.Response.Cookies.Append(CookieName, value, Options(Lifetime));
                }
                session = new SupportSession(Convert.ToHexStringLower(hash), row.AccountId, row.Provider, row.ProviderAccountId, expires);
            }
        }
        http.Items[ItemKey] = session;
        return session;
    }

    /// <summary>Whether the session with this id is still live and the account's (a bind begun by it is good only while it is).</summary>
    public async Task<bool> IsLiveAsync(string id, Guid accountId, CancellationToken ct)
    {
        byte[] hash;
        try { hash = Convert.FromHexString(id); }
        catch (FormatException) { return false; }
        return hash.Length == 32 && await accounts.SessionAsync(hash, ct) is { } row && row.AccountId == accountId;
    }

    public async Task EndAsync(HttpContext http, CancellationToken ct)
    {
        if (http.Request.Cookies[CookieName] is { Length: > 0 } value)
            await accounts.EndSessionAsync(StandaloneSettings.Hash(value), ct);
        http.Response.Cookies.Delete(CookieName, Options(null));
        http.Items[ItemKey] = null;
    }

    public async Task<int> EndAllAsync(HttpContext http, Guid accountId, CancellationToken ct)
    {
        var ended = await accounts.EndAccountSessionsAsync(accountId, ct);
        http.Response.Cookies.Delete(CookieName, Options(null));
        http.Items[ItemKey] = null;
        return ended;
    }

    private CookieOptions Options(TimeSpan? maxAge) => new()
    {
        HttpOnly = true,
        Secure = settings.SecureCookies,
        SameSite = SameSiteMode.Lax,
        Path = "/",
        MaxAge = maxAge,
        IsEssential = true,
    };
}
