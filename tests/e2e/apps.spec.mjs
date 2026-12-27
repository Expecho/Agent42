// User apps (ADR 0182) on the offline DevHost: a chat has an app drafted, the user approves it on Settings > Apps,
// ticks it for the same chat and the chat runs it. The builder's model is canned; the build, tests and run are real.
import { test, expect } from "@playwright/test";

async function send(page, text) {
  const prompt = page.locator("#promptInput");
  await expect(prompt).toBeEnabled();
  await prompt.fill(text);
  await prompt.press("Enter");
  await expect(prompt).toBeEnabled({ timeout: 30_000 });
}

async function openApps(page) {
  await page.locator("#userMenuBtn").click();
  await page.locator("#openProfileBtn").click();
  await page.locator("#tabApps").click();
}

test("draft, approve on the page, tick and run an app", async ({ page, request }) => {
  test.setTimeout(300_000); // the first build restores xunit
  await request.delete("/api/apps/greet");
  await page.goto("/");

  await send(page, "build a greeting app");
  await expect.poll(async () => {
    const body = await (await request.get("/api/apps")).json();
    return body.apps.find((a) => a.name === "greet")?.pending ? "pending" : JSON.stringify(body.apps);
  }, { timeout: 240_000, intervals: [1000] }).toBe("pending");

  await openApps(page);
  const card = page.locator('[data-app="greet"]');
  await expect(card).toContainText("Waiting for your review");
  await card.getByText("Code", { exact: true }).click();
  await expect(card.locator("pre").first()).toContainText("Greeting.For");
  await card.getByRole("button", { name: "Approve" }).click();
  await expect(card).toContainText("Approved");
  await page.locator("#prefsCloseBtn").click();

  await page.locator("#toolsBtn").click();
  await page.locator("#toolsDialog label", { hasText: "greet" }).click();
  await page.locator("#toolsDialog").press("Escape");

  await send(page, "run the greeting app");
  await expect(page.locator(".msg").last()).toContainText("Hello, Ann!", { timeout: 120_000 });
});
