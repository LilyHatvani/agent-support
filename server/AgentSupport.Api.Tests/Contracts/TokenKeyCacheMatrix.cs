using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using AgentSupport.Core.Logging;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Tokens;
using Xunit;
using ILogger = AgentSupport.Core.Logging.ILogger;
using ILoggerFactory = AgentSupport.Core.Logging.ILoggerFactory;

namespace AgentSupport.Api.Tests.Contracts;

// The behavioural matrix for the support-token key cache (SupportJwks with its validator). It started in the platform the
// engine was imported from, where one file pinned the same contract on two hosts' key caches; this copy binds the one
// host here through a TokenKeyCacheHost (SupportJwksMatrixTests). Nothing in it names the host, so a second key cache
// can derive from it too.

/// <summary>The cache's timing and transport rules, as a host documents them and as it declares them in code.</summary>
public sealed record TokenKeyCacheRules(
    string HttpClientName,
    string UserAgent,
    TimeSpan FreshFor,
    TimeSpan MinFetchSpacing,
    TimeSpan UsableFor,
    int MaxDocumentBytes);

/// <summary>One host under the matrix: how to compose it, reach its cache and validator, and mint a token it accepts.</summary>
public abstract class TokenKeyCacheHost
{
    /// <summary>Every key cache's key-fetch client name. Each host's must be its own, so no named-client setup can merge.</summary>
    public static readonly IReadOnlySet<string> EveryFamilysClientName =
        new HashSet<string>(StringComparer.Ordinal) { "support-token-jwks" };

    /// <summary>The rules as the host's documentation states them (its class remarks and spec), typed in by hand.</summary>
    public abstract TokenKeyCacheRules Documented { get; }

    /// <summary>The rules as the host's code declares them (its public constants).</summary>
    public abstract TokenKeyCacheRules Declared { get; }

    /// <summary>The configuration variable naming the JWKS URL.</summary>
    public abstract string JwksUrlVariable { get; }

    /// <summary>Any other configuration the host needs before it trusts an issuer (its issuer variable, say).</summary>
    public virtual IReadOnlyDictionary<string, string?> OtherConfiguration { get; } = new Dictionary<string, string?>();

    /// <summary>The types that hold the cache's state (the cache and the validator): checked for process-wide state.</summary>
    public abstract IReadOnlyList<Type> StatefulTypes { get; }

    /// <summary>The host's own composition (its <c>Add…Api()</c>), exactly as Program.cs calls it.</summary>
    public abstract void Compose(IServiceCollection services);

    public abstract ValueTask<SecurityKey?> FindAsync(IServiceProvider services, string kid, CancellationToken cancellationToken);

    /// <summary>The validator's verdict on an Authorization header value: null when accepted, else the refusal reason.</summary>
    public abstract Task<string?> ValidateAsync(IServiceProvider services, string? authorization, CancellationToken cancellationToken);

    /// <summary>The payload of a token this host accepts, issued at <paramref name="now"/>.</summary>
    public abstract JsonObject ValidClaims(IServiceProvider services, DateTimeOffset now);
}

/// <summary>
/// A host composed for one test: its real services over a stubbed key issuer, a clock the test moves, and captured logs.
/// Two rigs are two hosts: they share nothing but the process.
/// </summary>
public sealed class KeyCacheRig : IDisposable
{
    public const string DefaultJwksUrl = "https://account.matrix.test/keys/jwks";

    private readonly TokenKeyCacheHost _host;
    private readonly ServiceProvider _services;

