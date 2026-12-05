using System.Text;
using AgentSupport.Demo;
using static AgentSupport.Web.Html;

namespace AgentSupport.About;

/// <summary>
/// The about page (docs/specs/about.md): what Agent Support is, what it covers, the licence, how to install and run
/// it, where the code is, and the demo. Served by the product with no session, no cookie and no database, so it
/// always describes the version that serves it. On unless <c>Support__About__Enabled=false</c>.
/// </summary>
internal static class AboutPage
{
    public const string Repository = "https://github.com/LilyHatvani/agent-support";

    /// <summary>The first line of LICENSE, which the licence asks to travel with every copy (a test keeps them equal).</summary>
    public const string RequiredNotice = "Required Notice: Copyright 2026 Lenka Scherfel (https://github.com/LilyHatvani)";

    private const string Description =
        "A help desk your AI works in: tickets from Discord and the web in one place, worked by the AI your team " +
        "already uses, at the level you give it.";

    public static bool Enabled(IConfiguration config) => config.GetValue("Support:About:Enabled", true);

    /// <summary>Where the console's footer link "Runs Agent Support" points: this page, or the repository when it's off.</summary>
    public static string FooterHref(IConfiguration config) => Enabled(config) ? "/about" : Repository;

    public static void Map(WebApplication app)
    {
        app.MapGet("/about", (IConfiguration config) => Enabled(config) ? Result(Render(config)) : Results.NotFound());
        app.MapGet("/", (IConfiguration config) => Enabled(config) ? Results.Redirect("/about") : Results.NotFound());
    }

    private static readonly (string Id, string Title)[] Sections =
    [
        ("what", "What it is"), ("covers", "What it covers"), ("try", "Try it"), ("install", "Install"),
        ("run", "Run it yourself"), ("licence", "Licence"), ("code", "The code"),
    ];

