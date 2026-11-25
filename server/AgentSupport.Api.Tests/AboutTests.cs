using System.Net;
using System.Text.RegularExpressions;
using Xunit;
using static AgentSupport.Api.Tests.TestHost;

namespace AgentSupport.Api.Tests;

/// <summary>The about page (docs/specs/about.md): the product presents itself at <c>/about</c>.</summary>
public sealed class AboutTests
{
    private static readonly string[] Sections = ["what", "covers", "try", "install", "run", "licence", "code"];

    [Fact]
    public async Task About_holds_every_section_each_reachable_from_the_side_nav_and_the_section_menu()
    {
        await using var host = new TestHost();
        var r = await host.Browser().GetAsync("/about", Ct);

        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        Assert.Equal("text/html", r.Content.Headers.ContentType?.MediaType);
        var html = await r.Content.ReadAsStringAsync(Ct);
        foreach (var id in Sections)
        {
            Assert.Contains($"<section id=\"{id}\"", html);
            // Twice: the side nav (desktop) and the section menu (phone).
            Assert.Equal(2, Regex.Matches(html, $"href=\"#{id}\"").Count);
        }
        Assert.Contains("Propose", html);
        Assert.Contains("Reply", html);
        Assert.Contains("Full", html);
        Assert.Contains("MCP", html);
        Assert.Contains("Discord", html);
        Assert.Contains("docker compose up", html);
        Assert.Contains("https://github.com/LilyHatvani/agent-support", html);
    }

