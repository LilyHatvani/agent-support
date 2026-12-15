using System.Security.Cryptography;
using System.Text.Json.Nodes;
using AgentSupport.Api.Auth;
using AgentSupport.Api.Hosting;
using AgentSupport.Client;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Tokens;

namespace AgentSupport.Api.Tests.Contracts;

/// <summary>The token-key cache matrix (Contracts/TokenKeyCacheMatrix.cs), run against SupportJwks and its validator.</summary>
public sealed class SupportJwksMatrixTests() : TokenKeyCacheMatrix(new SupportKeyCacheHost());

public sealed class SupportKeyCacheHost : TokenKeyCacheHost
{
    private const string Issuer = "https://account.matrix.test";

    public override TokenKeyCacheRules Documented { get; } = new(
        HttpClientName: "support-token-jwks",
        UserAgent: "AgentSupport/1.0 (support token keys)",
        // The issuer serves its JWKS "public, max-age=300", and the cache keeps a fetched set as long.
        FreshFor: TimeSpan.FromMinutes(5),
        // "one request per 30 seconds, not one per token" (SupportJwks summary).
        MinFetchSpacing: TimeSpan.FromSeconds(30),
        // The last good set outlives an outage (SupportJwks remarks; the 10 minutes themselves are stated only by the constant).
        UsableFor: TimeSpan.FromMinutes(10),
        MaxDocumentBytes: 64 * 1024);

    public override TokenKeyCacheRules Declared { get; } = new(
        SupportJwks.HttpClientName, SupportJwks.UserAgent, SupportJwks.FreshFor, SupportJwks.MinFetchSpacing,
        SupportJwks.UsableFor, SupportJwks.MaxDocumentBytes);

    public override string JwksUrlVariable => SupportTokenSettings.JwksUrlVariable;

    // A trusted issuer needs both variables (SupportTokenSettings.From); the matrix sets the JWKS URL, this the issuer.
    public override IReadOnlyDictionary<string, string?> OtherConfiguration { get; } =
        new Dictionary<string, string?> { [SupportIdentity.IssuerVariable] = Issuer };

    public override IReadOnlyList<Type> StatefulTypes { get; } = [typeof(SupportJwks), typeof(SupportTokenValidator)];

    public override void Compose(IServiceCollection services) => services.AddSupportApi();

    public override ValueTask<SecurityKey?> FindAsync(IServiceProvider services, string kid, CancellationToken cancellationToken) =>
        services.GetRequiredService<SupportJwks>().FindAsync(kid, cancellationToken);

    public override async Task<string?> ValidateAsync(IServiceProvider services, string? authorization, CancellationToken cancellationToken) =>
        (await services.GetRequiredService<SupportTokenValidator>().ValidateAsync(authorization, cancellationToken)).Failure;

    public override JsonObject ValidClaims(IServiceProvider services, DateTimeOffset now)
    {
        var iat = now.ToUnixTimeSeconds();
        return new JsonObject
        {
            ["iss"] = services.GetRequiredService<SupportTokenSettings>().Issuer,
            ["aud"] = SupportTokenValidator.Audience,
            ["sub"] = "4242",
            ["sid"] = "session-7",
            ["jti"] = MatrixKey.Base64Url(RandomNumberGenerator.GetBytes(16)),
            ["iat"] = iat,
            ["nbf"] = iat,
            ["exp"] = iat + 300,
        };
    }
}
