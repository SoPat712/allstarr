import { expect, test, type Page, type Route } from "@playwright/test";
import { clickWhenStable } from "./app-api-mocks";
import { expectContainedMobileGeometry } from "./mobile-geometry";

async function json(route: Route, body: unknown, status = 200) {
  await route.fulfill({ status, contentType: "application/json", body: JSON.stringify(body) });
}

async function mockListeners(page: Page, administrator = true) {
  const writes: Record<string, unknown>[] = [];
  let locked = false,
    revision = "first",
    conflict = false,
    unavailable = false,
    gets = 0;
  await page.route("**/api/admin/**", async route => {
    const path = new URL(route.request().url()).pathname;
    if (path === "/api/admin/auth/me")
      return json(route, {
        authenticated: true,
        backend: "Jellyfin",
        user: { id: "admin", name: "Alex", isAdministrator: administrator },
      });
    if (path === "/api/admin/auth/oidc/status") return json(route, { enabled: false });
    if (path === "/api/admin/onboarding/status")
      return json(route, {
        completed: true,
        shouldRedirectToSetup: false,
        migration: { available: false },
        recoveryNotices: [],
      });
    if (path === "/api/admin/updates/stream")
      return route.fulfill({ contentType: "text/event-stream", body: ": fixture\n\n" });
    if (path === "/api/admin/ui/schema") return json(route, { configSections: [], providers: [] });
    if (path === "/api/admin/provider-accounts")
      return json(route, {
        listenersCanConnectOwnAccounts: true,
        audienceUsers: [
          {
            id: "sam",
            displayName: "Sam",
            isAdministrator: true,
            lastActiveAt: "2026-11-06T12:00:00Z",
            playsThisWeek: 36,
            playlistEditingAllowed: true,
            recentPlays: [{ title: "Home again", artist: "River", playedAt: "2026-11-06T12:00:00Z" }],
          },
          { id: "pat", displayName: "Pat" },
        ],
        accounts: [],
      });
    if (path === "/api/admin/playlist-links")
      return json(route, {
        playlistLinks: [
          {
            id: "12345678-1234-1234-1234-123456789abc",
            name: "Road trip",
            targetBackendInstanceId: "main",
            targetPlaylistId: "original",
          },
        ],
      });
    if (path.endsWith("/playlist-forks"))
      return json(
        route,
        path.includes("/sam/")
          ? [
              {
                id: "copy",
                name: "Sam's road trip",
                originalPlaylistId: "allstarr-vpl-12345678123412341234123456789abc",
                originalTargetPlaylistId: "original",
                backendInstanceId: "main",
                createdAt: "2026-10-28T14:00:00Z",
              },
            ]
          : [],
      );
    if (path.endsWith("/clean-only-lock")) {
      if (route.request().method() === "PUT") {
        const body = route.request().postDataJSON();
        writes.push(body);
        if (unavailable) return json(route, { error: "Unavailable" }, 503);
        if (conflict) {
          locked = true;
          revision = "elsewhere";
          return json(route, { error: "Changed" }, 409);
        }
        expect(body.expectedRevision).toBe(revision);
        locked = body.locked;
        revision = "saved";
      } else gets++;
      return json(route, {
        values: { explicitFilter: locked ? "CleanOnly" : "All" },
        householdDefaults: {},
        usesHouseholdDefaults: false,
        revision,
        cleanOnlyLocked: path.includes("/sam/") && locked,
      });
    }
    return json(route, {});
  });
  return {
    writes,
    conflict() {
      conflict = true;
    },
    unavailable(value = true) {
      unavailable = value;
    },
    get gets() {
      return gets;
    },
  };
}

test("administrator toggles lock and reloads a revision conflict", async ({ page }) => {
  const fixture = await mockListeners(page);
  await page.goto("/#/settings/listeners");
  await page.getByRole("button", { name: "Open Sam", exact: true }).click();
  const sam = page.getByRole("dialog", { name: "Sam", exact: true });
  const toggle = sam.getByRole("switch", { name: "Lock clean only", exact: true });
  await clickWhenStable(toggle);
  await expect(toggle).toBeChecked();
  await expect(page.getByRole("status").filter({ hasText: "Listener settings saved." })).toBeVisible();
  expect(fixture.writes).toEqual([{ locked: true, expectedRevision: "first" }]);
  fixture.conflict();
  const before = fixture.gets;
  await toggle.click();
  await expect(page.getByRole("status").filter({ hasText: "Changed elsewhere — reloaded." })).toBeVisible();
  await expect(toggle).toBeChecked();
  await expect(page.getByRole("switch", { name: "Lock clean only for Sam", exact: true })).toBeChecked();
  expect(fixture.writes[1]).toEqual({ locked: false, expectedRevision: "saved" });
  expect(fixture.gets).toBeGreaterThan(before);
});

