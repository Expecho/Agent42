// The virtual office (ADR 0173, 3D view ADR 0183) against DevHost's scripted demo feed (Office__DemoFeed, set in
// playwright.config.mjs): the page opens its stream, shows the demo agents in the 3D scene, mirrors the state in the List view,
// falls back to it without WebGL, and logs no errors.
import { test, expect } from "@playwright/test";

// The sub-actors are "Plotter / reviewer" and "Plotter / tests", so a name is always matched whole.
const exact = (name) => new RegExp("^" + name + "$");
const label = (page, name) => page.locator("#scene .av", { has: page.locator(".av-name", { hasText: exact(name) }) });
const listRow = (page, name) => page.locator("#listBody tr").filter({ has: page.getByRole("cell", { name, exact: true }) });
// The CI runner has no GPU and draws WebGL in software, several times slower than a desktop: these tests get more than the default.
test.describe.configure({ timeout: 90_000 });
// A software or headless GPU chats about performance; that is not a page error.
const DRIVER = /GPU stall|GL Driver Message/;

function watchErrors(page) {
  const errors = [];
  page.on("pageerror", (e) => errors.push(e.message));
  page.on("console", (m) => { if (m.type() === "error" && !DRIVER.test(m.text())) errors.push(m.text()); });
  return errors;
}

async function open(page) {
  await page.goto("/office/");
  await expect(page.locator("#conn")).toHaveClass(/on/);
}

test("the office shows the demo agents, a waiting bubble, the card, and the same state as a list", async ({ page }) => {
  const errors = watchErrors(page);
  await open(page);
  await expect(page.locator("#scene canvas")).toHaveCount(1);
  for (const name of ["Scribe", "Researcher", "Plotter"]) {
    await expect(label(page, name)).toHaveCount(1, { timeout: 30_000 });
  }

  // A canvas agent is asking the owner: its label waits with a "?" bubble.
  const waiting = page.locator('#scene .av[data-state="waiting"]').first();
  await expect(waiting).toBeVisible({ timeout: 30_000 });
  await expect(waiting.locator(".av-bubble")).toHaveText("?");
  await expect(page.locator('.av[data-id="pet:cat"]')).toHaveCount(1);
  await expect(page.locator("#scene")).toHaveAttribute("data-tod", /day|dusk|night/);

  // The card opens from the label, from the character itself, and with Enter.
  const plotter = label(page, "Plotter");
  const id = await plotter.getAttribute("data-id");
  const card = page.locator("#card");
  const opens = (how) => expect(async () => {
    await page.keyboard.press("Escape");
    await how();
    await expect(card.locator("strong")).toHaveText("Plotter", { timeout: 500 });
  }).toPass({ timeout: 30_000 });
  await opens(() => plotter.locator(".av-name").click({ timeout: 10_000 }));
  await opens(async () => {
    const at = await page.evaluate((avatar) => window.officeScene.screenPoint(avatar), id);
    await page.mouse.click(at.x, at.y);
  });
  await opens(async () => { await plotter.focus(); await page.keyboard.press("Enter"); });
  // The values are readable: the labels do not squeeze their column to one letter a line.
  const widths = await card.locator("dd").evaluateAll((cells) => cells.map((c) => c.getBoundingClientRect().width));
  expect(Math.min(...widths)).toBeGreaterThan(60);
  await page.keyboard.press("Escape");
  await expect(card).toBeHidden();

  // The List view is the same data, with links built from ids, and the scene stops drawing.
  await page.locator("#viewList").click();
  await expect(page.locator("#listView")).toBeVisible();
  await expect(page.locator("#scene")).toHaveAttribute("data-render", "off");
  await expect(listRow(page, "Scribe")).toHaveCount(1);
  await expect(listRow(page, "Plotter").locator("a")).toHaveAttribute("href", /^\/canvas\/\?c=demo/, { timeout: 30_000 });

  // The demo plays a failing turn: an alert is announced in the live region.
  await expect(page.locator("#live")).toContainText(/Failed|waiting for you/, { timeout: 40_000 });
  expect(errors).toEqual([]);
});

