import { expect, test, type Page } from "@playwright/test";
import { clickWhenStable } from "./app-api-mocks";
import type { DuplicateCopy, DuplicateGroup, QuarantineEntry } from "../src/lib/library-duplicates";
import { mockForYou } from "./for-you-fixtures";
import { expectContainedMobileGeometry } from "./mobile-geometry";

const shots = "test-results/shots-ui-duplicates";
const token = "csrf-fixture-token";

function copy(id: string, values: Partial<DuplicateCopy>): DuplicateCopy {
  return {
    libraryTrackId: id,
    backendItemId: `item-${id}`,
    backendLibraryId: "music",
    filePath: "/music/North/Open skies/01 Blue morning.flac",
    title: "Blue morning",
    artist: "North",
    album: "Open skies",
    durationMilliseconds: 215_000,
    format: "flac",
    placedByAllstarr: false,
    playlistUses: 0,
    chosen: false,
    action: "keep",
    reason: "Kept: the best format, on its album.",
    ...values,
  };
}

const groups = (): DuplicateGroup[] => [
  {
    key: "blue",
    title: "Blue morning",
    artist: "North",
    evidence: ["isrc", "tags"],
    copies: [
      copy("b1", { playlistUses: 2, reason: "Kept: a playlist uses this copy." }),
      copy("b2", {
        filePath: "/music/North/Blue morning/01 Blue morning.m4a",
        format: "m4a",
        album: "Blue morning",
        placedByAllstarr: true,
        action: "quarantine",
        reason: "Allstarr added this copy; it can be moved to the holding folder and put back later.",
      }),
      copy("b3", {
        filePath: "/music/Singles/Blue morning.mp3",
        format: "mp3",
        album: null,
        durationMilliseconds: 214_000,
        action: "manual",
        reason:
          "This file belongs to the media server's library and Allstarr does not change it. To remove it, delete or move /music/Singles/Blue morning.mp3 yourself, then rescan the library.",
      }),
    ],
  },
  {
    key: "golden",
    title: "Golden hour",
    artist: "Mira",
    evidence: ["audio", "musicbrainz"],
    copies: [
      copy("g1", {
        title: "Golden hour",
        artist: "Mira",
        album: "Warm light",
        filePath: "/music/Mira/Warm light/03 Golden hour.flac",
        chosen: true,
        reason: "Kept: someone chose this copy.",
      }),
      copy("g2", {
        title: "Golden hour",
        artist: "Mira",
        album: "Warm light",
        filePath: "/music/Mira/Warm light (2)/03 Golden hour.flac",
        placedByAllstarr: true,
        action: "quarantine",
        reason: "Allstarr added this copy; it can be moved to the holding folder and put back later.",
      }),
    ],
  },
  {
    key: "long",
    title: "A very long song title that keeps going so the row has to cope with it on a small phone",
    artist: "Willow and the Extremely Long Band Name",
    evidence: ["tags"],
    copies: [
      copy("l1", {
        title: "A very long song title",
        artist: "Willow and the Extremely Long Band Name",
        album: "Open skies (Deluxe Anniversary Edition)",
        filePath:
          "/music/Willow and the Extremely Long Band Name/Open skies (Deluxe Anniversary Edition)/Disc 1/07 A very long song title that keeps going.flac",
      }),
      copy("l2", {
        title: "A very long song title",
        artist: "Willow and the Extremely Long Band Name",
        album: "Open skies",
        format: "ogg",
        filePath:
          "/music/Willow and the Extremely Long Band Name/Open skies/07 A very long song title that keeps going.ogg",
        action: "manual",
        reason:
          "This file belongs to the media server's library and Allstarr does not change it. To remove it, delete or move it yourself, then rescan the library.",
      }),
    ],
  },
];

const heldEntries = (): QuarantineEntry[] => [
  {
    id: "a0000000-0000-4000-8000-000000000001",
    title: "Night swim",
    artist: "Cedar",
    album: "Tides",
    originalPath: "/music/Cedar/Tides/02 Night swim.flac",
    backendItemId: "item-n2",
    keptBackendItemId: "item-n1",
    quarantinedAt: "2026-12-11T18:30:00Z",
    restoredAt: null,
  },
  {
    id: "a0000000-0000-4000-8000-000000000002",
    title: "Open road",
    artist: "North",
    album: null,
    originalPath: "/music/North/Open road.flac",
    backendItemId: "item-o2",
    keptBackendItemId: "item-o1",
    quarantinedAt: "2026-12-01T09:00:00Z",
    restoredAt: "2026-12-02T09:00:00Z",
  },
];

