/* The 3D office (ADR 0183): camera, light, the render loop and where everybody is. It implements the seam office.js talks to
   through scene-proxy.js and knows nothing about the stream:
     place(av)  moveTo(id, station, instant)  setState(id, state, label)  rename  say(id, text, ms)  saying  station  react(id, kind)
     badge  setHeat  setTimeOfDay  coffeeBroken  setRoom / removeRoom  remove  ids  fade(id)  onPick(cb(id, x, y))  focus(id or ids)
     setLogbook(text)  face(a, b)  screenPoint(id)  setVisible  onLost(cb)  destroy
   createRenderer returns null when the browser has no WebGL; the page then shows the List view. */
import {
  WebGLRenderer, Scene, OrthographicCamera, Raycaster, Timer, Vector2, Vector3, HemisphereLight, DirectionalLight, PointLight,
  PCFShadowMap, ACESFilmicToneMapping, OrbitControls
} from "../vendor/three-0.188.0.bundle.min.js";
import * as L from "./layout.js";
import { createKit, dispose, buildShell, buildFurniture, buildDesk, setDeskHeat, buildRoom } from "./furniture.js";
import { buildCharacter, buildCat, pose, poseCat, hue } from "./characters.js";
import { createLabels } from "./labels.js";

const PET = "pet:cat";
const LOGBOOK = "furniture:logbook";
const SPEED = 3.2;
const AMBIENT_MS = 66;   // ambient motion at about 15 frames a second
const FACE_MS = 6000;
const OFFSET = [24, 24, 30];
const WALL_STATIONS = { library: true, cabinets: true, whiteboard: true, studio: true, phone: true, coffee: true };
const SITTING = { desk: true, room: true };

function season() {
  const forced = (new URLSearchParams(window.location.search).get("season") || "").toLowerCase();
  if (forced === "december" || forced === "october" || forced === "none") return forced;
  const month = new Date().getMonth();
  return month === 11 ? "december" : month === 9 ? "october" : "none";
}

function webgl() {
  try {
    const gl = new WebGLRenderer({ antialias: true, alpha: true, powerPreference: "low-power" });
    gl.setPixelRatio(Math.min(window.devicePixelRatio || 1, 2));
    gl.shadowMap.enabled = true;
    gl.shadowMap.type = PCFShadowMap;
    gl.toneMapping = ACESFilmicToneMapping;
    return gl;
  } catch (e) {
    return null;
  }
}

export function createRenderer(mount) {
  const gl = webgl();
  if (!gl) return null;
  return new Office(mount, gl).api();
}

class Office {
  constructor(mount, gl) {
    this.mount = mount;
    this.gl = gl;
    mount.classList.add("office3d");
    mount.appendChild(gl.domElement);
    this.kit = createKit(mount);
    this.scene = new Scene();
    this.camera = new OrthographicCamera(-10, 10, 10, -10, 0.1, 200);
    this.avatars = new Map();
    this.rooms = new Map();
    this.desks = [];          // avatar ids, in arrival order
    this.deskMeshes = [];
    this.particles = [];
    this.layout = L.createLayout(0);
    this.visible = true;
    this.tod = "day";
    this.broken = false;
    this.pick = null;
    this.lost = null;
    this.timer = new Timer();
    this.time = 0;
    this.frameHandle = 0;
    this.waitHandle = 0;
    this.dragging = false;
    this.tween = null;
    this.reduced = window.matchMedia("(prefers-reduced-motion: reduce)");
    this.labels = createLabels(mount);
    this.buildScene();
    this.listen();
    this.addCat();
    this.resize();
  }

