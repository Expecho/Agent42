// Layer 1 (ADR 0151): browser smoke against the offline DevHost. Proves the seams no unit test sees: every module in the
// ES-module graph is reachable, the service worker's all-or-nothing SHELL installs, and a chat turn streams end to end.
import { test, expect } from "@playwright/test";
import { readFileSync } from "node:fs";
import { fileURLToPath } from "node:url";

const swSource = readFileSync(
  fileURLToPath(new URL("../../src/Agent42.Backend/wwwroot/sw.js", import.meta.url)), "utf8");
const cacheName = /const CACHE = "([^"]+)"/.exec(swSource)?.[1];
const shell = JSON.parse(/const SHELL = (\[[\s\S]*?\]);/.exec(swSource.replace(/\/\/.*$/gm, ""))?.[1] ?? "[]");

const staticPath = /^\/(js|lib|shared)\//;

test("sw.js parses (guards the parser this spec relies on)", () => {
  expect(cacheName).toMatch(/^agent42-shell-v\d+$/);
  expect(shell.length).toBeGreaterThan(40);
  expect(shell).toContain("/js/main.js");
});

test("loads the shell without errors", async ({ page }) => {
  const failed = [];
  const consoleErrors = [];
  page.on("response", (r) => {
    if (staticPath.test(new URL(r.url()).pathname) && !r.ok()) failed.push(`${r.status()} ${r.url()}`);
  });
  page.on("requestfailed", (r) => failed.push(`failed ${r.url()}`));
  page.on("console", (m) => { if (m.type() === "error") consoleErrors.push(m.text()); });
  page.on("pageerror", (e) => consoleErrors.push(String(e)));

  await page.goto("/");
  await expect(page.locator("#promptInput")).toBeVisible();
  await page.waitForLoadState("networkidle");

  expect(failed, "failed static requests").toEqual([]);
  expect(consoleErrors, "console errors").toEqual([]);
});

test("service worker caches the full SHELL", async ({ page }) => {
  await page.goto("/");
  await page.evaluate(() => navigator.serviceWorker.ready);
  const cached = await page.evaluate(async (name) => {
    const cache = await caches.open(name);
    return (await cache.keys()).map((r) => new URL(r.url).pathname);
  }, cacheName);
  const missing = shell.filter((p) => !cached.includes(p));
  expect(missing, `SHELL entries missing from cache ${cacheName}`).toEqual([]);
});

test("streams a reply", async ({ page }) => {
  await page.goto("/");
  const prompt = page.locator("#promptInput");
  await expect(prompt).toBeEnabled();
  await prompt.fill("what is the answer");
  await prompt.press("Enter");

  const reply = page.locator(".msg").last();
  await expect(reply).toContainText("42", { timeout: 30_000 });
  await expect(prompt).toBeEnabled();
});

test("renders the shell offline once installed", async ({ page, context }) => {
  await page.goto("/");
  await page.evaluate(() => navigator.serviceWorker.ready);
  // clients.claim() runs on activate; reload so the page is controlled before going offline.
  await page.reload();
  await page.waitForFunction(() => navigator.serviceWorker.controller !== null);
  await context.setOffline(true);
  await page.reload();
  await expect(page.locator("#promptInput")).toBeVisible();
});

// ADR 0153: a turn in flight can be rejoined. The DevHost's canned model streams a "take your time" reply at ~400 ms per
// chunk (about ten seconds), so a reload or a second page lands in the middle of it.
const slow = (tag) => `take your time ${tag}`;

async function send(page, text) {
  const prompt = page.locator("#promptInput");
  await expect(prompt).toBeEnabled();
  await prompt.fill(text);
  await prompt.press("Enter");
}

async function openConversation(page, text) {
  await page.goto("/");
  await page.locator(".conv", { hasText: text }).first().click();
}

test("a reload mid-reply rejoins the turn: the full reply, one bubble", async ({ page }) => {
  const tag = `reload-${Date.now()}`;
  await page.goto("/");
  await send(page, slow(tag));
  await expect(page.locator(".msg").last()).toContainText("You asked", { timeout: 30_000 });

  await page.reload();
  await page.locator(".conv", { hasText: tag }).first().click();

  // Still streaming when it reopens (the stop control is the proof), then the whole reply, as ONE assistant bubble.
  await expect(page.locator("#stopBtn")).toBeVisible();
  await expect(page.locator("#stopBtn")).toBeHidden({ timeout: 40_000 });
  await expect(page.locator(".msg")).toHaveCount(2);
  await expect(page.locator(".msg").last()).toContainText("42");
});

