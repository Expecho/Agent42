/* The office's furniture, built from primitives (ADR 0183). No colour literals: every colour comes from the kit, which reads the
   --office-* variables of office.css. Positions come from layout.js, so what is drawn is what is walked around. */
import {
  Group, Mesh, BoxGeometry, CylinderGeometry, SphereGeometry, ConeGeometry, IcosahedronGeometry, MeshStandardMaterial, Color, SRGBColorSpace
} from "../vendor/three-0.188.0.bundle.min.js";
import { FURNITURE, PLANTS, LAMPS, DOOR_POSTS, SEATS, room as roomAt, seat as seatAt } from "./layout.js";

/* Meshes, colours and disposal. Every mesh owns its geometry and material, so removing a group can dispose all of it. */
export function createKit(host) {
  const probe = document.createElement("span");
  probe.style.display = "none";
  host.appendChild(probe);
  const paint = document.createElement("canvas").getContext("2d", { willReadFrequently: true });
  const cache = {};
  function colour(name) {
    if (!cache[name]) {
      // Let the browser resolve var(), color-mix() and hsl(), then read the pixel back: any CSS colour, no parsing.
      probe.style.color = "var(--office-" + name + ")";
      paint.clearRect(0, 0, 1, 1);
      paint.fillStyle = getComputedStyle(probe).color;
      paint.fillRect(0, 0, 1, 1);
      const d = paint.getImageData(0, 0, 1, 1).data;
      cache[name] = new Color().setRGB(d[0] / 255, d[1] / 255, d[2] / 255, SRGBColorSpace);
    }
    return cache[name];
  }
  function mesh(parent, geometry, name, x, y, z, opts) {
    const material = new MeshStandardMaterial({ color: colour(name).clone(), roughness: 0.85, metalness: 0.02 });
    if (opts && opts.glow) { material.emissive = colour(name).clone(); material.emissiveIntensity = opts.glow; }
    const m = new Mesh(geometry, material);
    m.position.set(x, y, z);
    m.castShadow = !(opts && opts.flat);
    m.receiveShadow = true;
    parent.add(m);
    return m;
  }
  return {
    colour,
    /* A box standing on y, with its x/z at the centre. */
    box: (p, name, x, y, z, w, h, d, o) => mesh(p, new BoxGeometry(w, h, d), name, x, y + h / 2, z, o),
    cyl: (p, name, x, y, z, rt, rb, h, o) => mesh(p, new CylinderGeometry(rt, rb, h, 12), name, x, y + h / 2, z, o),
    ball: (p, name, x, y, z, r, o) => mesh(p, new SphereGeometry(r, 16, 12), name, x, y, z, o),
    cone: (p, name, x, y, z, r, h, o) => mesh(p, new ConeGeometry(r, h, 10), name, x, y + h / 2, z, o),
    leaf: (p, name, x, y, z, r) => mesh(p, new IcosahedronGeometry(r, 0), name, x, y, z),
    mesh
  };
}

export function dispose(object) {
  object.traverse((o) => {
    if (o.geometry) o.geometry.dispose();
    if (o.material) o.material.dispose();
  });
  if (object.parent) object.parent.remove(object);
}

const mid = (r) => ({ x: r.x + r.w / 2, z: r.z + r.d / 2 });

function plant(kit, parent, x, z, big) {
  const k = big ? 1.4 : 1;
  kit.cyl(parent, "wood-dark", x, 0, z, 0.2 * k, 0.15 * k, 0.32 * k);
  [[0, 0.62, 0, 0.26], [0.13, 0.5, 0.08, 0.2], [-0.12, 0.52, -0.06, 0.18], [0.02, 0.84, 0.02, 0.17]]
    .forEach(([dx, y, dz, r]) => kit.leaf(parent, "leaf", x + dx * k, y * k, z + dz * k, r * k));
}