    public KeyCacheRig(TokenKeyCacheHost host, string jwksUrl = DefaultJwksUrl, bool stubTransport = true)
    {
        _host = host;
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder()
            .AddInMemoryCollection(host.OtherConfiguration)
            .AddInMemoryCollection(new Dictionary<string, string?> { [host.JwksUrlVariable] = jwksUrl })
            .Build());
        services.AddSingleton<IHostEnvironment>(new ProductionEnvironment());
        services.AddSingleton<TimeProvider>(Clock);
        services.AddSingleton<ILoggerFactory>(Logs);
        host.Compose(services);
        // The host's own registrations come first; these replace the clock and logs whatever it registered.
        services.AddSingleton<TimeProvider>(Clock);
        services.AddSingleton<ILoggerFactory>(Logs);
        if (stubTransport)
            services.AddHttpClient(host.Documented.HttpClientName).ConfigurePrimaryHttpMessageHandler(() => Issuer);
        _services = services.BuildServiceProvider();
    }

    public KeyIssuerStub Issuer { get; } = new();
    public MatrixClock Clock { get; } = new(new DateTimeOffset(2026, 12, 15, 2, 0, 0, TimeSpan.Zero));
    public MatrixLogs Logs { get; } = new();
    public IServiceProvider Services => _services;

    public ValueTask<SecurityKey?> FindAsync(string kid, CancellationToken cancellationToken = default) =>
        _host.FindAsync(_services, kid, cancellationToken);

    public Task<string?> ValidateAsync(string? authorization, CancellationToken cancellationToken = default) =>
        _host.ValidateAsync(_services, authorization, cancellationToken);

    /// <summary>"Bearer &lt;jws&gt;" for a token this host would accept, signed by <paramref name="key"/>.</summary>
    public string BearerFor(MatrixKey key) =>
        "Bearer " + key.Sign(
            new JsonObject { ["alg"] = "ES256", ["kid"] = key.Kid, ["typ"] = "at+jwt" },
            _host.ValidClaims(_services, Clock.GetUtcNow()));

    public void Dispose() => _services.Dispose();

    private sealed class ProductionEnvironment : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = Environments.Production;
        public string ApplicationName { get; set; } = "TokenKeyCacheMatrix";
        public string ContentRootPath { get; set; } = AppContext.BaseDirectory;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}

/// <summary>The matrix itself: every row runs once per host suite that derives from it.</summary>
public abstract class TokenKeyCacheMatrix(TokenKeyCacheHost host)
{
    private static readonly TimeSpan Second = TimeSpan.FromSeconds(1);
    private static CancellationToken Test => TestContext.Current.CancellationToken;

    private TokenKeyCacheRules Rules => host.Documented;

    private KeyCacheRig NewRig(string jwksUrl = KeyCacheRig.DefaultJwksUrl) => new(host, jwksUrl);

    // ---- the rules and the wiring --------------------------------------------------------------------------------------

    [Fact]
    public void The_declared_rules_are_the_documented_rules_and_the_client_name_is_this_hosts_own()
    {
        Assert.Equal(host.Documented, host.Declared);
        Assert.Contains(host.Declared.HttpClientName, TokenKeyCacheHost.EveryFamilysClientName);
        Assert.True(host.Documented.UsableFor > host.Documented.FreshFor, "a stale set must outlive the fresh window");
        Assert.True(host.Documented.MinFetchSpacing < host.Documented.FreshFor, "a rotation must be picked up inside the fresh window");
    }

    [Fact]
    public void The_hosts_own_key_client_follows_no_redirect_buffers_at_most_the_bound_and_names_itself()
    {
        using var rig = new KeyCacheRig(host, stubTransport: false);

        using var client = rig.Services.GetRequiredService<IHttpClientFactory>().CreateClient(Rules.HttpClientName);
        Assert.Equal(Rules.MaxDocumentBytes, client.MaxResponseContentBufferSize);
        Assert.Equal(Rules.UserAgent, client.DefaultRequestHeaders.UserAgent.ToString());

        HttpMessageHandler handler = rig.Services.GetRequiredService<IHttpMessageHandlerFactory>().CreateHandler(Rules.HttpClientName);
        while (handler is DelegatingHandler delegating) handler = delegating.InnerHandler!;
        Assert.False(Assert.IsType<SocketsHttpHandler>(handler).AllowAutoRedirect);
    }

    [Fact]
    public async Task Every_fetch_goes_to_the_configured_url_and_names_the_host()
    {
        using var rig = NewRig("https://keys.matrix.test/where/configured");
        using var key = new MatrixKey("k1");
        rig.Issuer.Serve(key);

        Assert.NotNull(await rig.FindAsync("k1", Test));

        Assert.Equal("https://keys.matrix.test/where/configured", rig.Issuer.LastUri?.ToString());
        Assert.Equal(Rules.UserAgent, rig.Issuer.LastUserAgent);
    }

    // ---- freshness, rotation, spacing ----------------------------------------------------------------------------------

    [Fact]
    public async Task A_fresh_set_answers_without_a_fetch_and_a_stale_one_is_refreshed_once_due()
    {
        using var rig = NewRig();
        using var key = new MatrixKey("k1");
        rig.Issuer.Serve(key);

        Assert.NotNull(await rig.FindAsync("k1", Test));
        rig.Clock.Advance(Rules.FreshFor - Second);
        Assert.NotNull(await rig.FindAsync("k1", Test));
        Assert.Equal(1, rig.Issuer.Fetches);

        rig.Clock.Advance(2 * Second); // past fresh, inside usable
        Assert.NotNull(await rig.FindAsync("k1", Test));
        Assert.Equal(2, rig.Issuer.Fetches);
    }

