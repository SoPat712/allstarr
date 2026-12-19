import { expect, test, type Page } from "@playwright/test";
import type {
  SmartPlaylistCard,
  SmartPlaylistFields,
  SmartPlaylistInput,
  SmartPlaylistSong,
} from "../src/lib/smart-playlists";
import { mockForYou } from "./for-you-fixtures";
import { expectContainedMobileGeometry } from "./mobile-geometry";

const text = ["is", "isNot", "contains", "notContains", "startsWith", "endsWith"];
const numbers = ["is", "isNot", "gt", "lt", "inTheRange"];
const dates = ["before", "after", "inTheLast", "notInTheLast", "inTheRange"];
const fields: SmartPlaylistFields = {
  fields: [
    { name: "title", type: "text", label: "Title", operators: text, unit: null },
    { name: "artist", type: "text", label: "Artist", operators: text, unit: null },
    { name: "genre", type: "tags", label: "Genre", operators: ["is", "isNot", "contains", "notContains"], unit: null },
    { name: "year", type: "number", label: "Year", operators: numbers, unit: null },
    { name: "dateAdded", type: "date", label: "Added", operators: dates, unit: "days or YYYY-MM-DD" },
    { name: "playCount", type: "number", label: "Plays", operators: numbers, unit: null },
    { name: "lastPlayed", type: "date", label: "Last played", operators: dates, unit: "days or YYYY-MM-DD" },
    { name: "loved", type: "boolean", label: "Hearted", operators: ["is", "isNot"], unit: null },
    { name: "source", type: "text", label: "Source", operators: ["is", "isNot"], unit: null },
    {
      name: "version",
      type: "tags",
      label: "Version",
      operators: ["is", "isNot", "contains", "notContains"],
      unit: null,
    },
  ],
  playlistOperators: ["inPlaylist", "notInPlaylist"],
  sorts: ["title", "artist", "year", "dateAdded", "playCount", "lastPlayed", "random"],
  maximumLimit: 1000,
  maximumRules: 50,
  recipeSources: ["followed", "similar", "rediscover", "hearted", "top", "unplayed"],
};
const song = (
  id: string,
  title: string,
  artist: string,
  source = "library",
  reason: string | null = null,
): SmartPlaylistSong => ({
  source,
  reason,
  song: {
    id,
    canonicalRecordingId: null,
    title,
    artist,
    album: "Open skies",
    duration: 214,
    year: 2019,
    isLocal: source === "library",
  },
});
const songs = [
  song("s1", "Blue morning", "North"),
  song("s2", "Golden hour", "Mira"),
  song("s3", "Night swim", "Cedar", "qobuz"),
  song(
    "s4",
    "A very long song title that keeps going so the preview has to wrap it on a small phone",
    "Willow and the Extremely Long Band Name",
  ),
];
function card(id: string, overrides: Partial<SmartPlaylistCard>): SmartPlaylistCard {
  return {
    id,
    kind: "rules",
    name: "Forgotten hearts",
    description: "Hearted, and last played not in the last 90 days",
    rules: { all: [{ is: { loved: true } }, { notInTheLast: { lastPlayed: 90 } }] },
    recipe: null,
    sort: "random",
    order: null,
    limit: 100,
    inApps: true,
    timeZoneId: "UTC",
    revision: 3,
    songCount: 42,
    matched: 42,
    shortfall: null,
    updatedAt: new Date(Date.now() - 2 * 3_600_000).toISOString(),
    definitionUpdatedAt: "2026-12-10T12:00:00Z",
    playlistId: `allstarr-vpl-${id}`,
    coverArtwork: [],
    ...overrides,
  };
}
const ownPlaylists = (): SmartPlaylistCard[] => [
  card("a0000000-0000-4000-8000-000000000001", {}),
  card("a0000000-0000-4000-8000-000000000002", {
    name: "Eighties rock, no live versions",
    description: 'Genre contains "rock", and year 1980–1989, and version isn\'t "live"',
    rules: {
      all: [{ contains: { genre: "rock" } }, { inTheRange: { year: [1980, 1989] } }, { isNot: { version: "live" } }],
    },
    sort: "year",
    limit: null,
    songCount: 120,
    matched: 120,
    inApps: false,
  }),
  card("a0000000-0000-4000-8000-000000000003", {
    kind: "recipe",
    name: "Friday mix",
    description: "30 songs every Friday: 50% artists you follow, 50% rediscoveries",
    rules: null,
    sort: null,
    limit: null,
    songCount: 30,
    matched: 30,
    recipe: {
      size: 30,
      ingredients: [
        { source: "followed", share: 50 },
        { source: "rediscover", share: 50 },
      ],
      hour: 7,
      weekday: 5,
      broaden: true,
    },
    shortfall: "Too few songs met the recipe as written, so its sources were widened. Your rules were kept.",
  }),
];

