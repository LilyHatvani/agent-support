# Railway template: what "Deploy on Railway" will set up

Status: **planned, not yet published.** **Waits on:** AS4 (the bot) and AS5 (the MCP door), then AS7 publishes it with
the first released image ([0004](../decisions/0004-release-and-licence.md)). Until then there is no template and no
image to deploy.

## Services

| Service | Source | Settings |
| --- | --- | --- |
| `Postgres` | Railway's Postgres | defaults, with its volume |
| `attachments` | a Railway bucket | defaults. Without it, uploads are off and the console says so where people would attach |
| `support` | image `ghcr.io/lilyhatvani/agent-support:<version>` | the desk, the console, the MCP door and the workers in one process; healthcheck `/healthz`; a generated public domain; 1 replica |
| `bot` | the same image, `AGENT_SUPPORT_ROLE=bot` | the Discord gateway; no public domain; 1 replica (a gateway session is one connection per application); healthcheck `/healthz` on its private port |

Two services, not one: a bot outage must not take the web desk with it, and the gateway is a singleton while the desk
is not.

## Variables on `support`

| Variable | Template value | Why |
| --- | --- | --- |
| `DATABASE_URL` | `${{Postgres.DATABASE_URL}}` | the schema owner's connection; the service migrates with it at boot |
| `Support__PublicUrl` | `https://${{RAILWAY_PUBLIC_DOMAIN}}` | links, OAuth redirect URIs, the MCP issuer |
| `Support__SetupToken` | `${{secret(64, "abcdef0123456789")}}` | claims the instance for its owner at first sign-in, then burns; a new value reopens setup (recovery) |
| `Support__Secrets__MasterKey` | `${{secret(64, "abcdef0123456789")}}` | seals stored credentials; never in an export |
| `HELPDESK_BOT_SECRET` | `${{secret(64, "abcdef0123456789")}}` | the bot's credential on the private bot routes |
| `HELPDESK_BOT_APPLICATION_ID` | empty, described | the bot's Discord application: the relay's only claimant, and the console's invite link |
| `SUPPORT_ATTACHMENTS_ENDPOINT`, `_BUCKET`, `_REGION`, `_ACCESS_KEY_ID`, `_SECRET_ACCESS_KEY` | references to `attachments`' variables | by reference, so a credential reset needs no edit; the bucket's CORS lets the public URL POST (the browser uploads straight to it) |
| `Support__Auth__Discord__ClientId`, `Support__Auth__Discord__ClientSecret` | empty, described as "from your Discord application; setup shows where" | sign-in for owners, staff and requesters |
| `Support__Auth__Google__ClientId`, `Support__Auth__Google__ClientSecret` | empty, optional | a second way in for the owner |
| `Support__Proxy__ForwardedForHops` | `1` | per-client rate limits behind Railway's proxy |

## Variables on `bot`

| Variable | Template value | Why |
| --- | --- | --- |
| `AGENT_SUPPORT_ROLE` | `bot` | the image's bot entrypoint |
| `HELPDESK_API_URL` | `http://${{support.RAILWAY_PRIVATE_DOMAIN}}:8080` | private network only; the bot routes are refused on the public domain |
| `HELPDESK_BOT_SECRET` | `${{support.HELPDESK_BOT_SECRET}}` | the same secret, by reference |
| `HELPDESK_BOT_APPLICATION_ID` | `${{support.HELPDESK_BOT_APPLICATION_ID}}` | the same application, by reference |
| `HELPDESK_BOT_TOKEN` | empty, described | the bot waits, healthy, saying in its log what it is missing |

**Never** hard-code a credential in the template: every secret comes from `secret()`. Every variable the deploy screen
shows may be left empty. **The deploy goes green with nothing filled in**, and the setup page takes over.

## First run

1. **Deploy** from the button. Nothing needs filling in.
2. **Open the generated domain.** The setup page shows a checklist, each line checked live, with copy buttons for the
   exact values:
   - Create a Discord application (a link straight to the developer portal). Copy its Application ID and OAuth2 client
     secret into the two `support` variables, and add the redirect URI the page shows
     (`<public url>/api/auth/discord/callback`).
   - On the application's Bot tab, reset and copy the token into `bot`'s `HELPDESK_BOT_TOKEN`, copy the Application ID
     into `support`'s `HELPDESK_BOT_APPLICATION_ID`, and turn on the **Message Content** and **Server Members** intents.
     Both are privileged; the page links Discord's rule for when they need review rather than stating it.
   - Railway redeploys the services whose variables changed; each line turns green as it answers.
3. **Sign in with Discord** and enter the setup token (in Railway's Variables tab for `support`). The instance is now
   yours.
4. **Invite the bot** with the link the console builds (`bot` + `applications.commands`, only the permissions the
   ticket features need). The bot posts one welcome message and points at `/ticket-setup config`.
5. **Set up and open a ticket:** `/ticket-setup config` in Discord (it connects the server, as the desk's owner) or
   Settings in the console (categories, the support role, the log channel, channels or threads), then `/ticket-panel`
   and the panel's **Open a ticket** button.

The Discord portal steps are Discord's and can't be shortened from here; the page cuts what it can (direct links, exact
values, a live check per line) and says what each value is for.

## Updates

- Railway's template-update notices reach only services built from a GitHub repository; image services don't get
  them. Image services do get **Auto Updates**: GHCR is a supported registry, and a semver tag moves to newer versions
  inside a maintenance window you pick, either "patches only" or "minor updates and patches".
- **So:** turn on Auto Updates on `support` and `bot`, with a window: **"patches only" until 1.0**, since before 1.0 a
  minor version may break; "minor updates and patches" from 1.0. The new image migrates its schema at boot. The
  template overview and the setup page say this, since it's a setting you turn on.
- **The additive rule starts at 1.0:** from 1.0.0, within a major version, migrations are additive and the previous
  minor version runs on the new schema, so a Railway rollback to the last image works. A breaking schema change is a
  new major version, which Auto Updates never picks up. Migration `0002` is a one-way cutover; after it commits,
  rollback means restoring the rehearsed backup (on Echo of Dreams' database, the only live one it meets). The template
  ships an image that carries `0002`, so a fresh template install runs it on an empty schema ([0003](../decisions/0003-home-and-engine-import.md#the-schema-after-the-move)).
- Postgres itself isn't updated by the template; Railway's Postgres service has its own.
- **To check at AS7:** whether a template can preset Auto Updates, and whether the template composer accepts a bucket.

## Listing

| Field | Text |
| --- | --- |
| Name | Agent Support |
| Short description | A ticket desk for your Discord server that your AI can work in, over MCP. |
| Category | picked from Railway's list at publish (Bots or Other) |
| Overview, licence line | Source-available, free for noncommercial use, under the PolyForm Noncommercial License 1.0.0. Commercial use, such as selling hosting of it, needs a licence from the owner (see the README). |

The overview also carries the Auto Updates step from [Updates](#updates). The image carries the same licence:
`/app/LICENSE`, with its Required Notice, and the `org.opencontainers.image.licenses` label.