    [Fact]
    public async Task An_unknown_kid_refetches_at_most_once_per_spacing_and_a_rotated_key_is_picked_up()
    {
        using var rig = NewRig();
        using var old = new MatrixKey("old");
        using var rotated = new MatrixKey("rotated");
        rig.Issuer.Serve(old);
        Assert.NotNull(await rig.FindAsync("old", Test));

        rig.Issuer.Serve(old, rotated);
        // A flood of tokens naming kids the set lacks, inside the spacing: the issuer sees none of them.
        for (var i = 0; i < 25; i++)
            Assert.Null(await rig.FindAsync($"made-up-{i}", Test));
        Assert.Null(await rig.FindAsync("rotated", Test));
        Assert.Equal(1, rig.Issuer.Fetches);

        rig.Clock.Advance(Rules.MinFetchSpacing);
        Assert.NotNull(await rig.FindAsync("rotated", Test));
        Assert.Equal(2, rig.Issuer.Fetches);
        Assert.NotNull(await rig.FindAsync("old", Test)); // the fetch that brought the new key kept the old one
        Assert.Equal(2, rig.Issuer.Fetches);
    }

    [Fact]
    public async Task A_key_removed_from_the_set_stops_verifying_when_the_set_is_refreshed()
    {
        using var rig = NewRig();
        using var old = new MatrixKey("old");
        using var successor = new MatrixKey("successor");
        rig.Issuer.Serve(old);
        Assert.Null(await rig.ValidateAsync(rig.BearerFor(old), Test));

        rig.Issuer.Serve(successor);
        rig.Clock.Advance(Rules.FreshFor - Second);
        Assert.Null(await rig.ValidateAsync(rig.BearerFor(old), Test)); // still cached

        rig.Clock.Advance(2 * Second);
        Assert.NotNull(await rig.ValidateAsync(rig.BearerFor(old), Test));
        Assert.Null(await rig.ValidateAsync(rig.BearerFor(successor), Test));
    }

    [Fact]
    public async Task A_wall_clock_step_neither_stalls_a_rotation_nor_stretches_the_sets_life()
    {
        using var rig = NewRig();
        using var old = new MatrixKey("old");
        using var rotated = new MatrixKey("rotated");
        rig.Issuer.Serve(old);
        Assert.NotNull(await rig.FindAsync("old", Test));

        rig.Clock.StepWallClock(TimeSpan.FromHours(-3));
        rig.Issuer.Serve(rotated);
        rig.Clock.Advance(Rules.MinFetchSpacing);
        Assert.NotNull(await rig.FindAsync("rotated", Test));
        Assert.Equal(2, rig.Issuer.Fetches);

        rig.Issuer.Fail(HttpStatusCode.ServiceUnavailable);
        rig.Clock.StepWallClock(TimeSpan.FromHours(-3));
        rig.Clock.Advance(Rules.UsableFor + Second);
        Assert.Null(await rig.FindAsync("rotated", Test));
    }

    // ---- concurrency ---------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Concurrent_cold_reads_share_one_fetch_and_all_get_the_key()
    {
        using var rig = NewRig();
        using var key = new MatrixKey("k1");
        rig.Issuer.Serve(key);
        var release = rig.Issuer.Hold();

        var readers = Enumerable.Range(0, 20).Select(_ => rig.FindAsync("k1", Test).AsTask()).ToArray();
        await rig.Issuer.WaitForFetchesAsync(1);
        await Task.Delay(100, Test);
        Assert.All(readers, reader => Assert.False(reader.IsCompleted)); // every reader waits for the one fetch

        release.SetResult();
        var keys = await Task.WhenAll(readers);

        Assert.All(keys, Assert.NotNull);
        Assert.Equal(1, rig.Issuer.Fetches);
    }

