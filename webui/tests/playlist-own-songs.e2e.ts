import { expect, test, type Page } from "@playwright/test";
import { responses, mockApi, chooseMenuItem } from "./app-api-mocks";

test.afterEach(async ({ page }) => {
  expect(await page.pageErrors()).toEqual([]);
});

const link = () =>
  (responses["/api/admin/playlist-links"] as { playlistLinks: Record<string, unknown>[] }).playlistLinks[0];

async function openDetails(page: Page) {
  await page.goto("#/library/playlists");
  await page.getByRole("button", { name: "Open Test playlist playlist details" }).click();
  const details = page.getByRole("dialog", { name: "Test playlist" });
  await expect(details.getByRole("table", { name: "Test playlist tracks", exact: true })).toBeVisible();
  return details;
}

// The other columns have fixed widths, so a panel a little wider than their sum once left the name column nothing.
for (const width of [820, 880, 960, 1100])
  test(`The song table keeps the track name readable in a ${width}px panel`, async ({ page }) => {
    await page.setViewportSize({ width: 1920, height: 1000 });
    await page.addInitScript(
      value => localStorage.setItem("allstarr.panel-width.library/playlists", value),
      String(width),
    );
    await mockApi(page);
    const details = await openDetails(page);
    await expect(details).toHaveCSS("width", `${width}px`);
    const tracks = details.locator("table.track-data-table");
    const name = tracks.getByRole("columnheader", { name: "Track", exact: true });
    expect((await name.boundingBox())!.width).toBeGreaterThanOrEqual(160);
    await expect(tracks.getByText("Test song", { exact: true })).toBeVisible();
    for (const header of ["Artist", "Album", "Plays from", "Time"])
      await expect(tracks.getByRole("columnheader", { name: header, exact: true })).toHaveCount(1);
  });

test("A song the listener added on the media server shows its name and says where it came from", async ({ page }) => {
  await page.setViewportSize({ width: 1280, height: 900 });
  await mockApi(page);
  const song = { title: "Test song", artists: ["Artist"], album: "Album", durationMs: 180_000, routeKind: "local" };
  await page.route("**/api/admin/downloads/artwork/199eb8fb7ba6d6ccd4dd59cdb03182ad", route =>
    route.fulfill({
      contentType: "image/svg+xml",
      body: '<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 32 32"><path fill="red" d="M0 0h32v32H0z"/></svg>',
    }),
  );
  await page.route(
    url => url.pathname === "/api/admin/playlist-links/playlist-link",
    route =>
      route.request().method() !== "GET"
        ? route.fallback()
        : route.fulfill({
            json: {
              id: "playlist-link",
              snapshotId: "playlist-snapshot",
              snapshotVersion: 1,
              latestSourceSnapshotVersion: 1,
              hasNewerSourceGeneration: false,
              name: "Test playlist",
              sourceProviderId: "lumen-audio",
              projectionMode: "resolved",
              targetProtocol: "jellyfin",
              targetPlaylistId: "jellyfin-playlist",
              retrievedAt: "2026-01-01",
              completedAt: "2026-01-01",
              trackCount: 1,
              localCount: 1,
              externalCount: 0,
              unresolvedCount: 0,
              durationMs: 180_000,
              matchedCount: 1,
              reviewCount: 0,
              rejectedCount: 0,
              playableCount: 1,
              routeCoverage: [{ providerId: "local", count: 1 }],
              unknownDurationCount: 0,
              // The source has one song; the playlist on the media server holds a second one the listener put there.
              tracks: [
                {
                  ...song,
                  sourcePosition: 0,
                  position: 1,
                  externalSnapshotId: "snapshot",
                  matchState: "accepted",
                  targetEligible: true,
                  outcomeCode: "included_native_backend_item",
                  targetStatus: "included",
                  providerRoutes: [],
                },
              ],
              clientProjection: {
                protocolId: "allstarr-vpl-playlist-link",
                projectionMode: "resolved",
                trackCount: 2,
                tracks: [
                  { ...song, position: 1, sourcePosition: 0, itemId: "client-track" },
                  {
                    position: 2,
                    sourcePosition: 1,
                    itemId: "199eb8fb7ba6d6ccd4dd59cdb03182ad",
                    title: "Added by hand",
                    artists: ["Someone Else"],
                    album: "Their Album",
                    durationMs: 174_000,
                    routeKind: "local",
                  },
                ],
              },
            },
          }),
  );
  const details = await openDetails(page);
  const rows = details.locator("table.track-data-table tbody > tr");
  await expect(rows).toHaveCount(2);
  await expect(rows.nth(0).locator(".track-added-badge")).toHaveCount(0);
  await expect(rows.nth(1)).toContainText("Added by hand");
  await expect(rows.nth(1)).toContainText("Someone Else");
  await expect(rows.nth(1).locator(".track-added-badge")).toHaveText("Added in Jellyfin");
  // Its cover is the one of the file in the library, since no source song stands behind it.
  await expect(rows.nth(1).locator(".track-art img")).toHaveAttribute(
    "src",
    /\/api\/admin\/downloads\/artwork\/199eb8fb7ba6d6ccd4dd59cdb03182ad$/,
  );
  await rows.nth(1).getByRole("button", { name: "Technical details for Added by hand", exact: true }).click();
  await expect(page.locator(".track-details-menu")).toContainText("Added in Jellyfin, not from");
  await expect(page.locator(".track-details-menu")).not.toContainText("unmatched");
});

