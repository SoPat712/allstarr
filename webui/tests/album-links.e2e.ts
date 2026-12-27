import { expect, test, type Page } from "@playwright/test";
import { chooseMenuItem, clickWhenStable } from "./app-api-mocks";
import { mkdir } from "node:fs/promises";
import { expectContainedMobileGeometry } from "./mobile-geometry";

const cover = (color: string) =>
  `<svg xmlns="http://www.w3.org/2000/svg" viewBox="0 0 8 8"><rect width="8" height="8" fill="${color}"/></svg>`;
const service = (providerId: string, providerName: string, title: string, state: string, extra: object = {}) => ({
  providerId,
  providerName,
  albumId: `${providerId}-1`,
  title,
  year: 2015,
  songCount: 16,
  imageUrl: `/api/admin/releases/artwork/${providerId}/${providerId}-1`,
  state,
  scope: null as string | null,
  ...extra,
});
const album = (
  id: string,
  title: string,
  artist: string,
  year: number,
  songCount: number,
  services: ReturnType<typeof service>[],
) => ({
  id,
  title,
  artist,
  year,
  songCount,
  imageUrl: `/api/admin/downloads/artwork/${id}`,
  checkedAt: "2026-12-27T12:00:00Z",
  services,
});

// Shaped like the server's album review.
const albums = () => [
  album("lib-gente", "Mi Gente", "J Balvin", 2017, 1, [
    service("deezer", "Deezer", "Mi Gente", "candidate", {
      year: 2017,
      songCount: 1,
      reason: "Same title and artist. None of its songs match by title and length.",
      onlyHere: [{ title: "Mi Gente", durationMs: 189_000 }],
      onlyThere: [{ title: "Mi Gente (feat. Beyoncé)", durationMs: 209_000 }],
    }),
  ]),
  album("lib-badlands", "Badlands", "Halsey", 2015, 11, [
    service("applemusickit", "Apple Music", "BADLANDS (Deluxe)", "songs"),
    service("deezer", "Deezer", "BADLANDS", "songs", { songCount: 11 }),
  ]),
  album("lib-brat", "BRAT", "Charli xcx", 2024, 15, [
    service("deezer", "Deezer", "BRAT", "same", { scope: "household", year: 2024, songCount: 15 }),
  ]),
  album("lib-demos", "Bedroom Demos", "Example Artist", 2020, 6, []),
];
const statusFor = (services: { state: string }[]) => {
  const states = new Set(services.map(item => item.state));
  return states.has("candidate")
    ? "needs-look"
    : states.has("same")
      ? "decided"
      : states.has("not-same")
        ? "apart"
        : states.has("songs")
          ? "linked"
          : "library-only";
};

