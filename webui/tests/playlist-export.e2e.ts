import { mkdir } from "node:fs/promises";
import { expect, test, type Page } from "@playwright/test";
import { clickWhenStable, mockApi } from "./app-api-mocks";
import { expectContainedMobileGeometry } from "./mobile-geometry";

test.afterEach(async ({ page }) => {
  expect(await page.pageErrors()).toEqual([]);
});

const bodies = {
  m3u8: "#EXTM3U\n#PLAYLIST:Test playlist\n#EXTINF:180,Artist - Song\nArtist - Song\n",
  csv: "position,title\n1,Song\n",
  json: JSON.stringify({ name: "Test playlist", songs: [{ position: 1, title: "Song" }] }),
};

async function mockExport(page: Page, status = 200) {
  const formats: string[] = [];
  await page.route("**/api/admin/playlist-links/playlist-link/export?*", route => {
    const format = new URL(route.request().url()).searchParams.get("format") as keyof typeof bodies;
    formats.push(format);
    if (status === 409)
      return route.fulfill({
        status,
        json: {
          error: "This playlist has not finished its first sync, so its songs are not known yet.",
          code: "playlist_not_synced",
        },
      });
    return route.fulfill({
      contentType: format === "json" ? "application/json" : format === "csv" ? "text/csv" : "audio/x-mpegurl",
      body: bodies[format],
    });
  });
  return formats;
}

async function openExport(page: Page) {
  await page.goto("#/library/playlists");
  await page.getByRole("button", { name: "Open Test playlist playlist details" }).click();
  const panel = page.getByRole("dialog", { name: "Test playlist" });
  await clickWhenStable(panel.getByRole("button", { name: "Actions" }));
  // The exports share one entry; its choices are opened from the keyboard so the menu can't move under the pointer.
  const item = page.getByRole("menuitem", { name: "Playlist…", exact: true });
  await expect(async () => {
    // A key pressed while the menu is still opening is lost.
    await page.getByRole("menuitem", { name: "Export", exact: true }).focus();
    await page.keyboard.press("ArrowRight");
    await expect(item).toBeVisible({ timeout: 1000 });
  }).toPass();
  await expect(item).toBeEnabled();
  await item.focus();
  await page.keyboard.press("Enter");
  const dialog = page.getByRole("dialog", { name: "Export playlist", exact: true });
  await expect(dialog).toBeVisible();
  return { panel, dialog };
}

async function shot(page: Page, name: string, width: number, theme: "light" | "dark") {
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true);
  if (width <= 390) await expectContainedMobileGeometry(page);
  const folder = process.env.ALLSTARR_SCREENSHOT_DIR ?? "test-results/shots-export";
  await mkdir(folder, { recursive: true });
  await page.screenshot({ path: `${folder}/${name}-${width}-${theme}.png` });
}

for (const width of [360, 768, 1280])
  for (const theme of ["light", "dark"] as const) {
    test(`Playlist export dialog at ${width}px ${theme}`, async ({ page }) => {
      await page.setViewportSize({ width, height: 844 });
      await page.emulateMedia({ colorScheme: theme, reducedMotion: "reduce" });
      await page.addInitScript(value => localStorage.setItem("allstarr.theme", value), theme);
      await mockApi(page);
      await mockExport(page);
      const { dialog } = await openExport(page);
      await expect(dialog.getByRole("radio", { name: /M3U8/ })).toBeChecked();
      // The dialog opens from the side panel and must sit above it, unobscured.
      await dialog.getByRole("radio", { name: /^JSON/ }).click({ trial: true });
      await dialog.getByRole("button", { name: "Download", exact: true }).click({ trial: true });
      await shot(page, "playlist-export", width, theme);
    });
  }

for (const format of ["m3u8", "csv", "json"] as const)
  test(`Export downloads the playlist as ${format}`, async ({ page }) => {
    await mockApi(page);
    const formats = await mockExport(page);
    const { dialog, panel } = await openExport(page);
    await dialog.getByRole("radio", { name: new RegExp(`^${format.toUpperCase()}`) }).check();
    const downloaded = page.waitForEvent("download");
    await dialog.getByRole("button", { name: "Download", exact: true }).click();
    const file = await downloaded;
    expect(file.suggestedFilename()).toBe(`Test playlist.${format}`);
    expect(formats).toEqual([format]);
    let text = "";
    for await (const part of await file.createReadStream()) text += part.toString();
    expect(text).toBe(bodies[format]);
    await expect(dialog).toBeHidden();
    await expect(page.getByText("Test playlist exported.")).toBeVisible();
    await expect(panel).toBeVisible();
  });

test("Export is chosen and downloaded from the keyboard", async ({ page }) => {
  await mockApi(page);
  const formats = await mockExport(page);
  const { dialog } = await openExport(page);
  const m3u8 = dialog.getByRole("radio", { name: /^M3U8/ });
  await m3u8.focus();
  await page.keyboard.press("ArrowDown");
  await expect(dialog.getByRole("radio", { name: /^CSV/ })).toBeChecked();
  await expect(dialog.getByRole("radio", { name: /^CSV/ })).toBeFocused();
  const downloaded = page.waitForEvent("download");
  await page.keyboard.press("Enter");
  expect((await downloaded).suggestedFilename()).toBe("Test playlist.csv");
  expect(formats).toEqual(["csv"]);
});

test("A playlist that hasn't synced yet explains why it can't be exported", async ({ page }) => {
  await mockApi(page);
  await mockExport(page, 409);
  const { dialog } = await openExport(page);
  await dialog.getByRole("button", { name: "Download", exact: true }).click();
  await expect(dialog.getByRole("alert")).toHaveText(
    "This playlist hasn't finished its first update, so its songs aren't known yet. Export it once the update finishes.",
  );
  await expect(dialog).toBeVisible();
  await expect(dialog.getByRole("button", { name: "Download", exact: true })).toBeEnabled();
  await dialog.getByRole("button", { name: "Cancel", exact: true }).click();
  await expect(dialog).toBeHidden();
});
