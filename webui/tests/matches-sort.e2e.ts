import { expect, test, type Page } from "@playwright/test";
import { chooseOption, mockApi } from "./app-api-mocks";

test.afterEach(async ({ page }) => {
  expect(await page.pageErrors()).toEqual([]);
});

const songs = [
  { id: "alpha", title: "Alpha", confidence: 0.9, provider: "lumen-audio" },
  { id: "bravo", title: "Bravo", confidence: 0.5, provider: "apple-musickit" },
  { id: "charlie", title: "Charlie", confidence: 0.7, provider: "lumen-audio" },
];

// The server sorts the review; this stand-in sorts the same three songs the way each order asks.
const orders: Record<string, (left: (typeof songs)[number], right: (typeof songs)[number]) => number> = {
  confidence_asc: (left, right) => left.confidence - right.confidence,
  confidence_desc: (left, right) => right.confidence - left.confidence,
  title: (left, right) => left.title.localeCompare(right.title),
  title_desc: (left, right) => right.title.localeCompare(left.title),
  plays: (left, right) => left.provider.localeCompare(right.provider) || left.title.localeCompare(right.title),
  plays_desc: (left, right) => right.provider.localeCompare(left.provider) || left.title.localeCompare(right.title),
};

async function mockMatches(page: Page) {
  await mockApi(page);
  const sorts: string[] = [];
  await page.route(
    url => url.pathname === "/api/admin/track-matches",
    async route => {
      const sort = new URL(route.request().url()).searchParams.get("sort") ?? "";
      sorts.push(sort);
      await route.fulfill({
        json: {
          matches: songs.toSorted(orders[sort] ?? orders.confidence_asc).map(song => ({
            externalSnapshotId: song.id,
            providerId: "spotify",
            state: "suggested",
            decisionSource: "automatic",
            confidence: song.confidence,
            threshold: 0.95,
            title: song.title,
            artist: "Artist",
            album: "Album",
            durationMilliseconds: 180_000,
            target: { providerId: song.provider, externalId: `${song.id}-target`, title: song.title, artist: "Artist" },
            providerIdentities: [],
            reasons: [],
            warnings: [],
            candidates: [],
            manualAuthorities: [],
          })),
          pagination: { page: 1, pageSize: 50, total: 3, totalPages: 1 },
          stats: {
            total: 3,
            playlistCount: 1,
            matched: 0,
            accepted: 0,
            unresolved: 0,
            suggested: 3,
            review: 3,
            rejected: 0,
            attention: 3,
            filters: { needs: 3, automatic: 0, manual: 0, rejected: 0, all: 3 },
          },
        },
      });
    },
  );
  await page.addInitScript(() => localStorage.setItem("matches.filter", "all"));
  return sorts;
}

const rowOrder = (page: Page) =>
  page.locator(".mapping-row").evaluateAll(rows => rows.map(row => row.getAttribute("data-snapshot")));

test("Matches sort from their column headers, each header flipping its order", async ({ page }) => {
  await page.setViewportSize({ width: 1280, height: 900 });
  const sorts = await mockMatches(page);
  await page.goto("/#/library/matches");
  const table = page.getByRole("table", { name: "Matches", exact: true });
  const sure = table.getByRole("columnheader", { name: "Sure", exact: true });
  const title = table.getByRole("columnheader", { name: "From your playlist", exact: true });
  const plays = table.getByRole("columnheader", { name: "Plays as", exact: true });
  await expect.poll(() => rowOrder(page)).toEqual(["bravo", "charlie", "alpha"]);
  // Least sure first is the review order, and the Sure header says so.
  await expect(sure).toHaveAttribute("aria-sort", "ascending");
  await expect(table.locator("th .sort-arrow")).toHaveCount(1);
  // The headers are the only sort control on a wide screen.
  await expect(page.getByRole("button", { name: "Sort matches", exact: true })).toHaveCount(0);

  await sure.getByRole("button", { name: "Sure", exact: true }).click();
  await expect(sure).toHaveAttribute("aria-sort", "descending");
  await expect.poll(() => rowOrder(page)).toEqual(["alpha", "charlie", "bravo"]);
  await sure.getByRole("button", { name: "Sure", exact: true }).click();
  await expect(sure).toHaveAttribute("aria-sort", "ascending");
  await expect.poll(() => rowOrder(page)).toEqual(["bravo", "charlie", "alpha"]);

  await title.getByRole("button", { name: "From your playlist", exact: true }).click();
  await expect(title).toHaveAttribute("aria-sort", "ascending");
  await expect(sure).toHaveAttribute("aria-sort", "none");
  await expect.poll(() => rowOrder(page)).toEqual(["alpha", "bravo", "charlie"]);
  await title.getByRole("button", { name: "From your playlist", exact: true }).click();
  await expect(title).toHaveAttribute("aria-sort", "descending");
  await expect.poll(() => rowOrder(page)).toEqual(["charlie", "bravo", "alpha"]);

  await plays.getByRole("button", { name: "Plays as", exact: true }).click();
  await expect(plays).toHaveAttribute("aria-sort", "ascending");
  await expect.poll(() => rowOrder(page)).toEqual(["bravo", "alpha", "charlie"]);
  await plays.getByRole("button", { name: "Plays as", exact: true }).click();
  await expect(plays).toHaveAttribute("aria-sort", "descending");
  await expect.poll(() => rowOrder(page)).toEqual(["alpha", "charlie", "bravo"]);

  // A header that was not sorted starts with its first order again: Sure starts least sure first.
  await sure.getByRole("button", { name: "Sure", exact: true }).click();
  await expect(sure).toHaveAttribute("aria-sort", "ascending");
  expect(sorts).toEqual(
    expect.arrayContaining(["confidence_desc", "confidence_asc", "title", "title_desc", "plays", "plays_desc"]),
  );
  expect(sorts.at(-1)).toBe("confidence_asc");
});

test("Matches on a phone keep the header orders in one sort control", async ({ page }) => {
  await page.setViewportSize({ width: 390, height: 844 });
  const sorts = await mockMatches(page);
  await page.goto("/#/library/matches");
  await expect.poll(() => rowOrder(page)).toEqual(["bravo", "charlie", "alpha"]);
  await expect(page.getByRole("columnheader")).toHaveCount(0);
  await page.getByRole("button", { name: "Sort matches", exact: true }).click();
  await expect(page.getByRole("option")).toHaveText([
    "Least sure first",
    "Most sure first",
    "Title A–Z",
    "Title Z–A",
    "Plays as A–Z",
    "Plays as Z–A",
  ]);
  await chooseOption(page, "Title Z–A");
  await expect.poll(() => rowOrder(page)).toEqual(["charlie", "bravo", "alpha"]);
  expect(sorts.at(-1)).toBe("title_desc");
});