async function mockDuplicates(
  page: Page,
  options: {
    admin?: boolean;
    groups?: DuplicateGroup[];
    held?: QuarantineEntry[];
    changed?: string[];
    conflict?: string[];
  } = {},
) {
  await mockForYou(page, { admin: options.admin ?? true });
  const state = {
    groups: options.groups ?? groups(),
    held: options.held ?? heldEntries(),
    quarantined: [] as { key: string; csrf: string | null }[],
    restored: [] as { id: string; csrf: string | null }[],
    previews: 0,
  };
  await page.route("**/api/admin/library/duplicates**", async route => {
    const request = route.request(),
      path = new URL(request.url()).pathname.replace("/api/admin/library/duplicates", ""),
      method = request.method();
    const reply = (json: unknown, status = 200) => route.fulfill({ json, status });
    const restore = path.match(/^\/quarantine\/([^/]+)\/restore$/);
    if (restore && method === "POST") {
      const id = decodeURIComponent(restore[1]);
      state.restored.push({ id, csrf: request.headers()["x-allstarr-csrf"] ?? null });
      if (options.conflict?.includes(id))
        return reply(
          { error: "Another file now has this copy's place in the library, or the held copy is missing." },
          409,
        );
      const entry = state.held.find(item => item.id === id);
      if (!entry) return reply({ error: "This copy is not in the holding folder." }, 404);
      entry.restoredAt = new Date().toISOString();
      return reply({ restored: true });
    }
    if (path === "/quarantine") return reply({ entries: state.held, csrfToken: token });
    const quarantine = path.match(/^\/([^/]+)\/quarantine$/);
    if (quarantine && method === "POST") {
      const key = decodeURIComponent(quarantine[1]);
      state.quarantined.push({ key, csrf: request.headers()["x-allstarr-csrf"] ?? null });
      const group = state.groups.find(item => item.key === key);
      if (!group) return reply({ error: "This duplicate group has changed. Reload the list." }, 404);
      const moved = group.copies.filter(item => item.action === "quarantine");
      const entries = moved.map((item, index) => ({
        id: `b0000000-0000-4000-8000-00000000000${index + 1}`,
        title: item.title,
        artist: item.artist,
        album: item.album,
        originalPath: item.filePath,
        backendItemId: item.backendItemId,
        keptBackendItemId: group.copies[0].backendItemId,
        quarantinedAt: new Date().toISOString(),
        restoredAt: null,
      }));
      state.held = [...entries, ...state.held];
      group.copies = group.copies.filter(item => item.action !== "quarantine");
      if (group.copies.length < 2) state.groups = state.groups.filter(item => item.key !== key);
      return reply({ group, quarantined: entries, leftForYou: group.copies.filter(item => item.action === "manual") });
    }
    const preview = path.match(/^\/([^/]+)$/);
    if (preview && method === "GET") {
      state.previews++;
      const key = decodeURIComponent(preview[1]),
        group = state.groups.find(item => item.key === key);
      if (!group || options.changed?.includes(key))
        return reply({ error: "This duplicate group has changed. Reload the list." }, 404);
      return reply(group);
    }
    if (path === "" && method === "GET")
      return reply({
        groups: state.groups,
        csrfToken: token,
        canQuarantine: state.groups.reduce(
          (sum, group) => sum + group.copies.filter(item => item.action === "quarantine").length,
          0,
        ),
        leftForYou: state.groups.reduce(
          (sum, group) => sum + group.copies.filter(item => item.action === "manual").length,
          0,
        ),
      });
    return route.fallback();
  });
  return state;
}

const rows = (page: Page) => page.getByRole("list", { name: "Songs with more than one copy" }).getByRole("listitem");

