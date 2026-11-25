# Roadmap

Each milestone ships on its own and is **not done** until every box below it is verified against the running product.
Step counts are desktop / phone.

## AS0 — repository set up

- [x] Charter ([CLAUDE.md](../CLAUDE.md)), [vision](VISION.md), decisions 0001–0006, this roadmap, the
      [Railway template plan](self-host/railway-template.md), the [reuse policy](REUSE.md).
- [x] [LICENSE](../LICENSE): PolyForm Noncommercial 1.0.0, unmodified, with the Required Notice; [CLA](../CLA.md) and
      [CONTRIBUTING](../CONTRIBUTING.md).
- [x] A .NET 10 service that builds, answers `GET /healthz` with `{"status":"ok"}` and `GET /version` with the version
      and commit, with passing tests.
- [x] Dockerfile, compose (Postgres + the service), `.env.example`, CI that tests, checks for host-product names in the
      code, builds the image, boots it, and checks `/healthz` and that `/version` names the pushed commit.
- [x] CI green on the first push, image included
      ([run 45018726844](https://github.com/LilyHatvani/agent-support/actions/runs/45018726844) at `e16526d`, all three
      jobs).

## AS1 — the engine moves in

The ticket engine arrives as a clean import from one pinned Echo of Dreams commit, after Echo of Dreams' support
cutover ([0003](decisions/0003-home-and-engine-import.md)).

**Behaviour:**
- [ ] `AgentSupport.Core`, `AgentSupport.Api` and `AgentSupport.Client` build here; the engine's tests come across and
      pass on Postgres 18 in CI.
- [ ] The image migrates its schema at boot on a stock Postgres, in the configured schema name.
- [ ] On a database already holding the engine's schema at the import shape, the migrator adopts it without running
      `0001`; on a different shape it refuses to boot and names the difference.
- [ ] Sign-in tokens from a configured trusted issuer (JWKS URL + issuer) are accepted; none is accepted from an issuer
      that isn't configured.
- [ ] A release workflow publishes a tagged image: a `vX.Y.Z` tag builds and pushes
      `ghcr.io/lilyhatvani/agent-support:X.Y.Z`, the version comes from the tag, and `/version` on that image names the
      version and the tagged commit ([0004](decisions/0004-release-and-licence.md#history-and-releases)).

**Invariants:**
- [ ] No host product's name in a public type, route, column or tool; CI fails on one (provenance in REUSE.md excepted).
- [ ] Beside CI's text check, a test walks the public surface (exported types, mapped route patterns, the column names
      in the migration files, and MCP tool names once there are any) and fails on a host product's name. Its endpoint
      enumerator is the one any later test that walks every route reuses.
- [ ] Migrations `0001` and `0002` arrive in the same commit; no build of this repository, published or from source,
      carries one without the other ([0003](decisions/0003-home-and-engine-import.md#the-schema-after-the-move)).
- [ ] No credential, private URL or private database name in the repository.
- [ ] The repository's history has no commit from Echo of Dreams' history; every imported file has a REUSE.md row
      with its source commit.

**Edges:**
- [ ] A boot migration that fails leaves no partial schema, and the log names the step.

## AS2 — Echo of Dreams runs the released image (in Echo of Dreams' repository)

**User use cases:**
- [ ] As an Echo of Dreams user, I open and follow tickets on its support site exactly as before, with the same
      numbers, links, files and sign-in, and no Discord.

**Behaviour:**
- [ ] Migration `0002` renames the host-specific values on live rows in one transaction, rehearsed on a restored copy
      first.

**Invariants:**
- [ ] Echo of Dreams' support runs a released `agent-support` image pinned in its deployment configuration, and no
      copy of the engine or its schema files remains in Echo of Dreams' tree.
- [ ] Echo of Dreams' support stays free of Discord, guild membership, any plan, subscription or currency.

**Edges:**
- [ ] A swap aborted before `0002` commits leaves Echo of Dreams on its previous engine with no data changed
      (adoption reads only; `0002` runs in one transaction).
- [ ] `0002` is a one-way cutover: after it commits, rollback means restoring the rehearsed backup, and the rehearsal
      shows Echo of Dreams' previous engine running on that restore
      ([0003](decisions/0003-home-and-engine-import.md#the-schema-after-the-move)).

## AS3 — standalone core

Sign-in, setup, community tenants, the console, attachments.

**User use cases:**
- [ ] As an instance owner, I sign in with Discord, paste the setup token, and the instance is mine (2 / 2).

**Behaviour:**
- [ ] Sign-in with Discord and Google through `AgentKit.ProviderSignIn`; the setup token claims the instance at first
      sign-in, then burns.
- [ ] Community tenants keyed by Discord server; members, and staff capabilities from Discord roles.
- [ ] The console: a requester's tickets, staff's inbox and ticket view, settings.
- [ ] Attachments on any S3-compatible bucket, by presigned upload.

**Invariants:**
- [ ] No staffer, requester or connection of one community reads or changes anything of another ("not found").

**Edges:**
- [ ] A lost setup token: a new `Support__SetupToken` value reopens setup for the same instance, with no data lost.
- [ ] No bucket configured: uploads show as off where people would attach, with the reason; tickets work.

## AS4 — the Discord bot

**User use cases:**
- [ ] As an instance owner, I invite my bot from the setup page's link, see its one welcome message, run `/setup`, and
      my server has a ticket panel (4 / 4).
- [ ] As a member of that server, I open a ticket from the panel (3 / 3) and get a staff reply, in Discord and in the
      web portal; staff reply in one step.

**Behaviour:**
- [ ] The relay, commands, panel and catch-up come from `AgentSupport.Discord`, the same package every bot host uses,
      Echo of Dreams' included; a parity test covers every operation.

**Invariants:**
- [ ] Staff on Discord are the server's Administrators or its configured support role, in every bot host.
- [ ] An instance holds only its own bot's token.

**Edges:**
- [ ] The bot offline: the web desk keeps working, the panel's failure links the portal, and on return catch-up records
      every message posted while it was away, once.

## AS5 — the MCP door

Levels, approval requests, the send hold, retract, labels ([0001](decisions/0001-agent-levels.md),
[0006](decisions/0006-send-hold.md)).

**User use cases:**
- [ ] As an instance owner, I connect claude.ai as a custom connector from Settings → AI connections at Propose
      (4 / 4), and Claude drafts a reply that staff send in one click (2 / 2).
- [ ] As staff, I stop an agent's held reply from the ticket's banner in one click, and it is never delivered.
- [ ] As staff, I retract a delivered agent reply; the Discord message is gone, the portal shows "A reply was
      retracted", and the dialog told me the requester may have read it.

**Behaviour:**
- [ ] A new connection starts at Propose; the level is read on every call; lowering it takes effect on the next call.
- [ ] A call above the level returns an approval request pinned to the change and the ticket's last message; a
      requester message after that point stops it applying silently and is shown to the approver.
- [ ] An agent's reply waits for the community's hold before any transport can claim it; Stop removes it for every
      transport.
- [ ] Every agent-sent message carries the AI label in the portal, in Discord and in exports, in every identity mode.
- [ ] With an agent connection active, the requester's intake shows the AI notice before submission.

**Invariants:**
- [ ] An agent never receives a hidden identity mapping; it can't reveal, erase, hold, export or delete, or change any
      connection's level, at any level (a test calls each tool at each level).
- [ ] An agent's reply can't attach an internal note or a note's file; with Read internal notes off, no note text is
      in any tool result.
- [ ] Revoking every agent connection leaves every human ticket workflow working.
- [ ] A connection of one community can't read, draft on or approve anything in another ("not found").
- [ ] MCP OAuth and sign-in are the agent-kit packages, not copies.

**Edges:**
- [ ] Stop pressed as the hold ends: exactly one outcome, shown to both sides.
- [ ] Retract when the Discord message is gone or the bot lost access: the portal tombstone applies; the console says
      the Discord side couldn't be changed, and why.
- [ ] An approval request whose ticket closed or moved says so and doesn't apply.
- [ ] A revoked connection's next call fails with "connection revoked", mid-session.

## AS6 — hosted for other servers

On Echo of Dreams' instance, invitation-only and free ([0005](decisions/0005-hosted-and-self-hosted.md)).

**User use cases:**
- [ ] As an invited server owner, I install the hosted bot and run my server's desk from the hosted console without an
      Echo of Dreams account.
- [ ] As a hosted community owner, I export my community and import it into a self-hosted instance; tickets, messages,
      files, categories and settings arrive, and the page says the new bot must be invited.

**Invariants:**
- [ ] Echo of Dreams' own tenant is absent from community discovery and install counts.
- [ ] The hosted instance holds no customer's bot token.
- [ ] Ordinary ticket use stays free on hosted within its published limits.

## AS7 — the Railway template

The [template plan](self-host/railway-template.md), published.

**User use cases:**
- [ ] As a server owner, I deploy from the README's Deploy on Railway button into a fresh Railway account, filling
      nothing in, and the deploy goes green and opens the setup page (3 / 3).
- [ ] As that owner, the setup page walks me through creating the Discord application with a copy button and a live
      check per value, the Message Content intent included.
- [ ] As a self-hoster, the template overview and the setup page tell me how to turn on Auto Updates; after a patch
      release (until 1.0; a minor release too from 1.0) my instance updates inside my window and keeps every ticket.

**Behaviour:**
- [ ] The template deploys `support` and `bot` from one GHCR image at a pinned tag, with Postgres and a bucket, every
      secret generated by `secret()`.
- [ ] `support` answers `/healthz` and serves setup with no Discord variables set; `bot` stays healthy and says it has
      no token.
- [ ] With Auto Updates on ("patches only" until 1.0), an instance moves to a new patch release inside its window and
      boots on the migrated schema. From 1.0 ("minor updates and patches"), it also takes minor releases, and the
      previous minor version still runs against the migrated schema.

**Invariants:**
- [ ] Hosted and self-hosted run the same image digest for the same version.
- [ ] A self-hosted instance makes no request to any host its owner didn't configure (an egress capture of a full first
      run).

**Edges:**
- [ ] Wrong or missing Discord values: the setup line names which value is wrong; nothing half-configures.
- [ ] A failed boot migration: the previous image keeps serving, and the log names the step.

## Later (not committed)

- Both identity-hiding modes in Discord, PDF and text transcripts, lifecycle settings.
- Importing other ticket bots' transcripts through the import routes.
- Email in and out.