    [Fact]
    public async Task Requests_for_a_rotated_kid_arriving_during_its_fetch_wait_for_it_and_get_in()
    {
        using var rig = NewRig();
        using var old = new MatrixKey("old");
        using var rotated = new MatrixKey("rotated");
        rig.Issuer.Serve(old);
        Assert.NotNull(await rig.FindAsync("old", Test));

        rig.Clock.Advance(Rules.MinFetchSpacing);
        rig.Issuer.Serve(old, rotated);
        var release = rig.Issuer.Hold();
        var readers = Enumerable.Range(0, 10).Select(_ => rig.FindAsync("rotated", Test).AsTask()).ToArray();
        await rig.Issuer.WaitForFetchesAsync(2);
        release.SetResult();

        Assert.All(await Task.WhenAll(readers), Assert.NotNull);
        Assert.Equal(2, rig.Issuer.Fetches);
    }

    [Fact]
    public async Task While_a_slow_refresh_runs_a_request_whose_key_is_still_held_does_not_wait_for_it()
    {
        using var rig = NewRig();
        using var key = new MatrixKey("k1");
        rig.Issuer.Serve(key);
        Assert.NotNull(await rig.FindAsync("k1", Test));

        rig.Clock.Advance(Rules.FreshFor + Second);
        var release = rig.Issuer.Hold();
        var refresher = rig.FindAsync("k1", Test).AsTask();
        await rig.Issuer.WaitForFetchesAsync(2);

        var waited = Stopwatch.StartNew();
        Assert.NotNull(await rig.FindAsync("k1", Test));
        Assert.True(waited.Elapsed < TimeSpan.FromSeconds(1), $"a held key waited {waited.Elapsed} for someone else's refresh");

        release.SetResult();
        Assert.NotNull(await refresher);
        Assert.Equal(2, rig.Issuer.Fetches);
    }

