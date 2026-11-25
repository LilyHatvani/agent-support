# The about page

Status: **built at AS0, pre-release text** (2026-11-25). Milestone **AS7b** closes in the same release as AS7, when the
install section gains the published template's Deploy button and a measured cost line. On unless
`Support__About__Enabled=false`. **Built:** every section below, served by the service, with the text saying plainly
that the product is pre-release; the Railway install reads as planned, with a link to the template plan and no
button. **Waits on AS7:** the Deploy button, the cost line, the card image for link previews, and the AS7b boxes below.

One public page, `/about`, served by the service itself, that introduces Agent Support to someone who has never heard of
it: what it is, what it covers, the licence, how to install it, how to run it yourself, where the code is, and the demo.

**Where people find it:** every instance serves its own `/about`, describing the software its members are using. The
hosted instance ([0005](../decisions/0005-hosted-and-self-hosted.md)) serves the product's public one at its
`support.` host's `/about` (the owner, 2026-11-25), and the README, the Railway template's overview and the hosted
front page link there.

## What the series does, and what this takes

- **Agent Blog** presents itself through its README and its sign-in page (*"Just looking? Try the demo"*); it has no
  landing page. This page carries the README's content for people who won't read a repository.
- **The shape it takes:** one page with a side nav, deep-linkable anchors, a light/dark switch, a quick start, install
  and licence sections, and no cookies, analytics, third-party fonts or scripts. It is served by the product, not a
  separate site, so it needs no service, domain or deploy of its own, and it always describes the version it is
  served by.

## What the page holds

One page, sections in this order, each an anchor (`/about#install` and so on), a side nav on desktop and a section menu
on a phone:

1. **What it is.** The README's opening: a help desk your AI works in; tickets from Discord and the web in one place;
   the AI the team already uses works them at the level the community gives it. Who it's for (the vision's list).
2. **What it covers.**
   - **Agent levels:** Propose, Reply, Full, the table from the README, the lines a person keeps at every level, and
     approval requests above the level.
   - **Discord and web tickets:** a panel in the server, private ticket channels, a web portal for people who'd rather
     not use Discord, one history.
   - **MCP:** connect claude.ai, ChatGPT, Claude Code or any MCP client; the server never calls a model.
   - **Honest about undo:** the send hold, Stop, retract, the AI label.
   - **Hosted and self-hosted:** one image, the same features, moving between them with an export and an import.
3. **Try it.** Two buttons: **See it as staff** (`/demo`) and **See it as a member** (`/demo/member`), with one line on
   what each shows and that nothing in the demo can be changed. Built from `Support__PublicUrl`, so they point at the
   host that serves the demo even when this page is served on another. Shown only when this instance's demo is on;
   otherwise the section links the README, which names the public demo.
