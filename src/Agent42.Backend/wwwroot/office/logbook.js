/* Agent 42 virtual office (ADR 0185): the logbook, what the user's agents did and what came out of it. One script for the Logbook view
   and for the short section under the roster. Entries hold text written by agents, so everything goes through textContent and
   nothing here ever builds markup. Classic script. */
(function () {
  "use strict";
  var REFRESH_MS = 60000;
  var SEARCH_WAIT_MS = 250;
  var LATEST = 5;
  var KINDS = { fleet: "Fleet task", background: "Background run", reminder: "Reminder", mail: "Gmail watch", api: "Agent run", chat: "Chat", agent: "Outside agent", session: "Client session" };
  var OUTCOMES = { done: "Done", partial: "Partly done", failed: "Failed", stopped: "Stopped", interrupted: "Interrupted", unreported: "Not reported" };

  function element(tag, className, text) {
    var node = document.createElement(tag);
    if (className) node.className = className;
    if (text) node.textContent = text;
    return node;
  }
  function button(text, onClick, className) {
    var node = element("button", className || "btn", text);
    node.type = "button";
    // Not a click "outside" the card office.js has open.
    node.addEventListener("click", function (e) { e.stopPropagation(); onClick(node); });
    return node;
  }
  function select(label, all, names) {
    var node = element("select", "logbook__filter");
    node.setAttribute("aria-label", label);
    fill(node, all, names);
    return node;
  }
  function fill(node, all, names) {
    var value = node.value;
    node.replaceChildren(new Option(all, ""));
    Object.keys(names).forEach(function (key) { node.add(new Option(names[key], key)); });
    node.value = value;
    if (node.selectedIndex < 0) node.value = "";
  }
  function dayName(date, now) {
    var yesterday = new Date(now.getFullYear(), now.getMonth(), now.getDate() - 1);
    if (date.toDateString() === now.toDateString()) return "Today";
    if (date.toDateString() === yesterday.toDateString()) return "Yesterday";
    var options = { weekday: "short", day: "numeric", month: "short" };
    if (date.getFullYear() !== now.getFullYear()) options.year = "numeric";
    return date.toLocaleDateString(undefined, options);
  }
  function time(iso) { return new Date(iso).toLocaleTimeString(undefined, { hour: "2-digit", minute: "2-digit" }); }
  function isNew(entry, seen) { return !seen || Date.parse(entry.finishedAt) > Date.parse(seen); }
  function get(path) { return fetch(path).then(function (r) { return r.ok ? r.json() : Promise.reject(new Error(String(r.status))); }); }

  /* options: { view, sidebar, open(entryId or null) } */
  window.OfficeLogbook = function (options) {
    var view = options.view;
    var asked = 0;          // counts loads, so an answer to an older question is ignored
    var next = null;        // the cursor of the next page
    var seen = null;        // the last visit, as the first load of this visit found it
    var visiting = false;
    var shownIds = {};      // an entry that merged a new run between two pages would come twice
    var lastDay = "", list = null, newShown = false, dividerDone = false;
    var searchTimer = null;

    /* ---- the view ---- */
    var search = element("input", "logbook__search");
    search.type = "search";
    search.maxLength = 200;
    search.placeholder = "Search the logbook";
    search.setAttribute("aria-label", "Search the logbook");
    var kind = select("Kind of work", "All work", KINDS);
    var outcome = select("Outcome", "All outcomes", OUTCOMES);
    var project = select("Project", "All projects", {});
    var actions = element("span", "logbook__actions");
    var bar = element("div", "logbook__bar");
    [search, kind, outcome, project, button("Refresh", function () { load(false); }), actions].forEach(function (n) { bar.appendChild(n); });
    var linked = element("div");
    var days = element("div");
    var note = element("p", "logbook__note");
    note.setAttribute("role", "status");
    var more = button("Show older", function () { load(true); });
    [bar, linked, days, note, more].forEach(function (n) { view.appendChild(n); });
    more.hidden = true;

    search.addEventListener("input", function () { clearTimeout(searchTimer); searchTimer = setTimeout(function () { load(false); }, SEARCH_WAIT_MS); });
    [kind, outcome, project].forEach(function (n) { n.addEventListener("change", function () { load(false); }); });

    // Deleting is confirmed here, in the page: no browser dialog.
    function offer(holder, name, question, yes, act) {
      function reset(focus) {
        var start = button(name, function () {
          var keep = button("Keep", function () { reset(true); });
          holder.replaceChildren(element("span", "logbook__ask", question), button(yes, function (b) {
            b.disabled = true;
            act().then(function () { reset(false); }, function () { reset(true); holder.appendChild(element("span", "logbook__ask", "That didn't work.")); });
          }, "btn danger"), keep);
          keep.focus();
        });
        holder.replaceChildren(start);
        if (focus) start.focus();
      }
      reset(false);
    }
    function remove(path) { return fetch(path, { method: "DELETE" }).then(function (r) { if (!r.ok && r.status !== 404) throw new Error(String(r.status)); }); }
    offer(actions, "Clear all", "Delete every entry?", "Yes, delete all", function () {
      return remove("/api/logbook").then(function () { linked.replaceChildren(); load(false); refresh(); search.focus(); });
    });

    // Puts a copy of the entry on one of the user's canvases. Asked in the page, and with a warning when others can see that canvas.
    function pin(holder, entry) {
      function reset(message) {
        var start = button("Pin to canvas", choose);
        holder.replaceChildren(start);
        if (message) holder.appendChild(message);
        return start;
      }
      function failed() { reset(element("span", "logbook__ask", "That didn't work.")).focus(); }
      function choose(start) {
        start.disabled = true;
        get("/api/canvases").then(function (canvases) {
          if (!canvases.length) { reset(element("span", "logbook__ask", "You have no canvas yet.")).focus(); return; }
          var target = select("Canvas", "Choose a canvas", {});
          canvases.forEach(function (c) { target.add(new Option(c.title, c.id)); });
          var warning = element("span", "logbook__ask");
          warning.setAttribute("role", "status");
          var yes = button("Pin", function () {
            yes.disabled = target.disabled = true; // another choice would offer Pin again
            fetch("/api/logbook/" + encodeURIComponent(entry.id) + "/pin", { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify({ canvasId: target.value }) })
              .then(function (r) {
                return r.json().then(function (answer) {
                  if (r.ok) {
                    var link = element("a", null, "Pinned. Open the canvas");
                    link.href = answer.url;
                    reset(link);
                    link.focus();
                  } else reset(element("span", "logbook__ask", answer.error || "That didn't work.")).focus();
                });
              }).catch(failed);
          });
          yes.disabled = true;
          target.addEventListener("change", function () {
            var chosen = target.value;
            yes.disabled = true;
            warning.textContent = "";
            if (!chosen) return;
            get("/api/canvases/" + encodeURIComponent(chosen) + "/share").then(function (share) { return share.enabled ? "This canvas has a share link: anyone with the link can read the entry." : ""; },
              function () { return "Could not check whether this canvas is shared."; }).then(function (text) {
              if (target.value !== chosen) return;
              warning.textContent = text;
              yes.disabled = false;
            });
          });
          holder.replaceChildren(target, yes, button("Cancel", function () { reset().focus(); }), warning);
          target.focus();
        }).catch(failed);
      }
      reset();
    }

    function row(entry) {
      var item = element("details", "log-entry");
      item.setAttribute("data-id", entry.id);
      item.setAttribute("data-outcome", entry.outcome);
      var head = element("summary");
      head.appendChild(element("span", "log-entry__time", time(entry.finishedAt)));
      var main = element("span", "log-entry__main");
      main.appendChild(element("span", "log-entry__title", entry.title));
      var who = entry.actor ? entry.author + " / " + entry.actor : entry.author;
      var name = KINDS[entry.kind] || entry.kind;
      main.appendChild(element("span", "log-entry__meta", [who, name !== who && name, entry.project, entry.runs > 1 && entry.runs + " runs"].filter(Boolean).join(" · ")));
      head.appendChild(main);
      head.appendChild(element("span", "log-entry__outcome", OUTCOMES[entry.outcome] || entry.outcome));
      item.appendChild(head);

      var body = element("div", "log-entry__body");
      body.appendChild(element("div", "log-entry__text", entry.summary || "No summary."));
      var foot = element("div", "log-entry__foot");
      entry.links.forEach(function (link) {
        var here = link.url.charAt(0) === "/" && link.url.charAt(1) !== "/";
        if (!here && link.url.indexOf("https://") !== 0) return;
        var a = element("a", null, link.label || link.url);
        a.href = link.url;
        if (!here) { a.target = "_blank"; a.rel = "noopener noreferrer"; }
        foot.appendChild(a);
      });
      var confirm = element("span", "logbook__actions");
      offer(confirm, "Delete", "Delete this entry?", "Yes, delete", function () {
        return remove("/api/logbook/" + encodeURIComponent(entry.id)).then(function () {
          var after = item.nextElementSibling || item.previousElementSibling, group = item.parentNode;
          item.remove();
          if (group === linked) linked.replaceChildren();
          else if (!group.querySelector(".log-entry")) {
            group.remove();
            if (group === list) lastDay = ""; // an older page starts the day again
          }
          var target = after && after.querySelector("summary");
          (target || search).focus();
          refresh();
        });
      });
      var pinning = element("span", "logbook__actions logbook__pin");
      pin(pinning, entry);
      foot.appendChild(pinning);
      foot.appendChild(confirm);
      body.appendChild(foot);
      item.appendChild(body);
      return item;
    }

    function append(entries) {
      var now = new Date();
      entries.forEach(function (entry) {
        if (shownIds[entry.id]) return;
        shownIds[entry.id] = true;
        // One line between what is new and what was there last time; none when all or nothing is new.
        if (isNew(entry, seen)) newShown = true;
        else if (newShown && !dividerDone) {
          dividerDone = true;
          days.appendChild(element("p", "logbook__divider", "New since your last visit \u2191"));
          lastDay = "";
        }
        var at = new Date(entry.finishedAt), key = at.toDateString();
        if (key !== lastDay) {
          lastDay = key;
          list = element("section", "logbook__day");
          list.appendChild(element("h2", null, dayName(at, now)));
          days.appendChild(list);
        }
        list.appendChild(row(entry));
      });
    }

    function load(older) {
      var mine = ++asked;
      var query = new URLSearchParams();
      if (older && next) query.set("before", next);
      if (search.value.trim()) query.set("q", search.value.trim());
      if (kind.value) query.set("kind", kind.value);
      if (outcome.value) query.set("outcome", outcome.value);
      if (project.value) query.set("project", project.value);
      var filtered = ["q", "kind", "outcome", "project"].some(function (k) { return query.has(k); });
      more.disabled = true;
      return get("/api/logbook?" + query).then(function (page) {
        if (mine !== asked) return;
        if (!visiting) { visiting = true; seen = page.lastSeenAt; }
        if (!older) {
          days.replaceChildren();
          shownIds = {}; lastDay = ""; newShown = false; dividerDone = false;
        }
        append(page.entries);
        next = page.next;
        more.hidden = !next;
        more.disabled = false;
        var names = {};
        page.projects.forEach(function (p) { names[p] = p; });
        fill(project, "All projects", names);
        note.textContent = days.childElementCount ? "" : filtered ? "Nothing matches." : "Nothing here yet. Finished work of your agents shows up here.";
        // What was loaded without a filter is what the reader has seen. Not "now": an entry written since this answer is still new.
        if (!older && !filtered && page.entries.length) {
          var latest = page.entries.reduce(function (a, b) { return Date.parse(a.finishedAt) > Date.parse(b.finishedAt) ? a : b; });
          fetch("/api/logbook/seen", { method: "POST", headers: { "Content-Type": "application/json" }, body: JSON.stringify({ at: latest.finishedAt }) })
            .then(refresh).catch(function () { });
        }
      }).catch(function () {
        if (mine !== asked) return;
        more.disabled = false;
        note.textContent = "The logbook could not be loaded. Try Refresh.";
      });
    }

    function find(id) { return Array.prototype.find.call(view.querySelectorAll(".log-entry"), function (n) { return n.getAttribute("data-id") === id; }); }
    function reveal(item) { item.open = true; item.scrollIntoView({ block: "center" }); item.querySelector("summary").focus({ preventScroll: true }); }
    // A linked entry that is not on the first page is shown above the list.
    function show(id) {
      var item = find(id);
      if (item) { reveal(item); return; }
      get("/api/logbook/" + encodeURIComponent(id)).then(function (entry) {
        linked.replaceChildren(element("h2", "logbook__linked", dayName(new Date(entry.finishedAt), new Date())), row(entry));
        reveal(linked.querySelector(".log-entry"));
      }).catch(function () { linked.replaceChildren(element("p", "logbook__note", "The linked entry no longer exists.")); });
    }

    /* ---- the short section in the sidebar ---- */
    var section = element("section", "logbook-side");
    section.id = "logbookSide";
    var sideHead = element("div", "logbook-side__head");
    var count = element("span", "logbook-side__count");
    sideHead.appendChild(element("h2", null, "Logbook"));
    sideHead.appendChild(count);
    var latest = element("ul");
    section.appendChild(sideHead);
    section.appendChild(latest);
    section.appendChild(button("Open logbook", function () { options.open(null); }));
    options.sidebar.appendChild(section);
    var drawn = null;

    function refresh() {
      return get("/api/logbook").then(function (page) {
        var fresh = page.entries.filter(function (e) { return isNew(e, page.lastSeenAt); }).length;
        var text = fresh ? fresh + (fresh === page.entries.length && page.next ? "+" : "") + " new" : "";
        if (options.onCount) options.onCount(text);
        // An unchanged answer keeps the focus where it is.
        var signature = new Date().toDateString() + text + JSON.stringify(page.entries.slice(0, LATEST));
        if (signature === drawn) return;
        drawn = signature;
        count.textContent = text;
        var focused = latest.contains(document.activeElement) ? document.activeElement.getAttribute("data-id") : null;
        latest.replaceChildren.apply(latest, page.entries.slice(0, LATEST).map(function (entry) {
          var li = element("li");
          li.setAttribute("data-outcome", entry.outcome);
          var open = button("", function () { options.open(entry.id); }, "logbook-side__entry");
          open.setAttribute("data-id", entry.id);
          open.appendChild(element("span", "logbook-side__title", entry.title));
          open.appendChild(element("span", "logbook-side__meta", [OUTCOMES[entry.outcome] || entry.outcome, dayName(new Date(entry.finishedAt), new Date()), time(entry.finishedAt)].join(" · ")));
          li.appendChild(open);
          return li;
        }));
        if (!page.entries.length) latest.appendChild(element("li", "logbook-side__none", "Nothing yet."));
        if (focused) Array.prototype.forEach.call(latest.querySelectorAll("button"), function (n) { if (n.getAttribute("data-id") === focused) n.focus(); });
      }).catch(function () { }); // the next round tries again; the stream already reports a lost session
    }
    refresh();
    setInterval(function () { if (!document.hidden) refresh(); }, REFRESH_MS);
    document.addEventListener("visibilitychange", function () { if (!document.hidden) refresh(); });

    return {
      /* The view came on screen; entryId is the one to open, or null. */
      enter: function (entryId) {
        linked.replaceChildren();
        load(false).then(function () { if (entryId) show(entryId); });
      },
      leave: function () { visiting = false; asked++; }
    };
  };
})();