async function expectListFallback(page) {
  await expect(page.locator("#listView")).toBeVisible();
  await expect(page.locator("#viewScene")).toBeDisabled();
  await expect(page.locator("#sceneNote")).toContainText("unavailable");
  await expect(listRow(page, "Scribe")).toHaveCount(1, { timeout: 30_000 });
}

test("fallback: without WebGL the List view is the office", async ({ page }) => {
  const errors = [];
  page.on("pageerror", (e) => errors.push(e.message));
  await page.addInitScript(() => {
    const real = HTMLCanvasElement.prototype.getContext;
    HTMLCanvasElement.prototype.getContext = function (type, ...rest) {
      return String(type).startsWith("webgl") ? null : real.call(this, type, ...rest);
    };
  });
  await open(page);
  await expectListFallback(page);
  expect(errors).toEqual([]);
});

test("fallback: a lost WebGL context switches to the List view", async ({ page }) => {
  await open(page);
  await expect(page.locator("#scene canvas")).toHaveCount(1);
  await page.evaluate(() => document.querySelector("#scene canvas").getContext("webgl2").getExtension("WEBGL_lose_context").loseContext());
  await expectListFallback(page);
});

test("fallback: a scene script that does not load leaves the List view", async ({ page }) => {
  const errors = [];
  page.on("pageerror", (e) => errors.push(e.message));
  await page.route("**/office/vendor/*.js", (route) => route.abort());
  await open(page);
  await expectListFallback(page);
  await expect(page.locator("#sceneNote")).toContainText("did not load");
  expect(errors).toEqual([]);
});

test("camera: a drag or wheel that starts on a label moves the view, and a hidden tab draws nothing", async ({ page }) => {
  await open(page);
  const cat = page.locator('.av[data-id="pet:cat"]');
  await expect(cat).toBeVisible();
  const where = () => page.evaluate(() => window.officeScene.screenPoint("pet:cat"));
  const resident = label(page, "Scribe");
  await expect(resident).toBeVisible({ timeout: 30_000 });
  const before = await where();
  const from = await resident.boundingBox();
  await page.mouse.move(from.x + from.width / 2, from.y + from.height / 2);
  await page.mouse.wheel(0, -600);
  await page.mouse.down();
  await page.mouse.move(from.x + 250, from.y + 40, { steps: 8 });
  await page.mouse.up();
  const after = await where();
  expect(Math.hypot(after.x - before.x, after.y - before.y)).toBeGreaterThan(60);
  await expect(page.locator("#card")).toBeHidden();

  await page.evaluate(() => {
    Object.defineProperty(document, "hidden", { configurable: true, get: () => true });
    document.dispatchEvent(new Event("visibilitychange"));
  });
  await expect(page.locator("#scene")).toHaveAttribute("data-render", "off");
});

test("on a phone the scene is created on first show, with the agents that already exist", async ({ page }) => {
  const errors = watchErrors(page);
  await page.setViewportSize({ width: 400, height: 800 });
  await open(page);
  await expect(listRow(page, "Scribe")).toHaveCount(1, { timeout: 30_000 });
  await expect(page.locator("#scene canvas")).toHaveCount(0);

  await page.locator("#viewScene").click();
  await expect(page.locator("#scene canvas")).toHaveCount(1);
  await expect(label(page, "Scribe")).toHaveCount(1);
  expect(errors).toEqual([]);
});

test("reduced motion: nothing is drawn between changes", async ({ page }) => {
  await page.emulateMedia({ reducedMotion: "reduce" });
  await open(page);
  await expect(label(page, "Scribe")).toHaveCount(1, { timeout: 30_000 });
  const modes = new Set();
  for (let i = 0; i < 20; i++) {
    modes.add(await page.locator("#scene").getAttribute("data-render"));
    await page.waitForTimeout(150);
  }
  expect(modes.has("ambient")).toBe(false);
  await expect(page.locator("#scene")).toHaveAttribute("data-render", "off");
});

