import { expect, test, type Page } from "@playwright/test";
import type { WantedSong } from "../src/lib/wanted-api";
import { mockForYou } from "./for-you-fixtures";
import { expectContainedMobileGeometry } from "./mobile-geometry";

const hours = (count: number) => new Date(Date.now() + count * 3_600_000).toISOString();
const roadTrip = "22222222-2222-4222-8222-222222222222",
  mellow = "33333333-3333-4333-8333-333333333333";
const otherListener = "44444444-4444-4444-8444-444444444444";
function song(id: string, overrides: Partial<WantedSong>): WantedSong {
  return {
    id,
    kind: "playlist",
    cause: "noMatch",
    reason: "No service has this song yet.",
    title: "Song",
    artist: "North",
    album: "Open skies",
    playlistName: "Road trip",
    playlistLinkId: roadTrip,
    promotionRunId: null,
    itemId: null,
    attempts: 1,
    firstSeenAt: "2026-12-10T12:00:00Z",
    lastTriedAt: "2026-12-13T08:00:00Z",
    nextTryAt: hours(4),
    waitingOn: null,
    ...overrides,
  };
}
const ownSongs = (): WantedSong[] => [
  song("a0000000-0000-4000-8000-000000000001", { title: "Blue morning", attempts: 2 }),
  song("a0000000-0000-4000-8000-000000000002", {
    title: "Golden hour",
    artist: "Mira",
    album: "Warm light",
    cause: "needsReview",
    reason: "A possible match is waiting for a look.",
    attempts: 0,
    lastTriedAt: null,
  }),
  song("a0000000-0000-4000-8000-000000000003", {
    title: "Night swim",
    artist: "Cedar",
    album: null,
    cause: "unavailable",
    reason: "Matched, but no service can play it right now.",
    playlistName: "Mellow",
    playlistLinkId: mellow,
    waitingOn: "qobuz",
    nextTryAt: hours(1),
  }),
  song("a0000000-0000-4000-8000-000000000004", {
    title: "A very long song title that keeps going so the row has to cope with it on a small phone",
    artist: "Willow and the Extremely Long Band Name",
    album: "Open skies (Deluxe Anniversary Edition)",
    kind: "addition",
    cause: "additionFailed",
    reason: "Adding it to the library stopped on an error.",
    playlistName: null,
    playlistLinkId: null,
    promotionRunId: "b0000000-0000-4000-8000-000000000001",
    attempts: 5,
  }),
];

async function mockWanted(page: Page, options: { admin?: boolean; songs?: WantedSong[]; others?: WantedSong[] } = {}) {
  await mockForYou(page, { admin: options.admin });
  const state = {
    songs: options.songs ?? ownSongs(),
    others: options.others ?? [],
    reads: [] as (string | null)[],
    retries: [] as { id: string; userId: string | null }[],
  };
  await page.route("**/api/admin/ui/schema", route =>
    route.fulfill({ json: { providers: [{ id: "qobuz", name: "Qobuz" }], configSections: [] } }),
  );
  await page.route("**/api/admin/provider-accounts", route =>
    route.fulfill({
      json: {
        accounts: [],
        audienceUsers: [
          { id: "listener", displayName: "Avery Quinn", isTrustedListener: false },
          { id: otherListener, displayName: "Robin Lake", isTrustedListener: false },
        ],
      },
    }),
  );
  await page.route("**/api/admin/wanted**", async route => {
    const url = new URL(route.request().url()),
      userId = url.searchParams.get("userId");
    const list = userId === otherListener ? state.others : state.songs;
    const retry = url.pathname.match(/\/api\/admin\/wanted\/([^/]+)\/retry$/);
    if (retry && route.request().method() === "POST") {
      state.retries.push({ id: retry[1], userId });
      const found = list.find(item => item.id === retry[1]);
      if (!found) return route.fulfill({ status: 404, json: { error: "That wanted song is no longer on the list." } });
      Object.assign(found, { nextTryAt: new Date().toISOString(), waitingOn: null });
      return route.fulfill({ json: found });
    }
    state.reads.push(userId);
    return route.fulfill({ json: { songs: list } });
  });
  return state;
}

