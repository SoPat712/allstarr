import { expect, test } from "@playwright/test";
import { mockApi } from "./app-api-mocks";
import { BETTER_COPIES_OFFERED } from "../src/lib/library-better-copies";

test.afterEach(async ({ page }) => {
  expect(await page.pageErrors()).toEqual([]);
});

// Better copies are frozen for 3.0: the Library has no tab for them and their old address opens no page.
test.skip(BETTER_COPIES_OFFERED, "Better copies are offered");

test("Library has no Better copies tab while the feature is frozen", async ({ page }) => {
  let calls = 0;
  await mockApi(page);
  await page.route("**/api/admin/library/better-copies**", route => {
    calls++;
    return route.fulfill({ status: 404, json: {} });
  });

  await page.goto("#/library/playlists");
  await expect(page.getByRole("tab", { name: "Playlists", exact: true })).toBeVisible();
  await expect(page.getByRole("tab", { name: "Better copies" })).toHaveCount(0);

  await page.goto("#/library/better-copies");
  await expect(page.getByRole("heading", { name: "This Allstarr view does not exist." })).toBeVisible();
  expect(calls).toBe(0);
});
