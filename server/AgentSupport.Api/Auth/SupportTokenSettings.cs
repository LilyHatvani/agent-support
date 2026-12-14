using AgentSupport.Client;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace AgentSupport.Api.Auth;

/// <summary>
/// The trusted issuer: who may sign the sign-in tokens this service accepts, and the JWKS that holds its public keys.
/// Configuration only (<see cref="SupportIdentity.IssuerVariable"/> and <see cref="JwksUrlVariable"/>), never a built-in
/// default: an instance whose operator configured no issuer accepts no token from anyone.
/// </summary>
/// <remarks>
/// The issuer is written onto the integrated tenant at startup (readiness), and a token is valid only when its
/// <c>iss</c> is exactly this value. The JWKS URL must be https, except on the loopback interface (a local run), in
/// every environment: an environment name is a variable anyone with the dashboard can set, so it loosens nothing here.
/// </remarks>
public sealed record SupportTokenSettings(string? Issuer, Uri? JwksUri)
{
    public const string JwksUrlVariable = "SUPPORT_TOKEN_JWKS_URL";

    /// <summary>Whether a trusted issuer is configured. False: every token is refused.</summary>
    public bool IsConfigured => Issuer is not null && JwksUri is not null;

    /// <exception cref="InvalidOperationException">
    /// One of the two set without the other, an issuer that isn't an absolute URL, a JWKS URL that isn't an absolute
    /// http(s) URL, or an http one that isn't on the loopback interface.
    /// </exception>
    public static SupportTokenSettings From(IConfiguration configuration, IHostEnvironment environment)
    {
        var issuer = SupportIdentity.ResolveIssuer(name => configuration[name]);
        var jwks = configuration[JwksUrlVariable]?.Trim() is { Length: > 0 } configured ? configured : null;
        if (issuer is null && jwks is null) return new SupportTokenSettings(null, null);
        if (issuer is null || jwks is null)
            throw new InvalidOperationException(
                $"A trusted issuer needs both {SupportIdentity.IssuerVariable} and {JwksUrlVariable}; only one is set.");
        if (!Uri.TryCreate(issuer, UriKind.Absolute, out _))
            throw new InvalidOperationException($"{SupportIdentity.IssuerVariable} must be an absolute URL.");

        if (!Uri.TryCreate(jwks, UriKind.Absolute, out var jwksUri) || (jwksUri.Scheme != Uri.UriSchemeHttps && jwksUri.Scheme != Uri.UriSchemeHttp))
            throw new InvalidOperationException($"{JwksUrlVariable} must be an absolute http(s) URL.");
        _ = environment;
        if (jwksUri.Scheme != Uri.UriSchemeHttps && !jwksUri.IsLoopback)
            throw new InvalidOperationException($"{JwksUrlVariable} must be https (http only on the loopback interface).");

        return new SupportTokenSettings(issuer, jwksUri);
    }
}
