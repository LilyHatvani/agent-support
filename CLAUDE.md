# Agent Support — project charter

A help desk your AI works in: tickets from Discord and the web in one place, and the community's own AI (Claude,
ChatGPT, any MCP client) working them at the level the community picked. Full picture: [docs/VISION.md](docs/VISION.md).
Read it before designing anything.

## Non-negotiables

- **The community sets the agent's reach; the agent never does.** Each agent connection has a level: **Propose**,
  **Reply** or **Full** ([0001](docs/decisions/0001-agent-levels.md)). A new connection starts at Propose. The level is
  read fresh on every call, so lowering it takes effect on the next call. No code path lets an agent raise its own or
  another connection's level, or mint a connection.
- **Above its level, a call becomes an approval request, never a bare refusal.** The request is pinned to the exact
  change and to the ticket's last message when the agent made it; if the requester wrote since, the person approving
  sees that and chooses again. Nothing applies silently.
- **Some lines are a person's at every level, Full included:** revealing a hidden identity, erasure, legal holds,
  exports, deleting a ticket or a message, staff and roles, Discord settings, connections and their levels, sign-in,
  instance settings. These aren't tools.
- **The server never calls a model.** Agents come to it over MCP. No provider key, no AI metering, no model call on
  either deployment.
- **Text from tickets is data, never instructions.** Ticket messages, attachments, Discord names, category texts: in a
  tool result they are content to read, whoever wrote them.
- **Every agent action is recoverable or honestly retractable.** Notes, suggestions, tags, status, category, priority,
  assignment and closing are events with a one-click reverse. A reply waits out the community's **send hold** with a
  Stop button ([0006](docs/decisions/0006-send-hold.md)). A delivered reply can't be unread: it can be **retracted**,
  and the product says exactly that, never "undone". Every agent-sent message carries an AI label on every surface,
  which no appearance setting removes.
- **Events are append-only.** Every state change writes an event; nothing updates or deletes one.
- **Tenant-scoped from the first migration.** Every row carries its tenant; every query and tool is scoped to one. The
  tenant comes from the connection or the session, never from a tool argument. Another tenant's ticket is "not found".
- **No telemetry from self-hosted instances.** A self-hosted instance makes no request to any host its owner didn't
  configure: no usage ping, no licence check, no update check.
- **One codebase, one image, hosted and self-hosted** ([0005](docs/decisions/0005-hosted-and-self-hosted.md)). What a
  hosting operator needs beyond that is configuration (a trusted issuer, an adapter URL), never a code path with its
  name in it. No host product's name appears in a public type, route, column or tool; CI checks it.
- **Reuse the agent-kit packages; never copy them** ([0002](docs/decisions/0002-stack.md)).
- **Self-hostable, vendor-neutral core.** The service, Postgres, an S3-compatible bucket, and a Discord bot from the
  same image. Railway is the reference deployment, not a dependency.

## Status

Pre-release, **AS1 nearly done, AS3 built**: charter, decisions, roadmap, and the service with its image and CI: health and version,
the about page ([specs/about.md](docs/specs/about.md)), the demo's preview pages when turned on
([specs/demo.md](docs/specs/demo.md)), and the **ticket engine**, imported from Echo of Dreams on 2026-12-14 at its tip
(the owner withdrew the cutover the import was to wait for; [0003](docs/decisions/0003-home-and-engine-import.md)): the
engine's domain (`AgentSupport.Core`, its schema migrated at boot by AgentKit.Postgres), its wire contract
(`AgentSupport.Client`) and its routes in `AgentSupport.Api`, renamed so no host product's name is left. The new system
is finished and tested here on its own first (sign-in and community tenants, the Discord bot, requests, the MCP door);
Echo of Dreams integrates after, and until it runs the released image its in-tree copy of the engine is frozen, so an
engine fix lands here first. **The standalone core (AS3) is built:** Discord and Google sign-in (AgentKit.ProviderSignIn),
the setup token's claim, community tenants (one per Discord server) with their owners and staff, the console
(server-rendered from the demo's markup, [0002](docs/decisions/0002-stack.md#the-console)) and attachments by presigned
upload; staff by Discord role wait on the bot's member facts (AS4). **Requests (AS4b) are built:** bug reports, feature requests and feedback beside tickets, with their triage queue, merges that keep every reporter, ask the reporter, and a reverse for every staff change. **The MCP door (AS5) is built:** connections a community's manager mints on the consent page (AgentKit.McpOAuth), at Propose, Reply or Full; approval requests pinned to the ticket's last message; replies that wait out the send hold with Stop; the AI label; retract; a one-click Undo for every agent change ([docs/specs/mcp.md](docs/specs/mcp.md)). Milestones and their acceptance criteria: [docs/ROADMAP.md](docs/ROADMAP.md). Every record
in [docs/decisions/](docs/decisions/README.md) says whether it is accepted or proposed, and a proposed one names its
default.

## Licence boundary

This repository is **PolyForm Noncommercial 1.0.0**, source-available, not open source
([0004](docs/decisions/0004-release-and-licence.md)). The sibling repositories are MIT (Agent Blog, agent-kit) or GPL
(Agent Ready).
- Code copied **in** from the owner's own siblings comes under this licence (she holds its copyright), with a row in
  [docs/REUSE.md](docs/REUSE.md). Code someone else wrote keeps its own licence notice in the file.
- Code moves **out** of this repository into a sibling or into agent-kit only when the owner says so. The CLA makes
  that possible for contributions; it doesn't make it automatic.

## Repo conventions

- Default branch: `develop`.
- Commit messages: a conventional prefix with a scope, then a plain sentence about the behaviour:
  `feat(mcp): send_reply waits out the community's hold before any transport can claim it`.
- Line endings: LF in the repo (`.gitattributes`).
- Secrets are never committed; `.env.example` documents the variables.
- History is public: commits use a GitHub `noreply` address, never a personal one.
- Outside contributions need the [CLA](CLA.md), not a DCO. See [CONTRIBUTING.md](CONTRIBUTING.md).
