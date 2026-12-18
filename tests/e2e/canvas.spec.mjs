// Canvas owner page (ADR 0166, plan-canvas S8), against the offline DevHost (it serves the canvas MCP surface and keeps
// widget content in memory). The flow is the real one: the owner mints an agent key through the owner API, an outside
// agent writes through /api/canvas-mcp with that key, and the page shows it live.
import { test, expect } from "@playwright/test";

let rpcId = 0;

// One streamable-HTTP MCP call. The server may answer with JSON or with a single SSE `message` event; handle both.
async function rpc(request, key, session, method, params) {
  const headers = {
    "content-type": "application/json",
    accept: "application/json, text/event-stream",
    "x-api-key": key,
  };
  if (session) headers["mcp-session-id"] = session;
  const res = await request.post("/api/canvas-mcp", { headers, data: { jsonrpc: "2.0", id: ++rpcId, method, params } });
  expect(res.ok(), `${method}: ${res.status()}`).toBeTruthy();
  const text = await res.text();
  const json = text.trimStart().startsWith("{") ? text : text.split("\n").find((l) => l.startsWith("data:"))?.slice(5);
  return { body: JSON.parse(json), session: res.headers()["mcp-session-id"] ?? session };
}

async function mcpSession(request, key) {
  const init = await rpc(request, key, null, "initialize", {
    protocolVersion: "2025-03-26",
    capabilities: {},
    clientInfo: { name: "e2e", version: "1" },
  });
  const session = init.session;
  const headers = { "content-type": "application/json", accept: "application/json, text/event-stream", "x-api-key": key };
  if (session) headers["mcp-session-id"] = session;
  await request.post("/api/canvas-mcp", { headers, data: { jsonrpc: "2.0", method: "notifications/initialized" } });
  const call = async (name, args) => {
    const r = await rpc(request, key, session, "tools/call", { name, arguments: args });
    expect(r.body.result?.isError, JSON.stringify(r.body)).toBeFalsy();
    return JSON.parse(r.body.result.content[0].text);
  };
  // The raw JSON-RPC response, for a call that is expected to be refused.
  call.raw = async (name, args) => (await rpc(request, key, session, "tools/call", { name, arguments: args })).body;
  return call;
}

