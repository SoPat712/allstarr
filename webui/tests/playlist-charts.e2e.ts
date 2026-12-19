import { mkdir } from "node:fs/promises";
import { expect, test, type Locator, type Page } from "@playwright/test";
import { mockApi, nextPlaylistOptions, openOtherPlaylistSources, responses } from "./app-api-mocks";
import { expectContainedMobileGeometry } from "./mobile-geometry";

test.afterEach(async ({ page }) => {
  expect(await page.pageErrors()).toEqual([]);
});

const deezer = [
  { id: "deezer-genre:0", providerId: "charts", name: "Deezer Top 100", owner: "Deezer", trackCount: 100 },
  { id: "deezer-genre:152", providerId: "charts", name: "Deezer Top Rock", owner: "Deezer", trackCount: 100 },
  { id: "deezer:1111111111", providerId: "charts", name: "Deezer Top France", owner: "Deezer", trackCount: 50 },
];
const apple = [
  { id: "apple:us", providerId: "charts", name: "Apple Music Top Songs (US)", owner: "Apple Music", trackCount: 100 },
  { id: "apple:fr", providerId: "charts", name: "Apple Music Top Songs (FR)", owner: "Apple Music", trackCount: 100 },
];

async function mockCharts(page: Page, options: { failFirst?: boolean; followed?: string } = {}) {
  await mockApi(page);
  const sources = responses["/api/admin/playlist-sources"] as { providers: Record<string, unknown>[] };
  await page.route(
    url => url.pathname === "/api/admin/playlist-sources",
    route =>
      route.fulfill({
        json: {
          ...sources,
          providers: [...sources.providers, { id: "charts", displayName: "Public charts", supportsPublicRead: true }],
        },
      }),
  );
  if (options.followed) {
    const links = responses["/api/admin/playlist-links"] as { playlistLinks: Record<string, unknown>[] };
    await page.route(
      url => url.pathname === "/api/admin/playlist-links",
      route =>
        route.request().method() === "GET"
          ? route.fulfill({
              json: {
                ...links,
                playlistLinks: [
                  ...links.playlistLinks,
                  {
                    ...links.playlistLinks[0],
                    id: "followed-chart",
                    name: "Apple Music Top Songs (US)",
                    enabled: true,
                    sourceProviderId: "charts",
                    sourcePlaylistId: options.followed,
                    providerAccountId: null,
                  },
                ],
              },
            })
          : route.fallback(),
    );
  }
  const queries: string[] = [];
  await page.route("**/api/admin/playlist-sources/public/charts/playlists?*", route => {
    const query = new URL(route.request().url()).searchParams;
    queries.push(query.get("sourceUserId") ?? "");
    if (options.failFirst && queries.length === 1)
      return route.fulfill({ status: 502, json: { error: "Deezer didn't answer. Try again in a minute." } });
    const source = query.get("sourceUserId");
    return route.fulfill({
      json: {
        items: source === "deezer" ? deezer : source === "apple" ? apple : [...deezer, ...apple],
        nextCursor: null,
        isPartial: false,
      },
    });
  });
  return queries;
}

async function openCharts(page: Page) {
  await page.goto("#/library/playlists");
  await page.getByRole("button", { name: "Import playlist" }).click();
  const dialog = page.getByRole("dialog", { name: "Import a playlist" });
  await dialog.getByRole("tab", { name: "Charts", exact: true }).click();
  await expect(dialog.getByRole("heading", { name: "Follow a chart" })).toBeVisible();
  return dialog;
}

async function shot(page: Page, name: string, width: number, theme: "light" | "dark") {
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true);
  if (width <= 390) await expectContainedMobileGeometry(page);
  const folder = process.env.ALLSTARR_SCREENSHOT_DIR ?? "test-results/shots-charts";
  await mkdir(folder, { recursive: true });
  await page.evaluate(() => (document.activeElement as HTMLElement | null)?.blur());
  await page.screenshot({ path: `${folder}/${name}-${width}-${theme}.png` });
}

const chartGrid = (dialog: Locator) => dialog.getByRole("radiogroup", { name: "Charts" });

