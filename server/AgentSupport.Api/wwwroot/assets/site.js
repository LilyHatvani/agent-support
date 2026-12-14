// Agent Support's own pages. Everything here is an enhancement: with scripts off, the theme follows the visitor's
// setting, the section menu is plain links, and a demo form posts and gets a page with the reason.
(function () {
  "use strict";

  var root = document.documentElement;
  var KEY = "agent-support-theme";

  function stored() {
    try { return window.localStorage.getItem(KEY); } catch (e) { return null; }
  }
  function store(value) {
    try { window.localStorage.setItem(KEY, value); } catch (e) { /* private window: the switch still works for this page */ }
  }
  var saved = stored();
  if (saved === "light" || saved === "dark") root.setAttribute("data-theme", saved);

  function current() {
    var set = root.getAttribute("data-theme");
    if (set) return set;
    return window.matchMedia && window.matchMedia("(prefers-color-scheme: dark)").matches ? "dark" : "light";
  }

  document.addEventListener("DOMContentLoaded", function () {
    document.querySelectorAll("[data-theme-toggle]").forEach(function (button) {
      button.hidden = false;
      button.addEventListener("click", function () {
        var next = current() === "dark" ? "light" : "dark";
        root.setAttribute("data-theme", next);
        store(next);
      });
    });

    document.querySelectorAll("[data-copy]").forEach(function (button) {
      var target = document.getElementById(button.getAttribute("data-copy"));
      if (!target || !navigator.clipboard) return;
      button.hidden = false;
      button.addEventListener("click", function () {
        navigator.clipboard.writeText(target.textContent.trim()).then(function () {
          button.textContent = "Copied";
          setTimeout(function () { button.textContent = "Copy"; }, 1500);
        }, function () { /* the text stays selectable */ });
      });
    });

    // An agent's held reply: the time left before it goes, counted down here; the server decides when it goes (the hold
    // is a stored instant), so at zero the page reloads to show what happened.
    document.querySelectorAll("[data-countdown]").forEach(function (el) {
      var until = Date.parse(el.getAttribute("data-countdown"));
      if (isNaN(until)) return;
      function tick() {
        var left = Math.round((until - Date.now()) / 1000);
        if (left > 0) { el.textContent = "in " + left + " s"; return; }
        el.textContent = "now";
        clearInterval(timer);
        setTimeout(function () { location.reload(); }, 2500);
      }
      var timer = setInterval(tick, 1000);
      tick();
    });

    // Closing the section menu after a pick, so the section it jumped to is in view.
    document.querySelectorAll(".section-menu a").forEach(function (a) {
      a.addEventListener("click", function () {
        var menu = a.closest("details");
        if (menu) menu.open = false;
      });
    });

    // The demo: a form's press goes to the server, which decides. Only its 403 "demo" is the demo's refusal; anything
    // else is the ordinary "couldn't reach the server". What the visitor wrote stays where it is either way.
    document.querySelectorAll("form[data-demo-write]").forEach(function (form) {
      form.addEventListener("submit", function (event) {
        event.preventDefault();
        var out = form.querySelector("[data-refusal]");
        var button = form.querySelector("button[type=submit]");
        if (button) button.disabled = true;
        function say(text, href, label) {
          if (!out) return;
          out.textContent = text;
          if (href) {
            var a = document.createElement("a");
            a.href = href;
            a.textContent = label || "Here's how.";
            out.appendChild(document.createTextNode(" "));
            out.appendChild(a);
          }
        }
        say("");
        fetch(form.action, {
          method: "POST",
          body: new FormData(form),
          headers: { Accept: "application/json" },
          credentials: "same-origin",
        }).then(function (response) {
          return response.json().catch(function () { return null; }).then(function (body) {
            if (response.status === 403 && body && body.code === "demo") say(body.detail, body.href);
            else if (response.status === 401 && body && body.detail) say(body.detail, body.href, "Open the demo again.");
            else if (response.ok) say("Done.");
            else say("Couldn't reach the server. Try again in a moment.");
          });
        }, function () {
          say("Couldn't reach the server. Try again in a moment.");
        }).then(function () {
          if (button) button.disabled = false;
        });
      });
    });

    // The console: a form marked data-api="METHOD /path" is sent to the JSON API as this signed-in person, with the CSRF
    // header every cookie write needs. The server decides; its refusal is shown beside the button and what was written
    // stays. Files go straight to the bucket first (data-upload: the route that mints each one's upload).
    document.querySelectorAll("form[data-api]").forEach(function (form) {
      form.addEventListener("submit", function (event) {
        event.preventDefault();
        var spec = form.getAttribute("data-api").split(" ");
        var method = spec[0], url = spec[1];
        var out = form.querySelector("[data-refusal]");
        var buttons = form.querySelectorAll("button[type=submit]");
        function say(text, href, label) {
          if (!out) return;
          out.textContent = text;
          if (href) {
            var a = document.createElement("a");
            a.href = href;
            a.textContent = label;
            out.appendChild(document.createTextNode(" "));
            out.appendChild(a);
          }
        }
        function busy(on) { buttons.forEach(function (b) { if (on) b.setAttribute("aria-busy", "true"); else b.removeAttribute("aria-busy"); b.disabled = on || b.hasAttribute("title"); }); }
        say("");
        busy(true);

        var body = {};
        var changedOnly = form.hasAttribute("data-changed-only");
        Array.prototype.forEach.call(form.elements, function (el) {
          if (!el.name || el.type === "file" || el.type === "submit" || el.disabled) return;
          if (el.type === "checkbox" && el.hasAttribute("data-list")) { if (!Array.isArray(body[el.name])) body[el.name] = []; if (el.checked) body[el.name].push(el.value); return; }
          if (el.type === "checkbox") { if (el.checked) body[el.name] = el.value === "true" ? true : el.value; return; }
          if (changedOnly) {
            var unchanged = el.tagName === "SELECT"
              ? Array.prototype.every.call(el.options, function (o) { return o.selected === o.defaultSelected; })
              : el.value === el.defaultValue;
            if (unchanged) return;
          }
          body[el.name] = el.name === "assignee" && el.value === "" ? null : el.value;
        });
        if (event.submitter && event.submitter.name) body[event.submitter.name] = event.submitter.value;
        if (changedOnly && Object.keys(body).length === 0) { say("Nothing changed."); busy(false); return; }
        var idField = form.getAttribute("data-client-id");
        if (idField) {
          // Kept on the form: a retry of the same press is the same request, so the server makes it once.
          if (!form.dataset.requestId) form.dataset.requestId = (window.crypto && crypto.randomUUID) ? crypto.randomUUID() : String(Date.now()) + Math.random();
          body[idField] = form.dataset.requestId;
        }

        function send(path, verb, payload) {
          var init = { method: verb, credentials: "same-origin", headers: { Accept: "application/json", "X-Support-Request": "1" } };
          if (verb !== "GET" && verb !== "DELETE") { init.headers["Content-Type"] = "application/json"; init.body = JSON.stringify(payload || {}); }
          return fetch(path, init).then(function (response) {
            return response.text().then(function (text) {
              var json = null;
              try { json = text ? JSON.parse(text) : null; } catch (e) { json = null; }
              return { ok: response.ok, status: response.status, json: json };
            });
          });
        }
        function refusal(r) {
          var j = r.json || {};
          if (r.status === 401) return say("You're signed out.", "/sign-in?returnTo=" + encodeURIComponent(location.pathname), "Sign in again.");
          if (r.status >= 500 || r.status === 0) return say("Couldn't reach the server. Try again in a moment.");
          say(j.message || j.detail || ({
            csrf: "This page is out of date. Reload it and try again.",
            not_found: "That isn't there any more, or isn't yours.",
            missing_capability: "You can read tickets here but not change them.",
            rate_limited: "Too many changes at once. Wait a moment and try again.",
            upload_expired: "A file's upload ran out. Attach it again.",
            storage_unavailable: "Files can't be stored right now. Send it without the file, or try again later.",
          })[j.code] || ("The server refused it (" + (j.code || r.status) + ")."));
        }

        var files = [];
        form.querySelectorAll("input[type=file][data-upload]").forEach(function (input) {
          Array.prototype.forEach.call(input.files || [], function (f) { files.push({ file: f, mint: input.getAttribute("data-upload"), ticket: input.getAttribute("data-upload-ticket") }); });
        });
        var uploads = files.reduce(function (chain, item) {
          return chain.then(function (ids) {
            var ask = { fileName: item.file.name, contentType: item.file.type || "application/octet-stream", sizeBytes: item.file.size };
            if (item.ticket) ask.ticketNumber = Number(item.ticket);
            return send(item.mint, "POST", ask).then(function (r) {
              if (!r.ok) throw r;
              var data = new FormData();
              Object.keys(r.json.post.fields).forEach(function (k) { data.append(k, r.json.post.fields[k]); });
              data.append("file", item.file);
              return fetch(r.json.post.url, { method: "POST", body: data }).then(function (put) {
                if (!put.ok) throw { status: put.status, json: { message: "The file storage refused " + item.file.name + "." } };
                return ids.concat([r.json.uploadId]);
              });
            });
          });
        }, Promise.resolve([]));

        uploads.then(function (ids) {
          if (ids.length) body.uploadIds = ids;
          return send(url, method, body);
        }).then(function (r) {
          if (!r.ok) { refusal(r); return; }
          var after = form.getAttribute("data-after");
          var navigate = form.getAttribute("data-navigate");
          if (navigate && r.json && r.json[navigate]) { location.assign(r.json[navigate]); return; }
          if (!after || after === "reload") { location.reload(); return; }
          location.assign(after.replace(/:([a-zA-Z]+)/g, function (_, k) { return r.json && r.json[k] != null ? encodeURIComponent(r.json[k]) : _; }));
        }, function (r) {
          if (r && typeof r.status === "number") refusal(r); else say("Couldn't reach the server. Try again in a moment.");
        }).then(function () { busy(false); });
      });
    });
  });
})();