test("a widget written over MCP appears live, survives a reload, and a drag persists", async ({ page, request }) => {
  const stamp = Date.now();
  const minted = await request.post("/api/canvas-agents", {
    data: { name: `e2e-agent-${stamp}`, allCanvases: true, canvasIds: [], canCreate: true },
  });
  expect(minted.status()).toBe(201);
  const { apiKey } = await minted.json();
  expect(apiKey).toBeTruthy();

  const call = await mcpSession(request, apiKey);
  const created = await call("canvas_create", { title: `E2E ${stamp}` });
  const canvasId = created.canvasId;
  expect(created.url).toContain(`/canvas/?canvas=${canvasId}`);

  await call("canvas_add_widget", { canvasId, kind: "markdown", title: "First", content: "# Hello from the agent\n\nsome **bold** text" });

  const consoleErrors = [];
  page.on("pageerror", (e) => consoleErrors.push(String(e)));

  await page.goto(`/canvas/?canvas=${canvasId}`);
  const first = page.locator('.widget[data-kind="markdown"]');
  await expect(first).toContainText("Hello from the agent");
  await expect(first.locator(".w-badge")).toContainText(`e2e-agent-${stamp}`);
  await expect(page.locator("#conn")).toHaveClass(/on/);

  // LIVE: a second widget, added while the page is open, shows up without a reload.
  await call("canvas_add_widget", {
    canvasId, kind: "status", title: "Build", content: JSON.stringify({ state: "ok", label: "Build passed", detail: "in 2m" }),
  });
  const status = page.locator('.widget[data-kind="status"]');
  await expect(status).toContainText("Build passed");

  // Reload: both safe widgets come back from the server.
  await page.reload();
  await expect(page.locator('.widget[data-kind="markdown"]')).toContainText("Hello from the agent");
  await expect(page.locator('.widget[data-kind="status"]')).toContainText("Build passed");

  // The usage meter (ADR 0166 amendment, quotas): bytes of content and canvases against their caps.
  await expect(page.locator("#usage")).toHaveText(/\d+\.\d \/ 100\.0 MB · \d+ \/ 50 canvases/);

  // Drag the markdown widget by its header: three columns right, two rows down.
  const head = page.locator('.widget[data-kind="markdown"] .w-head');
  const before = await page.locator('.widget[data-kind="markdown"]').boundingBox();
  const hb = await head.boundingBox();
  const startX = hb.x + 40, startY = hb.y + hb.height / 2;
  const patched = page.waitForResponse((r) => r.request().method() === "PATCH" && /\/widgets\//.test(r.url()));
  await page.mouse.move(startX, startY);
  await page.mouse.down();
  await page.mouse.move(startX + 100, startY + 40, { steps: 5 });
  await page.mouse.move(startX + 3 * 72, startY + 2 * 36, { steps: 5 });
  await page.mouse.up();
  expect((await patched).ok()).toBeTruthy();

  const moved = await page.locator('.widget[data-kind="markdown"]').boundingBox();
  expect(Math.round(moved.x - before.x)).toBe(3 * 72);
  expect(Math.round(moved.y - before.y)).toBe(2 * 36);

  await page.reload();
  const after = await page.locator('.widget[data-kind="markdown"]').boundingBox();
  expect(Math.round(after.x - before.x)).toBe(3 * 72);
  expect(Math.round(after.y - before.y)).toBe(2 * 36);

  expect(consoleErrors, "page errors").toEqual([]);
});

test("the Agents drawer shows a new key once", async ({ page, context }) => {
  await context.grantPermissions(["clipboard-read", "clipboard-write"]);
  await page.goto("/canvas/");
  await page.locator("#agentsBtn").click();
  await page.getByRole("button", { name: "+ New agent" }).click();
  await page.getByLabel("Agent name").fill("drawer-agent");
  await page.getByRole("button", { name: "Create agent" }).click();

  const key = page.getByLabel("API key");
  await expect(key).toBeVisible();
  const keyValue = await key.inputValue();
  expect(keyValue.length).toBeGreaterThan(16);

  // ADR 0166 amendment (agent guide): "Copy setup prompt" puts the MCP URL, the key header and the public guide URL on the clipboard.
  await page.getByRole("button", { name: "Copy setup prompt" }).click();
  await expect(page.getByRole("button", { name: "Copied" })).toBeVisible();
  const prompt = await page.evaluate(() => navigator.clipboard.readText());
  const origin = new URL(page.url()).origin;
  expect(prompt).toContain("MCP URL: " + origin + "/api/canvas-mcp");
  expect(prompt).toContain("X-Api-Key: " + keyValue);
  expect(prompt).toContain(origin + "/shared/canvas-agent-guide.md");

  await page.getByRole("button", { name: "I have saved it" }).click();
  await expect(page.getByLabel("API key")).toHaveCount(0);
  await expect(page.locator(".agent", { hasText: "drawer-agent" })).toBeVisible();

  // Clean up: deleting goes through the page's own confirmation dialog, not window.confirm.
  await page.locator(".agent", { hasText: "drawer-agent" }).getByRole("button", { name: "Delete" }).click();
  await page.locator("#dlgOk").click();
  await expect(page.locator(".agent", { hasText: "drawer-agent" })).toHaveCount(0);
});

// Idle retention (ADR 0166 amendment): OFF by default; choosing a preset shows the deletion warning and survives a reload; back to
// "never" clears it. The page uses a native select and a note, never window.alert/confirm/prompt.
test("retention is off by default; a preset shows the warning and persists", async ({ page }) => {
  page.on("dialog", (d) => { throw new Error("native dialog: " + d.message()); });
  await page.goto("/canvas/");
  await page.getByRole("button", { name: "+ New" }).first().click();
  await page.locator("#dlgInput").fill("retention board");
  await page.locator("#dlgOk").click();

  // Retention and Delete live in the page header's "..." menu (the chat/fleet shell); a <details> stays open until an outside click.
  const menu = page.locator("details.more-menu summary");
  await menu.click();
  const select = page.locator("#retentionSelect");
  await expect(select).toBeEnabled();
  await expect(select).toHaveValue("0");
  await expect(page.locator("#retentionNote")).toBeHidden();

  await select.selectOption("90");
  await expect(page.locator("#retentionNote")).toContainText("deleted after 90 days");
  await expect(page.locator("#retentionNote")).toContainText("all of its widgets");

  await page.reload();
  await menu.click();
  await expect(page.locator("#retentionSelect")).toHaveValue("90");

  await page.locator("#retentionSelect").selectOption("0");
  await expect(page.locator("#retentionNote")).toBeHidden();

  // Clean up through the page's own confirmation dialog.
  await expect(page.locator("#deleteBtn")).toBeVisible();
  await page.locator("#deleteBtn").click();
  await page.locator("#dlgOk").click();
});

// Widget expiry (ADR 0166 amendment): opt-in, default never. The owner picks "Remove after 7 days" in the widget header and sees the
// badge; it survives a reload and an agent's own TTL (set over MCP) is shown too. The clock cannot be advanced in the browser, so no
// removal is asserted here (CanvasWidgetExpiryTests drives the sweep).
test("widget expiry: default keep, the owner picks 7 days and sees the badge, an agent's TTL shows, a question has no menu", async ({ page, request }) => {
  const stamp = Date.now();
  const minted = await request.post("/api/canvas-agents", {
    data: { name: `e2e-expiry-${stamp}`, allCanvases: true, canvasIds: [], canCreate: true },
  });
  expect(minted.status()).toBe(201);
  const { apiKey } = await minted.json();
  const call = await mcpSession(request, apiKey);
  const { canvasId } = await call("canvas_create", { title: `Expiry ${stamp}` });
  await call("canvas_add_widget", { canvasId, kind: "markdown", title: "Plain", content: "stays" });
  const timed = await call("canvas_add_widget", { canvasId, kind: "markdown", title: "Timed", content: "short lived", expireAfterHours: 5 });
  await call("canvas_add_widget", {
    canvasId, kind: "question", title: "Q",
    content: JSON.stringify({ prompt: "Go?", type: "choice", choices: [{ id: "y", label: "Yes" }, { id: "n", label: "No" }], expiresInMinutes: 60 }),
  });

  await page.goto(`/canvas/?canvas=${canvasId}`);
  const plain = page.locator('.widget[data-widget]', { hasText: "stays" });
  const shortLived = page.locator(`.widget[data-widget="${timed.widgetId}"]`);
  await expect(plain).toBeVisible();

  // The default is "Keep": no badge. The agent's 5 h shows as its own option and a badge.
  await expect(plain.locator(".w-exp")).toHaveValue("0");
  await expect(plain.locator(".w-expiry")).toBeHidden();
  await expect(shortLived.locator(".w-exp")).toHaveValue("5");
  await expect(shortLived.locator(".w-expiry")).toContainText("removes in 5 h");
  await expect(page.locator('.widget[data-kind="question"] .w-exp')).toBeHidden();

  // The owner picks 7 days: the PATCH goes out, the badge appears, and a reload keeps it.
  const patched = page.waitForResponse((r) => r.request().method() === "PATCH" && /\/widgets\//.test(r.url()));
  await plain.locator(".w-exp").selectOption("168");
  expect((await patched).ok()).toBeTruthy();
  await expect(plain.locator(".w-expiry")).toContainText("removes in 7 d");
  await page.reload();
  await expect(plain.locator(".w-exp")).toHaveValue("168");
  await expect(plain.locator(".w-expiry")).toContainText("removes in 7 d");

  // Back to "Keep" clears it.
  await plain.locator(".w-exp").selectOption("0");
  await expect(plain.locator(".w-expiry")).toBeHidden();
  await page.reload();
  await expect(plain.locator(".w-exp")).toHaveValue("0");
});

// The link a chat writes: /canvas/?c={canvas}&w={widget} (plan canvas-chat-push). The old ?canvas= link keeps working.
test("a chat link focuses and highlights its widget; a missing widget is a notice; ?canvas= still opens", async ({ page, request }) => {
  const stamp = Date.now();
  const minted = await request.post("/api/canvas-agents", {
    data: { name: `e2e-link-${stamp}`, allCanvases: true, canvasIds: [], canCreate: true },
  });
  const { apiKey } = await minted.json();
  const call = await mcpSession(request, apiKey);
  const { canvasId } = await call("canvas_create", { title: `Linked ${stamp}` });
  await call("canvas_add_widget", { canvasId, kind: "text", title: "Top", content: "first", y: 0 });
  const far = await call("canvas_add_widget", { canvasId, kind: "text", title: "Far down", content: "the target", y: 60 });
  const widgetId = far.widgetId ?? far.widget?.id ?? far.id;
  expect(widgetId, JSON.stringify(far)).toBeTruthy();

  await page.goto(`/canvas/?c=${canvasId}&w=${widgetId}`);
  const target = page.locator(`.widget[data-widget="${widgetId}"]`);
  await expect(target).toContainText("the target");
  await expect(target).toHaveClass(/focus/);
  // Panned into view: the widget sits inside the viewport although it is 60 rows down.
  const vp = await page.locator("#viewport").boundingBox();
  const box = await target.boundingBox();
  expect(box.y).toBeGreaterThanOrEqual(vp.y - 1);
  expect(box.y + box.height).toBeLessThanOrEqual(vp.y + vp.height + 1);
  await expect(page.locator("#toast")).toBeHidden();

  // A widget that does not exist: the canvas still opens, with an in-page notice.
  await page.goto(`/canvas/?c=${canvasId}&w=wgt_does_not_exist`);
  await expect(page.locator('.widget[data-kind="text"]').first()).toBeVisible();
  await expect(page.locator("#toast")).toContainText("That widget no longer exists");
  await expect(page.locator(".widget.focus")).toHaveCount(0);

  // The MCP link format still works.
  await page.goto(`/canvas/?canvas=${canvasId}`);
  await expect(page.locator(".widget", { hasText: "the target" })).toHaveCount(1);
  await expect(page.locator("#toast")).toBeHidden();
});

// A 1x1 PNG, base64: the image path is an upload through the MCP tool, served back by the owner route.
const PNG_1X1 =
  "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR4nGP4z8DwHwAFAAH/q842iQAAAABJRU5ErkJggg==";

test("an html widget runs sandboxed and cannot reach the page; an uploaded image renders (AC19)", async ({ page, request }) => {
  const stamp = Date.now();
  const minted = await request.post("/api/canvas-agents", {
    data: { name: `e2e-html-${stamp}`, allCanvases: true, canvasIds: [], canCreate: true },
  });
  const { apiKey } = await minted.json();
  const call = await mcpSession(request, apiKey);
  const { canvasId } = await call("canvas_create", { title: `Frames ${stamp}` });

  // The page's own state the widget must not be able to read or change.
  const probe = `
    <p id="out">pending</p>
    <script>
      const out = [];
      const tryIt = (name, fn) => { try { const v = fn(); out.push(name + ":ok:" + String(v)); } catch (e) { out.push(name + ":blocked"); } };
      tryIt("parent.cookie", () => parent.document.cookie);
      tryIt("top.document", () => window.top.document.title);
      tryIt("parent.mark", () => { parent.document.body.setAttribute("data-pwned", "1"); return "set"; });
      tryIt("storage", () => localStorage.length);
      fetch("/api/canvases").then(() => out.push("fetch:ok"), () => out.push("fetch:blocked")).finally(() => {
        document.getElementById("out").textContent = out.join("|");
      });
    </script>`;
  await call("canvas_add_widget", { canvasId, kind: "html", title: "Probe", content: probe, w: 6, h: 6 });
  await call("canvas_add_widget", { canvasId, kind: "image", title: "Pixel", imageBase64: PNG_1X1 });

  await page.goto(`/canvas/?canvas=${canvasId}`);

  const frameEl = page.locator('.widget[data-kind="html"] iframe');
  await expect(frameEl).toHaveCount(1);
  expect(await frameEl.getAttribute("sandbox")).toBe("allow-scripts");
  const src = await frameEl.getAttribute("src");
  expect(src).toContain("/frame?");

  // Everything the widget tried was blocked, and the page around it is untouched.
  const inner = page.frameLocator('.widget[data-kind="html"] iframe').locator("#out");
  await expect(inner).toContainText("fetch:", { timeout: 15000 });
  const result = await inner.textContent();
  expect(result).toContain("parent.cookie:blocked");
  expect(result).toContain("top.document:blocked");
  expect(result).toContain("parent.mark:blocked");
  expect(result).toContain("storage:blocked");
  expect(result).toContain("fetch:blocked");
  expect(result).not.toContain(":ok");
  expect(await page.evaluate(() => document.body.getAttribute("data-pwned"))).toBeNull();

  // The frame response itself carries the sandbox policy (the header is the safety, not the attribute).
  const framed = await request.get(src);
  expect(framed.status()).toBe(200);
  expect(framed.headers()["content-security-policy"]).toMatch(/^sandbox allow-scripts;.*connect-src 'none'/);
  expect(framed.headers()["x-content-type-options"]).toBe("nosniff");

  // The uploaded image renders through the owner route.
  const img = page.locator('.widget[data-kind="image"] img.w-img');
  await expect(img).toHaveCount(1);
  expect(await img.getAttribute("src")).toContain("/image?");
  await expect.poll(() => img.evaluate((el) => el.complete && el.naturalWidth)).toBeGreaterThan(0);
});

// The public share link (ADR 0166 MR-D, AC18): opened in a FRESH browser context (no cookies, no session), the viewer polls
// the snapshot, shows the safe widgets, hides html and image widgets until the owner ticks the switch, and stops showing
// anything once the link is revoked.
test("a share link shows the canvas read-only in a fresh browser; html appears only with the switch on", async ({ page, request, browser }) => {
  const stamp = Date.now();
  const minted = await request.post("/api/canvas-agents", {
    data: { name: `e2e-share-${stamp}`, allCanvases: true, canvasIds: [], canCreate: true },
  });
  const { apiKey } = await minted.json();
  const call = await mcpSession(request, apiKey);
  const { canvasId } = await call("canvas_create", { title: `Shared ${stamp}` });
  await call("canvas_add_widget", { canvasId, kind: "text", title: "Note", content: "visible to the recipient" });
  await call("canvas_add_widget", { canvasId, kind: "html", title: "Page", content: "<p id=\"hello\">html from an agent</p>", w: 6, h: 6 });

  // The owner makes the link in the page itself: a Share panel, no browser dialogs.
  await page.goto(`/canvas/?canvas=${canvasId}`);
  await page.locator("#shareBtn").click();
  await expect(page.locator("#sharePanel")).toBeVisible();
  await expect(page.locator("#sharePanel .warn-note")).toContainText("lookalike");
  await expect(page.locator("#shareInclude")).not.toBeChecked();
  await page.getByRole("button", { name: "Create link" }).click();
  const link = page.getByLabel("Share link");
  await expect(link).toBeVisible();
  const url = await link.inputValue();
  expect(url).toContain("/shared/canvas.html#shr_");

  // A fresh context: nothing is signed in there.
  const pub = await browser.newContext();
  try {
    const viewer = await pub.newPage();
    const pageErrors = [];
    viewer.on("pageerror", (e) => pageErrors.push(String(e)));
    await viewer.goto(url);
    await expect(viewer.locator("#viewerTitle")).toContainText(`Shared ${stamp}`);
    await expect(viewer.locator('.widget[data-kind="text"]')).toContainText("visible to the recipient");
    await expect(viewer.locator('.widget[data-kind="html"]')).toHaveCount(0);
    await expect(viewer.locator("#viewerMeta")).toContainText("hidden");
    expect(await pub.cookies()).toEqual([]);

    // Switch on: the next poll brings the html widget in, in a sandboxed iframe that points at the PUBLIC frame route.
    await page.locator("#shareInclude").check();
    await expect(viewer.locator('.widget[data-kind="html"] iframe')).toHaveCount(1, { timeout: 30000 });
    const frame = viewer.locator('.widget[data-kind="html"] iframe');
    expect(await frame.getAttribute("sandbox")).toBe("allow-scripts");
    const src = await frame.getAttribute("src");
    expect(src).toContain("/api/share/canvas/shr_");
    await expect(viewer.frameLocator('.widget[data-kind="html"] iframe').locator("#hello")).toContainText("html from an agent");
    const framed = await pub.request.get(new URL(src, url).href);
    expect(framed.status()).toBe(200);
    expect(framed.headers()["content-security-policy"]).toMatch(/^sandbox allow-scripts;.*connect-src 'none'/);

    // Stop sharing from the panel: the viewer empties on its next poll.
    await page.getByRole("button", { name: "Stop sharing" }).click();
    await page.locator("#dlgOk").click();
    await expect(viewer.locator("#viewerState")).toContainText("revoked", { timeout: 30000 });
    await expect(viewer.locator(".widget")).toHaveCount(0);
    expect(pageErrors, "viewer page errors").toEqual([]);
  } finally {
    await pub.close();
  }
});

// The live share viewer (ADR 0166 live share amendment, plan 3 item D). The DevHost runs with Canvas:ShareLive:Enabled on for
// the e2e run (playwright.config.mjs; set E2E_SHARE_LIVE=false to see the flag-off behaviour). Two things matter: with the
// stream up a new widget arrives WITHOUT a poll, and when the stream cannot be had the viewer keeps updating by polling.
async function sharedCanvas(request, stamp) {
  const minted = await request.post("/api/canvas-agents", {
    data: { name: `e2e-live-${stamp}`, allCanvases: true, canvasIds: [], canCreate: true },
  });
  const { apiKey } = await minted.json();
  const call = await mcpSession(request, apiKey);
  const { canvasId } = await call("canvas_create", { title: `Live ${stamp}` });
  await call("canvas_add_widget", { canvasId, kind: "text", title: "First", content: "first note" });
  const shared = await request.put(`/api/canvases/${canvasId}/share`, { data: { enabled: true, includeHtmlAndImages: false } });
  const url = (await shared.json()).url;
  return { call, canvasId, url, token: url.split("#")[1] };
}

test("live share: a widget added after load arrives over the stream without a poll", async ({ request, browser }) => {
  const { call, canvasId, url, token } = await sharedCanvas(request, Date.now());
  const advertised = await (await request.get(`/api/share/canvas/${token}`)).json();
  test.skip(advertised.live !== true, "Canvas:ShareLive:Enabled is off on this host");

  const pub = await browser.newContext();
  try {
    const viewer = await pub.newPage();
    let polls = 0;
    viewer.on("request", (r) => { if (r.url().endsWith(`/api/share/canvas/${token}`)) polls++; });
    const stream = viewer.waitForResponse((r) => r.url().endsWith(`/api/share/canvas/${token}/events`));
    await viewer.goto(url);
    await expect(viewer.locator('.widget[data-kind="text"]')).toContainText("first note");
    expect((await stream).status()).toBe(200);
    // Let the first snapshot frame land, then count: from here on only the stream may bring data.
    await viewer.waitForTimeout(500);
    const before = polls;

    await call("canvas_add_widget", { canvasId, kind: "text", title: "Second", content: "arrived live" });
    await expect(viewer.locator(".widget", { hasText: "arrived live" })).toBeVisible({ timeout: 3000 });
    expect(polls, "no snapshot poll while the stream is up").toBe(before);
  } finally {
    await pub.close();
  }
});

test("live share: when the stream cannot be had the viewer still updates by polling", async ({ request, browser }) => {
  const { call, canvasId, url } = await sharedCanvas(request, Date.now());
  const pub = await browser.newContext();
  try {
    const viewer = await pub.newPage();
    // The stream is refused like an unknown token (flag off, or an ingress that does not pass it).
    await viewer.route("**/events", (route) => route.fulfill({ status: 404, body: "" }));
    await viewer.goto(url);
    await expect(viewer.locator(".widget", { hasText: "first note" })).toBeVisible();

    await call("canvas_add_widget", { canvasId, kind: "text", title: "Polled", content: "arrived by poll" });
    await expect(viewer.locator(".widget", { hasText: "arrived by poll" })).toBeVisible({ timeout: 20000 });
  } finally {
    await pub.close();
  }
});

// Widget history (ADR 0166 amendment, plan 3 item C): an agent updates a widget twice, the owner opens History in the page,
// restores the first revision, and the widget shows the old content, now written by the owner (a new revision, not a rewind).
test("history: restoring an earlier revision brings its content back as a new owner write", async ({ page, request }) => {
  const stamp = Date.now();
  const minted = await request.post("/api/canvas-agents", {
    data: { name: `e2e-history-${stamp}`, allCanvases: true, canvasIds: [], canCreate: true },
  });
  const { apiKey } = await minted.json();
  const call = await mcpSession(request, apiKey);
  const { canvasId } = await call("canvas_create", { title: `History ${stamp}` });
  const added = await call("canvas_add_widget", { canvasId, kind: "text", title: "Note", content: "first version" });
  const widgetId = added.widgetId;
  await call("canvas_update_widget", { canvasId, widgetId, content: "second version" });
  await call("canvas_update_widget", { canvasId, widgetId, content: "third version" });

  await page.goto(`/canvas/?canvas=${canvasId}`);
  const widget = page.locator('.widget[data-kind="text"]');
  await expect(widget).toContainText("third version");
  await expect(widget.locator(".w-badge")).toContainText(`e2e-history-${stamp}`);

  // The panel lists the two earlier revisions, newest first, with their author.
  await widget.locator(".w-hist").click();
  await expect(page.locator("#historyPanel")).toBeVisible();
  const rows = page.locator("#historyBody .hist-row[data-rev]");
  await expect(rows).toHaveCount(2);
  await expect(rows.first()).toContainText("Revision 2");
  await expect(rows.last()).toContainText("Revision 1");
  await expect(rows.last()).toContainText(`agent · e2e-history-${stamp}`);

  // A preview shows the old text.
  await rows.last().getByRole("button", { name: "Preview" }).click();
  await expect(rows.last().locator(".hist-preview")).toHaveText("first version");

  // Restore revision 1 through the page's own dialog (no browser dialogs).
  await rows.last().getByRole("button", { name: "Restore" }).click();
  await expect(page.locator("#dlg")).toBeVisible();
  await page.locator("#dlgOk").click();

  await expect(widget).toContainText("first version");
  await expect(widget.locator(".w-badge")).toContainText("you");
  await expect(widget.locator(".w-badge")).toHaveAttribute("data-kind", "owner");
  // The version it replaced is in the list now: three earlier revisions, the newest being "third version".
  await expect(rows).toHaveCount(3);
  await expect(rows.first()).toContainText("Revision 3");

  // It survives a reload: the server holds the restored content as the current revision.
  await page.reload();
  await expect(page.locator('.widget[data-kind="text"]')).toContainText("first version");
  await expect(page.locator('.widget[data-kind="text"] .w-badge')).toHaveAttribute("data-kind", "owner");
});

// The metric widget (ADR 0166 amendment): a headline number, a delta whose class follows its sign and "good", a string delta that
// stays neutral, and a sparkline polyline; a constant series is a flat line. Same in the owner page and the public viewer.
test("a metric widget renders value, delta direction and sparkline in the owner page and the share viewer", async ({ page, request, browser }) => {
  const { call, canvasId, url } = await sharedCanvas(request, Date.now());
  const add = (title, content) => call("canvas_add_widget", { canvasId, kind: "metric", title, content: JSON.stringify(content) });
  await add("Failing", { label: "Tests failing", value: 3, unit: "tests", delta: -2, good: "down", trend: [9, 7, 5, 3] });
  await add("Spend", { label: "Spend today", value: "1.2 GB", delta: "+5%" });
  await add("Flat", { label: "Flat line", value: 7, trend: [4, 4, 4, 4, 4] });

  const check = async (root) => {
    const failing = root.locator(".widget", { hasText: "Tests failing" });
    await expect(failing.locator(".mt-num")).toHaveText("3");
    await expect(failing.locator(".mt-unit")).toHaveText("tests");
    await expect(failing.locator(".mt-delta")).toHaveClass(/mt-good/);
    expect(((await failing.locator(".mt-spark polyline").getAttribute("points")) ?? "").trim().split(" ")).toHaveLength(4);
    const spend = root.locator(".widget", { hasText: "Spend today" });
    await expect(spend.locator(".mt-num")).toHaveText("1.2 GB");
    await expect(spend.locator(".mt-delta")).toHaveText("+5%");
    await expect(spend.locator(".mt-delta")).toHaveClass(/mt-flat/);
    await expect(spend.locator(".mt-spark")).toHaveCount(0);
    const flat = root.locator(".widget", { hasText: "Flat line" });
    const ys = ((await flat.locator(".mt-spark polyline").getAttribute("points")) ?? "").trim().split(" ").map((p) => p.split(",")[1]);
    expect(ys).toHaveLength(5);
    expect(new Set(ys).size).toBe(1);
  };

  await page.goto(`/canvas/?canvas=${canvasId}`);
  await check(page);

  const pub = await browser.newContext();
  try {
    const viewer = await pub.newPage();
    await viewer.goto(url);
    await check(viewer);
  } finally {
    await pub.close();
  }
});

// The checklist widget (ADR 0166 amendment): one state class per item, a computed done/total count when progress is absent, the explicit
// percent when it is set, and a live change when the agent sends the list again. Same in the owner page and the public viewer.
test("a checklist widget renders states, computed and explicit progress, and updates live in the owner page and the share viewer", async ({ page, request, browser }) => {
  const { call, canvasId, url } = await sharedCanvas(request, Date.now());
  const add = (title, content) => call("canvas_add_widget", { canvasId, kind: "checklist", title, content: JSON.stringify(content) });
  const items = [
    { text: "Run tests", state: "done", note: "5361 passed" },
    { text: "Build image", state: "done" },
    { text: "Deploy", state: "doing" },
    { text: "Smoke test", state: "failed", note: "timeout" },
    { text: "Announce", state: "todo" },
  ];
  const computed = await add("Release", { title: "Release 1.4", items });
  await add("Explicit", { title: "Explicit bar", items: [{ text: "Only step", state: "todo" }], progress: 0.4 });

  const check = async (root) => {
    const list = root.locator(".widget", { hasText: "Release 1.4" });
    await expect(list.locator(".cl-done")).toHaveCount(2);
    await expect(list.locator(".cl-doing")).toHaveCount(1);
    await expect(list.locator(".cl-failed")).toHaveCount(1);
    await expect(list.locator(".cl-todo")).toHaveCount(1);
    await expect(list.locator(".cl-count")).toHaveText("2/5");
    await expect(list.locator(".cl-note").first()).toHaveText("5361 passed");
    const explicit = root.locator(".widget", { hasText: "Explicit bar" });
    await expect(explicit.locator(".cl-count")).toHaveText("40%");
    await expect(explicit.locator(".cl-fill")).toHaveAttribute("style", /width:\s*40%/);
  };

  await page.goto(`/canvas/?canvas=${canvasId}`);
  await check(page);

  const pub = await browser.newContext();
  try {
    const viewer = await pub.newPage();
    await viewer.goto(url);
    await check(viewer);
  } finally {
    await pub.close();
  }

  const widgetId = computed.widgetId;
  const next = items.map((i) => (i.state === "done" || i.state === "todo" ? i : { ...i, state: "done" }));
  await call("canvas_update_widget", { canvasId, widgetId, content: JSON.stringify({ title: "Release 1.4", items: next }) });
  const list = page.locator(".widget", { hasText: "Release 1.4" });
  await expect(list.locator(".cl-count")).toHaveText("4/5");
  await expect(list.locator(".cl-failed")).toHaveCount(0);
});

// The log widget (ADR 0166 amendment): one element per line, shown in the owner page and the public viewer, and the owner page follows the
// newest line while the reader is at the bottom but keeps their place once they scroll up.
test("a log widget renders its lines, follows the tail, and stops following once the reader scrolls up", async ({ page, request, browser }) => {
  const { call, canvasId, url } = await sharedCanvas(request, Date.now());
  const lines = (from, to) => Array.from({ length: to - from }, (_, i) => `step ${from + i} <b>not markup</b>`).join("\n");
  const added = await call("canvas_add_widget", { canvasId, kind: "log", title: "Run log", content: lines(0, 60) });
  const widgetId = added.widgetId;
  const body = (root) => root.locator(".widget", { hasText: "Run log" }).locator(".w-body");
  const atBottom = (root) => body(root).evaluate((el) => el.scrollHeight - el.scrollTop - el.clientHeight < 24);

  await page.goto(`/canvas/?canvas=${canvasId}`);
  await expect(body(page).locator(".lg-line")).toHaveCount(60);
  await expect(body(page).locator(".lg-line").first()).toHaveText("step 0 <b>not markup</b>");
  await expect(body(page).locator(".log b")).toHaveCount(0);
  await expect.poll(() => atBottom(page)).toBe(true);

  const pub = await browser.newContext();
  try {
    const viewer = await pub.newPage();
    await viewer.goto(url);
    await expect(body(viewer).locator(".lg-line")).toHaveCount(60);
    await expect(body(viewer).locator(".log b")).toHaveCount(0);
  } finally {
    await pub.close();
  }

  // At the bottom: new lines arrive and the view stays at the tail.
  await call("canvas_update_widget", { canvasId, widgetId, content: lines(0, 90) });
  await expect(body(page).locator(".lg-line")).toHaveCount(90);
  await expect.poll(() => atBottom(page)).toBe(true);

  // Scrolled up: new lines arrive and the reader keeps their place.
  await body(page).evaluate((el) => { el.scrollTop = 0; });
  await expect.poll(() => atBottom(page)).toBe(false);
  await call("canvas_update_widget", { canvasId, widgetId, content: lines(0, 120) });
  await expect(body(page).locator(".lg-line")).toHaveCount(120);
  expect(await body(page).evaluate((el) => el.scrollTop)).toBeLessThan(40);
});

// Log append (ADR 0166 amendment): lines appended over MCP reach the open page without the agent resending the log; the view stays at the
// tail, and once the reader scrolls up it keeps their place. Beyond 500 lines the oldest roll off.
test("appending to a log over MCP adds lines live, follows the tail, and rolls the oldest off", async ({ page, request }) => {
  const { call, canvasId } = await sharedCanvas(request, Date.now());
  const lines = (from, to) => Array.from({ length: to - from }, (_, i) => `step ${from + i}`).join("\n");
  const added = await call("canvas_add_widget", { canvasId, kind: "log", title: "Build log", content: lines(0, 60) });
  const widgetId = added.widgetId;
  const body = page.locator(".widget", { hasText: "Build log" }).locator(".w-body");
  const atBottom = () => body.evaluate((el) => el.scrollHeight - el.scrollTop - el.clientHeight < 24);

  await page.goto(`/canvas/?canvas=${canvasId}`);
  await expect(body.locator(".lg-line")).toHaveCount(60);
  await expect.poll(atBottom).toBe(true);

  await call("canvas_append_widget", { canvasId, widgetId, text: lines(60, 80) });
  await expect(body.locator(".lg-line")).toHaveCount(80);
  await expect(body.locator(".lg-line").last()).toHaveText("step 79");
  await expect.poll(atBottom).toBe(true);

  await body.evaluate((el) => { el.scrollTop = 0; });
  await expect.poll(atBottom).toBe(false);
  await call("canvas_append_widget", { canvasId, widgetId, text: lines(80, 100) });
  await expect(body.locator(".lg-line")).toHaveCount(100);
  expect(await body.evaluate((el) => el.scrollTop)).toBeLessThan(40);

  // Fill past the 500-line cap in batches: the oldest roll off, the newest stay.
  for (let from = 100; from < 600; from += 200) await call("canvas_append_widget", { canvasId, widgetId, text: lines(from, Math.min(from + 200, 600)) });
  await expect(body.locator(".lg-line")).toHaveCount(500);
  await expect(body.locator(".lg-line").first()).toHaveText("step 100");
  await expect(body.locator(".lg-line").last()).toHaveText("step 599");
});

// The code widget (ADR 0166 amendment): highlight.js token markup on the owner page AND the public viewer, a diff classified line by line
// (a removed "-- comment" line stays a removed line), agent HTML shown as text, an unknown language rendered plain, and mermaid refused.
test("a code widget highlights, classifies diff lines, shows markup as text, and refuses the mermaid language", async ({ page, request, browser }) => {
  const { call, canvasId, url } = await sharedCanvas(request, Date.now());
  const code = (title, language, source, filename) =>
    call("canvas_add_widget", { canvasId, kind: "code", title, content: JSON.stringify({ language, code: source, filename }) });
  await code("Snippet", "csharp", "public class Foo { int X = 1; }", "Foo.cs");
  const diff = [
    "diff --git a/q.sql b/q.sql", "--- a/q.sql", "+++ b/q.sql", "@@ -1,3 +1,3 @@",
    " keep", "-old line", "+new line", "--- a SQL comment line", "+++ b added plus plus",
  ].join("\n");
  await code("Change", "diff", diff);
  await code("Markup", "text", "<script>alert(1)</script><b>x</b>");
  await code("Unknown", "nosuchlang", "plain <i>text</i>");

  const check = async (root) => {
    const snippet = root.locator(".widget", { hasText: "Snippet" });
    await expect(snippet.locator(".cd-file")).toHaveText("Foo.cs");
    await expect(snippet.locator("code.hljs span[class^='hljs-']").first()).toBeVisible();

    const change = root.locator(".widget", { hasText: "Change" });
    await expect(change.locator(".df-meta")).toHaveCount(3);
    await expect(change.locator(".df-hunk")).toHaveCount(1);
    await expect(change.locator(".df-ctx")).toHaveCount(1);
    await expect(change.locator(".df-add")).toHaveCount(2);
    await expect(change.locator(".df-del")).toHaveCount(2);
    await expect(change.locator(".df-del").last()).toHaveText("--- a SQL comment line");

    const markup = root.locator(".widget", { hasText: "Markup" });
    await expect(markup.locator("code")).toContainText("<script>alert(1)</script><b>x</b>");
    await expect(markup.locator("script, b")).toHaveCount(0);

    const unknown = root.locator(".widget", { hasText: "Unknown" });
    await expect(unknown.locator("code")).toHaveText("plain <i>text</i>");
    await expect(unknown.locator("code i")).toHaveCount(0);
  };

  await page.goto(`/canvas/?canvas=${canvasId}`);
  await check(page);

  const pub = await browser.newContext();
  try {
    const viewer = await pub.newPage();
    await viewer.goto(url);
    await check(viewer);
  } finally {
    await pub.close();
  }

  const refused = await call.raw("canvas_add_widget", {
    canvasId, kind: "code", title: "Diagram in disguise", content: JSON.stringify({ language: "mermaid", code: "flowchart TD\n  A --> B" }),
  });
  expect(JSON.stringify(refused)).toMatch(/mermaid/);
  expect(refused.result?.isError).toBe(true);
});

// The map widget (ADR 0167). The DevHost answers Google Static Maps with a stub PNG, so no real key is needed and nothing leaves the
// machine. Without a key the widget asks for one; the Maps drawer saves the key write-only (a password input that is cleared, a status
// that never echoes it); once saved the map is an image drawn by the server; a share viewer sees it only with the switch on.
test("a map widget asks for a key, draws once the user saved one, and stays off a public link until the switch is on", async ({ page, request, browser }) => {
  const { call, canvasId, url, token } = await sharedCanvas(request, Date.now());
  await request.delete("/api/maps-key");
  const content = JSON.stringify({ center: { lat: 52.37, lng: 4.89 }, zoom: 12, markers: [{ lat: 52.37, lng: 4.89, label: "A" }] });
  await call("canvas_add_widget", { canvasId, kind: "map", title: "Where", content });

  await page.goto(`/canvas/?canvas=${canvasId}`);
  const widget = page.locator('.widget[data-kind="map"]');
  await expect(widget).toContainText("Add a Google Maps key to show this map");

  await widget.getByRole("link", { name: "Open Settings" }).click();
  await expect(page.locator("#panelMaps")).toBeVisible();
  const input = page.getByLabel("Google Maps API key");
  expect(await input.getAttribute("type")).toBe("password");
  await input.fill("AIza-e2e-secret-key");
  await page.getByRole("button", { name: "Save key" }).click();
  await expect(page.locator("#mapsKeyState")).toHaveText("saved");
  await expect(page.getByLabel("Google Maps API key")).toHaveValue("");
  expect(await page.locator("#panelMaps").innerText()).not.toContain("AIza-e2e-secret-key");
  const status = await request.get("/api/maps-key");
  expect(await status.text()).toBe('{"hasKey":true}');

  await page.getByRole("button", { name: /^Test/ }).click();
  await expect(page.locator("#mapsKeyStatus")).toContainText("The key works");

  await page.goto(`/canvas/?canvas=${canvasId}`);
  const img = page.locator('.widget[data-kind="map"] img');
  await expect(img).toHaveCount(1, { timeout: 15000 });
  await expect.poll(() => img.evaluate((el) => el.complete && el.naturalWidth)).toBeGreaterThan(0);

  const pub = await browser.newContext();
  try {
    const viewer = await pub.newPage();
    await viewer.goto(url);
    await expect(viewer.locator('.widget[data-kind="text"]')).toBeVisible();
    await expect(viewer.locator('.widget[data-kind="map"]')).toHaveCount(0);
    expect((await pub.request.get(`/api/share/canvas/${token}/widgets/none/map`)).status()).toBe(404);

    await request.put(`/api/canvases/${canvasId}/share`, { data: { enabled: true, includeHtmlAndImages: true } });
    const shared = viewer.locator('.widget[data-kind="map"] img');
    await expect(shared).toHaveCount(1, { timeout: 30000 });
    await expect.poll(() => shared.evaluate((el) => el.complete && el.naturalWidth)).toBeGreaterThan(0);
    expect(await viewer.content()).not.toContain("AIza-e2e-secret-key");
  } finally {
    await pub.close();
    await request.delete("/api/maps-key");
  }
});

// The question widget (ADR 0168). An outside agent asks the owner; the owner answers on the page; the first answer is final; a card drawn from
// a prompt the agent has since reworded is refused and redrawn; a public link never shows a question, whatever the switch says.
test("a question: the owner answers a choice and a form, the first answer is final, a stale card is redrawn, and a public link never shows it", async ({ page, request, browser }) => {
  const stamp = Date.now();
  const { call, canvasId, url } = await sharedCanvas(request, stamp);
  const choice = (version) => JSON.stringify({
    prompt: `Deploy ${version} to prod?`, type: "choice", choices: [{ id: "yes", label: "Yes" }, { id: "no", label: "No" }], expiresInMinutes: 60,
  });
  const asked = await call("canvas_add_widget", { canvasId, kind: "question", title: "Deploy?", content: choice("1.4") });
  const form = await call("canvas_add_widget", {
    canvasId, kind: "question", title: "Ticket",
    content: JSON.stringify({ prompt: "Which ticket?", type: "form", fields: [{ id: "ticket", label: "Ticket number", kind: "text", required: true }, { id: "urgent", label: "Urgent", kind: "bool" }] }),
  });

  await page.goto(`/canvas/?canvas=${canvasId}`);
  const card = page.locator(".widget", { hasText: "Deploy 1.4 to prod?" });
  await expect(card).toContainText(`e2e-live-${stamp}, an outside agent. Your answer is sent to it.`);
  await expect(card.getByRole("button", { name: "Decline" })).toBeVisible();

  // A card drawn from 1.4 while the agent rewords it to 1.5: the live update redraws it, so the owner answers the prompt they can read.
  await call("canvas_update_widget", { canvasId, widgetId: asked.widgetId, content: choice("1.5") });
  const reworded = page.locator(".widget", { hasText: "Deploy 1.5 to prod?" });
  await expect(reworded).toBeVisible();
  // A direct answer for the old revision is refused by the server (the bait-and-switch guard).
  const stale = await request.post(`/api/canvases/${canvasId}/widgets/${asked.widgetId}/answer`, { data: { rev: 1, answer: "yes" } });
  expect(stale.status()).toBe(409);

  await reworded.getByRole("button", { name: "Yes" }).click();
  await expect(reworded).toContainText("Answered: Yes");
  await expect(reworded.getByRole("button", { name: "Yes" })).toHaveCount(0);
  const again = await request.post(`/api/canvases/${canvasId}/widgets/${asked.widgetId}/answer`, { data: { rev: 2, answer: "no" } });
  expect(again.status()).toBe(409);

  const ticket = page.locator(".widget", { hasText: "Which ticket?" });
  await ticket.getByRole("button", { name: "Send" }).click();
  expect(await ticket.locator("input[type=text]").evaluate((el) => el.validity.valueMissing)).toBe(true);
  await ticket.getByLabel("Ticket number").fill("ABC-42");
  await ticket.getByLabel("Urgent").check();
  await ticket.getByRole("button", { name: "Send" }).click();
  await expect(ticket).toContainText("Answered: Ticket number: ABC-42; Urgent: true");

  const stored = await (await request.get(`/api/canvases/${canvasId}/widgets/${form.widgetId}/answer`)).json();
  expect(stored.state).toBe("answered");
  expect(stored.answer.values.ticket).toBe("ABC-42");

  // A public link never shows a question, with the html and image switch on or off.
  const pub = await browser.newContext();
  try {
    const viewer = await pub.newPage();
    await viewer.goto(url);
    await expect(viewer.locator('.widget[data-kind="text"]')).toBeVisible();
    await expect(viewer.locator('.widget[data-kind="question"]')).toHaveCount(0);
    await request.put(`/api/canvases/${canvasId}/share`, { data: { enabled: true, includeHtmlAndImages: true } });
    await viewer.reload();
    await expect(viewer.locator('.widget[data-kind="text"]')).toBeVisible();
    await expect(viewer.locator('.widget[data-kind="question"]')).toHaveCount(0);
    expect(await viewer.content()).not.toContain("ABC-42");
  } finally {
    await pub.close();
  }

  // Decline is final too.
  const second = await call("canvas_add_widget", { canvasId, kind: "question", title: "Skip?", content: choice("2.0") });
  const skip = page.locator(".widget", { hasText: "Deploy 2.0 to prod?" });
  await skip.getByRole("button", { name: "Decline" }).click();
  await expect(skip).toContainText("Declined.");
  expect((await request.post(`/api/canvases/${canvasId}/widgets/${second.widgetId}/answer`, { data: { rev: 1, answer: "yes" } })).status()).toBe(409);
});

// canvas_get_answer (ADR 0168 part 2): a call that waits is released promptly by the owner's answer, and the answer arrives framed as data.
test("an agent waiting on canvas_get_answer returns promptly after the owner answers, and a decline reads as declined", async ({ page, request }) => {
  const stamp = Date.now();
  const minted = await request.post("/api/canvas-agents", { data: { name: `e2e-wait-${stamp}`, allCanvases: true, canvasIds: [], canCreate: true } });
  const call = await mcpSession(request, (await minted.json()).apiKey);
  const { canvasId } = await call("canvas_create", { title: `Wait ${stamp}` });
  const ask = (prompt) => call("canvas_add_widget", {
    canvasId, kind: "question", title: prompt,
    content: JSON.stringify({ prompt, type: "choice", choices: [{ id: "yes", label: "Yes" }, { id: "no", label: "No" }], expiresInMinutes: 30 }),
  });
  const first = await ask("Ship it?");
  expect((await call("canvas_get_answer", { canvasId, widgetId: first.widgetId })).status).toBe("open");

  const started = Date.now();
  const waiting = call("canvas_get_answer", { canvasId, widgetId: first.widgetId, waitSeconds: 25 });
  await page.goto(`/canvas/?canvas=${canvasId}`);
  await page.locator(".widget", { hasText: "Ship it?" }).getByRole("button", { name: "Yes" }).click();
  const read = await waiting;
  expect(Date.now() - started).toBeLessThan(15000);
  expect(read.status).toBe("answered");
  expect(read.answer).toBe('<canvas-answer>{"choice":"yes"}</canvas-answer>');
  expect(read.answeredRev).toBe(1);

  const second = await ask("Skip it?");
  await page.locator(".widget", { hasText: "Skip it?" }).getByRole("button", { name: "Decline" }).click();
  await expect(page.locator(".widget", { hasText: "Skip it?" })).toContainText("Declined.");
  expect((await call("canvas_get_answer", { canvasId, widgetId: second.widgetId })).status).toBe("declined");
});

// Widget tags, times, the filter and the By tag view (ADR 0166 amendment). The By tag view is a read-only layout over the same DOM
// elements: nothing may be written while it is on, and the stored board comes back exactly when it is switched off.
test("tags filter the board, By tag groups it read-only, and the owner's tag edit beats the agent", async ({ page, request }) => {
  const stamp = Date.now();
  const minted = await request.post("/api/canvas-agents", { data: { name: `e2e-tags-${stamp}`, allCanvases: true, canvasIds: [], canCreate: true } });
  const call = await mcpSession(request, (await minted.json()).apiKey);
  const { canvasId } = await call("canvas_create", { title: `Tags ${stamp}` });
  const add = (title, x) => call("canvas_add_widget", { canvasId, kind: "markdown", title, content: `# ${title}`, x, y: 0, w: 4, h: 3 });
  const a = await add("Alpha", 0);
  const b = await add("Beta", 4);
  const c = await add("Gamma", 8);
  await call("canvas_set_widget_tags", { canvasId, widgetId: a.widgetId, tags: ["Ops", "ci"] });
  await call("canvas_set_widget_tags", { canvasId, widgetId: b.widgetId, tags: ["docs"] });

  // A tag bad characters are refused, and canvas_get reports tags and times.
  const refused = await call.raw("canvas_set_widget_tags", { canvasId, widgetId: c.widgetId, tags: ["<b>"] });
  expect(refused.result?.isError).toBe(true);
  const got = await call("canvas_get", { canvasId, tags: ["DOCS"] });
  expect(got.widgets.map((w) => w.title)).toEqual(["Beta"]);
  expect(got.widgets[0].createdUtc).toBeTruthy();

  const consoleErrors = [];
  page.on("pageerror", (e) => consoleErrors.push(String(e)));
  const writes = [];
  page.on("request", (r) => { if (["PATCH", "PUT", "POST", "DELETE"].includes(r.method()) && r.url().includes("/api/canvases")) writes.push(`${r.method()} ${r.url()}`); });

  await page.goto(`/canvas/?canvas=${canvasId}`);
  await page.evaluate(() => localStorage.clear());
  await page.reload();
  const widget = (id) => page.locator(`.widget[data-widget="${id}"]`);
  await expect(widget(a.widgetId)).toBeVisible();
  await expect(widget(a.widgetId).locator(".w-tags .tag-chip")).toHaveText(["ops", "ci"]);
  await expect(widget(a.widgetId).locator(".w-times")).toContainText("updated");
  await expect(page.locator("#tagBar .tag-chip[data-tag]")).toHaveText(["ci · 1", "docs · 1", "ops · 1"]);

  // Filter: match any; a hidden widget is really gone (the .widget display rule must not beat [hidden]); geometry never changes.
  const board = {};
  for (const [name, id] of Object.entries({ a: a.widgetId, b: b.widgetId, c: c.widgetId })) board[name] = await widget(id).boundingBox();
  await page.locator('#tagBar .tag-chip[data-tag="ops"]').click();
  await expect(widget(a.widgetId)).toBeVisible();
  await expect(widget(b.widgetId)).toBeHidden();
  await expect(widget(c.widgetId)).toBeHidden();
  await expect(page.locator("#tagBar .tag-status")).toHaveText("Showing 1 of 3");
  await page.locator('#tagBar .tag-chip[data-tag="docs"]').click();
  await expect(widget(b.widgetId)).toBeVisible();
  await expect(page.locator("#tagBar .tag-status")).toHaveText("Showing 2 of 3");
  await page.getByRole("button", { name: "Clear", exact: true }).click();
  await expect(widget(c.widgetId)).toBeVisible();
  expect(await widget(a.widgetId).boundingBox()).toEqual(board.a);

  // By tag: groups by FIRST tag (docs, ops, untagged last) with counts; collapse hides a group; nothing is written.
  const writesBefore = writes.length;
  await page.locator("#viewTag").click();
  await expect(page.locator("#viewTag")).toHaveAttribute("aria-pressed", "true");
  await expect(page.locator(".grp-head .grp-name")).toHaveText(["docs", "ops", "untagged"]);
  await expect(page.locator(".grp-head .grp-count")).toHaveText(["1", "1", "1"]);
  const worldCovers = () => page.evaluate(() => {
    const heads = [...document.querySelectorAll(".grp-head")];
    const last = heads[heads.length - 1];
    return last.offsetTop + last.offsetHeight <= document.getElementById("world").offsetHeight;
  });
  expect(await worldCovers()).toBe(true);

  // A drag while grouped neither moves the widget nor writes.
  const head = widget(a.widgetId).locator(".w-head");
  const groupedBox = await widget(a.widgetId).boundingBox();
  const hb = await head.boundingBox();
  await page.mouse.move(hb.x + 40, hb.y + hb.height / 2);
  await page.mouse.down();
  await page.mouse.move(hb.x + 200, hb.y + 120, { steps: 5 });
  await page.mouse.up();
  expect(await widget(a.widgetId).boundingBox()).toEqual(groupedBox);

  await page.getByRole("button", { name: "Collapse group docs" }).click();
  await expect(widget(b.widgetId)).toBeHidden();
  await expect(page.locator(".grp-head.collapsed .grp-name")).toHaveText(["docs"]);
  await page.getByRole("button", { name: "Expand group docs" }).click();
  await expect(widget(b.widgetId)).toBeVisible();

  // The filter composes: only the matching group stays.
  await page.locator('#tagBar .tag-chip[data-tag="ops"]').click();
  await expect(page.locator(".grp-head .grp-name")).toHaveText(["ops"]);
  await expect(widget(b.widgetId)).toBeHidden();
  await page.getByRole("button", { name: "Clear", exact: true }).click();
  expect(writes.slice(writesBefore), "no write while grouped").toEqual([]);

  // The view survives a reload (per canvas), and switching back restores the stored board exactly.
  await page.reload();
  await expect(page.locator("#viewTag")).toHaveAttribute("aria-pressed", "true");
  await page.locator("#viewBoard").click();
  await expect(page.locator(".grp-head")).toHaveCount(0);
  for (const [name, id] of Object.entries({ a: a.widgetId, b: b.widgetId, c: c.widgetId })) expect(await widget(id).boundingBox()).toEqual(board[name]);

  // The owner edits Gamma's tags through the # dialog: the server's normalised list is the truth, and it locks the agent out.
  await widget(c.widgetId).getByRole("button", { name: "Edit tags" }).click();
  await page.locator("#dlgInput").fill("Ops, New Tag");
  await page.locator("#dlgOk").click();
  await expect(widget(c.widgetId).locator(".w-tags .tag-chip")).toHaveText(["ops", "new-tag"]);
  const locked = await call.raw("canvas_set_widget_tags", { canvasId, widgetId: c.widgetId, tags: ["agent"] });
  expect(locked.result?.isError).toBe(true);
  expect(locked.result.content[0].text).toContain("owner set");

  // Clearing every tag hands control back to the agent.
  await widget(c.widgetId).getByRole("button", { name: "Edit tags" }).click();
  await page.locator("#dlgInput").fill("");
  await page.locator("#dlgOk").click();
  await expect(widget(c.widgetId).locator(".w-tags .tag-chip")).toHaveCount(0);
  await call("canvas_set_widget_tags", { canvasId, widgetId: c.widgetId, tags: ["agent"] });
  await expect(widget(c.widgetId).locator(".w-tags .tag-chip")).toHaveText(["agent"]);

  expect(consoleErrors, "page errors").toEqual([]);
});

// ADR 0166 amendment (infinite board): positions are no longer confined to the 12-column strip.
async function infiniteBoard(request, stamp) {
  const minted = await request.post("/api/canvas-agents", {
    data: { name: `e2e-inf-${stamp}`, allCanvases: true, canvasIds: [], canCreate: true },
  });
  const { apiKey } = await minted.json();
  const call = await mcpSession(request, apiKey);
  const { canvasId } = await call("canvas_create", { title: `Infinite ${stamp}` });
  return { call, canvasId };
}

test("a widget can be dragged left of the origin and above row 0, and resized past the old strip; both survive a reload", async ({ page, request }) => {
  const { call, canvasId } = await infiniteBoard(request, Date.now());
  const added = await call("canvas_add_widget", { canvasId, kind: "markdown", title: "Roamer", content: "# roam", x: 2, y: 2, w: 6, h: 6 });
  const widget = page.locator(`.widget[data-widget="${added.widgetId}"]`);
  const stored = async () => {
    const res = await request.get(`/api/canvases/${canvasId}`);
    return (await res.json()).widgets.find((w) => w.id === added.widgetId);
  };

  await page.goto(`/canvas/?canvas=${canvasId}`);
  await expect(widget).toContainText("roam");

  // Drag five columns left and four rows up: x = -3, y = -2 (the old clamp would have pinned both at 0).
  const hb = await widget.locator(".w-head").boundingBox();
  const sx = hb.x + 40, sy = hb.y + hb.height / 2;
  let patched = page.waitForResponse((r) => r.request().method() === "PATCH" && /\/widgets\//.test(r.url()));
  await page.mouse.move(sx, sy);
  await page.mouse.down();
  await page.mouse.move(sx - 100, sy - 40, { steps: 5 });
  await page.mouse.move(sx - 5 * 72, sy - 4 * 36, { steps: 5 });
  await page.mouse.up();
  expect((await patched).ok()).toBeTruthy();
  const afterMove = await stored();
  expect([afterMove.x, afterMove.y]).toEqual([-3, -2]);

  // Resize by dragging the grip eight columns right: w = 14, wider than the 12-column strip.
  const gb = await widget.locator(".w-grip").boundingBox();
  const gx = gb.x + gb.width / 2, gy = gb.y + gb.height / 2;
  patched = page.waitForResponse((r) => r.request().method() === "PATCH" && /\/widgets\//.test(r.url()));
  await page.mouse.move(gx, gy);
  await page.mouse.down();
  await page.mouse.move(gx + 100, gy, { steps: 5 });
  await page.mouse.move(gx + 8 * 72, gy, { steps: 5 });
  await page.mouse.up();
  expect((await patched).ok()).toBeTruthy();
  expect((await stored()).w).toBe(14);

  await page.reload();
  await expect(widget).toContainText("roam");
  const reloaded = await stored();
  expect([reloaded.x, reloaded.y, reloaded.w]).toEqual([-3, -2, 14]);
});

test("a share link keeps a negative-x widget and a far-right widget reachable, at a readable scale", async ({ request, browser }) => {
  const { call, canvasId } = await infiniteBoard(request, Date.now());
  await call("canvas_add_widget", { canvasId, kind: "text", title: "Left", content: "left note", x: -5, y: 0, w: 4, h: 3 });
  await call("canvas_add_widget", { canvasId, kind: "text", title: "Right", content: "right note", x: 200, y: 0, w: 4, h: 3 });
  const shared = await request.put(`/api/canvases/${canvasId}/share`, { data: { enabled: true, includeHtmlAndImages: false } });
  const url = (await shared.json()).url;

  const ctx = await browser.newContext();
  try {
    const viewer = await ctx.newPage();
    await viewer.goto(url);
    const left = viewer.locator('.widget[data-kind="text"]', { hasText: "left note" });
    const right = viewer.locator('.widget[data-kind="text"]', { hasText: "right note" });
    await expect(left).toBeVisible();

    // The negative-x widget sits inside the stage (offset by the bounding box), not clipped off its left edge.
    const stage = await viewer.locator("#stage").boundingBox();
    const lb = await left.boundingBox();
    expect(lb.x).toBeGreaterThanOrEqual(stage.x - 1);

    // The scale never drops below the 0.25 floor: a 4-column widget stays at least a quarter of 4 * 72 px wide.
    expect(lb.width).toBeGreaterThanOrEqual(0.25 * (4 * 72 - 8) - 1);

    // The far widget is reachable by scrolling the stage sideways rather than shrunk out of sight.
    await viewer.locator("#stage").evaluate((el) => { el.scrollLeft = el.scrollWidth; });
    await expect(right).toBeInViewport();
  } finally {
    await ctx.close();
  }
});