// ADR 0183: the floor plan is pure, so it is checked in the page without a renderer. Every walk between a desk, a seat, a station and
// a lounge spot exists and never goes through furniture, with a few agents and with many.
test("layout: every walk goes around the furniture for 1, 10 and 40 agents", async ({ page }) => {
  await page.goto("/office/");
  const problems = await page.evaluate(async () => {
    const L = await import("/office/scene/layout.js");
    const found = [];
    for (const count of [1, 10, 40]) {
      const layout = L.createLayout(count);
      const targets = layout.desks.map((d, i) => ["desk " + i, d.seat]);
      for (const name of Object.keys(L.STATIONS)) for (let n = 0; n < 10; n++) targets.push([name + " " + n, L.standPoint(name, n)]);
      L.LOUNGE_SPOTS.forEach((p, i) => targets.push(["lounge " + i, p]));
      L.PET_SPOTS.forEach((p, i) => targets.push(["pet " + i, p]));
      for (let k = 0; k < L.MAX_ROOMS; k++) {
        targets.push(["review " + k, L.room(k).review]);
        for (let s = 0; s < L.SEATS; s++) targets.push(["seat " + k + "." + s, L.seat(k, s)]);
      }
      for (const p of L.PLANTS.concat(L.LAMPS, L.DOOR_POSTS)) if (!layout.inside(p)) found.push(count + ": a prop is not in the way at " + p.x + "," + p.z);
      const home = layout.desks[0].seat;
      for (const [name, to] of targets) {
        if (layout.inside(to) || to.x < 0 || to.x > layout.width || to.z < 0 || to.z > layout.depth) found.push(count + ": bad spot " + name);
        for (const from of [home, L.STATIONS.door]) {
          const path = layout.path(from, to);
          if (!path) { found.push(count + ": no path to " + name); continue; }
          for (let i = 1; i < path.length; i++) {
            const a = path[i - 1], b = path[i], steps = Math.ceil(Math.hypot(b.x - a.x, b.z - a.z) / 0.05) || 1;
            for (let s = 0; s <= steps; s++) {
              if (layout.inside({ x: a.x + (b.x - a.x) * s / steps, z: a.z + (b.z - a.z) * s / steps })) {
                found.push(count + ": through furniture to " + name);
                s = steps; i = path.length;
              }
            }
          }
        }
      }
    }
    return found;
  });
  expect(problems).toEqual([]);
});

// ADR 0183: the label placement is pure. Many avatars standing on one spot get labels that do not cover each other, and the one
// waiting for the owner keeps the place right above its head.
test("labels: a crowded station has no overlapping labels", async ({ page }) => {
  await page.goto("/office/");
  const result = await page.evaluate(async () => {
    const L = await import("/office/scene/labels.js");
    const items = Array.from({ length: 12 }, (_, i) => ({ id: "a" + i, x: 300 + (i % 3) * 8, y: 400 + (i % 2) * 4, w: 70, h: 40, compactH: 26, priority: i === 7 ? 5 : 1, idle: i !== 7 }));
    const boxes = [...L.placeLabels(items)];
    const covered = boxes.filter(([id, a]) => boxes.some(([other, b]) => id !== other && L.overlaps(a, b))).length;
    const first = L.placeLabels(items).get("a7");
    return { placed: boxes.length, covered, firstY: first.y, compact: boxes.filter(([, b]) => b.compact).length };
  });
  expect(result.placed).toBe(12);
  expect(result.covered).toBe(0);
  expect(result.firstY).toBe(364);
  expect(result.compact).toBe(11);
});

