// The virtual office (ADR 0173) against DevHost's scripted demo feed (Office__DemoFeed, set in playwright.config.mjs): the page opens
// its stream, draws the demo agents, shows a waiting avatar with a bubble, mirrors the state in the List view, and logs no errors.
import { test, expect } from "@playwright/test";

test("the office draws the demo agents, a waiting bubble, and the same state as a list", async ({ page }) => {
  const errors = [];
  page.on("pageerror", (e) => errors.push(e.message));
  page.on("console", (m) => { if (m.type() === "error") errors.push(m.text()); });

  await page.goto("/office/");
  await expect(page.locator("#conn")).toHaveClass(/on/);
  for (const name of ["Scribe", "Researcher", "Plotter"]) {
    await expect(page.locator(".av .av-name", { hasText: name })).toHaveCount(1, { timeout: 30_000 });
  }

  // A canvas agent is asking the owner: the avatar waits with a "?" bubble.
  const waiting = page.locator('.av[data-state="waiting"]').first();
  await expect(waiting).toBeVisible({ timeout: 30_000 });
  await expect(waiting.locator(".bubble text")).toHaveText("?");

  // A click on an avatar opens its card (not a navigation), with a link from ids; the cat and the day/night tint are there too.
  await expect(page.locator('.av[data-id="pet:cat"]')).toHaveCount(1);
  await expect(page.locator("#scene")).toHaveAttribute("data-tod", /day|dusk|night/);
  await waiting.locator(".body").click({ force: true });
  await expect(page.locator("#card")).toBeVisible();
  await expect(page.locator("#card strong")).not.toHaveText("");
  await page.keyboard.press("Escape");
  await expect(page.locator("#card")).toBeHidden();

  // The List view is the same data, with links built from ids.
  await page.locator("#viewList").click();
  await expect(page.locator("#listView")).toBeVisible();
  await expect(page.locator("#listBody tr", { hasText: "Scribe" })).toHaveCount(1);
  await expect(page.locator("#listBody tr", { hasText: "Plotter" }).locator("a")).toHaveAttribute("href", /^\/canvas\/\?c=demo/, { timeout: 30_000 });

  // The demo plays a failing turn: an alert is announced in the live region.
  await expect(page.locator("#live")).toContainText(/Failed|waiting for you/, { timeout: 40_000 });
  expect(errors).toEqual([]);
});
