import { expect, test, type Page } from "@playwright/test";
import type { TasteProfile, TogetherListener } from "../src/lib/api";
import { appearance, capture, mockForYou } from "./for-you-fixtures";

async function mockMixRules(page: Page, options: { playlistsFail?: boolean; listeners?: TogetherListener[] } = {}) {
  const forYou = await mockForYou(page);
  const state = {
    profile: {
      ...structuredClone(forYou.taste),
      uncountedPlaylists: [{ id: "pl-sleep", name: "Sleep sounds", songs: 42 }],
      seasonalMarks: { "rec-1": true, "rec-2": true, "rec-3": false },
    } as TasteProfile,
    playlists: [
      { id: "pl-sleep", name: "Sleep sounds", trackCount: 42, writable: true },
      { id: "pl-party", name: "Party at home", trackCount: 120, writable: true },
      { id: "pl-kids", name: "Kids car songs", trackCount: 35, writable: true },
      ...Array.from({ length: 6 }, (_, index) => ({
        id: `pl-${index}`,
        name: `Road trip ${index + 1}`,
        trackCount: 20 + index,
        writable: true,
      })),
    ],
    listeners:
      options.listeners ??
      ([
        { id: "11111111-1111-4111-8111-111111111111", name: "Rowan", youShare: false, theyShare: true },
        { id: "22222222-2222-4222-8222-222222222222", name: "Sasha", youShare: true, theyShare: false },
      ] as TogetherListener[]),
    calls: [] as Array<{ method: string; path: string; body: any }>,
  };
  await page.route("**/api/admin/taste**", async route => {
    const request = route.request(),
      url = new URL(request.url()),
      path = url.pathname,
      method = request.method();
    const body = request.postData() ? request.postDataJSON() : null;
    if (method !== "GET") state.calls.push({ method, path, body });
    if (path.startsWith("/api/admin/taste/playlists/")) {
      const id = decodeURIComponent(path.split("/").at(-1)!);
      const list = state.profile.uncountedPlaylists!.filter(item => item.id !== id);
      if (!body.counted) {
        const playlist = state.playlists.find(item => item.id === id)!;
        list.push({ id, name: playlist.name, songs: playlist.trackCount });
      }
      state.profile.uncountedPlaylists = list;
      return route.fulfill({ json: state.profile });
    }
    if (path === "/api/admin/taste/seasonal") {
      const marks = { ...state.profile.seasonalMarks };
      if (body.seasonal == null) delete marks[body.songKey];
      else marks[body.songKey] = body.seasonal;
      state.profile.seasonalMarks = marks;
      return route.fulfill({ json: state.profile });
    }
    if (path === "/api/admin/taste" && method === "GET") return route.fulfill({ json: state.profile });
    return route.fallback();
  });
  await page.route("**/api/admin/media-targets**", route => {
    const path = new URL(route.request().url()).pathname;
    if (path === "/api/admin/media-targets")
      return route.fulfill({
        json: {
          targets: [{ id: "target-1", protocol: "jellyfin", backendInstanceId: "home", displayName: "Listener" }],
        },
      });
    if (options.playlistsFail)
      return route.fulfill({ status: 502, json: { error: "The media server could not return playlists" } });
    return route.fulfill({ json: { items: state.playlists, nextCursor: null } });
  });
  await page.route("**/api/admin/mixes/together**", route => {
    const request = route.request(),
      path = new URL(request.url()).pathname;
    if (request.method() === "PUT") {
      const body = request.postDataJSON();
      state.calls.push({ method: "PUT", path, body });
      const listener = state.listeners.find(item => path.endsWith(item.id))!;
      listener.youShare = body.enabled;
    }
    return route.fulfill({ json: { listeners: state.listeners } });
  });
  return state;
}

async function openTaste(page: Page) {
  await page.goto("/#/for-you?section=taste");
  await expect(page.getByRole("heading", { name: "Mix rules", exact: true })).toBeVisible();
}

for (const width of [360, 768, 1280])
  for (const theme of ["light", "dark"] as const) {
    test(`Mix rules fit at ${width}px ${theme}`, async ({ page }) => {
      await appearance(page, width, theme);
      await mockMixRules(page);
      await openTaste(page);
      const rules = page.getByRole("region", { name: "Mix rules", exact: true });
      await expect(rules.getByRole("switch", { name: "Sleep sounds counts toward your taste" })).not.toBeChecked();
      await expect(rules.getByRole("switch", { name: "Party at home counts toward your taste" })).toBeChecked();
      await expect(rules).toContainText("1 playlist left out");
      await expect(rules).toContainText("2 songs play only in season · 1 song plays all year");
      await expect(rules).toContainText("Rowan would like a mix together.");
      await expect(rules).toContainText("Waiting for Sasha to agree.");
      await expect(rules.getByRole("button", { name: "Show all 9", exact: true })).toBeVisible();
      await expect(rules.getByRole("switch", { name: /counts toward your taste/ })).toHaveCount(7);
      await rules.scrollIntoViewIfNeeded();
      await capture(page, "taste-mix-rules", width, theme);
    });
  }