    // ---- cancellation --------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_waiting_caller_that_hangs_up_is_cancelled_alone_and_the_fetch_still_fills_the_cache()
    {
        using var rig = NewRig();
        using var key = new MatrixKey("k1");
        rig.Issuer.Serve(key);
        var release = rig.Issuer.Hold();

        using var fetcherHangsUp = new CancellationTokenSource();
        var fetcher = rig.FindAsync("k1", fetcherHangsUp.Token).AsTask();
        await rig.Issuer.WaitForFetchesAsync(1);

        using var waiterHangsUp = new CancellationTokenSource();
        var waiter = rig.FindAsync("k1", waiterHangsUp.Token).AsTask();
        var validation = rig.ValidateAsync(rig.BearerFor(key), waiterHangsUp.Token);
        await Task.Delay(50, Test);
        await waiterHangsUp.CancelAsync();
        await fetcherHangsUp.CancelAsync(); // the fetch is not the caller's: hanging up must not cancel it

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiter);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => validation); // the validator passes the hang-up on, it doesn't refuse
        Assert.False(rig.Issuer.LastFetchCancelled);

        release.SetResult();
        Assert.NotNull(await fetcher); // it held the fetch, so it gets its answer
        Assert.NotNull(await rig.FindAsync("k1", Test));
        Assert.Equal(1, rig.Issuer.Fetches);
        Assert.False(rig.Issuer.LastFetchCancelled);
    }

    // ---- outage and stale data -----------------------------------------------------------------------------------------

    [Fact]
    public async Task During_an_outage_the_last_good_set_serves_until_usable_runs_out_then_tokens_are_refused_and_it_recovers()
    {
        using var rig = NewRig();
        using var key = new MatrixKey("k1");
        rig.Issuer.Serve(key);
        Assert.Null(await rig.ValidateAsync(rig.BearerFor(key), Test));

        rig.Issuer.Fail(HttpStatusCode.ServiceUnavailable);
        rig.Clock.Advance(Rules.FreshFor + Second);
        Assert.Null(await rig.ValidateAsync(rig.BearerFor(key), Test)); // stale but usable: served
        Assert.Equal(2, rig.Issuer.Fetches);

        rig.Clock.Advance(Rules.UsableFor - Rules.FreshFor - 2 * Second);
        Assert.Null(await rig.ValidateAsync(rig.BearerFor(key), Test));

        rig.Clock.Advance(2 * Second); // past usable
        var refusal = await rig.ValidateAsync(rig.BearerFor(key), Test);
        Assert.NotNull(refusal);
        Assert.Null(await rig.FindAsync("k1", Test));

        rig.Issuer.Serve(key); // the issuer is back
        rig.Clock.Advance(Rules.MinFetchSpacing);
        Assert.Null(await rig.ValidateAsync(rig.BearerFor(key), Test));
    }

    [Fact]
    public async Task A_hung_issuer_costs_one_bounded_fetch_then_answers_fast_until_the_spacing_passes()
    {
        using var rig = NewRig();
        rig.Issuer.HangForever();

        var waited = Stopwatch.StartNew();
        Assert.Null(await rig.FindAsync("k1", Test));
        Assert.True(waited.Elapsed < TimeSpan.FromSeconds(15), $"a hung issuer held the request {waited.Elapsed}");
        Assert.True(rig.Issuer.LastFetchCancelled, "the fetch should end by its own deadline");

        waited.Restart();
        Assert.Null(await rig.FindAsync("k1", Test));
        Assert.True(waited.Elapsed < TimeSpan.FromSeconds(1));
        Assert.Equal(1, rig.Issuer.Fetches);
    }

    public static TheoryData<string> HostileAnswers() =>
    [
        "status-500", "status-302", "empty-body", "html", "not-a-key-set", "keys-not-an-array", "keys-of-numbers",
        "keys-of-nulls", "kid-a-number", "truncated-json", "too-deep", "oversized", "cut-short", "unknown-charset",
    ];

    [Theory]
    [MemberData(nameof(HostileAnswers))]
    public async Task A_hostile_answer_is_a_failed_fetch_that_keeps_the_last_good_keys_and_never_throws(string answer)
    {
        using var rig = NewRig();
        using var key = new MatrixKey("k1");
        rig.Issuer.Serve(key);
        Assert.NotNull(await rig.FindAsync("k1", Test));

        rig.Issuer.Answer(answer, key);
        rig.Clock.Advance(Rules.FreshFor + Second);
        Assert.NotNull(await rig.FindAsync("k1", Test));
        Assert.Null(await rig.ValidateAsync(rig.BearerFor(key), Test));
        Assert.Equal(2, rig.Issuer.Fetches);
        Assert.Contains(rig.Logs.Lines, line => line.StartsWith("Warning", StringComparison.Ordinal)
            && line.Contains(KeyCacheRig.DefaultJwksUrl, StringComparison.Ordinal)
            && line.Contains("keeping the previous keys", StringComparison.Ordinal)); // the failed-fetch warning, not "holds no key"

        // The same answer on a cold start: no key, a refusal, no exception.
        using var cold = NewRig();
        cold.Issuer.Answer(answer, key);
        Assert.Null(await cold.FindAsync("k1", Test));
        Assert.NotNull(await cold.ValidateAsync(cold.BearerFor(key), Test));
    }

    public static TheoryData<string> RealSetsWithNoKeptKey() => ["empty", "objects-without-kty", "rsa-only"];

    /// <summary>
    /// A real key set replaces the keys even when it holds none this cache keeps: an issuer without a key, or JWKs the cache
    /// ignores (RFC 7517 §5: a JWK with an unknown or missing kty is ignored). Every token is then refused until it does.
    /// </summary>
    [Theory]
    [MemberData(nameof(RealSetsWithNoKeptKey))]
    public async Task A_real_set_with_no_key_this_cache_keeps_replaces_the_keys(string shape)
    {
        using var rig = NewRig();
        using var key = new MatrixKey("k1");
        rig.Issuer.Serve(key);
        Assert.NotNull(await rig.FindAsync("k1", Test));

        rig.Issuer.Document = shape switch
        {
            "empty" => """{"keys":[]}""",
            "objects-without-kty" => """{"keys":[{},{"kid":"k1"}]}""",
            _ => new JsonObject { ["keys"] = new JsonArray(key.Bent("rsa")) }.ToJsonString(),
        };
        rig.Clock.Advance(Rules.FreshFor + Second);
        Assert.Null(await rig.FindAsync("k1", Test));
        Assert.Equal(2, rig.Issuer.Fetches);
    }

    /// <summary>
    /// A set mixing a good JWK with a non-object entry is not a JWK set (RFC 7517 §4, §5): a failed fetch. Warm, the last good
    /// keys stay; cold, nothing is loaded, though the library alone would have read the good key. Pinned as a decision.
    /// </summary>
    [Fact]
    public async Task A_set_mixing_a_good_key_with_a_non_object_is_a_failed_fetch()
    {
        using var rig = NewRig();
        using var key = new MatrixKey("k1");
        var mixed = new JsonObject { ["keys"] = new JsonArray(key.Jwk(), 1) }.ToJsonString();
        rig.Issuer.Serve(key);
        Assert.NotNull(await rig.FindAsync("k1", Test));

        rig.Issuer.Document = mixed;
        rig.Clock.Advance(Rules.FreshFor + Second);
        Assert.NotNull(await rig.FindAsync("k1", Test));
        Assert.Equal(2, rig.Issuer.Fetches);
        Assert.Contains(rig.Logs.Lines, line => line.StartsWith("Warning", StringComparison.Ordinal) && line.Contains("keeping the previous keys", StringComparison.Ordinal));

        using var cold = NewRig();
        cold.Issuer.Document = mixed;
        Assert.Null(await cold.FindAsync("k1", Test));
        Assert.NotNull(await cold.ValidateAsync(cold.BearerFor(key), Test));
    }

    // ---- what a key set may hold ---------------------------------------------------------------------------------------

    public static TheoryData<string> KeysThatMustVerifyNothing() =>
    [
        "with-private-part", "rsa", "symmetric", "p-384", "use-enc", "alg-rs256", "no-kid",
    ];

    [Theory]
    [MemberData(nameof(KeysThatMustVerifyNothing))]
    public async Task Only_public_P256_signing_keys_are_kept(string shape)
    {
        using var rig = NewRig();
        using var good = new MatrixKey("good");
        using var odd = new MatrixKey("odd");
        rig.Issuer.Document = new JsonObject { ["keys"] = new JsonArray(good.Jwk(), odd.Bent(shape)) }.ToJsonString();

        Assert.NotNull(await rig.FindAsync("good", Test));
        Assert.Null(await rig.FindAsync("odd", Test));
        Assert.NotNull(await rig.ValidateAsync(rig.BearerFor(odd), Test));
    }

    [Theory]
    [InlineData("x-not-base64")]
    [InlineData("x-wrong-length")]
    [InlineData("point-off-curve")]
    public async Task A_key_whose_point_is_garbage_refuses_its_tokens_without_an_exception(string shape)
    {
        using var rig = NewRig();
        using var key = new MatrixKey("k1");
        rig.Issuer.Document = new JsonObject { ["keys"] = new JsonArray(key.Bent(shape)) }.ToJsonString();

        Assert.NotNull(await rig.ValidateAsync(rig.BearerFor(key), Test));
    }

    [Fact]
    public async Task Two_keys_under_one_kid_resolve_to_the_first()
    {
        using var rig = NewRig();
        using var first = new MatrixKey("same");
        using var second = new MatrixKey("same");
        rig.Issuer.Serve(first, second);

        Assert.Null(await rig.ValidateAsync(rig.BearerFor(first), Test));
        Assert.NotNull(await rig.ValidateAsync(rig.BearerFor(second), Test));
    }

    // ---- isolation -----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task A_refresh_in_one_host_never_populates_another()
    {
        using var one = NewRig("https://one.matrix.test/jwks");
        using var other = NewRig("https://other.matrix.test/jwks");
        using var oneKey = new MatrixKey("one-key");
        using var otherKey = new MatrixKey("other-key");
        one.Issuer.Serve(oneKey);
        other.Issuer.Serve(otherKey);

        Assert.NotNull(await one.FindAsync("one-key", Test));
        Assert.Equal(0, other.Issuer.Fetches); // the other host's issuer was never asked

        Assert.Null(await other.FindAsync("one-key", Test)); // its cold start fetches its own set, which lacks that key
        Assert.Equal(1, other.Issuer.Fetches);
        Assert.NotNull(await other.FindAsync("other-key", Test));
        Assert.Null(await one.FindAsync("other-key", Test));
        Assert.Equal(1, one.Issuer.Fetches);
    }

    [Fact]
    public void No_cache_state_is_process_wide()
    {
        var mutable = host.StatefulTypes
            .SelectMany(type => type.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
            .Where(field => !field.IsLiteral && !field.IsInitOnly)
            .Select(field => $"{field.DeclaringType!.Name}.{field.Name}")
            .ToArray();

        Assert.True(mutable.Length == 0, $"static mutable state would let one host's refresh reach another's: {string.Join(", ", mutable)}");
    }
}

