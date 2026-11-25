using System.Net;
using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AgentSupport.Demo;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;
using static AgentSupport.Api.Tests.TestHost;

namespace AgentSupport.Api.Tests;

/// <summary>
/// The demo (docs/specs/demo.md): <c>/demo</c> opens the desk as staff of a sample community, <c>/demo/member</c> as
/// one of its members. Everything shows; every change is refused with the reason; nobody else reaches the sample.
/// </summary>
public sealed class DemoTests
{
    private const string Refusal = "This is a demo";
    private static readonly (string, string) On = ("Support:Demo:Enabled", "true");

    // The sample's tickets: the member guest asked 101, 103 and 106; two other members asked the rest.
    private const string MemberTicket = "Gallery upload stalls at 90%";
    private const string OtherTicket = "Event bot posts twice in #showcase";
    private const string NoteText = "Upload proxy times out on files over 8 MB";

    [Fact]
    public async Task Off_by_default_there_is_no_demo()
    {
        await using var host = new TestHost();
        foreach (var path in new[] { "/demo", "/demo/member", "/demo/inbox", "/demo/member/tickets" })
            Assert.Equal(HttpStatusCode.NotFound, (await host.Browser().GetAsync(path, Ct)).StatusCode);
        Assert.Contains("Disallow: /demo", await host.Browser().GetStringAsync("/robots.txt", Ct));
    }

    [Fact]
    public async Task Staff_guest_lands_in_an_inbox_with_a_ticket_in_every_status()
    {
        await using var host = new TestHost(On);
        var staff = host.Browser();
        var open = await staff.GetAsync("/demo", Ct);
        Assert.Equal(HttpStatusCode.Redirect, open.StatusCode);
        Assert.Equal("/demo/inbox", open.Headers.Location?.OriginalString);

        var inbox = await staff.GetStringAsync("/demo/inbox", Ct);
        foreach (var status in new[] { "Open", "In progress", "Waiting", "Resolved", "Closed", "Reopen requested" })
            Assert.Contains(status, inbox);
        Assert.Contains(MemberTicket, inbox);
        Assert.Contains(OtherTicket, inbox);
        Assert.Contains("See the member", inbox);
        Assert.Contains("action=\"/demo/leave\"", inbox);
        Assert.Contains("Runs Agent Support", inbox);
    }

