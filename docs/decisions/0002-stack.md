# 0002 — Stack: the series' skeleton and the agent-kit packages

Status: **accepted** as the series default for the service (the stack the owner set up Agent Blog on, 2026-11-22).
**Proposed:** the console framework, below. Versions are checked again before the code that uses them.

## Decision

| Part | Choice | Notes |
| --- | --- | --- |
| Service | .NET 10, ASP.NET Core minimal APIs, one process for the desk, the console, the MCP door and the workers | the same image runs the Discord bot with `AGENT_SUPPORT_ROLE=bot` |
| MCP | `ModelContextProtocol.AspNetCore`, Streamable HTTP, stateless sessions | as Agent Blog |
| OAuth for MCP clients | NuGet `AgentKit.McpOAuth` | one issuer per deployment, `/mcp`; the consent page asks which community the connection is for |
| Sign-in | NuGet `AgentKit.ProviderSignIn` (Discord, Google) | matched by provider account id, never email |
| A trusted issuer | an operator may also accept sign-in tokens from an issuer it configures (JWKS URL + issuer) | how a hosting platform brings its own accounts; generic, no platform named in code |
| Discord | Discord.Net, in one library (`AgentSupport.Discord`): the relay, the ticket commands, the panel, the staff rule | written once, used by every bot host |
| Data | Npgsql + Dapper, hand-written SQL, numbered run-once migrations at boot, in a configurable schema (default `support`) | `AgentKit.Postgres` once it is published |
| Database | Postgres 18 | |
| Attachments | any S3-compatible bucket (Railway buckets, R2, MinIO), presigned uploads | `AgentKit.Storage` once it is published; without a bucket, uploads are off and say so |
| Console | **proposed:** Preact + Vite PWA served by the service | see below |
| Deployment | one Docker image on GHCR; a Railway template; compose for everyone else | |

## Why

- The two hardest pieces, an MCP door that claude.ai and ChatGPT accept and safe sign-in, are published packages.
  This product consumes them; it doesn't rebuild them.
- The engine coming in ([0003](0003-home-and-engine-import.md)) is already .NET, Npgsql and Dapper on Postgres.
- One process keeps a self-hosted install to a small bill; the bot is a second service only because a Discord gateway
  is a singleton and a bot outage must not take the web desk down.

## The console (proposed)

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