/// <summary>A P-256 signing key under a kid, with its JWK and a few deliberately wrong JWKs.</summary>
public sealed class MatrixKey(string kid) : IDisposable
{
    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

    public string Kid { get; } = kid;

    public JsonObject Jwk()
    {
        var q = _key.ExportParameters(includePrivateParameters: false).Q;
        return new JsonObject
        {
            ["kty"] = "EC", ["crv"] = "P-256", ["x"] = Base64Url(q.X!), ["y"] = Base64Url(q.Y!), ["kid"] = Kid, ["use"] = "sig", ["alg"] = "ES256",
        };
    }

    /// <summary>This key's JWK bent into a shape that must verify nothing.</summary>
    public JsonObject Bent(string shape)
    {
        var jwk = Jwk();
        switch (shape)
        {
            case "with-private-part":
                jwk["d"] = Base64Url(_key.ExportParameters(includePrivateParameters: true).D!);
                break;
            case "rsa":
                using (var rsa = RSA.Create(2048))
                {
                    var p = rsa.ExportParameters(false);
                    return new JsonObject { ["kty"] = "RSA", ["n"] = Base64Url(p.Modulus!), ["e"] = Base64Url(p.Exponent!), ["kid"] = Kid, ["use"] = "sig", ["alg"] = "RS256" };
                }
            case "symmetric":
                return new JsonObject { ["kty"] = "oct", ["k"] = Base64Url(RandomNumberGenerator.GetBytes(32)), ["kid"] = Kid, ["alg"] = "HS256" };
            case "p-384":
                using (var p384 = ECDsa.Create(ECCurve.NamedCurves.nistP384))
                {
                    var q = p384.ExportParameters(false).Q;
                    return new JsonObject { ["kty"] = "EC", ["crv"] = "P-384", ["x"] = Base64Url(q.X!), ["y"] = Base64Url(q.Y!), ["kid"] = Kid };
                }
            case "use-enc":
                jwk["use"] = "enc";
                break;
            case "alg-rs256":
                jwk["alg"] = "RS256";
                break;
            case "no-kid":
                jwk.Remove("kid");
                break;
            case "x-not-base64":
                jwk["x"] = "!!not base64url!!";
                break;
            case "x-wrong-length":
                jwk["x"] = Base64Url(new byte[33]);
                break;
            case "point-off-curve":
                jwk["y"] = Base64Url(new byte[32]);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(shape), shape, null);
        }
        return jwk;
    }

    public string Sign(JsonObject header, JsonObject payload)
    {
        var input = $"{Base64Url(Encoding.UTF8.GetBytes(header.ToJsonString()))}.{Base64Url(Encoding.UTF8.GetBytes(payload.ToJsonString()))}";
        var signature = _key.SignData(Encoding.ASCII.GetBytes(input), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return $"{input}.{Base64Url(signature)}";
    }

    public static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    public void Dispose() => _key.Dispose();
}

