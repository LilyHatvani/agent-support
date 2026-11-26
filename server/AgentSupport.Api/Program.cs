using System.Reflection;

var builder = WebApplication.CreateBuilder(args);

// A platform that sets PORT (Railway) decides the port; otherwise ASPNETCORE_HTTP_PORTS (8080 in the image) does.
if (Environment.GetEnvironmentVariable("PORT") is { Length: > 0 } port)
{
    builder.WebHost.UseUrls($"http://0.0.0.0:{port}");
}

var app = builder.Build();

// AS0: the service answers health and version only. The ticket engine arrives in AS1 (docs/ROADMAP.md).
app.MapGet("/healthz", () => TypedResults.Ok(new HealthResponse("ok")));
app.MapGet("/version", () => TypedResults.Ok(new VersionResponse(BuildInfo.Version, BuildInfo.Commit)));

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
