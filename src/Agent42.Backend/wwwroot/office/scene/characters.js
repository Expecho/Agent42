/* The people and the cat (ADR 0183): built from primitives, posed every frame from what they are doing. No content, no colour
   literals: the hue is one of the --office-agent-* variables, picked from the avatar id. */
import { Group, CapsuleGeometry } from "../vendor/three-0.188.0.bundle.min.js";

export function hue(id) {
  let h = 0;
  for (let i = 0; i < id.length; i++) h = (h * 31 + id.charCodeAt(i)) >>> 0;
  return h % 8;
}

function capsule(kit, parent, name, x, y, z, r, length) {
  return kit.mesh(parent, new CapsuleGeometry(r, length, 4, 10), name, x, y, z);
}

/* What an agent holds at a station: a magnifier, a folder, a brush, a marker, a handset, a sheet. One is visible at a time. */
function props(kit, hand) {
  const make = (station, build) => {
    const g = new Group();
    g.visible = false;
    build(g);
    hand.add(g);
    return [station, g];
  };
  return Object.fromEntries([
    make("library", (g) => { kit.ball(g, "glass-day", 0, 0.05, 0.08, 0.09); kit.box(g, "wood-dark", 0, -0.12, 0.08, 0.03, 0.12, 0.03); }),
    make("cabinets", (g) => { kit.box(g, "accent", 0, -0.06, 0.08, 0.24, 0.18, 0.04); }),
    make("studio", (g) => { kit.box(g, "wood-dark", 0, -0.1, 0.1, 0.03, 0.26, 0.03); kit.ball(g, "accent", 0, 0.18, 0.1, 0.05); }),
    make("whiteboard", (g) => { kit.box(g, "accent", 0, -0.06, 0.1, 0.06, 0.2, 0.06); }),
    make("phone", (g) => { kit.box(g, "dark", 0, -0.02, 0.08, 0.08, 0.2, 0.06); }),
    make("meeting", (g) => { kit.box(g, "paper", 0, -0.08, 0.1, 0.18, 0.22, 0.02); })
  ]);
}

/* kind: "stored", "fleet", "background", "canvas", "canvas-actor", "session" or "channel". */
export function buildCharacter(kit, id, kind) {
  const root = new Group(), body = new Group();
  root.userData.id = id;
  root.add(body);
  const shirt = "agent-" + hue(id);
  const boxy = kind === "canvas" || kind === "canvas-actor" || kind === "session";
  const torso = boxy ? kit.box(body, shirt, 0, 0.45, 0, 0.44, 0.55, 0.3) : capsule(kit, body, shirt, 0, 0.72, 0, 0.21, 0.22);
  const head = new Group();
  head.position.y = 1.19;
  body.add(head);
  if (boxy) kit.box(head, "skin", 0, -0.17, 0, 0.34, 0.34, 0.32); else kit.ball(head, "skin", 0, 0, 0, 0.19);
  const eyes = [-1, 1].map((s) => kit.ball(head, "dark", s * 0.07, 0.03, boxy ? 0.165 : 0.175, 0.025, { flat: true }));
  const mouth = kit.box(head, "dark", 0, -0.09, boxy ? 0.165 : 0.17, 0.08, 0.018, 0.012, { flat: true });
  // Hair, or the mark of the kind: an antenna for an outside (canvas) agent, a hood for a background run.
  if (kind === "session") {
    // A client session wears a headset: it is somebody working from their own terminal.
    kit.box(head, "metal", 0, 0.03, 0, 0.4, 0.035, 0.05);
    [-1, 1].forEach((s) => kit.ball(head, "accent", s * 0.2, -0.03, 0, 0.055));
  } else if (kind === "channel") {
    // A channel is a courier: a flat cap.
    kit.cyl(head, "accent", 0, 0.15, 0, 0.2, 0.2, 0.08);
    kit.box(head, "accent", 0, 0.13, 0.19, 0.2, 0.025, 0.12);
  } else if (boxy) {
    kit.cyl(head, "metal", 0, 0.16, 0, 0.012, 0.012, 0.16);
    kit.ball(head, "accent", 0, 0.34, 0, 0.045, { glow: 0.5 });
  } else if (kind === "background") {
    kit.cone(head, "metal", 0, 0.08, -0.02, 0.22, 0.26);
  } else {
    kit.ball(head, "wood-dark", 0, 0.07, -0.03, 0.18).scale.set(1.05, 0.75, 1.05);
  }
  const limb = (x, y, name, r, length) => {
    const pivot = new Group();
    pivot.position.set(x, y, 0);
    body.add(pivot);
    capsule(kit, pivot, name, 0, -length / 2 - r / 2, 0, r, length);
    return pivot;
  };
  const arms = [limb(-0.27, 0.93, shirt, 0.065, 0.3), limb(0.27, 0.93, shirt, 0.065, 0.3)];
  const legs = [limb(-0.11, 0.48, "dark", 0.075, 0.32), limb(0.11, 0.48, "dark", 0.075, 0.32)];
  const hand = new Group();
  hand.position.set(0, -0.42, 0.04);
  arms[0].add(hand);
  const cupHand = new Group();
  cupHand.position.set(0, -0.42, 0.06);
  arms[1].add(cupHand);
  const cup = new Group();
  cup.visible = false;
  kit.cyl(cup, "paper", 0, -0.06, 0.05, 0.06, 0.05, 0.12);
  cupHand.add(cup);
  if (kind === "canvas-actor" || kind === "session") root.scale.setScalar(kind === "session" ? 0.9 : 0.8);
  if (kind === "background") root.traverse((o) => { if (o.material) { o.material.transparent = true; o.material.opacity = 0.7; } });
  return { root, body, torso, head, eyes, mouth, arms, legs, held: props(kit, hand), cup, phase: hue(id) * 0.8, sit: 0, stride: 0, at: 0 };
}

