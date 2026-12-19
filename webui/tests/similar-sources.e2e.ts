import { expect, test, type Page, type Route } from "@playwright/test";
import { expectContainedMobileGeometry } from "./mobile-geometry";

const fields = [
  ["PLAYBACK_LASTFM_SIMILAR_ENABLED", "lastFmSimilarEnabled"],
  ["PLAYBACK_LISTENBRAINZ_SIMILAR_ENABLED", "listenBrainzSimilarEnabled"],
  ["PLAYBACK_DEEZER_SIMILAR_ENABLED", "deezerSimilarEnabled"],
] as const;

async function reply(route: Route, data: unknown, status = 200) {
  return route.fulfill({ status, contentType: "application/json", body: JSON.stringify(data) });
}
async function mockSimilar(page: Page) {
  const state = {
    reads: 0,
    playback: { lastFmSimilarEnabled: true, listenBrainzSimilarEnabled: true, deezerSimilarEnabled: true } as Record<
      string,
      boolean
    >,
    saves: [] as Array<Record<string, string>>,
  };
  const sources = () => [
    {
      id: "lastfm",
      name: "Last.fm",
      enabled: state.playback.lastFmSimilarEnabled,
      needsAccount: true,
      state: "token-required",
      checkedAt: "2026-12-13T09:58:00Z",
      detail: "No Last.fm account is connected.",
    },
    {
      id: "listenbrainz",
      name: "ListenBrainz",
      enabled: state.playback.listenBrainzSimilarEnabled,
      needsAccount: false,
      state: "rate-limited",
      checkedAt: "2026-12-13T09:59:00Z",
      detail: "Resting for a few minutes.",
    },
    {
      id: "deezer",
      name: "Deezer",
      enabled: state.playback.deezerSimilarEnabled,
      needsAccount: false,
      state: "ok",
      checkedAt: "2026-12-13T10:00:00Z",
      detail: null,
    },
  ];
  await page.route("**/api/admin/**", async route => {
    const path = new URL(route.request().url()).pathname;
    if (path === "/api/admin/auth/me")
      return reply(route, {
        authenticated: true,
        backend: "Jellyfin",
        user: { id: "viewer", name: "Viewer", isAdministrator: true },
      });
    if (path === "/api/admin/auth/oidc/status") return reply(route, { enabled: false });
    if (path === "/api/admin/onboarding/status")
      return reply(route, {
        completed: true,
        setupOpen: false,
        shouldRedirectToSetup: false,
        schemaVersion: "onboarding-v1",
        completedSteps: ["backend-identity"],
        completionSource: "setup-guide",
        revision: 1,
        recoveryNotices: [],
        migration: { available: false, completed: false, firstRun: false },
      });
    if (path === "/api/admin/ui/schema")
      return reply(route, {
        configSections: [
          {
            id: "playback",
            label: "Playback",
            fields: fields.map(([key, value]) => ({ key, label: key, type: "toggle", valuePath: `playback.${value}` })),
          },
        ],
      });
    if (path === "/api/admin/config" && route.request().method() === "POST") {
      const body = (route.request().postDataJSON() as { updates: Record<string, string> }).updates;
      state.saves.push(body);
      for (const [key, value] of fields) if (key in body) state.playback[value] = body[key] === "true";
      return reply(route, { message: "Saved.", updatedKeys: Object.keys(body) });
    }
    if (path === "/api/admin/config") return reply(route, { playback: state.playback });
    if (path === "/api/admin/similar-sources") {
      state.reads++;
      return reply(route, sources());
    }
    if (path === "/api/admin/updates/stream")
      return route.fulfill({ contentType: "text/event-stream", body: ": fixture\n\n" });
    return reply(route, {});
  });
  return state;
}

for (const width of [360, 768, 1280])
  for (const theme of ["light", "dark"] as const) {
    test(`Similar-song source status fits at ${width}px ${theme}`, async ({ page }) => {
      await page.setViewportSize({ width, height: 900 });
      await page.emulateMedia({ colorScheme: theme, reducedMotion: "reduce" });
      await mockSimilar(page);
      await page.goto("/#/settings/mixes");
      const status = page.getByRole("region", { name: "Similar-song sources", exact: true });
      await expect(status).toContainText("Needs an account");
      await expect(status).toContainText("Resting after too many requests");
      await expect(status).toContainText("Working");
      await status.scrollIntoViewIfNeeded();
      await expectContainedMobileGeometry(page);
      await page.screenshot({ path: `test-results/shots-similar-sources/mixes-${width}-${theme}.png`, fullPage: true });
    });
  }

test("Similar-song sources sit with their toggles and follow a change", async ({ page }) => {
  const state = await mockSimilar(page);
  await page.goto("/#/settings/mixes");
  const card = page.getByRole("form", { name: "When a service has no similar songs settings", exact: true });
  const status = card.getByRole("region", { name: "Similar-song sources", exact: true });
  await expect(
    card.getByRole("switch", { name: "Similar songs from Deezer as a last resort", exact: true }),
  ).toBeChecked();
  const rows = status.getByRole("listitem");
  await expect(rows).toHaveCount(3);
  await expect(rows.nth(0)).toContainText("Last.fm");
  await expect(rows.nth(0)).toContainText("No Last.fm account is connected.");
  await expect(rows.nth(0).getByRole("link", { name: "Connect a Last.fm account", exact: true })).toHaveAttribute(
    "href",
    "#/integrations/accounts",
  );
  await expect(rows.nth(2)).toContainText("Deezer");
  await expect(rows.nth(2)).toContainText("Checked");
  const reads = state.reads;
  await card.getByRole("switch", { name: "Similar songs from Deezer as a last resort", exact: true }).click();
  await expect.poll(() => state.saves.at(-1)).toEqual({ PLAYBACK_DEEZER_SIMILAR_ENABLED: "false" });
  await expect(rows.nth(2)).toContainText("Turned off");
  expect(state.reads).toBeGreaterThan(reads);
  await status.getByRole("button", { name: "Refresh similar-song sources", exact: true }).focus();
  const before = state.reads;
  await page.keyboard.press("Enter");
  await expect.poll(() => state.reads).toBe(before + 1);
});