function lamp(kit, parent, x, z, lamps) {
  kit.cyl(parent, "metal", x, 0, z, 0.18, 0.2, 0.05);
  kit.cyl(parent, "metal", x, 0, z, 0.03, 0.03, 1.5);
  lamps.shades.push(kit.cone(parent, "lamp", x, 1.4, z, 0.3, 0.34, { glow: 0.2 }));
  lamps.spots.push({ x, y: 1.5, z });
}

/* The floor and the two back walls (x = 0 and z = 0), with windows on both. */
export function buildShell(kit, width, depth) {
  const g = new Group();
  const glass = [];
  kit.box(g, "floor", width / 2, -0.2, depth / 2, width, 0.2, depth, { flat: true });
  for (let x = 2; x < width; x += 2) kit.box(g, "floor-line", x, 0, depth / 2, 0.015, 0.004, depth, { flat: true });
  kit.box(g, "wall", width / 2, 0, -0.1, width, 2.6, 0.2, { flat: true });
  kit.box(g, "wall", -0.1, 0, depth / 2 - 0.1, 0.2, 2.6, depth + 0.2, { flat: true });
  kit.box(g, "trim", width / 2, 0, 0.01, width, 0.1, 0.02, { flat: true });
  kit.box(g, "trim", 0.01, 0, depth / 2, 0.02, 0.1, depth, { flat: true });
  [4.6, 12.9, 17.1].forEach((x) => {
    kit.box(g, "trim", x, 1.25, 0.01, 1.2, 1.05, 0.03, { flat: true });
    glass.push(kit.box(g, "glass-day", x, 1.31, 0.035, 1.06, 0.93, 0.02, { flat: true }));
  });
  for (let z = 3.4; z < depth - 1.5; z += 3.6) {
    kit.box(g, "trim", 0.01, 0.9, z, 0.03, 1.4, 1.9, { flat: true });
    glass.push(kit.box(g, "glass-day", 0.035, 0.97, z, 0.02, 1.26, 1.76, { flat: true }));
    kit.box(g, "trim", 0.05, 0.97, z, 0.02, 1.26, 0.05, { flat: true });
  }
  // Pictures and the clock.
  [[20, 0.9], [21.6, 0.7]].forEach(([x, w], i) => {
    kit.box(g, "wood-dark", x, 1.35, 0.02, w, 0.75, 0.04, { flat: true });
    kit.box(g, i ? "leaf" : "accent", x, 1.42, 0.05, w - 0.14, 0.61, 0.01, { flat: true });
  });
  const clock = kit.cyl(g, "paper", 22.6, 1.6, 0.04, 0.3, 0.3, 0.05, { flat: true });
  clock.rotation.x = Math.PI / 2;
  kit.box(g, "dark", 22.6, 1.73, 0.1, 0.03, 0.2, 0.01, { flat: true });
  kit.box(g, "dark", 22.68, 1.74, 0.1, 0.18, 0.03, 0.01, { flat: true });
  return { group: g, glass };
}

function library(kit, g) {
  const f = FURNITURE.library, c = mid(f);
  kit.box(g, "wood-dark", c.x, 0, c.z, f.w, 1.9, f.d * 0.7);
  for (let row = 0; row < 3; row++) {
    for (let i = 0; i < 16; i++) {
      const h = 0.32 + ((i * 7 + row * 3) % 5) * 0.03;
      kit.box(g, ["accent", "leaf", "paper", "fabric", "metal"][(i + row) % 5], f.x + 0.2 + i * 0.205, 0.2 + row * 0.55, c.z + 0.28, 0.16, h, 0.12, { flat: true });
    }
  }
}

/* A group of its own, because the renderer tests a click against it: the cabinets open the logbook. */
function cabinets(kit, parent) {
  const g = new Group();
  parent.add(g);
  const f = FURNITURE.cabinets;
  for (let i = 0; i < 3; i++) {
    const x = f.x + 0.43 + i * 0.87;
    kit.box(g, "metal", x, 0, f.z + 0.4, 0.82, 1.3, 0.75);
    [0.3, 0.7, 1.1].forEach((y) => kit.box(g, "paper", x, y, f.z + 0.79, 0.34, 0.06, 0.03, { flat: true }));
  }
  return g;
}

