/* Agent 42 virtual office (ADR 0183): what office.js talks to instead of the renderer. It always exists, keeps the last value of
   everything that was set, and replays it into a renderer attached later (a phone creates it on first show) or drops it (no WebGL:
   the List view). Classic script. */
(function () {
  "use strict";
  window.OfficeSceneProxy = function (mount) {
    var avatars = {};   // id -> { av, name, state, label, station, heat, saying, timer }
    var rooms = {};     // id -> the room as last set
    var tod = "day", logbook = "", broken = false, visible = false, dead = false;
    var renderer = null, pick = null, fallback = null;

    function call(name) {
      if (renderer) renderer[name].apply(null, Array.prototype.slice.call(arguments, 1));
    }
    function fail(reason) {
      if (dead) return;
      dead = true;
      if (renderer) renderer.destroy();
      renderer = null;
      mount.dataset.render = "off";
      if (fallback) fallback(reason);
    }
    function replay(r) {
      Object.keys(rooms).forEach(function (id) { r.setRoom(rooms[id]); });
      Object.keys(avatars).forEach(function (id) {
        var a = avatars[id];
        r.place(a.av);
        r.rename(id, a.name);
        if (a.state) r.setState(id, a.state, a.label);
        if (a.station) r.moveTo(id, a.station, true);
        if (a.heat) r.setHeat(id, a.heat);
        if (a.badge) r.badge(id, a.badge);
        if (a.saying) r.say(id, a.saying, a.until - Date.now());
      });
      r.setTimeOfDay(tod);
      r.setLogbook(logbook);
      r.coffeeBroken(broken);
    }
    function attach() {
      if (renderer || dead) return false;
      var made = null;
      try { made = window.OfficeScene && window.OfficeScene(mount); } catch (e) { console.warn("office: the 3D view failed to start", e); }
      if (!made) { fail(window.OfficeScene ? "webgl" : "load"); return false; }
      renderer = made;
      renderer.onPick(function (id, x, y) { if (pick) pick(id, x, y); });
      renderer.onLost(function () { fail("lost"); });
      replay(renderer);
      return true;
    }

    return {
      /* Shows or hides the view; the first show creates the renderer. Returns true when this call created it. */
      setVisible: function (on) {
        visible = on;
        var created = on && attach();
        if (renderer) renderer.setVisible(on);
        else mount.dataset.render = "off";
        return created;
      },
      onPick: function (cb) { pick = cb; },
      onFallback: function (cb) { fallback = cb; },
      place: function (av) {
        if (!avatars[av.id]) avatars[av.id] = { av: av, name: av.name, state: "", label: "", station: "", heat: 0, saying: "" };
        call("place", av);
      },
      moveTo: function (id, station) { if (avatars[id]) avatars[id].station = station; call("moveTo", id, station); },
      setState: function (id, state, label) {
        var a = avatars[id];
        if (a) {
          if (a.state !== state) a.saying = "";
          a.state = state;
          a.label = label;
        }
        call("setState", id, state, label);
      },
      rename: function (id, name) { if (avatars[id]) avatars[id].name = name; call("rename", id, name); },
      say: function (id, text, ms) {
        var a = avatars[id];
        if (a) {
          clearTimeout(a.timer);
          a.saying = text || "";
          a.until = Date.now() + (ms || 4500);
          if (text) a.timer = setTimeout(function () { a.saying = ""; }, ms || 4500);
        }
        call("say", id, text, ms);
      },
      saying: function (id) { return !!(avatars[id] && avatars[id].saying); },
      station: function (id) { return avatars[id] ? avatars[id].station : null; },
      ids: function () { return Object.keys(avatars); },
      react: function (id, kind) { call("react", id, kind); },
      face: function (a, b) { call("face", a, b); },
      fade: function (id) { call("fade", id); },
      focus: function (ids) { call("focus", ids); },
      screenPoint: function (id) { return renderer ? renderer.screenPoint(id) : null; },
      badge: function (id, text) { if (avatars[id]) avatars[id].badge = text; call("badge", id, text); },
      setHeat: function (id, level) { if (avatars[id]) avatars[id].heat = level; call("setHeat", id, level); },
      setTimeOfDay: function (value) { tod = value; mount.dataset.tod = value; call("setTimeOfDay", value); },
      setLogbook: function (text) { logbook = text; call("setLogbook", text); },
      coffeeBroken: function (on) { broken = on; call("coffeeBroken", on); },
      setRoom: function (room) { rooms[room.id] = room; call("setRoom", room); },
      removeRoom: function (id) { delete rooms[id]; call("removeRoom", id); },
      remove: function (id) {
        if (avatars[id]) clearTimeout(avatars[id].timer);
        delete avatars[id];
        call("remove", id);
      }
    };
  };
})();
