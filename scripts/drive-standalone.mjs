#!/usr/bin/env node
// Drives a fresh standalone instance through its first run, as its people would, over HTTP: the owner claims it with
// the setup token, makes a community and a category; a member signs in, opens a ticket with a file; staff see it in the
// inbox, read the file and reply; the member sees the reply. Then a request: the member files a bug with a file, staff
// triage it and ask the reporter, who answers in the ticket; a second member's duplicate is merged into it (both follow
// it, each reading their own words) and it ships. Then the MCP door: the owner connects claude.ai (its OAuth flow, played
// here), the agent at Propose sends a reply, which waits for a person's approval, then the send hold, then reaches the
// member labelled AI; a person retracts it, and revokes the connection. Exits non-zero on the first step that doesn't hold.
//
// It plays the browser (a cookie jar, the CSRF header the console sends) and, in the same process, two test doubles the
// instance is pointed at by configuration only: Discord's OAuth endpoints (token and user) and an S3-compatible bucket
// (POST-policy upload, copy, get, head, delete, list). No real Discord application and no real bucket are involved; the
// instance's code paths are the ones it runs in production.
//
//   node scripts/drive-standalone.mjs --base http://localhost:8080 --token <Support__SetupToken> [--port 4599]
//
// The instance must be started with (DOUBLE = an address the instance reaches this script on, e.g.
// http://host.docker.internal:4599 from a container, http://127.0.0.1:4599 from a process on the same machine):
//   Support__PublicUrl=<base>   Support__SetupToken=<token>
//   Support__Auth__Discord__ClientId=drive   Support__Auth__Discord__ClientSecret=drive
//   Support__Auth__Discord__TokenEndpoint=<DOUBLE>/api/oauth2/token   Support__Auth__Discord__UserEndpoint=<DOUBLE>/api/users/@me
//   SUPPORT_ATTACHMENTS_ENDPOINT=<DOUBLE>   SUPPORT_ATTACHMENTS_BUCKET=drive   SUPPORT_ATTACHMENTS_ACCESS_KEY_ID=drive
//   SUPPORT_ATTACHMENTS_SECRET_ACCESS_KEY=drive
// Any other value is the instance's own. Nothing here names a host product.

import http from "node:http";
import { randomUUID, createHash } from "node:crypto";

const args = Object.fromEntries(process.argv.slice(2).reduce((pairs, a, i, all) => (a.startsWith("--") ? [...pairs, [a.slice(2), all[i + 1]]] : pairs), []));
const BASE = (args.base ?? process.env.DRIVE_BASE ?? "http://localhost:8080").replace(/\/$/, "");
const TOKEN = args.token ?? process.env.DRIVE_SETUP_TOKEN ?? ("serve" in args ? "-" : undefined);
const PORT = Number(args.port ?? process.env.DRIVE_PORT ?? 4599);
if (!TOKEN) { console.error("Give the instance's setup token: --token <value>."); process.exit(2); }

// ---------- the doubles ----------

const objects = new Map(); // "bucket/key" -> { bytes, type }

function readBody(req) {
  return new Promise((resolve, reject) => {
    const chunks = [];
    req.on("data", (c) => chunks.push(c));
    req.on("end", () => resolve(Buffer.concat(chunks)));
    req.on("error", reject);
  });
}

/** The parts of a multipart/form-data body: { name: { value, filename, type } }. */
function multipart(body, contentType) {
  const boundary = /boundary=(?:"([^"]+)"|([^;]+))/.exec(contentType);
  if (!boundary) return {};
  const marker = Buffer.from("--" + (boundary[1] ?? boundary[2]));
  const parts = {};
  let at = body.indexOf(marker);
  while (at >= 0) {
    const next = body.indexOf(marker, at + marker.length);
    if (next < 0) break;
    const part = body.subarray(at + marker.length + 2, next - 2);
    const split = part.indexOf("\r\n\r\n");
    const head = part.subarray(0, split).toString();
    const name = /name="([^"]*)"/.exec(head)?.[1];
    if (name) parts[name] = { value: part.subarray(split + 4), filename: /filename="([^"]*)"/.exec(head)?.[1], type: /Content-Type:\s*(.+)/i.exec(head)?.[1]?.trim() };
    at = next;
  }
  return parts;
}

