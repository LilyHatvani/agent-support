using System.Text.Json;
using AgentSupport.Client;
using AgentSupport.Core.Persistence;
using AgentSupport.Api.Auth;
using AgentSupport.Api.Http;
using Microsoft.AspNetCore.Http;

namespace AgentSupport.Api.Routes;

/// <summary>The service routes' plumbing: typed bodies in the shared wire options, and identities by the platform subject.</summary>
internal static class ServiceBodies
{
    /// <summary>
    /// The body as its Support.Client wire record, in <see cref="SupportJson.Options"/> (a required member missing, or a
    /// non-nullable one sent null, is refused): anything else is 400 <c>bad_request</c>.
    /// </summary>
    public static async Task<T> ReadAsync<T>(HttpRequest request) where T : class
    {
        if (!request.HasJsonContentType()) throw new BadBodyException("The body must be JSON.");
        try
        {
            // Read from its UTF-8 bytes whatever the charset says (invalid text is a JsonException), then walked for a NUL:
            // PostgreSQL refuses one in a text column (22021), so it is the caller's 400 here, never a 500 at the write.
            using var document = await JsonDocument.ParseAsync(request.Body, new JsonDocumentOptions { MaxDepth = 32 }, request.HttpContext.RequestAborted);
            if (HoldsNul(document.RootElement)) throw new BadBodyException("The body holds a NUL character.");
            return document.RootElement.Deserialize<T>(SupportJson.Options) ?? throw new BadBodyException("The body is empty.");
        }
        catch (InvalidOperationException)
        {
            throw new BadBodyException("The body isn't valid text.");
        }
        catch (JsonException ex)
        {
            throw new BadBodyException($"The body isn't a {typeof(T).Name}: {ex.Path ?? "$"}.");
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode is >= 400 and < 500)
        {
            throw new BadBodyException("The body couldn't be read.");
        }
    }

    private static bool HoldsNul(JsonElement element) => element.ValueKind switch
    {
        JsonValueKind.String => element.GetString()!.Contains('\0', StringComparison.Ordinal),
        JsonValueKind.Array => element.EnumerateArray().Any(HoldsNul),
        JsonValueKind.Object => element.EnumerateObject().Any(p => p.Name.Contains('\0', StringComparison.Ordinal) || HoldsNul(p.Value)),
        _ => false,
    };

    /// <summary>The identity of a platform subject the caller asserts, created when first seen (issuer = the tenant's).</summary>
    public static async Task<Guid> IdentityAsync(ServiceContext service, ISupportIdentityStore identities, string sub, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(sub) || sub.Length > 200) throw new BadBodyException("'actorSub' isn't a subject.");
        var issuer = service.Tenant.IdentityIssuer ?? throw new BadBodyException("The tenant has no issuer yet.");
        return await identities.EnsureAsync(service.Tenant.Id, issuer, sub, null, cancellationToken);
    }

    /// <summary>An existing identity for <paramref name="sub"/>, without creating one (reads).</summary>
    public static async Task<Guid?> FindIdentityAsync(ServiceContext service, ISupportIdentityStore identities, string sub, CancellationToken cancellationToken) =>
        service.Tenant.IdentityIssuer is { } issuer && !string.IsNullOrWhiteSpace(sub)
            ? await identities.FindAsync(issuer, sub, cancellationToken)
            : null;
}