function whiteboard(kit, g) {
  const f = FURNITURE.whiteboard, c = mid(f);
  kit.box(g, "metal", f.x + 0.2, 0, 0.3, 0.08, 1.9, 0.08);
  kit.box(g, "metal", f.x + f.w - 0.2, 0, 0.3, 0.08, 1.9, 0.08);
  kit.box(g, "board", c.x, 0.85, 0.3, f.w - 0.3, 1.2, 0.08);
  [[9.9, 1.6, 0.6], [10.9, 1.35, 0.4], [11.6, 1.7, 0.5], [10.4, 1.15, 0.9]].forEach(([x, y, w], i) =>
    kit.box(g, i % 2 ? "accent" : "leaf", x, y, 0.35, w, 0.05, 0.01, { flat: true }));
}

function studio(kit, g) {
  const f = FURNITURE.studio, c = mid(f);
  kit.box(g, "wood", c.x - 0.5, 0, c.z, 1, 0.75, 0.9);
  [["accent", -0.75], ["leaf", -0.5], ["bad", -0.25]].forEach(([name, dx]) => kit.cyl(g, name, c.x + dx, 0.75, c.z + 0.2, 0.08, 0.08, 0.14));
  kit.box(g, "wood-dark", c.x + 0.45, 0, c.z - 0.2, 0.07, 1.5, 0.07);
  const canvas = kit.box(g, "paper", c.x + 0.45, 0.8, c.z - 0.12, 0.85, 0.7, 0.05);
  canvas.rotation.x = -0.12;
  kit.ball(g, "accent", c.x + 0.35, 1.2, c.z - 0.08, 0.13);
  kit.ball(g, "leaf", c.x + 0.6, 1.05, c.z - 0.08, 0.1);
}

function phoneBooth(kit, g) {
  const f = FURNITURE.phone, c = mid(f);
  kit.box(g, "bad", c.x, 0, f.z + 0.08, f.w, 2.2, 0.16);
  kit.box(g, "bad", f.x + 0.08, 0, c.z, 0.16, 2.2, f.d);
  kit.box(g, "bad", f.x + f.w - 0.08, 0, c.z, 0.16, 2.2, f.d);
  kit.box(g, "bad", c.x, 2.2, c.z, f.w + 0.1, 0.18, f.d + 0.1);
  kit.box(g, "dark", c.x, 1.1, f.z + 0.22, 0.36, 0.5, 0.12);
}

function counter(kit, g, out) {
  const f = FURNITURE.counter, c = mid(f);
  kit.box(g, "wood", c.x, 0, c.z, f.w, 0.9, f.d);
  out.machine = [
    kit.box(g, "dark", c.x - 0.4, 0.9, c.z, 0.55, 0.6, 0.5),
    kit.box(g, "metal", c.x - 0.4, 1.5, c.z, 0.6, 0.08, 0.55)
  ];
  out.steam = [0, 1, 2].map((i) => kit.ball(g, "paper", c.x - 0.4 + (i - 1) * 0.08, 1.7 + i * 0.18, c.z, 0.06, { flat: true }));
  kit.cyl(g, "paper", c.x + 0.3, 0.9, c.z, 0.09, 0.08, 0.16);
  kit.cyl(g, "accent", c.x + 0.55, 0.9, c.z + 0.1, 0.09, 0.08, 0.16);
}