  /* ---- building ---- */
  buildScene() {
    this.sky = new HemisphereLight();
    this.sun = new DirectionalLight();
    this.sun.castShadow = true;
    this.sun.shadow.mapSize.set(1024, 1024);
    Object.assign(this.sun.shadow.camera, { left: -22, right: 22, top: 22, bottom: -22, near: 1, far: 90 });
    this.scene.add(this.sky, this.sun, this.sun.target);
    this.furniture = buildFurniture(this.kit, season());
    this.scene.add(this.furniture.group);
    this.lampLights = this.furniture.lamps.spots.map((p) => {
      const light = new PointLight(this.kit.colour("lamp"), 0, 9, 1.6);
      light.position.set(p.x, p.y, p.z);
      this.scene.add(light);
      return light;
    });
    const spots = Object.values(L.STATIONS).filter((s) => s.label).concat({ label: "Lounge", x: 19.8, z: 8.4 });
    this.places = spots.map((s) => {
      const sign = this.labels.place(s.label);
      if (s === L.STATIONS.cabinets) {
        // The cabinets are the way into the logbook, so they carry its name. For the pointer only: the keyboard has the view buttons.
        this.logbookSign = sign;
        sign.setAttribute("data-pick", LOGBOOK);
        this.setLogbook("");
      }
      // Wall stations are named above their furniture; the others on the floor, the door in front of its frame.
      if (s.label === "Door") return new Vector3(21.8, 0.05, 15.2);
      if (s.label === "You") return new Vector3(20.1, 0.05, 12.9);
      return s.z < 3 ? new Vector3(s.x, 2.45, 0.3) : new Vector3(s.x, 0.05, s.z);
    });
    this.buildShellAndDesks();
  }

  buildShellAndDesks() {
    if (this.shell) dispose(this.shell.group);
    this.deskMeshes.forEach((d) => dispose(d.group));
    this.shell = buildShell(this.kit, this.layout.width, this.layout.depth);
    this.scene.add(this.shell.group);
    this.deskMeshes = this.layout.desks.map((desk, i) => {
      const built = buildDesk(this.kit, desk);
      this.scene.add(built.group);
      const owner = this.avatars.get(this.desks[i]);
      if (owner) setDeskHeat(this.kit, built.top, owner.heat);
      return built;
    });
    this.light();
  }

  relayout() {
    const depth = this.layout.depth;
    this.layout = L.createLayout(this.desks.length);
    this.buildShellAndDesks();
    if (depth !== this.layout.depth) this.fit(true);
    this.desks.forEach((id) => {
      const a = this.avatars.get(id);
      if (!a.station || a.station === "desk") this.send(a, true);
    });
  }

  light() {
    const night = this.tod === "night", dusk = this.tod === "dusk";
    this.sky.color.copy(this.kit.colour("sky"));
    this.sky.groundColor.copy(this.kit.colour("ground"));
    this.sky.intensity = night ? 1.5 : dusk ? 1.5 : 1.8;
    this.sun.color.copy(this.kit.colour("sun-" + this.tod));
    this.sun.intensity = night ? 0.9 : dusk ? 1.3 : 2;
    const cx = this.layout.width / 2, cz = this.layout.depth / 2;
    this.sun.position.set(cx + (dusk ? 16 : 8), dusk ? 10 : 20, cz + 12);
    this.sun.target.position.set(cx, 0, cz);
    this.lampLights.forEach((l) => { l.intensity = night ? 12 : dusk ? 6 : 0; });
    this.furniture.lamps.shades.forEach((s) => { s.material.emissiveIntensity = night ? 1 : dusk ? 0.6 : 0.1; });
    this.shell.glass.forEach((g) => {
      g.material.color.copy(this.kit.colour("glass-" + this.tod));
      g.material.emissive.copy(this.kit.colour("glass-" + this.tod));
      g.material.emissiveIntensity = night ? 0.25 : 0.4;
    });
  }