    [Fact]
    public async Task Staff_guest_reads_a_thread_its_internal_note_and_attachments()
    {
        await using var host = new TestHost(On);
        var staff = await host.StaffGuestAsync();

        var ticket = await staff.GetStringAsync("/demo/inbox/103", Ct);
        Assert.Contains(MemberTicket, ticket);
        Assert.Contains(NoteText, ticket);
        Assert.Contains("Support Team", ticket);
        Assert.Contains("/demo/files/103/screenshot.png", ticket);
        Assert.Contains("/demo/files/103/upload-log.txt", ticket);
        // The requester's other tickets.
        Assert.Contains("/demo/inbox/106", ticket);
        Assert.Equal(HttpStatusCode.OK, (await staff.GetAsync("/demo/files/103/screenshot.png", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await staff.GetAsync("/demo/files/103/upload-log.txt", Ct)).StatusCode);

        var settings = await staff.GetStringAsync("/demo/settings", Ct);
        Assert.Contains("Server rules", settings);
        Assert.Contains("Inactive", settings);
    }

    [Fact]
    public async Task Member_guest_sees_only_their_tickets_and_never_a_note_or_its_file()
    {
        await using var host = new TestHost(On);
        var member = host.Browser();
        var open = await member.GetAsync("/demo/member", Ct);
        Assert.Equal("/demo/member/tickets", open.Headers.Location?.OriginalString);

        var mine = await member.GetStringAsync("/demo/member/tickets", Ct);
        Assert.Contains(MemberTicket, mine);
        Assert.DoesNotContain(OtherTicket, mine);
        Assert.Contains("See the staff side", mine);

        var thread = await member.GetStringAsync("/demo/member/tickets/103", Ct);
        Assert.Contains("Support Team", thread);
        Assert.DoesNotContain(NoteText, thread);
        Assert.DoesNotContain("upload-log.txt", thread);
        Assert.DoesNotContain("Rowan", thread);
        Assert.Contains("/demo/files/103/screenshot.png", thread);

        Assert.Equal(HttpStatusCode.OK, (await member.GetAsync("/demo/files/103/screenshot.png", Ct)).StatusCode);
        foreach (var path in new[]
                 {
                     "/demo/files/103/upload-log.txt", "/demo/member/tickets/102", "/demo/member/tickets/104",
                     "/demo/files/102/bot-log.txt", "/demo/inbox", "/demo/inbox/103", "/demo/settings",
                 })
            Assert.Equal(HttpStatusCode.NotFound, (await member.GetAsync(path, Ct)).StatusCode);
    }

    [Fact]
    public async Task Member_new_ticket_form_offers_the_active_categories_and_refuses_the_submit()
    {
        await using var host = new TestHost(On);
        var member = await host.MemberGuestAsync();

        var form = await member.GetStringAsync("/demo/member/new", Ct);
        Assert.Contains("Account help", form);
        Assert.Contains("Bug report", form);
        Assert.DoesNotContain("Server rules", form);
        Assert.Contains("data-demo-write", form);

        var action = Regex.Match(form, "<form[^>]*data-demo-write[^>]*action=\"([^\"]+)\"|<form[^>]*action=\"([^\"]+)\"[^>]*data-demo-write").Groups
            .Cast<Group>().Skip(1).First(g => g.Success).Value;
        var r = await member.PostAsync(action, new FormUrlEncodedContent(new Dictionary<string, string>
        {
            ["subject"] = "Mine", ["category"] = "account-help", ["text"] = "Hello",
        }), Ct);
        await AssertRefusedAsync(r, "member POST " + action);
    }

    [Fact]
    public async Task With_the_about_page_off_the_demo_s_footer_points_at_the_repository()
    {
        await using var host = new TestHost(On, ("Support:About:Enabled", "false"));
        var staff = await host.StaffGuestAsync();
        var inbox = await staff.GetStringAsync("/demo/inbox", Ct);
        Assert.Contains("href=\"https://github.com/LilyHatvani/agent-support\">Runs Agent Support", inbox);
        var leave = await staff.PostAsync("/demo/leave", null, Ct);
        Assert.Equal(HttpStatusCode.OK, leave.StatusCode);
        Assert.Contains("You left the demo", await leave.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task Nobody_but_a_demo_guest_reaches_the_sample()
    {
        await using var host = new TestHost(On);
        var stranger = host.Browser();
        foreach (var path in new[]
                 {
                     "/demo/inbox", "/demo/inbox/103", "/demo/settings", "/demo/member/tickets",
                     "/demo/member/tickets/103", "/demo/member/new", "/demo/files/103/screenshot.png",
                 })
            Assert.Equal(HttpStatusCode.NotFound, (await stranger.GetAsync(path, Ct)).StatusCode);

        // The staff guest isn't the member: the member's pages are not found to it either.
        var staff = await host.StaffGuestAsync();
        Assert.Equal(HttpStatusCode.NotFound, (await staff.GetAsync("/demo/member/tickets", Ct)).StatusCode);
    }

    [Fact]
    public async Task Every_change_is_refused_for_both_guests_on_every_route_mapped_or_not_and_leaving_still_works()
    {
        await using var host = new TestHost(On);
        var mapped = MappedWrites(host);
        // The enumerator sees the mapped writes: today leaving is the only one, and it is the one exception.
        Assert.Contains(("POST", "/demo/leave"), mapped);
        var writes = mapped.Where(p => p.Path != "/demo/leave").ToList();
        writes.AddRange(new[]
        {
            ("POST", "/demo/inbox/103/replies"), ("PUT", "/demo/inbox/103"), ("PATCH", "/demo/settings"),
            ("DELETE", "/demo/inbox/103"), ("POST", "/healthz"), ("POST", "/about"), ("POST", "/nowhere"),
            ("OPTIONS", "/demo/inbox"),
        });

        foreach (var guest in new[] { await host.StaffGuestAsync(), await host.MemberGuestAsync() })
        {
            foreach (var (method, path) in writes)
            {
                using var request = new HttpRequestMessage(new HttpMethod(method), path)
                {
                    Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["text"] = "x" }),
                };
                request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
                await AssertRefusedAsync(await guest.SendAsync(request, Ct), $"{method} {path}");
            }

            // A form posted with scripts off gets a page with the reason, not a bare error.
            using var html = new HttpRequestMessage(HttpMethod.Post, "/demo/inbox/103/replies");
            html.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/html"));
            var page = await guest.SendAsync(html, Ct);
            Assert.Equal(HttpStatusCode.Forbidden, page.StatusCode);
            Assert.Equal("text/html", page.Content.Headers.ContentType?.MediaType);
            Assert.Contains(Refusal, await page.Content.ReadAsStringAsync(Ct));

            var leave = await guest.PostAsync("/demo/leave", null, Ct);
            Assert.Equal(HttpStatusCode.SeeOther, leave.StatusCode);
            Assert.Equal("/about", leave.Headers.Location?.OriginalString);
            Assert.Equal(HttpStatusCode.NotFound, (await guest.GetAsync("/demo/inbox", Ct)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await guest.GetAsync("/demo/member/tickets", Ct)).StatusCode);
        }

        // The guard is the demo's: anyone else's write to an unmapped route is the ordinary not found.
        var stranger = await host.Browser().PostAsync("/demo/inbox/103/replies", null, Ct);
        Assert.Equal(HttpStatusCode.NotFound, stranger.StatusCode);

        // Only leaving itself is let through: a look-alike path is a write like any other.
        var visitor = await host.StaffGuestAsync();
        await AssertRefusedAsync(await visitor.PostAsync("/demo/leave/", null, Ct), "POST /demo/leave/");
        Assert.Equal(HttpStatusCode.SeeOther, (await visitor.PostAsync("/DEMO/LEAVE", null, Ct)).StatusCode);
    }

    [Fact]
    public async Task A_demo_guest_is_never_the_request_s_user_so_no_other_endpoint_sees_one()
    {
        await using var host = new TestHost(On);
        var schemes = host.Services.GetRequiredService<IAuthenticationSchemeProvider>();
        Assert.Null(await schemes.GetDefaultAuthenticateSchemeAsync());
        Assert.Null(await schemes.GetDefaultChallengeSchemeAsync());
    }

    [Fact]
    public async Task The_member_guest_reaches_no_hidden_file_by_any_spelling()
    {
        await using var host = new TestHost(On);
        var member = await host.MemberGuestAsync();
        foreach (var path in new[]
                 {
                     "/demo/files/103/UPLOAD-LOG.TXT", "/demo/files/103/upload-log.txt/", "/demo/files/103/upload%2Dlog.txt",
                     "/demo/files/0103/upload-log.txt", "/demo/files/103/..%2F102%2Fbot-log.txt", "/demo/files/0102/bot-log.txt",
                     "/demo/files/102/bot-log.txt", "/demo/member/tickets/0102",
                 })
        {
            var r = await member.GetAsync(path, Ct);
            Assert.True(r.StatusCode == HttpStatusCode.NotFound, $"{path}: {r.StatusCode}");
        }
        using var head = new HttpRequestMessage(HttpMethod.Head, "/demo/files/103/upload-log.txt");
        Assert.NotEqual(HttpStatusCode.OK, (await member.SendAsync(head, Ct)).StatusCode);

        var file = await member.GetAsync("/demo/files/103/screenshot.png", Ct);
        Assert.Equal("image/png", file.Content.Headers.ContentType?.MediaType);
        Assert.Equal("nosniff", string.Join(",", file.Headers.GetValues("X-Content-Type-Options")));
    }

    [Fact]
    public async Task After_a_deploy_replaces_the_keys_an_old_demo_cookie_ends_with_the_reason()
    {
        // A container replaced by a deploy starts with new Data Protection keys, so it can't open an old cookie.
        string cookie;
        await using (var before = new TestHost(s => s.AddDataProtection().UseEphemeralDataProtectionProvider(), On))
        {
            var staff = before.Browser();
            var open = await staff.GetAsync("/demo", Ct);
            cookie = open.Headers.GetValues("Set-Cookie").Single().Split(';')[0];
        }
        await using var after = new TestHost(s => s.AddDataProtection().UseEphemeralDataProtectionProvider(), On);

        foreach (var method in new[] { HttpMethod.Get, HttpMethod.Post })
        {
            using var request = new HttpRequestMessage(method, method == HttpMethod.Get ? "/demo/inbox" : "/demo/inbox/103/replies");
            request.Headers.Add("Cookie", cookie);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            var r = await after.Browser().SendAsync(request, Ct);
            Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
            Assert.Contains("The demo session ended. Open it again.", await r.Content.ReadAsStringAsync(Ct));
        }
    }

    [Fact]
    public async Task Turned_off_the_about_page_sets_no_cookie_and_the_next_demo_page_still_says_why()
    {
        await using var host = new TestHost(On);
        var staff = await host.StaffGuestAsync();
        host.Services.GetRequiredService<IConfiguration>()["Support:Demo:Enabled"] = "false";

        var about = await staff.GetAsync("/about", Ct);
        Assert.Equal(HttpStatusCode.OK, about.StatusCode);
        Assert.False(about.Headers.Contains("Set-Cookie"));

        var r = await staff.GetAsync("/demo/inbox", Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
        Assert.Contains("The demo is over.", await r.Content.ReadAsStringAsync(Ct));
    }

    [Fact]
    public async Task Behind_a_proxy_the_named_client_header_keys_the_limit_and_IPv6_counts_by_its_64()
    {
        await using var host = new TestHost(On, ("Support:Demo:OpensPerMinute", "2"), ("Support:Proxy:ClientIpHeader", "X-Real-IP"));
        // The same client behind changing proxy hops is one client.
        for (var hop = 1; hop <= 2; hop++)
            Assert.Equal(HttpStatusCode.Redirect, (await host.Browser(("X-Real-IP", "198.51.100.1"), ("X-Forwarded-For", $"198.51.100.1, 10.0.0.{hop}")).GetAsync("/demo", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await host.Browser(("X-Real-IP", "198.51.100.1"), ("X-Forwarded-For", "198.51.100.1, 10.0.0.3")).GetAsync("/demo", Ct)).StatusCode);
        // Another client behind the same hop is not refused because of the first.
        Assert.Equal(HttpStatusCode.Redirect, (await host.Browser(("X-Real-IP", "198.51.100.2"), ("X-Forwarded-For", "198.51.100.2, 10.0.0.3")).GetAsync("/demo", Ct)).StatusCode);

        // One IPv6 network can't rotate its own addresses around the limit.
        Assert.Equal(HttpStatusCode.Redirect, (await host.Browser(("X-Real-IP", "2001:db8::1")).GetAsync("/demo", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Redirect, (await host.Browser(("X-Real-IP", "2001:db8::2")).GetAsync("/demo", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await host.Browser(("X-Real-IP", "2001:db8::3")).GetAsync("/demo", Ct)).StatusCode);
    }

    [Fact]
    public async Task Reading_every_page_leaves_the_sample_unchanged()
    {
        await using var host = new TestHost(On);
        var before = DemoSample.Fingerprint();
        var staff = await host.StaffGuestAsync();
        var member = await host.MemberGuestAsync();
        foreach (var n in DemoSample.Current.Tickets.Select(t => t.Number))
        {
            await staff.GetAsync($"/demo/inbox/{n}", Ct);
            await member.GetAsync($"/demo/member/tickets/{n}", Ct);
        }
        foreach (var path in new[] { "/demo/inbox", "/demo/settings" }) await staff.GetAsync(path, Ct);
        foreach (var path in new[] { "/demo/member/tickets", "/demo/member/new" }) await member.GetAsync(path, Ct);
        Assert.Equal(before, DemoSample.Fingerprint());
    }

    [Fact]
    public async Task Turning_the_demo_off_ends_its_sessions_on_their_next_request()
    {
        await using var host = new TestHost(On);
        var staff = await host.StaffGuestAsync();
        Assert.Equal(HttpStatusCode.OK, (await staff.GetAsync("/demo/inbox", Ct)).StatusCode);

        host.Services.GetRequiredService<IConfiguration>()["Support:Demo:Enabled"] = "false";

        var r = await staff.GetAsync("/demo/inbox", Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
        Assert.Contains("The demo is over.", await r.Content.ReadAsStringAsync(Ct));
        Assert.Equal(HttpStatusCode.NotFound, (await host.Browser().GetAsync("/demo", Ct)).StatusCode);
        Assert.DoesNotContain("/demo", await host.Browser().GetStringAsync("/about", Ct));
    }

    [Fact]
    public async Task A_session_on_an_older_sample_is_signed_out_with_the_reason()
    {
        await using var host = new TestHost(On);
        var options = host.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(DemoSession.Scheme);
        var identity = new ClaimsIdentity(
            [new Claim(DemoSession.GuestClaim, DemoSession.StaffGuest), new Claim(DemoSession.SampleClaim, "0-old")],
            DemoSession.Scheme);
        var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity),
            new AuthenticationProperties { ExpiresUtc = DateTimeOffset.UtcNow.AddHours(1) }, DemoSession.Scheme);
        var browser = host.Browser();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/demo/inbox");
        request.Headers.Add("Cookie", $"{DemoSession.CookieName}={options.TicketDataFormat.Protect(ticket)}");

        var r = await browser.SendAsync(request, Ct);
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
        Assert.Contains("The demo was updated. Open it again.", await r.Content.ReadAsStringAsync(Ct));
    }

    /// <summary>A demo cookie sealed with the host's own keys, for a sample version and an expiry of the test's choosing.</summary>
    private static string SealedCookie(TestHost host, string guest, string sample, DateTimeOffset expires)
    {
        var options = host.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(DemoSession.Scheme);
        var identity = new ClaimsIdentity(
            [new Claim(DemoSession.GuestClaim, guest), new Claim(DemoSession.SampleClaim, sample)], DemoSession.Scheme);
        var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity),
            new AuthenticationProperties { ExpiresUtc = expires }, DemoSession.Scheme);
        return $"{DemoSession.CookieName}={options.TicketDataFormat.Protect(ticket)}";
    }

    private static async Task<HttpResponseMessage> WithCookieAsync(TestHost host, HttpMethod method, string path, string cookie)
    {
        using var request = new HttpRequestMessage(method, path);
        request.Headers.Add("Cookie", cookie);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return await host.Browser().SendAsync(request, Ct);
    }

    [Fact]
    public async Task The_cookie_outlives_the_two_hour_session_so_an_ended_one_is_told_why()
    {
        await using var host = new TestHost(On);
        var open = await host.Browser().GetAsync("/demo", Ct);
        var setCookie = open.Headers.GetValues("Set-Cookie").Single();
        Assert.Contains("max-age=86400", setCookie, StringComparison.OrdinalIgnoreCase);

        var options = host.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(DemoSession.Scheme);
        var ticket = options.TicketDataFormat.Unprotect(Uri.UnescapeDataString(setCookie.Split(';')[0].Split('=', 2)[1]))!;
        Assert.InRange(ticket.Properties.ExpiresUtc!.Value, DateTimeOffset.UtcNow.AddMinutes(119), DateTimeOffset.UtcNow.AddMinutes(121));

        // Past the two hours, the browser still sends the cookie, and the server says the session ended.
        var expired = SealedCookie(host, DemoSession.StaffGuest, DemoSample.Version, DateTimeOffset.UtcNow.AddMinutes(-1));
        var r = await WithCookieAsync(host, HttpMethod.Get, "/demo/inbox", expired);
        Assert.Equal(HttpStatusCode.Unauthorized, r.StatusCode);
        var body = JsonNode.Parse(await r.Content.ReadAsStringAsync(Ct))!;
        Assert.Equal("The demo session ended. Open it again.", body["detail"]!.GetValue<string>());
        Assert.Equal("/demo", body["href"]!.GetValue<string>());
    }

    [Fact]
    public async Task Opening_the_demo_replaces_a_dead_cookie_in_one_step()
    {
        await using var host = new TestHost(On);
        var cases = new (string Path, string Cookie, string Landing)[]
        {
            ("/demo", $"{DemoSession.CookieName}=garbage", "/demo/inbox"),
            ("/demo/member", SealedCookie(host, DemoSession.StaffGuest, "0-old", DateTimeOffset.UtcNow.AddHours(1)), "/demo/member/tickets"),
            ("/demo", SealedCookie(host, DemoSession.MemberGuest, DemoSample.Version, DateTimeOffset.UtcNow.AddMinutes(-5)), "/demo/inbox"),
            ("/demo/", $"{DemoSession.CookieName}=garbage", "/demo/inbox"),
            ("/demo/member/", $"{DemoSession.CookieName}=garbage", "/demo/member/tickets"),
        };
        foreach (var (path, cookie, landing) in cases)
        {
            var r = await WithCookieAsync(host, HttpMethod.Get, path, cookie);
            Assert.True(r.StatusCode == HttpStatusCode.Redirect, $"{path}: {r.StatusCode}");
            Assert.Equal(landing, r.Headers.Location?.OriginalString);
            Assert.StartsWith(DemoSession.CookieName + "=", r.Headers.GetValues("Set-Cookie").Single());
        }

        // Turned off, opening with a dead cookie says the demo is over.
        host.Services.GetRequiredService<IConfiguration>()["Support:Demo:Enabled"] = "false";
        foreach (var path in new[] { "/demo", "/demo/inbox" })
        {
            var off = await WithCookieAsync(host, HttpMethod.Get, path, $"{DemoSession.CookieName}=garbage");
            Assert.Equal(HttpStatusCode.Unauthorized, off.StatusCode);
            Assert.Contains("The demo is over.", await off.Content.ReadAsStringAsync(Ct));
        }
    }

    [Theory]
    [InlineData(null, "198.51.100.1", "203.0.113.5")]
    [InlineData("X-Real-IP", "198.51.100.1", "198.51.100.1")]
    [InlineData("X-Real-IP", "203.0.113.77, 198.51.100.9", "198.51.100.9")]
    [InlineData("X-Real-IP", "not-an-address", "203.0.113.5")]
    [InlineData("X-Real-IP", "2001:db8:1:2:3:4:5:6", "2001:db8:1:2::/64")]
    [InlineData("X-Real-IP", "::ffff:198.51.100.4", "198.51.100.4")]
    [InlineData("X-Real-IP", "198.51.100.1:443", "198.51.100.1")]
    [InlineData("X-Real-IP", "198.51.100.1,", "198.51.100.1")]
    [InlineData("X-Real-IP", "[2001:db8::1]:443", "2001:db8::/64")]
    [InlineData("X-Real-IP", "fe80::1%eth0", "fe80::/64")]
    [InlineData("X-Real-IP", " , ", "203.0.113.5")]
    public void The_rate_limit_keys_on_the_client_the_operator_trusts(string? header, string value, string expected)
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(
            header is null ? [] : [new KeyValuePair<string, string?>("Support:Proxy:ClientIpHeader", header)]).Build();
        var ctx = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddSingleton<IConfiguration>(config).BuildServiceProvider(),
        };
        ctx.Connection.RemoteIpAddress = IPAddress.Parse("203.0.113.5");
        ctx.Request.Headers["X-Real-IP"] = value;
        Assert.Equal(expected, DemoSession.ClientKey(ctx));
    }

    [Fact]
    public void Repeated_header_lines_key_on_the_nearest_proxy_s_value()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(
            [new KeyValuePair<string, string?>("Support:Proxy:ClientIpHeader", "X-Real-IP")]).Build();
        var ctx = new DefaultHttpContext { RequestServices = new ServiceCollection().AddSingleton<IConfiguration>(config).BuildServiceProvider() };
        ctx.Request.Headers["X-Real-IP"] = new Microsoft.Extensions.Primitives.StringValues(["9.9.9.9", "5.6.7.8"]);
        Assert.Equal("5.6.7.8", DemoSession.ClientKey(ctx));
    }

