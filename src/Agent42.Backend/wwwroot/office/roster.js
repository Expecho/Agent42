/* Agent 42 virtual office (ADR 0183): who is in the office, in the sidebar. The ones that need you come first. It only shows what
   office.js hands it, as text (never as markup); links are the server's same-origin refs. Rows are kept and moved, not rebuilt, so
   focus and the pointer survive a signal. Classic script. */
(function () {
  "use strict";
  var RANK = { waiting: 0, alert: 1, working: 2, thinking: 2, reviewing: 2, away: 3, done: 4, idle: 5 };

  function since(iso) {
    var s = Math.max(0, Math.round((Date.now() - Date.parse(iso)) / 1000));
    if (isNaN(s)) return "";
    return s < 60 ? s + " s" : s < 3600 ? Math.floor(s / 60) + " min" : Math.floor(s / 3600) + " h";
  }
  function write(node, value) { if (node.textContent !== value) node.textContent = value; }

  /* Top-level avatars in order, each followed by its sub-actors. */
  function ordered(entries) {
    var byId = {};
    entries.forEach(function (e) { byId[e.signal.avatarId] = e; });
    var compare = function (a, b) {
      var rank = (RANK[a.signal.state] === undefined ? 5 : RANK[a.signal.state]) - (RANK[b.signal.state] === undefined ? 5 : RANK[b.signal.state]);
      return rank || a.signal.name.localeCompare(b.signal.name);
    };
    var isChild = function (e) { return (e.signal.avatarKind === "canvas-actor" || e.signal.avatarKind === "session") && !!byId[e.signal.parent]; };
    var out = [];
    entries.filter(function (e) { return !isChild(e); }).sort(compare).forEach(function (top) {
      out.push({ signal: top.signal, caption: top.caption, child: false });
      entries.filter(function (e) { return isChild(e) && e.signal.parent === top.signal.avatarId; }).sort(compare)
        .forEach(function (e) { out.push({ signal: e.signal, caption: e.caption, child: true }); });
    });
    return out;
  }

  window.OfficeRoster = function (container, onOpen) {
    var list = document.createElement("ul");
    list.id = "roster";
    list.className = "roster";
    list.setAttribute("aria-label", "Who is in the office");
    container.appendChild(list);
    var rows = {};   // id -> { li, button, name, caption, time, link }

    function create(id) {
      var row = { li: document.createElement("li"), button: document.createElement("button"), link: document.createElement("a") };
      row.li.setAttribute("data-id", id);
      row.button.type = "button";
      ["name", "caption", "time"].forEach(function (part) {
        row[part] = document.createElement("span");
        row[part].className = "roster__" + part;
        row.button.appendChild(row[part]);
      });
      row.link.className = "roster__link";
      row.link.textContent = "Open";
      // Neither is a click "outside" the card office.js has open.
      row.button.addEventListener("click", function (e) { e.stopPropagation(); onOpen(id); });
      row.link.addEventListener("click", function (e) { e.stopPropagation(); });
      row.li.appendChild(row.button);
      return row;
    }
    function fill(row, s, child, caption) {
      row.li.setAttribute("data-state", s.state);
      row.li.classList.toggle("roster__child", child);
      write(row.name, s.name);
      write(row.caption, caption || s.label || s.state);
      write(row.time, s.state !== "idle" && s.since ? since(s.since) : "");
      var safe = !!s.ref && s.ref.charAt(0) === "/" && s.ref.charAt(1) !== "/";
      if (safe) {
        if (row.link.getAttribute("href") !== s.ref) row.link.href = s.ref;
        row.link.setAttribute("aria-label", "Open " + s.name);
        if (!row.link.parentNode) row.li.appendChild(row.link);
      } else if (row.link.parentNode) {
        row.li.removeChild(row.link);
      }
    }

    return {
      /* entries: [{ signal, caption }], every avatar (never a room). */
      update: function (entries) {
        var seen = {}, focused = document.activeElement;
        ordered(entries).forEach(function (item, i) {
          var id = item.signal.avatarId;
          var row = rows[id] || (rows[id] = create(id));
          seen[id] = true;
          fill(row, item.signal, item.child, item.caption);
          if (list.children[i] !== row.li) list.insertBefore(row.li, list.children[i] || null);
        });
        Object.keys(rows).forEach(function (id) {
          if (seen[id]) return;
          rows[id].li.remove();
          delete rows[id];
        });
        // Moving a row to its new place takes the focus off it; give it back.
        if (focused && focused !== document.activeElement && list.contains(focused)) focused.focus();
      }
    };
  };
})();