  /* ---- the camera ---- */
  /* The frustum holds the whole room as seen from the standard angle, centred on the orbit target so that zooming goes there.
     Where the viewer has turned, panned or zoomed to is kept, unless recentre (the room changed size) or this is the first fit. */
  fit(recentre) {
    const middle = new Vector3(this.layout.width / 2, 0, this.layout.depth / 2);
    const kept = !recentre && this.controls ? { position: this.camera.position.clone(), zoom: this.camera.zoom } : null;
    this.camera.position.set(middle.x + OFFSET[0], middle.y + OFFSET[1], middle.z + OFFSET[2]);
    this.camera.lookAt(middle);
    this.camera.updateMatrixWorld();
    const xs = [], ys = [];
    for (const x of [-0.2, this.layout.width]) {
      for (const y of [-0.2, 2.8]) {
        for (const z of [-0.2, this.layout.depth]) {
          const p = new Vector3(x, y, z).applyMatrix4(this.camera.matrixWorldInverse);
          xs.push(p.x);
          ys.push(p.y);
        }
      }
    }
    const w = Math.max(this.mount.clientWidth, 1), h = Math.max(this.mount.clientHeight, 1), aspect = w / h;
    let halfW = (Math.max(...xs) - Math.min(...xs)) / 2 * 1.02, halfH = (Math.max(...ys) - Math.min(...ys)) / 2 * 1.04;
    if (halfW / halfH > aspect) halfH = halfW / aspect; else halfW = halfH * aspect;
    // Slide the view (not the frustum) over the middle of what is seen.
    const centre = middle.clone()
      .addScaledVector(new Vector3().setFromMatrixColumn(this.camera.matrixWorld, 0), (Math.min(...xs) + Math.max(...xs)) / 2)
      .addScaledVector(new Vector3().setFromMatrixColumn(this.camera.matrixWorld, 1), (Math.min(...ys) + Math.max(...ys)) / 2);
    Object.assign(this.camera, { left: -halfW, right: halfW, top: halfH, bottom: -halfH });
    if (kept) {
      this.camera.position.copy(kept.position);
      this.camera.zoom = kept.zoom;
    } else {
      this.camera.position.set(centre.x + OFFSET[0], centre.y + OFFSET[1], centre.z + OFFSET[2]);
      this.camera.zoom = 1;
      this.controls?.target.copy(centre);
    }
    this.camera.updateProjectionMatrix();
    this.controls?.update();
  }

  resize() {
    const w = this.mount.clientWidth, h = this.mount.clientHeight;
    if (!w || !h) return;
    this.gl.setSize(w, h, false);
    this.fit();
    this.invalidate();
  }

  focus(ids) {
    const found = [].concat(ids).map((id) => this.avatars.get(id)).filter((a) => a && !a.gone && !a.over);
    if (!found.length) return;
    const xs = found.map((a) => a.goal.x), zs = found.map((a) => a.goal.z);
    const to = new Vector3((Math.min(...xs) + Math.max(...xs)) / 2, 0.6, (Math.min(...zs) + Math.max(...zs)) / 2);
    // Zoom until the found ones (with room for their labels) fill the view, as the camera sees them.
    this.camera.updateMatrixWorld();
    const seen = found.map((a) => new Vector3(a.goal.x, 0.6, a.goal.z).applyMatrix4(this.camera.matrixWorldInverse));
    const half = (values) => (Math.max(...values) - Math.min(...values)) / 2 + 2.5;
    const room = Math.min((this.camera.right - this.camera.left) / 2 / half(seen.map((p) => p.x)), (this.camera.top - this.camera.bottom) / 2 / half(seen.map((p) => p.y)));
    const zoom = Math.min(3, Math.max(1, room));
    this.tween = { from: this.controls.target.clone(), to, zoom0: this.camera.zoom, zoom, t: this.reduced.matches ? 1 : 0 };
    this.invalidate();
  }

  stepTween(dt) {
    const w = this.tween;
    if (!w) return;
    w.t = Math.min(1, w.t + dt / 0.45);
    const k = w.t * w.t * (3 - 2 * w.t);
    const next = w.from.clone().lerp(w.to, k);
    this.camera.position.add(next.clone().sub(this.controls.target));
    this.controls.target.copy(next);
    this.camera.zoom = w.zoom0 + (w.zoom - w.zoom0) * k;
    this.camera.updateProjectionMatrix();
    if (w.t >= 1) this.tween = null;
  }

