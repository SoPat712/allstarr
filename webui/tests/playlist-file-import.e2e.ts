import { mkdir } from "node:fs/promises";
import { expect, test, type Page } from "@playwright/test";
import { mockApi } from "./app-api-mocks";
import { expectContainedMobileGeometry } from "./mobile-geometry";

test.afterEach(async ({ page }) => {
  expect(await page.pageErrors()).toEqual([]);
});

const csv = "Track Name,Artist Name(s),Album Name,Duration (ms)\nGet Lucky,Daft Punk,Random Access Memories,369000\n";

function preview(mapping: Record<string, number>, songCount = 2) {
  return {
    uploadId: "0f8fad5b-d9cb-469f-a165-70867728950e",
    name: "Road trip",
    format: "csv",
    columns: ["Track Name", "Artist Name(s)", "Album Name", "Duration (ms)"],
    mapping,
    songCount,
    songs: [
      {
        position: 1,
        title: "Get Lucky",
        artists: ["Daft Punk", "Pharrell Williams"],
        album: "Random Access Memories",
        durationMs: 369000,
        isrc: null,
        sourceUrl: null,
      },
      {
        position: 2,
        title: "Instant Crush",
        artists: ["Daft Punk", "Julian Casablancas"],
        album: "Random Access Memories",
        durationMs: 337000,
        isrc: null,
        sourceUrl: null,
      },
    ].slice(0, songCount),
    unreadable: [],
  };
}

async function mockFiles(page: Page) {
  const calls: string[] = [];
  await page.route("**/api/admin/playlist-links/file-preview?*", route => {
    calls.push(`preview ${new URL(route.request().url()).searchParams.get("fileName")}`);
    return route.fulfill({ json: preview({ title: 0, artist: 1, album: 2, duration: 3 }) });
  });
  await page.route("**/api/admin/playlist-links/file-preview/*/mapping", route => {
    calls.push(`mapping ${route.request().postData()}`);
    return route.fulfill({ json: preview(JSON.parse(route.request().postData() ?? "{}"), 1) });
  });
  await page.route("**/api/admin/playlist-links/file-preview/*/import", route => {
    calls.push(`import ${route.request().postData()}`);
    return route.fulfill({ json: { id: "link-file", virtualPlaylistId: "virtual-file", initialJobId: null } });
  });
  return calls;
}

async function openAndChoose(page: Page) {
  await page.goto("#/library/playlists");
  await page.getByRole("button", { name: "Import playlist", exact: true }).click();
  await page
    .getByRole("dialog", { name: "Import a playlist" })
    .getByRole("tab", { name: "From a file", exact: true })
    .click();
  await page
    .getByRole("dialog", { name: "Import a playlist" })
    .getByRole("button", { name: "Choose a playlist file…", exact: true })
    .click();
  const dialog = page.getByRole("dialog", { name: "Import from a file" });
  await expect(dialog).toBeVisible();
  await dialog
    .locator('input[type="file"]')
    .setInputFiles({ name: "Road trip.csv", mimeType: "text/csv", buffer: Buffer.from(csv) });
  await expect(dialog.getByRole("list", { name: "Songs found in the file" })).toBeVisible();
  return dialog;
}

for (const width of [390, 1280])
  for (const theme of ["light", "dark"] as const) {
    test(`Playlist file import shows the songs it found at ${width}px ${theme}`, async ({ page }) => {
      await page.setViewportSize({ width, height: 844 });
      await page.emulateMedia({ colorScheme: theme, reducedMotion: "reduce" });
      await page.addInitScript(value => localStorage.setItem("allstarr.theme", value), theme);
      await mockApi(page);
      await mockFiles(page);
      const dialog = await openAndChoose(page);
      await expect(dialog.getByText("2 songs found in this", { exact: false })).toBeVisible();
      await expect(dialog.getByRole("textbox", { name: "Playlist name" })).toHaveValue("Road trip");
      await expect(dialog.getByRole("button", { name: "Import playlist", exact: true })).toBeEnabled();
      expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true);
      if (width <= 390) await expectContainedMobileGeometry(page);
      const folder = process.env.ALLSTARR_SCREENSHOT_DIR ?? "test-results/shots-file-import";
      await mkdir(folder, { recursive: true });
      await page.screenshot({ path: `${folder}/playlist-file-import-${width}-${theme}.png` });
    });
  }

test("Playlist file import rereads with another column and imports under the chosen name", async ({ page }) => {
  await mockApi(page);
  const calls = await mockFiles(page);
  const dialog = await openAndChoose(page);
  await dialog.getByRole("button", { name: "Album column", exact: true }).click();
  await page.getByRole("option", { name: "Not in this file", exact: true }).click();
  await expect(dialog.getByText("1 song found in this", { exact: false })).toBeVisible();
  const name = dialog.getByRole("textbox", { name: "Playlist name" });
  await name.fill("Summer road trip");
  await dialog.getByRole("button", { name: "Import playlist", exact: true }).click();
  await expect(dialog).toBeHidden();
  await expect(page.getByText("Summer road trip is being imported.", { exact: false })).toBeVisible();
  expect(calls[0]).toBe("preview Road trip.csv");
  expect(calls.some(call => call.startsWith("mapping ") && !call.includes('"album"'))).toBe(true);
  expect(calls.at(-1)).toBe('import {"name":"Summer road trip"}');
});