4. **Install.**
   - **One click on Railway:** the Deploy on Railway button, what it creates (the services table from the template
     plan, in plain words), what it costs to run (a measured range, stated as Railway's usage pricing, not a promise),
     and the five first-run steps.
   - **Anywhere Docker runs:** the compose quick start, as commands with a copy button:
     `git clone …`, `cp .env.example .env`, `docker compose up`, open `http://localhost:8080`, follow the setup page.
5. **Run it yourself.** Updates (Auto Updates on Railway, image tags elsewhere), backups of Postgres and the bucket,
   the Discord application's intent, "no telemetry, no licence check, no update ping", and links to the self-host docs.
6. **Licence.** PolyForm Noncommercial 1.0.0 in plain words: free to run and change for a noncommercial purpose; any
   commercial use, a company running it for its own business included, needs a commercial licence; it is
   source-available, not open source. Commercial enquiries: a link to the README's licence section, which holds the
   address (so no operator's or licensor's domain is written into the service's code, which CI's name check covers).
   Contributions: the CLA, and why it exists.
7. **The code.** The repository link, the version and commit this instance runs (`/version`), the releases page.
8. **Who runs this desk:** *"This desk is run by {instance name}. For help with a ticket here, ask them."*, with the
   contact link the instance owner set in instance settings (until AS3 brings instance settings, the
   `Support__Instance__Name` and `Support__Instance__ContactUrl` variables). Shown when both are set; true on a hosted and a
   self-hosted instance alike, so the image needs no notion of which it is. Who it is for: the members of that
   community, so a question about their ticket goes to the people who can answer it.

## How it is served

- **Server-rendered by the service**, no console and no session: plain HTML and one stylesheet, the text in the image,
  the version and commit from the build. No API call, no cookie, no analytics, no third-party font or script, so the
  page works with the database down and needs no consent banner.
- **Light and dark** from the visitor's setting, with a switch; phone-first layout, one column.
- **No inline script or style:** one same-origin stylesheet and one small same-origin script (the theme switch and the
  section menu), so a strict `script-src 'self'` / `style-src 'self'` policy at an operator's edge holds. The page
  works with scripts off (the theme follows the visitor's setting, the side nav is plain links).
- **Indexable**, unlike the demo: it is the product's public face. The service sends no `noindex` for it; an operator's
  edge may still add one for its host. `og:` tags for a link preview (title, the one-line description, a card image in
  the image).
- **Turning it off:** `Support__About__Enabled=false` makes `/about` not found, and the console's footer link "Runs
  Agent Support" points at the repository instead. **Default: on.** Why: it costs the operator nothing (no data, no
  session, no request), it carries the licence's required notice to the people using the instance, and it answers
  "what is this?" for members who arrive from Discord. An operator who doesn't want it turns it off.
- **Its words are the product's**, kept in the repository with the page, and checked in review for the series' voice:
  plain, honest about limits, no hype.

## User flows

| # | Who | Starts at | Steps (desktop / phone) | Rating | Dead ends and the way on |
| --- | --- | --- | --- | --- | --- |
| P1 | Someone who heard of it | a link to `/about` | read, scroll or use the side nav: 0 / 0 | Rare ✅ | — |
| P2 | The same | `/about` | See it as staff → the demo inbox: 1 / 1 | Rare ✅ | demo off: the section links the README |
| P3 | The same | `/about` | Install → Deploy on Railway → Railway's deploy screen: 2 / 2 | Rare ✅ | — |
| P4 | The same | `/about` | Install → copy the compose commands: 2 / 2 | Rare ✅ | — |
| P5 | A member of a self-hosted community | the console footer, "Runs Agent Support" | 1 / 1 | Rare ✅ | — |

## Open points (each with a default)

1. **When it ships.** With AS7, because its install section is the published template and a stranger should never be
   invited to install a half-finished product. **Default:** with AS7. The alternative is an earlier page without the
   install section, at AS3b, so the demo has a home sooner. **Built now** with the pre-release wording, on the owner's
   request for the presentation page; when it goes public is the owner's call (Relay eod-525 Q7).
2. **The cost line.** A measured monthly range on Railway for a small community. **Default:** measured on the AS7
   test deploy and stated as a range with the date it was measured; dropped if the measurement can't be made honestly.

## Not in this

- A separate website, domain or deploy for the product.
- Pricing for the hosted instance (decided when hosted opens to everyone).
- A blog, changelog or docs site; the repository's docs stay the docs.

## Acceptance Criteria

The page is **not done** until every box is verified against the running product. Two lists: what is built now and
verified, and the AS7b milestone (also in [ROADMAP.md](../ROADMAP.md)), verified on the released image with the
published template.

### Built now (AS0, pre-release text)

**User use cases (driven in headless Chrome at 1366 and 390, light and dark):**
- [x] As someone who has never heard of Agent Support, I open `/about` and find on one page: what it is, the agent
      levels, Discord and web tickets, MCP, hosted and self-hosted, the licence, how to install it with compose, how to
      run it myself, the repository and the version, and (where the demo is on) both demos. Each is a section reachable
      from the side nav (desktop) and the section menu (phone).
- [x] As that person, I press **See it as staff** and **See it as a member** and land in each demo (1 / 1).
- [x] As a member of a community whose instance names who runs it (`Support__Instance__Name` and
      `Support__Instance__ContactUrl`), I read "This desk is run by …" with their contact link; the demo's footer links
      here with "Runs Agent Support".

**Behaviour:**
- [x] The page says the product is pre-release, and offers no Deploy button for the unpublished template: it links the
      template plan.
- [x] `Support__About__Enabled=false` makes `/about` (and the `/` redirect to it) not found, and the footer link
      points at the repository.
- [x] The page needs no database: AS0 has none, and the page reads only configuration and the build's version.

**Invariants:**
- [x] The page sets no cookie, makes no request to any other host, and has no inline script or style; its
      Content-Security-Policy allows only this host (checked with the browser's network log and a test).
- [x] The licence section states noncommercial use only, that commercial use needs a licence, and that it is
      source-available, not open source; the Required Notice is on the page and equals LICENSE's first line (a test).
- [x] Every configured value is escaped, and a contact address that isn't http(s) or mailto is never printed (a test
      with `javascript:`).
- [x] The page is indexable: no `X-Robots-Tag`, and `og:` title and description for a link preview.
- [x] The service's code names no host product: the about text describes a hosted instance without naming who runs it
      (CI's name check).

**Edges:**
- [x] Demo off: Try it links the README instead of showing dead buttons.
- [x] At 390 px wide the page has no horizontal scroll and the section menu reaches every section.

### AS7b (with the published template)

The milestone as it stands in the roadmap. Same release as AS7.

**User use cases:**
- [ ] As someone who has never heard of Agent Support, I open `/about` and find, without leaving the page: what it
      is, the agent levels, Discord and web tickets, MCP, hosted and self-hosted, the licence, how to install it, how
      to run it myself, the repository, and (where the demo is on) the staff and member demos. Each topic is a section
      reachable from the side nav (desktop) and the section menu (phone).
- [ ] As that person, I press Deploy on Railway and land on Railway's deploy screen for the published template
      (2 / 2).
- [ ] As that person, I press **See it as staff** and **See it as a member** and land in each demo (1 / 1).
- [ ] As a member of a self-hosted community, I reach `/about` from the console's footer and read who runs this desk.

**Behaviour:**
- [ ] Every install step on the page is followed as written on a fresh Railway account (the template deploy, then the
      five first-run steps) and in a compose run on a clean machine, and each ends where the page says it does.
- [ ] Every link on the page answers 200 (a link check in CI on the released image).
- [ ] The page is served with the database stopped.
- [ ] `Support__About__Enabled=false` makes `/about` not found and the footer link points at the repository.

**Invariants:**
- [ ] The page sets no cookie, makes no request to any other host, and loads no third-party font or script (checked
      with the browser's network log).
- [ ] The licence section states noncommercial use only, that commercial use needs a licence, and that it is
      source-available, not open source; the Required Notice is on the page.
- [ ] The words follow the series' voice: no claim the product doesn't meet, and limits said plainly (reviewed against
      the README and the decisions).

**Edges:**
- [ ] Demo off: the Try it section links the README instead of showing dead buttons.
- [ ] At 390 px wide the page has no horizontal scroll and the section menu reaches every section.