test("A Liked Songs playlist on an existing Jellyfin playlist gets its cover from a switch in its panel", async ({
  page,
}) => {
  await page.setViewportSize({ width: 1280, height: 900 });
  await mockApi(page);
  await page.route(
    url => url.pathname === "/api/admin/playlist-links",
    route =>
      route.request().method() === "GET"
        ? route.fulfill({
            json: { playlistLinks: [{ ...link(), sourcePlaylistId: "liked-songs", syncArtwork: false }] },
          })
        : route.fallback(),
  );
  const details = await openDetails(page);
  const cover = details.getByRole("switch", { name: "Set the playlist's cover" });
  await expect(cover).not.toBeChecked();
  await expect(details).toContainText("Puts the Liked Songs cover on the Jellyfin playlist at its next update");
  const update = page.waitForRequest(
    request => request.method() === "PUT" && request.url().endsWith("/api/admin/playlist-links/playlist-link"),
  );
  await cover.click();
  expect((await update).postDataJSON()).toMatchObject({ syncArtwork: true, targetPlaylistId: "jellyfin-playlist" });

  // The setting has one place: the settings dialog no longer repeats it.
  await details.getByRole("button", { name: "Actions" }).click();
  await chooseMenuItem(page, "Edit settings", { exact: false });
  const settings = page.getByRole("dialog", { name: "Edit playlist settings" });
  await expect(settings).toBeVisible();
  await expect(settings.getByText("Set the playlist's cover")).toHaveCount(0);
});

test("A long playlist draws its songs as you scroll, and the filter still searches all of them", async ({ page }) => {
  await page.setViewportSize({ width: 1280, height: 900 });
  await mockApi(page);
  const count = 250;
  const tracks = Array.from({ length: count }, (_, index) => ({
    sourcePosition: index,
    position: index + 1,
    externalSnapshotId: "",
    title: `Song number ${index + 1}`,
    artists: ["Artist"],
    album: "Album",
    durationMs: 180_000,
    routeKind: "local",
    matchState: "accepted",
    targetStatus: "included",
    providerRoutes: [],
  }));
  await page.route(
    url => url.pathname === "/api/admin/playlist-links/playlist-link",
    route =>
      route.request().method() !== "GET"
        ? route.fallback()
        : route.fulfill({
            json: {
              id: "playlist-link",
              snapshotId: "playlist-snapshot",
              snapshotVersion: 1,
              latestSourceSnapshotVersion: 1,
              hasNewerSourceGeneration: false,
              name: "Test playlist",
              sourceProviderId: "lumen-audio",
              projectionMode: "resolved",
              targetProtocol: "jellyfin",
              targetPlaylistId: "jellyfin-playlist",
              retrievedAt: "2026-01-01",
              completedAt: "2026-01-01",
              trackCount: count,
              localCount: count,
              externalCount: 0,
              unresolvedCount: 0,
              durationMs: 180_000 * count,
              matchedCount: count,
              reviewCount: 0,
              rejectedCount: 0,
              playableCount: count,
              routeCoverage: [{ providerId: "local", count }],
              unknownDurationCount: 0,
              clientProjection: null,
              tracks,
            },
          }),
  );
  const details = await openDetails(page);
  const rows = details.locator("table.track-data-table tbody > tr:not(.track-more)");
  const more = details.locator("table.track-data-table tr.track-more");
  await expect(rows).toHaveCount(100);
  await expect(more).toHaveText("Showing the first 100 of 250 songs");

  // Scrolling to the end of what is drawn draws the next songs, until all of them are there.
  await rows.nth(99).scrollIntoViewIfNeeded();
  await expect(rows).toHaveCount(200);
  await rows.nth(199).scrollIntoViewIfNeeded();
  await expect(rows).toHaveCount(250);
  await expect(more).toHaveCount(0);
  await expect(rows.nth(249)).toContainText("Song number 250");

  // A filter looks through every song, drawn or not, and starts from the top again.
  const filter = details.getByPlaceholder("Filter tracks");
  await filter.fill("number 24");
  await expect(rows).toHaveCount(11);
  await expect(rows.first()).toContainText("Song number 24");
  await filter.fill("");
  await expect(rows).toHaveCount(100);
  // Sorting goes over all of them too: longest name order puts a song from the undrawn part first.
  await details
    .locator("table.track-data-table")
    .getByRole("columnheader", { name: "#", exact: true })
    .getByRole("button", { name: "#", exact: true })
    .click();
  await expect(rows.first()).toContainText("Song number 250");
});