for (const surface of ["table", "panel"])
  test(`failed lock save preserves the saved choice in the ${surface}`, async ({ page }) => {
    const fixture = await mockListeners(page);
    await page.goto("/#/settings/listeners");
    const tableToggle = page.getByRole("switch", { name: "Lock clean only for Sam", exact: true });
    await expect(tableToggle).toBeEnabled();
    if (surface === "panel") await page.getByRole("button", { name: "Open Sam", exact: true }).click();
    const toggle =
      surface === "panel"
        ? page
            .getByRole("dialog", { name: "Sam", exact: true })
            .getByRole("switch", { name: "Lock clean only", exact: true })
        : tableToggle;
    await expect(toggle).toBeEnabled();
    fixture.unavailable();
    // The panel slides in; a click while it moves can land beside the switch and never reach it.
    await clickWhenStable(toggle);
    await expect(page.getByRole("alert").filter({ hasText: "Listener settings could not be saved." })).toBeVisible();
    await expect(toggle).not.toBeChecked();
    await expect(tableToggle).not.toBeChecked();
    await expect(toggle).toBeEnabled();
    fixture.unavailable(false);
    await toggle.click();
    await expect(page.getByRole("status").filter({ hasText: "Listener settings saved." })).toBeVisible();
    await expect(toggle).toBeChecked();
    await expect(tableToggle).toBeChecked();
    expect(fixture.writes).toEqual(Array(2).fill({ locked: true, expectedRevision: "first" }));
  });

test("listeners page is restricted to administrators", async ({ page }) => {
  await mockListeners(page, false);
  await page.goto("/#/settings/listeners");
  await expect(page.getByRole("heading", { name: "This workspace is for administrators." })).toBeVisible();
  await expect(page.getByRole("switch", { name: "Lock clean only" })).toHaveCount(0);
});

for (const width of [390, 1280])
  for (const theme of ["light", "dark"]) {
    test(`personal copies and empty list at ${width}px ${theme}`, async ({ page }) => {
      await page.setViewportSize({ width, height: 844 });
      await page.addInitScript(value => localStorage.setItem("allstarr.theme", value), theme);
      await mockListeners(page);
      await page.goto("/#/settings/listeners");
      for (const name of ["Sam", "Pat"]) {
        const box = await page.getByRole("button", { name: `Open ${name}`, exact: true }).boundingBox();
        expect(box).not.toBeNull();
        expect(box!.width).toBeGreaterThanOrEqual(44);
        expect(box!.height).toBeGreaterThanOrEqual(43.99);
      }
      await page.getByRole("button", { name: "Open Sam", exact: true }).click();
      const panel = page.getByRole("dialog", { name: "Sam", exact: true });
      await expect(panel).toContainText("Sam's road trip");
      await expect(panel).toContainText("From Road trip");
      await expect(panel).toContainText("This listener can't turn explicit songs back on.");
      await panel.getByRole("button", { name: "Next listener", exact: true }).click();
      await expect(page.getByRole("dialog", { name: "Pat", exact: true })).toContainText("No personal copies");
      expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true);
      if (width === 390) await expectContainedMobileGeometry(page);
      await page.screenshot({ path: `test-results/shots-uisettings/listeners-${width}-${theme}.png`, fullPage: true });
    });
  }

test("Listener table and panel use stored activity and permission details", async ({ page }) => {
  await mockListeners(page);
  await page.goto("/#/settings/listeners");
  const row = page.getByRole("row", { name: "Sam", exact: true });
  await expect(row).toContainText("36");
  await expect(row).toContainText("Allowed");
  await expect(row).toContainText("Admin");
  await expect(page.getByText("Unavailable", { exact: true })).toHaveCount(0);
  await row.getByRole("button", { name: "Open Sam", exact: true }).click();
  const panel = page.getByRole("dialog", { name: "Sam", exact: true });
  await expect(panel.getByLabel("Listener totals", { exact: true })).toContainText("36");
  await expect(panel.getByRole("region", { name: "Recent plays", exact: true })).toContainText("Home again");
  await expect(
    panel.getByRole("region", { name: "Recent plays", exact: true }).getByText("Home again", { exact: true }),
  ).toBeInViewport();
  await expect(panel.getByRole("link", { name: "See their activity", exact: true })).toBeVisible();
});
