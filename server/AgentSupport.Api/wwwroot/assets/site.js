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
  });
})();
