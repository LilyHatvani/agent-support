using System.Text.Json;
using System.Threading.RateLimiting;
using AgentKit.ProviderSignIn;
using AgentSupport.Api.Http;
using AgentSupport.Core.Persistence;
using AgentSupport.Core.Standalone;
using Microsoft.AspNetCore.RateLimiting;

namespace AgentSupport.Api.Standalone;

/// <summary>
/// Sign-in with Discord or Google, on <c>AgentKit.ProviderSignIn</c>: the package runs the provider round trip and hands
/// back a verified (provider, account id); <see cref="Completion"/> decides who that is.
/// <list type="bullet">
/// <item><b>Setup</b>: <c>Support__SetupToken</c> plus a provider sign-in claims the instance, then the token is spent. A
/// new token reopens setup for the same instance: the sign-in that completes it becomes the owner, and nothing is lost.</item>
/// <item><b>Sign-in</b>: anyone with a Discord or Google account gets an account here, to open and follow tickets. What
/// they may do beyond their own tickets is their standing in each community.</item>
/// <item><b>Bind</b>: a signed-in person adds their other provider.</item>
/// </list>
/// Every provider value is configuration (<c>Support__Auth__Discord__*</c>, <c>Support__Auth__Google__*</c>), the endpoints
/// included, so a test or a proxy points them elsewhere without a code path. Shaped after agent-blog's sign-in (docs/REUSE.md).
/// </summary>
public static class StandaloneSignIn
{
    public const string PurposeSetup = "setup";
    public const string PurposeBind = "bind";
    public const string AuthPolicy = "auth";

    public static IServiceCollection AddStandaloneSignIn(this IServiceCollection services, IConfiguration config)
    {
        services.AddProviderSignIn(o =>
        {
            config.GetSection("Support:Auth:Google").Bind(o.Google);
            config.GetSection("Support:Auth:Discord").Bind(o.Discord);
            // The redirect's base: required (https, or http on loopback) once a provider is configured.
            if (o.Google.IsConfigured || o.Discord.IsConfigured)
                o.PublicUrl = config[StandaloneSettings.PublicUrlKey] is { Length: > 0 } url ? url : null;
        });
        services.AddSingleton<IProviderSignInCompletion, Completion>();

        var perMinute = Math.Max(1, config.GetValue("Support:Auth:RateLimitPerMinute", 20));
        services.Configure<RateLimiterOptions>(o => o.AddPolicy(AuthPolicy, new AuthRateLimit(perMinute)));
        return services;
    }

    /// <summary>
    /// Sign-in's own limit, per client (Support__Proxy__ClientIpHeader names the header a proxy writes; without it every
    /// visitor behind one proxy shares the limit), with its own answer: the demo's refusal page is the demo's.
    /// </summary>
    private sealed class AuthRateLimit(int perMinute) : IRateLimiterPolicy<string>
    {
        public Func<OnRejectedContext, CancellationToken, ValueTask>? OnRejected { get; } = async (context, ct) =>
        {
            context.HttpContext.Response.Headers.RetryAfter = "60";
            await ApiResults.Error(StatusCodes.Status429TooManyRequests, HostCodes.RateLimited,
                $"Too many sign-in attempts from here: at most {perMinute} a minute. Try again in a minute.").ExecuteAsync(context.HttpContext);
        };

        public RateLimitPartition<string> GetPartition(HttpContext httpContext) =>
            RateLimitPartition.GetFixedWindowLimiter("auth:" + AgentSupport.Demo.DemoSession.ClientKey(httpContext),
                _ => new FixedWindowRateLimiterOptions { PermitLimit = perMinute, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 });
    }

