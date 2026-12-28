import { expect, test, type Page } from "@playwright/test";
import { responses, mockApi } from "./app-api-mocks";

test.afterEach(async ({ page }) => {
  expect(await page.pageErrors()).toEqual([]);
});

// A quiet tone, long enough to be stopped by hand.
function wave(seconds: number) {
  const rate = 8000;
  const file = Buffer.alloc(44 + rate * 2 * seconds);
  file.write("RIFF", 0);
  file.writeUInt32LE(36 + rate * 2 * seconds, 4);
  file.write("WAVEfmt ", 8);
  file.writeUInt32LE(16, 16);
  file.writeUInt16LE(1, 20);
  file.writeUInt16LE(1, 22);
  file.writeUInt32LE(rate, 24);
  file.writeUInt32LE(rate * 2, 28);
  file.writeUInt16LE(2, 32);
  file.writeUInt16LE(16, 34);
  file.write("data", 36);
  file.writeUInt32LE(rate * 2 * seconds, 40);
  for (let i = 0; i < rate * seconds; i++) file.writeInt16LE(Math.round(600 * Math.sin(i / 3)), 44 + i * 2);
  return file;
}

const song = (index: number, title: string, routeKind: "local" | "external") => ({
  sourcePosition: index,
  position: index + 1,
  externalSnapshotId: `snapshot-${index}`,
  title,
  artists: ["Ada Reed"],
  album: "Harbor Lights",
  durationMs: 180_000,
  artworkUrl: null,
  backendItemId: routeKind === "local" ? `library-${index}` : null,
  routeKind,
  routeProviderId: routeKind === "local" ? null : "lumen-audio",
  matchState: "accepted",
  targetEligible: true,
  providerRoutes: [],
});

async function openPlaylist(page: Page, clip: (id: string) => Buffer | null) {
  await mockApi(page);
  const asked: string[] = [];
  await page.route("**/api/admin/downloads/clip/*", route => {
    const id = decodeURIComponent(new URL(route.request().url()).pathname.split("/").at(-1)!);
    asked.push(id);
    const body = clip(id);
    return body ? route.fulfill({ body, contentType: "audio/wav" }) : route.fulfill({ status: 404, json: {} });
  });
  const details = responses["/api/admin/playlist-links/playlist-link"] as Record<string, unknown> | undefined;
  await page.route(
    url => url.pathname === "/api/admin/playlist-links/playlist-link",
    async route => {
      if (route.request().method() !== "GET") return route.fallback();
      const tracks = [
        song(0, "Night Drive", "local"),
        song(1, "Morning Train", "local"),
        song(2, "Paper Boats", "external"),
      ];
      return route.fulfill({
        json: {
          ...details,
          id: "playlist-link",
          snapshotId: "playlist-snapshot",
          snapshotVersion: 1,
          latestSourceSnapshotVersion: 1,
          name: "Test playlist",
          sourceProviderId: "lumen-audio",
          projectionMode: "resolved",
          targetProtocol: "jellyfin",
          targetPlaylistId: "jellyfin-playlist",
          retrievedAt: "2026-01-01",
          completedAt: "2026-01-01",
          trackCount: 3,
          localCount: 2,
          externalCount: 1,
          unresolvedCount: 0,
          matchedCount: 3,
          reviewCount: 0,
          rejectedCount: 0,
          playableCount: 3,
          routeCoverage: [{ providerId: "local", count: 2 }],
          unknownDurationCount: 0,
          durationMs: 540_000,
          tracks,
          clientProjection: null,
        },
      });
    },
  );
  await page.goto("#/library/playlists");
  await page.getByRole("button", { name: "Open Test playlist playlist details" }).click();
  const panel = page.getByRole("dialog", { name: "Test playlist" });
  await expect(panel.getByText("Night Drive", { exact: true })).toBeVisible();
  return { panel, asked };
}

test("A library song's cover plays a clip of the file, one song at a time", async ({ page }) => {
  await page.setViewportSize({ width: 1440, height: 900 });
  const { panel, asked } = await openPlaylist(page, () => wave(20));
  // A streamed song has no file of the library's own to hear.
  await expect(panel.getByRole("button", { name: /^Play a clip of/ })).toHaveCount(2);

  await panel.getByRole("button", { name: "Play a clip of Night Drive" }).click();
  await expect(panel.locator('.song-clip[data-state="playing"]')).toHaveCount(1);
  await expect(panel.getByRole("button", { name: "Stop Night Drive" })).toBeVisible();

  await panel.getByRole("button", { name: "Play a clip of Morning Train" }).click();
  await expect(panel.getByRole("button", { name: "Stop Morning Train" })).toBeVisible();
  await expect(panel.getByRole("button", { name: "Play a clip of Night Drive" })).toBeVisible();
  await expect(panel.locator('.song-clip[data-state="playing"]')).toHaveCount(1);

  await panel.getByRole("button", { name: "Stop Morning Train" }).click();
  await expect(panel.locator('.song-clip[data-state="idle"]')).toHaveCount(2);
  expect([...new Set(asked)]).toEqual(["library-0", "library-1"]);
  // Hearing a clip doesn't open the song's match.
  await expect(page.getByRole("dialog")).toHaveCount(1);
});

test("A song whose file can't be read says so and can be tried again", async ({ page }) => {
  await page.setViewportSize({ width: 1440, height: 900 });
  const { panel } = await openPlaylist(page, () => null);
  await panel.getByRole("button", { name: "Play a clip of Night Drive" }).click();
  await expect(page.getByText("Night Drive couldn't be played. Try again in a moment.")).toBeVisible();
  await expect(panel.getByRole("button", { name: "Play a clip of Night Drive" })).toBeVisible();
});

test("The play button is big enough for a finger on a phone and makes no row wider", async ({ page }) => {
  await page.setViewportSize({ width: 390, height: 844 });
  const { panel } = await openPlaylist(page, () => wave(20));
  const button = panel.getByRole("button", { name: "Play a clip of Night Drive" });
  await button.scrollIntoViewIfNeeded();
  const reach = await button.evaluate(node => {
    const before = getComputedStyle(node, "::before");
    return [parseFloat(before.width), parseFloat(before.height)];
  });
  expect(Math.min(...reach)).toBeGreaterThanOrEqual(44);
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);
});
