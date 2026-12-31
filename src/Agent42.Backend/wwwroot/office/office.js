/* Agent 42 virtual office (ADR 0173): the stream and the state. A read-only live view: it opens /api/office/stream, keeps one model
   per avatar and tells the scene (through scene-proxy.js, ADR 0183) what to show. The server maps every event to a state and a
   station (and never puts content in a label), so this file only places things. Classic script, like /canvas/ and /fleet/. */
(function () {
  "use strict";
  var WATCHDOG_MS = 45000;      // the server pings every 15 s; three missed pings means the socket is dead
  var RETRY_MS = 3000;
  var WANDER_MS = 6000;
  var FLEET_FADE_MS = 4000;
  var STALE_WORK_MS = 3 * 60000;   // a working avatar nobody has heard from for this long is shown idle again
  var STALE_ALERT_MS = 10 * 60000; // an alert clears on its own after this long (the server does the same on a snapshot)
  var ACTOR_IDLE_MS = 11 * 60000;  // a canvas sub-actor nobody has heard from leaves (a minute past the server's purge, which sends no signal)
  // A client session (ADR 0184) sends nothing while a long build runs, and the server's purge sends no signal: the same rules here.
  var SESSION_THINKING_MS = 10 * 60000;
  var SESSION_WORKING_MS = 30 * 60000;
  var SESSION_IDLE_MS = 30 * 60000;   // an idle session leaves this long after it went idle
  var SESSION_WAIT_MS = 2 * 3600000;  // and one nobody answered after this long
  var CHANNEL_IDLE_MS = 10 * 60000;   // a channel leaves this long after it settled
  var CHANNEL_WORK_MS = 60 * 60000;   // a reminder or agent-run sends nothing while it works, so it is not settled early
  var STAFF = { stored: true, canvas: true, "canvas-actor": true, session: true, channel: true }; // avatars that idle at a desk, wander and make small talk
  var KINDS = { stored: "Agent", fleet: "Fleet agent", canvas: "Canvas agent", "canvas-actor": "Canvas helper", session: "Client session", channel: "Channel", background: "Background run" };
  var CLIENTS = { "claude-code": "Claude Code", codex: "Codex", cursor: "Cursor", copilot: "Copilot", gemini: "Gemini", other: "Other client" };
  function kindName(s) {
    var kind = KINDS[s.avatarKind] || s.avatarKind;
    return s.client ? kind + " (" + (CLIENTS[s.client] || CLIENTS.other) + ")" : kind;
  }
  function helpers(s) { return s.children ? "+" + s.children : ""; }

  var scene = window.OfficeSceneProxy(document.getElementById("scene"));
  window.officeScene = scene; // for the e2e tests: where a character stands on screen
  var conn = document.getElementById("conn");
  var banner = document.getElementById("signInBanner");
  var live = document.getElementById("live");
  var empty = document.getElementById("empty");
  var listBody = document.getElementById("listBody");
  var listView = document.getElementById("listView");
  var stage = document.getElementById("stage");
  var viewScene = document.getElementById("viewScene");
  var viewList = document.getElementById("viewList");

  // The sidebar is a flyout drawer on a narrow screen, like /fleet/ and /canvas/ (shell.css .nav-open).
  var menuBtn = document.getElementById("menuBtn");
  var navBackdrop = document.getElementById("navBackdrop");
  function setNav(open) {
    document.body.classList.toggle("nav-open", open);
    navBackdrop.hidden = !open;
    menuBtn.setAttribute("aria-expanded", String(open));
  }
  menuBtn.addEventListener("click", function () { setNav(!document.body.classList.contains("nav-open")); });
  navBackdrop.addEventListener("click", function () { setNav(false); });
  var reduced = window.matchMedia("(prefers-reduced-motion: reduce)");

  var model = {};        // id -> the last signal of that avatar
  var heard = {};        // id -> when it was last heard from
  var rooms = {};        // id -> the last signal of that room
  var wander = {};       // id -> a counter, so an older walk home never cuts a newer wander short
  var turns = {};        // id -> how many times it started working since this page opened (the desk glow and the card)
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
    scene.badge(sig.avatarId, helpers(sig));
    scene.setState(sig.avatarId, sig.state, sig.label);
    scene.moveTo(sig.avatarId, sig.station);
    if (announce && (!before || before.state !== sig.state)) announceChange(sig);
    if (announce && before && before.state !== sig.state) react(sig, before);
    if ((sig.avatarKind === "fleet" || sig.avatarKind === "session" || sig.avatarKind === "canvas-actor") && sig.state === "done") fadeOut(sig.avatarId);
    markList();
  }
  var BUSY = { working: true, thinking: true, reviewing: true };
  /* One-off effects on a state change, and the desk glow: confetti when a fleet agent finishes, a sparkle when a turn ends, a shake on a failure. */
  function react(sig, before) {
    var id = sig.avatarId;
    if (!BUSY[before.state] && BUSY[sig.state]) {
      turns[id] = (turns[id] || 0) + 1;
      scene.setHeat(id, turns[id] >= 6 ? 3 : turns[id] >= 3 ? 2 : 1);
    }
    if (reduced.matches) return;
    if (sig.state === "alert") scene.react(id, "shake");
    else if (sig.state === "done" && sig.avatarKind !== "session") { scene.react(id, "confetti"); scene.say(id, "Done! \uD83C\uDF89", 3500); }
    else if (BUSY[before.state] && sig.state === "idle") { scene.react(id, "sparkle"); scene.say(id, pick(DONE_TALK), 3000); }
  }
  function applyRoom(sig) {
    rooms[sig.avatarId] = sig;
    scene.setRoom({ id: sig.avatarId, name: sig.name, state: sig.state });
    markList();
  }
  function fadeOut(id) {
    scene.fade(id);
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
  function everyone() {
    return Object.keys(model).map(function (id) { return model[id]; }).filter(function (s) { return s.avatarKind !== "room"; });
  }
  function updateRoster() {
    roster.update(everyone().map(function (s) {
      var note = [s.client && (CLIENTS[s.client] || CLIENTS.other), s.label || s.state, helpers(s) && helpers(s) + " subagents"];
      return { signal: s, caption: note.filter(Boolean).join(" · ") };
    }));
  }
  function renderList() {
    listDirty = false;
    var rows = everyone();
    updateRoster();
    rows.sort(function (a, b) { return a.name.localeCompare(b.name); });
    listBody.textContent = "";
    rows.forEach(function (s) {
      var tr = document.createElement("tr");
      tr.setAttribute("data-state", s.state);
      tr.setAttribute("data-id", s.avatarId);
      var name = document.createElement("td");
      name.textContent = s.name;
      var kind = document.createElement("td");
      kind.textContent = kindName(s);
      var st = document.createElement("td");
      st.textContent = s.state;
      var label = document.createElement("td");
      label.textContent = [s.label, helpers(s) && helpers(s) + " subagents"].filter(Boolean).join(" · ");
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
  /* ---- the roster: a click turns the camera to the agent and opens its card ---- */
  var roster = window.OfficeRoster(document.querySelector("#sidebar .sb-scroll"), function (id) {
    if (!model[id]) return;
    setNav(false);
    scene.focus(id);
    var box = stage.getBoundingClientRect(); // the camera centres the agent, so the card goes beside the middle
    showCard(model[id], box.left + box.width / 2, box.top + box.height / 2);
  });
  // Under the roster, and the third view (ADR 0185).
  var logbook = window.OfficeLogbook({
    view: document.getElementById("logbookView"),
    sidebar: document.querySelector("#sidebar .sb-scroll"),
    open: function (entryId) { setNav(false); showView("logbook", entryId); },
    onCount: function (text) { scene.setLogbook(text); }
  });

  // The "how long" column ticks. Only the roster: rebuilding the List table would take the focus off its links.
  setInterval(function () { if (!document.hidden) updateRoster(); }, 15000);

  var view = null;
  var VIEWS = {
    scene: { button: viewScene, panel: document.getElementById("sceneWrap") },
    list: { button: viewList, panel: listView },
    logbook: { button: document.getElementById("viewLogbook"), panel: document.getElementById("logbookView") }
  };
  function showView(name, entryId) {
    var before = view;
    view = name;
    stage.setAttribute("data-view", name);
    Object.keys(VIEWS).forEach(function (key) {
      VIEWS[key].panel.hidden = key !== name;
      VIEWS[key].button.setAttribute("aria-pressed", String(key === name));
    });
    hideCard();
    if (name === "list") renderList();
    if (name === "logbook") logbook.enter(entryId || null);
    else if (before === "logbook") logbook.leave();
    // The logbook can be linked to; the other two are a preference of the moment.
    var query = new URLSearchParams(window.location.search);
    ["view", "log"].forEach(function (key) { query.delete(key); });
    if (name === "logbook") query.set("view", name);
    if (name === "logbook" && entryId) query.set("log", entryId);
    history.replaceState(null, "", window.location.pathname + (String(query) ? "?" + query : ""));
    // A renderer created only now (a phone starts on the list) frames whoever is busy.
    if (scene.setVisible(name === "scene") && window.matchMedia("(max-width: 640px)").matches) {
      scene.focus(Object.keys(model).filter(function (id) { return model[id].state !== "idle" && model[id].avatarKind !== "room"; }));
    }
  }
  // No WebGL, a module that did not load, or a lost context: the List view is the office then. The stream carries on.
  var WHY = { webgl: "this browser can't run WebGL", load: "it did not load", lost: "the graphics context was lost" };
  scene.onFallback(function (reason) {
    viewScene.disabled = true;
    viewScene.title = "The 3D office is unavailable";
    var note = document.getElementById("sceneNote");
    note.textContent = "The 3D office is unavailable: " + WHY[reason] + ". Showing the list instead.";
    note.hidden = false;
    if (view !== "logbook") showView("list");
  });
  Object.keys(VIEWS).forEach(function (name) { VIEWS[name].button.addEventListener("click", function () { showView(name); }); });

  /* ---- an avatar clicked in the scene opens a small card: what it is doing, how busy it has been, and a same-origin link from ids ---- */
  var card = document.getElementById("card");
  function ago(ms) {
    var s = Math.max(0, Math.round(ms / 1000));
    return s < 60 ? s + " s ago" : s < 3600 ? Math.round(s / 60) + " min ago" : Math.round(s / 3600) + " h ago";
  }
  function row(dl, k, v) {
    var dt = document.createElement("dt"), dd = document.createElement("dd");
    dt.textContent = k; dd.textContent = v;
    dl.appendChild(dt); dl.appendChild(dd);
  }
  function hideCard() { card.hidden = true; }
  function showCard(sig, x, y) {
    card.textContent = "";
    var title = document.createElement("strong");
    title.textContent = sig.name;
    var dl = document.createElement("dl");
    row(dl, "Kind", kindName(sig));
    row(dl, "State", sig.state);
    if (sig.label) row(dl, "Doing", sig.label);
    if (sig.children) row(dl, "Subagents", String(sig.children));
    row(dl, "Last heard", ago(Date.now() - (heard[sig.avatarId] || Date.now())));
    row(dl, "Busy since you opened this page", (turns[sig.avatarId] || 0) + (turns[sig.avatarId] === 1 ? " turn" : " turns"));
    card.appendChild(title);
    card.appendChild(dl);
    if (sig.ref && sig.ref.charAt(0) === "/" && sig.ref.charAt(1) !== "/") {
      var a = document.createElement("a");
      a.href = sig.ref;
      a.textContent = "Open";
      card.appendChild(a);
    }
    var box = stage.getBoundingClientRect();
    card.hidden = false;
    card.style.left = Math.max(4, Math.min(x - box.left + stage.scrollLeft + 12, stage.scrollLeft + box.width - card.offsetWidth - 8)) + "px";
    card.style.top = Math.max(4, Math.min(y - box.top + stage.scrollTop + 12, stage.scrollTop + box.height - card.offsetHeight - 8)) + "px";
  }
  scene.onPick(function (id, x, y) {
    if (id === "pet:cat") { scene.say(id, "Purr\u2026", 2500); hideCard(); return; }
    if (id === "furniture:logbook") { showView("logbook"); return; }
    if (model[id]) showCard(model[id], x, y); else hideCard();
  });
  // A click that picked a character stops at the scene, so everything that gets here and is outside the card closes it.
  document.addEventListener("click", function (e) { if (!card.hidden && !card.contains(e.target)) hideCard(); });
  document.addEventListener("keydown", function (e) { if (e.key === "Escape") hideCard(); });

  /* ---- no signal for a while: back to idle (client-side only; the server keeps the last state it was told) ---- */
  function staleAfter(s) {
    if (s.state === "alert") return STALE_ALERT_MS;
    if (s.avatarKind === "channel") return s.state === "working" || s.state === "thinking" ? CHANNEL_WORK_MS : Infinity;
    if (s.avatarKind === "session") return s.state === "thinking" ? SESSION_THINKING_MS : s.state === "working" ? SESSION_WORKING_MS : Infinity;
    return s.state === "working" || s.state === "thinking" ? STALE_WORK_MS : Infinity;
  }
  function gone(s, age) {
    if (s.avatarKind === "canvas-actor" && s.state !== "waiting" && age > ACTOR_IDLE_MS) return true;
    if (s.avatarKind === "channel") return (s.state === "idle" || s.state === "alert") && age > CHANNEL_IDLE_MS;
    if (s.avatarKind !== "session") return false;
    return (s.state === "idle" && age > SESSION_IDLE_MS) || (s.state === "waiting" && age > SESSION_WAIT_MS);
  }
  setInterval(function () {
    var now = Date.now();
    Object.keys(model).forEach(function (id) {
      var s = model[id];
      if (!STAFF[s.avatarKind]) return;
      var age = now - (heard[id] || now);
      if (gone(s, age)) { drop(id); return; }
      if (age <= staleAfter(s)) return;
      model[id] = Object.assign({}, s, { state: "idle", station: "desk", label: "", children: 0 });
      // A session's or channel's idle clock starts when it settles, so it leaves a while after that and not at once.
      if (s.avatarKind === "session" || s.avatarKind === "channel") heard[id] = now;
      scene.badge(id, "");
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
      return s.state === "idle" && STAFF[s.avatarKind];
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
  /* ---- speech balloons: client-side flavour, fixed phrases only (no agent content ever reaches a balloon, ADR 0013/0173) ---- */
  var WORK_TALK = {
    meeting: ["Calling a colleague", "Got a minute?", "Let's sync up"],
    desk: ["Typing away\u2026", "On it!", "Almost there\u2026", "Let me think\u2026", "Crunching\u2026"],
    library: ["Looking this up\u2026", "Checking the books", "Hmm, where was that?"],
    cabinets: ["Digging through files", "Found a folder!", "Filing this away"],
    studio: ["Painting something\u2026", "Needs more blue", "Nearly a masterpiece"],
    whiteboard: ["Sketching a plan", "Boxes and arrows!", "That could work"],
    phone: ["Calling out\u2026", "Hello? Anyone?", "Hold the line\u2026"],
    room: ["Team's on it", "Brainstorming\u2026", "Good point!"],
    review: ["Checking the work", "Looks fine\u2026", "One more look"]
  };
  var DONE_TALK = ["All done!", "Nailed it", "That went well", "Next!", "Phew"];
  var IDLE_TALK = ["Coffee machine acting up again\u2026", "Where did the cat go?", "Mmm, coffee \u2615", "Nice weather today", "Did the build pass?", "What a quiet day", "I should tidy my desk",
    "Is it Friday yet?", "That plant needs water", "Was that a bug\u2026?", "Time for a stretch", "*hums a tune*",
    "Heh, good one \uD83D\uDE04", "Remember that joke?", "Daydreaming\u2026", "Anyone for a biscuit?"];
  var SMALL_TALK = [
    ["Nice coffee, right?", "Best in the building"],
    ["Heard a good joke today", "Tell me, tell me!"],
    ["Busy morning?", "Not really, you?"],
    ["Did you see the sunset?", "Gorgeous, wasn't it"],
    ["Tabs or spaces?", "Let's not start that"],
    ["Think it will rain?", "Never in here"],
    ["Another coffee?", "Always"]
  ];
  var pick = function (list) { return list[Math.floor(Math.random() * list.length)]; };
  setInterval(function () {
    if (document.hidden) return;
    var idleHere = [];
    Object.keys(model).forEach(function (id) {
      var s = model[id];
      if (s.avatarKind === "room" || scene.saying(id)) return;
      if (s.state === "working" || s.state === "thinking" || s.state === "reviewing") {
        if (Math.random() < 0.22) scene.say(id, pick(WORK_TALK[s.station] || WORK_TALK.desk), 4200);
      } else if (s.state === "idle" && STAFF[s.avatarKind]) {
        idleHere.push(id);
      }
    });
    // Small talk: two idle agents standing in the lounge answer each other; otherwise a lone one muses to itself.
    var lounge = idleHere.filter(function (id) { return scene.station && scene.station(id) === "lounge"; });
    if (lounge.length >= 2 && Math.random() < 0.3) {
      var i = Math.floor(Math.random() * lounge.length), j = (i + 1 + Math.floor(Math.random() * (lounge.length - 1))) % lounge.length;
      var chat = pick(SMALL_TALK), a = lounge[i], b = lounge[j];
      scene.face(a, b);
      scene.say(a, chat[0], 3600);
      setTimeout(function () { if (model[b] && model[b].state === "idle") scene.say(b, chat[1], 3600); }, 3800);
    } else if (idleHere.length && Math.random() < 0.3) {
      scene.say(pick(idleHere), pick(IDLE_TALK), 4200);
    }
  }, 4000);
  /* ---- the light follows the viewer's clock; the coffee machine now and then breaks; someone notices the cat ---- */
  function timeOfDay() {
    var h = new Date().getHours(), forced = new URLSearchParams(window.location.search).get("tod");
    if (forced === "day" || forced === "dusk" || forced === "night") return forced;
    return h >= 8 && h < 17 ? "day" : (h >= 17 && h < 21) || (h >= 6 && h < 8) ? "dusk" : "night";
  }
  scene.setTimeOfDay(timeOfDay());
  setInterval(function () { scene.setTimeOfDay(timeOfDay()); }, 60000);
  var coffeeTimer = null;
  setInterval(function () {
    if (document.hidden || coffeeTimer || Math.random() > 0.06) return;
    var idle = Object.keys(model).filter(function (id) { return model[id].state === "idle" && !scene.saying(id) && model[id].avatarKind !== "room"; });
    if (!idle.length) return;
    var who = pick(idle);
    scene.coffeeBroken(true);
    scene.say(who, "The coffee machine broke!", 4500);
    coffeeTimer = setTimeout(function () {
      scene.coffeeBroken(false);
      coffeeTimer = null;
      if (model[who]) scene.say(who, "Fixed it. Coffee!", 3500);
    }, 25000);
  }, 5000);
  setInterval(function () {
    if (document.hidden || Math.random() > 0.08) return;
    var idle = Object.keys(model).filter(function (id) { return model[id].state === "idle" && !scene.saying(id) && model[id].avatarKind !== "room"; });
    if (idle.length) scene.say(pick(idle), pick(["Aww, the cat! \uD83D\uDC08", "Who's a good kitty?", "Look, it's asleep"]), 3500);
  }, 7000);
  document.addEventListener("visibilitychange", function () { stage.classList.toggle("paused", document.hidden); });

  var asked = new URLSearchParams(window.location.search);
  if (asked.get("view") === "logbook") showView("logbook", asked.get("log"));
  else showView(viewScene.disabled || window.matchMedia("(max-width: 640px)").matches ? "list" : "scene");

  setConn(false);
  connect();
})();