test("Lists duplicate songs with their evidence, plan and counts, and filters them", async ({ page }) => {
  await mockDuplicates(page);
  await page.goto("/#/library/duplicates");
  await expect(page.getByRole("tab", { name: "Duplicates" })).toHaveAttribute("aria-selected", "true");
  await expect(page.getByRole("heading", { name: "Duplicate songs", exact: true })).toBeVisible();
  const status = page.getByRole("region", { name: "Duplicate totals", exact: true });
  await expect(status).toContainText("2 copies Allstarr can move aside");
  await expect(status).toContainText("2 copies kept for you to decide");
  // Songs and held copies are counted once, on their filter chips.
  await expect(status).not.toContainText("songs with more than one copy");
  await expect(status).not.toContainText("holding folder");
  const chips = page.getByRole("radiogroup", { name: "Duplicate filters" });
  await expect(chips.getByRole("radio", { name: "All 3", exact: true })).toBeVisible();
  await expect(chips.getByRole("radio", { name: "Held copies 1", exact: true })).toBeVisible();
  await expect(rows(page)).toHaveCount(3);
  const blue = rows(page).filter({ hasText: "Blue morning" });
  await expect(blue).toContainText("North · 3 copies");
  await expect(blue).toContainText("Same ISRC");
  await expect(blue).toContainText("Same title, artist and length");
  await expect(blue).toContainText("1 to move, 1 for you");
  await expect(rows(page).filter({ hasText: "Golden hour" })).toContainText("Identical audio");
  await expect(rows(page).filter({ hasText: "Golden hour" })).toContainText("Same MusicBrainz recording");
  await expect(rows(page).filter({ hasText: "A very long song title" })).toContainText("Kept for you to decide");

  const filters = page.getByRole("radiogroup", { name: "Duplicate filters" });
  await filters.getByRole("radio", { name: /Can move aside/ }).click();
  await expect(rows(page)).toHaveCount(2);
  await filters.getByRole("radio", { name: /Kept for you to decide/ }).click();
  await expect(rows(page)).toHaveCount(2);
  await expect(page.getByRole("list", { name: "Songs with more than one copy" })).not.toContainText("Golden hour");
  await filters.getByRole("radio", { name: /^All/ }).click();
  await expect(rows(page)).toHaveCount(3);
});

test("A group's panel shows every copy, and moving copies aside asks first and says where they go", async ({
  page,
}) => {
  const state = await mockDuplicates(page);
  await page.goto("/#/library/duplicates");
  await page.getByRole("button", { name: "Open Blue morning by North" }).click();
  const panel = page.getByRole("dialog", { name: "Blue morning" });
  await expect(panel).toContainText("North · 3 copies");
  await expect(panel).toContainText("The files carry the same recording code (ISRC).");
  await expect(panel).toContainText("Allstarr can move 1 copy aside. 1 copy is kept for you to decide on.");
  const copies = panel.locator(".dupe-copy");
  await expect(copies).toHaveCount(3);
  await expect(copies.nth(0)).toContainText("Keep");
  await expect(copies.nth(0)).toContainText("Kept: a playlist uses this copy.");
  await expect(copies.nth(0)).toContainText("Used 2 times");
  await expect(copies.nth(0)).toContainText("Your library (not Allstarr)");
  await expect(copies.nth(1)).toContainText("Move aside");
  await expect(copies.nth(1)).toContainText("/music/North/Blue morning/01 Blue morning.m4a");
  await expect(copies.nth(1)).toContainText("M4A · 3:35 · Added by Allstarr");
  await expect(copies.nth(2)).toContainText("For you to decide");
  await expect(copies.nth(2)).toContainText("delete or move /music/Singles/Blue morning.mp3 yourself");

  await panel.getByRole("button", { name: "Move 1 copy aside…" }).click();
  const confirm = panel.getByRole("region", { name: "Move 1 copy of Blue morning aside?" });
  await expect(confirm).toBeFocused();
  await expect(confirm.getByRole("list", { name: "Files that move" })).toContainText(
    "From/music/North/Blue morning/01 Blue morning.m4aTo.allstarr-quarantine/…/01 Blue morning.m4a",
  );
  await expect(confirm).toContainText("hidden folder at the top of the library folder Allstarr adds songs to");
  await expect(confirm).toContainText("switch to the copy that's kept: /music/North/Open skies/01 Blue morning.flac");
  await expect(confirm).toContainText("1 copy from your library stays where it is.");
  await expect(confirm).toContainText("Nothing is deleted. You can restore it from Held copies at any time.");
  expect(state.previews).toBe(1);
  await panel.getByRole("button", { name: "Cancel", exact: true }).click();
  await expect(confirm).toHaveCount(0);
  expect(state.quarantined).toEqual([]);

  await panel.getByRole("button", { name: "Move 1 copy aside…" }).click();
  await panel.getByRole("button", { name: "Move 1 copy aside", exact: true }).click();
  await expect(page.getByText("Moved 1 copy of Blue morning to the holding folder.", { exact: false })).toBeVisible();
  expect(state.quarantined).toEqual([{ key: "blue", csrf: token }]);
  await expect(panel).toHaveCount(0);
  await expect(rows(page).filter({ hasText: "Blue morning" })).toContainText("North · 2 copies");
  await expect(rows(page).filter({ hasText: "Blue morning" })).toContainText("Kept for you to decide");
  await expect(
    page
      .getByRole("radiogroup", { name: "Duplicate filters" })
      .getByRole("radio", { name: "Held copies 2", exact: true }),
  ).toBeVisible();
});

