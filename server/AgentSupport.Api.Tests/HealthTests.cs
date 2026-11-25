using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Xunit;

namespace AgentSupport.Api.Tests;

public sealed class HealthTests(WebApplicationFactory<Program> factory) : IClassFixture<WebApplicationFactory<Program>>
{
    [Fact]
    public async Task Healthz_answers_ok()
    {
        using var client = factory.CreateClient();

        var response = await client.GetAsync("/healthz", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<Health>(TestContext.Current.CancellationToken);
        Assert.Equal("ok", body?.Status);
    }

    [Fact]
    public async Task Version_names_the_build()
    {
        using var client = factory.CreateClient();

        var body = await client.GetFromJsonAsync<VersionBody>("/version", TestContext.Current.CancellationToken);

        // The shape, not a number: where the version comes from (the build, a release tag) is decided once, elsewhere.
        // Semver core, an optional pre-release (-dev locally), then '+' and the commit when the build knows one (the
        // SDK adds git's HEAD; the image build passes BUILD_SHA).
        Assert.Matches(@"^\d+\.\d+\.\d+(-[0-9A-Za-z-]+(\.[0-9A-Za-z-]+)*)?(\+[0-9a-f]{7,40})?$", body?.Version);
        // The commit is whatever follows the version's '+', or absent when the build wasn't told one.
        var plus = body!.Version.IndexOf('+');
        Assert.Equal(plus >= 0 ? body.Version[(plus + 1)..] : null, body.Commit);
    }

    private sealed record Health(string Status);

    private sealed record VersionBody(string Version, string? Commit);
}
