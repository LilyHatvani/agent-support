using System.Globalization;
using System.Text.Json;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace AgentSupport.Api.Auth;

/// <summary>The outcome of checking a bearer: the caller, or why there is none (for a Debug log, never for the client).</summary>
public sealed record SupportTokenCheck(SupportTokenClaims? Caller, string? Failure)
{
    public static SupportTokenCheck Refused(string failure) => new(null, failure);
}

/// <summary>
/// Validates the <c>support</c> token (the CommunityTokenValidator rules with aud=support). A JWS
/// The platform signs with ES256: header <c>alg</c> ES256 and nothing else, <c>typ</c> <c>at+jwt</c>, a <c>kid</c> in the
/// JWKS, no <c>crit</c>; <c>iss</c> exact, <c>aud</c> exactly <c>support</c>; <c>exp</c>, <c>iat</c> (and <c>nbf</c> when
/// present) JSON integers within 30 seconds of skew, a lifetime of at most 330 seconds; <c>sub</c> and <c>jti</c> JSON
/// strings. A <c>discord</c> token, a platform HS256 access token and an ID token are refused. The API never sees a platform bearer and can mint
/// nothing: it holds public keys only.
/// </summary>
/// <remarks>
/// The token library checks the signature, the algorithm, the type, the issuer and the audience. Everything this API reads
/// out of the token it reads from the signed JSON itself, strictly (no duplicate members, every claim its JSON type), not
/// through the library's claim coercions — which would take a number for <c>sub</c> or a string for <c>exp</c>.
/// </remarks>
public sealed class SupportTokenValidator
{
    public const string Audience = "support";
    public const string TokenType = "at+jwt";

    public static readonly TimeSpan ClockSkew = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan MaxLifetime = TimeSpan.FromSeconds(330);

    /// <summary>A real token is well under 1 KB; anything this long is refused before it is parsed.</summary>
    private const int MaxTokenLength = 8192;

    /// <summary>The token's JSON: a duplicated member is a token two readers could read two ways, so it isn't one.</summary>
    private static readonly JsonDocumentOptions StrictJson = new() { AllowDuplicateProperties = false, MaxDepth = 8 };

    // The NumericDates DateTimeOffset can hold; outside them a date is refused, not an exception.
    private static readonly long MinUnixSeconds = DateTimeOffset.MinValue.ToUnixTimeSeconds();
    private static readonly long MaxUnixSeconds = DateTimeOffset.MaxValue.ToUnixTimeSeconds();

    private readonly SupportTokenSettings _settings;
    private readonly SupportJwks _jwks;
    private readonly TimeProvider _clock;
    private readonly JsonWebTokenHandler _handler = new() { MapInboundClaims = false, MaximumTokenSizeInBytes = MaxTokenLength };

    public SupportTokenValidator(SupportTokenSettings settings, SupportJwks jwks, TimeProvider clock)
    {
        _settings = settings;
        _jwks = jwks;
        _clock = clock;
    }