async function fixture(
  page: Page,
  options: { backend?: string; administrator?: boolean; unchecked?: number; problem?: string } = {},
) {
  const { backend = "Jellyfin", administrator = true, unchecked = 0, problem = null } = options;
  const library = albums();
  const writes: { method: string; path: string; body: unknown }[] = [];
  const shape = (item: (typeof library)[number]) => ({ ...item, status: statusFor(item.services) });
  await page.route("**/api/**", async route => {
    const url = new URL(route.request().url()),
      method = route.request().method(),
      at = url.pathname;
    let body: unknown = {};
    if (at.endsWith("/auth/me"))
      body = {
        authenticated: true,
        backend,
        user: { id: "avery", name: "Avery", isAdministrator: administrator },
      };
    if (at.endsWith("/onboarding/status"))
      body = {
        completed: true,
        shouldRedirectToSetup: false,
        setupOpen: false,
        completedSteps: [],
        recoveryNotices: [],
        migration: {},
      };
    if (at.endsWith("/ui/schema"))
      body = {
        activeBackend: backend,
        providers: [
          { id: "applemusickit", name: "Apple Music", categories: ["streaming"] },
          { id: "deezer", name: "Deezer", categories: ["streaming"] },
        ],
      };
    if (at === "/api/admin/track-matches")
      body = {
        matches: [],
        stats: {
          total: 0,
          playlistCount: 0,
          matched: 0,
          accepted: 0,
          automatic: 0,
          manualMatches: 0,
          manualRejections: 0,
          suggested: 0,
          ambiguous: 0,
          review: 0,
          unresolved: 0,
          rejected: 0,
          attention: 0,
          filters: { needs: 0, automatic: 0, manual: 0, rejected: 0, all: 0 },
        },
        pagination: { page: 1, pageSize: 50, total: 0, totalPages: 1 },
      };
    if (at === "/api/admin/playlist-links") body = { playlistLinks: [] };
    if (at.includes("/artwork/"))
      return route.fulfill({ contentType: "image/svg+xml", body: cover(at.includes("/downloads/") ? "#456" : "#a54") });
    if (at.startsWith("/api/admin/album-links")) {
      const parts = at.split("/").slice(4).map(decodeURIComponent);
      if (parts[0] === "review") {
        writes.push({ method, path: `review${url.search}`, body: null });
        body = { queued: true, running: false };
      } else if (!parts.length) {
        const filter = url.searchParams.get("filter") ?? "needs-look",
          q = (url.searchParams.get("q") ?? "").toLowerCase();
        const rows = library.map(shape).filter(row => `${row.title} ${row.artist}`.toLowerCase().includes(q));
        const count = (status: string) => rows.filter(row => row.status === status).length;
        body = {
          counts: {
            needsLook: count("needs-look"),
            linked: count("linked"),
            decided: count("decided"),
            apart: count("apart"),
            unchecked,
            all: rows.length,
          },
          albums: rows.filter(row => filter === "all" || row.status === filter),
          nextCursor: null,
          checking: false,
          problem,
        };
      } else {
        const item = library.find(row => row.id === parts[0])!;
        if (parts.length === 3) {
          const target = item.services.find(row => row.providerId === parts[1] && row.albumId === parts[2])!;
          const request = method === "PUT" ? route.request().postDataJSON() : { scope: url.searchParams.get("scope") };
          writes.push({ method, path: parts.join("/"), body: request });
          if (method === "PUT")
            Object.assign(target, { state: request.same ? "same" : "not-same", scope: request.scope });
          else Object.assign(target, { state: "candidate", scope: null });
        }
        body = shape(item);
      }
    }
    if (at.endsWith("/updates/stream"))
      return route.fulfill({ contentType: "text/event-stream", body: ": fixture\n\n" });
    await route.fulfill({ json: body });
  });
  return writes;
}