    [Fact]
    public async Task A_dead_demo_cookie_never_refuses_anything_outside_the_demo_and_a_live_one_is_never_renewed()
    {
        await using var host = new TestHost(On);
        var expired = SealedCookie(host, DemoSession.StaffGuest, DemoSample.Version, DateTimeOffset.UtcNow.AddMinutes(-1));
        // Outside the demo the dead cookie is ignored: the ordinary answer, no demo reason, no cookie change.
        var outside = await WithCookieAsync(host, HttpMethod.Post, "/nowhere", expired);
        Assert.Equal(HttpStatusCode.NotFound, outside.StatusCode);
        Assert.False(outside.Headers.Contains("Set-Cookie"));

        var live = SealedCookie(host, DemoSession.StaffGuest, DemoSample.Version, DateTimeOffset.UtcNow.AddHours(1));
        var read = await WithCookieAsync(host, HttpMethod.Get, "/demo/inbox", live);
        Assert.Equal(HttpStatusCode.OK, read.StatusCode);
        Assert.False(read.Headers.Contains("Set-Cookie"));

        var leave = await WithCookieAsync(host, HttpMethod.Post, "/demo/leave", live);
        var cleared = leave.Headers.GetValues("Set-Cookie").Single();
        Assert.Contains("expires=Thu, 01 Jan 1970", cleared);
        Assert.DoesNotContain("max-age", cleared, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_demo_guest_never_becomes_the_request_s_user()
    {
        await using var host = new TestHost(s => s.AddTransient<IStartupFilter, UserProbe>(), On);
        var staff = await host.StaffGuestAsync();
        var r = await staff.GetAsync("/demo/inbox", Ct);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Equal("False", r.Headers.GetValues("X-Probe-User").Single());
    }

    /// <summary>Reports, as the response starts, whether anything in the pipeline made the request's user signed in.</summary>
    private sealed class UserProbe : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (ctx, nxt) =>
            {
                ctx.Response.OnStarting(() =>
                {
                    ctx.Response.Headers["X-Probe-User"] = (ctx.User.Identity?.IsAuthenticated ?? false).ToString();
                    return Task.CompletedTask;
                });
                await nxt();
            });
            next(app);
        };
    }

    [Fact]
    public async Task The_demo_is_never_indexed_and_its_cookie_is_host_bound()
    {
        await using var host = new TestHost(On);
        var b = host.Browser();
        var open = await b.GetAsync("/demo", Ct);
        Assert.Equal("noindex, nofollow", string.Join(",", open.Headers.GetValues("X-Robots-Tag")));
        var cookie = Assert.Single(open.Headers.GetValues("Set-Cookie"));
        Assert.StartsWith(DemoSession.CookieName + "=", cookie);
        Assert.StartsWith("__Host-", DemoSession.CookieName);
        Assert.Contains("secure", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("path=/", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=lax", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("domain=", cookie, StringComparison.OrdinalIgnoreCase);

        foreach (var path in new[] { "/demo/inbox", "/demo/inbox/103", "/demo/settings" })
            Assert.Equal("noindex, nofollow", string.Join(",", (await b.GetAsync(path, Ct)).Headers.GetValues("X-Robots-Tag")));
        var refused = await b.PostAsync("/demo/inbox/103/replies", null, Ct);
        Assert.Equal("noindex, nofollow", string.Join(",", refused.Headers.GetValues("X-Robots-Tag")));
        var member = await host.Browser().GetAsync("/demo/member", Ct);
        Assert.Equal("noindex, nofollow", string.Join(",", member.Headers.GetValues("X-Robots-Tag")));
    }

    [Fact]
    public async Task Opening_the_demo_is_rate_limited_per_client()
    {
        await using var host = new TestHost(On, ("Support:Demo:OpensPerMinute", "2"), ("Support:Proxy:ForwardedForHops", "1"));
        for (var i = 0; i < 2; i++)
            Assert.Equal(HttpStatusCode.Redirect, (await host.Browser("203.0.113.1").GetAsync("/demo", Ct)).StatusCode);
        var refused = await host.Browser("203.0.113.1").GetAsync("/demo/member", Ct);
        Assert.Equal(HttpStatusCode.TooManyRequests, refused.StatusCode);
        Assert.Contains("Try again in a minute", await refused.Content.ReadAsStringAsync(Ct));
        Assert.Equal("60", refused.Headers.RetryAfter?.Delta?.TotalSeconds.ToString());
        // Another client is unaffected.
        Assert.Equal(HttpStatusCode.Redirect, (await host.Browser("203.0.113.2").GetAsync("/demo", Ct)).StatusCode);
    }

    private static async Task AssertRefusedAsync(HttpResponseMessage r, string what)
    {
        Assert.True(r.StatusCode == HttpStatusCode.Forbidden, $"{what}: {r.StatusCode}");
        var body = JsonNode.Parse(await r.Content.ReadAsStringAsync(Ct))!;
        Assert.Equal("demo", body["code"]!.GetValue<string>());
        Assert.StartsWith(Refusal, body["detail"]!.GetValue<string>());
        Assert.Contains("deploy your own", body["detail"]!.GetValue<string>());
    }

    /// <summary>Every mapped route that answers a method other than GET or HEAD, with its parameters filled in.</summary>
    private static List<(string Method, string Path)> MappedWrites(TestHost host)
    {
        var source = host.Services.GetRequiredService<EndpointDataSource>();
        var writes = new List<(string, string)>();
        foreach (var endpoint in source.Endpoints.OfType<RouteEndpoint>())
        {
            var methods = endpoint.Metadata.GetMetadata<IHttpMethodMetadata>()?.HttpMethods ?? ["POST"];
            var path = "/" + Regex.Replace(endpoint.RoutePattern.RawText!.TrimStart('/'), "\\{[^}]+\\}", "103");
            foreach (var m in methods.Where(m => m is not ("GET" or "HEAD"))) writes.Add((m, path));
        }
        return writes;
    }
}