for (const width of [360, 768, 1280])
  for (const theme of ["light", "dark"] as const) {
    test(`Charts tab and grid at ${width}px ${theme}`, async ({ page }) => {
      await page.setViewportSize({ width, height: 844 });
      await page.emulateMedia({ colorScheme: theme, reducedMotion: "reduce" });
      await page.addInitScript(value => localStorage.setItem("allstarr.theme", value), theme);
      await mockCharts(page, { followed: "apple:us" });
      const dialog = await openCharts(page);
      await expect(chartGrid(dialog).getByRole("radio")).toHaveCount(5);
      await expect(chartGrid(dialog).getByRole("radio", { name: /Apple Music Top Songs \(US\)/ })).toBeDisabled();
      await chartGrid(dialog)
        .getByRole("radio", { name: /Deezer Top Rock/ })
        .check();
      expect(await dialog.evaluate(element => element.scrollWidth <= element.clientWidth)).toBe(true);
      await shot(page, "playlist-charts", width, theme);
    });
  }

test("A chart is followed with the charts source, no account and keep-in-sync", async ({ page }) => {
  const queries = await mockCharts(page);
  const dialog = await openCharts(page);
  expect(queries).toEqual(["all"]);
  await dialog.getByRole("tab", { name: "Apple Music", exact: true }).click();
  await expect.poll(() => queries).toEqual(["all", "apple"]);
  await expect(chartGrid(dialog).getByRole("radio")).toHaveCount(2);
  await dialog.getByRole("tab", { name: "Deezer", exact: true }).click();
  await expect.poll(() => queries).toEqual(["all", "apple", "deezer"]);
  await dialog.getByRole("searchbox", { name: "Filter charts" }).fill("france");
  await expect(chartGrid(dialog).getByRole("radio")).toHaveCount(1);
  await chartGrid(dialog)
    .getByRole("radio", { name: /Deezer Top France/ })
    .check();
  await nextPlaylistOptions(dialog);
  await expect(dialog.getByRole("button", { name: "Options and review", exact: true })).toHaveAttribute(
    "aria-current",
    "step",
  );
  await expect(dialog.getByRole("radio", { name: /Keep in sync/ })).toBeChecked();
  const create = page.waitForRequest(
    request => request.method() === "POST" && request.url().endsWith("/api/admin/playlist-links"),
  );
  await dialog.getByRole("button", { name: /^Import (?:\d+ songs|playlist)$/ }).click();
  const input = (await create).postDataJSON();
  expect(input).toMatchObject({
    providerAccountId: null,
    sourceProviderId: "charts",
    sourcePlaylistId: "deezer:1111111111",
    name: "Deezer Top France",
    importMode: "linked",
  });
  await expect(dialog).toBeHidden();
});

test("Charts are chosen from the keyboard", async ({ page }) => {
  await mockCharts(page);
  const dialog = await openCharts(page);
  const first = chartGrid(dialog).getByRole("radio").first();
  await first.focus();
  await page.keyboard.press("Space");
  await expect(first).toBeChecked();
  await page.keyboard.press("ArrowDown");
  await expect(chartGrid(dialog).getByRole("radio").nth(1)).toBeChecked();
  await expect(chartGrid(dialog).getByRole("radio").nth(1)).toBeFocused();
});

test("A failed chart list explains itself and loads on retry; public sources no longer list charts", async ({
  page,
}) => {
  await mockCharts(page, { failFirst: true });
  const dialog = await openCharts(page);
  const failure = dialog.getByRole("alert").filter({ hasText: "Charts are unavailable" });
  await expect(failure).toContainText("Deezer didn't answer. Try again in a minute.");
  await failure.getByRole("button", { name: "Try again" }).click();
  await expect(chartGrid(dialog).getByRole("radio")).toHaveCount(5);
  await dialog.getByRole("tab", { name: "From my accounts", exact: true }).click();
  await openOtherPlaylistSources(dialog);
  await expect(dialog.getByRole("radiogroup", { name: "Import from" })).not.toContainText("Public charts");
});
