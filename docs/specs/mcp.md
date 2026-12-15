# The MCP door

The community's own AI (claude.ai, ChatGPT, Claude Code, any MCP client) works its desk at the level the community
picked: [0001](../decisions/0001-agent-levels.md) for the levels, [0006](../decisions/0006-send-hold.md) for the send hold
and retract. Built in AS5 ([ROADMAP](../ROADMAP.md#as5--the-mcp-door)). The guide for a community's owner is
[guides/connect-an-ai.md](../guides/connect-an-ai.md); the skill an MCP client loads is
[skills/agent-support/SKILL.md](../../skills/agent-support/SKILL.md).

## Connecting

- **The address** is `<public url>/mcp` (Streamable HTTP, stateless). The door is on when `Support__PublicUrl` and
  `DATABASE_URL` are set; the OAuth server is **AgentKit.McpOAuth** (consumed from nuget.org, never copied): PKCE S256,
  hashed reference tokens, audience pinned to `<public url>/mcp`, discovery at `/.well-known/oauth-protected-resource`
  and `/.well-known/oauth-authorization-server`, client id metadata documents from `claude.ai` and `chatgpt.com`, and the
  seeded clients `claude-ai` and `claude-code`. Its tables live in the `support_oauth` schema, made at boot from the
  package's own script; the runtime login may change them (it reaches the engine's `support` schema only through its
  functions and views).
- **Only a person mints a connection**, on the consent page, signed in to this desk: the instance's owner or a
  community's owner. It is bound to the one community they pick, at **Propose**, with a label. No tool creates, changes
  or revokes a connection, and no tool takes a community: the tenant comes from the connection.
- **An agent is its own identity** in the community (subject `agent:<connection id>`, named after its client: "claude.ai").
  Its messages and events name it; it is never a person's identity, and it holds no staff capability of its own.
- **Read on every call.** Each `/mcp` request resolves the connection fresh: revoked, the community not active, or the
  person who connected it no longer managing the community, and the call is refused (401, its reason in
  `WWW-Authenticate`'s `error_description`: "connection revoked: …"). Lowering a level applies to the next call.

## Levels

| Tool | Propose | Reply | Full |
| --- | --- | --- | --- |
| `get_desk`, `list_tickets`, `read_ticket`, `list_requests`, `read_request`, `list_my_approvals`, `get_approval` | reads | reads | reads |
| `add_note` (internal, labelled AI) | applies | applies | applies |
| `draft_reply` | a person sends | a person sends | a person sends |
| `send_reply` | a person approves | after the hold | after the hold |
| `update_ticket` status `waiting` / `resolved`, on a ticket it replied to | a person approves | applies | applies |
| `update_ticket` any other status, priority, category, tags, assignee | a person approves | a person approves | applies |
| `close_ticket`, `reopen_ticket` | a person approves | a person approves | applies |
| `retract_reply` | a person retracts | a person retracts | a person retracts |
| `file_request` as the agent itself (staff-side) | applies | applies | applies |
| `file_request` for a ticket's requester (in their My requests) | a person approves | applies | applies |
| `triage_request` (status with a note reporters read, priority, area, assignee) | a person approves | a person approves | applies |
| `ask_reporter` | a person approves | after the hold (a person approves while the send scope is narrowed) | after the hold (the same) |

The table lives in one place in the code (`ToolPolicy`), and one method judges every change (`AgentDesk.ChangeAsync`).
A test enumerates the registered tools against the table, and one calls each change at each level.

**Never tools, at any level (0001):** revealing a hidden identity, erasure, legal holds, exports, deleting a ticket or a
message, staff and roles, Discord settings, connections and their levels, sign-in, instance settings. A test checks no
tool's name even suggests one.

## Approval requests

Above its level a change isn't refused: it is stored verbatim as an approval request, pinned to the ticket's last message
(`last_seq`), status and category (a request's status), and the agent hears `waiting_for_person` with the request's
number and why ("This needs Reply; your connection is Propose; request #12 is waiting for a person"). A person decides on
the console's **Approvals** page:

- **Approve** applies exactly the stored change, as the agent's, in the same transaction as the decision. The page shows
  what the requester wrote since the agent asked and sends the last message the person saw; a requester message newer
  than that refuses (409 `requester_wrote_since`) and nothing applies, so a person always sees it before choosing.
- **Stale:** the ticket closed (for anything but a reopen or a retract), moved to another category, the request moved on,
  or the connection was revoked: it says so, ends `stale`, and applies nothing.
- **Decline** takes an optional note the agent reads (`note_from_person`): the one text in a tool result that is
  instruction.
- Every write names the `read_seq` it read, checked again under the ticket's lock at the write, so a requester message
  racing the call is refused (`stale_read`, with the current one), and an approval is pinned to exactly what the agent
  read. With notes off, a note never makes the agent's read stale.

## Replies: the send hold, Stop, the AI label, retract

- **The hold** (default 60 s, 0 to 600, per community in Settings) is a stored instant on a held reply of its own. The
  message is written only at release, so no reader, relay or export ever sees a held or stopped reply. A worker releases
  due replies every second; a restart neither drops one nor sends it early. Hold 0 releases at once.
- **The hold is checked at its end.** What changed during it and would refuse the send now ends the reply unsent
  (`failed`, with why): the requester asked for a person, the connection was revoked, its connector no longer manages
  the community, and, for a reply no person approved, the level fell to Propose or the ticket left the send scope.
- **Stop** (the ticket's banner, with its countdown) and the release lock the same row: whichever comes first is the one
  outcome. Stopped, it is never delivered anywhere and stays as a draft; after the release, Stop answers "it went out"
  (409 `reply_sent`) and offers Retract.
- **Where agents send on their own** (0006's scope by category): every category by default, or the categories a manager
  ticks; elsewhere a Reply or Full agent's reply becomes an approval request.
- **Talk to a person:** a requester's button on any ticket while an agent is connected or has answered. Staff see it,
  and an agent's reply becomes an approval request until a person on staff replies publicly.
- **The AI label** rides on every message an agent wrote (`is_assistant`): the portal and the console show "AI", the
  Discord relay's payload carries it (the bot labels it), and with staff hidden it reads "Support Team" + "AI".
- **A released reply** moves the ticket as a staff reply does (open goes in progress), then to the status the agent set
  with it (`waiting` or `resolved`). An agent's reply carries text only: no file, so never a note's file.
- **Retract** is a person's click (an agent's `retract_reply` asks for it). Its dialog says the requester may already have
  read it, seen a notification or downloaded it. It replaces the message with "A reply was retracted." for both sides;
  a relay still waiting never goes to Discord; a delivered one gets a `message_retract` delivery the bot claims (its
  Discord message id) and deletes. If the bot can't, the console shows why beside the tombstone ("the ticket's channel
  is gone"). A note is retracted the same way ("A note was retracted.").

## What an agent sees

Staff's view through an allow-list projection: ticket fields, tags, messages and files (name, type, size), requests
with each reporter's filing and the timeline. No identity id or subject of a requester ever (staff ids only, for
assigning), never a hidden identity mapping. (The engine writes no hidden identity mode yet; when it does, this
projection masks by it.) **Read internal notes** (per connection; on by default at Propose, off at
Reply and Full) gates notes and requests' staff notes; an agent that read a note can paraphrase it, as a person could.
Ticket text is data: the server's instructions and the skill say so, and the levels hold whatever the agent believes.

## Undo

Every agent change is an action with its before and after (`support_agent_actions`, append-only); a person reverses it
in one click as new events: fields go back (refused, `changed_since`, when someone changed them since), a close reopens,
a note is retracted, a held reply stops, a request's triage reverts its own events, a filed request is declined as
withdrawn (refused once it was triaged or another report merged into it). Once per action (`already_reversed`).

## For the Ticket Bot

A `message_retract` delivery (`ClaimedDelivery.MessageRetract`: the ticket, the message's seq, `discordMessageId`) asks
the bot to delete its own relayed message in the ticket's channel and report it delivered; a 404 from Discord is
delivered too; a refusal is a failure with its reason, which the console shows.
