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
  return async (name, args) => {
    const r = await rpc(request, key, session, "tools/call", { name, arguments: args });
    expect(r.body.result?.isError, JSON.stringify(r.body)).toBeFalsy();
    return JSON.parse(r.body.result.content[0].text);
  };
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

  // The html kind is a placeholder in this release: never rendered, never innerHTML.
  await call("canvas_add_widget", { canvasId, kind: "html", title: "Page", content: "<h1>nope</h1><script>window.__pwn = 1</script>" });
  const html = page.locator('.widget[data-kind="html"]');
  await expect(html).toContainText("later update");
  expect(await page.evaluate(() => window.__pwn)).toBeUndefined();
  await expect(html.locator("iframe, h1, script")).toHaveCount(0);

  // Reload: both safe widgets come back from the server.
  await page.reload();
  await expect(page.locator('.widget[data-kind="markdown"]')).toContainText("Hello from the agent");
  await expect(page.locator('.widget[data-kind="status"]')).toContainText("Build passed");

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

test("the Agents drawer shows a new key once", async ({ page }) => {
  await page.goto("/canvas/");
  await page.locator("#agentsBtn").click();
  await page.getByRole("button", { name: "+ New agent" }).click();
  await page.getByLabel("Agent name").fill("drawer-agent");
  await page.getByRole("button", { name: "Create agent" }).click();

  const key = page.getByLabel("API key");
  await expect(key).toBeVisible();
  expect((await key.inputValue()).length).toBeGreaterThan(16);

  await page.getByRole("button", { name: "I have saved it" }).click();
  await expect(page.getByLabel("API key")).toHaveCount(0);
  await expect(page.locator(".agent", { hasText: "drawer-agent" })).toBeVisible();

  // Clean up: deleting goes through the page's own confirmation dialog, not window.confirm.
  await page.locator(".agent", { hasText: "drawer-agent" }).getByRole("button", { name: "Delete" }).click();
  await page.locator("#dlgOk").click();
  await expect(page.locator(".agent", { hasText: "drawer-agent" })).toHaveCount(0);
});
