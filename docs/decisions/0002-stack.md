# 0002 — Stack: the series' skeleton and the agent-kit packages

Status: **accepted** as the series default for the service (the stack the owner set up Agent Blog on, 2026-11-22).
**Proposed:** the console framework (decided for AS3 below; the owner may overrule). Versions are checked again before the code that uses them.

## Decision

| Part | Choice | Notes |
| --- | --- | --- |
| Service | .NET 10, ASP.NET Core minimal APIs, one process for the desk, the console, the MCP door and the workers | the same image runs the Discord bot with `AGENT_SUPPORT_ROLE=bot` |
| MCP | `ModelContextProtocol.AspNetCore`, Streamable HTTP, stateless sessions | as Agent Blog |
| OAuth for MCP clients | NuGet `AgentKit.McpOAuth` | one issuer per deployment, `/mcp`; the consent page asks which community the connection is for |
| Sign-in | NuGet `AgentKit.ProviderSignIn` (Discord, Google) | matched by provider account id, never email |
| A trusted issuer | an operator may also accept sign-in tokens from an issuer it configures (JWKS URL + issuer) | how a hosting platform brings its own accounts; generic, no platform named in code |
| Discord | Discord.Net, in one library (`AgentSupport.Discord`): the relay, the ticket commands, the panel, the staff rule | written once, used by every bot host. **Built at AS4 (2026-12-14):** the bot's logic runs against a narrow port (events in, REST out) with no Discord.Net type in it; Discord.Net 3.20.2 (`Discord.Net.WebSocket`) is only the gateway adapter, and everything the bot sends is raw REST against a configurable API base (a relayed message's nonce needs `enforce_nonce`, which Discord.Net doesn't expose; tests run the real REST client against a Discord double) |
| Data | Npgsql + Dapper, hand-written SQL, numbered run-once migrations at boot, in a configurable schema (default `support`) | `AgentKit.Postgres` once it is published |
| Database | Postgres 18 | |
| Attachments | any S3-compatible bucket (Railway buckets, R2, MinIO), presigned uploads | `AgentKit.Storage` once it is published; without a bucket, uploads are off and say so |
| Console | **decided for AS3 (2026-12-14):** server-rendered pages from the service, the demo's own markup, one same-origin script; a Preact + Vite PWA stays the direction once the console needs live updates | see below |
| Deployment | one Docker image on GHCR; a Railway template; compose for everyone else | |

## Why

- The two hardest pieces, an MCP door that claude.ai and ChatGPT accept and safe sign-in, are published packages.
  This product consumes them; it doesn't rebuild them.
- The engine coming in ([0003](0003-home-and-engine-import.md)) is already .NET, Npgsql and Dapper on Postgres.
- One process keeps a self-hosted install to a small bill; the bot is a second service only because a Discord gateway
  is a singleton and a bot outage must not take the web desk down.

## The console

**Decided for AS3 (2026-12-14, the SA1 lane; the owner may overrule):** the console is server-rendered pages served by the
same image, drawn from the same markup and stylesheet as the demo (`Web/Desk.cs`: layout, ticket list, thread, badges),
with one same-origin script (`site.js`) that sends each form to the JSON API. Its reads go through the same gate and
projection as the JSON routes (`PersonSettler`, `TicketViews`), so a page shows exactly what the API would answer; every
write is the API's, so there is one write path. Why, over the Preact + Vite default below:

- **The demo already was this console.** AS3b's demo is "the console over a sample tenant"; its pages were server-rendered.
  A second, client-rendered UI would have been two looks of one desk; now the demo renders through the console's code.
- **One build, one image.** No Node build stage in the Dockerfile or CI, no bundle, and the strict policy the about page
  and the demo run under (`default-src 'none'`, scripts and styles from the site only) holds; a page that attaches files
  also lets the browser post to the configured bucket's origin, and nothing else.
- **Echo of Dreams' support console stays its own** ([0003](0003-home-and-engine-import.md)): porting it would bring its
  design system with it, which can't be published here.

What it gives up: live updates (the staff stream exists in the API, the pages reload after a write instead), and the
headless TypeScript package below. **The Preact + Vite PWA remains the direction** when the console needs either (AS5's
held replies and their Stop button are the likely trigger); its pages would then read the same JSON routes the current
forms write to.

### The earlier proposal

**Default if nobody answers:** the series' stack, Preact + Vite PWA, with the headless parts (the thread, the
timeline, the status vocabulary, upload state, filters) published once as a small TypeScript package. Echo of Dreams'
own support console stays its own client of the same API, drawing its own components from that package. Each console
keeps its own look.

The alternative, publishing Echo of Dreams' React support components, would bring that platform's design system with
them, which can't be published here.

## The shared kernel

Packages from [agent-kit](https://github.com/LilyHatvani/agent-kit) are consumed, never copied. This product is the
second consumer, after Agent Blog, of the levels and approval requests (`AgentKit.Autonomy`) and of presigned uploads
(`AgentKit.Storage`), so those are extracted into agent-kit when this product's code needs them, not copied. agent-kit
is MIT: what goes into it from here is the owner's call ([0004](0004-release-and-licence.md)).

## Verify before the code that uses it

- `ModelContextProtocol.AspNetCore`, `AgentKit.McpOAuth`, `AgentKit.ProviderSignIn` and Discord.Net: current versions
  and changelogs, each checked at an exact version before it's added.
