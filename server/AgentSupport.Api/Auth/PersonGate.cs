using System.Globalization;
using AgentSupport.Core.Logging;
using AgentSupport.Core.Authorization;
using AgentSupport.Core.Persistence;
using AgentSupport.Core.Tenants;
using AgentSupport.Core.Tickets;
using AgentSupport.Api.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Net.Http.Headers;
using ILogger = AgentSupport.Core.Logging.ILogger;
using ILoggerFactory = AgentSupport.Core.Logging.ILoggerFactory;

namespace AgentSupport.Api.Auth;

/// <summary>Endpoint metadata: a browser route for <paramref name="Audience"/>, behind <see cref="PersonGate"/>.</summary>
public sealed record PersonRoute(SupportAudience Audience);

/// <summary>What <see cref="PersonGate"/> settled for one browser request; the route reads it, never the request.</summary>
public sealed record PersonContext(
    SupportTenant Tenant,
    SupportCaller.Person Caller,
    SupportTokenClaims Token,
    SupportAudience Audience,
    AccessKind Access,
    CapabilitySnapshot? Capabilities);

/// <summary>
/// The gate in front of every <c>/api/helpdesk</c> route: body size, a valid <c>support</c> token, the
/// tenant from the token's issuer (never the request; another key is 404), a fresh token for a write, the tenant's
/// state, and for a staff route the capability (read: up to 30 s old; write: asked fresh). Then the person's identity is
/// found or created and the request is settled in <see cref="PersonContext"/>.
/// </summary>
/// <remarks>
/// Middleware, not a filter: nothing of the request but its headers and route is read until
/// the caller is known. It acts on every path under <c>/api/helpdesk</c>, matched or not, so a route mapped without
/// <see cref="PersonRoute"/> fails closed (401 without a token, 404 with one). The Authorization header is never logged.
/// </remarks>
public sealed class PersonGate(
    RequestDelegate next,
    SupportTokenValidator validator,
    ISupportTenantStore tenants,
    ISupportIdentityStore identities,
    StaffCapabilityResolver capabilities,
    SupportRateLimiter rateLimiter,
    TimeProvider clock,
    ILoggerFactory loggerFactory)
{
    public const string BrowserPrefix = "/api/helpdesk";

    /// <summary>A message is at most 20,000 characters (four bytes each, worst case), plus the rest of its body.</summary>
    public const long MaxRequestBodyBytes = 96 * 1024;

    private readonly ILogger _logger = loggerFactory.Create<PersonGate>();

    public async Task InvokeAsync(HttpContext http)
    {
        if (!http.Request.Path.StartsWithSegments(BrowserPrefix, StringComparison.OrdinalIgnoreCase))
        {
            await next(http);
            return;
        }

        http.Response.Headers.CacheControl = "no-store";
        if (http.Request.ContentLength > MaxRequestBodyBytes)
        {
            await ApiResults.Error(StatusCodes.Status413PayloadTooLarge, HostCodes.RequestTooLarge).ExecuteAsync(http);
            return;
        }
        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } bodySize)
            bodySize.MaxRequestBodySize = MaxRequestBodyBytes;

        var check = await validator.ValidateAsync(http.Request.Headers.Authorization.ToString(), http.RequestAborted);
        if (check.Caller is not { } token)
        {
            _logger.Log(LogLevel.Debug, $"Support token refused on {http.Request.Method} {http.Request.Path}: {check.Failure}");
            http.Response.Headers.WWWAuthenticate = "Bearer";
            await ApiResults.Error(StatusCodes.Status401Unauthorized, HostCodes.Unauthenticated).ExecuteAsync(http);
            return;
        }

        if (http.GetEndpoint()?.Metadata.GetMetadata<PersonRoute>() is not { } route
            || http.GetRouteValue("tenantKey") is not string tenantKey)
        {
            await ApiResults.NotFound().ExecuteAsync(http);
            return;
        }

        var access = IsWrite(http.Request.Method) ? AccessKind.Write : AccessKind.Read;
        if (!rateLimiter.TryAcquire(token.Issuer + "|" + token.Subject, access == AccessKind.Write, out var retryAfter))
        {
            if (retryAfter is { } after)
                http.Response.Headers[HeaderNames.RetryAfter] = Math.Ceiling(after.TotalSeconds).ToString(CultureInfo.InvariantCulture);
            await ApiResults.Error(StatusCodes.Status429TooManyRequests, HostCodes.RateLimited).ExecuteAsync(http);
            return;
        }

        var tenant = await TenantResolver.ForPersonAsync(tenants, token.Issuer, tenantKey, http.RequestAborted);

        // Staff routes ask the adapter only once the tenant is known to be theirs (no adapter load from a wrong key).
        CapabilityLookup? lookup = null;
        if (route.Audience == SupportAudience.Staff && tenant is TenantResolution.Resolved)
            lookup = await capabilities.GetAsync(token.Subject, access, http.RequestAborted);

        // The evaluator never reads the identity id; the identity is created only once the request is admitted.
        var provisional = new SupportCaller.Person(token.Issuer, token.Subject, Guid.Empty, token.IssuedAt);
        var decision = SupportAuthorizer.AuthorizePerson(tenant, provisional, route.Audience, access, lookup, clock.GetUtcNow());
        if (decision is SupportDecision.Refused refused)
        {
            if (refused.HttpStatus == StatusCodes.Status401Unauthorized) http.Response.Headers.WWWAuthenticate = "Bearer";
            await ApiResults.Error(refused.HttpStatus, refused.Code).ExecuteAsync(http);
            return;
        }

        var allowed = (SupportDecision.Allowed)decision;
        // A staffer's name comes with the capability answer: keep the stored one current when the answer is fresh.
        var name = lookup is CapabilityLookup.Fresh { Snapshot.DisplayName: { Length: > 0 } fresh } ? fresh : null;
        // Found without a write on the common path; created (or its name refreshed) only when it has to be.
        var identityId = name is null && await identities.FindAsync(token.Issuer, token.Subject, http.RequestAborted) is { } known
            ? known
            : await identities.EnsureAsync(allowed.Tenant.Id, token.Issuer, token.Subject, name, http.RequestAborted);

        http.Items[PersonContextExtensions.ItemKey] = new PersonContext(
            allowed.Tenant,
            provisional with { IdentityId = identityId },
            token,
            route.Audience,
            access,
            allowed.Capabilities);
        await next(http);
    }

    /// <summary>Any method but GET and HEAD is a write: token freshness, a fresh capability answer, the change budget.</summary>
    public static bool IsWrite(string method) => !HttpMethods.IsGet(method) && !HttpMethods.IsHead(method);
}

public static class PersonContextExtensions
{
    internal static readonly object ItemKey = new();

    /// <summary>Marks every route of <paramref name="group"/> as a browser route for <paramref name="audience"/>.</summary>
    public static RouteGroupBuilder ForAudience(this RouteGroupBuilder group, SupportAudience audience) =>
        group.WithMetadata(new PersonRoute(audience));

    public static IApplicationBuilder UsePersonGate(this IApplicationBuilder app) => app.UseMiddleware<PersonGate>();

    /// <exception cref="InvalidOperationException">The route isn't behind the gate: a wiring bug, and it fails closed.</exception>
    public static PersonContext Person(this HttpContext context) =>
        context.Items.TryGetValue(ItemKey, out var value) && value is PersonContext person
            ? person
            : throw new InvalidOperationException("This route reads the person but the person gate didn't run for it.");
}