  /* ---- events ---- */
  listen() {
    const canvas = this.gl.domElement;
    // The camera listens on the whole mount, so a drag, pinch or wheel that starts on a label works too.
    this.listeners = new AbortController();
    const signal = this.listeners.signal;
    this.controls = new OrbitControls(this.camera, this.mount);
    Object.assign(this.controls, { minPolarAngle: 0.35, maxPolarAngle: 1.25, minAzimuthAngle: 0.05, maxAzimuthAngle: 1.52, minZoom: 0.7, maxZoom: 4 });
    this.fit(true);
    this.controls.addEventListener("start", () => { this.dragging = true; this.tween = null; this.invalidate(); });
    this.controls.addEventListener("end", () => { this.dragging = false; this.invalidate(); });
    this.controls.addEventListener("change", () => this.invalidate());
    let down = null;
    this.mount.addEventListener("pointerdown", (e) => { down = [e.clientX, e.clientY]; }, { signal, capture: true });
    this.mount.addEventListener("click", (e) => {
      if (down && Math.hypot(e.clientX - down[0], e.clientY - down[1]) > 6) return;
      // The camera captures the pointer, so a click on a label arrives here as a click on the mount.
      const label = document.elementFromPoint(e.clientX, e.clientY)?.closest(".av, [data-pick]");
      const id = label && this.mount.contains(label) ? label.getAttribute("data-pick") || label.getAttribute("data-id") : this.hit(e.clientX, e.clientY);
      // A hit is not a click "outside": it must not reach the page's handler that closes the card.
      if (id) { e.stopPropagation(); this.pick?.(id, e.clientX, e.clientY); }
    }, { signal });
    this.mount.addEventListener("pointermove", (e) => {
      if (e.pointerType === "mouse" && !this.dragging) canvas.style.cursor = this.overCabinets(this.ray(e.clientX, e.clientY)) ? "pointer" : "";
    }, { signal, passive: true });
    canvas.addEventListener("webglcontextlost", (e) => { e.preventDefault(); this.stop(); this.visible = false; this.lost?.(); });
    this.onVisibility = () => { if (document.hidden) this.stop(); else this.invalidate(); };
    document.addEventListener("visibilitychange", this.onVisibility);
    this.onReduced = () => this.invalidate();
    this.reduced.addEventListener("change", this.onReduced);
    this.observer = new ResizeObserver(() => this.resize());
    this.observer.observe(this.mount);
    this.petTimer = setInterval(() => this.petWander(), 9000);
  }

  ray(x, y) {
    const r = this.gl.domElement.getBoundingClientRect();
    const ray = new Raycaster();
    ray.setFromCamera(new Vector2((x - r.left) / r.width * 2 - 1, -(y - r.top) / r.height * 2 + 1), this.camera);
    return ray;
  }

  overCabinets(ray) { return ray.intersectObject(this.furniture.cabinets, true).length > 0; }

  /* Who or what was clicked: a character first, also one standing at the cabinets. */
  hit(x, y) {
    const ray = this.ray(x, y);
    const roots = [...this.avatars.values()].filter((a) => a.char.root.visible).map((a) => a.char.root);
    let node = ray.intersectObjects(roots, true)[0]?.object;
    while (node && !node.userData.id) node = node.parent;
    return node ? node.userData.id : this.overCabinets(ray) ? LOGBOOK : null;
  }

  project(x, y, z) {
    const p = new Vector3(x, y, z).project(this.camera);
    return { x: (p.x + 1) / 2 * this.mount.clientWidth, y: (1 - p.y) / 2 * this.mount.clientHeight };
  }

  screenPoint(id) {
    const a = this.avatars.get(id);
    if (!a && id !== LOGBOOK) return null;
    this.camera.updateMatrixWorld();
    const f = L.FURNITURE.cabinets;
    // The top of the cabinets: nobody standing in front of them is in the way there.
    const p = a ? this.project(a.pos.x, (a.kind === "pet" ? 0.25 : a.sitting ? 0.7 : 0.8) * a.char.root.scale.y, a.pos.z)
      : this.project(f.x + f.w / 2, 1.25, f.z + 0.4);
    const r = this.gl.domElement.getBoundingClientRect();
    return { x: r.left + p.x, y: r.top + p.y };
  }

  /* How many entries are new, as text ("2 new"), on the sign above the cabinets. Never what is in them. */
  setLogbook(text) {
    this.logbookSign.textContent = text ? "Logbook \u00b7 " + text : "Logbook";
    this.logbookSign.classList.toggle("has-new", !!text);
    this.invalidate();
  }

  /* ---- avatars ---- */
  add(a) {
    this.avatars.set(a.id, a);
    this.scene.add(a.char.root);
    this.labels.add(a.id, a.kind, hue(a.id), (id, x, y) => this.pick?.(id, x, y));
    this.labels.name(a.id, a.name);
  }

  blank(id, kind, name, char) {
    return { id, kind, name, char, state: "idle", station: "desk", pos: { x: 0, z: 0 }, goal: { x: 0, z: 0, yaw: 0, sit: false }, path: null, yaw: 0,
      room: null, seat: 0, spot: 0, heat: 0, fresh: true, sitting: false, sipping: false, gone: false, over: false, speaking: false };
  }

