# 0005 — Hosted by Echo of Dreams first, then self-hosted from a Railway template

Status: **accepted** in direction (the owner, 2026-11-22: Echo of Dreams runs a hosted version first, then the same
product is offered as a Railway template for self-hosting). The open points below are the owner's; each has a default.

## Decision

**One codebase, one image, two ways to run it.**

- **Hosted:** Echo of Dreams runs one deployment with many tenants. Its own support is one tenant, signing in with its
  accounts through the trusted-issuer path ([0002](0002-stack.md)); Discord communities are the others, one tenant per
  server, through the hosted bot application. A community needs no Echo of Dreams account, subscription or currency.
  Echo of Dreams' own tenant never appears in community discovery or install counts.
- **Self-hosted:** the same image from the Railway template (or compose anywhere Docker runs), with its own Postgres,
  bucket and Discord application. One instance owner; any number of community tenants, one per server its bot is
  invited to. No account with us, no call to any host we run, no telemetry.
- **Moving between them is one button each way** (AS6): export a community from hosted, import it into a self-hosted
  copy. Tickets, messages, files, categories and settings travel; Discord bindings are re-made and tokens never
  travel.

## What this fixes now, before any engine code

- **Every row carries its tenant from the first migration**, and every query and tool is scoped to one tenant,
  resolved from the connection or the session. A test calls each tool as a connection of community A against B's ids
  and expects "not found".
- **Two services from one image:** `support` (the desk, the console, the MCP door, the workers) and `bot` (the Discord
  gateway, `AGENT_SUPPORT_ROLE=bot`). A bot outage leaves the web desk working, and a gateway session is one connection
  per application, so the bot runs as a single replica.
- **The hosted instance holds no customer's bot token.** Hosted runs only its own bot application; a community that
  wants its own bot self-hosts. A self-hosted instance holds only its owner's token.
- **No host product's name in the code.** What hosted needs beyond the self-hosted shape is configuration and an
  adapter that lives in the operator's own repository.

## Open points (the owner's)

1. **The order.** Hosted first, as the owner said, then the template. The template doesn't depend on hosted, and
   opening hosted to strangers needs terms, an abuse path and Discord's review of the public application. **Default:**
   the owner's order, with hosted invitation-only and free so it waits on none of those.
2. **What is paid on hosted.** With self-host free for noncommercial use, hosted would charge for running it
   (capacity, storage), not for features. **Default:** decided together with opening hosted to everyone; until then
   hosted is free and invitation-only and nothing is gated.
3. **The hosted name.** **Default:** "EoD Ticket Bot", with its front page saying it runs Agent Support and linking
   here.
4. **Requesters who stay hidden in Discord** (ticket intake by DM, or web only). **Default:** web only until decided.

## Discord's terms, said plainly

Discord's rule that training on message content needs Discord's permission binds the application's developer: on a
self-hosted instance that is the self-hoster; on hosted it is Echo of Dreams. The setup page and the hosted terms say
so.

## Not changed

The principles hold in both ways of running it: levels per connection, the send hold and retract, AI labels, tenancy,
no model calls in the server.