/// <summary>The issuer's key endpoint, stubbed: what it answers, how slowly, and what it was asked.</summary>
public sealed class KeyIssuerStub : HttpMessageHandler
{
    private int _fetches;
    private volatile Func<HttpResponseMessage> _answer = () => Json("""{"keys":[]}""");
    private volatile TaskCompletionSource? _hold;
    private volatile bool _hang;

    public int Fetches => Volatile.Read(ref _fetches);
    public Uri? LastUri { get; private set; }
    public string? LastUserAgent { get; private set; }
    public bool LastFetchCancelled { get; private set; }

    public string Document
    {
        set
        {
            _hang = false;
            _answer = () => Json(value);
        }
    }

    public void Serve(params MatrixKey[] keys) =>
        Document = new JsonObject { ["keys"] = new JsonArray([.. keys.Select(key => (JsonNode)key.Jwk())]) }.ToJsonString();

    public void Fail(HttpStatusCode status)
    {
        _hang = false;
        _answer = () => new HttpResponseMessage(status) { Content = new StringContent("unavailable") };
    }

    public void HangForever() => _hang = true;

    /// <summary>The next fetches wait until the returned source is completed.</summary>
    public TaskCompletionSource Hold()
    {
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _hold = hold;
        return hold;
    }

    public async Task WaitForFetchesAsync(int count)
    {
        var deadline = Stopwatch.StartNew();
        while (Fetches < count)
        {
            if (deadline.Elapsed > TimeSpan.FromSeconds(10))
                throw new TimeoutException($"waited for fetch {count}, saw {Fetches}");
            await Task.Delay(5);
        }
    }