function sofaSet(kit, g) {
  const s = FURNITURE.sofa, c = mid(s);
  kit.box(g, "fabric", c.x, 0, c.z, s.w, 0.4, s.d);
  kit.box(g, "fabric", c.x, 0.4, s.z + 0.15, s.w, 0.5, 0.3);
  kit.box(g, "fabric", s.x + 0.12, 0, c.z, 0.24, 0.65, s.d);
  kit.box(g, "fabric", s.x + s.w - 0.12, 0, c.z, 0.24, 0.65, s.d);
  [FURNITURE.armchairLeft, FURNITURE.armchairRight].forEach((a) => {
    const m = mid(a);
    kit.box(g, "fabric", m.x, 0, m.z, a.w, 0.4, a.d);
    kit.box(g, "fabric", m.x, 0.4, a.z + 0.14, a.w, 0.45, 0.28);
  });
  const t = FURNITURE.coffeeTable, m = mid(t);
  kit.box(g, "wood", m.x, 0.32, m.z, t.w, 0.08, t.d);
  [[-1, -1], [1, -1], [-1, 1], [1, 1]].forEach(([i, j]) => kit.box(g, "wood-dark", m.x + i * (t.w / 2 - 0.1), 0, m.z + j * (t.d / 2 - 0.1), 0.07, 0.32, 0.07));
  kit.cyl(g, "paper", m.x - 0.3, 0.4, m.z, 0.08, 0.07, 0.14);
  kit.cyl(g, "accent", m.x + 0.35, 0.4, m.z + 0.1, 0.08, 0.07, 0.14);
  kit.box(g, "rug", 19.8, 0.005, 5.6, 6.4, 0.012, 5, { flat: true });
}

function desksFront(kit, g) {
  const m = FURNITURE.meeting, c = mid(m);
  kit.box(g, "wood", c.x, 0.68, c.z, m.w, 0.08, m.d);
  kit.cyl(g, "metal", c.x, 0, c.z, 0.12, 0.3, 0.68);
  const u = FURNITURE.user, p = mid(u);
  kit.box(g, "wood-dark", p.x, 0.72, p.z, u.w, 0.08, u.d);
  kit.box(g, "wood-dark", p.x, 0, p.z + 0.3, u.w, 0.72, 0.1);
  kit.box(g, "dark", p.x, 0.8, p.z + 0.15, 0.75, 0.48, 0.06);
  kit.box(g, "accent", p.x - 0.8, 0.8, p.z, 0.28, 0.03, 0.36);
  kit.box(g, "fabric", p.x, 0.4, p.z + 0.85, 0.7, 0.1, 0.55);
  kit.box(g, "fabric", p.x, 0.5, p.z + 1.1, 0.7, 0.65, 0.1);
  // The door frame, on the open right-hand edge.
  DOOR_POSTS.forEach(({ x, z }) => kit.box(g, "wood-dark", x, 0, z, 0.14, 2.1, 0.14));
  kit.box(g, "wood-dark", 22.9, 2.1, 13.5, 0.14, 0.14, 2.3);
}

/* Seasonal decor: a tree in December, pumpkins in October. Returns the tree's lights, which twinkle. */
function seasonal(kit, g, which) {
  const c = mid(FURNITURE.season), lights = [];
  if (which === "december") {
    kit.cyl(g, "wood-dark", c.x, 0, c.z, 0.18, 0.22, 0.3);
    [[0.6, 0.7, 0.3], [0.48, 0.65, 0.75], [0.34, 0.6, 1.2]].forEach(([r, h, y]) => kit.cone(g, "fir", c.x, y, c.z, r, h));
    kit.ball(g, "star", c.x, 1.85, c.z, 0.11, { glow: 0.8 });
    [[0.45, 0.55, 0.2], [-0.4, 0.62, 0.25], [0.3, 1.05, 0.25], [-0.25, 1.1, 0.3], [0.1, 1.45, 0.2]].forEach(([dx, y, dz], i) =>
      lights.push(kit.ball(g, i % 2 ? "bulb-b" : "bulb", c.x + dx, y, c.z + dz, 0.06, { glow: 0.9, flat: true })));
  } else if (which === "october") {
    [[-0.3, -0.2, 0.3], [0.3, 0.1, 0.22], [-0.05, 0.4, 0.18]].forEach(([dx, dz, r]) => {
      kit.ball(g, "pumpkin", c.x + dx, r * 0.8, c.z + dz, r).scale.y = 0.8;
      kit.cyl(g, "fir", c.x + dx, r * 1.55, c.z + dz, 0.02, 0.03, 0.1);
      [-1, 1].forEach((s) => kit.ball(g, "dark", c.x + dx + s * r * 0.35, r * 0.95, c.z + dz + r * 0.93, r * 0.11, { flat: true }));
    });
  }
  return lights;
}

