using AgentSupport.Core.Logging;
using AgentSupport.Core.Authorization;
using AgentSupport.Core.Persistence;
using AgentSupport.Api.Adapter;
using AgentSupport.Api.Auth;
using AgentSupport.Api.Fanout;
using AgentSupport.Api.Http;
using AgentSupport.Api.Routes;
using AgentSupport.Api.Standalone;
using AgentSupport.Core.Standalone;
using AgentSupport.Api.Storage;
using AgentSupport.Api.Workers;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Npgsql;
using ILogger = AgentSupport.Core.Logging.ILogger;
using ILoggerFactory = AgentSupport.Core.Logging.ILoggerFactory;

namespace AgentSupport.Api.Hosting;

/// <summary>
/// The service's services, middleware and routes in one place, so the host (Program.cs) and a test host compose the same
/// thing. Nothing reads the database configuration at registration: the host boots and answers health without one.
/// </summary>
public static class SupportApiComposition
{
    public static IServiceCollection AddSupportApi(this IServiceCollection services)
    {
        services.TryAddSingleton(TimeProvider.System);

        // The community database, as the service's own login (SUPPORT_DB_*), lazily, through a capped pool.
        services.AddSingleton(sp => new SupportDatabaseConnection(sp.GetRequiredService<IConfiguration>()));
        // Without a database the pool points nowhere and is never opened: the engine's routes answer 503 before any store runs.
        services.TryAddSingleton(sp => sp.GetRequiredService<SupportDatabaseConnection>() is { IsConfigured: true } database
            ? NpgsqlDataSource.Create(database.PooledConnectionString)
            : NpgsqlDataSource.Create(SupportDatabaseConnection.Unconfigured));
        services.TryAddSingleton<ISupportTenantStore>(sp => new SupportTenantStore(sp.GetRequiredService<NpgsqlDataSource>()));
        services.TryAddSingleton<ISupportIdentityStore>(sp => new SupportIdentityStore(sp.GetRequiredService<NpgsqlDataSource>()));
        services.TryAddSingleton<ISupportCategoryStore>(sp => new SupportCategoryStore(sp.GetRequiredService<NpgsqlDataSource>()));
        services.TryAddSingleton<ISupportTicketStore>(sp => new SupportTicketStore(sp.GetRequiredService<NpgsqlDataSource>()));
        services.TryAddSingleton<ISupportUploadStore>(sp => new SupportUploadStore(sp.GetRequiredService<NpgsqlDataSource>()));
        services.TryAddSingleton<ISupportOutboxStore>(sp => new SupportOutboxStore(sp.GetRequiredService<NpgsqlDataSource>()));
        services.TryAddSingleton<ISupportJobStore>(sp => new SupportJobStore(sp.GetRequiredService<NpgsqlDataSource>()));
        services.TryAddSingleton<ISupportTransportStore>(sp => new SupportTransportStore(sp.GetRequiredService<NpgsqlDataSource>()));
        // The standalone core: accounts and their sessions, communities and their members (0003_standalone.sql).
        services.TryAddSingleton(sp => new SupportAccountStore(sp.GetRequiredService<NpgsqlDataSource>()));
        services.TryAddSingleton(sp => new SupportCommunityStore(sp.GetRequiredService<NpgsqlDataSource>()));
        // Requests: bug reports, feature requests, feedback (0005_requests.sql).
        services.TryAddSingleton(sp => new AgentSupport.Core.Requests.SupportRequestStore(sp.GetRequiredService<NpgsqlDataSource>()));
        // The MCP door: connections, approvals, held replies, the agent action log (0006_mcp.sql).
        services.TryAddSingleton(sp => new AgentSupport.Core.Agents.SupportAgentStore(sp.GetRequiredService<NpgsqlDataSource>()));
        services.TryAddSingleton<StandaloneSettings>();
        services.TryAddSingleton<SupportSessions>();

        // The support token: its settings are resolved by the host before it runs (Program.cs).
        services.AddSingleton(sp => SupportTokenSettings.From(sp.GetRequiredService<IConfiguration>(), sp.GetRequiredService<IHostEnvironment>()));
        services.AddHttpClient(SupportJwks.HttpClientName, client =>
            {
                client.MaxResponseContentBufferSize = SupportJwks.MaxDocumentBytes;
                client.DefaultRequestHeaders.UserAgent.ParseAdd(SupportJwks.UserAgent);
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
        services.AddSingleton<SupportJwks>();
        services.AddSingleton<SupportTokenValidator>();
        services.AddSingleton(sp => new SupportRateLimiter(sp.GetRequiredService<TimeProvider>()));

        // The service callers' secrets, read once.
        services.AddSingleton(sp => new ServiceCallerSecrets(sp.GetRequiredService<IConfiguration>()));
        services.AddSingleton<BotApplicationSetting>();

        // The adapter: 5 s, no redirects, no proxy. The capability cache's rule is Support.Core's.
        services.AddHttpClient(TenantAdapterClient.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false });
        services.TryAddSingleton<TenantAdapterClient>();
        services.TryAddSingleton<ITenantAdapter>(sp => sp.GetRequiredService<TenantAdapterClient>());
        services.TryAddSingleton<ICapabilitySource>(sp => sp.GetRequiredService<TenantAdapterClient>());
        services.AddSingleton(sp => new StaffCapabilityResolver(sp.GetRequiredService<ICapabilitySource>(), sp.GetRequiredService<TimeProvider>()));
        services.AddSingleton<TenantCapabilities>();
        services.AddSingleton<PersonSettler>();

        // Support's bucket and the pipeline over it.
        services.TryAddSingleton<ISupportObjectStore>(sp => new S3SupportObjectStore(sp.GetRequiredService<IConfiguration>()));
        services.AddSingleton<AttachmentPipeline>();

        services.AddSingleton<SupportFanOut>();
        services.AddSingleton<TicketViews>();
        services.AddSingleton(sp => IntegratedTenantSettings.From(sp.GetRequiredService<IConfiguration>()));
        services.AddSingleton<WorkerTenants>();

        // Readiness (and the startup issuer write it carries).
        services.TryAddSingleton<ISupportReadinessProbe, SupportReadinessProbe>();
        services.AddSingleton<SupportReadiness>();
        services.AddHostedService<IssuerBootstrap>();

        // The staff stream's listener and the workers. Each is also a singleton, so a route can wake one (erasure) and a
        // test can run one pass.
        services.TryAddSingleton(StaffStreamTimings.Default);
        services.AddSingleton<SupportEventHub>();
        services.AddHostedService(sp => sp.GetRequiredService<SupportEventHub>());
        AddWorker<OutboxWorker>(services);
        AddWorker<StagingSweepWorker>(services);
        AddWorker<ErasureWorker>(services);
        return services;
    }

    private static void AddWorker<T>(IServiceCollection services) where T : PeriodicWorker
    {
        services.AddSingleton<T>();
        services.AddHostedService(sp => sp.GetRequiredService<T>());
    }

    /// <summary>The gates (person, then service: each acts on its own prefix only) and every route.</summary>
    public static WebApplication UseSupportApi(this WebApplication app)
    {
        app.UseUnhandledExceptionLogging();
        app.UseDatabaseRequired();
        app.UsePersonGate();
        app.UseServiceGate();
        app.MapHealthEndpoints();
        app.MapRequesterRoutes();
        app.MapStaffRoutes();
        app.MapRequestRoutes();
        app.MapPlatformRoutes();
        app.MapBotRoutes();
        app.MapMigratorRoutes();
        return app;
    }

    /// <summary>
    /// Without <c>DATABASE_URL</c> the engine's routes (the browser prefix and the service prefix) and the standalone core's
    /// (sign-in, the instance, its communities) answer 503
    /// <c>database_unavailable</c>; health, version, the about page and the demo serve as before.
    /// </summary>
    public static IApplicationBuilder UseDatabaseRequired(this IApplicationBuilder app)
    {
        var database = app.ApplicationServices.GetRequiredService<SupportDatabaseConnection>();
        if (database.IsConfigured) return app;
        return app.Use(async (context, next) =>
        {
            var path = context.Request.Path;
            if (path.StartsWithSegments(PersonGate.BrowserPrefix, StringComparison.OrdinalIgnoreCase)
                || path.StartsWithSegments(HelpdeskServicePaths.ServicePrefix, StringComparison.OrdinalIgnoreCase)
                || path.StartsWithSegments("/api/auth", StringComparison.OrdinalIgnoreCase)
                || path.StartsWithSegments("/api/instance", StringComparison.OrdinalIgnoreCase)
                || path.StartsWithSegments("/api/communities", StringComparison.OrdinalIgnoreCase))
            {
                await ApiResults.Error(StatusCodes.Status503ServiceUnavailable, HostCodes.DatabaseUnavailable).ExecuteAsync(context);
                return;
            }
            await next(context);
        });
    }

    /// <summary>Liveness (constant) and readiness (503 until the database answers with the tenant's issuer equal to ours).</summary>
    public static IEndpointRouteBuilder MapHealthEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/health", () => ApiResults.Ok(new HealthBody("ok")));
        app.MapGet("/api/health/ready", async (SupportReadiness readiness, CancellationToken ct) =>
            await readiness.IsReadyAsync().WaitAsync(ct)
                ? ApiResults.Ok(new HealthBody("ready"))
                : ApiResults.Ok(new HealthBody("unavailable"), StatusCodes.Status503ServiceUnavailable));
        return app;
    }

