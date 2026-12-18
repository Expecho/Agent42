/* Agent 42 virtual office (ADR 0173): the renderer. The ONLY file that knows how to draw: an isometric office in inline SVG, with
   avatars moved by CSS transitions. office.js owns the stream and the state and talks to this through a small seam, so a later
   renderer can replace this file:
     place(av)              create an avatar at its home (its desk, or a seat in its room)
     moveTo(id, station)    walk it to a station ("desk", "library", "room", "user", "door", ...)
     setState(id, state, label)   the state class, the bubble and the caption
     say(id, text, ms)      a speech balloon over the avatar for ms (null/"" clears it); saying(id) tells whether one is up
     react(id, kind)        a one-off effect: "confetti", "sparkle" or "shake"
     setHeat(id, level)     how busy an agent has been (0..3): its desk glows
     setTimeOfDay(tod)      "day", "dusk" or "night": the window light and a tint over the floor
     coffeeBroken(on)       the coffee machine's out-of-order gag
     remove(id)
     setRoom(room) / removeRoom(id)   fleet team rooms
   It draws no colour of its own: every fill is a class, and office.css maps the classes to the palette variables of themes.css. A classic
   script (window.OfficeScene), like the rest of the page; nothing here is imported by the chat app. */
(function () {
  "use strict";
  var NS = "http://www.w3.org/2000/svg";
  var TW = 64, TH = 32;
  var COLS = 26, DESKS_PER_ROW = 6, ROOM_W = 4.4, ROOM_D = 3.6, MAX_ROOMS = 3, SEATS = 6;
  var SEASON_PARAM = new URLSearchParams(window.location.search).get("season");
  var BUBBLES = { waiting: "?", alert: "!", thinking: "\u2026", reviewing: "\u25CE", done: "\u2713" };

  var STATIONS = {
    library: { gx: 1, gy: 1, w: 3, d: 1.2, h: 30, label: "Library", sx: 2.5, sy: 2.7 },
    cabinets: { gx: 5.5, gy: 1, w: 3, d: 1.2, h: 24, label: "Files", sx: 7, sy: 2.7 },
    studio: { gx: 10, gy: 1, w: 2.4, d: 1.5, h: 14, label: "Studio", sx: 11.2, sy: 3.1 },
    whiteboard: { gx: 13.4, gy: 1, w: 3, d: 0.4, h: 36, label: "Whiteboard", sx: 14.9, sy: 2.2 },
    phone: { gx: 18, gy: 1.2, w: 1, d: 1, h: 32, label: "Outside line", sx: 17.2, sy: 2.4 },
    user: { gx: 16.6, gy: 9.4, w: 2.2, d: 1.4, h: 12, label: "You", sx: 16, sy: 10.6 },
    coffee: { gx: 1, gy: 5, w: 1, d: 1, h: 20, label: "Coffee", sx: 2.5, sy: 5.5 },
    window: { gx: 0, gy: 0, w: 0, d: 0, h: 0, label: "", sx: 9, sy: 4.4, hidden: true },
    lounge: { gx: 0, gy: 0, w: 0, d: 0, h: 0, label: "", sx: 22.5, sy: 6.8, hidden: true },
    meeting: { gx: 17.8, gy: 4.9, w: 1.8, d: 1.2, h: 9, label: "Meeting", sx: 18.7, sy: 6.4 },
    door: { gx: 25.2, gy: 14, w: 0.6, d: 1.6, h: 3, label: "Door", sx: 24.4, sy: 14.8 }
  };
  // Where an idle agent sits or stands in the lounge: sofa, armchairs, the coffee counter, the rug.
  var LOUNGE_SPOTS = [
    { gx: 21.9, gy: 6.1 }, { gx: 22.9, gy: 6.1 }, { gx: 23.9, gy: 6.1 },
    { gx: 21.0, gy: 8.5 }, { gx: 25.0, gy: 8.5 }, { gx: 24.6, gy: 5.0 },
    { gx: 22.4, gy: 8.9 }, { gx: 23.6, gy: 8.9 }
  ];

  function iso(gx, gy) { return { x: (gx - gy) * TW / 2, y: (gx + gy) * TH / 2 }; }
  function el(tag, attrs, parent) {
    var e = document.createElementNS(NS, tag);
    for (var k in attrs) if (Object.prototype.hasOwnProperty.call(attrs, k)) e.setAttribute(k, attrs[k]);
    if (parent) parent.appendChild(e);
    return e;
  }
  function pts(list, lift) {
    return list.map(function (p) { var q = iso(p[0], p[1]); return q.x.toFixed(1) + "," + (q.y - (lift || 0)).toFixed(1); }).join(" ");
  }
  function text(parent, cls, str, gx, gy, lift) {
    var q = iso(gx, gy);
    var t = el("text", { "class": cls, x: q.x.toFixed(1), y: (q.y - (lift || 0)).toFixed(1), "text-anchor": "middle" }, parent);
    t.textContent = str;
    return t;
  }
  /* An isometric box: the base is the tile rectangle, h is its height in pixels. */
  function box(parent, cls, gx, gy, w, d, h) {
    var g = el("g", { "class": cls }, parent);
    el("polygon", { "class": "left", points: pts([[gx, gy + d], [gx + w, gy + d]], 0) + " " + pts([[gx + w, gy + d], [gx, gy + d]], h) }, g);
    el("polygon", { "class": "right", points: pts([[gx + w, gy + d], [gx + w, gy]], 0) + " " + pts([[gx + w, gy], [gx + w, gy + d]], h) }, g);
    el("polygon", { "class": "top", points: pts([[gx, gy], [gx + w, gy], [gx + w, gy + d], [gx, gy + d]], h) }, g);
    return g;
  }
  /* A flat rectangle on the back wall (x1..x2 along the wall, lifted from l1 to l2). */
  function wallRect(parent, cls, x1, x2, l1, l2) {
    var a = iso(x1, 0), b = iso(x2, 0);
    return el("polygon", { "class": cls, points: [[a.x, a.y - l1], [b.x, b.y - l1], [b.x, b.y - l2], [a.x, a.y - l2]].map(function (p) { return p[0].toFixed(1) + "," + p[1].toFixed(1); }).join(" ") }, parent);
  }
  function steam(parent, gx, gy, lift, cls) {
    var q = iso(gx, gy);
    var g = el("g", { "class": cls || "", transform: "translate(" + q.x.toFixed(1) + "," + (q.y - lift).toFixed(1) + ")" }, parent);
    el("path", { "class": "steam", d: "M0,0 q-3,-5 0,-9 q3,-4 0,-8" }, g);
    el("path", { "class": "steam s2", d: "M4,0 q-3,-5 0,-9 q3,-4 0,-8" }, g);
  }
  function mug(parent, gx, gy, lift) {
    var q = iso(gx, gy);
    var g = el("g", { "class": "mug-prop", transform: "translate(" + q.x.toFixed(1) + "," + (q.y - lift).toFixed(1) + ")" }, parent);
    el("rect", { "class": "mug-body", x: -3, y: -5, width: 6, height: 5, rx: 1 }, g);
    el("path", { "class": "mug-handle", d: "M3,-4 q3,0 0,3" }, g);
  }
  function plant(parent, gx, gy, big) {
    var q = iso(gx, gy), k = big ? 1.35 : 1;
    box(parent, "prop plant-pot", gx - 0.25, gy - 0.25, 0.5, 0.5, big ? 11 : 8);
    var g = el("g", { "class": "plant", transform: "translate(" + q.x.toFixed(1) + "," + (q.y - (big ? 11 : 8)).toFixed(1) + ") scale(" + k + ")" }, parent);
    [-58, -30, 0, 30, 58, -15, 16].forEach(function (a, i) {
      el("path", { "class": "leaf l" + (i % 3), d: "M0,0 Q-7,-13 0,-" + (22 + (i % 3) * 5) + " Q7,-13 0,0", transform: "rotate(" + a + ")" }, g);
    });
  }
  function lamp(parent, gx, gy) {
    var q = iso(gx, gy);
    var g = el("g", { "class": "lamp", transform: "translate(" + q.x.toFixed(1) + "," + q.y.toFixed(1) + ")" }, parent);
    el("circle", { "class": "lamp-glow", cx: 0, cy: -52, r: 26 }, g);
    el("ellipse", { "class": "lamp-base", cx: 0, cy: 0, rx: 6, ry: 3 }, g);
    el("line", { "class": "lamp-pole", x1: 0, y1: 0, x2: 0, y2: -46 }, g);
    el("polygon", { "class": "lamp-shade", points: "-9,-44 9,-44 5,-58 -5,-58" }, g);
  }
  /* The back wall: windows, framed pictures and a clock, drawn once behind everything. */
  function drawWall(parent) {
    wallRect(parent, "wall", 0, COLS, 0, 62);
    wallRect(parent, "wall-trim", 0, COLS, 0, 5);
    [3.2, 8.2, 13.2, 18.2].forEach(function (x) {
      wallRect(parent, "win-frame", x - 0.1, x + 2.1, 20, 54);
      wallRect(parent, "win-glass", x, x + 2, 22, 52);
      wallRect(parent, "win-bar", x + 0.97, x + 1.03, 22, 52);
      wallRect(parent, "win-bar", x, x + 2, 36.6, 37.4);
    });
    wallRect(parent, "pic-frame", 21.0, 22.4, 26, 48);
    wallRect(parent, "pic-art a", 21.12, 22.28, 28, 46);
    wallRect(parent, "pic-frame", 23.0, 24.6, 30, 46);
    wallRect(parent, "pic-art b", 23.12, 24.48, 32, 44);
    var c = iso(25.1, 0);
    el("circle", { "class": "clock", cx: c.x.toFixed(1), cy: (c.y - 44).toFixed(1), r: 7 }, parent);
    el("path", { "class": "clock-hand", d: "M" + c.x.toFixed(1) + "," + (c.y - 44).toFixed(1) + " l0,-4.5 M" + c.x.toFixed(1) + "," + (c.y - 44).toFixed(1) + " l3.5,1.5" }, parent);
  }
  /* The lounge: a rug, a sofa, two armchairs, a coffee table with mugs, a coffee counter, a lamp and plants. */
  function drawLounge(parent) {
    var rug = [[20.5, 4.3], [25.6, 4.3], [25.6, 9.6], [20.5, 9.6]];
    el("polygon", { "class": "rug", points: pts(rug) }, parent);
    el("polygon", { "class": "rug-inner", points: pts([[20.9, 4.7], [25.2, 4.7], [25.2, 9.2], [20.9, 9.2]]) }, parent);
    text(parent, "prop-label", "Lounge", 23.05, 9.9, -4);
    box(parent, "prop counter", 24.3, 3.0, 1.4, 0.9, 20);
    box(parent, "prop machine", 24.55, 3.15, 0.5, 0.5, 31);
    steam(parent, 24.8, 3.4, 33, "machine-steam");
    mug(parent, 25.35, 3.35, 20);
    box(parent, "prop sofa", 21.2, 4.5, 3.0, 1.0, 11);
    box(parent, "prop sofa-back", 21.2, 4.5, 3.0, 0.35, 22);
    box(parent, "prop sofa-arm", 21.0, 4.5, 0.25, 1.0, 16);
    box(parent, "prop sofa-arm", 24.2, 4.5, 0.25, 1.0, 16);
    box(parent, "prop armchair", 20.6, 7.7, 0.9, 0.9, 11);
    box(parent, "prop armchair", 24.7, 7.7, 0.9, 0.9, 11);
    box(parent, "prop table", 22.3, 7.1, 1.4, 0.8, 7);
    mug(parent, 22.7, 7.4, 7); steam(parent, 22.7, 7.4, 13);
    mug(parent, 23.3, 7.5, 7);
    box(parent, "prop shelf", 20.3, 3.0, 1.0, 0.5, 36);
    plant(parent, 20.55, 3.7, true);
    plant(parent, 25.6, 6.6, false);
    plant(parent, 20.5, 9.9, false);
    lamp(parent, 20.7, 6.6);
  }
  /* Seasonal decor: a tree in December, pumpkins in October (?season=december|october forces one, for a look). */
  function season() {
    var forced = SEASON_PARAM && SEASON_PARAM.toLowerCase();
    if (forced === "december" || forced === "october" || forced === "none") return forced;
    var m = new Date().getMonth();
    return m === 11 ? "december" : m === 9 ? "october" : "none";
  }
  function drawSeason(parent) {
    var which = season();
    if (which === "december") {
      var q = iso(21.5, 12.4);
      box(parent, "prop tree-pot", 21.25, 12.15, 0.5, 0.5, 5);
      var g = el("g", { "class": "xmas-tree", transform: "translate(" + q.x.toFixed(1) + "," + (q.y - 5).toFixed(1) + ")" }, parent);
      el("polygon", { "class": "tree-a", points: "-17,0 17,0 0,-26" }, g);
      el("polygon", { "class": "tree-a", points: "-14,-17 14,-17 0,-40" }, g);
      el("polygon", { "class": "tree-a", points: "-10,-32 10,-32 0,-54" }, g);
      el("polygon", { "class": "tree-star", points: "0,-62 2,-56 8,-56 3,-52 5,-46 0,-50 -5,-46 -3,-52 -8,-56 -2,-56" }, g);
      [[-8, -8], [7, -12], [-4, -24], [6, -30], [0, -42], [-3, -14], [3, -38]].forEach(function (p, i) {
        el("circle", { "class": "tree-light l" + (i % 3), cx: p[0], cy: p[1], r: 2 }, g);
      });
    } else if (which === "october") {
      [[21.3, 11.8, 1], [22.1, 12.4, 0.8], [20.7, 12.5, 0.7]].forEach(function (p) {
        var c = iso(p[0], p[1]);
        var g = el("g", { "class": "pumpkin", transform: "translate(" + c.x.toFixed(1) + "," + c.y.toFixed(1) + ") scale(" + p[2] + ")" }, parent);
        el("ellipse", { "class": "pumpkin-body", cx: 0, cy: -7, rx: 9, ry: 7 }, g);
        el("path", { "class": "pumpkin-stem", d: "M0,-14 l1,-5" }, g);
        el("path", { "class": "pumpkin-face", d: "M-4,-9 l2,-2 l2,2 M2,-9 l2,-2 l2,2 M-4,-4 q4,3 8,0" }, g);
      });
    }
  }
  function hue(id) {
    var h = 0;
    for (var i = 0; i < id.length; i++) h = (h * 31 + id.charCodeAt(i)) >>> 0;
    return h % 8;
  }

  function OfficeScene(svg) {
    var floorLayer = el("g", { "class": "layer-floor" }, svg);
    var propLayer = el("g", { "class": "layer-props" }, svg);
    var roomLayer = el("g", { "class": "layer-rooms" }, svg);
    var tintLayer = el("g", { "class": "layer-tint", "pointer-events": "none" }, svg);
    var avatarLayer = el("g", { "class": "layer-avatars" }, svg);
    var avatars = {};   // id -> { g, kind, home:{gx,gy}, room, seat, station, hideTimer }
    var rooms = [];     // { id, parent, name, state, gx, gy, g, badge }
    var desks = [];     // avatar ids, in arrival order
    var deskRows = 2;

    function draw() {
      deskRows = Math.max(2, Math.ceil(Math.max(desks.length, 1) / DESKS_PER_ROW));
      var rows = 11 + deskRows * 2.2 + 1;
      while (floorLayer.firstChild) floorLayer.removeChild(floorLayer.firstChild);
      while (propLayer.firstChild) propLayer.removeChild(propLayer.firstChild);
      while (tintLayer.firstChild) tintLayer.removeChild(tintLayer.firstChild);
      el("polygon", { "class": "floor", points: pts([[0, 0], [COLS, 0], [COLS, rows], [0, rows]]) }, floorLayer);
      for (var x = 1; x < COLS; x++) el("polyline", { "class": "grid", points: pts([[x, 0], [x, rows]]) }, floorLayer);
      for (var y = 1; y < rows; y++) el("polyline", { "class": "grid", points: pts([[0, y], [COLS, y]]) }, floorLayer);
      drawWall(floorLayer);
      drawLounge(propLayer);
      drawSeason(propLayer);
      [[0.5, 4], [0.5, 8.4], [19.4, 1.7], [19.2, 9.4], [19.4, 13], [8.8, 9.2]].forEach(function (p) { plant(propLayer, p[0], p[1], p[0] < 1); });
      Object.keys(STATIONS).forEach(function (key) {
        var s = STATIONS[key];
        if (s.hidden) return;
        box(propLayer, "prop st-" + key, s.gx, s.gy, s.w, s.d, s.h);
        text(propLayer, "prop-label", s.label, s.gx + s.w / 2, s.gy + s.d + 0.1, -4);
      });
      desks.forEach(function (id, i) {
        var p = deskPoint(i);
        var dk = box(propLayer, "prop desk heat-" + ((avatars[id] && avatars[id].heat) || 0), p.gx, p.gy, 1.6, 1, 10);
        dk.setAttribute("data-desk", id);
      });
      el("polygon", { "class": "tint", points: pts([[0, 0], [COLS, 0], [COLS, rows], [0, rows]]) }, tintLayer);
      var vb = bounds(rows);
      svg.setAttribute("viewBox", [vb.x, vb.y, vb.w, vb.h].join(" "));
    }
    function bounds(rows) {
      var tl = iso(0, rows), tr = iso(COLS, 0), top = iso(0, 0), bottom = iso(COLS, rows);
      var pad = 60;
      return { x: tl.x - pad, y: top.y - 60 - pad / 2, w: (tr.x - tl.x) + pad * 2, h: (bottom.y - top.y) + 60 + pad };
    }
    function deskPoint(i) { return { gx: 1 + (i % DESKS_PER_ROW) * 2.4, gy: 10 + Math.floor(i / DESKS_PER_ROW) * 2.2 }; }
    function roomPoint(k) { return { gx: 3 + Math.min(k, MAX_ROOMS - 1) * 4.8, gy: 4.8 }; }
    function seatPoint(room, seat) {
      return { gx: room.gx + 0.9 + (seat % 3) * 1.25, gy: room.gy + 1.0 + Math.floor(seat / 3) * 1.2 };
    }
    function freeSlot() {
      for (var k = 0; k < MAX_ROOMS; k++) if (!rooms.some(function (r) { return r.slot === k; })) return k;
      return MAX_ROOMS - 1;
    }
    function findRoom(id) { for (var i = 0; i < rooms.length; i++) if (rooms[i].id === id) return rooms[i]; return null; }
    function roomOf(a) { return findRoom(a.room) || rooms[0] || null; }

    function target(a, station) {
      if (station === "desk" || !station) return a.kind === "fleet" ? seatTarget(a) : { gx: a.home.gx + 0.8, gy: a.home.gy + 1.7 };
      if (station === "room") return seatTarget(a);
      if (station === "lounge") return loungeSpot(a);
      if (station === "review") {
        var r = roomOf(a);
        return r ? { gx: r.gx + ROOM_W / 2, gy: r.gy + ROOM_D - 0.4 } : { gx: 9, gy: 6 };
      }
      var s = STATIONS[station];
      return s ? { gx: s.sx, gy: s.sy } : { gx: a.home.gx + 0.8, gy: a.home.gy + 1.7 };
    }
    function loungeSpot(a) {
      var used = {};
      Object.keys(avatars).forEach(function (id) {
        var o = avatars[id];
        if (o !== a && o.station === "lounge" && o.spot !== undefined) used[o.spot] = true;
      });
      if (a.spot === undefined || used[a.spot]) {
        a.spot = undefined;
        for (var i = 0; i < LOUNGE_SPOTS.length && a.spot === undefined; i++) if (!used[i]) a.spot = i;
      }
      var p = LOUNGE_SPOTS[a.spot === undefined ? hue(a.id) % LOUNGE_SPOTS.length : a.spot];
      return { gx: p.gx + (a.spot === undefined ? Math.random() - 0.5 : 0), gy: p.gy };
    }
    function seatTarget(a) {
      var r = roomOf(a);
      return r ? seatPoint(r, a.seat) : { gx: 9, gy: 6.5 };
    }
    function position(a, pt) {
      var q = iso(pt.gx, pt.gy);
      a.at = pt;
      a.g.style.transform = "translate(" + q.x.toFixed(1) + "px," + q.y.toFixed(1) + "px)";
      a.depth = q.y;
    }
    function sortDepth() {
      var list = Object.keys(avatars).map(function (id) { return avatars[id]; });
      list.sort(function (p, q) { return p.depth - q.depth; });
      list.forEach(function (a) { avatarLayer.appendChild(a.g); });
    }
    function seatFor(room) {
      var used = {};
      Object.keys(avatars).forEach(function (id) { var a = avatars[id]; if (a.kind === "fleet" && a.room === room.id) used[a.seat] = true; });
      for (var s = 0; s < SEATS; s++) if (!used[s]) return s;
      return SEATS;
    }

    function place(av) {
      if (avatars[av.id]) return avatars[av.id];
      var g = el("g", { "class": "av k-" + av.kind + " c" + hue(av.id), "data-id": av.id, "data-state": "idle" }, avatarLayer);
      var inner = el("g", { "class": "av-in" }, g);
      el("ellipse", { "class": "shadow", cx: 0, cy: 0, rx: 13, ry: 6 }, inner);
      el("rect", { "class": "body", x: -9, y: -30, width: 18, height: 26, rx: 8 }, inner);
      el("circle", { "class": "head", cx: 0, cy: -38, r: 8 }, inner);
      heldProps(inner);
      var cup = el("g", { "class": "mug", transform: "translate(11,-18)" }, inner);
      el("rect", { "class": "mug-body", x: -3, y: -5, width: 6, height: 5, rx: 1 }, cup);
      el("path", { "class": "steam", d: "M0,-7 q-2,-4 0,-7" }, cup);
      var bubble = el("g", { "class": "bubble", transform: "translate(0,-58)" }, inner);
      el("circle", { r: 9 }, bubble);
      var glyph = el("text", { y: 4, "text-anchor": "middle" }, bubble);
      var fx = el("g", { "class": "fx", transform: "translate(0,-44)" }, inner);
      var speech = el("g", { "class": "speech", transform: "translate(0,-72)" }, inner);
      var name = el("text", { "class": "av-name", y: 14, "text-anchor": "middle" }, g);
      name.textContent = av.name;
      var cap = el("text", { "class": "av-label", y: 25, "text-anchor": "middle" }, g);
      var a = { id: av.id, g: g, kind: av.kind, glyph: glyph, fx: fx, heat: 0, speech: speech, name: name, cap: cap, room: av.room || null, seat: 0, home: { gx: 1, gy: 10 }, at: null, depth: 0 };
      avatars[av.id] = a;
      if (av.kind === "fleet") {
        var r = roomOf(a);
        if (r) { a.room = r.id; a.seat = seatFor(r); }
        updateBadge(r);
      } else {
        desks.push(av.id);
        a.home = deskPoint(desks.length - 1);
        draw();
      }
      g.style.display = a.kind === "fleet" && a.seat >= SEATS ? "none" : "";
      position(a, target(a, "desk"));
      sortDepth();
      return a;
    }
    // What an agent holds at a station (shown by CSS on data-station): a magnifier at the library, a folder, a brush, a marker, a phone.
    function heldProps(inner) {
      var h = el("g", { "class": "held", transform: "translate(-11,-17)" }, inner);
      var lib = el("g", { "class": "hold hold-library" }, h);
      el("circle", { cx: 0, cy: -3, r: 3.3 }, lib); el("line", { x1: 2.3, y1: -0.6, x2: 5, y2: 2.4 }, lib);
      var cab = el("g", { "class": "hold hold-cabinets" }, h);
      el("rect", { x: -4, y: -5, width: 8, height: 6, rx: 1 }, cab); el("rect", { x: -4, y: -6.6, width: 4, height: 2, rx: 0.8 }, cab);
      var stu = el("g", { "class": "hold hold-studio" }, h);
      el("line", { x1: -1, y1: 2, x2: 3, y2: -6 }, stu); el("circle", { cx: 3.4, cy: -6.6, r: 1.8 }, stu);
      var wb = el("g", { "class": "hold hold-whiteboard" }, h);
      el("rect", { x: -1.5, y: -7, width: 3, height: 9, rx: 1 }, wb);
      var ph = el("g", { "class": "hold hold-phone" }, h);
      el("rect", { x: -2.5, y: -8, width: 5, height: 9, rx: 1.4 }, ph);
      var mt = el("g", { "class": "hold hold-meeting" }, h);
      el("rect", { x: -4, y: -6, width: 8, height: 6, rx: 0.8 }, mt); el("line", { x1: -2.4, y1: -3.6, x2: 2.4, y2: -3.6 }, mt);
    }
    function updateBadge(room) {
      if (!room) return;
      var extra = 0;
      Object.keys(avatars).forEach(function (id) { var a = avatars[id]; if (a.kind === "fleet" && a.room === room.id && a.seat >= SEATS) extra++; });
      room.badge.textContent = extra ? "+" + extra : "";
    }
    function moveTo(id, station) {
      var a = avatars[id];
      if (!a) return;
      clearTimeout(a.hideTimer);
      a.g.classList.remove("gone");
      a.station = station;
      a.g.setAttribute("data-station", station || "desk");
      if (station !== "lounge") a.spot = undefined;
      a.g.classList.toggle("sipping", station === "lounge" || station === "coffee");
      position(a, target(a, station));
      sortDepth();
      if (station === "door") a.hideTimer = setTimeout(function () { a.g.classList.add("gone"); }, 1600);
    }
    function setState(id, state, label) {
      var a = avatars[id];
      if (!a) return;
      if (a.g.getAttribute("data-state") !== state) say(id, "");
      a.g.setAttribute("data-state", state);
      a.glyph.textContent = BUBBLES[state] || "";
      a.cap.textContent = label || "";
    }
    // A speech balloon: a rounded box sized to the text with a tail, drawn in classes only. The text is always one of the page's own
    // fixed phrases (office.js), never agent content.
    function say(id, str, ms) {
      var a = avatars[id];
      if (!a) return;
      clearTimeout(a.sayTimer);
      while (a.speech.firstChild) a.speech.removeChild(a.speech.firstChild);
      a.saying = false;
      a.g.classList.remove("talking");
      if (!str) return;
      var w = Math.round(str.length * 5.7 + 16);
      el("rect", { "class": "speech-box", x: -w / 2, y: -17, width: w, height: 18, rx: 7 }, a.speech);
      el("polygon", { "class": "speech-tail", points: "-4,1 4,1 0,7" }, a.speech);
      var t = el("text", { "class": "speech-text", y: -5, "text-anchor": "middle" }, a.speech);
      t.textContent = str;
      a.saying = true;
      a.g.classList.add("talking");
      a.sayTimer = setTimeout(function () { say(id, ""); }, ms || 4500);
    }
    function setHeat(id, level) {
      var a = avatars[id];
      if (!a || a.heat === level) return;
      a.heat = level;
      var d = propLayer.querySelector('[data-desk="' + id.replace(/"/g, "") + '"]');
      if (d) d.setAttribute("class", "prop desk heat-" + level);
    }
    function react(id, kind) {
      var a = avatars[id];
      if (!a) return;
      if (kind === "shake") {
        a.g.classList.add("shaking");
        setTimeout(function () { a.g.classList.remove("shaking"); }, 700);
        return;
      }
      var n = kind === "confetti" ? 16 : 6;
      for (var i = 0; i < n; i++) {
        var r = el("rect", { "class": "confetti c" + (i % 5), x: -2, y: -2, width: 4, height: 4 }, a.fx);
        var ang = (i / n) * Math.PI * 2 + Math.random() * 0.4, dist = (kind === "confetti" ? 26 : 16) + Math.random() * 14;
        r.style.setProperty("--dx", (Math.cos(ang) * dist).toFixed(1) + "px");
        r.style.setProperty("--dy", (Math.sin(ang) * dist - 12).toFixed(1) + "px");
        (function (node) { setTimeout(function () { if (node.parentNode) node.parentNode.removeChild(node); }, 1700); })(r);
      }
    }
    function setTimeOfDay(tod) { svg.setAttribute("data-tod", tod); }
    function coffeeBroken(on) { propLayer.classList.toggle("broken", !!on); }
    function saying(id) { var a = avatars[id]; return !!(a && a.saying); }
    function rename(id, name) { var a = avatars[id]; if (a) a.name.textContent = name; }
    function remove(id) {
      var a = avatars[id];
      if (!a) return;
      clearTimeout(a.hideTimer);
      clearTimeout(a.sayTimer);
      avatarLayer.removeChild(a.g);
      delete avatars[id];
      var i = desks.indexOf(id);
      if (i >= 0) { desks.splice(i, 1); desks.forEach(function (d, n) { avatars[d].home = deskPoint(n); moveTo(d, avatars[d].station); }); draw(); }
      else if (a.kind === "fleet") updateBadge(findRoom(a.room));
    }
    function setRoom(room) {
      var r = findRoom(room.id);
      if (!r) {
        var k = freeSlot(), p = roomPoint(k);
        r = { id: room.id, slot: k, gx: p.gx, gy: p.gy, g: el("g", { "class": "room", "data-id": room.id }, roomLayer) };
        el("polygon", { "class": "room-floor", points: pts([[p.gx, p.gy], [p.gx + ROOM_W, p.gy], [p.gx + ROOM_W, p.gy + ROOM_D], [p.gx, p.gy + ROOM_D]]) }, r.g);
        box(r.g, "prop review-table", p.gx + ROOM_W / 2 - 0.7, p.gy + ROOM_D - 1.1, 1.4, 0.6, 8);
        r.title = text(r.g, "room-title", room.name, p.gx + ROOM_W / 2, p.gy, 4);
        r.badge = text(r.g, "room-badge", "", p.gx + ROOM_W - 0.3, p.gy + ROOM_D, 4);
        rooms.push(r);
      }
      r.title.textContent = room.name;
      r.g.setAttribute("data-state", room.state);
      return r;
    }
    function removeRoom(id) {
      var i = rooms.findIndex(function (r) { return r.id === id; });
      if (i < 0) return;
      roomLayer.removeChild(rooms[i].g);
      rooms.splice(i, 1);
    }
    function ids() { return Object.keys(avatars); }

    /* The office cat. It is an avatar of kind "pet" (so it sorts by depth and can have a balloon) but never comes from the stream. */
    function makePet() {
      var id = "pet:cat";
      var g = el("g", { "class": "av k-pet", "data-id": id, "data-state": "idle" }, avatarLayer);
      var inner = el("g", { "class": "av-in" }, g);
      el("ellipse", { "class": "shadow", cx: 0, cy: 0, rx: 10, ry: 4 }, inner);
      el("path", { "class": "cat-tail", d: "M-9,-6 q-9,-2 -7,-12" }, inner);
      el("ellipse", { "class": "cat-body", cx: 0, cy: -6, rx: 10, ry: 5.5 }, inner);
      el("circle", { "class": "cat-body", cx: 9, cy: -10, r: 5 }, inner);
      el("polygon", { "class": "cat-body", points: "5.5,-13 6.5,-19 9,-14" }, inner);
      el("polygon", { "class": "cat-body", points: "9.5,-14 12.5,-19 13,-12" }, inner);
      var z = el("text", { "class": "zzz", x: 8, y: -22 }, inner); z.textContent = "z";
      var speech = el("g", { "class": "speech", transform: "translate(6,-34)" }, inner);
      avatars[id] = { id: id, g: g, kind: "pet", speech: speech, home: { gx: 22.4, gy: 5.5 }, at: null, depth: 0, station: "pet" };
      petTo({ gx: 22.4, gy: 5.7 }, true);
    }
    var PET_SPOTS = [{ gx: 22.4, gy: 5.7, sleep: true }, { gx: 23.4, gy: 8.2, sleep: true }, { gx: 24.2, gy: 4.7 }, { gx: 9, gy: 5.6 },
      { gx: 14, gy: 9.2 }, { gx: 18.5, gy: 8 }, { gx: 6, gy: 8.8 }, { gx: 11, gy: 3.6 }, { gx: 2.5, gy: 6.5 }];
    function petTo(spot, quiet) {
      var a = avatars["pet:cat"];
      if (!a) return;
      var left = !a.at || spot.gx < a.at.gx;
      a.g.classList.toggle("sleeping", !!spot.sleep);
      a.g.classList.toggle("flip", left);
      position(a, { gx: spot.gx, gy: spot.gy });
      sortDepth();
      if (!quiet && !spot.sleep && Math.random() < 0.3) { say(a.id, "Meow", 2200); }
    }
    makePet();
    var petReduced = window.matchMedia("(prefers-reduced-motion: reduce)");
    setInterval(function () {
      if (document.hidden || petReduced.matches) return;
      var spot = PET_SPOTS[Math.floor(Math.random() * PET_SPOTS.length)];
      petTo({ gx: spot.gx + (spot.sleep ? 0 : Math.random() - 0.5), gy: spot.gy + (spot.sleep ? 0 : Math.random() - 0.5), sleep: spot.sleep });
    }, 9000);

    draw();
    return { place: place, moveTo: moveTo, setState: setState, rename: rename, say: say, react: react, setHeat: setHeat, setTimeOfDay: setTimeOfDay, coffeeBroken: coffeeBroken, saying: saying, station: function (id) { return avatars[id] ? avatars[id].station : null; }, remove: remove, setRoom: setRoom, removeRoom: removeRoom, ids: ids };
  }

  window.OfficeScene = OfficeScene;
})();