/* The mouth per state, as [width, height, drop]: the whole expression, with the head tilt and the blink. */
const MOUTHS = { idle: [1, 1, 0], working: [0.7, 1, 0], thinking: [0.45, 1.6, 0], reviewing: [0.8, 1, 0], waiting: [0.55, 3.2, 0.005],
  alert: [1.25, 0.8, 0.025], done: [1.35, 2.4, 0], away: [0.8, 1, 0] };

function face(c, a, p, still) {
  const [w, h, drop] = MOUTHS[a.state] || MOUTHS.idle;
  const talk = a.speaking && !still ? 1 + Math.abs(Math.sin(p * 12)) * 2.5 : 1;
  c.mouth.scale.set(w, h * talk, 1);
  c.mouth.position.y = -0.09 - drop;
  const blink = !still && p % 4.3 < 0.13;
  c.eyes.forEach((eye) => { eye.scale.y = blink ? 0.15 : 1; });
}

/* 0..1 towards a target at a steady pace; at once when still. Sitting down and setting off are not snaps. */
function ease(value, target, dt, still) {
  if (still) return target;
  return target > value ? Math.min(target, value + dt * 3.5) : Math.max(target, value - dt * 3.5);
}

const mix = (from, to, k) => from + (to - from) * k;

/* The pose for this instant. a: { state, station, walking, sitting, sipping, speaking }, t in seconds; still: reduced motion (no
   ambient motion). */
export function pose(c, a, t, still) {
  const p = still ? 0 : t + c.phase;
  const dt = Math.min(Math.max(t - c.at, 0), 0.1);
  c.at = t;
  c.sit = ease(c.sit, a.sitting && !a.walking ? 1 : 0, dt, still);
  c.stride = ease(c.stride, a.walking ? 1 : 0, dt, still);
  c.body.position.y = 0;
  c.body.rotation.set(0, 0, 0);
  c.head.rotation.set(0, 0, 0);
  c.arms.forEach((arm) => arm.rotation.set(0, 0, 0));
  c.legs.forEach((leg) => leg.rotation.set(0, 0, 0));
  Object.entries(c.held).forEach(([station, g]) => { g.visible = !a.walking && station === a.station; });
  c.cup.visible = a.sipping && !a.walking;
  face(c, a, p, still);
  if (a.walking) walk(c, t); else rest(c, a, p, still);
  // Sitting down (and getting up) goes through the in-between.
  c.body.position.y = mix(c.body.position.y, -0.06, c.sit);
  c.legs.forEach((leg) => { leg.rotation.x = mix(leg.rotation.x, -Math.PI / 2, c.sit); });
}