  place(av) {
    if (this.avatars.has(av.id)) return;
    const a = this.blank(av.id, av.kind, av.name, buildCharacter(this.kit, av.id, av.kind));
    a.room = av.room || null;
    if (a.kind === "fleet") {
      const r = this.roomOf(a);
      if (r) a.room = r.id;
      a.seat = this.freeSeat(a.room);
      a.over = a.seat >= L.SEATS;
    }
    this.add(a);
    if (a.kind !== "fleet") { this.desks.push(a.id); this.relayout(); }
    this.send(a, true);
    this.badges();
    this.labels.element(a.id).classList.toggle("over", a.over);
  }

  freeSeat(roomId) {
    const used = new Set([...this.avatars.values()].filter((o) => o.kind === "fleet" && o.room === roomId).map((o) => o.seat));
    for (let s = 0; s < L.SEATS; s++) if (!used.has(s)) return s;
    return L.SEATS;
  }

  roomOf(a) { return this.rooms.get(a.room) || this.rooms.values().next().value || null; }

  /* The first standing place at a station nobody else at that station has. */
  freeSpot(a, station) {
    const used = new Set([...this.avatars.values()].filter((o) => o !== a && o.station === station).map((o) => o.spot));
    let n = 0;
    while (used.has(n)) n++;
    return n;
  }

  goalFor(a) {
    const station = a.station || "desk";
    if (a.kind === "pet") return { x: a.petSpot.x, z: a.petSpot.z, yaw: a.petSpot.x < a.pos.x ? -Math.PI / 2 : Math.PI / 2, sit: false };
    const room = this.roomOf(a);
    const seated = () => {
      if (a.kind !== "fleet") {
        const i = this.desks.indexOf(a.id);
        return { ...this.layout.desks[i].seat, yaw: 0, sit: true };
      }
      return room ? { ...L.seat(room.slot, a.seat), yaw: 0, sit: true } : { ...L.standPoint("meeting", a.spot), yaw: Math.PI, sit: false };
    };
    if (SITTING[station]) return seated();
    if (station === "lounge") {
      const at = L.LOUNGE_SPOTS[a.spot % L.LOUNGE_SPOTS.length];
      // More loungers than spots: the next ones stand a step behind.
      return { x: at.x, z: at.z + Math.floor(a.spot / L.LOUNGE_SPOTS.length) * 0.45, yaw: 0, sit: false };
    }
    if (station === "review" && room) {
      const at = L.room(room.slot).review;
      return { x: at.x + ((a.spot % 3) - 1) * 0.7, z: at.z, yaw: Math.PI, sit: false };
    }
    const at = L.standPoint(station, a.spot);
    if (!at) return seated();
    const yaw = WALL_STATIONS[station] ? Math.PI : station === "window" ? -Math.PI / 2 : station === "door" ? Math.PI / 2 : station === "user" ? 0.7 : 0;
    return { ...at, yaw, sit: false };
  }

  /* Walks (or jumps) to where its station puts it. */
  send(a, instant) {
    a.goal = this.goalFor(a);
    a.sitting = false;
    a.faceUntil = 0;
    const far = Math.hypot(a.goal.x - a.pos.x, a.goal.z - a.pos.z) > 0.05;
    a.path = !instant && !a.fresh && !this.reduced.matches && far ? this.layout.path(a.pos, a.goal)?.slice(1) || null : null;
    if (!a.path) this.arrive(a);
    this.invalidate();
  }

  arrive(a) {
    a.path = null;
    a.pos = { x: a.goal.x, z: a.goal.z };
    a.yaw = a.goal.yaw;
    a.sitting = a.goal.sit;
    this.hide(a, a.station === "door");
  }

  hide(a, gone) {
    a.gone = gone;
    this.labels.element(a.id)?.classList.toggle("gone", gone);
  }

  moveTo(id, station, instant) {
    const a = this.avatars.get(id);
    if (!a) return;
    const next = station || "desk";
    if (next !== a.station || a.gone) a.spot = this.freeSpot(a, next);
    a.station = next;
    a.sipping = next === "lounge" || next === "coffee";
    this.labels.element(id).setAttribute("data-station", next);
    this.hide(a, false);
    this.send(a, instant);
  }

  /* A short note beside the name: how many subagents a client session is running (ADR 0184). */
  badge(id, text) {
    this.labels.badge(id, text);
    this.invalidate();
  }

