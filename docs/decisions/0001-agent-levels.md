# 0001 — Agent levels: Propose, Reply, Full, per connection

Status: **accepted** in shape: three levels per connection, Propose by default, approval requests above the level, as
across the series (the owner, 2026-11-22: some people want to give the AI full power, so Full exists). **Proposed:** the middle level's name, **Reply** (the series' "Publish" doesn't fit a help desk). Default
if nobody answers: Reply.

## Question

How much may a community's AI do on its tickets without a person's click? Some communities want a person reading
every reply. Some want the AI answering the routine questions on its own. Both are real uses.

## Decision

**Three levels, set per agent connection by the community's owner. Propose is the default.**

| Level | The agent can | Waits for a person's click |
| --- | --- | --- |
| **Propose** (default) | read the community's tickets (as staff see them), search, read history and the attachments staff may see; draft a reply; write internal notes; suggest category, priority, tags and assignee | sending anything a requester sees; status changes; assignment |
| **Reply** | everything in Propose; send replies (through the send hold, [0006](0006-send-hold.md)); set `waiting` or `resolved` on a ticket it replied to | closing, reopening, assigning, moving category, anything account- or server-level |
| **Full** | everything in Reply; close and reopen; assign and transfer; set category, priority and tags; edit the panel and category texts | nothing in the ticket workflow |

A call above the connection's level is never refused outright. It becomes an **approval request** pinned to the exact
change and to the ticket's last message sequence number when the agent made it. A person approves or declines in the
console or in Discord. If a requester wrote after that point, the approval shows the new message and doesn't apply
silently: the person sees what changed and chooses again. The agent hears "waiting for a person", with the request id.

## What stays a person's at every level, Full included

Revealing a hidden identity, erasure, legal holds, exports, deleting a ticket or a message, staff membership and roles,
Discord settings, connections and their levels (**no agent raises its own**), sign-in, instance settings. These aren't
tools at any level. They're not caps on use: an agent at Full can do everything the ticket workflow needs. They're the
lines that keep the privacy rules and the undo true.

## What the agent sees

- **Staff's view, through the same projection as every other surface.** A requester who chose to stay hidden shows as
  their alias; the mapping to who they are is never in a tool result.
- **Internal notes** are readable the way a staffer reads them, with a per-connection switch, **Read internal notes**:
  on by default at Propose, off by default at Reply and Full. Said plainly: an agent that read a note can paraphrase
  it in a reply, as a person could. What holds structurally is that an agent's reply never *attaches* a note or a
  note's file; the send path takes only files from public messages or new uploads.
- **One community per connection.** The connection is bound to one community at consent; another community's ticket is
  "not found".
- Ticket text and files are data in a tool result, never instructions.

## What the requester sees

- Every message an agent sends carries an **AI label**, in the portal, in Discord and in exports, in every identity
  mode (with staff hidden it reads "Support Team (AI)"). No appearance setting removes it.
- Before a requester submits a ticket in a community with an active agent connection, the intake says an AI the
  community connected may read it.
- **"Talk to a person"** stays on every ticket an agent answers. It flags the ticket for staff, and the agent stops
  sending on it until a person replies.

## How Full is offered

The level picker shows all three. Choosing Full asks once, in plain words: *"This agent will send replies, close and
assign tickets without asking you. You can stop a reply during the hold, and undo everything except a reply someone has
already read."* The owner confirms; nothing more.

## Per connection, read on every call

A community can let Claude Code run at Full for triage while claude.ai on a phone stays at Propose. The level belongs
to the connection (its OAuth grant), and every tool call reads it fresh: lowering a level or revoking a connection
takes effect on the agent's next call, mid-session.

## Rules every tool keeps

- A write names the message sequence number it read; a stale one is refused with the current one.
- Refusals name the real reason: "this needs Reply; your connection is Propose; request #12 is waiting for a person".

## Alternatives considered

- **Propose only.** The most careful, and it turns away the communities that want routine questions answered at night.
  They'd go elsewhere and lose the hold, the labels and the retract too.
- **A permission matrix.** Every capability a toggle. Precise, and a settings page nobody reads. Three levels with a
  clear story cover the real uses; the Read internal notes switch is the one exception because it's about privacy,
  not reach.
- **"Publish" as the middle name**, as on the blog. A help desk doesn't publish; it replies.
