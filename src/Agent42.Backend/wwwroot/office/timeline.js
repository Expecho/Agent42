/* Agent 42 virtual office (ADR 0184): what happened in the last seven days, in the sidebar under the roster. It reads
   /api/office/timeline and shows it as text (never as markup), newest first and grouped by day. Classic script. */
(function () {
  "use strict";
  var REFRESH_MS = 15000; // the server writes the timeline in batches, so there is nothing to hear sooner
  var EVENTS = { started: "Started", waiting: "Waiting", finished: "Finished", failed: "Failed" };

  function element(tag, className, text) {
    var node = document.createElement(tag);
    if (className) node.className = className;
    if (text) node.textContent = text;
    return node;
  }
  function button(text, onClick) {
    var node = element("button", "btn", text);
    node.type = "button";
    // Not a click "outside" the card office.js has open.
    node.addEventListener("click", function (e) { e.stopPropagation(); onClick(); });
    return node;
  }
  function dayName(date, now) {
    var yesterday = new Date(now.getFullYear(), now.getMonth(), now.getDate() - 1);
    if (date.toDateString() === now.toDateString()) return "Today";
    if (date.toDateString() === yesterday.toDateString()) return "Yesterday";
    return date.toLocaleDateString(undefined, { weekday: "short", day: "numeric", month: "short" });
  }
  function row(entry, at) {
    var li = element("li");
    li.setAttribute("data-event", entry.event);
    li.appendChild(element("span", "timeline__time", at.toLocaleTimeString(undefined, { hour: "2-digit", minute: "2-digit" })));
    var what = element("span", "timeline__what");
    what.appendChild(element("span", "timeline__name", entry.name));
    // A question's label says more than the word "Waiting" ("Needs permission"), and other labels often repeat the word.
    var word = EVENTS[entry.event] || entry.event, label = entry.label || "";
    var detail = entry.event === "waiting" ? label || word
      : label && label.toLowerCase() !== word.toLowerCase() ? word + " · " + label : word;
    what.appendChild(element("span", "timeline__detail", detail));
    li.appendChild(what);
    var safe = !!entry.ref && entry.ref.charAt(0) === "/" && entry.ref.charAt(1) !== "/";
    if (safe) {
      var link = element("a", "roster__link", "Open");
      link.href = entry.ref;
      link.setAttribute("aria-label", "Open " + entry.name);
      link.addEventListener("click", function (e) { e.stopPropagation(); });
      li.appendChild(link);
    }
    return li;
  }

  window.OfficeTimeline = function (container) {
    var section = element("section", "timeline");
    section.id = "timeline";
    var head = element("div", "timeline__head");
    head.appendChild(element("h2", "timeline__title", "Timeline"));
    var actions = element("span", "timeline__actions");
    head.appendChild(actions);
    var days = element("div");
    section.appendChild(head);
    section.appendChild(days);
    container.appendChild(section);

    var shown = null;  // what is on screen, so an unchanged answer keeps focus and open days
    var opened = {};   // day -> open or closed by the reader
    var cleared = 0;   // counts clears, so an answer asked for before one is ignored

    // A clear is confirmed here, in the page: no browser dialog.
    function offerClear(focus) {
      var clear = button("Clear", function () {
        var keep = button("Keep", function () { offerClear(true); });
        actions.replaceChildren(element("span", "timeline__ask", "Clear it all?"), button("Yes, clear", erase), keep);
        keep.focus();
      });
      actions.replaceChildren(clear);
      if (focus) clear.focus();
    }
    function erase() {
      offerClear(true);
      var failed = function () { actions.appendChild(element("span", "timeline__ask", "Not cleared.")); };
      fetch("/api/office/timeline", { method: "DELETE" })
        .then(function (r) { if (!r.ok) return failed(); cleared++; load(); })
        .catch(failed);
    }
    function render(entries) {
      var now = new Date();
      var signature = now.toDateString() + JSON.stringify(entries);
      if (signature === shown) return;
      shown = signature;
      var groups = [], byDay = {};
      entries.forEach(function (entry) {
        var at = new Date(entry.at), key = at.toDateString();
        if (!byDay[key]) {
          var group = element("details", "timeline__day");
          group.open = opened[key] === undefined ? key === now.toDateString() : opened[key];
          group.addEventListener("toggle", function () { opened[key] = group.open; });
          var summary = element("summary", null, dayName(at, now));
          summary.setAttribute("data-key", key);
          group.appendChild(summary);
          group.appendChild(byDay[key] = element("ul"));
          groups.push(group);
        }
        var item = row(entry, at), link = item.querySelector("a");
        if (link) link.setAttribute("data-key", entry.at + entry.avatarId + entry.event);
        byDay[key].appendChild(item);
      });
      if (!groups.length) groups.push(element("p", "timeline__none", "Nothing in the last 7 days."));
      var focused = days.contains(document.activeElement) ? document.activeElement.getAttribute("data-key") : null;
      days.replaceChildren.apply(days, groups);
      // The rows are rebuilt, so put the reader's focus back where it was.
      if (focused) Array.prototype.forEach.call(days.querySelectorAll("[data-key]"), function (node) {
        if (node.getAttribute("data-key") === focused) node.focus();
      });
    }
    function load() {
      var asked = cleared;
      fetch("/api/office/timeline")
        .then(function (r) { return r.ok ? r.json() : null; })
        .then(function (entries) { if (entries && asked === cleared) render(entries); })
        .catch(function () { }); // the next round tries again; the stream already reports a lost session
    }

    offerClear(false);
    load();
    setInterval(function () { if (!document.hidden) load(); }, REFRESH_MS);
    document.addEventListener("visibilitychange", function () { if (!document.hidden) load(); });
  };
})();
