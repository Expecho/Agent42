/* Agent 42 virtual office (ADR 0173): the renderer. The ONLY file that knows how to draw: an isometric office in inline SVG, with
   avatars moved by CSS transitions. office.js owns the stream and the state and talks to this through a small seam, so a later
   renderer can replace this file:
     place(av)              create an avatar at its home (its desk, or a seat in its room)
     moveTo(id, station)    walk it to a station ("desk", "library", "room", "user", "door", ...)
     setState(id, state, label)   the state class, the bubble and the caption
     remove(id)
     setRoom(room) / removeRoom(id)   fleet team rooms
   It draws no colour of its own: every fill is a class, and office.css maps the classes to the palette variables of themes.css. A classic
   script (window.OfficeScene), like the rest of the page; nothing here is imported by the chat app. */
(function () {
  "use strict";
  var NS = "http://www.w3.org/2000/svg";
  var TW = 64, TH = 32;
  var COLS = 20, DESKS_PER_ROW = 6, ROOM_W = 4.4, ROOM_D = 3.6, MAX_ROOMS = 3, SEATS = 6;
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
    door: { gx: 19, gy: 14, w: 0.6, d: 1.6, h: 3, label: "Door", sx: 18.2, sy: 14.8 }
  };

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
  function hue(id) {
    var h = 0;
    for (var i = 0; i < id.length; i++) h = (h * 31 + id.charCodeAt(i)) >>> 0;
    return h % 8;
  }

  function OfficeScene(svg) {
    var floorLayer = el("g", { "class": "layer-floor" }, svg);
    var propLayer = el("g", { "class": "layer-props" }, svg);
    var roomLayer = el("g", { "class": "layer-rooms" }, svg);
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
      el("polygon", { "class": "floor", points: pts([[0, 0], [COLS, 0], [COLS, rows], [0, rows]]) }, floorLayer);
      for (var x = 1; x < COLS; x++) el("polyline", { "class": "grid", points: pts([[x, 0], [x, rows]]) }, floorLayer);
      for (var y = 1; y < rows; y++) el("polyline", { "class": "grid", points: pts([[0, y], [COLS, y]]) }, floorLayer);
      Object.keys(STATIONS).forEach(function (key) {
        var s = STATIONS[key];
        if (s.hidden) return;
        box(propLayer, "prop st-" + key, s.gx, s.gy, s.w, s.d, s.h);
        text(propLayer, "prop-label", s.label, s.gx + s.w / 2, s.gy + s.d + 0.1, -4);
      });
      desks.forEach(function (id, i) {
        var p = deskPoint(i);
        box(propLayer, "prop desk", p.gx, p.gy, 1.6, 1, 10);
      });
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
      if (station === "review") {
        var r = roomOf(a);
        return r ? { gx: r.gx + ROOM_W / 2, gy: r.gy + ROOM_D - 0.4 } : { gx: 9, gy: 6 };
      }
      var s = STATIONS[station];
      return s ? { gx: s.sx, gy: s.sy } : { gx: a.home.gx + 0.8, gy: a.home.gy + 1.7 };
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
      var bubble = el("g", { "class": "bubble", transform: "translate(0,-58)" }, inner);
      el("circle", { r: 9 }, bubble);
      var glyph = el("text", { y: 4, "text-anchor": "middle" }, bubble);
      var name = el("text", { "class": "av-name", y: 14, "text-anchor": "middle" }, g);
      name.textContent = av.name;
      var cap = el("text", { "class": "av-label", y: 25, "text-anchor": "middle" }, g);
      var a = { id: av.id, g: g, kind: av.kind, glyph: glyph, name: name, cap: cap, room: av.room || null, seat: 0, home: { gx: 1, gy: 10 }, at: null, depth: 0 };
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
      position(a, target(a, station));
      sortDepth();
      if (station === "door") a.hideTimer = setTimeout(function () { a.g.classList.add("gone"); }, 1600);
    }
    function setState(id, state, label) {
      var a = avatars[id];
      if (!a) return;
      a.g.setAttribute("data-state", state);
      a.glyph.textContent = BUBBLES[state] || "";
      a.cap.textContent = label || "";
    }
    function rename(id, name) { var a = avatars[id]; if (a) a.name.textContent = name; }
    function remove(id) {
      var a = avatars[id];
      if (!a) return;
      clearTimeout(a.hideTimer);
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

    draw();
    return { place: place, moveTo: moveTo, setState: setState, rename: rename, remove: remove, setRoom: setRoom, removeRoom: removeRoom, ids: ids };
  }

  window.OfficeScene = OfficeScene;
})();