// The renderer on its own element: it builds, shows two agents in a room and on a desk, and logs nothing.
test("renderer: places agents and a team room on a test element", async ({ page }) => {
  const errors = [];
  page.on("pageerror", (e) => errors.push(e.message));
  page.on("console", (m) => { if (m.type() === "error") errors.push(m.text()); });
  await page.goto("/office/");
  await page.evaluate(async () => {
    const { createRenderer } = await import("/office/scene/renderer.js");
    const mount = document.createElement("div");
    mount.id = "probe";
    mount.style.cssText = "position:fixed;left:0;top:0;width:900px;height:600px;z-index:99";
    document.body.appendChild(mount);
    const scene = createRenderer(mount);
    scene.setRoom({ id: "room:x", name: "Test team", state: "working" });
    scene.place({ id: "agent:one", kind: "stored", name: "One" });
    scene.place({ id: "fleet:two", kind: "fleet", name: "Two", room: "room:x" });
    scene.moveTo("agent:one", "library");
    scene.setState("agent:one", "waiting", "Waiting for you");
    window.__probe = scene;
  });
  await expect(page.locator("#probe .av[data-id='agent:one'] .av-bubble")).toHaveText("?");
  await expect(page.locator("#probe .av[data-id='fleet:two'] .av-name")).toHaveText("Two");
  await expect(page.locator("#probe .room-label")).toHaveText("Test team");
  await page.screenshot({ path: "test-results/office-renderer.png", clip: { x: 0, y: 0, width: 900, height: 600 } });
  await page.evaluate(() => window.__probe.destroy());
  await expect(page.locator("#probe .av")).toHaveCount(0);
  expect(errors.filter((e) => !/GPU stall|GL Driver Message/.test(e))).toEqual([]);
});

// ADR 0184: a client session sits under its canvas key, shows its subagents as a count, and can wait for the owner.
test("client sessions: under their key, with a subagent badge and a waiting state", async ({ page }) => {
  await open(page);
  const session = (repo) => page.locator("#roster li").filter({ has: page.locator(".roster__name", { hasText: exact(repo) }) });
  await expect(session("agent42")).toHaveClass(/roster__child/, { timeout: 40_000 });
  await expect(session("agent42").locator(".roster__caption")).toContainText(/Claude Code .*\+2 subagents/, { timeout: 40_000 });
  await expect(session("website")).toHaveAttribute("data-state", "waiting", { timeout: 40_000 });
  await expect(label(page, "agent42").locator(".av-badge")).toHaveText("+2", { timeout: 40_000 });
});

// The roster puts the ones that need the owner first; a click turns the camera to that agent and its card stays open.
test("roster: ordered by urgency, and a row focuses its agent and keeps the card open", async ({ page }) => {
  await open(page);
  const row = page.locator("#roster li").filter({ has: page.locator(".roster__name", { hasText: exact("Plotter") }) });
  await expect(row).toHaveAttribute("data-state", "waiting", { timeout: 40_000 });
  await expect(row.locator(".roster__time")).toHaveText(/^\d+ (s|min)$/);
  await expect(row.locator("a")).toHaveAttribute("href", /^\/canvas\/\?c=demo/);

  const ranks = await page.locator("#roster li:not(.roster__child)").evaluateAll((rows) => {
    const rank = { waiting: 0, alert: 1, working: 2, thinking: 2, reviewing: 2, away: 3, done: 4, idle: 5 };
    return rows.map((r) => rank[r.getAttribute("data-state")]);
  });
  expect(ranks).toEqual([...ranks].sort((a, b) => a - b));

  const id = await row.getAttribute("data-id");
  await row.locator("button").click();
  await expect(page.locator("#card strong")).toHaveText("Plotter");
  await expect(async () => {
    const stage = await page.locator("#scene").boundingBox();
    const at = await page.evaluate((avatar) => window.officeScene.screenPoint(avatar), id);
    expect(Math.abs(at.x - stage.x - stage.width / 2)).toBeLessThan(60);
    expect(Math.abs(at.y - stage.y - stage.height / 2)).toBeLessThan(60);
  }).toPass({ timeout: 10_000 });
  await expect(page.locator("#card")).toBeVisible();
});

// ADR 0185: the logbook, filled by DevHost's demo entries. The delete test takes the one entry no other test looks at.
const entry = (page, title) => page.locator("#logbookView .log-entry").filter({ hasText: title });

