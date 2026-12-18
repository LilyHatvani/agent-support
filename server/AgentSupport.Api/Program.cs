using System.Reflection;
using AgentSupport.About;
using AgentSupport.Api.Auth;
using AgentSupport.Api.Hosting;
using AgentSupport.Api.Standalone;
using AgentSupport.Core;
using AgentSupport.Core.Logging;
using AgentSupport.Demo;
using Microsoft.Extensions.Logging;
using ILoggerFactory = AgentSupport.Core.Logging.ILoggerFactory;
using LogLevel = AgentSupport.Core.Logging.LogLevel;

// The service: health and version, the about page, the demo, and the ticket engine (docs/ROADMAP.md).
//
// The engine's configuration (.env.example lists every variable):
//   DATABASE_URL                                  the database; unset, the engine's routes answer 503 and the rest serves.
//                                                 Set, the schema is migrated here, before the service listens
//                                                 (SUPPORT_MIGRATE_AT_BOOT=false: an operator migrates out of band).
//   SUPPORT_TOKEN_ISSUER, SUPPORT_TOKEN_JWKS_URL  the trusted issuer; unset, no sign-in token is accepted.
//   SUPPORT_INTEGRATED_TENANT_KEY                 the integrated tenant (people and capabilities from the adapter).
//   SUPPORT_ADAPTER_URL, SUPPORT_ADAPTER_SECRET   the adapter; unset, staff routes answer 503.
//   SUPPORT_ATTACHMENTS_*                         the bucket; unset, uploads and downloads answer 503 storage_unavailable.
//   HELPDESK_{PLATFORM,BOT,IMPORTER}_SECRET       the service callers' secrets; unset, that caller is refused.
//   HELPDESK_BOT_APPLICATION_ID                   the bot's Discord application (the relay's only claimant).
var builder = WebApplication.CreateBuilder(args);

// The same image runs the Ticket Bot as its own service (AGENT_SUPPORT_ROLE=bot): the gateway session and the relay, talking
// to the desk over its private bot routes, with health and version only on its port. No database, no web desk here.
if (string.Equals(Environment.GetEnvironmentVariable("AGENT_SUPPORT_ROLE"), "bot", StringComparison.OrdinalIgnoreCase))
{
    BotRole.Run(builder);
    return;
}

// A platform that sets PORT (Railway) decides the port; otherwise ASPNETCORE_HTTP_PORTS (8080 in the image) does.
if (Environment.GetEnvironmentVariable("PORT") is { Length: > 0 } port)
{
    builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
}

// The default body limit: the largest a person or the bot sends (a captured Discord file); each gate caps its routes far
// lower, and the service gate lets an importer's file through on that one route.
builder.WebHost.ConfigureKestrel(kestrel => kestrel.Limits.MaxRequestBodySize = 52 * 1024 * 1024);

// The engine's own logging, to stdout. Microsoft.Extensions.Logging is cleared, so nothing logs a request's headers: the
// Authorization header carries a sign-in token, X-Helpdesk-Secret a caller's secret.
builder.Logging.ClearProviders();
builder.Services.AddSingleton<ILoggerFactory>(
    new ConsoleLoggerFactory(ConsoleLoggerFactory.LevelFrom(Environment.GetEnvironmentVariable, LogLevel.Info)));

builder.Services.AddDemo(builder.Configuration);
builder.Services.AddSupportApi();
builder.Services.AddStandaloneSignIn(builder.Configuration);

var app = builder.Build();

// A trusted issuer set wrong stops the host here, before anything has started.
_ = app.Services.GetRequiredService<SupportTokenSettings>();
var startup = app.Services.GetRequiredService<ILoggerFactory>().Create("AgentSupport");
var database = app.Services.GetRequiredService<SupportDatabaseConnection>();
if (database.IsConfigured
    && !string.Equals(app.Configuration["SUPPORT_MIGRATE_AT_BOOT"], "false", StringComparison.OrdinalIgnoreCase))
{
    // A failed script is logged by name and stops the host: it never starts on a half-migrated schema (each script is
    // one transaction).
    await BootMigration.RunAsync(database.OwnerConnectionString, startup);
}
var callers = app.Services.GetRequiredService<ServiceCallerSecrets>().Configured;
startup.Log(LogLevel.Info,
    $"Database {(database.IsConfigured ? "configured" : "not configured")}; trusted issuer {(app.Services.GetRequiredService<SupportTokenSettings>().IsConfigured ? "configured" : "not configured")}; service callers configured: [{string.Join(", ", callers)}].");