for (const width of [390, 1024, 1440])
  for (const theme of ["light", "dark"] as const) {
    test(`Albums in Matches list, compare and answer at ${width} ${theme}`, async ({ page }) => {
      await page.setViewportSize({ width, height: 900 });
      await page.emulateMedia({ colorScheme: theme, reducedMotion: "reduce" });
      await page.addInitScript(value => localStorage.setItem("allstarr.theme", value), theme);
      const writes = await fixture(page);
      await page.goto("#/library/matches");
      await page.getByRole("tab", { name: "Albums", exact: true }).click();
      await expect(page).toHaveURL(/#\/library\/matches\?view=albums$/);
      const status = page.getByRole("region", { name: "Album links", exact: true });
      await expect(status).toContainText("4 library albums");
      await expect(status).toContainText("1 needs a look");
      await expect(status).not.toContainText("still to check");
      const rows = page.locator(".link-list .item-row");
      await expect(rows).toHaveCount(1);
      await expect(rows.first()).toContainText("J Balvin · 1 song · Deezer: same title, but the songs don't match");
      if (width <= 760) await expectContainedMobileGeometry(page);
      await mkdir("test-results/albums", { recursive: true });
      await page.getByRole("radio", { name: "All 4", exact: true }).click();
      await expect(rows).toHaveCount(4);
      await page.screenshot({ path: `test-results/albums/list-${width}-${theme}.png` });
      await page.getByRole("radio", { name: "Needs a look 1", exact: true }).click();

      await page.getByRole("button", { name: "Open Mi Gente", exact: true }).click();
      const panel = page.getByRole("dialog", { name: "Mi Gente", exact: true });
      await expect(panel).toContainText("J Balvin · 2017 · 1 song");
      const ask = panel.getByRole("region", { name: "Same album or not?" });
      await expect(ask).toContainText("Deezer · 2017 · 1 song");
      await expect(ask).toContainText("Same title and artist. None of its songs match by title and length.");
      await expect(ask).toContainText(/Only in yours\s*Mi Gente · 3:09/);
      await expect(ask).toContainText(/Only on Deezer\s*Mi Gente \(feat\. Beyoncé\) · 3:29/);
      await expect(ask.locator("img").first()).toBeVisible();
      await page.screenshot({ path: `test-results/albums/panel-${width}-${theme}.png` });

      await ask.getByRole("button", { name: "Same album", exact: true }).click();
      await expect(page.getByText("Deezer's Mi Gente is now the same album as yours.")).toBeVisible();
      expect(writes.at(-1)).toEqual({
        method: "PUT",
        path: "lib-gente/deezer/deezer-1",
        body: { same: true, scope: "household" },
      });
      const decisions = panel.getByRole("region", { name: "Your decisions" });
      await expect(decisions).toContainText("You said same album, for the household");
      await expect(panel).toContainText("Your album. Songs you don't have can play from Deezer");
      await decisions.getByRole("button", { name: "Undo", exact: true }).click();
      expect(writes.at(-1)).toEqual({
        method: "DELETE",
        path: "lib-gente/deezer/deezer-1",
        body: { scope: "household" },
      });
      await expect(ask).toBeVisible();
    });
  }

test("A linked album can be kept apart just for you", async ({ page }) => {
  await page.emulateMedia({ reducedMotion: "reduce" });
  const writes = await fixture(page);
  await page.goto("#/library/matches?view=albums&album=lib-badlands");
  const panel = page.getByRole("dialog", { name: "Badlands", exact: true });
  const linked = panel.getByRole("region", { name: "Linked by their songs" });
  await expect(linked).toContainText("BADLANDS (Deluxe)");
  await expect(linked).toContainText("Apple Music · 2015 · 16 songs");
  await mkdir("test-results/albums", { recursive: true });
  await page.screenshot({ path: "test-results/albums/linked.png" });
  await linked.getByRole("button", { name: "Not the same", exact: true }).first().click();
  expect(writes.at(-1)).toMatchObject({ path: "lib-badlands/applemusickit/applemusickit-1", body: { same: false } });
  await page.keyboard.press("Escape");

  await page.getByRole("button", { name: "Open Mi Gente", exact: true }).click();
  const asked = page.getByRole("dialog", { name: "Mi Gente", exact: true });
  await clickWhenStable(asked.getByRole("button", { name: /^Same album: Everyone in the household; choose scope$/ }));
  await chooseMenuItem(page, "Only you", { role: "menuitemradio" });
  await asked.getByRole("button", { name: "Not the same", exact: true }).click();
  expect(writes.at(-1)).toEqual({
    method: "PUT",
    path: "lib-gente/deezer/deezer-1",
    body: { same: false, scope: "you" },
  });
});

test("Albums nobody has checked yet are looked at without pressing anything", async ({ page }) => {
  const writes = await fixture(page, { unchecked: 640 });
  await page.goto("#/library/matches?view=albums");
  await expect(page.getByRole("region", { name: "Album links", exact: true })).toContainText("640 still to check");
  await expect.poll(() => writes).toEqual([{ method: "POST", path: "review?newOnly=true", body: null }]);
  await page.getByRole("searchbox", { name: "Search albums" }).fill("nothing like it");
  await expect(page.getByText("No albums match this search")).toBeVisible();
  await page.getByRole("button", { name: "Check all albums again", exact: true }).click();
  await expect(page.getByText("Checking your library albums on your services.")).toBeVisible();
  expect(writes).toHaveLength(2);
  expect(writes[1]).toEqual({ method: "POST", path: "review", body: null });
});

test("A check that couldn't run says why", async ({ page }) => {
  const problem = "The backend library is not available to this user.";
  const writes = await fixture(page, { unchecked: 640, problem });
  await page.goto("#/library/matches?view=albums");
  await expect(page.getByText("The last check stopped")).toBeVisible();
  await expect(page.getByText(problem)).toBeVisible();
  await mkdir("test-results/albums", { recursive: true });
  await page.screenshot({ path: "test-results/albums/stopped.png" });
  await page.getByRole("button", { name: "Try again", exact: true }).click();
  await expect.poll(() => writes.at(-1)?.path).toBe("review");
});

for (const [who, options] of [
  ["a Subsonic server", { backend: "Subsonic" }],
  ["a listener", { administrator: false }],
] as const)
  test(`Albums isn't offered to ${who}`, async ({ page }) => {
    await fixture(page, options);
    await page.goto("#/library/matches?view=albums");
    await expect(page.getByRole("heading", { name: "Matches", exact: true })).toBeVisible();
    await expect(page.getByRole("tab", { name: "Albums", exact: true })).toHaveCount(0);
    await expect(page.getByRole("region", { name: "Album links", exact: true })).toHaveCount(0);
  });
