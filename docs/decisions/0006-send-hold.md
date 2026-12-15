# 0006 — A reply an agent sends waits out a hold; after delivery it can be retracted, not undone

Status: **proposed** · default if nobody answers: a **60-second hold**, set per community, 0 allowed, **plus scope by
category** (Reply and Full send on their own only in categories the community picks).

## Question

On the blog, everything an agent does can be undone. On a help desk it can't: a reply a requester has read can't be
unread. What do Reply and Full need instead, and how is it said?

## Options

1. **A send hold:** an agent's reply waits before any transport may deliver it, visible to staff with a Stop button.
2. **Scope by category:** an agent sends on its own only in categories the community chose ("how do I" yes, appeals
   no); elsewhere its send becomes an approval request.
3. **Approved templates:** an agent sends on its own only replies built from templates a person approved.

## Decision (proposed)

**1 and 2 together.** Templates would turn away most of what a community wants an agent for; they can come later as a
further scope.

### The hold

- An agent's reply is stored with a not-before instant on every delivery it creates. No transport may claim it before
  that instant, and the web portal shows it to the requester only from the same instant. Staff see the reply with a
  countdown and **Stop**.
- **Stopped means never delivered, on any surface.** The reply stays on the ticket as a draft.
- **Default 60 seconds**, set per community; 0 is allowed.
- **Glitches:** the hold is a stored instant, not a process timer. A restart or a deploy during it neither drops the
  reply nor sends it early: it goes out at the first claim after the instant. If staff can't reach the console during
  the hold, the reply sends when the hold ends, as configured. A community that wants a person on every reply uses
  Propose, not a longer hold.
- Stop pressed as the hold ends has exactly one outcome, shown to both sides.

### Undo, honestly

| Action | Undo |
| --- | --- |
| Internal note, suggestion, tag, category, priority, assignee, status | each is an event; one click writes the reverse event. Real undo |
| Draft reply | deleted or edited before sending. Real undo |
| Close | reopen (audited). Real undo |
| **Sent reply, before delivery** | the hold: Stop, and it is never delivered |
| **Sent reply, after delivery** | **not undoable; retractable.** Retract deletes the bot's Discord message (the bot wrote it, so it can) and replaces the portal message with "A reply was retracted" for both sides. The event keeps who sent it and who retracted it. The requester may already have read it, seen a notification preview or downloaded an export, and the Retract dialog says so in those words. A person retracts; an agent at Reply can't retract without a click |

If the Discord message is already gone or the bot lost access, the portal tombstone still applies and the console says
the Discord side couldn't be changed, and why.

This is the one place the series' "everything stays undoable" isn't true, and the level picker's Full prompt says so
([0001](0001-agent-levels.md)).

## Alternatives considered

- **No hold, retract only.** Simpler, and it moves every catch to after the requester has seen the reply.
- **A long default hold** (minutes). It makes Reply feel like Propose with extra steps, and a timer can't stand in for
  a person; Propose is the level for a person on every reply.

## As built (2026-12-14, AS5)

Both parts of the proposed default: a 60-second hold set per community (0 to 600) and the categories where Reply and
Full send on their own (every one by default). The not-before instant is stored on the held reply itself rather than on
each delivery: the message is written only when the hold ends, so no transport can claim it and no page or export can
show it early, with no reader having to know about holds. Stop and the release lock that one row, so a Stop at the last
second has exactly one outcome. [specs/mcp.md](../specs/mcp.md) has the rest.