async function mockSmart(page: Page, options: { admin?: boolean; playlists?: SmartPlaylistCard[] } = {}) {
  await mockForYou(page, { admin: options.admin });
  const state = {
    playlists: options.playlists ?? ownPlaylists(),
    previews: [] as SmartPlaylistInput[],
    saves: [] as { method: string; id: string | null; body: SmartPlaylistInput }[],
    refreshes: [] as string[],
    deletes: [] as string[],
    conflict: false,
  };
  await page.route("**/api/admin/ui/schema", route =>
    route.fulfill({ json: { providers: [{ id: "qobuz", name: "Qobuz" }], configSections: [] } }),
  );
  await page.route("**/api/admin/smart-playlists**", async route => {
    const request = route.request(),
      url = new URL(request.url()),
      method = request.method();
    const rest = url.pathname.replace(/^\/api\/admin\/smart-playlists\/?/, "");
    const body = request.postData() ? (request.postDataJSON() as SmartPlaylistInput) : null;
    if (rest === "fields") return route.fulfill({ json: fields });
    if (rest === "preview") {
      state.previews.push(body!);
      const rules = JSON.stringify(body!.rules ?? {});
      if (rules.includes('"nope"')) return route.fulfill({ status: 400, json: { error: "Year needs a number." } });
      const matched = rules.includes("Mira") ? 1 : 140;
      return route.fulfill({
        json: {
          matched,
          songs: rules.includes("Mira") ? [songs[1]] : songs,
          description: body!.rules ? "Hearted, and last played not in the last 90 days" : "30 songs every day",
          shortfall: null,
        },
      });
    }
    if (rest === "" && method === "GET") return route.fulfill({ json: state.playlists });
    if (rest === "" && method === "POST") {
      state.saves.push({ method, id: null, body: body! });
      const created = card("b0000000-0000-4000-8000-000000000009", {
        name: body!.name,
        rules: body!.rules ?? null,
        kind: body!.recipe ? "recipe" : "rules",
        recipe: body!.recipe ?? null,
        sort: body!.sort ?? null,
        order: body!.order ?? null,
        limit: body!.limit ?? null,
        inApps: body!.inApps ?? true,
        revision: 1,
        songCount: 4,
        matched: 140,
        description: "Hearted",
      });
      state.playlists = [...state.playlists, created];
      return route.fulfill({ status: 200, json: created });
    }
    const [id, action] = rest.split("/");
    if (action === "refresh") {
      state.refreshes.push(id);
      return route.fulfill({ json: { jobId: "job-1" } });
    }
    if (method === "PUT") {
      state.saves.push({ method, id, body: body! });
      if (state.conflict)
        return route.fulfill({
          status: 409,
          json: { error: "This smart playlist was changed elsewhere. Reload it and save again." },
        });
      const current = state.playlists.find(item => item.id === id)!;
      const updated = {
        ...current,
        name: body!.name,
        rules: body!.rules ?? null,
        sort: body!.sort ?? null,
        order: body!.order ?? null,
        limit: body!.limit ?? null,
        inApps: body!.inApps ?? true,
        revision: current.revision + 1,
      };
      state.playlists = state.playlists.map(item => (item.id === id ? updated : item));
      return route.fulfill({ json: updated });
    }
    if (method === "DELETE") {
      state.deletes.push(id);
      state.playlists = state.playlists.filter(item => item.id !== id);
      return route.fulfill({ json: { deleted: id } });
    }
    const found = state.playlists.find(item => item.id === id);
    return found ? route.fulfill({ json: { playlist: found, songs } }) : route.fulfill({ status: 404, json: {} });
  });
  return state;
}