// The demo's guard comes first, so it covers every route, mapped or not (docs/specs/demo.md).
app.UseDemoGuard();
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = ctx => ctx.Context.Response.Headers.XContentTypeOptions = "nosniff",
});

// The engine: its gates act on their own prefixes only (/api/helpdesk, the internal service prefix).
app.UseSupportApi();
// The standalone core: sign-in and setup, the instance's communities, and the console (docs/ROADMAP.md AS3).
app.MapStandaloneSignIn();
app.MapCommunityRoutes();
app.MapConsolePages();

app.MapGet("/healthz", () => TypedResults.Ok(new HealthResponse("ok")));
app.MapGet("/version", () => TypedResults.Ok(new VersionResponse(BuildInfo.Version, BuildInfo.Commit)));
app.MapGet("/robots.txt", () => Results.Text("User-agent: *\nDisallow: /demo\n", "text/plain"));
AboutPage.Map(app);
app.MapDemoSessions();
app.MapDemoPages();

app.Run();

internal sealed record HealthResponse(string Status);

/// <summary>The build's version, and the commit it was built from (null when the build wasn't told).</summary>
internal sealed record VersionResponse(string Version, string? Commit);

internal static class BuildInfo
{
    /// <summary>The informational version Directory.Build.props stamps: a release's tag version (0.1.0-dev otherwise), plus +commit.</summary>
    public static string Version { get; } =
        typeof(BuildInfo).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
        ?? "unknown";

    /// <summary>The commit after the version's '+', which the image build passes as BUILD_SHA.</summary>
    public static string? Commit { get; } =
        Version.IndexOf('+') is var plus and >= 0 && plus < Version.Length - 1 ? Version[(plus + 1)..] : null;
}

/// <summary>Visible to WebApplicationFactory in the tests.</summary>
public partial class Program;

/// <summary>The bot role's host: health, version, and the Ticket Bot as a hosted service, logging through the engine's logger.</summary>
internal static class BotRole
{
    public static void Run(WebApplicationBuilder builder)
    {
        if (Environment.GetEnvironmentVariable("PORT") is { Length: > 0 } port) builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
        builder.Logging.ClearProviders();
        var loggers = new ConsoleLoggerFactory(ConsoleLoggerFactory.LevelFrom(Environment.GetEnvironmentVariable, LogLevel.Info));
        builder.Services.AddSingleton<ILoggerFactory>(loggers);
        builder.Services.AddSingleton<AgentSupport.Discord.IBotLog>(new BotLog(loggers.Create("AgentSupport.Bot")));
        builder.Services.AddSingleton(sp => new AgentSupport.Discord.TicketBotSettings(sp.GetRequiredService<IConfiguration>()));
        builder.Services.AddHostedService<AgentSupport.Discord.TicketBotHost>();
        var app = builder.Build();
        app.MapGet("/healthz", () => TypedResults.Ok(new HealthResponse("ok")));
        app.MapGet("/version", () => TypedResults.Ok(new VersionResponse(BuildInfo.Version, BuildInfo.Commit)));
        app.Run();
    }

    private sealed class BotLog(AgentSupport.Core.Logging.ILogger logger) : AgentSupport.Discord.IBotLog
    {
        public void Info(string message) => logger.Log(LogLevel.Info, message);
        public void Warning(string message, Exception? exception = null)
        {
            if (exception is null) logger.Log(LogLevel.Warning, message);
            else logger.Log(LogLevel.Warning, exception, message);
        }
        public void Error(string message, Exception? exception = null)
        {
            if (exception is null) logger.Log(LogLevel.Error, message);
            else logger.Log(LogLevel.Error, exception, message);
        }
    }
}
