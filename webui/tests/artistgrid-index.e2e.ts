import { expect, test, type Page } from "@playwright/test";
import { mockApi, schema } from "./app-api-mocks";
import type { ArtistGridIndexStatus } from "../src/lib/artistgrid-index";

test.afterEach(async ({ page }) => {
  expect(await page.pageErrors()).toEqual([]);
});

const empty: ArtistGridIndexStatus = {
  state: "not_built",
  index: null,
  build: null,
  lastBuild: null,
  storedLists: 0,
  bytes: 0,
};
const built: ArtistGridIndexStatus = {
  state: "built",
  index: { builtAt: "2026-01-02T03:04:05Z", lists: 606, songs: 81234, unreadLists: 0, sizeLimitReached: false },
  build: null,
  lastBuild: { state: "succeeded", at: "2026-01-02T03:04:05Z" },
  storedLists: 606,
  bytes: 48 * 1024 * 1024,
};
const building = (done: number): ArtistGridIndexStatus => ({
  ...empty,
  state: "building",
  build: { jobId: "job-1", refresh: false, cancelling: false, done, total: 606, startedAt: "2026-01-02T03:00:00Z" },
  storedLists: done,
});

// ArtistGrid as one of the household's sources, and the server's side of its song-list copy.
async function mockArtistGrid(page: Page, start: ArtistGridIndexStatus, useMode = "manualOnly") {
  await mockApi(page);
  const state = { status: start, calls: [] as string[] };
  await page.route("**/api/admin/ui/schema", route =>
    route.fulfill({
      json: {
        ...schema,
        providers: schema.providers.map(item =>
          item.id === "lumen-audio" ? { ...item, id: "artistgrid", name: "ArtistGrid", useMode } : item,
        ),
      },
    }),
  );
  const answer = (extra: object = {}) => ({ json: { status: state.status, csrfToken: "token", ...extra } });
  await page.route("**/api/admin/artistgrid/index", route => {
    const method = route.request().method();
    if (method === "DELETE") {
      state.calls.push(`DELETE ${route.request().headers()["x-allstarr-csrf"]}`);
      state.status = empty;
    }
    return route.fulfill(answer());
  });
  await page.route("**/api/admin/artistgrid/index/build", route => {
    state.calls.push(`build ${route.request().headers()["x-allstarr-csrf"]}`);
    state.status = building(0);
    return route.fulfill({ status: 202, ...answer({ jobId: "job-1" }) });
  });
  await page.route("**/api/admin/artistgrid/index/refresh", route => {
    state.calls.push("refresh");
    state.status = { ...building(12), index: built.index, build: { ...building(12).build!, refresh: true } };
    return route.fulfill({ status: 202, ...answer({ jobId: "job-1" }) });
  });
  await page.route("**/api/admin/jobs/job-1/cancel", route => {
    state.calls.push("cancel");
    state.status = { ...empty, storedLists: 12, lastBuild: { state: "cancelled", at: "2026-01-02T03:05:00Z" } };
    return route.fulfill({ json: { jobId: "job-1", state: "cancelled" } });
  });
  return state;
}

const card = (page: Page) => page.getByRole("region", { name: "Find songs by title" });

test("Nothing is fetched until an administrator starts the copy, and the build shows how far it is", async ({
  page,
}) => {
  const state = await mockArtistGrid(page, empty);
  await page.goto("/#/sources/services/artistgrid");

  await expect(card(page)).toContainText("Nothing is fetched until you start it.");
  expect(state.calls).toEqual([]);

  await card(page).getByRole("button", { name: "Build the title index" }).click();
  await expect(card(page)).toContainText("Building: 0 of 606 lists");
  expect(state.calls).toEqual(["build token"]);

  // The card asks again by itself while a build runs.
  state.status = building(120);
  await expect(card(page)).toContainText("Building: 120 of 606 lists");
  await expect(card(page).getByRole("progressbar", { name: "Lists fetched" })).toHaveAttribute("aria-valuenow", "20");

  state.status = built;
  await expect(card(page)).toContainText("606 lists, 81,234 songs, 48 MB on this server.");
  await expect(card(page).getByRole("button", { name: "Refresh" })).toBeVisible();
});

test("A build can be stopped and continued, keeping the lists fetched so far", async ({ page }) => {
  const state = await mockArtistGrid(page, building(12));
  await page.goto("/#/sources/services/artistgrid");

  await card(page).getByRole("button", { name: "Stop" }).click();
  await expect(card(page).getByRole("button", { name: "Continue building" })).toBeVisible();
  expect(state.calls).toEqual(["cancel"]);
});

test("The copy can be refreshed, and removed only after a confirmation", async ({ page }) => {
  const state = await mockArtistGrid(page, built);
  await page.goto("/#/sources/services/artistgrid");

  await card(page).getByRole("button", { name: "Remove…" }).click();
  const dialog = page.getByRole("alertdialog").or(page.getByRole("dialog")).filter({ hasText: "Remove the copy" });
  await expect(dialog).toContainText("Searching with the artist's name keeps working");
  await dialog.getByRole("button", { name: "Cancel" }).click();
  expect(state.calls).toEqual([]);

  await card(page).getByRole("button", { name: "Remove…" }).click();
  await dialog.getByRole("button", { name: "Remove", exact: true }).click();
  await expect(dialog).toBeHidden();
  await expect(card(page).getByRole("button", { name: "Build the title index" })).toBeVisible();
  expect(state.calls).toEqual(["DELETE token"]);

  state.status = built;
  await page.reload();
  await card(page).getByRole("button", { name: "Refresh" }).click();
  await expect(card(page)).toContainText("Refreshing: 12 of 606 lists");
});

test("A build that stopped early says why, and a source that is off offers no copy", async ({ page }) => {
  await mockArtistGrid(page, {
    ...empty,
    storedLists: 40,
    lastBuild: { state: "failed", at: "2026-01-02T03:05:00Z", message: "ArtistGrid refused six lists in a row." },
  });
  await page.goto("/#/sources/services/artistgrid");
  await expect(card(page)).toContainText("The last build stopped early");
  await expect(card(page)).toContainText("ArtistGrid refused six lists in a row. The lists fetched so far are kept.");

  await mockArtistGrid(page, empty, "off");
  await page.reload();
  await expect(page.getByRole("heading", { name: "ArtistGrid" }).first()).toBeVisible();
  await expect(card(page)).toHaveCount(0);
});

test("A copy that is already there can be removed while the source is off", async ({ page }) => {
  const state = await mockArtistGrid(page, { ...built, index: { ...built.index!, unreadLists: 2 } }, "off");
  await page.goto("/#/sources/services/artistgrid");

  await expect(card(page)).toContainText("ArtistGrid didn't send 2 lists. An earlier copy stays in use");
  await expect(card(page).getByRole("button", { name: "Refresh" })).toHaveCount(0);
  await card(page).getByRole("button", { name: "Remove…" }).click();
  await page
    .getByRole("alertdialog")
    .or(page.getByRole("dialog"))
    .getByRole("button", { name: "Remove", exact: true })
    .click();
  await expect(card(page)).toHaveCount(0);
  expect(state.calls).toEqual(["DELETE token"]);
});