test("Lists smart playlists and edits one with a live preview", async ({ page }) => {
  const state = await mockSmart(page);
  await page.goto("/#/library/smart");
  await expect(page.getByRole("tab", { name: "Smart playlists" })).toHaveAttribute("aria-selected", "true");
  await expect(page.getByRole("heading", { name: "Smart playlists", exact: true })).toBeVisible();
  const status = page.getByRole("region", { name: "Smart playlist summary" });
  await expect(status).toContainText("2 smart playlists");
  await expect(status).toContainText("1 designed mix");
  await expect(status).toContainText("1 kept out of your apps");
  const rows = page.locator(".smart-list .item-row");
  await expect(rows).toHaveCount(3);
  await expect(rows.nth(0)).toContainText("42 songs · updated 2 hours ago");
  await expect(rows.nth(0)).toContainText("In your apps");
  await expect(rows.nth(1)).toContainText("Not in apps");
  await expect(rows.nth(2)).toContainText("Designed mix");

  await page.getByRole("button", { name: "Edit Forgotten hearts" }).click();
  const panel = page.getByRole("dialog", { name: "Forgotten hearts" });
  await expect(panel.getByRole("textbox", { name: "Name" })).toHaveValue("Forgotten hearts");
  await expect(panel.getByRole("button", { name: "Rule 1 field" })).toContainText("Hearted");
  await expect(panel.getByRole("button", { name: "Rule 2 field" })).toContainText("Last played");
  await expect(panel.getByRole("spinbutton", { name: "Rule 2 days" })).toHaveValue("90");
  const preview = panel.getByRole("region", { name: "Preview" });
  await expect(preview).toContainText("140 songs match now");
  await expect(preview).toContainText("Night swim");
  await expect(preview).toContainText("Cedar · Qobuz");
  await expect(preview).toContainText("Showing the first 4.");

  await panel.getByRole("button", { name: "Add rule" }).click();
  await panel.getByRole("button", { name: "Rule 3 field" }).click();
  await page.getByRole("option", { name: "Artist", exact: true }).click();
  await panel.getByRole("textbox", { name: "Rule 3 value" }).fill("Mira");
  await expect(preview).toContainText("1 song matches now");
  expect(state.previews.at(-1)!.rules).toEqual({
    all: [{ is: { loved: true } }, { notInTheLast: { lastPlayed: 90 } }, { is: { artist: "Mira" } }],
  });
  await panel.getByRole("tab", { name: "Any rule" }).click();
  await expect
    .poll(() => state.previews.at(-1)!.rules)
    .toEqual({ any: [{ is: { loved: true } }, { notInTheLast: { lastPlayed: 90 } }, { is: { artist: "Mira" } }] });

  await panel.getByRole("button", { name: "Save changes" }).click();
  await expect(page.getByText("Forgotten hearts is saved. Your apps show it as a playlist.")).toBeVisible();
  expect(state.saves.at(-1)).toMatchObject({
    method: "PUT",
    id: "a0000000-0000-4000-8000-000000000001",
    body: { name: "Forgotten hearts", sort: "random", limit: 100, expectedRevision: 3 },
  });

  await panel.getByRole("button", { name: "Refresh now" }).click();
  await expect(page.getByText("Working out Forgotten hearts again.", { exact: false })).toBeVisible();
  expect(state.refreshes).toEqual(["a0000000-0000-4000-8000-000000000001"]);
});

