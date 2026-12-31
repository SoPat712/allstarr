import { expect, test, type Page } from "@playwright/test";
import { mockApi, responses } from "./app-api-mocks";

test.afterEach(async ({ page }) => {
  expect(await page.pageErrors()).toEqual([]);
});

const notice = (page: Page) => page.getByRole("region", { name: "Apps built for Allstarr", exact: true });

async function openHome(page: Page, failSave = false) {
  await mockApi(page);
  const writes: unknown[] = [];
  await page.route("**/api/admin/ui/home*", route =>
    route.fulfill({ json: { ...(responses["/api/admin/ui/home"] as object), appsTurnedAway: true } }),
  );
  await page.route("**/api/admin/config", route => {
    if (route.request().method() !== "POST") return route.fallback();
    writes.push(route.request().postDataJSON().updates);
    return failSave
      ? route.fulfill({ status: 503, json: { error: "The settings are busy. Try again." } })
      : route.fulfill({ json: { updatedKeys: ["CLIENT_API_ENABLED"], requiresRestart: false } });
  });
  await page.goto("/#/");
  return writes;
}

for (const width of [1440, 1024, 390])
  test(`Home offers to let apps built for Allstarr in at ${width}px`, async ({ page }) => {
    await page.setViewportSize({ width, height: 900 });
    const writes = await openHome(page);
    await expect(notice(page)).toContainText("An app built for Allstarr couldn't connect");
    await expect(page.getByRole("region", { name: "This week", exact: true })).toBeVisible();
    expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(width);
    await page.screenshot({ path: `test-results/apps-turned-away-${width}.png`, fullPage: true });
    await notice(page).getByRole("button", { name: "Turn it on", exact: true }).click();
    await expect(notice(page)).toHaveCount(0);
    expect(writes).toEqual([{ CLIENT_API_ENABLED: "true" }]);
  });

test("The offer stays when it can't be saved, and goes for good with Not now", async ({ page }) => {
  await openHome(page, true);
  await notice(page).getByRole("button", { name: "Turn it on", exact: true }).click();
  await expect(page.getByText("The settings are busy. Try again.")).toBeVisible();
  await notice(page).getByRole("button", { name: "Not now", exact: true }).click();
  await expect(notice(page)).toHaveCount(0);
  await page.reload();
  await expect(page.getByRole("region", { name: "This week", exact: true })).toBeVisible();
  await expect(notice(page)).toHaveCount(0);
});