test("logbook: listed by day, searched, filtered, and its text is never markup", async ({ page }) => {
  const errors = watchErrors(page);
  await open(page);
  const side = page.locator("#logbookSide");
  // Another spec's background run may be logged above it.
  await expect(side.locator("li", { hasText: "Compare three static site generators" })).toHaveCount(1, { timeout: 30_000 });
  await side.getByRole("button", { name: "Open logbook" }).click();
  await expect(page).toHaveURL(/\/office\/\?view=logbook$/);
  await expect(page.locator("#scene")).toHaveAttribute("data-render", "off");

  const importer = entry(page, "Refactor the importer");
  await expect(importer).toContainText("Plotter / reviewer · Outside agent · website");
  await expect(importer.locator(".log-entry__text")).toBeHidden();
  await importer.locator("summary").click();
  await expect(importer.locator(".log-entry__text")).toHaveText("Split the parser. <b>Two tests</b> still fail on Windows.");
  await expect(importer.locator("a")).toHaveAttribute("rel", "noopener noreferrer");

  await page.getByLabel("Search the logbook").fill("HUGO");
  await expect(page.locator("#logbookView .log-entry")).toHaveCount(1);
  await expect(entry(page, "Compare three static site generators").locator("a")).toHaveAttribute("href", "/fleet/?task=demo");
  await page.getByLabel("Search the logbook").fill("");
  await page.getByLabel("Outcome").selectOption("partial");
  await expect(page.locator("#logbookView .log-entry")).toHaveCount(1);
  await page.getByLabel("Kind of work").selectOption("reminder");
  await expect(page.locator("#logbookView .logbook__note").last()).toHaveText("Nothing matches.");

  // Opening it was the visit: nothing is new any more.
  await expect(side.locator(".logbook-side__count")).toHaveText("");
  await page.locator("#viewList").click();
  await expect(page).toHaveURL(/\/office\/$/);
  await expect(page.locator("#logbookView")).toBeHidden();
  expect(errors).toEqual([]);
});

test("logbook: a delete is confirmed first, and a link opens one entry", async ({ page }) => {
  await page.goto("/office/?view=logbook");
  const failed = entry(page, "Summarise the release notes");
  await expect(failed).toHaveCount(1, { timeout: 30_000 });
  await failed.locator("summary").click();
  await failed.getByRole("button", { name: "Delete" }).click();
  await failed.getByRole("button", { name: "Keep" }).click();
  await expect(failed).toHaveCount(1);
  await failed.getByRole("button", { name: "Delete" }).click();
  await failed.getByRole("button", { name: "Yes, delete" }).click();
  await expect(failed).toHaveCount(0);

  const id = await entry(page, "Check the backup report").getAttribute("data-id");
  await page.goto("/office/?view=logbook&log=" + id);
  await expect(entry(page, "Check the backup report").locator(".log-entry__text")).toBeVisible();

  // Deleting the entry shown above the list leaves room for the next linked one.
  const seeded = await page.evaluate(async () => (await (await fetch("/api/logbook")).json()).entries.find((e) => e.title === "Check the backup report"));
  await page.route("**/api/logbook?*", (route) => route.fulfill({ json: { entries: [], next: null, lastSeenAt: null, projects: [] } }));
  await page.route("**/api/logbook/" + id, (route) => (route.request().method() === "DELETE" ? route.fulfill({ status: 204 }) : route.fulfill({ json: seeded })));
  await page.goto("/office/?view=logbook&log=" + id);
  await entry(page, "Check the backup report").getByRole("button", { name: "Delete" }).click();
  await entry(page, "Check the backup report").getByRole("button", { name: "Yes, delete" }).click();
  await expect(entry(page, "Check the backup report")).toHaveCount(0);
  await page.locator("#logbookSide .logbook-side__entry", { hasText: "Check the backup report" }).click();
  await expect(entry(page, "Check the backup report").locator(".log-entry__text")).toBeVisible();
  await page.unrouteAll();

  await page.goto("/office/?view=logbook&log=202601-" + "0".repeat(32));
  await expect(page.locator("#logbookView")).toContainText("The linked entry no longer exists.");
});

