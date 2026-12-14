using System.Globalization;
using AgentSupport.Core.Logging;
using AgentSupport.Core.Authorization;
using AgentSupport.Core.Persistence;
using AgentSupport.Core.Tenants;
using AgentSupport.Core.Tickets;
using AgentSupport.Api.Http;
using AgentSupport.Client;
using AgentSupport.Api.Standalone;
using AgentSupport.Core.Standalone;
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
public sealed class PersonGate(RequestDelegate next, PersonSettler settler)
{
    public const string BrowserPrefix = "/api/helpdesk";

    /// <summary>A message is at most 20,000 characters (four bytes each, worst case), plus the rest of its body.</summary>
    public const long MaxRequestBodyBytes = 96 * 1024;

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

        var settled = await settler.SettleAsync(http, http.GetEndpoint()?.Metadata.GetMetadata<PersonRoute>(),
            http.GetRouteValue("tenantKey") as string, IsWrite(http.Request.Method) ? AccessKind.Write : AccessKind.Read);
        if (settled.Person is not { } person)
        {
            if (settled.Status == StatusCodes.Status401Unauthorized) http.Response.Headers.WWWAuthenticate = "Bearer";
            if (settled.RetryAfter is { } after)
                http.Response.Headers[HeaderNames.RetryAfter] = Math.Ceiling(after.TotalSeconds).ToString(CultureInfo.InvariantCulture);
            await ApiResults.Error(settled.Status, settled.Code!, settled.Message).ExecuteAsync(http);
            return;
        }
        http.Items[PersonContextExtensions.ItemKey] = person;
        await next(http);
    }

    /// <summary>Any method but GET and HEAD is a write: token freshness, a fresh capability answer, the change budget.</summary>
    public static bool IsWrite(string method) => !HttpMethods.IsGet(method) && !HttpMethods.IsHead(method);
}

/// <summary>What <see cref="PersonSettler"/> decided: the person, or the refusal (status, code, an optional message).</summary>
public sealed record PersonSettlement(PersonContext? Person, int Status, string? Code, string? Message = null, TimeSpan? RetryAfter = null)
{
    public static PersonSettlement Refused(int status, string code, string? message = null, TimeSpan? retryAfter = null) =>
        new(null, status, code, message, retryAfter);
}

