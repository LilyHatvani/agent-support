# Roadmap

Each milestone ships on its own and is **not done** until every box below it is verified against the running product.
Step counts are desktop / phone.

## AS0 — repository set up

- [x] Charter ([CLAUDE.md](../CLAUDE.md)), [vision](VISION.md), decisions 0001–0006, this roadmap, the
      [Railway template plan](self-host/railway-template.md), the [reuse policy](REUSE.md).
- [x] [LICENSE](../LICENSE): PolyForm Noncommercial 1.0.0, unmodified, with the Required Notice; [CLA](../CLA.md) and
      [CONTRIBUTING](../CONTRIBUTING.md).
- [x] A .NET 10 service that builds, answers `GET /healthz` with `{"status":"ok"}` and `GET /version` with the version
      and commit, with passing tests.
- [x] Dockerfile, compose (Postgres + the service), `.env.example`, CI that tests, checks for host-product names in the
      code, builds the image, boots it, and checks `/healthz` and that `/version` names the pushed commit.
- [x] CI green on the first push, image included
      ([run 45018726844](https://github.com/LilyHatvani/agent-support/actions/runs/45018726844) at `e16526d`, all three
      jobs).

## AS1 — the engine moves in

The ticket engine arrives as a clean import from one pinned Echo of Dreams commit
([0003](decisions/0003-home-and-engine-import.md)). **Imported 2026-12-14** from its tip (the commit is in REUSE.md): the owner
withdrew the cutover that the import was to wait for, so the new system is built and tested here first and Echo of
Dreams integrates after (0003's amendment).

**Behaviour:**
- [x] `AgentSupport.Core`, `AgentSupport.Api` and `AgentSupport.Client` build here; the engine's tests come across and
      pass on Postgres 18 in CI (all 290 imported tests, beside the service's own; CI's test job runs a Postgres 18
      service).
- [ ] The image migrates its schema at boot on a stock Postgres, in the configured schema name. *Done but the schema
      name:* the boot migration runs on a stock Postgres 18 (CI's image job, `BootMigrationTests`); the SQL still names
      `support`.
- [ ] On a database already holding the engine's schema at the import shape, the migrator adopts it without running
      `0001`; on a different shape it refuses to boot and names the difference.
- [x] Sign-in tokens from a configured trusted issuer (JWKS URL + issuer) are accepted; none is accepted from an issuer
      that isn't configured (`TrustedIssuerTests`, the engine's `TokenGateTests`).
- [ ] A release workflow publishes a tagged image: a `vX.Y.Z` tag builds and pushes
      `ghcr.io/lilyhatvani/agent-support:X.Y.Z`, the version comes from the tag, and `/version` on that image names the
      version and the tagged commit ([0004](decisions/0004-release-and-licence.md#history-and-releases)).

**Invariants:**
- [x] No host product's name in a public type, route, column or tool; CI fails on one (provenance in REUSE.md and the
      import's `0001` excepted).
- [x] Beside CI's text check, a test walks the public surface (exported types, mapped route patterns, the column names
      in the migration files, and MCP tool names once there are any) and fails on a host product's name. Its endpoint
      enumerator is the one any later test that walks every route reuses (`BootMigrationTests`: the columns are read
      from the migrated catalog, with every function body, constraint, index, comment and row; it reads CI's patterns).
- [x] Migrations `0001` and `0002` arrive in the same commit; no build of this repository, published or from source,
      carries one without the other ([0003](decisions/0003-home-and-engine-import.md#the-schema-after-the-move)).
- [x] No credential, private URL or private database name in the repository.
- [x] The repository's history has no commit from Echo of Dreams' history; every imported file has a REUSE.md row
      with its source commit.

**Edges:**
- [x] A boot migration that fails leaves no partial schema, and the log names the step (`FailedMigrationTests`: a third
      script that fails leaves none of its tables, the two before it stay applied, and the Fatal line names
      `0003_standalone.sql`, never the connection string).

## AS2 — Echo of Dreams runs the released image (in Echo of Dreams' repository)

**User use cases:**
- [ ] As an Echo of Dreams user, I open and follow tickets on its support site exactly as before, with the same
      numbers, links, files and sign-in, and no Discord.

**Behaviour:**
- [ ] Migration `0002` renames the host-specific values on live rows in one transaction, rehearsed on a restored copy
      first.

**Invariants:**
- [ ] Echo of Dreams' support runs a released `agent-support` image pinned in its deployment configuration, and no
      copy of the engine or its schema files remains in Echo of Dreams' tree.
- [ ] Echo of Dreams' support stays free of Discord, guild membership, any plan, subscription or currency.

**Edges:**
- [ ] A swap aborted before `0002` commits leaves Echo of Dreams on its previous engine with no data changed
      (adoption reads only; `0002` runs in one transaction).
- [ ] `0002` is a one-way cutover: after it commits, rollback means restoring the rehearsed backup, and the rehearsal
      shows Echo of Dreams' previous engine running on that restore
      ([0003](decisions/0003-home-and-engine-import.md#the-schema-after-the-move)).

## AS3 — standalone core

Sign-in, setup, community tenants, the console, attachments. **Built 2026-12-14** (SA1; PR #4). Driven end to end over
HTTP by `scripts/drive-standalone.mjs` (locally against the published service and a fresh Postgres 18, and in CI's image
job against the compose stack) and through the console's pages in headless Chrome. Discord's OAuth endpoints and the
bucket were test doubles set by configuration: a real Discord application and Google client wait on the owner's own.

**User use cases:**
- [x] As an instance owner, I sign in with Discord, paste the setup token, and the instance is mine (2 / 2: on `/setup`,
      paste the token, press **Claim with Discord**; Discord's own Authorize screen is the provider's).

**Behaviour:**
- [x] Sign-in with Discord and Google through `AgentKit.ProviderSignIn`; the setup token claims the instance at first
      sign-in, then burns (`StandaloneDeskTests`, `SupportStandaloneTests`). Google is configuration only so far: no test
      drives its ID token through.
- [ ] Community tenants keyed by Discord server; members, and staff capabilities from Discord roles. *Done but the
      Discord facts:* one community per server, its maker its first owner, owner / staff roles given in the console (by
      Discord user id too, before that person ever signs in), and the D-12 rule over the server's configured roles
      (`CommunityCapabilities`). The member facts it reads (Administrator, role ids) are written only by the bot, so
      staff by Discord role arrive with AS4.
- [x] The console: a requester's tickets, staff's inbox and ticket view, settings (server-rendered, the demo's markup;
      [0002](decisions/0002-stack.md#the-console)).
- [x] Attachments on any S3-compatible bucket, by presigned upload (the browser posts straight to the bucket; the page's
      policy allows that one origin). The drive's bucket is a test double: a real bucket's POST-policy check isn't
      exercised here.

**Invariants:**
- [x] No staffer or requester of one community reads or changes anything of another ("not found", or the staff side
      closed to them); a session never reaches the integrated tenant, and the trusted issuer's token never reaches a
      community (`StandaloneDeskTests`). Connections are AS5's.
- [x] A community's tickets post nothing to the adapter and take no linked items; its staff capabilities are read per
      (community, account), never through the adapter's cache.

**Edges:**
- [x] A lost setup token: a new `Support__SetupToken` value reopens setup for the same instance, with no data lost.
- [x] No bucket configured: uploads show as off where people would attach, with the reason; tickets work.

## AS3b — the demo

A visitor sees the desk from both sides before deploying ([specs/demo.md](specs/demo.md)). Off unless
`Support__Demo__Enabled=true`. **Built ahead at AS0:** the guests, the guard, "off ends it", noindex and the rate limit,
with preview pages over a sample in code; that part's boxes are in the spec's Acceptance Criteria.

**User use cases:**
- [ ] As a visitor, I open `/demo` from **Try the demo** on the sign-in page, the about page or the README and land in
      the staff inbox of a sample community, tickets in every status (1 / 1).
- [ ] As that visitor, I open a ticket, read its thread, internal note and attachments, and see the requester's other
      tickets (1 / 1).
- [ ] As that visitor, I write a reply and press Send; the refusal shows beside Send with the reason and a link to
      deploy my own, and my text is still there (2 / 2).
- [ ] As that visitor, I switch to the member's side from the banner (1 / 1), see my tickets and read a thread with
      staff and "Support Team" replies.
- [ ] As that visitor on the member's side, I open New ticket, pick a category, write, press Submit, and the refusal
      shows with my subject, category and text kept (4 / 4).

**Behaviour:**
- [ ] Every request of a demo session that isn't `GET` or `HEAD` answers 403 `demo` with the reason, except signing out.
      A test enumerates every mapped endpoint and calls each write with a staff-guest and a member-guest session; a new
      write route fails it until it's covered.
- [ ] A crawl of every console read as each guest leaves every row of the demo tenant unchanged (a fingerprint of its
      rows before and after).
- [ ] The sample is made on first open and again only when its seed version changes, in one transaction; two opens at
      once yield one sample; the previous sample is retired (no longer served) and no row or event is deleted.
- [ ] With the setting off, `/demo` and `/demo/member` are not found, no page links them, and a demo session's next
      request answers 401 "The demo is over".

**Invariants:**
- [ ] A demo session gets "not found" for every other tenant's key and every other tenant's ticket number.
- [ ] Every caller that isn't a demo session (a real person, a bot, an import, a service caller) gets "not found" for
      the demo tenant.
- [ ] Opened before setup, the instance still has no owner; setup's claim, discovery, install counts, service
      administration and export never list or count the demo tenant.
- [ ] Nothing leaves the instance on the demo's behalf: after a scripted visit that presses every control, the outbox
      holds no row for the demo tenant and an egress capture shows no request to Discord, a mail service or a webhook.
- [ ] `/demo`, `/demo/member` and every demo-session response carry `X-Robots-Tag: noindex, nofollow`; `robots.txt`
      disallows `/demo`.
- [ ] The demo tenant holds only the fixed sample; repeated visits add only session rows, which expire.

**Edges:**
- [ ] A 5xx or a timeout during a visit shows the ordinary retry notice, never the demo refusal.
- [ ] The demo works on an instance with no bucket and no Discord application configured.

**Added by later milestones** (each one's own boxes):
- AS4: the Discord settings page and `/setup`'s web half refuse in the demo; no bot command or capture reaches the
  demo tenant.
- AS5: the sample gains its agent connections, a draft, an approval request and a retracted reply; Approve, Send,
  Stop, Retract and every level change are refused; the MCP consent page refuses a demo session; no MCP tool reaches
  the demo tenant.

## AS4 — the Discord bot

**User use cases:**
- [ ] As an instance owner, I invite my bot from the setup page's link, see its one welcome message, run `/setup`, and
      my server has a ticket panel (4 / 4).
- [ ] As a member of that server, I open a ticket from the panel (3 / 3) and get a staff reply, in Discord and in the
      web portal; staff reply in one step.

**Behaviour:**
- [ ] The relay, commands, panel and catch-up come from `AgentSupport.Discord`, the same package every bot host uses,
      Echo of Dreams' included; a parity test covers every operation.

**Invariants:**
- [ ] Staff on Discord are the server's Administrators or its configured support role, in every bot host.
- [ ] An instance holds only its own bot's token.

**Edges:**
- [ ] The bot offline: the web desk keeps working, the panel's failure links the portal, and on return catch-up records
      every message posted while it was away, once.

## AS4b — requests: bug reports, feature requests, feedback

The owner (2026-12-12): what Echo of Dreams' support has today, bug and feature requests included, comes with the
support project. Generic in the engine, nothing of the host: a **request** of a kind the community lists (`bug`,
`feature_request`, `feedback` by default) beside its tickets. **Built 2026-12-14** (SA3; migration `0005_requests.sql`,
`AgentSupport.Core.Requests`, `RequestRoutes`, the console's request pages). Driven end to end by
`scripts/drive-standalone.mjs` (a bug filed with a file, triaged, the reporter asked and answering, a second reporter's
duplicate merged in, shipped) and through the console in headless Chrome.

**User use cases:**
- [ ] As a member, I file a bug report, a feature request or feedback from the console, the bot (`/request` or a panel
      button) or an agent's tool, and follow it under My requests. *Done but the bot and the tool:* the console files
      (My requests → New request → a kind → its form, files included: 3 / 3) and My requests follows each one; the bot
      (AS4) and the MCP door (AS5) file through the same `SupportRequestStore.FileAsync` with their own source
      (`discord`, `agent`).
- [x] As staff, I triage requests in a Requests queue: status, priority, merge a duplicate, and "ask the reporter",
      which opens a ticket linked to the request (the desk's **Requests** link: kind and status tabs with counts, Next
      waiting, the case page; `StandaloneRequestTests`, the drive).

**Behaviour:**
- [x] A request moves `new | needs_info | accepted | planned | in_progress | done | declined | duplicate`, with priority,
      duplicate-of and merge that keeps every reporter, a shipped reference, and an append-only timeline
      (`SupportRequestTests`). `duplicate` is set only by a merge, which moves the duplicate's filings to the request that
      stays.
- [x] A bug carries its fields (affected area, expected, actual, steps, environment, frequency) and its files; counts and
      next-waiting answer for the queue. The fields and files are each reporter's own filing's, so a merge never shows one
      reporter's words to another.
- [x] Every staff change has a one-click reverse, recorded as a new event: a status, the triage fields, a merge (from
      either side; the filings and re-pointed duplicates go back), a shipped mark. A reverse is refused when something
      changed since or it was reversed already. Asking the reporter sends a message: it can be followed up, never unread.

**Invariants:**
- [x] A reporter sees their own requests and their public timeline, never a staff note; another community's request is
      "not found" (the reporter's events view has no actor, staff-note or detail column; `StandaloneRequestTests`,
      `SupportRequestTests`). A reporter merged in reads the request's history from when their filing arrived, and
      only the reporter a question went to reads "We need more from you".
- [x] Erasing a person takes their filings' words and files and their notes, and keeps everyone else's
      (`fn_support_erase_requests`, in the erasure job's transaction).

**Edges:**
- [x] Merging into a request that is itself merged resolves to the one it became; a merge never loses a reporter.
- [x] A link to a request merged away reaches the request it lives on now, for a reporter whose filing came from it, and
      reads "not found" for anyone else.

## AS5 — the MCP door

Levels, approval requests, the send hold, retract, labels ([0001](decisions/0001-agent-levels.md),
[0006](decisions/0006-send-hold.md)). **Built 2026-12-14** (SA4; migration `0006_mcp.sql`, `AgentSupport.Core.Agents`,
`AgentSupport.Api/Mcp`; the spec [specs/mcp.md](specs/mcp.md), the owner's guide [guides/connect-an-ai.md](guides/connect-an-ai.md),
the clients' skill [skills/agent-support](../skills/agent-support/SKILL.md)). Tested by `McpDoorTests` (each tool at each
level, the edges below) and driven end to end by `scripts/drive-standalone.mjs` (claude.ai's OAuth flow played in the
script: consent, a Propose reply, its approval, the hold, delivery with the AI label, retract, revoke) and in headless
Chrome through the console.

**User use cases:**
- [ ] As an instance owner, I connect claude.ai as a custom connector from Settings → AI connections at Propose
      (4 / 4), and Claude drafts a reply that staff send in one click (2 / 2). *Done but a live claude.ai:* Settings shows
      the address and the steps; the consent page and its one Allow, the approval and its one click are driven (the drive,
      the browser pass) with claude.ai's OAuth flow played by the script; a real claude.ai connector is the SA5 pass.
- [x] As staff, I stop an agent's held reply from the ticket's banner in one click, and it is never delivered (the
      banner's countdown and Stop; `Stop_during_the_hold_…`, the browser pass).
- [ ] As staff, I retract a delivered agent reply; the Discord message is gone, the portal shows "A reply was
      retracted", and the dialog told me the requester may have read it. *Done but the bot's half:* the dialog, the
      tombstone on every surface and the `message_retract` delivery naming the Discord message are built and tested; the
      Ticket Bot (AS4, built beside this) deletes it once it handles that delivery kind.

**Behaviour:**
- [x] A new connection starts at Propose; the level is read on every call; lowering it takes effect on the next call
      (`Full_needs_its_plain_words_confirmation_and_a_lowered_level_…`).
- [x] A call above the level returns an approval request pinned to the change and the ticket's last message; a
      requester message after that point stops it applying silently and is shown to the approver
      (`A_requester_message_after_the_pin_…`; the Approvals page shows it).
- [x] An agent's reply waits for the community's hold before any transport can claim it; Stop removes it for every
      transport (the message is written only at release: no transport, page or export sees a held or stopped reply).
- [ ] Every agent-sent message carries the AI label in the portal, in Discord and in exports, in every identity mode.
      *Done but exports:* the portal and console show "AI", the relay's payload carries it (the bot labels it), "Support
      Team" + "AI" with staff hidden; the transcript export is the bot's (AS4) to label.
- [x] With an agent connection active, the requester's intake shows the AI notice before submission (the console's
      new-ticket page; the bot's panel is AS4's).

**Invariants:**
- [ ] An agent never receives a hidden identity mapping; it can't reveal, erase, hold, export or delete, or change any
      connection's level, at any level. *Done but hidden modes:* no tool does any of it (a test enumerates the tools
      against the policy table and the person-only words; another calls each change at each level), and an agent gets
      no requester id or subject; but the engine writes no hidden identity mode yet, so the agent's view shows names as
      staff see them. When a hidden mode becomes writable, the agent's projection (`AgentDesk`) masks by it.
- [x] An agent's reply can't attach an internal note or a note's file (a reply takes text only); with Read internal
      notes off, no note text is in any tool result (`With_Read_internal_notes_off_…`).
- [x] Revoking every agent connection leaves every human ticket workflow working (`Revoking_fails_the_next_call_…`).
- [x] A connection of one community can't read, draft on or approve anything in another ("not found";
      `A_connection_of_one_community_…`).
- [x] MCP OAuth and sign-in are the agent-kit packages, not copies (AgentKit.McpOAuth 0.1.23, AgentKit.ProviderSignIn).

**Edges:**
- [x] Stop pressed as the hold ends: exactly one outcome, shown to both sides (Stop and the release lock the same row;
      after the release Stop answers "it went out").
- [ ] Retract when the Discord message is gone or the bot lost access: the portal tombstone applies; the console says
      the Discord side couldn't be changed, and why. *Done but the bot:* the console reads the delivery's failure
      ("the ticket's channel is gone", tested); the bot reports it once it handles `message_retract`.
- [x] An approval request whose ticket closed or moved says so and doesn't apply (`An_approval_whose_ticket_closed_…`).
- [x] A revoked connection's next call fails with "connection revoked", mid-session.

## AS6 — hosted for other servers

On Echo of Dreams' instance, invitation-only and free ([0005](decisions/0005-hosted-and-self-hosted.md)).

**User use cases:**
- [ ] As an invited server owner, I install the hosted bot and run my server's desk from the hosted console without an
      Echo of Dreams account.
- [ ] As a hosted community owner, I export my community and import it into a self-hosted instance; tickets, messages,
      files, categories and settings arrive, and the page says the new bot must be invited.

**Invariants:**
- [ ] Echo of Dreams' own tenant is absent from community discovery and install counts.
- [ ] The hosted instance holds no customer's bot token.
- [ ] Ordinary ticket use stays free on hosted within its published limits.

## AS7 — the Railway template

The [template plan](self-host/railway-template.md), published.

**User use cases:**
- [ ] As a server owner, I deploy from the README's Deploy on Railway button into a fresh Railway account, filling
      nothing in, and the deploy goes green and opens the setup page (3 / 3).
- [ ] As that owner, the setup page walks me through creating the Discord application with a copy button and a live
      check per value, the Message Content intent included.
- [ ] As a self-hoster, the template overview and the setup page tell me how to turn on Auto Updates; after a patch
      release (until 1.0; a minor release too from 1.0) my instance updates inside my window and keeps every ticket.

**Behaviour:**
- [ ] The template deploys `support` and `bot` from one GHCR image at a pinned tag, with Postgres and a bucket, every
      secret generated by `secret()`.
- [ ] `support` answers `/healthz` and serves setup with no Discord variables set; `bot` stays healthy and says it has
      no token.
- [ ] With Auto Updates on ("patches only" until 1.0), an instance moves to a new patch release inside its window and
      boots on the migrated schema. From 1.0 ("minor updates and patches"), it also takes minor releases, and the
      previous minor version still runs against the migrated schema.

**Invariants:**
- [ ] Hosted and self-hosted run the same image digest for the same version.
- [ ] A self-hosted instance makes no request to any host its owner didn't configure (an egress capture of a full first
      run).

**Edges:**
- [ ] Wrong or missing Discord values: the setup line names which value is wrong; nothing half-configures.
- [ ] A failed boot migration: the previous image keeps serving, and the log names the step.

## AS7b — the about page

The product presents itself at `/about` ([specs/about.md](specs/about.md)). Same release as AS7. **Built at AS0** with
pre-release text; that part's boxes are in the spec's Acceptance Criteria.

**User use cases:**
- [ ] As someone who has never heard of Agent Support, I open `/about` and find, without leaving the page: what it
      is, the agent levels, Discord and web tickets, MCP, hosted and self-hosted, the licence, how to install it, how
      to run it myself, the repository, and (where the demo is on) the staff and member demos. Each topic is a section
      reachable from the side nav (desktop) and the section menu (phone).
- [ ] As that person, I press Deploy on Railway and land on Railway's deploy screen for the published template
      (2 / 2).
- [ ] As that person, I press **See it as staff** and **See it as a member** and land in each demo (1 / 1).
- [ ] As a member of a self-hosted community, I reach `/about` from the console's footer and read who runs this desk.

**Behaviour:**
- [ ] Every install step on the page is followed as written on a fresh Railway account (the template deploy, then the
      five first-run steps) and in a compose run on a clean machine, and each ends where the page says it does.
- [ ] Every link on the page answers 200 (a link check in CI on the released image).
- [ ] The page is served with the database stopped.
- [ ] `Support__About__Enabled=false` makes `/about` not found and the footer link points at the repository.

**Invariants:**
- [ ] The page sets no cookie, makes no request to any other host, and loads no third-party font or script (checked
      with the browser's network log).
- [ ] The licence section states noncommercial use only, that commercial use needs a licence, and that it is
      source-available, not open source; the Required Notice is on the page.
- [ ] The words follow the series' voice: no claim the product doesn't meet, and limits said plainly (reviewed against
      the README and the decisions).

**Edges:**
- [ ] Demo off: the Try it section links the README instead of showing dead buttons.
- [ ] At 390 px wide the page has no horizontal scroll and the section menu reaches every section.

## Later (not committed)

- Both identity-hiding modes in Discord, PDF and text transcripts, lifecycle settings.
- Importing other ticket bots' transcripts through the import routes.
- Email in and out.
