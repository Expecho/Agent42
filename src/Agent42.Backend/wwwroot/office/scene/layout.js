/* The office floor plan (ADR 0183): footprints, where to stand, and how to walk there without crossing furniture. Pure: no three.js
   and no DOM, so it can be imported and checked on its own. Units are metres-ish; x runs along the back wall, z towards the viewer. */

export const WIDTH = 23;
export const MIN_DEPTH = 16;
export const SEATS = 6;
export const MAX_ROOMS = 3;
export const DESKS_PER_ROW = 5;
export const DESK = { w: 1.6, d: 0.8, x0: 1.2, z0: 11, dx: 2.6, dz: 2.4 };
export const ROOM = { w: 4.2, d: 4.2, x0: 1.2, z: 3.8, dx: 4.8 };
export const BODY_RADIUS = 0.22;
const CELL = 0.25;

/* Everything that is in the way: the furniture here, the plants, lamps and door posts below, and the desks and team tables. The
   renderer draws from the same numbers, so what you see is what is walked around. Chairs and stools are left out: they are where
   one ends up. */
export const FURNITURE = {
  library: { x: 0.6, z: 0, w: 3.5, d: 0.9 },
  cabinets: { x: 5.2, z: 0, w: 2.6, d: 0.9 },
  whiteboard: { x: 9, z: 0, w: 3.4, d: 0.5 },
  studio: { x: 13.8, z: 0.2, w: 2.2, d: 1.3 },
  phone: { x: 17.6, z: 0, w: 1.4, d: 1.3 },
  counter: { x: 20.8, z: 0.4, w: 1.8, d: 0.9 },
  sofa: { x: 18.1, z: 3.2, w: 3.2, d: 1 },
  armchairLeft: { x: 17, z: 5.7, w: 1, d: 1 },
  armchairRight: { x: 21.6, z: 5.7, w: 1, d: 1 },
  coffeeTable: { x: 19, z: 5.4, w: 1.5, d: 0.8 },
  meeting: { x: 15.4, z: 10.4, w: 2.4, d: 1.3 },
  user: { x: 19, z: 11, w: 2.2, d: 1 },
  season: { x: 15.6, z: 13.8, w: 1.2, d: 1.2 }
};

export const PLANTS = [
  { x: 0.5, z: 1.6, big: true }, { x: 0.5, z: 6.4 }, { x: 16.6, z: 2.6 }, { x: 22.5, z: 9.4, big: true }, { x: 13.9, z: 11.4 }, { x: 22.5, z: 0.6 }
];
export const LAMPS = [{ x: 16.5, z: 3.4 }, { x: 22.5, z: 4.4 }, { x: 0.5, z: 13 }];
export const DOOR_POSTS = [{ x: 22.9, z: 12.4 }, { x: 22.9, z: 14.6 }];

const around = ({ x, z }, size) => ({ x: x - size / 2, z: z - size / 2, w: size, d: size });
const FIXED = Object.values(FURNITURE).concat(
  PLANTS.map((p) => around(p, p.big ? 0.56 : 0.4)), LAMPS.map((p) => around(p, 0.4)), DOOR_POSTS.map((p) => around(p, 0.14)));

/* Where an avatar stands for a station; more avatars at the same one take the offsets around it. */
export const STATIONS = {
  library: { label: "Library", x: 2.35, z: 1.6 },
  cabinets: { label: "Files", x: 6.5, z: 1.6 },
  whiteboard: { label: "Whiteboard", x: 10.7, z: 1.3 },
  studio: { label: "Studio", x: 14.9, z: 2.2 },
  phone: { label: "Outside line", x: 18.3, z: 1.9 },
  coffee: { label: "Coffee", x: 21.4, z: 1.9 },
  window: { label: "", x: 1.1, z: 9.2 },
  meeting: { label: "Meeting", x: 16.6, z: 12.3 },
  user: { label: "You", x: 20.1, z: 10.2 },
  door: { label: "Door", x: 22.4, z: 13 }
};
const OFFSETS = [[0, 0], [-0.7, 0.1], [0.7, 0.1], [-0.35, 0.75], [0.35, 0.75], [-1.05, 0.8], [1.05, 0.8], [0, 1.45]];

export const LOUNGE_SPOTS = [
  { x: 18.6, z: 4.65 }, { x: 19.7, z: 4.65 }, { x: 20.8, z: 4.65 },
  { x: 17.5, z: 7.15 }, { x: 22.1, z: 7.15 }, { x: 19.1, z: 6.75 },
  { x: 20.4, z: 6.75 }, { x: 22.1, z: 2 }
];