test("A group that changed since the list was made is not moved", async ({ page }) => {
  const state = await mockDuplicates(page, { changed: ["golden"] });
  await page.goto("/#/library/duplicates");
  await page.getByRole("button", { name: "Open Golden hour by Mira" }).click();
  const panel = page.getByRole("dialog", { name: "Golden hour" });
  await clickWhenStable(panel.getByRole("button", { name: "Move 1 copy aside…" }));
  await expect(panel.getByRole("alert")).toHaveText("This duplicate group has changed. Reload the list.");
  await expect(panel.getByRole("region", { name: /aside\?$/ })).toHaveCount(0);
  expect(state.quarantined).toEqual([]);
});

test("Held copies list what was moved aside and restore one", async ({ page }) => {
  const state = await mockDuplicates(page, {
    conflict: ["a0000000-0000-4000-8000-000000000003"],
    held: [
      ...heldEntries(),
      {
        ...heldEntries()[0],
        id: "a0000000-0000-4000-8000-000000000003",
        title: "Taken place",
        originalPath: "/music/Cedar/Tides/03 Taken place.flac",
      },
    ],
  });
  await page.goto("/#/library/duplicates");
  const filters = page.getByRole("radiogroup", { name: "Duplicate filters" });
  // Restored copies are history: they show under All, never in Held copies.
  const restored = page.getByRole("list", { name: "Restored copies" }).getByRole("listitem");
  await expect(restored).toHaveCount(1);
  await expect(restored.filter({ hasText: "Open road" })).toContainText("Restored");
  await expect(restored.getByRole("button")).toHaveCount(0);
  await filters.getByRole("radio", { name: /Held copies/ }).click();
  await expect(filters.getByRole("radio", { name: "Held copies 2", exact: true })).toBeVisible();
  const held = page.getByRole("list", { name: "Held copies" }).getByRole("listitem");
  await expect(held).toHaveCount(2);
  await expect(held.filter({ hasText: "Open road" })).toHaveCount(0);
  const night = held.filter({ hasText: "Night swim" });
  await expect(night).toContainText("Cedar · Tides");
  await expect(night).toContainText("/music/Cedar/Tides/02 Night swim.flac");
  await expect(night).toContainText("Moved aside");
  await expect(night).toContainText("Held");
  await page.getByRole("button", { name: "Restore Night swim" }).click();
  await expect(
    page.getByText("Restored Night swim to /music/Cedar/Tides/02 Night swim.flac.", { exact: false }),
  ).toBeVisible();
  expect(state.restored).toEqual([{ id: "a0000000-0000-4000-8000-000000000001", csrf: token }]);
  await expect(page.getByRole("button", { name: "Restore Night swim" })).toHaveCount(0);
  await expect(held).toHaveCount(1);
  await expect(filters.getByRole("radio", { name: "Held copies 1", exact: true })).toBeVisible();
  await page.getByRole("button", { name: "Restore Taken place" }).click();
  await expect(
    page.getByText("Another file now has this copy's place in the library, or the held copy is missing."),
  ).toBeVisible();
  await expect(page.getByRole("button", { name: "Restore Taken place" })).toBeEnabled();
});

