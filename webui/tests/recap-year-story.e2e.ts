import { expect, test, type Page } from "@playwright/test";
import type { ListeningStats } from "../src/lib/api";
import { appearance, capture, mockForYou } from "./for-you-fixtures";

const stats: ListeningStats = {
  period: { from: "2025-01-01T05:00:00Z", to: "2026-01-01T05:00:00Z", timeZoneId: "America/New_York" },
  playCount: 4210,
  activeDays: 301,
  importedCount: 0,
  observedSince: "2023-02-01T12:00:00Z",
  firstPlayAt: "2023-02-01T12:00:00Z",
  estimatedTimeFromSongLengthsMilliseconds: 900_000_000,
  coverage: { unknownSongIdentityCount: 0, unknownDurationCount: 0 },
  topSongs: [
    { title: "Evening Light", artist: "The Coast", album: "Open Water", playCount: 64 },
    { title: "Harbor Lights", artist: "Mira", album: null, playCount: 40 },
  ],
  topArtists: [{ artist: "The Coast", playCount: 210 }],
  topAlbums: [{ album: "Open Water", artist: "The Coast", playCount: 120 }],
  firstSong: {
    title: "Harbor Lights",
    artist: "Mira",
    album: "Night Ferry",
    playCount: 1,
    artworkUrl: "/api/admin/stats/art?artist=Mira&title=Harbor%20Lights",
  },
  topMonth: { key: "2025-03", plays: 512 },
};

async function mockStats(page: Page, value: Partial<ListeningStats> = {}) {
  await mockForYou(page);
  await page.route("**/api/admin/stats/art?**", route =>
    route.fulfill({
      contentType: "image/svg+xml",
      body: '<svg xmlns="http://www.w3.org/2000/svg" width="80" height="80"><rect width="80" height="80" fill="#4a6fa5"/></svg>',
    }),
  );
  await page.route("**/api/admin/stats?*", route => route.fulfill({ json: { ...stats, ...value } }));
}

for (const width of [360, 768, 1280])
  for (const theme of ["light", "dark"] as const) {
    test(`The year story card fits at ${width}px ${theme}`, async ({ page }) => {
      await appearance(page, width, theme);
      await mockStats(page);
      await page.goto("/#/for-you?section=recap");
      const story = page.getByRole("region", { name: "Your story", exact: true });
      await expect(story).toBeVisible();
      const first = story.getByRole("article", { name: "The first song you played" });
      await expect(first).toContainText("Harbor Lights");
      await expect(first).toContainText("Mira · Night Ferry");
      await expect(first).toContainText("40 plays");
      await expect(first.locator("img")).toHaveAttribute(
        "src",
        "/api/admin/stats/art?artist=Mira&title=Harbor%20Lights",
      );
      const month = story.getByRole("article", { name: "Your biggest month" });
      await expect(month).toContainText("March 2025");
      await expect(month).toContainText("512 plays");
      await capture(page, "recap-year-story", width, theme);
    });
  }

test("A past year names its own story and its first song", async ({ page }) => {
  await mockStats(page);
  await page.goto("/#/for-you?section=recap");
  await page.getByRole("radio", { name: "Past years", exact: true }).click();
  const story = page.getByRole("region", { name: `Your ${new Date().getFullYear() - 1} story`, exact: true });
  await expect(
    story.getByRole("article", { name: `Your first song of ${new Date().getFullYear() - 1}` }),
  ).toContainText("Harbor Lights");
});

test("Only the parts of the story that are known are shown", async ({ page }) => {
  await mockStats(page, { firstSong: null });
  await page.goto("/#/for-you?section=recap");
  const story = page.getByRole("region", { name: "Your story", exact: true });
  await expect(story.getByRole("article", { name: "Your biggest month" })).toContainText("March 2025");
  await expect(story.getByRole("article")).toHaveCount(1);
});

test("No story is shown without plays", async ({ page }) => {
  await mockStats(page, { playCount: 0, topSongs: [], topArtists: [], topAlbums: [], firstSong: null, topMonth: null });
  await page.goto("/#/for-you?section=recap");
  await expect(page.getByText("No plays in this period.", { exact: true })).toBeVisible();
  await expect(page.getByRole("region", { name: "Your story" })).toHaveCount(0);
});