test("A rule the server refuses explains why, and a change saved elsewhere keeps the edits", async ({ page }) => {
  const state = await mockSmart(page);
  await page.goto("/#/library/smart");
  await page.getByRole("button", { name: "Edit Forgotten hearts" }).click();
  const panel = page.getByRole("dialog", { name: "Forgotten hearts" });
  await panel.getByRole("button", { name: "Add rule" }).click();
  await panel.getByRole("button", { name: "Rule 3 field" }).click();
  await page.getByRole("option", { name: "Title", exact: true }).click();
  await expect(panel.getByRole("region", { name: "Preview" })).toContainText("Title needs a value.");
  await expect(panel.getByRole("button", { name: "Save changes" })).toBeDisabled();
  await panel.getByRole("textbox", { name: "Rule 3 value" }).fill("nope");
  await expect(panel.getByRole("alert")).toHaveText("Year needs a number.");
  await panel.getByRole("button", { name: "Remove rule 3" }).click();
  state.conflict = true;
  await panel.getByRole("textbox", { name: "Name" }).fill("Hearts I forgot");
  await panel.getByRole("button", { name: "Save changes" }).click();
  await expect(panel.getByRole("alert")).toContainText(
    "This smart playlist was changed elsewhere. Reload it and save again. Your changes are still here.",
  );
  await expect(panel.getByRole("textbox", { name: "Name" })).toHaveValue("Hearts I forgot");
});

test("Creates a smart playlist from a starter and deletes another", async ({ page }) => {
  const state = await mockSmart(page, { playlists: [] });
  await page.goto("/#/library/smart");
  await expect(page.getByRole("heading", { name: "No smart playlists yet" })).toBeVisible();
  await page.getByRole("button", { name: "Recently added", exact: true }).click();
  const panel = page.getByRole("dialog", { name: "New smart playlist" });
  await expect(panel.getByRole("textbox", { name: "Name" })).toHaveValue("Recently added");
  await expect(panel.getByRole("button", { name: "Rule 2 source" })).toContainText("Your library");
  await expect(panel.getByRole("region", { name: "Preview" })).toContainText("140 songs match now");
  await panel.getByRole("button", { name: "Save", exact: true }).click();
  await expect(page.getByText("Recently added is saved.", { exact: false })).toBeVisible();
  expect(state.saves.at(-1)).toMatchObject({
    method: "POST",
    body: {
      name: "Recently added",
      rules: { all: [{ inTheLast: { dateAdded: 30 } }, { is: { source: "library" } }] },
      sort: "dateAdded",
      order: "desc",
    },
  });
  await expect(page.locator(".smart-list .item-row")).toHaveCount(1);

  const saved = page.getByRole("dialog", { name: "Recently added" });
  await saved.getByRole("button", { name: "Delete" }).click();
  const confirm = page.getByRole("alertdialog", { name: "Delete Recently added?" });
  await confirm.getByRole("button", { name: "Delete" }).click();
  await expect(page.getByText("Recently added is deleted and has left your apps.")).toBeVisible();
  expect(state.deletes).toEqual(["b0000000-0000-4000-8000-000000000009"]);
  await expect(page.getByRole("heading", { name: "No smart playlists yet" })).toBeVisible();
});

