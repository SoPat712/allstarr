import { expect, test } from "@playwright/test";
import { mockApi } from "./app-api-mocks";

test.afterEach(async ({ page }) => {
  expect(await page.pageErrors()).toEqual([]);
});

test("core release exposes personal mixes without development APIs", async ({ page }) => {
  const intelligenceRequests: string[] = [];
  page.on("request", request => {
    if (new URL(request.url()).pathname.startsWith("/api/admin/intelligence")) {
      intelligenceRequests.push(request.url());
    }
  });
  await mockApi(page);

  await page.goto("#/intelligence");

  await expect(page).toHaveURL(/#\/for-you$/);
  await expect(page.getByRole("heading", { name: "For you", exact: true })).toBeVisible();
  await expect(page.getByRole("region", { name: "Made for you", exact: true }).locator(".mix-card")).toHaveCount(8);
  await expect(page.getByRole("region", { name: "Moods", exact: true }).locator(".mix-card")).toHaveCount(5);
  await expect(
    page.getByRole("navigation", { name: "For you sections" }).getByRole("tab", { name: "For you", exact: true }),
  ).toHaveAttribute("aria-selected", "true");
  await page.goto("#/settings/discovery");
  await expect(page.getByRole("heading", { name: "Mixes and discovery", exact: true })).toBeVisible();
  await page
    .getByRole("region", { name: "AudioMuse", exact: true })
    .getByRole("button", { name: "Edit connection", exact: true })
    .click();
  await expect(page.getByRole("form", { name: "AudioMuse connection", exact: true })).toBeVisible();
  expect(intelligenceRequests).toEqual([]);
});

test("Mix details keep short local timestamps on desktop", async ({ page }) => {
  const { appearance, mockForYou } = await import("./for-you-fixtures");
  await appearance(page, 1280, "dark");
  const state = await mockForYou(page);
  state.cards.find(card => card.id === "daily-1")!.updatedAt = "2026-11-06T00:45:59Z";
  await page.goto("/#/for-you?mix=daily-1");
  const panel = page.getByRole("dialog", { name: "Blend 1", exact: true });
  await expect(panel).toBeVisible();
  await expect(panel.locator(".panel-header-extra")).toContainText("Refreshed Nov");
  await expect(panel.locator(".panel-header-extra")).not.toContainText("2026");
  await page.evaluate(async () => {
    await document.fonts.ready;
  });
  await page.screenshot({ path: test.info().outputPath("mix-details-1280-dark.png") });
  expect(await page.pageErrors()).toEqual([]);
});