export const PET_SPOTS = [
  { x: 19.75, z: 7.6, sleep: true }, { x: 16.4, z: 4.4, sleep: true }, { x: 21.9, z: 8.6 }, { x: 8, z: 2.6 },
  { x: 14, z: 9.2 }, { x: 18.4, z: 9 }, { x: 5.6, z: 9 }, { x: 12, z: 2.4 }, { x: 2.5, z: 2.6 }
];

export function deskRows(count) { return Math.max(2, Math.ceil(Math.max(count, 1) / DESKS_PER_ROW)); }

/* Desk i: its rectangle, and the seat behind it (the sitter faces the viewer across the desk). */
export function desk(i) {
  const x = DESK.x0 + (i % DESKS_PER_ROW) * DESK.dx;
  const z = DESK.z0 + Math.floor(i / DESKS_PER_ROW) * DESK.dz;
  return { x, z, w: DESK.w, d: DESK.d, seat: { x: x + DESK.w / 2, z: z - 0.45 } };
}

export function room(slot) {
  const k = Math.min(Math.max(slot, 0), MAX_ROOMS - 1);
  const x = ROOM.x0 + k * ROOM.dx;
  return {
    x, z: ROOM.z, w: ROOM.w, d: ROOM.d,
    table: { x: x + ROOM.w / 2 - 0.7, z: ROOM.z + 3, w: 1.4, d: 0.6 },
    review: { x: x + ROOM.w / 2, z: ROOM.z + 4.05 }
  };
}

export function seat(slot, index) {
  const r = room(slot);
  const s = Math.min(Math.max(index, 0), SEATS - 1);
  return { x: r.x + 0.9 + (s % 3) * 1.2, z: r.z + 0.9 + Math.floor(s / 3) * 1.25 };
}

/* The whole floor for a number of desks: its size, the desks, everything in the way, and path(from, to). */
export function createLayout(deskCount) {
  const rows = deskRows(deskCount);
  const depth = Math.max(MIN_DEPTH, desk((rows - 1) * DESKS_PER_ROW).z + DESK.d + 1.2);
  const desks = [];
  for (let i = 0; i < deskCount; i++) desks.push(desk(i));
  const footprints = FIXED.concat(desks.map(({ x, z, w, d }) => ({ x, z, w, d })));
  for (let k = 0; k < MAX_ROOMS; k++) footprints.push(room(k).table);
  const grid = makeGrid(WIDTH, depth, footprints);
  return { width: WIDTH, depth, desks, footprints, path: (from, to) => findPath(grid, from, to), inside: (p) => inside(footprints, p, 0) };
}

/* The n-th avatar's standing point at a station: the station point plus an offset, on the floor and clear of furniture. */
export function standPoint(station, n) {
  const base = STATIONS[station];
  if (!base) return null;
  const clear = OFFSETS
    .map(([dx, dz]) => ({ x: base.x + dx, z: base.z + dz }))
    .filter((p) => p.x > 0.3 && p.x < WIDTH - 0.3 && p.z > 0.3 && !inside(FIXED, p, BODY_RADIUS));
  const at = clear[n % clear.length];
  const ring = Math.floor(n / clear.length);
  return { x: at.x, z: at.z + ring * 0.18 };
}

function inside(rects, p, pad) {
  return rects.some((r) => p.x > r.x - pad && p.x < r.x + r.w + pad && p.z > r.z - pad && p.z < r.z + r.d + pad);
}

/* ---- walking: A* over a fine grid, then pulled straight ---- */
function makeGrid(width, depth, rects) {
  const cols = Math.ceil(width / CELL), rows = Math.ceil(depth / CELL);
  const blocked = new Uint8Array(cols * rows);
  for (let j = 0; j < rows; j++) {
    for (let i = 0; i < cols; i++) {
      blocked[j * cols + i] = inside(rects, { x: (i + 0.5) * CELL, z: (j + 0.5) * CELL }, BODY_RADIUS) ? 1 : 0;
    }
  }
  return { cols, rows, blocked, rects };
}

function cellOf(grid, p) {
  const i = Math.min(grid.cols - 1, Math.max(0, Math.floor(p.x / CELL)));
  const j = Math.min(grid.rows - 1, Math.max(0, Math.floor(p.z / CELL)));
  return j * grid.cols + i;
}