test("a second page attaches to the turn and stop works from it", async ({ page, context }) => {
  const tag = `second-${Date.now()}`;
  await page.goto("/");
  await send(page, slow(tag));
  await expect(page.locator(".msg").last()).toContainText("You asked", { timeout: 30_000 });

  const second = await context.newPage();
  await openConversation(second, tag);
  await expect(second.locator("#stopBtn")).toBeVisible();

  await second.locator("#stopBtn").click();

  // The turn ends for both pages.
  await expect(second.locator("#stopBtn")).toBeHidden({ timeout: 20_000 });
  await expect(page.locator("#stopBtn")).toBeHidden({ timeout: 20_000 });
});

test("a passive second page never runs a client tool the first page is showing", async ({ page, context }) => {
  test.setTimeout(90_000); // a confirm wait, then the ~10 s slow reply
  const tag = `confirm-${Date.now()}`;
  await page.goto("/");
  await send(page, `ask me to confirm ${slow(tag)}`);
  await expect(page.locator("#confirmActionDialog[open]")).toBeVisible({ timeout: 30_000 });

  const second = await context.newPage();
  await openConversation(second, tag);
  await expect(second.locator("#stopBtn")).toBeVisible();
  await second.waitForTimeout(1500);
  await expect(second.locator("#confirmActionDialog[open]")).toHaveCount(0);

  await page.locator("#confirmActionApproveBtn").click();

  await expect(page.locator("#stopBtn")).toBeHidden({ timeout: 40_000 });
  await expect(second.locator("#stopBtn")).toBeHidden({ timeout: 40_000 });
  await expect(page.locator(".msg").last()).toContainText("approved");
});

test("opening a conversation whose turn already finished shows one bubble pair", async ({ page, context }) => {
  const tag = `finished-${Date.now()}`;
  await page.goto("/");
  await send(page, `what is the answer ${tag}`);
  await expect(page.locator(".msg").last()).toContainText("42", { timeout: 30_000 });
  await expect(page.locator("#stopBtn")).toBeHidden();

  const second = await context.newPage();
  await openConversation(second, tag);

  await expect(second.locator(".msg")).toHaveCount(2);
  await expect(second.locator(".msg").last()).toContainText("42");
});

// ADR 0184: the office links to one conversation. Only a listed id opens; anything else leaves the new chat.
test("?c= opens that conversation, an unknown id opens nothing", async ({ page }) => {
  const tag = `linked-${Date.now()}`;
  await page.goto("/");
  await send(page, `what is the answer ${tag}`);
  await expect(page.locator(".msg").last()).toContainText("42", { timeout: 30_000 });
  await expect(page.locator("#stopBtn")).toBeHidden();
  const conversations = await (await page.request.get("/api/conversations")).json();
  const id = conversations.find((c) => c.title?.includes(tag)).id;

  await page.goto(`/?c=${encodeURIComponent(id)}`);
  await expect(page.locator(".msg")).toHaveCount(2);
  await expect(page.locator(".msg").first()).toContainText(tag);
  await expect(page).not.toHaveURL(/c=/);

  const asked = [];
  page.on("request", (r) => { if (r.url().includes("/api/conversations/not-a-conversation")) asked.push(r.url()); });
  const listed = page.waitForResponse((r) => r.url().endsWith("/api/conversations"));
  await page.goto("/?c=not-a-conversation");
  await listed;
  await page.waitForLoadState("networkidle"); // the link is looked at only after the boot fetches
  await expect(page).not.toHaveURL(/c=/);
  await expect(page.locator(".msg")).toHaveCount(0);
  expect(asked).toEqual([]);
});

// ADR 0169: Settings lives in the account menu (the avatar at the top left), not in the sidebar footer.
async function openSettings(page) {
  await page.locator("#userMenuBtn").click();
  await page.locator("#openProfileBtn").click();
}

