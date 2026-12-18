/* Agent 42 virtual office (ADR 0173): the stream and the state. A read-only live view: it opens /api/office/stream, keeps one model
   per avatar and tells office-scene.js what to draw. The server maps every event to a state and a station (and never puts content in a
   label), so this file only places things. Classic script, like /canvas/ and /fleet/. */
(function () {
  "use strict";
  var WATCHDOG_MS = 45000;      // the server pings every 15 s; three missed pings means the socket is dead
  var RETRY_MS = 3000;
  var WANDER_MS = 6000;
  var FLEET_FADE_MS = 4000;
  var STALE_WORK_MS = 3 * 60000;   // a working avatar nobody has heard from for this long is shown idle again
  var STALE_ALERT_MS = 10 * 60000; // an alert clears on its own after this long (the server does the same on a snapshot)

  var scene = window.OfficeScene(document.getElementById("scene"));
  var conn = document.getElementById("conn");
  var banner = document.getElementById("signInBanner");
  var live = document.getElementById("live");
  var empty = document.getElementById("empty");
  var listBody = document.getElementById("listBody");
  var listView = document.getElementById("listView");
  var stage = document.getElementById("stage");
  var viewScene = document.getElementById("viewScene");
  var viewList = document.getElementById("viewList");
  var reduced = window.matchMedia("(prefers-reduced-motion: reduce)");

  var model = {};        // id -> the last signal of that avatar
  var heard = {};        // id -> when it was last heard from
  var rooms = {};        // id -> the last signal of that room
  var wander = {};       // id -> a counter, so an older walk home never cuts a newer wander short
  var seq = 0;
  var source = null, watchdog = null, retry = null, failures = 0, listDirty = false;

  function setConn(on) {
    conn.className = "conn " + (on ? "on" : "off");
    conn.title = on ? "Live" : "Not connected";
  }

  /* ---- applying state ---- */
  function applyAvatar(sig, announce) {
    var before = model[sig.avatarId];
    model[sig.avatarId] = sig;
    heard[sig.avatarId] = Date.now();
    if (sig.endsGroup) endGroup(sig.group);
    if (sig.avatarKind === "room") return applyRoom(sig);
    scene.place({ id: sig.avatarId, kind: sig.avatarKind, name: sig.name, room: sig.parentRoom });
    scene.rename(sig.avatarId, sig.name);
    scene.setState(sig.avatarId, sig.state, sig.label);
    scene.moveTo(sig.avatarId, sig.station);
    if (announce && (!before || before.state !== sig.state)) announceChange(sig);
    if (sig.avatarKind === "fleet" && sig.state === "done") fadeOut(sig.avatarId);
    markList();
  }
  function applyRoom(sig) {
    rooms[sig.avatarId] = sig;
    scene.setRoom({ id: sig.avatarId, name: sig.name, state: sig.state });
    markList();
  }
  function fadeOut(id) {
    var node = document.querySelector('.av[data-id="' + id.replace(/"/g, "") + '"]');
    if (node) node.classList.add("fading");
    setTimeout(function () { if (model[id] && model[id].state === "done") drop(id); }, FLEET_FADE_MS);
  }
  function drop(id) { delete model[id]; scene.remove(id); markList(); }
  function endGroup(group) {
    if (!group) return;
    setTimeout(function () {
      Object.keys(model).forEach(function (id) { if (model[id].group === group) drop(id); });
      Object.keys(rooms).forEach(function (id) { if (rooms[id].group === group) { delete rooms[id]; scene.removeRoom(id); } });
      markList();
    }, FLEET_FADE_MS);
  }
  function announceChange(sig) {
    if (sig.state === "waiting") live.textContent = sig.name + " is waiting for you";
    else if (sig.state === "alert") live.textContent = sig.name + ": " + (sig.label || "needs attention");
  }

  function applySnapshot(snap) {
    seq = snap.seq;
    var next = {};
    // Rooms first, so a fleet avatar finds its room when it is placed.
    snap.avatars.filter(function (a) { return a.avatarKind === "room"; }).forEach(function (a) { next[a.avatarId] = true; applyRoom(a); });
    snap.avatars.filter(function (a) { return a.avatarKind !== "room"; }).forEach(function (a) { next[a.avatarId] = true; applyAvatar(a, false); });
    Object.keys(model).forEach(function (id) { if (!next[id] && model[id].avatarKind !== "room") drop(id); });
    Object.keys(rooms).forEach(function (id) { if (!next[id]) { delete rooms[id]; scene.removeRoom(id); } });
    empty.hidden = snap.avatars.length > 0;
    markList();
  }
  function applySignal(sig) {
    if (sig.seq <= seq) return;
    seq = sig.seq;
    empty.hidden = true;
    applyAvatar(sig, true);
  }

  /* ---- the stream ---- */
  function arm() {
    clearTimeout(watchdog);
    watchdog = setTimeout(function () { reconnect(); }, WATCHDOG_MS);
  }
  function parse(e) { try { return JSON.parse(e.data); } catch (err) { return null; } }
  function connect() {
    clearTimeout(retry);
    if (source) source.close();
    source = new EventSource("/api/office/stream");
    source.onopen = function () { failures = 0; banner.hidden = true; setConn(true); arm(); };
    source.addEventListener("snapshot", function (e) { var d = parse(e); if (d) { applySnapshot(d); arm(); } });
    source.addEventListener("signal", function (e) { var d = parse(e); if (d) { applySignal(d); arm(); } });
    source.addEventListener("ping", arm);
    source.addEventListener("resnapshot", reconnect);
    source.onerror = function () {
      setConn(false);
      if (source.readyState === 2) { failures++; if (failures >= 2) banner.hidden = false; retry = setTimeout(connect, RETRY_MS); }
    };
  }
  function reconnect() { setConn(false); connect(); }

  /* ---- the list view: the same state as a table (screen readers, small screens) ---- */
  function markList() {
    if (listDirty) return;
    listDirty = true;
    requestAnimationFrame(renderList);
  }
  function renderList() {
    listDirty = false;
    var rows = Object.keys(model).map(function (id) { return model[id]; }).filter(function (s) { return s.avatarKind !== "room"; });
    rows.sort(function (a, b) { return a.name.localeCompare(b.name); });
    listBody.textContent = "";
    rows.forEach(function (s) {
      var tr = document.createElement("tr");
      tr.setAttribute("data-state", s.state);
      tr.setAttribute("data-id", s.avatarId);
      var name = document.createElement("td");
      name.textContent = s.name;
      var kind = document.createElement("td");
      kind.textContent = s.avatarKind;
      var st = document.createElement("td");
      st.textContent = s.state;
      var label = document.createElement("td");
      label.textContent = s.label || "";
      var link = document.createElement("td");
      // Same-origin links built from ids only (the server's Ref); anything else is not rendered as a link.
      if (s.ref && s.ref.charAt(0) === "/" && s.ref.charAt(1) !== "/") {
        var a = document.createElement("a");
        a.href = s.ref;
        a.textContent = "Open";
        a.setAttribute("aria-label", "Open " + s.name);
        link.appendChild(a);
      }
      [name, kind, st, label, link].forEach(function (td) { tr.appendChild(td); });
      listBody.appendChild(tr);
    });
  }
  function showList(on) {
    listView.hidden = !on;
    document.getElementById("scene").parentNode.hidden = on;
    viewList.setAttribute("aria-pressed", String(on));
    viewScene.setAttribute("aria-pressed", String(!on));
    if (on) renderList();
  }
  viewList.addEventListener("click", function () { showList(true); });
  viewScene.addEventListener("click", function () { showList(false); });
  showList(window.matchMedia("(max-width: 640px)").matches);

  /* ---- an avatar clicked in the scene opens what it is doing (a same-origin link from ids) ---- */
  document.getElementById("scene").addEventListener("click", function (e) {
    var node = e.target.closest ? e.target.closest(".av") : null;
    var sig = node && model[node.getAttribute("data-id")];
    if (sig && sig.ref && sig.ref.charAt(0) === "/" && sig.ref.charAt(1) !== "/") window.location.href = sig.ref;
  });

  /* ---- no signal for a while: back to idle (client-side only; the server keeps the last state it was told) ---- */
  setInterval(function () {
    var now = Date.now();
    Object.keys(model).forEach(function (id) {
      var s = model[id];
      if (s.avatarKind !== "stored" && s.avatarKind !== "canvas") return;
      var age = now - (heard[id] || now);
      var stale = ((s.state === "working" || s.state === "thinking") && age > STALE_WORK_MS) || (s.state === "alert" && age > STALE_ALERT_MS);
      if (!stale) return;
      model[id] = Object.assign({}, s, { state: "idle", station: "desk", label: "" });
      scene.setState(id, "idle", "");
      scene.moveTo(id, "desk");
      markList();
    });
  }, 30000);

  /* ---- idle behaviour: client-side only, random, never on reduced motion, paused in a hidden tab ---- */
  setInterval(function () {
    if (document.hidden || reduced.matches) return;
    var idle = Object.keys(model).filter(function (id) {
      var s = model[id];
      return s.state === "idle" && (s.avatarKind === "stored" || s.avatarKind === "canvas");
    });
    if (!idle.length) return;
    var id = idle[Math.floor(Math.random() * idle.length)];
    // Mostly to the lounge, to stay a while with a coffee; sometimes a quick stop at the coffee corner or the window.
    var r = Math.random(), spot = r < 0.65 ? "lounge" : r < 0.85 ? "coffee" : "window";
    var token = (wander[id] = (wander[id] || 0) + 1);
    scene.moveTo(id, spot);
    setTimeout(function () {
      if (wander[id] === token && model[id] && model[id].state === "idle") scene.moveTo(id, "desk");
    }, spot === "lounge" ? 24000 : 6000);
  }, WANDER_MS);
  document.addEventListener("visibilitychange", function () { stage.classList.toggle("paused", document.hidden); });

  setConn(false);
  connect();
})();
