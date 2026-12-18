using System.Diagnostics;
using System.Net;
using AgentSupport.Api.Hosting;
using AgentSupport.Core.Logging;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace AgentSupport.Api.Tests.Hosting;

/// <summary>
/// The engine's readiness: an answer in time for every caller whatever the probe does, and never ready without a database,
/// since then every engine route answers 503.
/// </summary>
public sealed class SupportReadinessTests(WebApplicationFactory<Program> factory) : IClassFixture<WebApplicationFactory<Program>>
{
    private sealed class Probe(Func<CancellationToken, Task<bool>> answer) : ISupportReadinessProbe
    {
        private int _asked;

        public int Asked => Volatile.Read(ref _asked);

        public Task<bool> ProbeAsync(CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _asked);
            return answer(cancellationToken);
        }
    }

    private static SupportDatabaseConnection Database(string? url) => new(new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { [SupportDatabaseConnection.UrlVariable] = url })
        .Build());

    private static SupportReadiness Readiness(string? url, ISupportReadinessProbe probe) =>
        new(Database(url), probe, TimeProvider.System, new ConsoleLoggerFactory(LogLevel.Fatal));

    [Fact]
    public async Task Without_a_database_it_is_never_ready_and_asks_nothing()
    {
        var probe = new Probe(_ => Task.FromResult(true));

        Assert.False(await Readiness(null, probe).IsReadyAsync());
        Assert.False(await Readiness("  ", probe).IsReadyAsync());
        Assert.Equal(0, probe.Asked);
    }

    [Fact]
    public async Task A_probe_that_blocks_its_thread_still_gets_every_caller_a_no_within_the_deadline()
    {
        using var release = new ManualResetEventSlim();
        var readiness = Readiness("postgres://u:p@localhost:5432/support", new Probe(_ => { release.Wait(); return Task.FromResult(true); }));
        try
        {
            var started = Stopwatch.GetTimestamp();
            var answers = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => readiness.IsReadyAsync()))
                .WaitAsync(TimeSpan.FromSeconds(20), TestContext.Current.CancellationToken);

            Assert.All(answers, ready => Assert.False(ready));
            Assert.True(Stopwatch.GetElapsedTime(started) < SupportReadiness.Deadline + TimeSpan.FromSeconds(2));
        }
        finally
        {
            release.Set();
        }
    }

    [Fact]
    public async Task A_host_without_a_database_answers_readiness_503_and_health_200()
    {
        using var host = factory.WithWebHostBuilder(b => b.UseSetting(SupportDatabaseConnection.UrlVariable, ""));
        using var client = host.CreateClient();

        Assert.Equal(HttpStatusCode.ServiceUnavailable, (await client.GetAsync("/api/health/ready", TestContext.Current.CancellationToken)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/healthz", TestContext.Current.CancellationToken)).StatusCode);
    }
}