test("Lists wanted songs by playlist, filters by cause and tries one again", async ({ page }) => {
  const state = await mockWanted(page);
  await page.goto("/#/library/wanted");
  await expect(page.getByRole("tab", { name: "Wanted" })).toHaveAttribute("aria-selected", "true");
  await expect(page.getByRole("heading", { name: "Still looking for", exact: true })).toBeVisible();
  await expect(page.getByRole("button", { name: "Listener", exact: true })).toHaveCount(0);
  const status = page.getByRole("region", { name: "Wanted songs", exact: true });
  await expect(status).toContainText("4 songs wanted");
  await expect(status).toContainText("3 from playlists");
  await expect(status).toContainText("1 need a look");
  await expect(status).toContainText("1 waiting for a service");
  const groups = page.locator(".wanted-list .group-label");
  await expect(groups).toHaveText(["Mellow · 1", "Road trip · 2", "Library additions · 1"]);
  const night = page.getByRole("region", { name: "Mellow" });
  await expect(night).toContainText("Can't play now");
  await expect(night).toContainText("Waiting for Qobuz to work again");
  await expect(page.getByRole("region", { name: "Road trip" })).toContainText("Tried 2 times · Next try in 4 hours");

  const filters = page.getByRole("radiogroup", { name: "Wanted song filters" });
  await filters.getByRole("radio", { name: /Needs a look/ }).click();
  await expect(page.locator(".wanted-list .item-row")).toHaveCount(1);
  await expect(page.locator(".wanted-list")).toContainText("Golden hour");
  await filters.getByRole("radio", { name: /Can't play/ }).click();
  await expect(page.locator(".wanted-list")).toContainText("Night swim");
  await filters.getByRole("radio", { name: /^All/ }).click();
  await expect(page.locator(".wanted-list .item-row")).toHaveCount(4);

  await page.getByRole("button", { name: "Try Blue morning now" }).click();
  await expect(page.getByText("Looking for Blue morning again now.", { exact: false })).toBeVisible();
  expect(state.retries).toEqual([{ id: "a0000000-0000-4000-8000-000000000001", userId: null }]);
  await expect(page.getByRole("region", { name: "Road trip" })).toContainText("Tried 2 times · Trying again now");

  await page.getByRole("button", { name: "Open Night swim" }).click();
  const panel = page.getByRole("dialog", { name: "Night swim" });
  await expect(panel).toContainText("Matched, but no service can play it right now.");
  await expect(panel).toContainText("Waiting for Qobuz to work again");
  await expect(panel).toContainText("Mellow");
  await expect(panel.getByRole("link", { name: "Open Mellow" })).toHaveAttribute(
    "href",
    `#/library/playlists?playlist=${mellow}`,
  );
  await panel.getByRole("button", { name: "Try now", exact: true }).click();
  await expect(page.getByText("Looking for Night swim again now.", { exact: false })).toBeVisible();
  await expect(panel).not.toContainText("Waiting for Qobuz");
  expect(state.retries.at(-1)).toEqual({ id: "a0000000-0000-4000-8000-000000000003", userId: null });
});

test("A song that left the list disappears when it is tried again", async ({ page }) => {
  const state = await mockWanted(page);
  await page.goto("/#/library/wanted");
  await expect(page.locator(".wanted-list .item-row")).toHaveCount(4);
  state.songs.splice(0, 1);
  await page.getByRole("button", { name: "Try Blue morning now" }).click();
  await expect(page.getByText("Blue morning is no longer wanted.")).toBeVisible();
  await expect(page.locator(".wanted-list .item-row")).toHaveCount(3);
});

test("The wanted list works from the keyboard", async ({ page }) => {
  await mockWanted(page);
  await page.goto("/#/library/wanted");
  const filters = page.getByRole("radiogroup", { name: "Wanted song filters" });
  await filters.getByRole("radio", { name: /^All/ }).focus();
  await page.keyboard.press("ArrowRight");
  await page.keyboard.press("Enter");
  await expect(filters.getByRole("radio", { name: /Not found/ })).toHaveAttribute("aria-checked", "true");
  await expect(page.locator(".wanted-list .item-row")).toHaveCount(1);
  await page.keyboard.press("Tab");
  await expect(page.getByRole("button", { name: "Open Blue morning" })).toBeFocused();
  await page.keyboard.press("Enter");
  const panel = page.getByRole("dialog", { name: "Blue morning" });
  await expect(panel).toContainText("No service has this song yet.");
  await page.keyboard.press("Escape");
  await expect(panel).toHaveCount(0);
  await page.keyboard.press("Tab");
  await expect(page.getByRole("button", { name: "Try Blue morning now" })).toBeFocused();
});

test("An administrator looks at another listener's wanted songs", async ({ page }) => {
  const state = await mockWanted(page, {
    admin: true,
    others: [song("c0000000-0000-4000-8000-000000000001", { title: "Open skies", playlistName: "Shared mix" })],
  });
  await page.goto("/#/library/wanted");
  await expect(page.locator(".wanted-list .item-row")).toHaveCount(4);
  await page.getByRole("button", { name: "Listener", exact: true }).click();
  await expect(page.getByRole("option", { name: "Avery Quinn" })).toHaveCount(0);
  await page.getByRole("option", { name: "Robin Lake" }).click();
  await expect(page.locator(".wanted-list .item-row")).toHaveCount(1);
  await expect(page.getByRole("region", { name: "Shared mix" })).toBeVisible();
  expect(state.reads.at(-1)).toBe(otherListener);
  await page.getByRole("button", { name: "Try Open skies now" }).click();
  await expect(page.getByText("Looking for Open skies again now.", { exact: false })).toBeVisible();
  expect(state.retries).toEqual([{ id: "c0000000-0000-4000-8000-000000000001", userId: otherListener }]);
  state.others = [];
  await page.getByRole("button", { name: "Listener", exact: true }).click();
  await page.getByRole("option", { name: "You" }).click();
  await expect(page.locator(".wanted-list .item-row")).toHaveCount(4);
  expect(state.reads.at(-1)).toBeNull();
  await page.getByRole("button", { name: "Listener", exact: true }).click();
  await page.getByRole("option", { name: "Robin Lake" }).click();
  await expect(page.getByRole("heading", { name: "Nothing is missing for Robin Lake" })).toBeVisible();
});

for (const width of [360, 768, 1280])
  for (const theme of ["light", "dark"] as const) {
    test(`Wanted list and song panel fit at ${width}px ${theme}`, async ({ page }) => {
      await page.setViewportSize({ width, height: 900 });
      await page.emulateMedia({ colorScheme: theme, reducedMotion: "reduce" });
      await mockWanted(page, { admin: true });
      await page.goto("/#/library/wanted");
      await expect(page.locator(".wanted-list .item-row")).toHaveCount(4);
      expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);
      if (width === 360) await expectContainedMobileGeometry(page);
      await page.screenshot({ path: `test-results/shots-ui-wanted/wanted-list-${width}-${theme}.png`, fullPage: true });
      await page.getByRole("button", { name: /^Open A very long song title/ }).click();
      const panel = page.getByRole("dialog", { name: /A very long song title/ });
      await expect(panel).toContainText("Adding it to the library stopped on an error.");
      await expect(panel.getByRole("link", { name: "Open the addition" })).toHaveAttribute(
        "href",
        "#/library/to-library?run=b0000000-0000-4000-8000-000000000001",
      );
      expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);
      await page.screenshot({ path: `test-results/shots-ui-wanted/wanted-panel-${width}-${theme}.png` });
    });
  }

test("An empty wanted list explains what would show here", async ({ page }) => {
  await mockWanted(page, { songs: [] });
  await page.goto("/#/library/wanted");
  await expect(page.getByRole("heading", { name: "Nothing is missing", exact: true })).toBeVisible();
  await expect(page.getByRole("link", { name: "Open playlists" })).toHaveAttribute("href", "#/library/playlists");
  await expect(page.getByRole("radiogroup", { name: "Wanted song filters" })).toHaveCount(0);
  await page.setViewportSize({ width: 360, height: 800 });
  await page.screenshot({ path: "test-results/shots-ui-wanted/wanted-empty-360.png", fullPage: true });
});