// ADR 0157: the Web search tab. Reorder, save a key, reload: what the server holds is what the screen shows, and the key never comes back.
test("Settings > Web search: reorder and a saved key persist across a reload", async ({ page }) => {
  await page.goto("/");
  await openSettings(page);
  await page.locator("#tabWebSearch").click();

  const rows = page.locator("#webSearchList .websearch-row");
  await expect(rows).toHaveCount(4);
  await expect(rows.first()).toHaveAttribute("data-provider", "tavily");

  await rows.first().getByRole("button", { name: "Move Tavily down" }).click();
  await expect(rows.first()).toHaveAttribute("data-provider", "firecrawl");

  const tavily = page.locator('#webSearchList [data-provider="tavily"]');
  await tavily.locator('input[type="password"]').fill("tvly-e2e-secret");
  await tavily.getByRole("button", { name: "Save key" }).click();
  await expect(tavily).toContainText("using your key");

  await page.reload();
  await openSettings(page);
  await page.locator("#tabWebSearch").click();
  await expect(page.locator("#webSearchList .websearch-row").first()).toHaveAttribute("data-provider", "firecrawl");
  await expect(page.locator('#webSearchList [data-provider="tavily"]')).toContainText("using your key");
  expect(await page.locator('#webSearchList input[type="password"]').evaluateAll((els) => els.map((e) => e.value))).toEqual(["", "", ""]);
});

// ADR 0165: run in background. The toggle detaches the prompt to its own chat (a normal turn, pumped server-side), and only the result
// comes back into the chat it was sent from. The canned model answers every prompt, so the run completes without a real provider.
test("run in background: the toggle starts a linked chat and the result lands in the origin chat", async ({ page }) => {
  const tag = `bg-${Date.now()}`;
  await page.goto("/");
  const prompt = page.locator("#promptInput");
  await expect(prompt).toBeEnabled();
  await prompt.fill(`origin ${tag}`);
  await prompt.press("Enter");
  await expect(page.locator(".msg").last()).toContainText("42", { timeout: 30_000 });
  await expect(page.locator("#stopBtn")).toBeHidden(); // the first turn has fully ended, or the next Enter is ignored

  await page.locator("#bgBtn").click();
  await expect(page.locator("#bgBtn")).toHaveAttribute("aria-pressed", "true");
  await prompt.fill(`background job ${tag}`);
  await prompt.press("Enter");

  const row = page.locator(".bgrun").last();
  await expect(row).toContainText("Running in the background");
  await expect(page.locator("#bgBtn")).toHaveAttribute("aria-pressed", "false"); // one-shot
  await expect(prompt).toHaveValue("");

  // The origin chat gained the framed result (a background turn: the open page does not live-update, so ask the server).
  const conversations = await (await page.request.get("/api/conversations")).json();
  const origin = conversations.find((c) => c.title?.includes(`origin ${tag}`));
  const child = conversations.find((c) => c.title?.includes(`Background: background job ${tag}`)) ?? null;
  expect(origin, "the origin chat is listed").toBeTruthy();
  await expect.poll(async () => {
    const turns = await (await page.request.get(`/api/conversations/${origin.id}/messages`)).json();
    return turns.some((t) => t.role === "user" && t.text.includes("<background-result>"));
  }, { timeout: 60_000 }).toBe(true);

  // The run is its own chat holding the task, reachable from the row's Open button.
  await row.getByRole("button", { name: "Open" }).click();
  await expect(page.locator(".msg").first()).toContainText(`background job ${tag}`);
  expect(child === null || child.id !== origin.id).toBe(true);
});

// ADR 0169: the account menu. DevHost has no sign-in, so /.auth/me answers the "none" marker: a generic avatar and no Sign out.
test("account menu: the avatar opens Settings, Escape closes it and returns focus, DevHost has no Sign out", async ({ page }) => {
  await page.goto("/");
  const button = page.locator("#userMenuBtn");
  const list = page.locator("#userMenuList");
  await expect(button).toHaveAttribute("aria-expanded", "false");
  await expect(list).toBeHidden();

  await button.click();
  await expect(button).toHaveAttribute("aria-expanded", "true");
  await expect(list).toBeVisible();
  await expect(page.locator("#openProfileBtn")).toBeFocused();
  await expect(page.locator("#signOutLink")).toBeHidden();

  await page.keyboard.press("Escape");
  await expect(list).toBeHidden();
  await expect(button).toBeFocused();

  await button.click();
  await page.mouse.click(600, 400);
  await expect(list).toBeHidden();

  await button.click();
  await page.locator("#openProfileBtn").click();
  await expect(list).toBeHidden();
  await expect(page.locator("#profileDialog")).toBeVisible();
});

test("account menu: a signed-in user gets initials and a Sign out link to the platform logout", async ({ page }) => {
  await page.route("**/.auth/me", (route) => route.fulfill({
    contentType: "application/json",
    body: JSON.stringify([{ provider_name: "aad", user_id: "peter@example.org", user_claims: [
      { typ: "name", val: "Peter Bons" }, { typ: "preferred_username", val: "peter@example.org" }] }]),
  }));
  await page.goto("/");
  await expect(page.locator("#userAvatar")).toHaveText("PB");
  await page.locator("#userMenuBtn").click();
  await expect(page.locator("#userMenuWho")).toContainText("Peter Bons");
  await expect(page.locator("#signOutLink")).toBeVisible();
  await expect(page.locator("#signOutLink")).toHaveAttribute("href", "/.auth/logout?post_logout_redirect_uri=/");
});