    [Fact]
    public async Task About_says_it_is_pre_release_and_offers_no_deploy_button_for_an_unpublished_template()
    {
        await using var host = new TestHost();
        var html = await host.Browser().GetStringAsync("/about", Ct);

        Assert.Contains("pre-release", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("railway.com/new/template", html);
        Assert.Contains("docs/self-host/railway-template.md", html);
    }

    [Fact]
    public async Task About_sets_no_cookie_and_loads_nothing_from_another_host_and_nothing_inline()
    {
        await using var host = new TestHost();
        var r = await host.Browser().GetAsync("/about", Ct);
        var html = await r.Content.ReadAsStringAsync(Ct);

        Assert.False(r.Headers.Contains("Set-Cookie"));
        var csp = string.Join(";", r.Headers.GetValues("Content-Security-Policy"));
        Assert.Contains("script-src 'self'", csp);
        Assert.Contains("style-src 'self'", csp);
        Assert.Contains("default-src 'none'", csp);

        // Every script, stylesheet and image comes from this host; links to other hosts are only anchors.
        foreach (Match m in Regex.Matches(html, "<(script|link|img)\\b[^>]*\\b(src|href)=\"([^\"]+)\""))
            Assert.StartsWith("/", m.Groups[3].Value);
        Assert.DoesNotMatch("<script(?![^>]*\\bsrc=)", html);
        Assert.DoesNotContain("<style", html);
        Assert.DoesNotMatch("\\sstyle=", html);
        Assert.DoesNotMatch("\\son[a-z]+=", html);

        foreach (var asset in new[] { "/assets/site.css", "/assets/site.js" })
            Assert.Equal(HttpStatusCode.OK, (await host.Browser().GetAsync(asset, Ct)).StatusCode);
    }

    [Fact]
    public async Task About_states_the_licence_and_carries_the_Required_Notice_from_LICENSE()
    {
        await using var host = new TestHost();
        var html = await host.Browser().GetStringAsync("/about", Ct);

        Assert.Contains("PolyForm Noncommercial", html);
        Assert.Contains("1.0.0", html);
        Assert.Contains("source-available", html);
        Assert.Contains("not open source", html);
        Assert.Contains("commercial licence", html);
        var notice = File.ReadLines(Path.Combine(RepoRoot(), "LICENSE")).First();
        Assert.StartsWith("Required Notice:", notice);
        Assert.Contains(System.Net.WebUtility.HtmlEncode(notice), html);
    }

    [Fact]
    public async Task About_is_indexable_and_the_root_leads_to_it()
    {
        await using var host = new TestHost();
        var r = await host.Browser().GetAsync("/about", Ct);
        Assert.False(r.Headers.Contains("X-Robots-Tag"));
        var html = await r.Content.ReadAsStringAsync(Ct);
        Assert.Contains("<meta property=\"og:title\"", html);
        Assert.Contains("<meta property=\"og:description\"", html);

        var root = await host.Browser().GetAsync("/", Ct);
        Assert.Equal(HttpStatusCode.Redirect, root.StatusCode);
        Assert.Equal("/about", root.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task About_names_the_version_this_instance_runs()
    {
        await using var host = new TestHost();
        var html = await host.Browser().GetStringAsync("/about", Ct);
        var version = await host.Browser().GetStringAsync("/version", Ct);
        var v = Regex.Match(version, "\"version\":\"([^\"]+)\"").Groups[1].Value;
        Assert.Contains(v.Split('+')[0], html);
    }

    [Fact]
    public async Task With_the_demo_off_Try_it_links_the_README_and_shows_no_demo_buttons()
    {
        await using var host = new TestHost();
        var html = await host.Browser().GetStringAsync("/about", Ct);

        Assert.DoesNotContain("/demo", html);
        Assert.Contains("<section id=\"try\"", html);
        Assert.Contains("https://github.com/LilyHatvani/agent-support#readme", html);
    }

    [Fact]
    public async Task With_the_demo_on_Try_it_offers_both_sides_built_from_the_public_url()
    {
        await using var host = new TestHost(("Support:Demo:Enabled", "true"), ("Support:PublicUrl", "https://desk.example.org/"));
        var html = await host.Browser().GetStringAsync("/about", Ct);

        Assert.Contains("href=\"https://desk.example.org/demo\"", html);
        Assert.Contains("href=\"https://desk.example.org/demo/member\"", html);
        Assert.Contains("See it as staff", html);
        Assert.Contains("See it as a member", html);
    }

    [Fact]
    public async Task Who_runs_this_desk_shows_only_when_the_name_and_a_safe_contact_are_both_set()
    {
        await using (var none = new TestHost())
            Assert.DoesNotContain("This desk is run by", await none.Browser().GetStringAsync("/about", Ct));

        await using (var nameOnly = new TestHost(("Support:Instance:Name", "The Workbench")))
            Assert.DoesNotContain("This desk is run by", await nameOnly.Browser().GetStringAsync("/about", Ct));

        await using (var both = new TestHost(("Support:Instance:Name", "<b>The Workbench</b>"),
                         ("Support:Instance:ContactUrl", "https://workbench.example.org/contact")))
        {
            var html = await both.Browser().GetStringAsync("/about", Ct);
            Assert.Contains("This desk is run by &lt;b&gt;The Workbench&lt;/b&gt;", html);
            Assert.Contains("href=\"https://workbench.example.org/contact\"", html);
        }

        await using (var script = new TestHost(("Support:Instance:Name", "X"), ("Support:Instance:ContactUrl", "javascript:alert(1)")))
        {
            var html = await script.Browser().GetStringAsync("/about", Ct);
            Assert.DoesNotContain("javascript:", html);
            Assert.DoesNotContain("This desk is run by", html);
        }
    }

    [Theory]
    [InlineData("javascript:alert(1)")]
    [InlineData("  JAVASCRIPT:alert(1)")]
    [InlineData("java\tscript:alert(1)")]
    [InlineData("data:text/html,<script>alert(1)</script>")]
    [InlineData("//evil.example")]
    [InlineData("/\\evil.example")]
    [InlineData("/ok\\..\\evil")]
    [InlineData("/\t/evil.example")]
    [InlineData("/\n/evil.example")]
    [InlineData("/\r/evil.example")]
    [InlineData("/\u0000/x")]
    [InlineData("/\u007F/x")]
    [InlineData("/\u0085/x")]
    [InlineData("file:///etc/passwd")]
    public void A_link_that_could_run_script_or_leave_for_another_host_is_never_printed(string url) =>
        Assert.Null(AgentSupport.Web.Html.SafeHref(url));

    [Theory]
    [InlineData("https://workbench.example.org/contact", "https://workbench.example.org/contact")]
    [InlineData("mailto:help@workbench.example.org", "mailto:help@workbench.example.org")]
    [InlineData("/about", "/about")]
    public void An_ordinary_link_is_kept(string url, string expected) =>
        Assert.Equal(expected, AgentSupport.Web.Html.SafeHref(url));

    [Fact]
    public async Task A_public_url_that_isn_t_http_is_never_printed()
    {
        await using var host = new TestHost(("Support:Demo:Enabled", "true"), ("Support:PublicUrl", "javascript:alert(1)//\"x"));
        var html = await host.Browser().GetStringAsync("/about", Ct);
        Assert.DoesNotContain("javascript:", html);
        Assert.Contains("href=\"/demo\"", html);
    }

    [Fact]
    public async Task Turned_off_the_about_page_is_not_found()
    {
        await using var host = new TestHost(("Support:About:Enabled", "false"));
        Assert.Equal(HttpStatusCode.NotFound, (await host.Browser().GetAsync("/about", Ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await host.Browser().GetAsync("/", Ct)).StatusCode);
    }

    internal static string RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "LICENSE"))) dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("No LICENSE above the test's directory.");
    }
}