    /// <summary>Checks an <c>Authorization</c> header value (<c>Bearer &lt;jws&gt;</c>).</summary>
    public async Task<SupportTokenCheck> ValidateAsync(string? authorization, CancellationToken cancellationToken)
    {
        if (!_settings.IsConfigured)
            return SupportTokenCheck.Refused("no trusted issuer is configured");
        const string scheme = "Bearer ";
        if (authorization is null || !authorization.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
            return SupportTokenCheck.Refused("no bearer");
        var token = authorization[scheme.Length..].Trim();
        if (token.Length is 0 or > MaxTokenLength)
            return SupportTokenCheck.Refused("empty or oversized token");

        JsonWebToken jwt;
        try
        {
            jwt = _handler.ReadJsonWebToken(token);
        }
        catch (Exception ex) when (ex is ArgumentException or SecurityTokenException)
        {
            return SupportTokenCheck.Refused("malformed token");
        }
        if (jwt.IsEncrypted)
            return SupportTokenCheck.Refused("a JWE, not a JWS");

        // Before any key is looked up: an HS256 (or "none") token, or one demanding an extension, never reaches a verifier.
        if (CheckHeader(jwt) is { } headerFailure)
            return SupportTokenCheck.Refused(headerFailure);

        var key = await _jwks.FindAsync(jwt.Kid, cancellationToken);
        if (key is null)
            return SupportTokenCheck.Refused("kid not in the JWKS");

        var result = await _handler.ValidateTokenAsync(jwt, new TokenValidationParameters
        {
            IssuerSigningKey = key,
            ValidAlgorithms = [SecurityAlgorithms.EcdsaSha256],
            ValidTypes = [TokenType],
            ValidIssuer = _settings.Issuer,
            ValidAudience = Audience,
            // The library's default forgives a trailing slash ("support/"); the audience is exact.
            IgnoreTrailingSlashWhenValidatingAudience = false,
            RequireSignedTokens = true,
            RequireAudience = true,
            // Lifetime is checked below against the injected clock: exp, nbf, iat, and the 330-second cap together.
            ValidateLifetime = false,
            TryAllIssuerSigningKeys = false,
            ValidateIssuerSigningKey = false, // a JWKS key carries no validity period; the JWKS itself is the authority
        });
        if (!result.IsValid)
            return SupportTokenCheck.Refused($"rejected: {result.Exception?.GetType().Name}");

        // Signed by the platform: now read the claims out of the signed JSON.
        return ReadCaller(jwt);
    }

    /// <summary>The header, strictly: <c>alg</c> ES256, <c>typ</c> at+jwt, a <c>kid</c> string, and no <c>crit</c> (RFC 7515: no extension is understood here).</summary>
    private static string? CheckHeader(JsonWebToken jwt)
    {
        if (ParseStrict(jwt.EncodedHeader) is not { } header)
            return "header is not a strict JSON object";
        using (header)
        {
            var members = header.RootElement;
            if (StringMember(members, "alg") != SecurityAlgorithms.EcdsaSha256)
                return "alg is not ES256";
            if (StringMember(members, "typ") != TokenType)
                return "typ is not at+jwt";
            if (string.IsNullOrEmpty(StringMember(members, "kid")))
                return "no kid";
            if (members.TryGetProperty("crit", out _))
                return "crit names an extension";
            return null;
        }
    }

    private SupportTokenCheck ReadCaller(JsonWebToken jwt)
    {
        if (ParseStrict(jwt.EncodedPayload) is not { } payload)
            return SupportTokenCheck.Refused("payload is not a strict JSON object");
        using (payload)
        {
            var claims = payload.RootElement;

            // The library checked these; the API checks what it reads, from the same bytes.
            if (StringMember(claims, JwtRegisteredClaimNames.Iss) is not { } issuer || !string.Equals(issuer, _settings.Issuer, StringComparison.Ordinal))
                return SupportTokenCheck.Refused("iss is not the issuer");
            // aud is exactly "support": the string, or an array holding only it.
            if (!IsExactlyOurAudience(claims))
                return SupportTokenCheck.Refused("aud is not exactly support");

            if (!TryNumericDate(claims, JwtRegisteredClaimNames.Iat, out var issuedAt)
                || !TryNumericDate(claims, JwtRegisteredClaimNames.Exp, out var expires))
                return SupportTokenCheck.Refused("iat or exp missing, or not an integer NumericDate");

            var now = _clock.GetUtcNow();
            if (expires <= now - ClockSkew)
                return SupportTokenCheck.Refused("expired");
            if (issuedAt > now + ClockSkew)
                return SupportTokenCheck.Refused("iat in the future");
            if (expires <= issuedAt || expires - issuedAt > MaxLifetime)
                return SupportTokenCheck.Refused("lifetime over 330 s");
            if (claims.TryGetProperty(JwtRegisteredClaimNames.Nbf, out _))
            {
                if (!TryNumericDate(claims, JwtRegisteredClaimNames.Nbf, out var notBefore))
                    return SupportTokenCheck.Refused("nbf not an integer NumericDate");
                if (notBefore > now + ClockSkew)
                    return SupportTokenCheck.Refused("not yet valid");
                if (expires - notBefore > MaxLifetime)
                    return SupportTokenCheck.Refused("lifetime over 330 s");
            }

            if (NonBlankString(claims, JwtRegisteredClaimNames.Sub) is not { } subject)
                return SupportTokenCheck.Refused("sub missing or not a string");
            if (NonBlankString(claims, JwtRegisteredClaimNames.Jti) is null)
                return SupportTokenCheck.Refused("jti missing or not a string");

            // sid is optional, but a string when present.
            string? sessionId = null;
            if (claims.TryGetProperty(JwtRegisteredClaimNames.Sid, out _)
                && (sessionId = NonBlankString(claims, JwtRegisteredClaimNames.Sid)) is null)
                return SupportTokenCheck.Refused("sid not a string");

            return new SupportTokenCheck(new SupportTokenClaims(issuer, subject, sessionId, issuedAt, expires), null);
        }
    }

    /// <summary>A base64url JWS segment as a strict JSON object, or null.</summary>
    private static JsonDocument? ParseStrict(string encodedSegment)
    {
        JsonDocument? document = null;
        try
        {
            document = JsonDocument.Parse(Base64UrlEncoder.DecodeBytes(encodedSegment), StrictJson);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
                return document;
        }
        catch (Exception ex) when (ex is JsonException or FormatException or ArgumentException)
        {
            // Not base64url, not UTF-8 JSON, too deep, or a duplicated member.
        }

        document?.Dispose();
        return null;
    }

    private static bool IsExactlyOurAudience(JsonElement claims)
    {
        if (!claims.TryGetProperty(JwtRegisteredClaimNames.Aud, out var aud)) return false;
        return aud.ValueKind switch
        {
            JsonValueKind.String => aud.ValueEquals(Audience),
            JsonValueKind.Array => aud.GetArrayLength() == 1 && aud[0].ValueKind == JsonValueKind.String && aud[0].ValueEquals(Audience),
            _ => false,
        };
    }

    /// <summary>A NumericDate this API accepts: a JSON integer DateTimeOffset can hold.</summary>
    private static bool TryNumericDate(JsonElement claims, string name, out DateTimeOffset value)
    {
        value = default;
        if (!claims.TryGetProperty(name, out var member)
            || member.ValueKind != JsonValueKind.Number
            || !member.TryGetInt64(out var seconds)
            || seconds < MinUnixSeconds || seconds > MaxUnixSeconds)
            return false;
        value = DateTimeOffset.FromUnixTimeSeconds(seconds);
        return true;
    }

    /// <summary>A member that is a JSON string (anything else: null).</summary>
    private static string? StringMember(JsonElement members, string name) =>
        members.TryGetProperty(name, out var member) && member.ValueKind == JsonValueKind.String ? member.GetString() : null;

    /// <summary>A member that is a JSON string and not blank; a number or an array doesn't count.</summary>
    private static string? NonBlankString(JsonElement members, string name) =>
        StringMember(members, name) is { } value && !string.IsNullOrWhiteSpace(value) ? value : null;
}