function walk(c, t) {
  const swing = Math.sin(t * 9 + c.phase) * 0.65 * c.stride;
  c.legs[0].rotation.x = swing;
  c.legs[1].rotation.x = -swing;
  c.arms[0].rotation.x = -swing * 0.7;
  c.arms[1].rotation.x = swing * 0.7;
  c.body.position.y = Math.abs(Math.cos(t * 9 + c.phase)) * 0.04 * c.stride;
  c.body.rotation.x = 0.06 * c.stride;
}

function rest(c, a, p, still) {
  const busy = a.state === "working" || a.state === "thinking";
  const wave = (rate, by) => (still ? 0 : Math.sin(p * rate) * by);
  c.body.position.y = wave(1.8, 0.012);
  c.arms.forEach((arm) => { arm.rotation.x = -0.9 * c.sit; });
  if (a.sitting && busy) c.arms.forEach((arm, i) => { arm.rotation.x = -1.05 + wave(11, i ? -0.14 : 0.14); });
  if (!a.sitting && a.station && c.held[a.station]) c.arms[0].rotation.x = -0.8;
  if (!a.sitting && busy) c.arms[1].rotation.x = -0.7 + wave(6, 0.25);
  if (c.cup.visible) c.arms[1].rotation.x = -1.1 - (still ? 0 : Math.max(0, Math.sin(p * 0.8)) * 0.8);
  if (a.state === "idle" && !still) idle(c, a, p);
  if (a.state === "waiting") {
    c.arms[1].rotation.x = 0;
    c.arms[1].rotation.z = 2.6 + wave(5, 0.2);
  }
  if (a.state === "thinking") c.head.rotation.z = 0.18;
  if (a.state === "alert") c.head.rotation.x = 0.28;
}

/* Nothing to do: look around, and now and then stretch. */
function idle(c, a, p) {
  c.head.rotation.y = Math.sin(p * 0.45) * Math.max(0, Math.sin(p * 0.21)) * 0.9;
  const cycle = (p + c.phase * 3) % 23;
  if (cycle > 2.2 || a.sipping) return;
  const up = Math.sin(cycle / 2.2 * Math.PI);
  c.arms[0].rotation.z = -2.8 * up;
  c.arms[1].rotation.z = 2.8 * up;
  c.head.rotation.x = -0.25 * up;
}

export function buildCat(kit, id) {
  const root = new Group(), body = new Group();
  root.userData.id = id;
  root.add(body);
  capsule(kit, body, "cat", 0, 0.2, 0, 0.13, 0.26).rotation.x = Math.PI / 2;
  kit.ball(body, "cat", 0, 0.34, 0.26, 0.12);
  [-1, 1].forEach((s) => {
    kit.cone(body, "cat", s * 0.07, 0.42, 0.26, 0.045, 0.1);
    kit.ball(body, "dark", s * 0.05, 0.36, 0.37, 0.018, { flat: true });
  });
  const tail = capsule(kit, body, "cat", 0, 0.32, -0.3, 0.035, 0.26);
  tail.rotation.x = -0.6;
  return { root, body, tail };
}

export function poseCat(cat, a, t, still) {
  cat.body.scale.y = a.sleeping && !a.walking ? 0.72 : 1;
  cat.tail.rotation.z = still || a.sleeping ? 0 : Math.sin(t * 2.4) * 0.4;
  cat.body.position.y = a.walking ? Math.abs(Math.sin(t * 12)) * 0.03 : 0;
}