test("logbook: the filing cabinets and their sign open it, and the sign counts what is new", async ({ page }) => {
  const errors = watchErrors(page);
  const at = new Date().toISOString();
  const fake = (id) => ({ id, kind: "agent", author: "Plotter", title: "Entry " + id, summary: "", outcome: "done", links: [], startedAt: at, finishedAt: at, runs: 1 });
  let seen = null;
  await page.route("**/api/logbook", (route) => route.fulfill({ json: { entries: [fake("a"), fake("b")], next: null, lastSeenAt: seen, projects: [] } }));
  await page.route("**/api/logbook?*", (route) => route.fulfill({ json: { entries: [fake("a"), fake("b")], next: null, lastSeenAt: seen, projects: [] } }));
  await page.route("**/api/logbook/seen", (route) => { seen = at; return route.fulfill({ status: 204 }); });
  await open(page);
  const sign = page.locator("#scene .place[data-pick]");
  await expect(sign).toHaveText("Logbook \u00b7 2 new", { timeout: 30_000 });

  // The cabinets themselves, under a pointer that shows they can be clicked.
  await expect(async () => {
    const spot = await page.evaluate(() => window.officeScene.screenPoint("furniture:logbook"));
    await page.mouse.move(spot.x, spot.y);
    await expect(page.locator("#scene canvas")).toHaveCSS("cursor", "pointer", { timeout: 500 });
    await page.mouse.click(spot.x, spot.y);
    await expect(page.locator("#logbookView")).toBeVisible({ timeout: 1000 });
  }).toPass({ timeout: 30_000 });
  await expect(entry(page, "Entry a")).toHaveCount(1);

  // It was visited, so the count is gone, and the sign works too.
  await page.locator("#viewScene").click();
  await expect(sign).toHaveText("Logbook");
  await sign.click();
  await expect(page.locator("#logbookView")).toBeVisible();
  expect(errors).toEqual([]);
});

test("logbook: an entry is pinned to a canvas, with a warning when that canvas is shared", async ({ page, request }) => {
  const create = async (title) => (await (await request.post("/api/canvases", { data: { title } })).json()).id;
  const own = await create("Pin private"), shared = await create("Pin shared");
  try {
    await request.put(`/api/canvases/${shared}/share`, { data: { enabled: true, includeHtmlAndImages: false } });
    await page.goto("/office/?view=logbook");
    const item = entry(page, "Refactor the importer");
    await item.locator("summary").click({ timeout: 30_000 });
    await item.getByRole("button", { name: "Pin to canvas" }).click();
    const confirm = item.getByRole("button", { name: "Pin", exact: true });
    await expect(confirm).toBeDisabled();
    // Off until the answer about the share link is in, and on with a note when there is none.
    let answer;
    const held = new Promise((resolve) => { answer = resolve; });
    await page.route(`**/api/canvases/${own}/share`, async (route) => { await held; await route.fulfill({ status: 500 }); });
    const asking = page.waitForRequest(`**/api/canvases/${own}/share`);
    await item.getByLabel("Canvas").selectOption(own);
    await asking;
    await expect(confirm).toBeDisabled();
    answer();
    await expect(item).toContainText("Could not check whether this canvas is shared.");
    await expect(confirm).toBeEnabled();
    await page.unroute(`**/api/canvases/${own}/share`);

    await item.getByLabel("Canvas").selectOption(shared);
    await expect(item).toContainText("anyone with the link can read the entry");
    await item.getByLabel("Canvas").selectOption(own);
    await expect(confirm).toBeEnabled();
    await expect(item).not.toContainText("anyone with the link");
    await confirm.click();
    await item.getByRole("link", { name: "Pinned. Open the canvas" }).click();

    await expect(page).toHaveURL(/\/canvas\//);
    await expect(page.getByText("Refactor the importer").first()).toBeVisible({ timeout: 30_000 });
    const back = page.getByRole("link", { name: "Open in the logbook" });
    await expect(back).toHaveAttribute("href", /\/office\/\?view=logbook&log=\d{6}-/);
  } finally {
    for (const id of [own, shared]) await request.delete("/api/canvases/" + id);
  }
});

test("logbook: works without WebGL", async ({ page }) => {
  await page.addInitScript(() => {
    const real = HTMLCanvasElement.prototype.getContext;
    HTMLCanvasElement.prototype.getContext = function (type, ...rest) {
      return String(type).startsWith("webgl") ? null : real.call(this, type, ...rest);
    };
  });
  await page.goto("/office/?view=logbook");
  await expect(entry(page, "Check the backup report")).toHaveCount(1, { timeout: 30_000 });
  await expect(page.locator("#logbookView")).toBeVisible();
});
