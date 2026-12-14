using AgentSupport.Core.Tests.Database;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AgentSupport.Client;

namespace AgentSupport.Api.Tests.Support;

/// <summary>
/// Mints <c>support</c> tokens the way the platform does, by hand: base64url JSON header and payload, ES256 over
/// them (IEEE P1363). Built without the token library the API validates with, so the two can't share a mistake. Every
/// claim and header field can be bent. (the community API.Tests' minter, which this family may not reference.)
/// </summary>
public sealed class SupportTokens(string kid = "support-key-01") : IDisposable
{
    public static string Issuer => SupportDatabaseFixture.IntegratedIssuer;

    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    public string Kid { get; } = kid;

    public JsonObject Jwk()
    {
        var q = _key.ExportParameters(includePrivateParameters: false).Q;
        return new JsonObject
        {
            ["kty"] = "EC", ["crv"] = "P-256", ["x"] = Base64Url(q.X!), ["y"] = Base64Url(q.Y!), ["kid"] = Kid, ["use"] = "sig", ["alg"] = "ES256",
        };
    }

    public static string Jwks(params SupportTokens[] keys) =>
        new JsonObject { ["keys"] = new JsonArray([.. keys.Select(key => (JsonNode)key.Jwk())]) }.ToJsonString();

    /// <summary>A valid token for <paramref name="sub"/> issued at <paramref name="now"/>, after <paramref name="bend"/>.</summary>
    public string Mint(DateTimeOffset now, string sub, Action<JsonObject, JsonObject>? bend = null)
    {
        var iat = now.ToUnixTimeSeconds();
        var header = new JsonObject { ["alg"] = "ES256", ["kid"] = Kid, ["typ"] = "at+jwt" };
        var payload = new JsonObject
        {
            ["iss"] = Issuer, ["aud"] = "support", ["sub"] = sub, ["sid"] = "session-1", ["jti"] = Base64Url(RandomNumberGenerator.GetBytes(16)),
            ["iat"] = iat, ["nbf"] = iat, ["exp"] = iat + 300,
        };
        bend?.Invoke(header, payload);
        return Sign(header, payload);
    }

    public string Sign(JsonObject header, JsonObject payload)
    {
        var input = $"{Base64Url(header)}.{Base64Url(payload)}";
        var signature = _key.SignData(Encoding.ASCII.GetBytes(input), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return $"{input}.{Base64Url(signature)}";
    }

    /// <summary>A platform access token's shape: HS256 over the same claims with a secret.</summary>
    public static string SignHs256(JsonObject payload, byte[] secret)
    {
        var header = new JsonObject { ["alg"] = "HS256", ["typ"] = "JWT" };
        var input = $"{Base64Url(header)}.{Base64Url(payload)}";
        return $"{input}.{Base64Url(HMACSHA256.HashData(secret, Encoding.ASCII.GetBytes(input)))}";
    }

    public static string Base64Url(JsonNode node) => Base64Url(Encoding.UTF8.GetBytes(node.ToJsonString()));

    public static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public void Dispose() => _key.Dispose();
}

/// <summary>The platform's support-token JWKS, stubbed: serves <see cref="Document"/>.</summary>
public sealed class JwksStub : HttpMessageHandler
{
    public volatile string Document = """{"keys":[]}""";

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
        Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Document, Encoding.UTF8, "application/json") });
}

/// <summary>
/// A clock the test moves (<see cref="Advance"/>): the wall clock and timestamps together; timers run in real time.
/// </summary>
public sealed class ManualClock(DateTimeOffset start) : TimeProvider
{
    private long _utcTicks = start.UtcTicks;
    private long _advancedTicks;

    public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _utcTicks), TimeSpan.Zero);

    public override long GetTimestamp() =>
        base.GetTimestamp() + (long)(Interlocked.Read(ref _advancedTicks) * ((double)TimestampFrequency / TimeSpan.TicksPerSecond));

    public void Advance(TimeSpan by)
    {
        Interlocked.Add(ref _utcTicks, by.Ticks);
        Interlocked.Add(ref _advancedTicks, by.Ticks);
    }
}

public static class ResponseReading
{
    public static async Task<JsonElement> JsonAsync(this HttpResponseMessage response)
    {
        var text = await response.Content.ReadAsStringAsync();
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    public static async Task<string?> CodeAsync(this HttpResponseMessage response)
    {
        var body = await response.JsonAsync();
        return body.ValueKind == JsonValueKind.Object && body.TryGetProperty("code", out var code) ? code.GetString() : null;
    }
}