test("Playlists are left out and counted again with the keyboard", async ({ page }) => {
  const state = await mockMixRules(page);
  await openTaste(page);
  const rules = page.getByRole("region", { name: "Mix rules", exact: true });
  const party = rules.getByRole("switch", { name: "Party at home counts toward your taste" });
  await party.focus();
  await page.keyboard.press("Space");
  await expect(page.getByText("Party at home no longer counts toward your taste", { exact: true })).toBeVisible();
  await expect(rules).toContainText("2 playlists left out");
  await expect(party).not.toBeChecked();
  const sleep = rules.getByRole("switch", { name: "Sleep sounds counts toward your taste" });
  await sleep.focus();
  await page.keyboard.press("Space");
  await expect(sleep).toBeChecked();
  await expect(rules).toContainText("1 playlist left out");
  expect(state.calls.filter(call => call.path.startsWith("/api/admin/taste/playlists/"))).toEqual([
    { method: "PUT", path: "/api/admin/taste/playlists/pl-party", body: { counted: false } },
    { method: "PUT", path: "/api/admin/taste/playlists/pl-sleep", body: { counted: true } },
  ]);
  await rules.getByRole("searchbox", { name: "Find a playlist" }).fill("road trip 6");
  await expect(rules.getByRole("switch", { name: /counts toward your taste/ })).toHaveCount(1);
});

test("A refused playlist change puts the switch back", async ({ page }) => {
  await mockMixRules(page);
  await page.route("**/api/admin/taste/playlists/**", route =>
    route.fulfill({ status: 404, json: { error: "The playlist could not be read." } }),
  );
  await openTaste(page);
  const party = page.getByRole("switch", { name: "Party at home counts toward your taste" });
  // A plain click: uncheck() would click again when the switch springs back.
  await party.click();
  await expect(page.getByText("Your taste could not be updated. Try again.", { exact: true })).toBeVisible();
  await expect(party).toBeChecked();
});

test("Left-out playlists stay listed when the media server can't list playlists", async ({ page }) => {
  await mockMixRules(page, { playlistsFail: true });
  await openTaste(page);
  await expect(page.getByRole("switch", { name: "Sleep sounds counts toward your taste" })).toBeVisible();
  await expect(page.getByText(/Your playlists couldn't be read from the media server/)).toBeVisible();
});

test("Agreeing to a mix together and stopping it", async ({ page }) => {
  const state = await mockMixRules(page);
  await openTaste(page);
  const rowan = page.getByRole("switch", { name: "Share a mix with Rowan" });
  await rowan.focus();
  await page.keyboard.press("Space");
  await expect(page.getByText("Your mix with Rowan is on its way", { exact: true })).toBeVisible();
  await expect(page.getByRole("region", { name: "Mix rules" })).toContainText(
    "You both agreed. Your mix together is in For you.",
  );
  await page.getByRole("switch", { name: "Share a mix with Sasha" }).uncheck();
  await expect(page.getByText("Stopped sharing a mix with Sasha", { exact: true })).toBeVisible();
  expect(state.calls.filter(call => call.path.includes("/together/"))).toEqual([
    { method: "PUT", path: "/api/admin/mixes/together/11111111-1111-4111-8111-111111111111", body: { enabled: true } },
    { method: "PUT", path: "/api/admin/mixes/together/22222222-2222-4222-8222-222222222222", body: { enabled: false } },
  ]);
});

test("Without other listeners the together section says so", async ({ page }) => {
  await mockMixRules(page, { listeners: [] });
  await openTaste(page);
  await expect(page.getByText("No one else listens on this server yet.", { exact: true })).toBeVisible();
});

test("A mix song is kept for its season from its menu, and Undo forgets the mark", async ({ page }) => {
  const state = await mockMixRules(page);
  await page.goto("/#/for-you?mix=daily-1");
  await page.getByRole("button", { name: "Actions for Blue morning", exact: true }).click();
  await page.getByRole("menuitem", { name: "Only in season", exact: true }).focus();
  await page.keyboard.press("Enter");
  await expect(page.getByText("Blue morning will play only in its season", { exact: true })).toBeVisible();
  await expect(page.getByRole("dialog").getByText("Blue morning", { exact: true })).toHaveCount(0);
  await page.getByRole("button", { name: "Undo", exact: true }).click();
  await expect
    .poll(() => state.calls.find(call => call.path === "/api/admin/taste/seasonal")?.body)
    .toEqual({ songKey: "song-0", seasonal: null });
});
