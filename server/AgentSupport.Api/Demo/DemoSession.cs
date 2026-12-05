using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;
using AgentSupport.About;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.HttpOverrides;
using static AgentSupport.Web.Html;

namespace AgentSupport.Demo;

/// <summary>The demo's one setting, read on every request so turning it off ends the demo at once.</summary>
public static class DemoSettings
{
    public static bool Enabled(IConfiguration config) => config.GetValue("Support:Demo:Enabled", false);
}

/// <summary>
/// The demo's sessions (docs/specs/demo.md, "What keeps it harmless"): two fixed guests, <c>staff-guest</c> and
/// <c>member-guest</c>, of provider <c>demo</c>, held in a host-bound cookie that lasts two hours. One guard, at the
/// session layer every request passes, refuses every request of a demo session that isn't GET or HEAD, on every route
/// mapped or not, except leaving. Turning the demo off, or a new sample version, signs a demo session out on its next
/// request, with the reason.
/// </summary>
public static class DemoSession
{
    public const string Scheme = "demo";
    public const string Provider = "demo";
    public const string CookieName = "__Host-support-demo";
    public const string GuestClaim = "demo_guest";
    public const string SampleClaim = "demo_sample";
    public const string StaffGuest = DemoSample.StaffGuestId;
    public const string MemberGuest = DemoSample.MemberGuestId;
    public const string OpenPolicy = "demo-open";
    public const string LeavePath = "/demo/leave";

    public const string Refusal =
        "This is a demo: look around as much as you like, but nothing here can be sent or changed. To run a desk like this, deploy your own.";
    public const string Over = "The demo is over.";
    public const string Updated = "The demo was updated. Open it again.";

    public const string Ended = "The demo session ended. Open it again.";
    public const string TooMany =
        "The demo was opened many times from here in the last minute. Try again in a minute: there is nothing to lose by waiting.";

    private const string EndedItem = "demo.ended";
    private const string GuestItem = "demo.guest";
    private static readonly TimeSpan Lifetime = TimeSpan.FromHours(2);

    /// <summary>
    /// Which guest this request is, or null when it isn't a demo session. Held apart from <c>HttpContext.User</c> on
    /// purpose: the demo scheme is never a default, so no other endpoint, now or later, sees a demo guest as signed in.
    /// </summary>
    public static string? GuestOf(HttpContext ctx) => ctx.Items[GuestItem] as string;

