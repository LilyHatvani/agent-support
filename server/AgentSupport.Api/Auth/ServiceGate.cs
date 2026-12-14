using System.Security.Cryptography;
using System.Text;
using AgentSupport.Core.Logging;
using AgentSupport.Client;
using AgentSupport.Core.Authorization;
using AgentSupport.Core.Persistence;
using AgentSupport.Core.Tenants;
using AgentSupport.Api.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using ILogger = AgentSupport.Core.Logging.ILogger;
using ILoggerFactory = AgentSupport.Core.Logging.ILoggerFactory;

namespace AgentSupport.Api.Auth;

/// <summary>Endpoint metadata: a service route, behind <see cref="ServiceGate"/>, with its fixed route id.</summary>
public sealed record ServiceRouteMetadata(ServiceRoute Route, long MaxBodyBytes = ServiceGate.DefaultMaxBodyBytes);

/// <summary>
/// What <see cref="ServiceGate"/> settled: the caller that proved its secret, the route, and the route's tenant (the
/// integrated tenant, or for the bot a community tenant too).
/// </summary>
public sealed record ServiceContext(string CallerId, ServiceRoute Route, SupportTenant Tenant);

/// <summary>What <see cref="ServiceGate"/> settled on a route with no tenant in its path: only the caller and the route.</summary>
public sealed record ServiceCallerContext(string CallerId, ServiceRoute Route);

/// <summary>
/// The three Support-issued caller secrets, read once at startup. A secret shorter than
/// <see cref="MinimumSecretLength"/> is treated as unset: that caller is refused (fail closed), and the startup log says so
/// (naming the variable, never the value).
/// </summary>
public sealed class ServiceCallerSecrets
{
    public const int MinimumSecretLength = 32;

    private readonly Dictionary<string, byte[]> _digests = new(StringComparer.Ordinal);

    public ServiceCallerSecrets(IConfiguration configuration)
    {
        Add(SupportServiceCallers.Platform, configuration[SupportServiceCallers.PlatformSecretVariable]);
        Add(SupportServiceCallers.Bot, configuration[SupportServiceCallers.BotSecretVariable]);
        Add(SupportServiceCallers.Importer, configuration[SupportServiceCallers.ImporterSecretVariable]);
    }

    /// <summary>The callers whose secret is usable.</summary>
    public IReadOnlyCollection<string> Configured => _digests.Keys;

    /// <summary>Whether <paramref name="provided"/> is <paramref name="callerId"/>'s secret: constant time over SHA-256 digests.</summary>
    public bool Matches(string callerId, string? provided)
    {
        if (provided is null || !_digests.TryGetValue(callerId, out var digest)) return false;
        return CryptographicOperations.FixedTimeEquals(SHA256.HashData(Encoding.UTF8.GetBytes(provided)), digest);
    }

    private void Add(string callerId, string? secret)
    {
        if (secret is { Length: >= MinimumSecretLength } && secret.Trim() == secret)
            _digests[callerId] = SHA256.HashData(Encoding.UTF8.GetBytes(secret));
    }
}

