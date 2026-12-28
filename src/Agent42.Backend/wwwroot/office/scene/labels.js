/* The text over the 3D scene (ADR 0183): one focusable DOM label per avatar (name, caption, state bubble, speech balloon), team room
   titles and place names. DOM, so the keyboard, screen readers and tests have a handle per avatar. The placing is pure. */

const BUBBLES = { waiting: "?", alert: "!", thinking: "\u2026", reviewing: "\u25CE", done: "\u2713" };
const GAP = 2;

export function priority(a) {
  if (a.state === "waiting") return 5;
  if (a.state === "alert") return 4;
  if (a.speaking) return 3;
  if (a.state === "working" || a.state === "thinking" || a.state === "reviewing") return 2;
  return 1;
}

export function overlaps(a, b) {
  return a.x < b.x + b.w && b.x < a.x + a.w && a.y < b.y + b.h && b.y < a.y + a.h;
}

/* items: { id, x, y (the point the label stands on: bottom centre), w, h, compactH, priority, idle }. Returns id -> { x, y, w, h,
   compact }, no two overlapping: the more important keep their place, the others stack above them, and an idle label that had to
   move drops its caption. */
export function placeLabels(items) {
  const placed = [], out = new Map();
  const order = [...items].sort((a, b) => b.priority - a.priority || b.y - a.y || String(a.id).localeCompare(String(b.id)));
  for (const item of order) {
    const box = { x: item.x - item.w / 2, y: item.y - item.h, w: item.w, h: item.h, compact: false };
    const hit = () => placed.filter((p) => overlaps(box, p));
    let blockers = hit();
    if (blockers.length && item.idle) {
      box.compact = true;
      box.h = item.compactH;
      box.y = item.y - box.h;
      blockers = hit();
    }
    while (blockers.length) {
      box.y = Math.min(...blockers.map((p) => p.y)) - box.h - GAP;
      blockers = hit();
    }
    placed.push(box);
    out.set(item.id, box);
  }
  return out;
}

export function createLabels(mount) {
  const layer = document.createElement("div");
  layer.className = "labels";
  mount.appendChild(layer);
  const avatars = new Map();   // id -> { el, name, cap, bubble, speech, size }
  const rooms = new Map();
  const places = [];
  let sizes = true;            // some label changed and must be measured again

  function span(parent, className) {
    const e = document.createElement("span");
    e.className = className;
    parent.appendChild(e);
    return e;
  }
  function add(id, kind, hue, onPick) {
    const el = document.createElement("div");
    el.className = "av k-" + kind + " c" + hue;
    el.setAttribute("data-id", id);
    el.setAttribute("data-state", "idle");
    el.setAttribute("role", "button");
    el.tabIndex = 0;
    const l = { el, speech: span(el, "av-speech"), bubble: span(el, "av-bubble"), name: span(el, "av-name"), note: span(el, "av-badge"), cap: span(el, "av-label"), size: null };
    l.bubble.setAttribute("aria-hidden", "true");
    el.addEventListener("click", (e) => { e.stopPropagation(); onPick(id, e.clientX, e.clientY); });
    el.addEventListener("keydown", (e) => {
      if (e.key !== "Enter" && e.key !== " ") return;
      e.preventDefault();
      const r = el.getBoundingClientRect();
      onPick(id, r.left + r.width / 2, r.top);
    });
    layer.appendChild(el);
    avatars.set(id, l);
    sizes = true;
  }
  function write(node, value) {
    if (node.textContent === value) return;
    node.textContent = value;
    sizes = true;
  }
  function measure(l) {
    l.el.classList.remove("compact");
    const w = l.el.offsetWidth, h = l.el.offsetHeight;
    l.size = { w, h, compactH: h - (l.cap.textContent ? l.cap.offsetHeight + 1 : 0) };
  }

  return {
    add,
    element: (id) => avatars.get(id)?.el || null,
    name(id, value) { const l = avatars.get(id); if (l) write(l.name, value); },
    badge(id, value) { const l = avatars.get(id); if (l) write(l.note, value || ""); },
    state(id, state, caption) {
      const l = avatars.get(id);
      if (!l) return;
      l.el.setAttribute("data-state", state);
      write(l.bubble, BUBBLES[state] || "");
      write(l.cap, caption || "");
    },
    speech(id, value) { const l = avatars.get(id); if (l) write(l.speech, value || ""); },
    remove(id) { avatars.get(id)?.el.remove(); avatars.delete(id); },
    room(id, name, state, extra) {
      let r = rooms.get(id);
      if (!r) {
        r = document.createElement("div");
        r.className = "room-label";
        r.setAttribute("data-id", id);
        layer.appendChild(r);
        rooms.set(id, r);
      }
      r.textContent = name;
      r.classList.toggle("done", state === "done");
      if (extra) {
        const badge = document.createElement("b");
        badge.textContent = "+" + extra;
        r.appendChild(badge);
      }
    },
    removeRoom(id) { rooms.get(id)?.remove(); rooms.delete(id); },
    place(text) {
      const p = document.createElement("div");
      p.className = "place";
      p.textContent = text;
      layer.appendChild(p);
      places.push(p);
      return p;
    },
    /* at(id) gives the screen point a label stands on, or null when its owner is not shown; info(id) its state. */
    layout(at, info, roomAt, placeAt) {
      const all = sizes;
      sizes = false;
      const items = [];
      avatars.forEach((l, id) => {
        const p = at(id), a = info(id);
        if (!p || !a) return;
        if (all || !l.size || !l.size.w) measure(l);
        items.push({ id, x: p.x, y: p.y, w: l.size.w, h: l.size.h, compactH: l.size.compactH, priority: priority(a), idle: a.state === "idle" });
      });
      const boxes = placeLabels(items);
      boxes.forEach((box, id) => {
        const el = avatars.get(id).el;
        el.classList.toggle("compact", box.compact);
        el.style.transform = "translate(" + Math.round(box.x) + "px," + Math.round(box.y) + "px)";
      });
      const shown = [...boxes.values()];
      const centred = (node, p) => {
        const box = { x: p.x - node.offsetWidth / 2, y: p.y - node.offsetHeight / 2, w: node.offsetWidth, h: node.offsetHeight };
        node.style.transform = "translate(" + Math.round(box.x) + "px," + Math.round(box.y) + "px)";
        return box;
      };
      // Titles of places and rooms give way to the avatars' labels.
      const fadeBehind = (node, p) => {
        const box = centred(node, p);
        node.classList.toggle("behind", shown.some((other) => overlaps(box, other)));
      };
      rooms.forEach((node, id) => { const p = roomAt(id); if (p) fadeBehind(node, p); });
      places.forEach((node, i) => fadeBehind(node, placeAt(i)));
    }
  };
}