    public static string Render(IConfiguration config)
    {
        var version = BuildInfo.Version.Split('+')[0];
        var commit = BuildInfo.Commit;
        var publicUrl = PublicUrl(config);
        var demoOn = DemoSettings.Enabled(config);

        var nav = new StringBuilder();
        foreach (var (id, title) in Sections) nav.Append($"<li><a href=\"#{id}\">{H(title)}</a></li>");

        var head = new StringBuilder()
            .Append("<meta property=\"og:type\" content=\"website\">\n")
            .Append("<meta property=\"og:title\" content=\"Agent Support\">\n")
            .Append($"<meta property=\"og:description\" content=\"{H(Description)}\">\n");
        if (publicUrl is not null)
            head.Append($"<meta property=\"og:url\" content=\"{H(publicUrl + "/about")}\">\n")
                .Append($"<link rel=\"canonical\" href=\"{H(publicUrl + "/about")}\">\n");

        var body = new StringBuilder();
        body.Append($"""
            <header class="site-header">
              <a class="brand" href="/about">Agent Support</a>
              <span class="tag">pre-release · {H(version)}</span>
              {ThemeSwitch}
            </header>
            <details class="section-menu">
              <summary>Sections</summary>
              <ul>{nav}</ul>
            </details>
            <div class="about">
              <nav class="side-nav" aria-label="Sections"><ul>{nav}</ul></nav>
              <main>
            """);

        body.Append($"""
            <section id="what">
              <h1>A help desk your AI works in</h1>
              <p class="lead">Tickets from Discord and the web land in one place, and the AI your team already uses
              (claude.ai, ChatGPT, Claude Code or any MCP client) works them at the level you give it.</p>
              <p class="note"><strong>Status: pre-release.</strong> This page describes what Agent Support is built to do.
              The ticket engine, the console, the Discord bot and the MCP door are still arriving, milestone by
              milestone; the <a href="{Repository}/blob/develop/docs/ROADMAP.md">roadmap</a> says which are done. Today
              the service answers its health and version, serves this page and, where it's turned on, a demo.</p>
              <h2>Who it's for</h2>
              <ul>
                <li><strong>Discord communities that want a real ticket desk:</strong> a panel, private tickets, a web
                portal for people who'd rather not use Discord, and history that doesn't vanish with a channel.</li>
                <li><strong>Communities whose staff already work with an AI</strong> and want it drafting, or answering
                the routine questions, with their hand on what goes out.</li>
                <li><strong>Communities that want it their own:</strong> the same software on their own server, with
                their own bot, their own database and nothing reporting home.</li>
              </ul>
            </section>

            <section id="covers">
              <h2>What it covers</h2>
              <h3>Agent levels</h3>
              <p>Each AI connection gets a level. A new one starts at Propose.</p>
              <div class="table-wrap"><table>
                <thead><tr><th>Level</th><th>The agent can</th><th>A person still</th></tr></thead>
                <tbody>
                  <tr><td><strong>Propose</strong> (default)</td><td>read tickets, search past ones, draft replies, write
                  internal notes, suggest category, priority, tags and assignee</td><td>sends every reply</td></tr>
                  <tr><td><strong>Reply</strong></td><td>also send replies, after your send hold, and mark tickets it
                  answered as waiting or resolved</td><td>closes, assigns and sorts</td></tr>
                  <tr><td><strong>Full</strong></td><td>also close, reopen, assign and sort tickets</td><td>holds the lines
                  below</td></tr>
                </tbody>
              </table></div>
              <p><strong>At every level, a person keeps:</strong> revealing who a hidden requester is, erasure, exports,
              deleting anything, staff and roles, Discord settings, and the agents' own levels. Above its level, an
              agent's action becomes an approval request you answer with one click.</p>
              <h3>Discord and web tickets</h3>
              <p>A ticket panel in your server opens private ticket channels; a web portal serves people who'd rather
              not use Discord. Both land in one inbox with one history.</p>
              <h3>MCP</h3>
              <p>Connect claude.ai, ChatGPT, Claude Code or any MCP client. The server never calls a model: your agent
              comes to it. No AI bill from the desk, and no model you didn't choose.</p>
              <h3>Honest about undo</h3>
              <p>An agent's reply waits out a short send hold with a Stop button. Once a requester may have read it, it
              can be retracted, not undone, and the product says exactly that. Every message an agent sends is labelled
              as AI, and a requester can always ask for a person.</p>
              <h3>Hosted and self-hosted</h3>
              <p>One image, the same features. A hosted instance is planned for communities that don't want to run
              anything; anyone can run their own. Moving a community from one instance to another is planned as one
              export and one import.</p>
            </section>
            """);

        body.Append("<section id=\"try\">\n<h2>Try it</h2>\n");
        if (demoOn)
        {
            var root = publicUrl ?? "";
            body.Append($"""
                <p>A sample community's desk, from both sides. Look around as much as you like: nothing in the demo can
                be sent or changed.</p>
                <div class="actions">
                  <a class="button primary" href="{H(root + "/demo")}">See it as staff</a>
                  <a class="button" href="{H(root + "/demo/member")}">See it as a member</a>
                </div>
                <p class="small">As staff: the inbox, tickets in every status, internal notes and settings. As a member:
                your tickets, their threads and the new-ticket form. The demo shows a preview of the console, which is
                still being built.</p>
                """);
        }
        else
        {
            body.Append($"""
                <p>This instance doesn't run the demo. The <a href="{Repository}#readme">README</a> says where to find
                one, and what each side shows.</p>
                """);
        }
        body.Append("</section>\n");

        body.Append($"""
            <section id="install">
              <h2>Install</h2>
              <h3>Anywhere Docker runs</h3>
              <p>Postgres and the service, from the repository:</p>
              <div class="code-block">
                <pre id="compose-steps"><code>git clone {Repository}.git
            cd agent-support
            cp .env.example .env
            docker compose up --build</code></pre>
                <button type="button" class="button small" data-copy="compose-steps" hidden>Copy</button>
              </div>
              <p>Then open <code>http://localhost:8080</code>. Today that serves this page, <code>/healthz</code> and
              <code>/version</code>; the setup page arrives with sign-in.</p>
              <h3>One click on Railway</h3>
              <p>A Railway template is planned: the service, the Discord bot, Postgres and a bucket from one image, every
              secret generated for you. It isn't published yet, so there is no Deploy button here. What it will set up,
              and its first-run steps: <a href="{Repository}/blob/develop/docs/self-host/railway-template.md">the
              template plan</a>.</p>
            </section>

            <section id="run">
              <h2>Run it yourself</h2>
              <ul>
                <li><strong>Updates:</strong> released images carry a version tag; pin one and move up when you choose.
                On Railway, Auto Updates will take patch releases inside your maintenance window.</li>
                <li><strong>Backups:</strong> your data is Postgres and the bucket. Back up both.</li>
                <li><strong>Discord:</strong> your own bot from your own Discord application, with the Message Content
                intent so ticket channels can be relayed.</li>
                <li><strong>Nothing reporting home:</strong> no telemetry, no licence check, no update ping. A
                self-hosted instance only talks to the hosts you configure.</li>
              </ul>
              <p>The self-host docs live in the repository: <a href="{Repository}/tree/develop/docs/self-host">docs/self-host</a>.</p>
            </section>

            <section id="licence">
              <h2>Licence</h2>
              <p><strong>Source-available, free for noncommercial use</strong>, under the
              <a href="https://polyformproject.org/licenses/noncommercial/1.0.0/">PolyForm Noncommercial License 1.0.0</a>.
              In plain words:</p>
              <ul>
                <li>You may run it, read it and change it for any noncommercial purpose: your community's desk, a club,
                a school, a charity, a hobby.</li>
                <li>Any commercial use needs a commercial licence from the owner. That includes selling hosting of it, a
                paid fork, and a company running it for its own business.</li>
                <li>It is source-available, not open source in the OSI sense.</li>
              </ul>
              <p>Commercial enquiries: <a href="{Repository}#commercial-licensing">the README's licensing section</a>.
              Contributions need the <a href="{Repository}/blob/develop/CLA.md">contributor licence agreement</a>, so the
              owner can offer commercial licences next to the free one.</p>
              <p class="notice">{H(RequiredNotice)}</p>
            </section>

            <section id="code">
              <h2>The code</h2>
              <p>The repository: <a href="{Repository}">{H(Repository.Replace("https://", ""))}</a>
              · <a href="{Repository}/releases">releases</a></p>
              <p>This instance runs version <code>{H(version)}</code>
            """);
        if (commit is not null)
            body.Append($", commit <a href=\"{Repository}/commit/{H(commit)}\"><code>{H(commit[..Math.Min(7, commit.Length)])}</code></a>");
        body.Append(".</p>\n</section>\n");

        var instanceName = config["Support:Instance:Name"];
        var contact = SafeHref(config["Support:Instance:ContactUrl"]);
        if (!string.IsNullOrWhiteSpace(instanceName) && contact is not null && !contact.StartsWith('/'))
        {
            body.Append($"""
                <section id="who" class="who">
                  <p>This desk is run by {H(instanceName)}. For help with a ticket here, <a href="{H(contact)}">ask them</a>.</p>
                </section>
                """);
        }

        body.Append("""
              </main>
            </div>
            <footer class="site-footer"><p>Agent Support · PolyForm Noncommercial 1.0.0</p></footer>
            """);

        return Page("Agent Support", Description, body.ToString(), head.ToString(), "about-page");
    }

    /// <summary><c>Support__PublicUrl</c> without its trailing slash, when it's an absolute http(s) address.</summary>
    public static string? PublicUrl(IConfiguration config) =>
        Uri.TryCreate(config["Support:PublicUrl"], UriKind.Absolute, out var u) && u.Scheme is "https" or "http"
            ? u.GetLeftPart(UriPartial.Path).TrimEnd('/')
            : null;
}