  setState(id, state, label) {
    const a = this.avatars.get(id);
    if (!a) return;
    if (a.state !== state) this.say(id, "");
    if (state !== "done") this.unfade(a);
    a.state = state;
    this.labels.state(id, state, label);
    this.labels.element(id).setAttribute("aria-label", a.name + ", " + state);
    this.invalidate();
  }

  rename(id, name) {
    const a = this.avatars.get(id);
    if (!a) return;
    a.name = name;
    this.labels.name(id, name);
  }

  /* Only ever the page's own fixed phrases (office.js), never agent content. */
  say(id, text, ms) {
    const a = this.avatars.get(id);
    if (!a) return;
    clearTimeout(a.sayTimer);
    a.speaking = !!text;
    this.labels.speech(id, text || "");
    if (text) a.sayTimer = setTimeout(() => this.say(id, ""), ms || 4500);
    this.invalidate();
  }

  setHeat(id, level) {
    const a = this.avatars.get(id);
    if (!a || a.heat === level) return;
    a.heat = level;
    const i = this.desks.indexOf(id);
    if (i >= 0) setDeskHeat(this.kit, this.deskMeshes[i].top, level);
    this.invalidate();
  }

  react(id, kind) {
    const a = this.avatars.get(id);
    if (!a || this.reduced.matches) return;
    if (kind === "shake") a.shake = 0.7;
    else {
      const n = kind === "confetti" ? 24 : 8;
      for (let i = 0; i < n; i++) {
        const angle = i / n * Math.PI * 2 + Math.random() * 0.4, push = kind === "confetti" ? 1.6 : 0.8;
        const bit = this.kit.box(this.scene, ["accent", "leaf", "bad", "star", "bulb-b"][i % 5], a.pos.x, 1.6, a.pos.z, 0.07, 0.07, 0.02, { flat: true, glow: 0.3 });
        this.particles.push({ bit, vx: Math.cos(angle) * push, vy: 1.5 + Math.random() * 1.5, vz: Math.sin(angle) * push, life: 1.5 });
      }
    }
    this.invalidate();
  }

  face(idA, idB) {
    const a = this.avatars.get(idA), b = this.avatars.get(idB);
    if (!a || !b || a.path || b.path) return;
    const until = performance.now() + FACE_MS;
    a.yaw = Math.atan2(b.pos.x - a.pos.x, b.pos.z - a.pos.z);
    b.yaw = Math.atan2(a.pos.x - b.pos.x, a.pos.z - b.pos.z);
    a.faceUntil = b.faceUntil = until;
    this.invalidate();
  }

  /* A finished agent leaves slowly: the character and its label (at once under reduced motion). */
  fade(id) {
    const a = this.avatars.get(id);
    if (!a) return;
    this.labels.element(id).classList.add("fading");
    a.char.root.traverse((o) => {
      if (!o.material) return;
      o.material.userData.solid ??= o.material.opacity;
      o.material.transparent = true;
      o.castShadow = false;
    });
    a.fade = this.reduced.matches ? 0 : 1;
    this.invalidate();
  }

  unfade(a) {
    if (a.fade === undefined) return;
    a.fade = undefined;
    this.labels.element(a.id).classList.remove("fading");
    a.char.root.traverse((o) => { if (o.material) o.material.opacity = o.material.userData.solid; });
  }

  stepFade(a, dt) {
    if (a.fade === undefined) return;
    a.fade = Math.max(0, a.fade - dt / 3);
    a.char.root.traverse((o) => { if (o.material) o.material.opacity = o.material.userData.solid * a.fade; });
  }

  remove(id) {
    const a = this.avatars.get(id);
    if (!a) return;
    clearTimeout(a.sayTimer);
    dispose(a.char.root);
    this.labels.remove(id);
    this.avatars.delete(id);
    const i = this.desks.indexOf(id);
    if (i >= 0) { this.desks.splice(i, 1); this.relayout(); }
    this.badges();
    this.invalidate();
  }