test("The duplicate finder works from the keyboard", async ({ page }) => {
  const state = await mockDuplicates(page);
  await page.goto("/#/library/duplicates");
  const filters = page.getByRole("radiogroup", { name: "Duplicate filters" });
  await filters.getByRole("radio", { name: /^All/ }).focus();
  await page.keyboard.press("ArrowRight");
  await page.keyboard.press("Enter");
  await expect(filters.getByRole("radio", { name: /Can move aside/ })).toHaveAttribute("aria-checked", "true");
  await expect(rows(page)).toHaveCount(2);
  await page.keyboard.press("Tab");
  await expect(page.getByRole("button", { name: "Open Blue morning by North" })).toBeFocused();
  await page.keyboard.press("Enter");
  const panel = page.getByRole("dialog", { name: "Blue morning" });
  await expect(panel).toBeVisible();
  // Arrow keys step between songs from the panel's own controls (the resize handle keeps its arrows for resizing).
  await panel.getByRole("button", { name: "Close", exact: true }).focus();
  await page.keyboard.press("ArrowDown");
  await expect(page.getByRole("dialog", { name: "Golden hour" })).toBeVisible();
  await page.keyboard.press("ArrowUp");
  await expect(panel).toBeVisible();
  const move = panel.getByRole("button", { name: "Move 1 copy aside…" });
  await move.focus();
  await page.keyboard.press("Enter");
  const confirm = panel.getByRole("region", { name: "Move 1 copy of Blue morning aside?" });
  await expect(confirm).toBeFocused();
  await panel.getByRole("button", { name: "Move 1 copy aside", exact: true }).focus();
  await page.keyboard.press("Enter");
  await expect(page.getByText("Moved 1 copy of Blue morning to the holding folder.", { exact: false })).toBeVisible();
  expect(state.quarantined).toEqual([{ key: "blue", csrf: token }]);
  await expect(panel).toHaveCount(0);

  await filters.getByRole("radio", { name: /Can move aside/ }).focus();
  await page.keyboard.press("End");
  await page.keyboard.press("Enter");
  await expect(filters.getByRole("radio", { name: /Held copies/ })).toHaveAttribute("aria-checked", "true");
  const restore = page.getByRole("button", { name: "Restore Blue morning" });
  await restore.focus();
  await page.keyboard.press("Enter");
  await expect(page.getByText("Restored Blue morning", { exact: false })).toBeVisible();
  expect(state.restored.at(-1)?.csrf).toBe(token);
});

test("Listeners don't see the duplicate finder", async ({ page }) => {
  await mockDuplicates(page, { admin: false });
  await page.goto("/#/library/playlists");
  await expect(page.getByRole("navigation", { name: "Library sections" })).not.toContainText("Duplicates");
  await page.goto("/#/library/duplicates");
  await expect(page.getByRole("heading", { name: "This workspace is for administrators." })).toBeVisible();
});

test("An empty library explains what would show here", async ({ page }) => {
  await mockDuplicates(page, { groups: [], held: [] });
  await page.setViewportSize({ width: 360, height: 800 });
  await page.goto("/#/library/duplicates");
  await expect(page.getByRole("heading", { name: "No duplicate songs", exact: true })).toBeVisible();
  await expect(page.getByRole("radiogroup", { name: "Duplicate filters" })).toHaveCount(0);
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);
  await page.screenshot({ path: `${shots}/duplicates-empty-360.png`, fullPage: true });
});

for (const width of [390, 1280])
  test(`While the list loads, its placeholder rows span the page like the list at ${width}px`, async ({ page }) => {
    await page.setViewportSize({ width, height: 900 });
    await page.emulateMedia({ reducedMotion: "reduce" });
    await mockDuplicates(page);
    // Hold the list request open so the placeholder stays up; the later route takes precedence over the mock.
    let release!: () => void;
    const released = new Promise<void>(resolve => (release = resolve));
    await page.route("**/api/admin/library/duplicates", async route => {
      await released;
      await route.fallback();
    });
    await page.goto("/#/library/duplicates");
    const skeleton = page.getByRole("status", { name: "Loading duplicate songs" });
    await expect(skeleton).toBeVisible();
    // No totals or filter counts until the list is in: "0 songs" would be a guess.
    await expect(page.getByRole("region", { name: "Duplicate totals", exact: true })).toHaveCount(0);
    await expect(page.getByRole("radiogroup", { name: "Duplicate filters" })).toHaveCount(0);
    const section = page.getByRole("region", { name: "Duplicate songs" });
    const [area, box] = [await section.boundingBox(), await skeleton.boundingBox()];
    expect(area && box).toBeTruthy();
    expect(Math.abs(box!.x - area!.x)).toBeLessThanOrEqual(1);
    expect(Math.abs(box!.width - area!.width)).toBeLessThanOrEqual(1);
    const placeholders = skeleton.locator(".skeleton-row");
    await expect(placeholders).toHaveCount(5);
    for (const row of await placeholders.all()) {
      const rowBox = (await row.boundingBox())!;
      expect(Math.abs(rowBox.width - box!.width)).toBeLessThanOrEqual(2);
      // A title bar of real length and a status pill at the far end, as the rows that replace it have.
      const title = (await row.locator(".row-title").boundingBox())!;
      expect(title.width).toBeGreaterThan(width > 600 ? 200 : 100);
      const pill = (await row.locator(".row-pill").boundingBox())!;
      expect(rowBox.x + rowBox.width - (pill.x + pill.width)).toBeLessThanOrEqual(24);
    }
    expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);
    await page.screenshot({ path: `${shots}/duplicates-loading-${width}.png` });
    release();
    await expect(rows(page)).toHaveCount(3);
    await expect(skeleton).toHaveCount(0);
    await expect(page.getByRole("region", { name: "Duplicate totals", exact: true })).toContainText(
      "2 copies Allstarr can move aside",
    );
    await expect(
      page.getByRole("radiogroup", { name: "Duplicate filters" }).getByRole("radio", { name: "All 3", exact: true }),
    ).toBeVisible();
  });