    public static IServiceCollection AddDemo(this IServiceCollection services, IConfiguration config)
    {
        // No default scheme: the guard authenticates the demo cookie by name, and only the demo's pages read the result.
        // ASP.NET makes a lone scheme the default on its own; this switch stops it, so the demo's never is.
        AppContext.SetSwitch("Microsoft.AspNetCore.Authentication.SuppressAutoDefaultScheme", true);
        services.AddAuthentication().AddCookie(Scheme, o =>
        {
            o.Cookie.Name = CookieName;
            o.Cookie.HttpOnly = true;
            o.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            o.Cookie.SameSite = SameSiteMode.Lax;
            o.Cookie.Path = "/";
            o.ExpireTimeSpan = Lifetime;
            o.SlidingExpiration = false;
            // Outlives the two-hour ticket, so an ended session still reaches the server and is told why.
            o.Cookie.MaxAge = TimeSpan.FromDays(1);
            // Nothing signs anyone in on its own; a page a guest can't see is "not found", never a redirect.
            o.Events.OnRedirectToLogin = ctx => { ctx.Response.StatusCode = StatusCodes.Status404NotFound; return Task.CompletedTask; };
            o.Events.OnRedirectToAccessDenied = ctx => { ctx.Response.StatusCode = StatusCodes.Status404NotFound; return Task.CompletedTask; };
            o.Events.OnValidatePrincipal = ctx =>
            {
                var cfg = ctx.HttpContext.RequestServices.GetRequiredService<IConfiguration>();
                var ended = !DemoSettings.Enabled(cfg) ? Over
                    : ctx.Principal?.FindFirstValue(SampleClaim) != DemoSample.Version ? Updated
                    : null;
                if (ended is not null)
                {
                    ctx.RejectPrincipal();
                    ctx.HttpContext.Items[EndedItem] = ended;
                }
                return Task.CompletedTask;
            };
        });

        services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            // Past the limit the visitor is told, in words, to come back in a minute; nothing is lost by waiting.
            o.OnRejected = (context, ct) =>
            {
                var response = context.HttpContext.Response;
                response.ContentType = "text/html; charset=utf-8";
                response.Headers.RetryAfter = "60";
                NoIndex(response);
                ApplyHeaders(response);
                return new ValueTask(response.WriteAsync(Page("Try again in a minute", TooMany,
                    $"<main class=\"plain\"><h1>Try again in a minute</h1><p>{H(TooMany)}</p></main>"), ct));
            };
            o.AddPolicy(OpenPolicy, ctx =>
            {
                var perMinute = Math.Max(1,
                    ctx.RequestServices.GetRequiredService<IConfiguration>().GetValue("Support:Demo:OpensPerMinute", 20));
                return RateLimitPartition.GetFixedWindowLimiter(ClientKey(ctx),
                    _ => new FixedWindowRateLimiterOptions { PermitLimit = perMinute, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 });
            });
        });

        // Behind a trusted proxy, the client's address comes from X-Forwarded-For (Support__Proxy__ForwardedForHops), or
        // from one header the operator names (Support__Proxy__ClientIpHeader, e.g. X-Real-IP), for per-client limits.
        var hops = config.GetValue("Support:Proxy:ForwardedForHops", 0);
        if (hops > 0)
        {
            services.Configure<ForwardedHeadersOptions>(o =>
            {
                o.ForwardedHeaders = ForwardedHeaders.XForwardedFor;
                o.ForwardLimit = hops;
                o.KnownIPNetworks.Clear();
                o.KnownProxies.Clear();
            });
        }
        return services;
    }

    /// <summary>The guard. Runs after authentication and before any endpoint, so it covers routes that aren't mapped too.</summary>
    public static void UseDemoGuard(this WebApplication app)
    {
        if (app.Configuration.GetValue("Support:Proxy:ForwardedForHops", 0) > 0) app.UseForwardedHeaders();
        app.Use(async (ctx, next) =>
        {
            var path = ctx.Request.Path;
            var method = ctx.Request.Method;
            var isDemoPath = path.StartsWithSegments("/demo");
            var isRead = HttpMethods.IsGet(method) || HttpMethods.IsHead(method);
            var isLeave = HttpMethods.IsPost(method) && path.Equals(LeavePath, StringComparison.OrdinalIgnoreCase);
            // Opening the demo replaces whatever demo cookie the browser holds, dead or alive.
            var bare = (path.Value ?? "").TrimEnd('/');
            var isOpen = isRead && (bare.Equals("/demo", StringComparison.OrdinalIgnoreCase)
                || bare.Equals("/demo/member", StringComparison.OrdinalIgnoreCase));

            if (isDemoPath) NoIndex(ctx.Response);
            if (ctx.Request.Cookies.ContainsKey(CookieName))
            {
                var result = await ctx.AuthenticateAsync(Scheme);
                var guest = result.Succeeded ? result.Principal.FindFirstValue(GuestClaim) : null;
                if (guest is StaffGuest or MemberGuest) ctx.Items[GuestItem] = guest;
                else
                {
                    // A demo cookie that no longer opens a session: the demo was turned off, the sample changed, it
                    // expired, or a deploy replaced the keys that sealed it. The demo's own pages say why and clear it;
                    // anywhere else it's ignored and left alone, so the about page sets no cookie, a request outside the
                    // demo is never refused for a demo reason, and the next demo page can still say why.
                    var on = DemoSettings.Enabled(ctx.RequestServices.GetRequiredService<IConfiguration>());
                    var ended = ctx.Items[EndedItem] as string ?? (on ? Ended : Over);
                    if (isDemoPath && !isLeave && !(isOpen && on))
                    {
                        ctx.Response.Cookies.Delete(CookieName, new CookieOptions { Secure = true, Path = "/", HttpOnly = true, SameSite = SameSiteMode.Lax });
                        NoIndex(ctx.Response);
                        await WriteAsync(ctx, StatusCodes.Status401Unauthorized, "demo_over", ended);
                        return;
                    }
                }
            }

            if (GuestOf(ctx) is not null)
            {
                NoIndex(ctx.Response);
                if (!isRead && !isLeave)
                {
                    await WriteAsync(ctx, StatusCodes.Status403Forbidden, "demo", Refusal);
                    return;
                }
            }
            await next();
        });
        app.UseRateLimiter();
    }

    public static void MapDemoSessions(this WebApplication app)
    {
        app.MapGet("/demo", (HttpContext ctx, IConfiguration config) => StartAsync(ctx, config, StaffGuest, "/demo/inbox"))
            .RequireRateLimiting(OpenPolicy);
        app.MapGet("/demo/member", (HttpContext ctx, IConfiguration config) => StartAsync(ctx, config, MemberGuest, "/demo/member/tickets"))
            .RequireRateLimiting(OpenPolicy);
        app.MapPost(LeavePath, async (HttpContext ctx, IConfiguration config) =>
        {
            await ctx.SignOutAsync(Scheme);
            if (AboutPage.Enabled(config)) return new SeeOther("/about");
            return Result(Page("You left the demo", "You left the demo.",
                "<main class=\"plain\"><h1>You left the demo</h1><p>Nothing you did there was kept, because nothing could be.</p></main>"));
        });
    }

    /// <summary>
    /// The rate limit's client: the header the operator named (only then is it trusted), else the connection's address
    /// (X-Forwarded-For's, when hops are set). An IPv6 client counts by its /64, so one machine can't rotate through
    /// its own network's addresses.
    /// </summary>
    internal static string ClientKey(HttpContext ctx)
    {
        var header = ctx.RequestServices.GetRequiredService<IConfiguration>()["Support:Proxy:ClientIpHeader"];
        IPAddress? ip = null;
        // The last value: the one the nearest proxy wrote. Earlier ones (repeated lines, or a list) can come from the client.
        // A port after the address ("198.51.100.1:443", "[2001:db8::1]:443") is dropped; an empty value counts as none.
        if (!string.IsNullOrWhiteSpace(header) && ctx.Request.Headers[header].ToString() is { Length: > 0 } value
            && value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries) is { Length: > 0 } values
            && IPEndPoint.TryParse(values[^1], out var endpoint))
            ip = endpoint.Address;
        ip ??= ctx.Connection.RemoteIpAddress;
        if (ip is null) return "unknown";
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        if (ip.AddressFamily != AddressFamily.InterNetworkV6) return ip.ToString();
        var bytes = ip.GetAddressBytes();
        Array.Clear(bytes, 8, 8);
        return new IPAddress(bytes) + "/64";
    }

    private static void NoIndex(HttpResponse response)
    {
        response.Headers["X-Robots-Tag"] = "noindex, nofollow";
        response.Headers.CacheControl = "no-store";
    }

    private static async Task<IResult> StartAsync(HttpContext ctx, IConfiguration config, string guest, string landing)
    {
        if (!DemoSettings.Enabled(config)) return Results.NotFound();
        var identity = new ClaimsIdentity(
        [
            new Claim(GuestClaim, guest),
            new Claim(SampleClaim, DemoSample.Version),
            new Claim("provider", Provider),
        ], Scheme);
        // Whatever demo session this browser had is replaced: one visitor is one guest at a time. The session ends after
        // two hours (the ticket's expiry); the cookie lives a day, so the browser still sends it after that and the
        // visitor is told the session ended rather than meeting a bare "not found".
        await ctx.SignInAsync(Scheme, new ClaimsPrincipal(identity), new AuthenticationProperties
        {
            IsPersistent = false,
            ExpiresUtc = DateTimeOffset.UtcNow.Add(Lifetime),
        });
        return Results.Redirect(landing);
    }

    /// <summary>A refusal or an ending: problem JSON for a script, a page with the reason for a form posted with scripts off.</summary>
    private static async Task WriteAsync(HttpContext ctx, int status, string code, string detail)
    {
        var config = ctx.RequestServices.GetRequiredService<IConfiguration>();
        var deploy = AboutPage.Enabled(config) ? "/about#install" : AboutPage.Repository;
        var refused = code == "demo";
        var again = detail is Updated or Ended ? "/demo" : null;
        ctx.Response.StatusCode = status;

        if (WantsHtml(ctx.Request))
        {
            var next = refused
                ? $"<p><a href=\"{H(deploy)}\">How to deploy your own</a>. Your browser's Back button returns to what you wrote.</p>"
                : again is not null
                    ? $"<p><a class=\"button primary\" href=\"{again}\">Open the demo again</a></p>"
                    : $"<p><a href=\"{H(AboutPage.FooterHref(config))}\">About Agent Support</a></p>";
            var title = refused ? "This is a demo" : "The demo has ended";
            ctx.Response.ContentType = "text/html; charset=utf-8";
            ApplyHeaders(ctx.Response);
            await ctx.Response.WriteAsync(
                Page(title, detail, $"<main class=\"plain\"><h1>{title}</h1><p>{H(detail)}</p>{next}</main>"), ctx.RequestAborted);
            return;
        }

        await ctx.Response.WriteAsJsonAsync(
            new DemoProblem(refused ? "This is a demo" : "Signed out", status, code, detail, refused ? deploy : again),
            DemoJson.Default.DemoProblem, "application/problem+json", ctx.RequestAborted);
    }

    private static bool WantsHtml(HttpRequest request)
    {
        var accept = request.Headers.Accept.ToString();
        return accept.Contains("text/html", StringComparison.OrdinalIgnoreCase)
            && !accept.Contains("application/json", StringComparison.OrdinalIgnoreCase);
    }

    private sealed class SeeOther(string location) : IResult
    {
        public Task ExecuteAsync(HttpContext context)
        {
            context.Response.StatusCode = StatusCodes.Status303SeeOther;
            context.Response.Headers.Location = location;
            return Task.CompletedTask;
        }
    }
}

/// <summary>The refusal's body: <c>code</c> "demo" and the reason in <c>detail</c>; <c>href</c> is where to go next.</summary>
public sealed record DemoProblem(string Title, int Status, string Code, string Detail, string? Href);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(DemoProblem))]
internal sealed partial class DemoJson : JsonSerializerContext;
