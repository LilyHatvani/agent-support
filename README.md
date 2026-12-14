# Agent Support

A help desk your AI works in. Tickets from Discord and the web land in one place, and the AI your team already uses
(claude.ai, ChatGPT, Claude Code or any MCP client) works them at the level you give it:

| Level | The agent can | A person still |
| --- | --- | --- |
| **Propose** (default) | read tickets, search past ones, draft replies, write internal notes, suggest category, priority, tags and assignee | sends every reply |
| **Reply** | also send replies, after your send hold, and mark tickets it answered as waiting or resolved | closes, assigns and sorts |
| **Full** | also close, reopen, assign and sort tickets | holds the lines below |

**At every level, a person keeps:** revealing who a hidden requester is, erasure, exports, deleting anything, staff and
roles, Discord settings, and the agents' own levels. Above its level, an agent's action becomes an approval request you
answer with one click ([decision 0001](docs/decisions/0001-agent-levels.md)).

- **Honest about undo.** An agent's reply waits out a short hold with a Stop button. Once a requester may have read it,
  it can be retracted, not undone, and the product says exactly that ([0006](docs/decisions/0006-send-hold.md)).
- **Requesters are told.** Every message an agent sends is labelled as AI, and a requester can always ask for a person.
- **The server never calls a model.** Your agent comes to it over MCP. No AI bill from us, no model you didn't choose.
- **Hosted or self-hosted, one image.** Postgres, an S3-compatible bucket, and a Discord bot from the same image.

**Status: pre-release.** The ticket engine has moved here from Echo of Dreams (2026-12-14,
[0003](docs/decisions/0003-home-and-engine-import.md)): its domain, schema and routes build and test in this repository.
Sign-in, community tenants, the console, the Discord bot and the MCP door come next ([roadmap](docs/ROADMAP.md)); until
then there is nothing here to run as a help desk.

## Hosted or self-hosted

- **Hosted (planned):** Echo of Dreams will run an instance for Discord communities. Nothing to deploy: invite the bot
  and run your desk from the web. It opens invitation-only and free ([0005](docs/decisions/0005-hosted-and-self-hosted.md)).
- **Self-hosted:** the same software on your own Railway project from a template (planned:
  [docs/self-host/railway-template.md](docs/self-host/railway-template.md)), or anywhere Docker runs. Your own bot,
  your own database, and nothing reporting home: no telemetry, no licence check, no update ping.

Moving a community from hosted to your own instance is planned as one export and one import.

## Read first

| | |
| --- | --- |
| [docs/VISION.md](docs/VISION.md) | what this is, who it's for, the principles |
| [docs/decisions/](docs/decisions/README.md) | every design decision, with the question it answered |
| [docs/ROADMAP.md](docs/ROADMAP.md) | milestones AS0–AS7 with acceptance criteria |
| [CLAUDE.md](CLAUDE.md) | the project charter, for people and for AI contributors |

## Run it locally

```bash
docker compose up --build      # Postgres + the service on http://localhost:8080
curl localhost:8080/healthz
curl localhost:8080/version
```

Or without Docker: `dotnet run --project server/AgentSupport.Api` (.NET 10 SDK).

Then open `http://localhost:8080/about`: the product's own page, served by every instance (`Support__About__Enabled=false`
turns it off).

## Try the demo

Any instance can show a sample community's desk from both sides: set `Support__Demo__Enabled=true` and open `/demo`
(as staff) or `/demo/member` (as a member). Everything shows and nothing can be sent or changed; it's off by default
and never indexed. Until the console arrives (AS3), the demo shows preview pages over a sample held in code
([docs/specs/demo.md](docs/specs/demo.md)). There is no public demo yet; this section will link it when there is.

## Licence

**Source-available, free for noncommercial use**, under the [PolyForm Noncommercial License 1.0.0](LICENSE). In plain
words:

- You may run it, read it and change it for any noncommercial purpose: your community's desk, a club, a school, a
  charity, a hobby.
- Commercial use needs a licence from the owner. That includes selling hosting of it, a paid fork, and a company
  running it for its own business.
- It is not open source in the OSI sense, and the sibling projects' MIT licence doesn't apply here.

### Commercial licensing

Write to [team@echoofdreams.eu](mailto:team@echoofdreams.eu) with a line about what you'd like to do: running it for
a business, offering it as a service, or building on it commercially.

## Contributing

Issues are open, and pull requests are welcome for fixes, docs and self-host improvements. Pull requests need the
[contributor licence agreement](CLA.md), signed once with a comment. See [CONTRIBUTING.md](CONTRIBUTING.md).
