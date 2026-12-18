# 0003 — This repository is the engine's home; the engine comes in as a clean import

Status: **proposed** · default if nobody answers: **A**, below. The direction (one engine, run hosted and self-hosted)
is the owner's (2026-11-22, [0005](0005-hosted-and-self-hosted.md)); where the code lives is this record.

**Amended 2026-12-14 (the owner's ruling):** no data migration and no cutover window. The new ticket system is built and
tested here on its own first, its Discord bot included; Echo of Dreams integrates only after that, running in parallel
with its own tickets, and its existing Discord bot keeps running. So the import didn't wait for a cutover: it was taken
from Echo of Dreams' engine at its tip on 2026-12-14 (the commit is recorded in [REUSE.md](../REUSE.md)), and the
engine has been edited only here since.

## Question

The ticket engine exists: Echo of Dreams built it for its own support and for Discord communities, multi-tenant from
the start, with an audience projection, a status machine, an outbox per transport, attachments, erasure and legal
holds. It lives in Echo of Dreams' private repository. How does it become this product without two engines drifting
apart?

## Options

| Option | How Echo of Dreams runs the engine | For | Against |
| --- | --- | --- | --- |
| **A. This repository is the home; Echo of Dreams runs the released image and uses NuGet packages** | its support service deploys `ghcr.io/lilyhatvani/agent-support:<version>`; its callers reference `AgentSupport.Client` and `AgentSupport.Discord` from nuget.org | hosted and self-hosted are literally the same artifact; the boundary is a repository boundary; public packages need no token anywhere | a change across the engine and Echo of Dreams is two releases, engine first |
| B. This repository is the home; Echo of Dreams vendors the source with a sync check | Echo of Dreams builds from vendored files pinned to a tag | one gate tests both together | hosted no longer runs the released image; two copies of the code |
| C. A subtree of Echo of Dreams' repository pushed here | edited there, published here | one place to edit | a private history and its messages leak into public history |
| D. Start fresh here from the engine's design | Echo of Dreams keeps its own engine | clean code | two engines that drift; the extraction isn't done |

## Decision (proposed)

**A.** After the import, this repository is the only place the engine, its schema, the MCP door, sign-in, the console
and the Discord transport are edited. Echo of Dreams keeps only what is Echo of Dreams': its adapter (who a person is
to its support), its own support console, its one-time migrator for legacy tickets, its bot's host, and the deployment
setting that pins the image version. **B** is the fallback if the owner wants one gate to test engine and platform
changes in one commit; it gives up "hosted runs the released image", so it isn't the default.

## How the code moves (AS1)

- **A clean import, not history.** The engine is copied from one pinned commit of Echo of Dreams (its tip on
  2026-12-14; first planned for after its support cutover, which the owner withdrew), renamed into `AgentSupport.*`, and
  each file's source is recorded in [REUSE.md](../REUSE.md). Echo of Dreams' repository is private, so its history and commit messages never
  come here; provenance lives in REUSE.md's commit column. This repository's history starts at the import.
- **Generic where it was specific.** What named the original host becomes configuration: a trusted issuer (JWKS URL +
  issuer) instead of a fixed one; an `integrated` tenant kind for a tenant whose people and capabilities come from an
  adapter URL; callers declared in configuration with their route sets; a small logging seam instead of the host's
  logging library; the product's own migrator. Behaviour stays identical for the existing tenant, and its tests come
  across and pass against the generic names.
- **One writer during the move.** From the import commit until Echo of Dreams runs the image (AS2), the engine files in
  Echo of Dreams are frozen, checked by a hash in its own gate. A fix the engine needs in that window lands here first
  and is copied back with its commit named.
- **Done at the import (2026-12-14):** the issuer, the integrated tenant's key, the adapter's URL and the callers' secrets
  are configuration with no built-in default; the platform's three callers are `platform`, `bot` and `importer`, each
  with its fixed route set (declaring callers and their route sets in configuration is still to come); the engine logs
  through a small seam of its own; the boot migration is AgentKit.Postgres's run-once migrator. Still open for AS1: a
  configurable schema name (the SQL names `support`); adoption by fingerprint; the release image's tag; and the two
  logins below (today one
  login migrates and every serving session takes the `support_runtime` role; a pooled connection keeps that role
  after its reset (`RuntimeRoleTests`), but with a superuser login a session that ran `SET ROLE NONE` would be the
  superuser, where the source served through a plain runtime login). Done since, at AS3: readiness creates the
  integrated tenant from its configured key (provisioning, as the import's seed was, for an importer to fill before it
  activates), through `fn_support_ensure_integrated_tenant`.

## The schema after the move

- The service migrates its own schema at boot, numbered run-once files, inside a configurable schema name (default
  `support`). The same image runs in its own Postgres (the template) or inside an operator's existing database
  (hosted), with no data move.
- **Adoption:** migration `0001` is the exact schema at the import commit (its code as imported; its comments
  rewritten, which changes no catalog object but the function bodies `0002` replaces anyway). On a database that already has that schema
  at that shape, the migrator checks a fingerprint of the catalog and records `0001` as applied instead of running it.
  A mismatch stops the boot and names the difference; nothing is half-applied.
- **The rename** of host-specific values to the generic ones is migration `0002`: accept both, update the rows, drop
  the old values, in one transaction. It runs on live data at AS2, on Echo of Dreams' database, so it is rehearsed on
  a restored copy first. The AS2 run is its only run on live data as long as no build carries `0001` without `0002`
  (published or built from source): a fresh install from a build that carries `0002` runs it on an empty schema, and
  an install from a build with `0001` alone would meet `0002` on its own live data.
- **0002 is a one-way cutover; after it commits, rollback means restoring the rehearsed backup; the additive rule
  starts at 1.0** ([0004](0004-release-and-licence.md#history-and-releases)). An engine that reads the old values
  can't run on the schema 0002 leaves, so going back to Echo of Dreams' in-tree engine is a restore, never an image
  swap. An aborted swap before 0002 commits changes no data ([ROADMAP](../ROADMAP.md) AS2).
- **Roles:** a schema-owner login for migrations and a runtime login limited to the engine's functions. On the template
  both come from Railway's Postgres.

## What the import left

`0001` still carries the host's stored values (the reserved tenant kind, its seeded row, the adapter's and the import's
names) because it is the import's shape; CI's name check excepts that one file, and `0002`, in the same commit, renames
every value, replaces every function and removes the seeded tenant while nothing has used it. A test migrates a fresh
database and reads the whole catalog for the host's name. Without a cutover, no database holds rows `0002` would have to
move that anyone has asked to keep: the cutover that would have filled one was withdrawn. `0002` has not been run against
rows in the old shape, and caller ids already stored in the append-only events keep their old text.