const doubles = http.createServer(async (req, res) => {
  try {
    const url = new URL(req.url, "http://double");
    const body = await readBody(req);
    const json = (status, value) => { res.writeHead(status, { "content-type": "application/json" }); res.end(JSON.stringify(value)); };

    // Discord's authorize page, for a real browser (--serve): it signs in as the user named by ?as= (default a new one)
    // and sends the browser back to the instance's callback with the state, as Discord does after "Authorize".
    if (url.pathname === "/oauth2/authorize") {
      const who = url.searchParams.get("as") ?? `${snowflake()}.Browser`;
      const back = new URL(url.searchParams.get("redirect_uri"));
      back.searchParams.set("code", `u.${who}`);
      back.searchParams.set("state", url.searchParams.get("state") ?? "");
      res.writeHead(302, { location: back.toString() });
      return res.end();
    }
    // Discord: a code is "u.<id>.<name>" as this script issues it; the access token is the code, the user read from it.
    if (url.pathname === "/api/oauth2/token" && req.method === "POST") {
      const code = new URLSearchParams(body.toString()).get("code") ?? "";
      return code.startsWith("u.") ? json(200, { access_token: code, token_type: "Bearer", expires_in: 600, scope: "identify" }) : json(400, { error: "invalid_grant" });
    }
    if (url.pathname === "/api/users/@me") {
      const [, id, name] = (req.headers.authorization ?? "").replace(/^Bearer /, "").split(".");
      return id ? json(200, { id, username: name, global_name: name }) : json(401, {});
    }

    // The bucket, path-style: /<bucket>[/<key>].
    const [, bucket, ...rest] = url.pathname.split("/");
    const key = decodeURIComponent(rest.join("/"));
    if (req.method === "POST" && !key) {
      const form = multipart(body, req.headers["content-type"] ?? "");
      if (!form.key || !form.file) { res.writeHead(400); return res.end(); }
      objects.set(`${bucket}/${form.key.value.toString()}`, { bytes: form.file.value, type: form["Content-Type"]?.value.toString() ?? form.file.type });
      res.writeHead(204, { "access-control-allow-origin": "*" });
      return res.end();
    }
    if (req.method === "PUT" && req.headers["x-amz-copy-source"]) {
      const source = decodeURIComponent(req.headers["x-amz-copy-source"].replace(/^\//, ""));
      const found = objects.get(source);
      if (!found) { res.writeHead(404, { "content-type": "application/xml" }); return res.end("<Error><Code>NoSuchKey</Code></Error>"); }
      objects.set(`${bucket}/${key}`, { ...found });
      res.writeHead(200, { "content-type": "application/xml" });
      return res.end(`<CopyObjectResult><LastModified>${new Date().toISOString()}</LastModified><ETag>"${createHash("md5").update(found.bytes).digest("hex")}"</ETag></CopyObjectResult>`);
    }
    if (req.method === "PUT") {
      objects.set(`${bucket}/${key}`, { bytes: body, type: req.headers["content-type"] });
      res.writeHead(200, { etag: `"${createHash("md5").update(body).digest("hex")}"` });
      return res.end();
    }
    if ((req.method === "GET" || req.method === "HEAD") && key) {
      const found = objects.get(`${bucket}/${key}`);
      if (!found) { res.writeHead(404, { "content-type": "application/xml" }); return res.end("<Error><Code>NoSuchKey</Code></Error>"); }
      res.writeHead(200, { "content-type": found.type ?? "application/octet-stream", "content-length": found.bytes.length,
        etag: `"${createHash("md5").update(found.bytes).digest("hex")}"`, "last-modified": new Date().toUTCString() });
      return res.end(req.method === "HEAD" ? undefined : found.bytes);
    }
    if (req.method === "DELETE") { objects.delete(`${bucket}/${key}`); res.writeHead(204); return res.end(); }
    if (req.method === "GET") {
      res.writeHead(200, { "content-type": "application/xml" });
      return res.end(`<ListBucketResult><Name>${bucket}</Name><KeyCount>0</KeyCount><IsTruncated>false</IsTruncated></ListBucketResult>`);
    }
    res.writeHead(404);
    res.end();
  } catch (error) {
    res.writeHead(500);
    res.end(String(error));
  }
});

// ---------- the browser ----------

class Browser {
  constructor(name) { this.name = name; this.jar = new Map(); }

  async request(method, path, { json, form, headers = {}, raw } = {}) {
    const url = path.startsWith("http") ? path : BASE + path;
    const init = { method, redirect: "manual", headers: { ...headers } };
    const cookies = [...this.jar].map(([k, v]) => `${k}=${v}`).join("; ");
    if (cookies && url.startsWith(BASE)) init.headers.cookie = cookies;
    if (method !== "GET" && method !== "HEAD" && url.startsWith(BASE)) init.headers["X-Support-Request"] = "1";
    if (json !== undefined) { init.headers["content-type"] = "application/json"; init.body = JSON.stringify(json); }
    if (form) init.body = form;
    if (raw) init.body = raw;
    const response = await fetch(url, init);
    for (const line of response.headers.getSetCookie?.() ?? []) {
      const [pair, ...attrs] = line.split(";");
      const eq = pair.indexOf("=");
      const name = pair.slice(0, eq).trim();
      const value = pair.slice(eq + 1).trim();
      const expired = attrs.some((a) => /max-age=0/i.test(a) || /expires=Thu, 01 Jan 1970/i.test(a)) || value === "";
      if (expired) this.jar.delete(name); else this.jar.set(name, value);
    }
    const text = await response.text();
    let body = null;
    try { body = text ? JSON.parse(text) : null; } catch { body = text; }
    return { status: response.status, location: response.headers.get("location"), body, text };
  }

  get(path) { return this.request("GET", path); }
  post(path, json) { return this.request("POST", path, { json }); }

  /** Plays Discord's redirect back to the instance with the state it was sent with. */
  async callback(providerUrl, id, name) {
    const state = new URL(providerUrl).searchParams.get("state");
    return this.get(`/api/auth/discord/callback?code=${encodeURIComponent(`u.${id}.${name}`)}&state=${encodeURIComponent(state)}`);
  }
}

// ---------- the drive ----------

const results = [];
function check(step, ok, detail) {
  results.push({ step, ok: Boolean(ok), detail });
  console.log(`${ok ? "ok  " : "FAIL"} ${step}${detail ? `: ${typeof detail === "string" ? detail : JSON.stringify(detail)}` : ""}`);
  if (!ok) throw new Error(step);
}

const snowflake = () => String(800_000_000_000_000_000n + BigInt(Math.floor(Math.random() * 1e12)));

async function drive() {
  const owner = new Browser("owner");
  const member = new Browser("member");
  const ownerId = snowflake(), memberId = snowflake();

  let r = await owner.get("/healthz");
  check("the instance answers /healthz", r.status === 200, r.body);
  for (let i = 0; i < 30; i++) { r = await owner.get("/api/health/ready"); if (r.status === 200) break; await new Promise((s) => setTimeout(s, 1000)); }
  check("the instance is ready (its schema migrated at boot)", r.status === 200, r.body);

  r = await owner.get("/api/auth/setup");
  check("setup is open on a fresh instance, with Discord offered", r.body?.open === true && r.body.providers.includes("discord"), r.body);
  r = await owner.get("/setup");
  check("the setup page asks for the token", r.status === 200 && r.text.includes("Setup token"));

  r = await owner.post("/api/auth/setup", { token: TOKEN, provider: "discord" });
  check("the setup token begins the claiming sign-in", r.status === 200 && r.body?.url, r.status);
  r = await owner.callback(r.body.url, ownerId, "Owner");
  check("the owner's Discord sign-in claims the instance", r.status === 302 && r.location === "/console?claimed=1", r.location);
  r = await owner.get("/api/auth/me");
  check("the owner is the instance's owner", r.body?.instanceOwner === true, r.body?.displayName);
  r = await owner.get("/api/auth/setup");
  check("setup is closed once claimed", r.body?.open === false);

  const key = `drive-${Date.now().toString(36)}`.slice(0, 32);
  r = await owner.post("/api/instance/communities", { key, guildId: snowflake(), name: "Drive Community" });
  check("the owner makes a community", r.status === 201 && r.body?.key === key, r.body);
  r = await owner.post(`/api/helpdesk/tenants/${key}/staff/categories`, { name: "General help" });
  check("the owner makes a category", r.status === 201 && r.body?.id, r.body);
  const category = r.body.id;

  r = await member.get(`/api/auth/discord/start?returnTo=${encodeURIComponent(`/c/${key}/tickets/new`)}`);
  check("a member's sign-in goes to Discord", r.status === 302 && r.location, r.status);
  r = await member.callback(r.location, memberId, "Member");
  check("the member signs in and lands on the new-ticket page", r.status === 302 && r.location === `/c/${key}/tickets/new`, r.location);
  r = await member.get(`/c/${key}/tickets/new`);
  check("the new-ticket page offers the category and a file field", r.status === 200 && r.text.includes("General help") && r.text.includes("data-upload"));

  const file = Buffer.from(`a log from the drive ${randomUUID()}\n`);
  r = await member.post(`/api/helpdesk/tenants/${key}/me/uploads`, { fileName: "drive.log", contentType: "text/plain", sizeBytes: file.length });
  check("the member's file gets an upload", r.status === 200 && r.body?.post?.url, r.body);
  const upload = r.body;
  const form = new FormData();
  for (const [k, v] of Object.entries(upload.post.fields)) form.append(k, v);
  form.append("file", new Blob([file], { type: "text/plain" }), "drive.log");
  const bucketUrl = `http://127.0.0.1:${PORT}${new URL(upload.post.url).pathname}`;
  r = await member.request("POST", bucketUrl, { form });
  check("the file goes straight to the bucket", r.status === 204, r.status);

  r = await member.post(`/api/helpdesk/tenants/${key}/me/tickets`,
    { categoryId: category, subject: "The drive's ticket", content: "Opened by the drive.", clientRequestId: randomUUID(), uploadIds: [upload.uploadId] });
  check("the member opens a ticket with the file", r.status === 201 && r.body?.number, r.body);
  const number = r.body.number;

  r = await owner.get(`/c/${key}/inbox`);
  check("the ticket is in the staff inbox", r.status === 200 && r.text.includes("The drive&#x27;s ticket"));
  r = await owner.get(`/api/helpdesk/tenants/${key}/staff/tickets/${number}/messages`);
  const attachment = r.body?.messages?.flatMap((m) => m.attachments)[0];
  check("staff see the member's file on the ticket", attachment?.fileName === "drive.log", attachment);
  r = await owner.get(`/c/${key}/inbox/${number}/files/${attachment.id}`);
  check("staff's file link goes to the bucket's signed address", r.status === 302 && r.location, r.status);
  const signed = new URL(r.location);
  const stored = objects.get(decodeURIComponent(signed.pathname.slice(1)));
  check("the file round-trips byte for byte", stored && Buffer.compare(stored.bytes, file) === 0, signed.pathname);

  r = await owner.post(`/api/helpdesk/tenants/${key}/staff/tickets/${number}/messages`, { content: "Thanks, the drive's reply.", visibility: "public", clientMessageId: randomUUID() });
  check("staff reply", r.status === 201 || r.status === 200, r.status);
  r = await owner.post(`/api/helpdesk/tenants/${key}/staff/tickets/${number}/messages`, { content: "A note the member never sees.", visibility: "internal", clientMessageId: randomUUID() });
  check("staff add an internal note", r.status === 201 || r.status === 200, r.status);

  r = await member.get(`/c/${key}/tickets/${number}`);
  check("the member sees the reply on their ticket's page, and not the note",
    r.status === 200 && r.text.includes("Thanks, the drive&#x27;s reply.") && !r.text.includes("A note the member never sees."));
  r = await member.get(`/c/${key}/inbox`);
  check("the member is told the inbox is the staff's side", r.status === 403);
  r = await member.post(`/api/instance/communities`, { key: "not-mine", guildId: snowflake(), name: "Not mine" });
  check("the member can't make a community", r.status === 403, r.body?.code);

  // ---------- requests (docs/ROADMAP.md AS4b): a bug from filing to shipped ----------
  const api = `/api/helpdesk/tenants/${key}`;
  r = await member.get(`/c/${key}/requests/new?kind=bug`);
  check("the new-request page offers the bug form", r.status === 200 && r.text.includes('name="steps"') && r.text.includes("data-upload"));

  const log = Buffer.from(`the bug's log ${randomUUID()}\n`);
  r = await member.post(`${api}/me/uploads`, { fileName: "bug.log", contentType: "text/plain", sizeBytes: log.length });
  const bugUpload = r.body;
  const bugForm = new FormData();
  for (const [k, v] of Object.entries(bugUpload.post.fields)) bugForm.append(k, v);
  bugForm.append("file", new Blob([log], { type: "text/plain" }), "bug.log");
  r = await member.request("POST", `http://127.0.0.1:${PORT}${new URL(bugUpload.post.url).pathname}`, { form: bugForm });
  check("the bug's file goes straight to the bucket", r.status === 204, r.status);
  r = await member.post(`${api}/me/requests`, {
    kind: "bug", title: "Saving does nothing", summary: "I press Save and nothing happens.", steps: "1. Write 2. Press Save",
    expectedResult: "It saves", actualResult: "Nothing", environment: "Firefox", frequency: "Every time",
    uploadIds: [bugUpload.uploadId], clientRequestId: randomUUID(),
  });
  check("the member files a bug report with its file", r.status === 201 && r.body?.number && r.body.statusLabel === "Received", r.body);
  const bug = r.body.number;

  r = await owner.get(`/c/${key}/triage`);
  check("the bug is in staff's Requests queue", r.status === 200 && r.text.includes(`/c/${key}/triage/${bug}`));
  r = await owner.request("PATCH", `${api}/staff/requests/${bug}`, { json: { priority: "high", assignee: "me", area: "Editor" } });
  check("staff triage it: priority, assignee, area", r.status === 200 && r.body?.priority === "high" && r.body.assignee?.displayName === "Owner", r.body);
  r = await owner.post(`${api}/staff/requests/${bug}/status`, { status: "accepted", note: "We can reproduce it.", staffNote: "Seen on staging too." });
  check("staff accept it with a note to the reporters", r.status === 200 && r.body?.status === "accepted", r.body?.status);

  r = await owner.post(`${api}/staff/requests/${bug}/ask`, { question: "Which version of the app do you have?", clientRequestId: randomUUID() });
  const asked = r.body?.asks?.[0];
  check("staff ask the reporter: a ticket waits on their answer", r.status === 200 && r.body.status === "needs_info" && asked?.ticketStatus === "waiting", r.body?.asks);
  r = await member.get(`/c/${key}/requests/${bug}`);
  check("the reporter's request page links the question's ticket", r.status === 200 && r.text.includes(`/c/${key}/tickets/${asked.ticketNumber}`) && r.text.includes("We need more from you"));
  r = await member.post(`${api}/me/tickets/${asked.ticketNumber}/messages`, { content: "Version 2.3 on Windows.", clientMessageId: randomUUID() });
  check("the reporter answers in the ticket", r.status === 201, r.status);
  r = await owner.get(`${api}/staff/requests/${bug}`);
  check("staff see the question answered", r.body?.asks?.[0]?.answered === true, r.body?.asks);

  const member2 = new Browser("member2");
  r = await member2.get(`/api/auth/discord/start?returnTo=${encodeURIComponent(`/c/${key}/requests`)}`);
  r = await member2.callback(r.location, snowflake(), "Second");
  check("a second member signs in", r.status === 302 && r.location === `/c/${key}/requests`, r.location);
  r = await member2.post(`${api}/me/requests`, { kind: "bug", title: "Can't save my draft", steps: "Press Save", clientRequestId: randomUUID() });
  check("the second member files the same bug", r.status === 201 && r.body?.number, r.body);
  const duplicate = r.body.number;

  r = await owner.post(`${api}/staff/requests/${duplicate}/merge`, { into: String(bug), note: "Merged with an earlier report of the same bug." });
  check("staff mark it a duplicate: merged into the first, both filings on it", r.status === 200 && r.body?.number === bug && r.body.filings?.length === 2, r.body?.filings?.length);
  r = await owner.get(`${api}/staff/requests/${duplicate}`);
  check("the duplicate names the request it was merged into", r.body?.status === "duplicate" && r.body.duplicateOf === bug, r.body?.status);
  r = await member2.get(`${api}/me/requests`);
  check("the second member follows the merged request, under the title they wrote, not asked anything",
    r.body?.items?.[0]?.number === bug && r.body.items[0].title === "Can't save my draft" && r.body.items[0].statusLabel === "Being looked at", r.body?.items);
  r = await member2.get(`${api}/me/requests/${duplicate}`);
  check("the second member reads only their own words, never the first's",
    r.status === 200 && r.body.number === bug && r.body.filings.length === 1 && !JSON.stringify(r.body).includes("1. Write 2. Press Save") && !JSON.stringify(r.body).includes("Seen on staging"), r.body?.filings?.length);

  r = await owner.post(`${api}/staff/requests/${bug}/ship`, { ref: "v2.4.0", note: "Fixed in 2.4." });
  check("staff mark it shipped", r.status === 200 && r.body?.status === "done" && r.body.shippedRef === "v2.4.0", r.body?.status);
  for (const [who, browser] of [["first", member], ["second", member2]]) {
    r = await browser.get(`${api}/me/requests/${bug}`);
    check(`the ${who} reporter reads it fixed, shipped in v2.4.0`,
      r.body?.statusLabel === "Fixed" && r.body.timeline.some((t) => t.kind === "shipped" && t.shippedRef === "v2.4.0"), r.body?.statusLabel);
  }
  r = await member.get(`${api}/me/requests/${bug}/files/${(await member.get(`${api}/me/requests/${bug}`)).body.filings[0].files[0].id}/download`);
  check("the reporter's file is still theirs to download", r.status === 200 && r.body?.url, r.status);

  await driveMcp({ owner, member, key, category, api });
}

// ---------- the MCP door (AS5) ----------

/** One JSON-RPC call to /mcp with the agent's bearer, stateless; the result's JSON (or the tool's refusal). */
async function mcp(bearer, method, params) {
  const response = await fetch(BASE + "/mcp", {
    method: "POST",
    headers: { authorization: `Bearer ${bearer}`, "content-type": "application/json", accept: "application/json, text/event-stream", "mcp-protocol-version": "2025-06-18" },
    body: JSON.stringify({ jsonrpc: "2.0", id: 1, method, params: params ?? {} }),
  });
  const text = await response.text();
  if (!response.ok) return { status: response.status, challenge: response.headers.get("www-authenticate") ?? "" };
  const json = JSON.parse(text.trim().startsWith("{") ? text : text.split("\n").filter((l) => l.startsWith("data:")).map((l) => l.slice(5).trim()).join(""));
  if (method !== "tools/call") return { status: 200, result: json.result };
  return { status: 200, ok: json.result.isError !== true, body: JSON.parse(json.result.content[0].text) };
}

/** An attribute value as the page wrote it, back to its text. */
function decodeHtml(text) {
  return text.replace(/&#x([0-9a-f]+);/gi, (_, h) => String.fromCodePoint(parseInt(h, 16))).replace(/&#([0-9]+);/g, (_, d) => String.fromCodePoint(Number(d)))
    .replace(/&quot;/g, '"').replace(/&lt;/g, "<").replace(/&gt;/g, ">").replace(/&amp;/g, "&");
}

async function driveMcp({ owner, member, key, category, api }) {
  const b64url = (buf) => buf.toString("base64").replace(/=+$/, "").replace(/\+/g, "-").replace(/\//g, "_");
  let r = await owner.request("PUT", `/api/communities/${key}/agent-settings`, { json: { holdSeconds: 3 } });
  check("the owner sets the community's send hold to 3 seconds", r.status === 204, r.status);

  // claude.ai's connector: PKCE, the owner's consent in their signed-in browser, the code for tokens.
  const verifier = b64url(Buffer.from(randomUUID() + randomUUID()));
  const challenge = b64url(createHash("sha256").update(verifier).digest());
  const callback = "https://claude.ai/api/mcp/auth_callback";
  const authorize = `/oauth/authorize?${new URLSearchParams({ response_type: "code", client_id: "claude-ai", redirect_uri: callback, scope: "support",
    state: "drive", code_challenge: challenge, code_challenge_method: "S256", resource: `${BASE}/mcp` })}`;
  r = await owner.request("GET", authorize, { headers: { accept: "text/html" } });
  check("connecting claude.ai shows the owner the consent page with their community, at Propose",
    r.status === 200 && r.text.includes(`value="${key}"`) && r.text.includes("Propose"), r.status);
  const fields = new URLSearchParams();
  for (const m of r.text.matchAll(/<input type="hidden" name="([^"]*)" value="([^"]*)">/g))
    fields.append(decodeHtml(m[1]), decodeHtml(m[2]));
  fields.append("community", key); fields.append("label", "Drive's Claude"); fields.append("consent", "allow");
  r = await owner.request("POST", "/oauth/authorize", { raw: fields.toString(), headers: { "content-type": "application/x-www-form-urlencoded" } });
  check("the owner allows it: claude.ai gets a code", r.status === 302 && r.location?.startsWith(callback), r.location ?? r.status);
  const code = new URL(r.location).searchParams.get("code");
  r = await owner.request("POST", "/oauth/token", { raw: new URLSearchParams({ grant_type: "authorization_code", code, redirect_uri: callback, client_id: "claude-ai",
    code_verifier: verifier, resource: `${BASE}/mcp` }).toString(), headers: { "content-type": "application/x-www-form-urlencoded" } });
  check("the code is exchanged for an access token", r.status === 200 && r.body?.access_token, r.status);
  const bearer = r.body.access_token;

  let m = await mcp(bearer, "tools/call", { name: "get_desk", arguments: {} });
  check("the agent reads its desk: this community, at Propose", m.ok && m.body.community.key === key && m.body.you.level === "propose", m.body?.you);
  r = await member.request("GET", `/c/${key}/tickets/new`);
  check("the new-ticket page tells the member an AI may read their ticket", r.text.includes("may read your ticket"));
  r = await member.post(`${api}/me/tickets`, { categoryId: category, subject: "Where is my invoice?", content: "I can't find last month's invoice.", clientRequestId: randomUUID() });
  check("the member opens a ticket", r.status === 201, r.status);
  const ticket = r.body.number;

  m = await mcp(bearer, "tools/call", { name: "read_ticket", arguments: { ticket } });
  check("the agent reads the ticket as staff do", m.ok && m.body.messages[0].text === "I can't find last month's invoice.", m.body?.last_seq);
  const seq = m.body.last_seq;
  m = await mcp(bearer, "tools/call", { name: "send_reply", arguments: { ticket, content: "Invoices are under Account, then Billing.", read_seq: seq } });
  check("at Propose its reply becomes an approval request pinned to the ticket's last message",
    m.ok && m.body.waiting_for_person === true && m.body.pinned_seq === seq, m.body);
  const request = m.body.request;

  r = await owner.get(`/c/${key}/approvals`);
  check("the approval waits on the console's Approvals page with the exact reply", r.status === 200 && r.text.includes("Invoices are under Account, then Billing."));
  r = await owner.post(`${api}/staff/agent/approvals/${request}/approve`, { seenSeq: seq });
  check("a person approves it in one click", r.status === 200 && r.body?.state === "approved", r.body);
  r = await owner.get(`/c/${key}/inbox/${ticket}`);
  check("the ticket shows the reply on hold with its countdown and Stop", r.text.includes("data-countdown") && r.text.includes(">Stop<"));
  r = await member.get(`${api}/me/tickets/${ticket}/messages`);
  check("during the hold the member doesn't see it", !JSON.stringify(r.body).includes("Invoices are under"), r.body?.messages?.length);

  let delivered;
  for (let i = 0; i < 20 && !delivered; i++) {
    await new Promise((s) => setTimeout(s, 500));
    r = await member.get(`${api}/me/tickets/${ticket}/messages`);
    delivered = r.body?.messages?.find((x) => x.content === "Invoices are under Account, then Billing.");
  }
  check("after the hold it is delivered, labelled AI, signed by the agent", delivered?.isAssistant === true && delivered.author?.displayName === "claude.ai", delivered);
  r = await member.get(`/c/${key}/tickets/${ticket}`);
  check("the member's page shows the AI label and offers a person", r.text.includes(">AI<") && r.text.includes("Talk to a person"));

  r = await owner.post(`${api}/staff/tickets/${ticket}/messages/${delivered.id}/retract`, { confirm: false });
  check("retracting first says it may already have been read", r.status === 409 && r.body?.message?.includes("may already have read it"), r.body?.code);
  r = await owner.post(`${api}/staff/tickets/${ticket}/messages/${delivered.id}/retract`, { confirm: true });
  check("a person retracts it", r.status === 200 && r.body?.retracted === true, r.body);
  r = await member.get(`${api}/me/tickets/${ticket}/messages`);
  check("the member now sees \"A reply was retracted.\"", r.body?.messages?.some((x) => x.id === delivered.id && x.content === "A reply was retracted."), r.body?.messages?.length);

  const connection = (await owner.get(`/c/${key}/settings`)).text.match(/data-api="DELETE \/api\/communities\/[^/]+\/agents\/([0-9a-f-]{36})"/)?.[1];
  check("Settings lists the connection with Revoke", Boolean(connection), connection);
  r = await owner.request("DELETE", `/api/communities/${key}/agents/${connection}`);
  check("the owner revokes it", r.status === 204, r.status);
  m = await mcp(bearer, "tools/call", { name: "get_desk", arguments: {} });
  check("its next call fails: connection revoked", m.status === 401 && m.challenge.includes("connection revoked"), m.challenge);
  r = await owner.post(`${api}/staff/tickets/${ticket}/messages`, { content: "A person here, following up.", visibility: "public", clientMessageId: randomUUID() });
  check("people carry on without it", r.status === 201 || r.status === 200, r.status);
}

doubles.listen(PORT, "0.0.0.0", async () => {
  if ("serve" in args) {
    // Only the doubles, for a person (or a browser automation) to use the instance by hand; stop with Ctrl+C.
    console.log(`doubles (Discord OAuth with an authorize page, bucket) on :${PORT}; set Support__Auth__Discord__AuthorizeEndpoint=<DOUBLE>/oauth2/authorize`);
    return;
  }
  console.log(`doubles (Discord OAuth, bucket) on :${PORT}; driving ${BASE}`);
  let code = 0;
  try { await drive(); console.log(`\n${results.length} steps held.`); }
  catch (error) { code = 1; if (!results.some((r) => !r.ok)) console.log(`FAIL ${error.stack ?? error}`); }
  doubles.close();
  process.exit(code);
});