    public static void MapStandaloneSignIn(this WebApplication app)
    {
        app.MapProviderSignIn().RequireRateLimiting(AuthPolicy);

        app.MapGet("/api/auth/setup", async (HttpContext http, StandaloneSettings settings, SupportAccountStore accounts, ProviderSignInFlow flow) =>
        {
            var token = settings.SetupToken;
            var instance = await accounts.InstanceAsync(http.RequestAborted);
            var open = token is not null && !await accounts.SetupSpentAsync(StandaloneSettings.Hash(token), http.RequestAborted);
            return ApiResults.Ok(new SetupState(token is not null, open, instance.OwnerAccountId is not null, flow.EnabledProviders));
        });
        app.MapPost("/api/auth/setup", SetupAsync).RequireRateLimiting(AuthPolicy);

        var api = app.MapGroup("/api/auth").AddEndpointFilter(RequireSessionAsync);
        api.MapGet("/me", async (HttpContext http, SupportAccountStore accounts, SupportCommunityStore communities, ProviderSignInFlow flow) =>
        {
            var session = Current(http);
            if (await accounts.AccountAsync(session.AccountId, http.RequestAborted) is not { } me)
                return ApiResults.Error(StatusCodes.Status401Unauthorized, HostCodes.Unauthenticated, "Sign in again.");
            var instance = await accounts.InstanceAsync(http.RequestAborted);
            var mine = await communities.ListForAccountAsync(session.AccountId, http.RequestAborted);
            return ApiResults.Ok(new MeBody(
                me.AccountId, me.DisplayName,
                me.Logins.Select(l => new MeLogin(l.Provider, l.ProviderAccountId, l.DisplayName,
                    l.Provider == session.Provider && l.ProviderAccountId == session.ProviderAccountId)).ToArray(),
                instance.OwnerAccountId == session.AccountId,
                mine.Select(c => new MeCommunity(c.Community.Key, c.Community.Name, c.Role)).ToArray(),
                flow.EnabledProviders));
        });

        // Begins a sign-in that adds the provider account it returns to this account. JSON, then the page navigates.
        api.MapPost("/identities/{provider}", async (HttpContext http, string provider, ProviderSignInFlow flow) =>
        {
            var session = Current(http);
            if (!flow.IsEnabled(provider)) return ApiResults.Error(StatusCodes.Status400BadRequest, HostCodes.BadRequest, NotOffered(flow, provider));
            var url = await flow.BeginAsync(provider, http, new ProviderSignInContext(PurposeBind, $"{session.AccountId:D}:{session.Id}", "/console"), http.RequestAborted);
            return ApiResults.Ok(new UrlBody(url.AbsoluteUri));
        }).RequireRateLimiting(AuthPolicy);

        api.MapPost("/sign-out", async (HttpContext http, SupportSessions sessions) =>
        {
            await sessions.EndAsync(http, http.RequestAborted);
            return Results.NoContent();
        });
        api.MapPost("/sign-out-everywhere", async (HttpContext http, SupportSessions sessions) =>
            ApiResults.Ok(new EndedBody(await sessions.EndAllAsync(http, Current(http).AccountId, http.RequestAborted))));
    }

    /// <summary>
    /// <c>POST /api/auth/setup</c> <c>{ "token", "provider" }</c>: checks the setup token, then begins the sign-in that claims
    /// the instance, and answers <c>{ "url" }</c>. The token is spent only when that sign-in completes, so cancelling at the
    /// provider costs nothing. JSON only: a cross-site form can't send it.
    /// </summary>
    private static async Task<IResult> SetupAsync(HttpContext http, ProviderSignInFlow flow, StandaloneSettings settings, SupportAccountStore accounts)
    {
        if (!http.Request.HasJsonContentType())
            return ApiResults.Error(StatusCodes.Status415UnsupportedMediaType, HostCodes.BadRequest, "Send the setup as application/json.");
        SetupRequest? body;
        try { body = await http.Request.ReadFromJsonAsync<SetupRequest>(ApiResults.Json, http.RequestAborted); }
        catch (JsonException) { body = null; }
        if (body is not { Token: { } given, Provider: { } provider })
            return ApiResults.Error(StatusCodes.Status400BadRequest, HostCodes.BadRequest, "Send { \"token\": \"…\", \"provider\": \"discord\" or \"google\" }.");
        if (!flow.IsEnabled(provider))
            return ApiResults.Error(StatusCodes.Status400BadRequest, HostCodes.BadRequest, NotOffered(flow, provider));

        if (settings.SetupToken is not { } expected)
            return ApiResults.Error(StatusCodes.Status409Conflict, "setup_closed",
                $"Setup is closed: Support__SetupToken isn't set on the server (at least {StandaloneSettings.SetupTokenMinLength} characters).");
        if (!StandaloneSettings.SameSecret(given, expected))
            return ApiResults.Error(StatusCodes.Status401Unauthorized, HostCodes.Unauthenticated, "That isn't the setup token (Support__SetupToken).");
        var hash = StandaloneSettings.Hash(expected);
        if (await accounts.SetupSpentAsync(hash, http.RequestAborted))
            return ApiResults.Error(StatusCodes.Status409Conflict, "setup_done",
                "Setup is done: this instance has its owner. Sign in instead. Lost access? Set a new Support__SetupToken and run setup again.");

        var url = await flow.BeginAsync(provider, http, new ProviderSignInContext(PurposeSetup, Convert.ToHexStringLower(hash), "/console"), http.RequestAborted);
        return ApiResults.Ok(new UrlBody(url.AbsoluteUri));
    }

    /// <summary>Every route of the group needs a live session; every write also needs <see cref="StandaloneSettings.CsrfHeader"/>.</summary>
    internal static async ValueTask<object?> RequireSessionAsync(EndpointFilterInvocationContext invocation, EndpointFilterDelegate next)
    {
        var http = invocation.HttpContext;
        http.Response.Headers.CacheControl = "no-store";
        var session = await http.RequestServices.GetRequiredService<SupportSessions>().AuthenticateAsync(http, http.RequestAborted);
        if (session is null) return ApiResults.Error(StatusCodes.Status401Unauthorized, HostCodes.Unauthenticated, "Sign in first.");
        if (!HttpMethods.IsGet(http.Request.Method) && !HttpMethods.IsHead(http.Request.Method)
            && !http.Request.Headers.ContainsKey(StandaloneSettings.CsrfHeader))
            return ApiResults.Error(StatusCodes.Status403Forbidden, StandaloneCodes.Csrf, $"A write needs the {StandaloneSettings.CsrfHeader} header.");
        return await next(invocation);
    }