/// <summary>
/// The gate in front of every service route: <c>X-Helpdesk-Caller</c> names one of the three callers and
/// <c>X-Helpdesk-Secret</c> must be that caller's own secret (constant time), the route must be in that caller's fixed
/// set, the route's tenant must be the reserved one (any other key 404), and the tenant's state must admit the
/// route's class. Every refusal of the credential is the same 401, logged at Debug without the header's value.
/// </summary>
/// <remarks>
/// Fail closed: it acts on every path under the internal prefix, matched or not, so a service route mapped without
/// <see cref="ServiceRouteMetadata"/> answers 401 to everyone. The GitService <c>SecretGate</c> shape, one secret per caller.
/// The browser gate never runs here and this gate never runs on <c>/api/helpdesk</c>.
/// </remarks>
public sealed class ServiceGate(
    RequestDelegate next,
    ServiceCallerSecrets secrets,
    ISupportTenantStore tenants,
    ILoggerFactory loggerFactory)
{
    /// <summary>The internal prefix every service route sits under (the edge refuses it on every host).</summary>
    public const string InternalPrefix = HelpdeskServicePaths.InternalPrefix;

    /// <summary>A JSON body: a filing's four messages, an ingest batch.</summary>
    public const long DefaultMaxBodyBytes = 4 * 1024 * 1024;

    private readonly ILogger _logger = loggerFactory.Create<ServiceGate>();

    public async Task InvokeAsync(HttpContext http)
    {
        if (!http.Request.Path.StartsWithSegments(InternalPrefix, StringComparison.OrdinalIgnoreCase))
        {
            await next(http);
            return;
        }

        http.Response.Headers.CacheControl = "no-store";
        var callerId = http.Request.Headers[SupportServiceCallers.CallerHeader].ToString();
        var provided = http.Request.Headers[SupportServiceCallers.SecretHeader];
        var metadata = http.GetEndpoint()?.Metadata.GetMetadata<ServiceRouteMetadata>();
        if (provided.Count != 1 || !secrets.Matches(callerId, provided[0]) || metadata is null
            || !ServiceCallers.Holds(callerId, metadata.Route))
        {
            _logger.Log(LogLevel.Debug, $"Service call refused on {http.Request.Method} {http.Request.Path}: " +
                (provided.Count == 0 ? "no secret" : metadata is null ? "no such route" : "wrong caller, secret or route"));
            await ApiResults.Error(StatusCodes.Status401Unauthorized, SupportErrorCodes.Unauthorized).ExecuteAsync(http);
            return;
        }

        if (http.Request.ContentLength > metadata.MaxBodyBytes)
        {
            await ApiResults.Error(StatusCodes.Status413PayloadTooLarge, HostCodes.RequestTooLarge).ExecuteAsync(http);
            return;
        }
        if (http.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } bodySize)
            bodySize.MaxRequestBodySize = metadata.MaxBodyBytes;

        if (ServiceCallers.TenantLessRoutes.Contains(metadata.Route))
        {
            // No tenant to resolve: the handler finds the one the server is, by its id, and answers "not found" otherwise.
            // A tenant-less route that somehow carries a tenant key is a wiring bug: refused, never half-resolved.
            if (http.GetRouteValue("tenantKey") is not null)
            {
                await ApiResults.Error(StatusCodes.Status401Unauthorized, SupportErrorCodes.Unauthorized).ExecuteAsync(http);
                return;
            }
            http.Items[ServiceContextExtensions.CallerItemKey] = new ServiceCallerContext(callerId, metadata.Route);
            await next(http);
            return;
        }
        if (http.GetRouteValue("tenantKey") is not string { Length: > 0 } tenantKey)
        {
            await ApiResults.Error(StatusCodes.Status401Unauthorized, SupportErrorCodes.Unauthorized).ExecuteAsync(http);
            return;
        }
        var tenant = await TenantResolver.ForServiceCallerAsync(tenants, callerId, tenantKey, http.RequestAborted);
        // The claims a caller may assert (an actor, Discord facts) are read by each route from its own body; a route reads
        // only what its caller may assert (the bot's facts only on its Discord routes, no actor on the migrator's), so
        // the evaluator judges the route set, the tenant and the state here.
        var decision = SupportAuthorizer.AuthorizeService(tenant, new SupportCaller.Service(callerId), metadata.Route);
        if (decision is SupportDecision.Refused refused)
        {
            await ApiResults.Error(refused.HttpStatus, refused.Code).ExecuteAsync(http);
            return;
        }

        http.Items[ServiceContextExtensions.ItemKey] = new ServiceContext(callerId, metadata.Route, ((SupportDecision.Allowed)decision).Tenant);
        await next(http);
    }
}

public static class ServiceContextExtensions
{
    internal static readonly object ItemKey = new();
    internal static readonly object CallerItemKey = new();

    public static RouteHandlerBuilder ForService(this RouteHandlerBuilder route, ServiceRoute id, long maxBodyBytes = ServiceGate.DefaultMaxBodyBytes) =>
        route.WithMetadata(new ServiceRouteMetadata(id, maxBodyBytes));

    public static IApplicationBuilder UseServiceGate(this IApplicationBuilder app) => app.UseMiddleware<ServiceGate>();

    /// <exception cref="InvalidOperationException">The route isn't behind the gate: a wiring bug, and it fails closed.</exception>
    public static ServiceContext Service(this HttpContext context) =>
        context.Items.TryGetValue(ItemKey, out var value) && value is ServiceContext service
            ? service
            : throw new InvalidOperationException("This route reads the service caller but the service gate didn't run for it.");

    /// <exception cref="InvalidOperationException">The route isn't a tenant-less route behind the gate: a wiring bug.</exception>
    public static ServiceCallerContext ServiceCaller(this HttpContext context) =>
        context.Items.TryGetValue(CallerItemKey, out var value) && value is ServiceCallerContext caller
            ? caller
            : throw new InvalidOperationException("This route reads the tenant-less service caller but the service gate didn't settle one.");
}
