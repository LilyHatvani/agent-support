# The demo

Status: **proposed**, first part built ahead (2026-11-25). Milestone **AS3b**, after AS3 (the console and sign-in
exist) and before AS7 (the template's page and README link to it); AS4 and AS5 each add their part (below). Off unless
`Support__Demo__Enabled=true`. **Built ahead, at AS0:** the setting, both guests, the one write guard, "off ends it",
the sample-version sign-out, noindex, the rate limit, and read-only preview pages over a sample held in code (see
[Built ahead of AS3](#built-ahead-of-as3)). **Waits on AS1 and AS3:** the tenant of kind `demo`, the authorizers, the
real console and the outbox; their boxes below stay open.

A visitor sees what running a help desk with an agent looks like before deploying one, from both sides:

- **`/demo`** opens the console **as staff** of a sample community: an inbox with tickets in every status, requesters,
  internal notes, categories, canned texts, the Discord settings, and (from AS5) agent connections with a draft and an
  approval request waiting.
- **`/demo/member`** opens the console **as a member** of the same community: their tickets, a thread with staff and
  AI-labelled replies, and the new-ticket form.

Everything shows; nothing changes. It follows Agent Blog's demo (its `docs/specs/demo.md`), adapted to two audiences
and to a desk that talks to Discord.

## Who it is for

- **A community owner deciding whether to deploy:** they see the staff inbox, the levels and the approval flow working on
  real-looking tickets, without a Discord application, a database or a sign-in.
- **A member's view, for the same owner:** what their community will see when they open a ticket, so they can judge the
  requester side (labels, "Support Team", the form) before asking their members to use it.
- **Not** a sandbox for trying a submit, and not a way to reach any real community.

## What keeps it harmless

- **Its own tenant, of its own kind.** The sample community is a tenant of kind `demo`: no Discord server, never
  discoverable, staff from its own member rows. One per instance (a unique index). Instance-wide questions look past
  it: discovery, install counts, the setup claim ("who owns this instance?"), service administration, export and
  import. A kind, not a flag, so every place that switches on the tenant kind has to say what a demo does.
- **Two guests for everyone.** Each visit is a session of one of two fixed identities, `staff-guest` and
  `member-guest`, of sign-in provider `demo`, which no sign-in page offers and nothing else binds. They are members of
  the demo tenant only, so every other tenant is "not found" to them, and no real identity is a member of the demo
  tenant, so it is "not found" to everyone else.
- **Every change is refused, with the reason.** One guard, at the session layer every signed-in request passes: a
  session of provider `demo` gets 403 `demo` on every request that isn't `GET` or `HEAD`, on every route the service
  maps or doesn't, except signing out. The refusal reads:
  *"This is a demo: look around as much as you like, but nothing here can be sent or changed. To run a desk like this,
  deploy your own."* The console shows it where the action was tried, and keeps what the visitor typed.
- **No other caller reaches it.** The person authorizer and the service-caller authorizer answer "not found" for the
  demo tenant to every caller that isn't a demo session: a bot, an import, a hosting platform's service caller, an MCP
  connection.
- **Nothing goes out.** The seed holds no pending delivery, no delivery owner, no live channel binding a bot could
  match (a ticket shown as "from Discord" carries ids no real Discord snowflake can have), no connection credential,
  no erasure or hold job. With every write refused, nothing new can be queued. No email, Discord message or webhook can
  leave on the demo's behalf.
- **Off ends it.** With the setting off, `/demo` and `/demo/member` are not found, the sign-in page has no demo link,
  and a demo session's next request is signed out: 401 *"The demo is over."*

## The sample

Fixed ids, made by the service, never by a migration (sample rows don't belong in run-once migrations):

- **Made on open, once per seed version.** `/demo` ensures the sample in one transaction under an advisory lock: if no
  live demo tenant carries the current `DemoSeed.Version`, it writes the fixed sample as a new demo tenant, timestamps
  relative to now, and retires the previous one (no longer served, rows kept). Nothing is deleted, because events are
  append-only and the demo gets no exception to that (open point 4).
- **Never accumulates per visit.** A live demo tenant holds the fixed sample and nothing else. The only rows a visit
  adds are its session, which expires like any session and is swept with them. Retired samples grow by one per seed
  change in a release, a few kilobytes each.
- **It ages.** Seeded once, the inbox reads "3 weeks ago" on an instance that hasn't been updated in three weeks, as
  Agent Blog's sample does. Accepted: the times are the sample's, and the threads read the same.
- **What it holds** (names are the sample's own, a woodworking community, "The Workbench"):
  - six tickets, one per status (`open`, `in_progress`, `waiting`, `resolved`, `closed`, one with a reopen request),
    two priorities above normal, one assigned to the staff guest and one to a second staffer;
  - three categories (Account help, Bug report, Server rules), one inactive;
  - requesters: the member guest (three of the tickets) and two others;
  - threads with a requester's messages, a staff reply, a reply posted as "Support Team", an internal note, and two
    attachments (a screenshot and a log) served from files inside the image, so the demo works with no bucket;
  - the Discord settings page filled in (a panel channel, a support role) with ids no real server has;
  - **from AS5:** two agent connections (Propose and Reply), an AI draft waiting for Send, an approval request waiting,
    a delivered AI-labelled reply, and a retracted one.

## Reads that do more than read

Named so the guard isn't the only thing standing between a `GET` and a change:

| `GET` | What it does for a demo session |
| --- | --- |
| an attachment download | signs nothing: the demo's two files are served from the image |
| the staff event stream | opens and stays quiet (nothing in the demo changes), closes at the session's end |
| the person gate | finds the seeded identity; creates none, updates no "last seen" |
| unread state | derived, as for everyone; no read mark is written |

A structural test (below) checks that a full crawl of the console's reads leaves the demo tenant's rows unchanged.

## In the console

- A **Demo** banner on every screen, with **See the member's side** (or **See the staff side**), one click, which starts
  the other guest's session in place of this one, and **Leave the demo**, which signs out.
- Every control renders as it does for real staff or a real member; none is hidden or disabled ahead of time. A press
  is refused by the server and the reason shows beside the control. (A disabled-in-advance demo would show a different
  product than the one being evaluated.)
- The sign-in page shows *"Just looking? Try the demo: as staff, or as a member."* when the demo is on.
- The consent page for an MCP connection, opened in a demo session, refuses with the reason and *"Connecting an AI is
  one of those changes."* (AS5.)

## The member side: refused, not sandboxed

Submitting a new ticket is refused with the reason; the form keeps the subject, category and text.

A sandboxed submit (the ticket appears, the sample resets later) was considered and not taken:

- Both guests are shared. A submitted ticket would be shown to the next visitor, which makes the demo a public posting
  surface with no author and no moderation.
- A per-visitor sandbox avoids that but brings per-visitor rows, a cleanup job and storage that grows with traffic, the
  opposite of "never accumulates".
- A submit that only looks like it worked in the browser would be the client deciding a write landed, which it never
  does here.

What the visitor would learn from the submit (the categories, the fields, the AI notice, the attachment limit) shows on
the form itself; the reply side shows in the member's existing threads.

## Limits

- `/demo` and `/demo/member` carry the sign-in rate limits. **For:** the instance (session rows, abuse of an
  unauthenticated route). Normal use is far below them; past them the visitor gets the usual "try again in a minute",
  which costs a real visitor nothing.
- Demo sessions last two hours. **For:** the instance's session table. **The way on:** open `/demo` again; there is no
  state to lose.

## Glitches

| What happens | What the visitor sees |
| --- | --- |
| The database is down when `/demo` opens | the service's "can't reach the server" page; nothing half-seeded (one transaction) |
| Two visitors open `/demo` while the sample reseeds | one seeds under the lock, the other waits for it and lands on the same sample |
| A press times out or answers 5xx | the console's ordinary "couldn't reach the server, retrying"; the demo refusal shows only for a 403 `demo` |
| The operator turns the demo off mid-visit | the next request: "The demo is over." |
| A deploy restarts the service mid-visit | the session survives (it's a stored row); if the release changed the seed version, the next open lands on the new sample and an open session on the retired one is signed out with "The demo was updated. Open it again." |

## Hosting

- **Off by default** on every instance. A self-hoster turns it on to show their community the desk; a hosting operator
  turns it on for the product's public demo.
- **Never indexed.** `/demo`, `/demo/member` and every response to a demo session carry `X-Robots-Tag: noindex,
  nofollow`; `robots.txt` disallows `/demo`. The demo tenant has no public page.
- **The session cookie is `__Host-` prefixed** (Secure, `Path=/`, no `Domain`), so no other host under a shared parent
  domain can set or read it, and an operator's edge can forward exactly that one cookie to the service and strip every
  other.
- **The paths are fixed**, so an operator that serves its own client on the same host can route the product's pages
  beside it: `/about` ([about.md](about.md)), `/demo`, `/demo/member`, the console under one prefix (open point 2),
  sign-out, and the API. A demo needs no sign-in route: on a shared host, **Leave the demo** signs out and lands on
  `/about`, not on a sign-in page.
- **A shared host without sign-in:** a signed-out visit to the console on a host other than `Support__PublicUrl`'s
  redirects to the sign-in page on `Support__PublicUrl`, so an operator that routes only the demo onto its own host
  never shows a sign-in page there.
- **Links to the demo are built from `Support__PublicUrl`**, so a page served on another host (an operator's own
  client, the about page on a shared host) points at the host that serves the demo.

## Built ahead of AS3

The owner asked for the demo before the console exists (2026-11-25: demo users for the staff side and the requester
side, "Agent blog already has it"). AS0 has no database, sign-in, tenants or console, and AS1 reserves the first
migrations for the engine import ([0003](../decisions/0003-home-and-engine-import.md)), so nothing here adds a schema.
What is built now is the part that survives AS3 unchanged, plus preview pages that AS3's console replaces:

| Piece | At AS0 | At AS3b |
| --- | --- | --- |
| The setting | `Support__Demo__Enabled`, read on every request; off by default | the same |
| The guests | `staff-guest` and `member-guest` of provider `demo`, in a signed cookie `__Host-support-demo` (Secure, HttpOnly, `Path=/`, no `Domain`, SameSite Lax); the session lasts two hours, not sliding, and the cookie a day, so an ended session still reaches the server and is told why; the cookie is the session, so a visit stores nothing | the same guests as identity rows of the `demo` tenant, behind AS3's sessions |
| The guard | one middleware after authentication and before every endpoint: a demo session's request that isn't `GET` or `HEAD` answers 403 `demo` with the reason, on every route mapped or not, except `POST /demo/leave`; problem JSON for a script, a page with the reason for a form posted with scripts off | the same guard at AS3's session layer |
| Off ends it | `/demo` and `/demo/member` not found; a demo session's next request on `/demo…` answers 401 "The demo is over." and the cookie is deleted; anywhere else the dead cookie is ignored and left alone (the about page sets no cookie, and nothing outside the demo is ever refused for a demo reason), so the next demo page still says why | the same |
| Sample version | `DemoSample.Version`; a session opened on another version is signed out with "The demo was updated. Open it again." | the seed version of the demo tenant |
| A deploy | the cookie is sealed with the service's Data Protection keys, which a replaced container doesn't keep; a cookie that no longer opens (new keys, or expired) answers 401 "The demo session ended. Open it again." on a demo page, and opening the demo replaces it in one step | sessions are rows and keys live in the database, so a visit survives a deploy (the glitch table below) |
| Who sees the guest | the demo scheme is never the default: the guard authenticates the demo cookie by name and keeps the guest apart from the request's user, so no endpoint but the demo's pages ever sees one | the same |
| The sample | `DemoSample` in code: The Workbench, six tickets (one per status, one with a reopen request), three categories (one inactive), canned texts, the Discord settings with ids that aren't snowflakes, two files embedded in the image. Immutable, and its times are relative to now, so it doesn't age | written once per seed version as a tenant of kind `demo` (open point 4) |
| The pages | server-rendered preview pages: staff `/demo/inbox`, `/demo/inbox/{n}`, `/demo/settings`; member `/demo/member/tickets`, `/demo/member/tickets/{n}`, `/demo/member/new`; files at `/demo/files/{n}/{file}`. Each answers only its own guest; to anyone else every one is "not found" | the console itself, as each guest |
| Indexing | `X-Robots-Tag: noindex, nofollow` and `Cache-Control: no-store` on every `/demo…` response and every demo-session response; `robots.txt` disallows `/demo` | the same |
| Rate limit | `/demo` and `/demo/member`: `Support__Demo__OpensPerMinute` per client (default 20). The client is the last value of the header the operator names in `Support__Proxy__ClientIpHeader` (one the proxy overwrites; behind Railway's edge, `X-Real-IP`), else the socket's address, or X-Forwarded-For's when `Support__Proxy__ForwardedForHops` is set; an IPv6 client counts by its /64 | AS3's sign-in limits, on the same client key |

The banner on every demo page says what the visitor is looking at: *"Demo · You're staff (Sam) of a sample
community. Nothing here can be sent or changed. These pages preview the console, which is still being built."*, with
**See the member's side** (or **See the staff side**) and **Leave the demo**. Every control is there and enabled; a
press goes to the server, the refusal shows beside the control with *"Here's how."* linking `/about#install`, and the
text stays. A 401 with a reason shows that reason; any other failure shows "Couldn't reach the server. Try again in a
moment." AI replies, agent connections and approvals join the sample with AS5.

**The member side never sees what isn't theirs:** only the member guest's three tickets; no internal note, no note's
file, no assignee, and the name of a staffer who posted as "Support Team" stays hidden. A test reads each of these.

**Leaving:** `POST /demo/leave` deletes the cookie and lands on `/about` (or a "You left the demo" page when `/about`
is off). A copied cookie stays valid until it expires, as any signed cookie does; it opens only the sample.

## User flows

| # | Who | Starts at | Steps (desktop / phone) | Rating | Must keep | Dead ends and the way on |
| --- | --- | --- | --- | --- | --- | --- |
| D1 | A visitor | the README, the about page or the sign-in page: **Try the demo** | Try the demo → the staff inbox: 1 / 1 | Rare ✅ | — | Demo off: not found; the about page and sign-in page show no link |
| D2 | The same visitor | the inbox | open a ticket, read the thread and its note: 1 / 1 | Daily ✅ | their place in the inbox (Back) | — |
| D3 | The same visitor | a ticket | write a reply, Send → refused beside Send, text kept: 2 / 2 | Daily ✅ | the reply text | refusal names "deploy your own" with the link |
| D4 | The same visitor | the banner | See the member's side → My tickets: 1 / 1 | Rare ✅ | — | — |
| D5 | The visitor as a member | My tickets | open a ticket and read staff and AI replies: 1 / 1 | Regular ✅ | — | — |
| D6 | The visitor as a member | My tickets | New ticket, pick category, write, Submit → refused, form kept: 4 / 4 | Regular ✅ | subject, category, text | refusal names "deploy your own" |
| D7 | A visitor | the banner | Leave the demo → signed out, on `/about` (or the sign-in page when `/about` is off): 1 / 1 | Rare ✅ | — | — |

## Open points (each with a default)

1. **Milestone:** right after AS3 (staff and member console only), with AS4 and AS5 adding their parts, or after AS5
   so the first demo shows the agent levels. **Default:** after AS3; the levels join at AS5. A demo without the levels
   still answers "what does the desk look like", and AS7's page needs it either way.
2. **The console under one prefix** (`/desk`), so an operator can put the product's pages on a host it shares with its
   own client. **Default:** yes. It costs nothing on a host the product owns alone (`/` redirects to `/desk` or
   `/about`).
3. **The member side: refuse or sandbox.** **Default:** refuse (above).
4. **A reset exception for the demo kind.** Deleting a sample's rows (events included) for demo tenants only would keep
   the times fresh and leave no retired samples. It is an exception to "events are append-only", which is the owner's
   charter line, so it is hers to grant. **Default:** no exception; the sample is made once per seed version and ages.

## Not in this

- A writable sandbox, a per-visitor copy, or a reset button.
- A demo of the Discord side: the bot never joins a server for the demo. The Discord settings and "from Discord"
  tickets show what the bot does; the about page explains the rest.
- A demo of instance setup or the template.

## Acceptance Criteria

The demo is **not done** until every box is verified against the running product. Two lists: what is built ahead and
verified now, and the AS3b milestone (also in [ROADMAP.md](../ROADMAP.md)), which is verified on the real console.

### Built ahead (AS0, preview pages)

**User use cases (driven in headless Chrome at 1366 and 390):**
- [x] As a visitor with the demo on, I press **See it as staff** on `/about` and land in the staff inbox of The
      Workbench, a ticket in every status (1 / 1).
- [x] As that visitor, I open a ticket and read its thread, internal note and two attachments, and the requester's
      other tickets (1 / 1).
- [x] As that visitor, I write a reply and press Send; the refusal shows beside Send with the reason and a link to
      deploy my own, and my text is still there (2 / 2).
- [x] As that visitor, I press **See the member's side** in the banner (1 / 1) and see my three tickets and a thread
      with a staff reply and a "Support Team" reply.
- [x] As that visitor on the member's side, I open New ticket, pick a category, write, press Submit, and the refusal
      shows with my subject, category and text kept (4 / 4).
- [x] As that visitor, I press **Leave the demo** and land on `/about`, signed out (1 / 1).

**Behaviour:**
- [x] Every request of a demo session that isn't `GET` or `HEAD` answers 403 `demo` with the reason, except
      `POST /demo/leave`, on mapped and unmapped routes. A test enumerates every mapped endpoint and calls each write
      with each guest; a new write route fails it until it's covered.
- [x] Reading every demo page as each guest leaves the sample unchanged (a fingerprint of the sample before and after).
- [x] With the setting off, `/demo` and `/demo/member` are not found, `/about` doesn't link them, and a demo session's
      next request on the demo answers 401 "The demo is over."
- [x] A session opened on another sample version answers 401 "The demo was updated. Open it again."
- [x] A cookie the service can no longer open (a deploy replaced its keys, or it expired) answers 401 "The demo session
      ended. Open it again." on a demo page, never a bare not found; outside the demo it is ignored, so nothing else is
      refused for a demo reason.
- [x] Opening the demo (`/demo`, `/demo/member`) with a dead cookie replaces it in one step; with the demo off it says
      "The demo is over."
- [x] With the demo off, the about page sets no cookie for a visitor holding an old demo cookie, and their next demo
      page still answers 401 "The demo is over."
- [x] Opening the demo is limited per client; past the limit it answers 429 with a page saying to try again in a
      minute, and another client is unaffected, also
      behind a proxy whose hop changes (keyed on `Support__Proxy__ClientIpHeader`) and for an IPv6 network (by /64).

**Invariants:**
- [x] To anyone but its own guest, every demo page and file is "not found": a visitor without a session, the other
      guest, and the member guest for every ticket that isn't theirs.
- [x] The member guest never receives an internal note, a note's file, an assignee, or the name behind a "Support
      Team" reply.
- [x] The demo scheme is never the default: no endpoint but the demo's pages ever sees a demo guest as the request's
      user (a test reads the default schemes).
- [x] The demo cookie is `__Host-` prefixed, Secure, HttpOnly, `Path=/`, SameSite Lax, with no `Domain`.
- [x] `/demo`, `/demo/member` and every demo-session response carry `X-Robots-Tag: noindex, nofollow`; `robots.txt`
      disallows `/demo`.
- [x] The demo needs no database, bucket or Discord application: its files are served from the image.

**Edges:**
- [x] A 5xx or a lost connection during a visit shows "Couldn't reach the server. Try again in a moment.", never the
      demo refusal, and the text stays (a Send answered 503 in the live pass). Only a 403 with code `demo` reads as the
      refusal.

### AS3b (on the console)

The milestone as it stands in the roadmap. Off unless
`Support__Demo__Enabled=true`.

**User use cases:**
- [ ] As a visitor, I open `/demo` from **Try the demo** on the sign-in page, the about page or the README and land in
      the staff inbox of a sample community, tickets in every status (1 / 1).
- [ ] As that visitor, I open a ticket, read its thread, internal note and attachments, and see the requester's other
      tickets (1 / 1).
- [ ] As that visitor, I write a reply and press Send; the refusal shows beside Send with the reason and a link to
      deploy my own, and my text is still there (2 / 2).
- [ ] As that visitor, I switch to the member's side from the banner (1 / 1), see my tickets and read a thread with
      staff and "Support Team" replies.
- [ ] As that visitor on the member's side, I open New ticket, pick a category, write, press Submit, and the refusal
      shows with my subject, category and text kept (4 / 4).

**Behaviour:**
- [ ] Every request of a demo session that isn't `GET` or `HEAD` answers 403 `demo` with the reason, except signing out.
      A test enumerates every mapped endpoint and calls each write with a staff-guest and a member-guest session; a new
      write route fails it until it's covered.
- [ ] A crawl of every console read as each guest leaves every row of the demo tenant unchanged (a fingerprint of its
      rows before and after).
- [ ] The sample is made on first open and again only when its seed version changes, in one transaction; two opens at
      once yield one sample; the previous sample is retired (no longer served) and no row or event is deleted.
- [ ] With the setting off, `/demo` and `/demo/member` are not found, no page links them, and a demo session's next
      request answers 401 "The demo is over".

**Invariants:**
- [ ] A demo session gets "not found" for every other tenant's key and every other tenant's ticket number.
- [ ] Every caller that isn't a demo session (a real person, a bot, an import, a service caller) gets "not found" for
      the demo tenant.
- [ ] Opened before setup, the instance still has no owner; setup's claim, discovery, install counts, service
      administration and export never list or count the demo tenant.
- [ ] Nothing leaves the instance on the demo's behalf: after a scripted visit that presses every control, the outbox
      holds no row for the demo tenant and an egress capture shows no request to Discord, a mail service or a webhook.
- [ ] `/demo`, `/demo/member` and every demo-session response carry `X-Robots-Tag: noindex, nofollow`; `robots.txt`
      disallows `/demo`.
- [ ] The demo tenant holds only the fixed sample; repeated visits add only session rows, which expire.

**Edges:**
- [ ] A 5xx or a timeout during a visit shows the ordinary retry notice, never the demo refusal.
- [ ] The demo works on an instance with no bucket and no Discord application configured.

**Added by later milestones** (each one's own boxes):
- AS4: the Discord settings page and `/setup`'s web half refuse in the demo; no bot command or capture reaches the
  demo tenant.
- AS5: the sample gains its agent connections, a draft, an approval request and a retracted reply; Approve, Send,
  Stop, Retract and every level change are refused; the MCP consent page refuses a demo session; no MCP tool reaches
  the demo tenant.

## Reuse

The demo's shape (a hidden sample, guest identities of a `demo` provider, one session-layer write guard with
sign-out excepted, the refusal text's form, "off ends it") comes from Agent Blog's `docs/specs/demo.md` and
`server/AgentBlog.Server/Demo/Demo.cs` at `a5e2e95`, adapted to two guests and a sample version; its row is in
[REUSE.md](../REUSE.md).