test("A list that can't be loaded says so and loads again from Try again", async ({ page }) => {
  await mockDuplicates(page);
  let failures = 1;
  await page.route("**/api/admin/library/duplicates", async route => {
    if (failures-- > 0) return route.fulfill({ status: 503, json: { error: "The library index is busy. Try again." } });
    await route.fallback();
  });
  await page.goto("/#/library/duplicates");
  const error = page.getByRole("alert").filter({ hasText: "The duplicate list is unavailable" });
  await expect(error).toBeVisible();
  await expect(page.getByRole("status", { name: "Loading duplicate songs" })).toHaveCount(0);
  await error.getByRole("button", { name: "Try again" }).click();
  await expect(rows(page)).toHaveCount(3);
  await expect(page.getByText("The duplicate list is unavailable")).toHaveCount(0);
});

for (const width of [360, 768, 1280])
  for (const theme of ["light", "dark"] as const) {
    test(`Duplicate list, panel, confirmation and held copies fit at ${width}px ${theme}`, async ({ page }) => {
      await page.setViewportSize({ width, height: 900 });
      await page.emulateMedia({ colorScheme: theme, reducedMotion: "reduce" });
      await page.addInitScript(value => localStorage.setItem("allstarr.theme", value), theme);
      await mockDuplicates(page);
      await page.goto("/#/library/duplicates");
      await expect(rows(page)).toHaveCount(3);
      const fits = () => page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth);
      expect(await fits()).toBe(true);
      if (width === 360) await expectContainedMobileGeometry(page);
      await page.screenshot({ path: `${shots}/duplicates-list-${width}-${theme}.png`, fullPage: true });

      await page.getByRole("button", { name: /^Open A very long song title/ }).click();
      const long = page.getByRole("dialog", { name: /A very long song title/ });
      await expect(long).toContainText("These copies belong to your library, so Allstarr leaves them alone.");
      expect(await fits()).toBe(true);
      await page.screenshot({ path: `${shots}/duplicates-panel-left-for-you-${width}-${theme}.png` });
      await page.keyboard.press("Escape");
      await expect(long).toHaveCount(0);

      await page.getByRole("button", { name: "Open Blue morning by North" }).click();
      const panel = page.getByRole("dialog", { name: "Blue morning" });
      await clickWhenStable(panel.getByRole("button", { name: "Move 1 copy aside…" }));
      await expect(panel.getByRole("region", { name: "Move 1 copy of Blue morning aside?" })).toBeVisible();
      expect(await fits()).toBe(true);
      await page.screenshot({ path: `${shots}/duplicates-confirm-${width}-${theme}.png` });
      await page.keyboard.press("Escape");
      await expect(panel).toHaveCount(0);

      await page
        .getByRole("radiogroup", { name: "Duplicate filters" })
        .getByRole("radio", { name: /Held copies/ })
        .click();
      await expect(page.getByRole("list", { name: "Held copies" }).getByRole("listitem")).toHaveCount(1);
      expect(await fits()).toBe(true);
      if (width === 360) await expectContainedMobileGeometry(page);
      await page.screenshot({ path: `${shots}/duplicates-held-${width}-${theme}.png`, fullPage: true });
    });
  }
