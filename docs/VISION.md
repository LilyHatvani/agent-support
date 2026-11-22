# Vision

## The problem

Discord communities run support in channels: a ticket bot opens a private channel, staff answer, the channel is
archived or lost. Nobody outside Discord can open a ticket, the history lives in one server's channels, and the moment
a community wants an AI to help, the options are a bot that calls a model with the community's tickets and bills per
answer, or nothing.

Meanwhile the people who staff those desks already use an AI (claude.ai, ChatGPT, Claude Code). It knows their
community, their tone and their rules. It has no way in.

## What this is

A help desk whose front door for AI is MCP. Tickets come in from Discord and the web and land in one place, with one
set of privacy rules. The community connects the AI it already uses and gives it a level:

- **Propose** (the default): the agent reads tickets, searches past ones, drafts replies, writes internal notes and
  suggests category, priority, tags and assignee. A person sends.
- **Reply:** the agent also sends replies, after the community's send hold, and marks a ticket it answered as waiting
  or resolved.
- **Full:** the agent also closes, reopens, assigns and sorts tickets.

Above its level, an agent's call becomes an approval request a person answers with one click. Some things stay a
person's at every level: identities, erasure, exports, deletion, staff, settings, connections
([0001](decisions/0001-agent-levels.md)).

## Who it's for

- **Discord communities that want a real ticket desk:** a panel, private tickets, a web portal for people who'd
  rather not use Discord, and history that doesn't vanish with a channel.
- **Communities whose staff already work with an AI** and want it drafting, or answering the routine questions, with
  their hand on what goes out.
- **Communities that don't want to run anything:** the hosted instance Echo of Dreams runs, with nothing to deploy
  ([0005](decisions/0005-hosted-and-self-hosted.md)).
- **Communities that want it their own:** the same software on their own Railway project, with their own bot, their
  own database and nothing reporting home.

## Principles

1. **The community sets the reach.** Three levels per connection, Propose by default; Full is offered, never pushed.
2. **Honest about undo.** Everything an agent does is reversible except a reply someone has already read. That one is
   held before it goes, can be stopped, and after delivery can be retracted, and the product says so in those words
   ([0006](decisions/0006-send-hold.md)).
3. **Requesters are told.** Every agent-sent message is labelled as AI, and before a requester submits a ticket in a
   community with an agent connected, they're told an AI the community chose may read it. A requester can always ask
   for a person.
4. **Privacy rules live in the engine.** What a requester, staff and an agent each see comes from one projection. An
   agent never receives a hidden identity.
5. **One small service, one codebase.** One image for the desk, the MCP door and the Discord bot, Postgres and a
   bucket. Hosted runs it with many communities; a self-hoster runs it for their own, on a small Railway bill.
6. **Source-available, free for noncommercial use.** Anyone may run and change it for a noncommercial purpose;
   commercial use is licensed by the owner ([0004](decisions/0004-release-and-licence.md)).

## Not in v1

- Email in or out, and business tenants. The first users are Discord communities.
- A model call inside the server, on either deployment. The server never calls an AI; agents come to it.
- A customer's own bot token on the hosted instance. A community that wants its own bot self-hosts.
- Paid tiers. Hosted opens invitation-only and free; what is paid is decided before it opens to everyone.

## How it relates to its siblings

- **Agent Blog** (<https://github.com/LilyHatvani/agent-blog>): the same idea for a blog. The levels, the approval
  requests and the hosted/self-hosted split come from it; the shared parts move into agent-kit packages.
- **Agent Ready** (<https://github.com/LilyHatvani/agent-ready>): the same three-level idea on WordPress.
- **agent-kit** (<https://github.com/LilyHatvani/agent-kit>): the shared packages (MCP OAuth, provider sign-in),
  consumed, never copied.
- **Echo of Dreams' support engine** is where the ticket engine comes from: multi-tenant, with an audience projection,
  a status machine, an outbox per transport, attachments and erasure. It moves here as a clean import, and Echo of
  Dreams then runs the released image like any other operator ([0003](decisions/0003-home-and-engine-import.md)).