  setRoom(room) {
    let r = this.rooms.get(room.id);
    if (!r) {
      const taken = new Set([...this.rooms.values()].map((o) => o.slot));
      let slot = 0;
      while (slot < L.MAX_ROOMS - 1 && taken.has(slot)) slot++;
      r = { id: room.id, slot, group: buildRoom(this.kit, slot) };
      this.scene.add(r.group);
      this.rooms.set(room.id, r);
    }
    r.name = room.name;
    r.state = room.state;
    r.group.traverse((o) => { if (o.material) { o.material.transparent = room.state === "done"; o.material.opacity = room.state === "done" ? 0.45 : 1; } });
    this.badges();
    this.invalidate();
  }

  removeRoom(id) {
    const r = this.rooms.get(id);
    if (!r) return;
    dispose(r.group);
    this.rooms.delete(id);
    this.labels.removeRoom(id);
    this.invalidate();
  }

  badges() {
    this.rooms.forEach((r) => {
      const extra = [...this.avatars.values()].filter((a) => a.kind === "fleet" && a.room === r.id && a.over).length;
      this.labels.room(r.id, r.name, r.state, extra);
    });
  }

  /* ---- the cat ---- */
  addCat() {
    const a = this.blank(PET, "pet", "Cat", buildCat(this.kit, PET));
    a.petSpot = L.PET_SPOTS[0];
    a.sleeping = true;
    a.pos = { x: a.petSpot.x, z: a.petSpot.z };
    a.goal = this.goalFor(a);
    a.fresh = false;
    this.add(a);
    this.labels.element(PET).setAttribute("aria-label", "The office cat");
  }

  petWander() {
    const a = this.avatars.get(PET);
    if (!a || document.hidden || !this.visible || this.reduced.matches) return;
    a.petSpot = L.PET_SPOTS[Math.floor(Math.random() * L.PET_SPOTS.length)];
    a.sleeping = !!a.petSpot.sleep;
    this.send(a, false);
    if (!a.sleeping && Math.random() < 0.3) this.say(PET, "Meow", 2200);
  }

  /* ---- the loop: full rate while something moves, about 15 fps for ambient motion, nothing when hidden or still ---- */
  busy() {
    return this.dragging || !!this.tween || this.particles.length > 0
      || [...this.avatars.values()].some((a) => a.path || a.shake > 0 || a.fade > 0 || (a.kind !== "pet" && !this.reduced.matches && a.char.sit !== (a.sitting ? 1 : 0)));
  }

  mode() {
    if (!this.visible || document.hidden) return "off";
    if (this.busy()) return "active";
    return this.reduced.matches ? "off" : "ambient";
  }

  invalidate() {
    if (!this.visible || document.hidden) { this.mount.dataset.render = "off"; return; }
    if (this.waitHandle) { clearTimeout(this.waitHandle); this.waitHandle = 0; }
    if (!this.frameHandle) this.frameHandle = requestAnimationFrame(() => this.frame());
  }

  schedule() {
    const mode = this.mode();
    this.mount.dataset.render = mode;
    if (this.frameHandle || this.waitHandle || mode === "off") return;
    if (mode === "active") this.frameHandle = requestAnimationFrame(() => this.frame());
    else this.waitHandle = setTimeout(() => { this.waitHandle = 0; this.frameHandle = requestAnimationFrame(() => this.frame()); }, AMBIENT_MS);
  }

  stop() {
    cancelAnimationFrame(this.frameHandle);
    clearTimeout(this.waitHandle);
    this.frameHandle = this.waitHandle = 0;
    this.mount.dataset.render = "off";
  }

  frame() {
    this.frameHandle = 0;
    if (!this.visible) return;
    this.timer.update();
    const dt = Math.min(this.timer.getDelta(), 0.1);
    this.time += dt;
    this.update(dt);
    this.draw();
    this.schedule();
  }

  update(dt) {
    const still = this.reduced.matches, now = performance.now();
    this.stepTween(dt);
    this.avatars.forEach((a) => {
      if (a.path) this.walk(a, dt);
      if (a.faceUntil && now > a.faceUntil) { a.faceUntil = 0; a.yaw = a.goal.yaw; }
      a.fresh = false;
      const root = a.char.root;
      root.visible = !a.gone && !a.over;
      root.position.set(a.pos.x, 0, a.pos.z);
      root.rotation.y = a.yaw;
      this.stepFade(a, dt);
      if (a.shake > 0) {
        a.shake -= dt;
        root.position.x += Math.sin(a.shake * 60) * 0.06;
      }
      const posed = { state: a.state, station: a.station, walking: !!a.path, sitting: a.sitting, sipping: a.sipping, sleeping: a.sleeping, speaking: a.speaking };
      if (a.kind === "pet") poseCat(a.char, posed, this.time, still); else pose(a.char, posed, this.time, still);
    });
    this.particles = this.particles.filter((p) => {
      p.life -= dt;
      p.vy -= 5 * dt;
      p.bit.position.x += p.vx * dt;
      p.bit.position.y += p.vy * dt;
      p.bit.position.z += p.vz * dt;
      p.bit.rotation.x += dt * 8;
      if (p.life > 0 && !still) return true;
      dispose(p.bit);
      return false;
    });
    this.ambient(still);
  }