    /// <summary>A hostile answer by name; <paramref name="key"/> fills the answers that carry a real key beside the fault.</summary>
    public void Answer(string name, MatrixKey key)
    {
        var good = new JsonObject { ["keys"] = new JsonArray(key.Jwk()) }.ToJsonString();
        switch (name)
        {
            case "status-500": Fail(HttpStatusCode.InternalServerError); return;
            case "status-302":
                _hang = false;
                _answer = () =>
                {
                    var response = new HttpResponseMessage(HttpStatusCode.Found) { Content = new StringContent(good) };
                    response.Headers.Location = new Uri("https://elsewhere.matrix.test/jwks");
                    return response;
                };
                return;
            case "empty-body": Document = ""; return;
            case "html": _hang = false; _answer = () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("<html>sign in</html>", Encoding.UTF8, "text/html") }; return;
            case "not-a-key-set": Document = "{}"; return;
            case "keys-not-an-array": Document = """{"keys":"k1"}"""; return;
            case "keys-of-numbers": Document = """{"keys":[1,2,3]}"""; return;
            case "keys-of-nulls": Document = """{"keys":[null]}"""; return;
            case "kid-a-number":
                var jwk = key.Jwk();
                jwk["kid"] = 5;
                Document = new JsonObject { ["keys"] = new JsonArray(jwk) }.ToJsonString();
                return;
            case "truncated-json": Document = good[..(good.Length / 2)]; return;
            case "too-deep": Document = new string('[', 200) + new string(']', 200); return;
            case "oversized":
                var padded = JsonNode.Parse(good)!.AsObject();
                padded["padding"] = new string('x', 64 * 1024 + 1);
                Document = padded.ToJsonString();
                return;
            case "cut-short":
                _hang = false;
                _answer = () => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new CutShortStream(Encoding.UTF8.GetBytes(good))) };
                return;
            case "unknown-charset":
                _hang = false;
                _answer = () =>
                {
                    var content = new ByteArrayContent(Encoding.UTF8.GetBytes(good));
                    content.Headers.ContentType = MediaTypeHeaderValue.Parse("application/json; charset=x-no-such-charset");
                    return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
                };
                return;
            default: throw new ArgumentOutOfRangeException(nameof(name), name, null);
        }
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref _fetches);
        LastUri = request.RequestUri;
        LastUserAgent = request.Headers.UserAgent.ToString();
        LastFetchCancelled = false;
        try
        {
            if (_hold is { } hold) await hold.Task.WaitAsync(cancellationToken);
            if (_hang) await Task.Delay(Timeout.Infinite, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            LastFetchCancelled = true;
            throw;
        }
        return _answer();
    }

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    /// <summary>A body that ends in an I/O error halfway through.</summary>
    private sealed class CutShortStream(byte[] bytes) : Stream
    {
        private int _position;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_position >= bytes.Length / 2) throw new IOException("the connection dropped");
            var n = Math.Min(count, bytes.Length / 2 - _position);
            Array.Copy(bytes, _position, buffer, offset, n);
            _position += n;
            return n;
        }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

/// <summary>A clock the test moves: <see cref="Advance"/> moves wall clock and timestamps; <see cref="StepWallClock"/> only the wall clock.</summary>
public sealed class MatrixClock(DateTimeOffset start) : TimeProvider
{
    private long _utcTicks = start.UtcTicks;
    private long _advancedTicks;

    public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _utcTicks), TimeSpan.Zero);

    public override long GetTimestamp() =>
        base.GetTimestamp() + (long)(Interlocked.Read(ref _advancedTicks) * ((double)TimestampFrequency / TimeSpan.TicksPerSecond));

    public void Advance(TimeSpan by)
    {
        Interlocked.Add(ref _utcTicks, by.Ticks);
        Interlocked.Add(ref _advancedTicks, by.Ticks);
    }

    public void StepWallClock(TimeSpan by) => Interlocked.Add(ref _utcTicks, by.Ticks);
}

/// <summary>Every line the host logs, as "&lt;Level&gt; &lt;source&gt;: &lt;message&gt;".</summary>
public sealed class MatrixLogs : ILoggerFactory
{
    public ConcurrentQueue<string> Lines { get; } = new();

    public ILogger Create(string source) => new Capturing(source, Lines);
    public ILogger Create<T>() => Create(typeof(T).Name);
    public ILogger Create(Type type) => Create(type.Name);

    private sealed class Capturing(string source, ConcurrentQueue<string> lines) : ILogger
    {
        public string Source => source;
        public void Log(LogLevel level, string message) => lines.Enqueue($"{level} {source}: {message}");
        public void Log(LogLevel level, Exception exception) => lines.Enqueue($"{level} {source}: {exception}");
        public void Log(LogLevel level, Exception exception, string message) => lines.Enqueue($"{level} {source}: {message} {exception}");
    }
}