// ADR 0169: Easy Auth in production has no token store (answers 200 with [] as reported, or 404) yet has a sign-out, so Sign out must stay.
test("account menu: the explicit none marker hides Sign out", async ({ page }) => {
  await page.route("**/.auth/me", (route) => route.fulfill({ contentType: "application/json", body: JSON.stringify([{ provider_name: "none" }]) }));
  await page.goto("/");
  await page.locator("#userMenuBtn").click();
  await expect(page.locator("#openProfileBtn")).toBeVisible();
  await expect(page.locator("#signOutLink")).toBeHidden();
});

test("account menu: an Easy Auth style identity entry (name and username only) shows initials and Sign out", async ({ page }) => {
  await page.route("**/.auth/me", (route) => route.fulfill({ contentType: "application/json", body: JSON.stringify([{ provider_name: "aad", user_id: "ada@example.com", user_claims: [{ typ: "name", val: "Ada Lovelace" }] }]) }));
  await page.goto("/");
  await expect(page.locator("#userAvatar")).toHaveText("AL");
  await page.locator("#userMenuBtn").click();
  await expect(page.locator("#signOutLink")).toBeVisible();
});

test("account menu: a 200 empty list from /.auth/me (Easy Auth) keeps Sign out with a generic avatar", async ({ page }) => {
  await page.route("**/.auth/me", (route) => route.fulfill({ contentType: "application/json", body: "[]" }));
  await page.goto("/");
  await page.locator("#userMenuBtn").click();
  await expect(page.locator("#signOutLink")).toBeVisible();
  await expect(page.locator("#userAvatar svg")).toBeVisible();
});

test("account menu: a 404 from /.auth/me (Easy Auth) keeps Sign out with a generic avatar", async ({ page }) => {
  await page.route("**/.auth/me", (route) => route.fulfill({ status: 404, body: "" }));
  await page.goto("/");
  await page.locator("#userMenuBtn").click();
  await expect(page.locator("#signOutLink")).toBeVisible();
  await expect(page.locator("#userAvatar svg")).toBeVisible();
});

// ADR 0169: the sidebar footer's old Settings slot is now the Canvas link, and the Canvas page links back.
test("the sidebar's Canvas button opens /canvas/ and the Canvas page links back to the chat", async ({ page }) => {
  await page.goto("/");
  await page.locator("#canvasLink").click();
  await expect(page).toHaveURL(/\/canvas\/(\?.*)?$/);
  await page.getByRole("link", { name: "Chat", exact: true }).click();
  await expect(page).toHaveURL(/\/$/);
  await expect(page.locator("#userMenuBtn")).toBeVisible();
});

// ADR 0172: agent evals. Create an agent, add a case that asserts a tool call the canned LLM makes, run it, see the pass rate.
test("agent evals: a saved case runs against the canned model and shows a pass rate", async ({ page }) => {
  await page.goto("/");
  await page.locator("#addAgentBtn").click();
  await page.locator("#agentName").fill(`Evaled ${Date.now()}`);
  await page.locator("#agentSystemPrompt").fill("You are a test agent.");
  await page.locator("#agentSaveBtn").click();

  // A new agent stays open in edit mode (its API key is revealed once), so the Evals tab is now usable.
  await page.locator("#tabAgentEvals").click();
  await expect(page.locator("#agentEvalsSection")).toBeVisible();
  await page.locator("#agentEvalsAddBtn").click();
  const editor = page.locator("#agentEvalsEditor");
  await editor.getByPlaceholder("case name").fill("reads the date");
  await editor.getByPlaceholder("the prompt to send").fill("check today's date please");
  await editor.getByRole("button", { name: "Add check" }).click();
  await editor.locator(".agent-evals__assertion select").selectOption("toolCalled");
  await editor.getByPlaceholder("tool name").fill("get_date");
  await editor.getByRole("button", { name: "Save case" }).click();
  await expect(page.locator("#agentEvalsList")).toContainText("reads the date");

  await page.locator("#agentEvalsRunBtn").click();
  await expect(page.locator("#agentEvalsResults")).toContainText("1/1 passed", { timeout: 60_000 });
});
