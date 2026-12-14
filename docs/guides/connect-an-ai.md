# Connect your community's AI

Your staff already use an AI. Connect it to your desk and it reads tickets, drafts answers and sorts them, at the level
you choose. The full rules are in [specs/mcp.md](../specs/mcp.md).

## Connect it

1. Open your community's **Settings** and find **AI connections**. Copy the address shown there (`<your desk>/mcp`).
2. In your AI:
   - **claude.ai:** Settings → Connectors → Add custom connector, paste the address.
   - **Claude Code:** `claude mcp add --transport http support <your desk>/mcp`.
   - **ChatGPT** and other MCP clients: add a remote MCP server with the address.
3. Its sign-in opens this desk. Sign in if asked, pick the community, give it a label, and allow it.

Only the instance's owner and a community's owners can connect an AI. Every new connection starts at **Propose**.

## Pick its level

- **Propose:** it reads tickets as staff do, writes internal notes, drafts replies and suggests status, category,
  priority, tags and assignee. A person sends and changes: its requests wait on the **Approvals** page.
- **Reply:** it also sends replies on its own, after your send hold, and marks a ticket it answered waiting or resolved.
- **Full:** it also closes, reopens, assigns and sorts tickets, and triages requests. Choosing Full asks you to confirm
  once: it will act without asking you; you can stop a reply during the hold, and undo everything except a reply someone
  has already read.

Change it any time in Settings; it applies to the agent's very next call. **Revoke** ends it there and then.

## What stays yours

- **Approvals:** each request shows the exact change, and anything the requester wrote since the agent asked. Approve
  applies it; Decline takes a note the agent reads.
- **The send hold:** an agent's reply waits (60 seconds unless you change it) before anyone sees it. The ticket shows it
  with a countdown and **Stop**: stopped, it is never delivered. You can also pick the categories where agents send on
  their own; elsewhere each reply waits for your approval.
- **Undo:** each ticket lists what agents did there, each with Undo.
- **Retract:** a reply that went out can't be unread. Retract replaces it with "A reply was retracted" on the web and
  the bot deletes it in Discord; the requester may already have read it, and the dialog says so.
- **Read internal notes:** on at Propose, off at Reply and Full unless you switch it.
- Some things are never an AI's, at any level: revealing who someone is, erasing or exporting data, deleting,
  staff and roles, Discord settings, its own or anyone's connection.

## What your members see

Every message an AI wrote carries an **AI** label, on the web and in Discord. Before they submit a ticket they're told
an AI your community connected may read it, and any ticket offers **Talk to a person**: then the AI stays quiet there
until one of your staff replies.