/// <summary>
/// Who a browser request is, and whether they may do it, in one tenant as one audience: the gate's decision, shared by the
/// JSON routes (through <see cref="PersonGate"/>) and the console's pages, so both answer alike.
/// <list type="bullet">
/// <item>A bearer is a <c>support</c> token from the trusted issuer: its person acts in the integrated tenant only.</item>
/// <item>With no bearer, this instance's own session cookie is a person of a community tenant: the account is the subject
/// and the community's issuer the issuer, so the engine's "tenant from the issuer" holds for them too. Their writes need
/// the session's CSRF header.</item>
/// </list>
/// Then the tenant's state, and for a staff route the capability from the tenant's own source (read: the adapter's answer
/// up to 30 s old; write: asked fresh; a community's members: read fresh every time). Neither kind of person reaches the
/// other's tenants: "not found".
/// </summary>
public sealed class PersonSettler(
    SupportTokenValidator validator,
    ISupportTenantStore tenants,
    ISupportIdentityStore identities,
    TenantCapabilities capabilities,
    SupportSessions sessions,
    SupportAccountStore accounts,
    SupportRateLimiter rateLimiter,
    TimeProvider clock,
    ILoggerFactory loggerFactory)
{
    private readonly ILogger _logger = loggerFactory.Create<PersonGate>();

    public async Task<PersonSettlement> SettleAsync(HttpContext http, PersonRoute? route, string? tenantKey, AccessKind access)
    {
        var authorization = http.Request.Headers.Authorization.ToString();
        var bySession = authorization.Length == 0 && sessions.HasCookie(http);
        SupportTokenClaims token;
        string? displayName = null;
        if (bySession)
        {
            var session = await sessions.AuthenticateAsync(http, http.RequestAborted);
            if (session is null) return PersonSettlement.Refused(StatusCodes.Status401Unauthorized, HostCodes.Unauthenticated, "Sign in again.");
            if (access == AccessKind.Write && !http.Request.Headers.ContainsKey(StandaloneSettings.CsrfHeader))
                return PersonSettlement.Refused(StatusCodes.Status403Forbidden, StandaloneCodes.Csrf, $"A write needs the {StandaloneSettings.CsrfHeader} header.");
            // The issuer is a placeholder until the community is read: it is compared with nothing before that.
            token = new SupportTokenClaims(SessionIssuer, session.AccountId.ToString("D"), session.Id, clock.GetUtcNow(), session.ExpiresAt);
            displayName = (await accounts.AccountAsync(session.AccountId, http.RequestAborted))?.DisplayName;
        }
        else
        {
            var check = await validator.ValidateAsync(authorization, http.RequestAborted);
            if (check.Caller is not { } valid)
            {
                _logger.Log(LogLevel.Debug, $"Support token refused on {http.Request.Method} {http.Request.Path}: {check.Failure}");
                return PersonSettlement.Refused(StatusCodes.Status401Unauthorized, HostCodes.Unauthenticated);
            }
            token = valid;
        }

        if (route is null || string.IsNullOrEmpty(tenantKey)) return PersonSettlement.Refused(StatusCodes.Status404NotFound, SupportErrorCodes.NotFound);

        if (!rateLimiter.TryAcquire(token.Issuer + "|" + token.Subject, access == AccessKind.Write, out var retryAfter))
            return PersonSettlement.Refused(StatusCodes.Status429TooManyRequests, HostCodes.RateLimited, retryAfter: retryAfter);

        TenantResolution tenant;
        if (bySession)
        {
            tenant = await tenants.GetByKeyAsync(tenantKey, http.RequestAborted) is { Kind: SupportTenantKind.Community, IdentityIssuer: { } issuer } community
                ? new TenantResolution.Resolved(community)
                : TenantResolution.NotFound.Instance;
            if (tenant is TenantResolution.Resolved { Tenant.IdentityIssuer: { } communityIssuer }) token = token with { Issuer = communityIssuer };
        }
        else
        {
            tenant = await TenantResolver.ForPersonAsync(tenants, token.Issuer, tenantKey, http.RequestAborted) is TenantResolution.Resolved
                { Tenant.Kind: SupportTenantKind.Integrated } resolved
                ? resolved
                : TenantResolution.NotFound.Instance;
        }

        // Staff routes ask for capabilities only once the tenant is known to be theirs (no adapter load from a wrong key).
        CapabilityLookup? lookup = null;
        if (route.Audience == SupportAudience.Staff && tenant is TenantResolution.Resolved { Tenant: var resolvedTenant })
            lookup = await capabilities.GetAsync(resolvedTenant, token.Subject, access, http.RequestAborted);

        // The evaluator never reads the identity id; the identity is created only once the request is admitted.
        var provisional = new SupportCaller.Person(token.Issuer, token.Subject, Guid.Empty, token.IssuedAt);
        var decision = SupportAuthorizer.AuthorizePerson(tenant, provisional, route.Audience, access, lookup, clock.GetUtcNow());
        if (decision is SupportDecision.Refused refused) return PersonSettlement.Refused(refused.HttpStatus, refused.Code);

        var allowed = (SupportDecision.Allowed)decision;
        // A staffer's name comes with the capability answer: keep the stored one current when the answer is fresh.
        var name = lookup is CapabilityLookup.Fresh { Snapshot.DisplayName: { Length: > 0 } fresh } ? fresh : null;
        // Found without a write on the common path; created (or its name refreshed) only when it has to be.
        var identityId = name is null && await identities.FindAsync(token.Issuer, token.Subject, http.RequestAborted) is { } known
            ? known
            : await identities.EnsureAsync(allowed.Tenant.Id, token.Issuer, token.Subject, name ?? displayName, http.RequestAborted);

        return new PersonSettlement(new PersonContext(
            allowed.Tenant,
            provisional with { IdentityId = identityId },
            token,
            route.Audience,
            access,
            allowed.Capabilities), StatusCodes.Status200OK, null);
    }

    /// <summary>What a session's claims carry as their issuer until the community names its own.</summary>
    private const string SessionIssuer = "session";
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