    internal static SupportSession Current(HttpContext http) =>
        SupportSessions.Settled(http)
        ?? throw new InvalidOperationException("This route reads the session but the session filter didn't run for it.");

    private static string NotOffered(ProviderSignInFlow flow, string provider) => flow.EnabledProviders.Count == 0
        ? "No sign-in provider is configured on this server (Support__Auth__Discord__ClientId and __ClientSecret, or the same for Google)."
        : $"'{provider}' isn't offered here. Offered: {string.Join(", ", flow.EnabledProviders)}.";

    /// <summary>The instance's half of a provider callback: who the verified account is, by the purpose the sign-in began with.</summary>
    public sealed class Completion(SupportAccountStore accounts, SupportSessions sessions, StandaloneSettings settings) : IProviderSignInCompletion
    {
        public async ValueTask<IResult> SignedInAsync(ProviderSignInSuccess success, HttpContext context, CancellationToken ct)
        {
            var (identity, signIn) = (success.Identity, success.Context);
            switch (signIn.Purpose)
            {
                case PurposeSetup:
                {
                    // Still the configured token? One changed or removed while the sign-in was at the provider claims nothing.
                    if (settings.SetupToken is not { } token || Convert.ToHexStringLower(StandaloneSettings.Hash(token)) != signIn.Data)
                        return Results.Redirect("/setup?error=setup_closed");
                    Guid owner;
                    try
                    {
                        owner = await accounts.CompleteSetupAsync(StandaloneSettings.Hash(token), identity.Provider, identity.AccountId, identity.DisplayName, ct);
                    }
                    catch (SupportRefusalException)
                    {
                        return Results.Redirect("/setup?error=setup_done");
                    }
                    await sessions.StartAsync(context, owner, identity.Provider, identity.AccountId, ct);
                    return Results.Redirect("/console?claimed=1");
                }

                case PurposeBind:
                {
                    if (signIn.Data?.Split(':', 2) is not [var account, var sessionId] || !Guid.TryParse(account, out var accountId)
                        || !await sessions.IsLiveAsync(sessionId, accountId, ct))
                        return Results.Redirect("/sign-in?error=session_ended");
                    try
                    {
                        await accounts.BindLoginAsync(accountId, identity.Provider, identity.AccountId, identity.DisplayName, ct);
                    }
                    catch (SupportRefusalException)
                    {
                        return Results.Redirect("/console?error=login_taken");
                    }
                    return Results.Redirect("/console?bound=" + identity.Provider);
                }

                case ProviderSignInPurposes.SignIn:
                {
                    var accountId = await accounts.SignInAsync(identity.Provider, identity.AccountId, identity.DisplayName, ct);
                    await sessions.StartAsync(context, accountId, identity.Provider, identity.AccountId, ct);
                    return Results.Redirect(signIn.ReturnTo ?? "/console");
                }

                default:
                    return Results.Redirect("/sign-in?error=state_invalid");
            }
        }

        public ValueTask<IResult> FailedAsync(ProviderSignInFailure failure, HttpContext context, CancellationToken ct) =>
            ValueTask.FromResult(Results.Redirect((failure.Context?.Purpose switch
            {
                PurposeSetup => "/setup?error=",
                PurposeBind => "/console?error=",
                _ => "/sign-in?error=",
            }) + failure.Code));
    }

    private sealed record SetupRequest(string? Token, string? Provider);

    public sealed record SetupState(bool Configured, bool Open, bool Claimed, IReadOnlyList<string> Providers);

    public sealed record UrlBody(string Url);

    public sealed record EndedBody(int Ended);

    public sealed record MeLogin(string Provider, string AccountId, string? DisplayName, bool ThisSession);

    public sealed record MeCommunity(string Key, string Name, string? Role);

    public sealed record MeBody(
        Guid AccountId, string? DisplayName, IReadOnlyList<MeLogin> Logins, bool InstanceOwner, IReadOnlyList<MeCommunity> Communities,
        IReadOnlyList<string> Providers);
}

/// <summary>The standalone core's own refusal codes.</summary>
public static class StandaloneCodes
{
    /// <summary>403: a cookie-authenticated write without <see cref="StandaloneSettings.CsrfHeader"/>.</summary>
    public const string Csrf = "csrf";

    /// <summary>403: only the instance's owner may do this.</summary>
    public const string NotInstanceOwner = "not_instance_owner";

    /// <summary>403: only the community's owners (and the instance's owner) may do this.</summary>
    public const string NotCommunityManager = "not_community_manager";

    /// <summary>409: the community's Discord settings need the bot's application (HELPDESK_BOT_APPLICATION_ID).</summary>
    public const string BotNotConfigured = "bot_not_configured";
}