  walk(a, dt) {
    let step = SPEED * (a.kind === "pet" ? 0.6 : 1) * dt;
    while (step > 0 && a.path.length) {
      const next = a.path[0], dx = next.x - a.pos.x, dz = next.z - a.pos.z, far = Math.hypot(dx, dz);
      if (far > 0.001) a.yaw = Math.atan2(dx, dz);
      if (far <= step) {
        a.pos = { x: next.x, z: next.z };
        a.path.shift();
        step -= far;
      } else {
        a.pos = { x: a.pos.x + dx / far * step, z: a.pos.z + dz / far * step };
        step = 0;
      }
    }
    if (!a.path.length) this.arrive(a);
  }

  ambient(still) {
    this.furniture.steam.forEach((s, i) => {
      s.visible = !this.broken;
      s.position.y = 1.7 + (still ? i * 0.18 : (this.time * 0.25 + i * 0.2) % 0.6);
    });
    this.furniture.lights.forEach((l, i) => { l.material.emissiveIntensity = still ? 0.9 : 0.6 + 0.4 * Math.sin(this.time * 2 + i * 1.7); });
  }

  draw() {
    this.gl.render(this.scene, this.camera);
    const point = (id) => {
      const a = this.avatars.get(id);
      if (!a || a.gone || a.over) return null;
      return this.project(a.pos.x, (a.kind === "pet" ? 0.55 : a.sitting ? 1.5 : 1.65) * a.char.root.scale.y, a.pos.z);
    };
    const roomPoint = (id) => {
      const r = this.rooms.get(id);
      if (!r) return null;
      const box = L.room(r.slot);
      return this.project(box.x + box.w / 2, 0.02, box.z + box.d + 0.25);
    };
    this.labels.layout(point, (id) => this.avatars.get(id), roomPoint, (i) => this.project(this.places[i].x, this.places[i].y, this.places[i].z));
  }

  setVisible(on) {
    this.visible = on;
    if (!on) { this.stop(); return; }
    this.timer.update();
    this.resize();
    this.invalidate();
  }

  destroy() {
    this.stop();
    this.visible = false;
    clearInterval(this.petTimer);
    this.avatars.forEach((a) => clearTimeout(a.sayTimer));
    this.observer.disconnect();
    this.controls.dispose();
    this.listeners.abort();
    document.removeEventListener("visibilitychange", this.onVisibility);
    this.reduced.removeEventListener("change", this.onReduced);
    dispose(this.scene);
    this.gl.dispose();
    this.mount.textContent = "";
    this.mount.classList.remove("office3d");
  }

  api() {
    const bind = (name) => this[name].bind(this);
    const methods = ["place", "moveTo", "setState", "rename", "badge", "say", "react", "setHeat", "face", "fade", "focus", "screenPoint", "setLogbook", "remove", "setRoom",
      "removeRoom", "setVisible", "destroy"];
    return {
      ...Object.fromEntries(methods.map((name) => [name, bind(name)])),
      saying: (id) => !!this.avatars.get(id)?.speaking,
      station: (id) => this.avatars.get(id)?.station || null,
      ids: () => [...this.avatars.keys()],
      setTimeOfDay: (tod) => { this.mount.dataset.tod = tod; if (tod !== this.tod) { this.tod = tod; this.light(); this.invalidate(); } },
      coffeeBroken: (on) => {
        this.broken = !!on;
        this.furniture.machine.forEach((m) => m.material.color.copy(this.kit.colour(on ? "bad" : "dark")));
        this.invalidate();
      },
      onPick: (cb) => { this.pick = cb; },
      onLost: (cb) => { this.lost = cb; }
    };
  }
}