/* Everything that does not depend on the number of agents. */
export function buildFurniture(kit, season) {
  const group = new Group();
  const out = { group, lamps: { shades: [], spots: [] }, machine: [], steam: [], lights: [] };
  library(kit, group);
  out.cabinets = cabinets(kit, group);
  whiteboard(kit, group);
  studio(kit, group);
  phoneBooth(kit, group);
  counter(kit, group, out);
  sofaSet(kit, group);
  desksFront(kit, group);
  out.lights = seasonal(kit, group, season);
  LAMPS.forEach(({ x, z }) => lamp(kit, group, x, z, out.lamps));
  PLANTS.forEach(({ x, z, big }) => plant(kit, group, x, z, big));
  return out;
}

/* One desk per resident avatar: the top (which glows with use), legs, a screen and a chair behind it. */
export function buildDesk(kit, desk) {
  const g = new Group();
  const cx = desk.x + desk.w / 2, cz = desk.z + desk.d / 2;
  const top = kit.box(g, "wood", cx, 0.68, cz, desk.w, 0.08, desk.d);
  [-1, 1].forEach((i) => kit.box(g, "wood-dark", cx + i * (desk.w / 2 - 0.08), 0, cz, 0.08, 0.68, desk.d - 0.1));
  kit.box(g, "dark", cx + 0.38, 0.76, cz + 0.12, 0.6, 0.38, 0.05);
  kit.box(g, "metal", cx + 0.38, 0.76, cz + 0.16, 0.12, 0.1, 0.1);
  kit.box(g, "paper", cx - 0.1, 0.76, cz - 0.16, 0.5, 0.03, 0.18);
  kit.box(g, "fabric", desk.seat.x, 0.34, desk.seat.z - 0.05, 0.55, 0.08, 0.45);
  kit.box(g, "fabric", desk.seat.x, 0.42, desk.seat.z - 0.3, 0.55, 0.55, 0.08);
  return { group: g, top };
}

export function setDeskHeat(kit, top, level) {
  top.material.emissive = kit.colour("accent").clone();
  top.material.emissiveIntensity = [0, 0.15, 0.32, 0.55][level] || 0;
}

/* A fleet team room: a floor patch with a rim, stools and the review table. */
export function buildRoom(kit, slot) {
  const g = new Group();
  const r = roomAt(slot), c = mid(r);
  kit.box(g, "room", c.x, 0.008, c.z, r.w, 0.012, r.d, { flat: true });
  [[c.x, r.z, r.w, 0.07], [c.x, r.z + r.d, r.w, 0.07], [r.x, c.z, 0.07, r.d], [r.x + r.w, c.z, 0.07, r.d]]
    .forEach(([x, z, w, d]) => kit.box(g, "accent", x, 0.012, z, w, 0.03, d, { flat: true }));
  const t = r.table;
  kit.box(g, "wood", t.x + t.w / 2, 0.55, t.z + t.d / 2, t.w, 0.08, t.d);
  kit.cyl(g, "wood-dark", t.x + t.w / 2, 0, t.z + t.d / 2, 0.1, 0.2, 0.55);
  for (let s = 0; s < SEATS; s++) {
    const p = seatAt(slot, s);
    kit.cyl(g, "metal", p.x, 0, p.z, 0.16, 0.2, 0.34);
  }
  return g;
}