function centre(grid, c) { return { x: (c % grid.cols + 0.5) * CELL, z: (Math.floor(c / grid.cols) + 0.5) * CELL }; }

/* The closest free cell to a point: a seat may lie a hand's width from its desk, inside the padding. */
function freeCell(grid, p) {
  const start = cellOf(grid, p);
  if (!grid.blocked[start]) return start;
  let best = start, bestD = Infinity;
  for (let c = 0; c < grid.blocked.length; c++) {
    if (grid.blocked[c]) continue;
    const q = centre(grid, c), d = (q.x - p.x) ** 2 + (q.z - p.z) ** 2;
    if (d < bestD) { best = c; bestD = d; }
  }
  return best;
}

function neighbours(grid, c) {
  const i = c % grid.cols, j = Math.floor(c / grid.cols), out = [];
  const free = (x, y) => x >= 0 && y >= 0 && x < grid.cols && y < grid.rows && !grid.blocked[y * grid.cols + x];
  for (let dy = -1; dy <= 1; dy++) {
    for (let dx = -1; dx <= 1; dx++) {
      // A diagonal step needs both sides free, or it would cut a corner of the furniture.
      if ((dx || dy) && free(i + dx, j + dy) && (!dx || !dy || (free(i + dx, j) && free(i, j + dy)))) {
        out.push([(j + dy) * grid.cols + i + dx, dx && dy ? Math.SQRT2 : 1]);
      }
    }
  }
  return out;
}

function push(heap, item) {
  heap.push(item);
  let i = heap.length - 1;
  while (i > 0) {
    const up = (i - 1) >> 1;
    if (heap[up][0] <= heap[i][0]) break;
    [heap[up], heap[i]] = [heap[i], heap[up]];
    i = up;
  }
}

function pop(heap) {
  const top = heap[0], last = heap.pop();
  if (!heap.length) return top;
  heap[0] = last;
  let i = 0;
  for (;;) {
    const l = 2 * i + 1, r = l + 1;
    let m = i;
    if (l < heap.length && heap[l][0] < heap[m][0]) m = l;
    if (r < heap.length && heap[r][0] < heap[m][0]) m = r;
    if (m === i) return top;
    [heap[m], heap[i]] = [heap[i], heap[m]];
    i = m;
  }
}

function search(grid, start, goal) {
  const came = new Map(), cost = new Map([[start, 0]]), heap = [[0, start]];
  const g = centre(grid, goal);
  while (heap.length) {
    const [, c] = pop(heap);
    if (c === goal) return came;
    for (const [next, step] of neighbours(grid, c)) {
      const total = cost.get(c) + step;
      if (total >= (cost.get(next) ?? Infinity)) continue;
      cost.set(next, total);
      came.set(next, c);
      const q = centre(grid, next);
      push(heap, [total + Math.hypot(q.x - g.x, q.z - g.z) / CELL, next]);
    }
  }
  return null;
}

function clearLine(grid, a, b) {
  const steps = Math.max(1, Math.ceil(Math.hypot(b.x - a.x, b.z - a.z) / (CELL / 2)));
  for (let s = 0; s <= steps; s++) {
    const t = s / steps;
    if (grid.blocked[cellOf(grid, { x: a.x + (b.x - a.x) * t, z: a.z + (b.z - a.z) * t })]) return false;
  }
  return true;
}

/* Drops the waypoints that can be skipped in a straight line. */
function pull(grid, points) {
  const out = [points[0]];
  let from = 0;
  while (from < points.length - 1) {
    let to = points.length - 1;
    while (to > from + 1 && !clearLine(grid, points[from], points[to])) to--;
    out.push(points[to]);
    from = to;
  }
  return out;
}

/* The points to walk through, from and to included. Null when there is no way (the caller then just jumps there). */
export function findPath(grid, from, to) {
  const start = freeCell(grid, from), goal = freeCell(grid, to);
  const came = search(grid, start, goal);
  if (!came) return null;
  const cells = [goal];
  while (cells[0] !== start) cells.unshift(came.get(cells[0]));
  const walk = pull(grid, cells.map((c) => centre(grid, c)));
  // The exact ends are kept; the grid points next to them are dropped when they are on top of them.
  const near = (a, b) => Math.hypot(a.x - b.x, a.z - b.z) < CELL;
  const points = walk.filter((p) => !near(p, from) && !near(p, to));
  return [{ x: from.x, z: from.z }, ...points, { x: to.x, z: to.z }];
}
