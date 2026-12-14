using System.Net;
using System.Text;
using System.Text.Json;
using AgentSupport.Api.Hosting;
using AgentSupport.Api.Http;
using AgentSupport.Api.Tests.Support;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Xunit;
using ILoggerFactory = AgentSupport.Core.Logging.ILoggerFactory;

namespace AgentSupport.Api.Tests;

/// <summary>
/// A request the framework refuses for what the caller sent is answered with its own 4xx in the API's error shape and
/// logged at Info; anything else that escapes stays a 500 and an Error. <see cref="SupportApiComposition.UseUnhandledExceptionLogging"/> used to answer every one 500
/// with an Error line, and Error pages the alert feed. The host's real middleware, the service log captured.
///
/// <para>Two of these reach a deployed host: a body over the server's limit (Kestrel refuses it while a handler reads it,
/// 413), and anything not 4xx. A value outside the body that won't bind (<c>?limit=Mira</c> on an <c>int limit</c>) is
/// thrown only where <c>ThrowOnBadRequest</c> is on, Development; deployed, the binder answers it itself
/// (<see cref="The_real_host_in_Production_leaves_ThrowOnBadRequest_off"/>).</para>
/// </summary>
public sealed class RefusedRequestLoggingTests
{
    [Fact]
    public async Task A_query_value_that_wont_bind_is_a_400_bad_request_logged_at_info()
    {
        await using var host = await ProbeHost.StartAsync();

        using var response = await host.Client.GetAsync("/api/probe?limit=Mira", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(HostCodes.BadRequest, await CodeOf(response));
        var line = Assert.Single(host.Logs.Lines);
        Assert.StartsWith("Info ", line, StringComparison.Ordinal);
        Assert.Contains("400", line, StringComparison.Ordinal);
        Assert.DoesNotContain("Mira", line, StringComparison.Ordinal);
    }

    /// <summary>
    /// What a deployed host meets: a handler reading a body past Kestrel's limit. Real Kestrel on a loopback port (the
    /// in-memory test server has no request-size limit), so the refusal is the server's own.
    /// </summary>
    [Fact]
    public async Task A_body_over_the_servers_limit_is_a_413_request_too_large_logged_at_info()
    {
        await using var host = await ProbeHost.StartAsync(kestrel: true);

        using var content = new ByteArrayContent(Encoding.UTF8.GetBytes(new string('M', 4096)));
        using var response = await host.Client.PostAsync("/api/body", content, TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, response.StatusCode);
        Assert.Equal(HostCodes.RequestTooLarge, await CodeOf(response));
        var line = Assert.Single(host.Logs.Lines);
        Assert.StartsWith("Info ", line, StringComparison.Ordinal);
        Assert.Contains("413", line, StringComparison.Ordinal);
    }

    /// <summary>The arm is the 4xx's: a BadHttpRequestException claiming a server status is ours, a 500 and an Error.</summary>
    [Fact]
    public async Task A_bad_request_exception_with_a_5xx_status_is_a_500_and_an_error()
    {
        await using var host = await ProbeHost.StartAsync();

        using var response = await host.Client.GetAsync("/api/server-refused", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal(HostCodes.InternalError, await CodeOf(response));
        Assert.Contains(host.Logs.Lines, line => line.StartsWith("Error ", StringComparison.Ordinal));
        Assert.DoesNotContain(host.Logs.Lines, line => line.StartsWith("Info ", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_handler_that_throws_is_still_a_500_and_an_error()
    {
        await using var host = await ProbeHost.StartAsync();

        using var response = await host.Client.GetAsync("/api/boom", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.Equal(HostCodes.InternalError, await CodeOf(response));
        Assert.Contains(host.Logs.Lines, line => line.StartsWith("Error ", StringComparison.Ordinal));
    }

    /// <summary>
    /// The premise under the binder rule: the real host, composed from its own <c>Program.cs</c> in Production, leaves
    /// <c>ThrowOnBadRequest</c> off. No database: the hosted workers and listener are removed, as <c>SupportApiFactory</c>
    /// removes them, and the SUPPORT_DB_* settings name a closed loopback port the pool is built for and never opens.
    /// </summary>
    [Fact]
    public async Task The_real_host_in_Production_leaves_ThrowOnBadRequest_off()
    {
        await using var factory = new ProductionSupportApiWithoutDatabase();

        Assert.False(factory.Services.GetRequiredService<IOptions<RouteHandlerOptions>>().Value.ThrowOnBadRequest);
    }

    private sealed class ProductionSupportApiWithoutDatabase : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment(Environments.Production);
            builder.UseSetting(SupportDatabaseConnection.UrlVariable, "postgres://never_opened:never_opened@127.0.0.1:1/never_opened");
            builder.UseSetting("SUPPORT_MIGRATE_AT_BOOT", "false");
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IHostedService>();
                services.AddSingleton<ILoggerFactory>(new CapturingLoggerFactory());
            });
        }
    }

    private static async Task<string?> CodeOf(HttpResponseMessage response)
    {
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        return body.RootElement.GetProperty("code").GetString();
    }

    private sealed class ProbeHost : IAsyncDisposable
    {
        /// <summary>The Kestrel host's body limit: far under the 4 KB the over-the-limit test sends.</summary>
        private const long BodyLimit = 64;

        private readonly WebApplication _app;

        private ProbeHost(WebApplication app, HttpClient client, CapturingLoggerFactory logs)
        {
            _app = app;
            Client = client;
            Logs = logs;
        }

        public HttpClient Client { get; }

        public CapturingLoggerFactory Logs { get; }

        public static async Task<ProbeHost> StartAsync(bool kestrel = false)
        {
            var logs = new CapturingLoggerFactory();
            var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { EnvironmentName = Environments.Production });
            if (kestrel)
            {
                builder.WebHost.UseUrls("http://127.0.0.1:0");
                builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = BodyLimit);
            }
            else
            {
                builder.WebHost.UseTestServer();
            }
            builder.Services.AddRouting();
            builder.Services.AddSingleton<ILoggerFactory>(logs);
            // What Development turns on: the binder throws its refusal instead of answering it.
            builder.Services.Configure<RouteHandlerOptions>(options => options.ThrowOnBadRequest = true);

            var app = builder.Build();
            app.UseUnhandledExceptionLogging();
            app.MapGet("/api/probe", (int limit) => Results.Ok(limit));
            app.MapPost("/api/body", async (HttpContext context) =>
            {
                await context.Request.Body.CopyToAsync(Stream.Null, context.RequestAborted);
                return Results.Ok();
            });
            app.MapGet("/api/server-refused", IResult () => throw new BadHttpRequestException("x", StatusCodes.Status500InternalServerError));
            app.MapGet("/api/boom", IResult () => throw new InvalidOperationException("the cache was in a bad state"));
            await app.StartAsync(TestContext.Current.CancellationToken);

            var client = kestrel ? new HttpClient { BaseAddress = new Uri(app.Urls.First()) } : app.GetTestClient();
            return new ProbeHost(app, client, logs);
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            await _app.StopAsync();
            await _app.DisposeAsync();
        }
    }
}