    public sealed record HealthBody(string Status);

    /// <summary>
    /// The host logs through the engine's own logger only (Microsoft.Extensions.Logging is cleared), so ASP.NET's own
    /// unhandled-exception line never appears: this logs the method and path — never a header — and answers 500.
    ///
    /// <para>A <see cref="BadHttpRequestException"/> with a 4xx status is the framework refusing what the caller sent (a
    /// query, route or header value that won't bind, such as <c>?limit=abc</c>; a body over a limit; a media type a route
    /// doesn't read): answered with that status, <c>bad_request</c> (<c>request_too_large</c> for a 413), logged at Info. It
    /// used to be a 500 and an Error line, and Error pages the alert feed. The binder throws these only where
    /// <c>RouteHandlerOptions.ThrowOnBadRequest</c> is on (Development).</para>
    /// </summary>
    public static IApplicationBuilder UseUnhandledExceptionLogging(this IApplicationBuilder app)
    {
        var logger = app.ApplicationServices.GetRequiredService<ILoggerFactory>().Create("AgentSupport.Api.Unhandled");
        return app.Use(async (context, next) =>
        {
            try
            {
                await next(context);
            }
            catch (BadHttpRequestException ex) when (ex.StatusCode is >= StatusCodes.Status400BadRequest and < StatusCodes.Status500InternalServerError
                                                       && !context.RequestAborted.IsCancellationRequested)
            {
                // The type and status only: the framework's sentence quotes what the caller sent.
                logger.Log(LogLevel.Info, $"Refused request on {context.Request.Method} {context.Request.Path} → {ex.StatusCode}: the framework couldn't read it");
                if (context.Response.HasStarted) throw;
                context.Response.Clear();
                await ApiResults.Error(ex.StatusCode,
                    ex.StatusCode == StatusCodes.Status413PayloadTooLarge ? HostCodes.RequestTooLarge : HostCodes.BadRequest).ExecuteAsync(context);
            }
            catch (Exception ex) when (!context.RequestAborted.IsCancellationRequested)
            {
                logger.Log(LogLevel.Error, ex, $"Unhandled exception on {context.Request.Method} {context.Request.Path}");
                if (context.Response.HasStarted) throw;
                context.Response.Clear();
                await ApiResults.Error(StatusCodes.Status500InternalServerError, HostCodes.InternalError).ExecuteAsync(context);
            }
        });
    }
}