test("Designs a mix from shares of sources", async ({ page }) => {
  const state = await mockSmart(page);
  await page.goto("/#/library/smart");
  await page.getByRole("button", { name: "New smart playlist" }).click();
  const panel = page.getByRole("dialog", { name: "New smart playlist" });
  await panel.getByRole("tab", { name: "Designed mix" }).click();
  const mixPanel = page.getByRole("dialog", { name: "New designed mix" });
  await expect(mixPanel).toBeVisible();
  await mixPanel.getByRole("textbox", { name: "Name" }).fill("Friday evening");
  await mixPanel.getByRole("checkbox", { name: "Artists you follow" }).click();
  await expect(mixPanel.getByRole("spinbutton", { name: "Share for artists you follow" })).toHaveValue("34");
  await mixPanel.getByRole("spinbutton", { name: "Share for artists you follow" }).fill("40");
  await expect(mixPanel.getByText("Shares add up to 106%. Make them add up to 100%.", { exact: true })).toBeVisible();
  await expect(mixPanel.getByRole("button", { name: "Save", exact: true })).toBeDisabled();
  await mixPanel.getByRole("spinbutton", { name: "Share for hearted songs" }).fill("27");
  await expect(mixPanel.getByText("Shares add up to 100%.", { exact: true })).toBeVisible();
  await mixPanel.getByRole("button", { name: "Made again" }).click();
  await page.getByRole("option", { name: "Every Friday" }).click();
  await mixPanel.getByRole("button", { name: "Remove rule 1" }).click();
  await mixPanel.getByRole("button", { name: "Save", exact: true }).click();
  await expect(page.getByText("Friday evening is saved.", { exact: false })).toBeVisible();
  expect(state.saves.at(-1)!.body).toMatchObject({
    name: "Friday evening",
    rules: null,
    limit: null,
    recipe: {
      size: 30,
      weekday: 5,
      hour: 6,
      broaden: true,
      ingredients: [
        { source: "followed", share: 40 },
        { source: "rediscover", share: 33 },
        { source: "hearted", share: 27 },
      ],
    },
  });
});

test("The editor works from the keyboard", async ({ page }) => {
  await mockSmart(page);
  await page.goto("/#/library/smart");
  await page.getByRole("button", { name: "Edit Forgotten hearts" }).focus();
  await page.keyboard.press("Enter");
  const panel = page.getByRole("dialog", { name: "Forgotten hearts" });
  await expect(panel.getByRole("textbox", { name: "Name" })).toBeVisible();
  await panel.getByRole("textbox", { name: "Name" }).focus();
  await page.keyboard.press("Tab");
  await expect(panel.getByRole("tab", { name: "Smart playlist", exact: true })).toBeFocused();
  await page.keyboard.press("Escape");
  await expect(panel).toHaveCount(0);
});

for (const width of [360, 768, 1280])
  for (const theme of ["light", "dark"] as const) {
    test(`Smart playlists and the editor fit at ${width}px ${theme}`, async ({ page }) => {
      await page.setViewportSize({ width, height: 900 });
      await page.emulateMedia({ colorScheme: theme, reducedMotion: "reduce" });
      await mockSmart(page);
      await page.goto("/#/library/smart");
      await expect(page.locator(".smart-list .item-row")).toHaveCount(3);
      expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);
      if (width === 360) await expectContainedMobileGeometry(page);
      await page.screenshot({ path: `test-results/shots-ui-smart/smart-list-${width}-${theme}.png`, fullPage: true });
      await page.getByRole("button", { name: "Edit Eighties rock, no live versions" }).click();
      const panel = page.getByRole("dialog", { name: "Eighties rock, no live versions" });
      await expect(panel.getByRole("region", { name: "Preview" })).toContainText("A very long song title");
      expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);
      await page.screenshot({ path: `test-results/shots-ui-smart/smart-editor-${width}-${theme}.png` });
      await panel.getByRole("button", { name: "Close", exact: true }).click();
      await page.getByRole("button", { name: "Edit Friday mix" }).click();
      const mix = page.getByRole("dialog", { name: "Friday mix" });
      await expect(mix.getByRole("checkbox", { name: "Artists you follow" })).toBeChecked();
      expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);
      await page.screenshot({ path: `test-results/shots-ui-smart/smart-mix-${width}-${theme}.png` });
    });
  }

test("An empty page offers ready-made starts", async ({ page }) => {
  await mockSmart(page, { playlists: [] });
  await page.setViewportSize({ width: 360, height: 800 });
  await page.goto("/#/library/smart");
  await expect(page.getByRole("button", { name: "Forgotten hearts" })).toBeVisible();
  await expect(page.getByRole("button", { name: "Most played" })).toBeVisible();
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);
  await page.screenshot({ path: "test-results/shots-ui-smart/smart-empty-360.png", fullPage: true });
});
