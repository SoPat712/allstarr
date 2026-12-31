import { expect, test, type Page, type Route } from "@playwright/test";
import { expectContainedMobileGeometry } from "./mobile-geometry";

function snapshot(configured = false, protocol = "Jellyfin") {
  const server = protocol === "Jellyfin";
  return {
    configuration: {
      enabled: false,
      intervalMinutes: 30,
      listenerUserId: !server && configured ? "test-listener" : null,
      searchQuery: "Get Lucky Daft Punk",
      firstByteBudgetSeconds: 15,
      revision: configured ? 1 : 0,
      hasListenerCredential: !server && configured,
      hasWebhook: false,
      nextRunAt: null as string | null,
      mode: server ? "server-api-key" : "listener",
      hasConfiguration: configured,
      serviceCredentialReady: server,
    },
    protocol,
    inactiveProtocol: server ? "Subsonic" : "Jellyfin",
    listeners: server
      ? []
      : [
          { id: "test-listener", displayName: "Test listener", protocol: "Subsonic", isSynthetic: configured },
          { id: "second-listener", displayName: "Other listener", protocol: "Subsonic", isSynthetic: false },
        ],
    runs: [] as Array<{
      id: string;
      protocol: string;
      mode?: string;
      startedAt: string;
      completedAt: string;
      passed: boolean;
      steps: Array<{ name: string; status: string; latencyMilliseconds: number; reason: string | null }>;
      alertStatus: string;
    }>,
    runningJobId: null as string | null,
  };
}

async function respond(route: Route, body: unknown, status = 200) {
  await route.fulfill({ status, contentType: "application/json", body: JSON.stringify(body) });
}

async function mockHealth(page: Page, health: (route: Route) => Promise<void>, administrator = true) {
  await page.route("**/api/admin/**", async route => {
    const path = new URL(route.request().url()).pathname;
    if (path === "/api/admin/auth/me")
      return respond(route, {
        authenticated: true,
        backend: "Jellyfin",
        user: { id: "viewer", name: "Viewer", isAdministrator: administrator },
      });
    if (path === "/api/admin/auth/oidc/status") return respond(route, { enabled: false });
    if (path === "/api/admin/onboarding/status")
      return respond(route, {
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
    if (path === "/api/admin/ui/schema") return respond(route, { configSections: [] });
    if (path.startsWith("/api/admin/health")) return health(route);
    if (path === "/api/admin/updates/stream")
      return route.fulfill({ contentType: "text/event-stream", body: ": fixture\n\n" });
    return respond(route, {});
  });
}

for (const width of [390, 1280])
  for (const theme of ["light", "dark"] as const) {
    test(`Health uses saved media-server access without listener setup at ${width}px ${theme}`, async ({
      page,
    }, testInfo) => {
      await page.setViewportSize({ width, height: 900 });
      await page.emulateMedia({ colorScheme: theme, reducedMotion: "reduce" });
      let view = snapshot();
      const writes: Record<string, unknown>[] = [];
      await mockHealth(page, async route => {
        if (route.request().method() === "PUT") {
          const body = route.request().postDataJSON();
          writes.push(body);
          view = snapshot(true);
          view.configuration.enabled = body.enabled;
          view.configuration.intervalMinutes = body.intervalMinutes;
          view.configuration.firstByteBudgetSeconds = body.firstByteBudgetSeconds;
          view.configuration.hasWebhook = !body.clearWebhook;
          view.configuration.revision = writes.length;
        }
        return respond(route, view);
      });
      await page.goto("/#/settings/health");
      await expect(page.getByRole("heading", { name: "Health", level: 2, exact: true })).toBeVisible();
      await expect(page.locator(".settings-page-head").getByText("This server", { exact: true })).toBeVisible();
      await expect(
        page.getByText("Check provider playback and listener actions with a dedicated test account.", { exact: true }),
      ).toHaveCount(0);
      await expect(page.getByText("Media-server access ready", { exact: true })).toBeVisible();
      // With no checks yet, the page says so once and has no empty strip of 30 checks.
      await expect(page.getByLabel("Health summary", { exact: true })).toHaveText("Scheduled checks off");
      await expect(page.getByText("No checks yet", { exact: true })).toHaveCount(1);
      await expect(page.getByRole("heading", { name: "No checks yet", exact: true })).toBeVisible();
      await expect(page.getByRole("region", { name: "Recent checks", exact: true })).toHaveCount(0);
      await expect(page.getByRole("button", { name: "Run now", exact: true })).toBeDisabled();
      const form = page.getByRole("form", { name: "Health monitoring", exact: true });
      await expect(form.getByLabel("Check interval (minutes)")).toHaveValue("30");
      await form.getByText("Advanced: sample song, timing and webhook", { exact: true }).click();
      await expect(form.getByLabel("Search query", { exact: true })).toHaveValue("Get Lucky Daft Punk");
      await expect(form.getByLabel("How long playback may take to start (seconds)")).toHaveValue("15");
      for (const label of ["Health listener", "Listener username", "Listener password"])
        await expect(form.getByLabel(label, { exact: true })).toHaveCount(0);
      await expect(form).not.toContainText("permanently marks");
      await expect(form).toContainText("Read-only checks leave listening history and saved music unchanged.");
      if (width === 390) await expectContainedMobileGeometry(page);
      await form.getByLabel("Webhook URL", { exact: true }).fill("https://example.invalid/fixture-webhook");
      await form.getByLabel("Webhook URL", { exact: true }).blur();
      await expect.poll(() => writes.length).toBe(1);
      expect(writes[0]).toEqual({
        enabled: false,
        intervalMinutes: 30,
        searchQuery: "Get Lucky Daft Punk",
        firstByteBudgetSeconds: 15,
        expectedRevision: 0,
        webhookUrl: "https://example.invalid/fixture-webhook",
        clearWebhook: false,
      });
      await expect(form.getByLabel("Webhook URL", { exact: true })).toHaveValue("");
      await form.getByLabel("Enable scheduled checks", { exact: true }).check();
      await expect.poll(() => writes.length).toBe(2);
      await expect(page.getByRole("button", { name: "Run now", exact: true })).toBeEnabled();
      await form.getByLabel("Check interval (minutes)").fill("60");
      await form.getByLabel("Check interval (minutes)").blur();
      await expect.poll(() => writes.length).toBe(3);
      await expect(form.getByLabel("Check interval (minutes)")).toHaveValue("60");
      // Each save replaces the one Health toast; the form repeats none of it.
      await expect(page.locator(".toaster").getByText("Health settings saved.", { exact: true })).toHaveCount(1);
      await expect(form.getByText("Health settings saved.", { exact: true })).toHaveCount(0);
      expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true);
      if (width === 390) await expectContainedMobileGeometry(page);
      await page.screenshot({ path: testInfo.outputPath(`health-${width}-${theme}.png`), fullPage: true });
      await form.getByLabel("Enable scheduled checks", { exact: true }).uncheck();
      await expect.poll(() => writes.length).toBe(4);
      expect(writes[3]).toMatchObject({ enabled: false, intervalMinutes: 60, expectedRevision: 3 });
      await form.getByLabel("Remove saved webhook", { exact: true }).check();
      await expect.poll(() => writes.length).toBe(5);
      expect(writes[4].clearWebhook).toBe(true);
      for (const body of writes)
        for (const key of ["username", "password", "listenerUserId", "apiKey"]) expect(body).not.toHaveProperty(key);
    });
  }

test("Health runs while schedule is off, polls pending work and shows failure and recovery", async ({
  page,
}, testInfo) => {
  await page.setViewportSize({ width: 390, height: 900 });
  await page.emulateMedia({ colorScheme: "dark", reducedMotion: "reduce" });
  const view = snapshot(true);
  let runs = 0;
  let polls = 0;
  let reads = 0;
  await mockHealth(page, async route => {
    if (route.request().method() === "POST") {
      runs++;
      view.runningJobId = `pending-${runs}`;
      return respond(route, { jobId: view.runningJobId }, 202);
    }
    reads++;
    if (view.runningJobId) {
      polls++;
      view.runningJobId = null;
      view.runs.unshift({
        id: `check-${runs}`,
        protocol: "Jellyfin",
        startedAt: "2026-10-23T12:00:00Z",
        completedAt: "2026-10-23T12:00:20Z",
        passed: runs > 1,
        steps: [
          { name: "search", status: "passed", latencyMilliseconds: 240, reason: null },
          {
            name: "playback",
            status: runs > 1 ? "passed" : "failed",
            latencyMilliseconds: runs > 1 ? 800 : 16000,
            reason: runs > 1 ? null : "timeout",
          },
          { name: "cleanup", status: "passed", latencyMilliseconds: 120, reason: null },
        ],
        alertStatus: runs > 1 ? "delivered" : "failed",
      });
    }
    return respond(route, view);
  });
  await page.goto("/#/settings/health");
  await page.getByText("Advanced: sample song, timing and webhook", { exact: true }).click();
  await page.getByLabel("Search query", { exact: true }).fill("");
  await page.getByRole("button", { name: "Run now", exact: true }).click();
  await expect(page.getByRole("status").filter({ hasText: "A check is running." })).toBeVisible();
  await expect(page.getByRole("button", { name: "Run now", exact: true })).toBeDisabled();
  const latest = page.getByRole("region", { name: "Latest health check", exact: true });
  await expect(latest).toContainText("The step exceeded its time limit.");
  await expect(latest).toContainText("Playback");
  await expect(latest).toContainText("16 s");
  await expect(latest).toContainText("Alert delivery failed");
  await expect(page.getByLabel("Search query", { exact: true })).toHaveValue("");
  await expect.poll(() => polls).toBe(1);
  await expectContainedMobileGeometry(page);
  await page.evaluate(() => window.scrollTo(0, 0));
  await page.screenshot({ path: testInfo.outputPath("health-failure-390-dark.png") });
  await page.getByRole("button", { name: "Run now", exact: true }).click();
  await expect(latest).toContainText("Passed");
  await expect(latest).toContainText("Alert delivered");
  await expect(page.getByRole("region", { name: "Check history", exact: true })).toContainText("Failed");
  await expect.poll(() => polls).toBe(2);
  const completedReads = reads;
  // Completed checks stop their fast polling; visible settings still reconcile every five seconds.
  await page.waitForTimeout(5500);
  expect(reads).toBeGreaterThan(completedReads);
  expect(reads).toBeLessThanOrEqual(completedReads + 2);
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true);
  await page.evaluate(() => window.scrollTo(0, 0));
  await page.screenshot({ path: testInfo.outputPath("health-recovery-390-dark.png") });
});

test("Health explains skipped checks and source availability at 320px", async ({ page }, testInfo) => {
  await page.setViewportSize({ width: 320, height: 900 });
  const view = snapshot(true);
  view.runs.push({
    id: "unavailable",
    protocol: "Jellyfin",
    startedAt: "2026-10-23T12:00:00Z",
    completedAt: "2026-10-23T12:00:20Z",
    passed: false,
    steps: [
      { name: "search", status: "failed", latencyMilliseconds: 120, reason: "no_eligible_song" },
      { name: "playback", status: "skipped", latencyMilliseconds: 0, reason: "search_required" },
      { name: "cleanup", status: "passed", latencyMilliseconds: 20, reason: null },
    ],
    alertStatus: "not_configured",
  });
  await mockHealth(page, route => respond(route, view));
  await page.goto("/#/settings/health");
  const latest = page.getByRole("region", { name: "Latest health check", exact: true });
  await expect(latest).toContainText("No eligible provider song was found. Check the query and automatic sources.");
  await expect(latest).toContainText("Search must pass before this step can run.");
  await expect(latest).toContainText("Skipped");
  await expectContainedMobileGeometry(page);
  const strip = page.getByRole("group", { name: "Last 30 checks", exact: true });
  const bounds = (await strip.boundingBox())!;
  expect(bounds.height).toBeGreaterThanOrEqual(44);
  await strip.click({ position: { x: bounds.width - 2, y: 1 } });
  const panel = page.getByRole("dialog", { name: "Jellyfin check", exact: true });
  await expect(panel).toBeVisible();
  await expect(panel).toContainText("No eligible provider song was found.");
  await panel.getByRole("button", { name: "Close", exact: true }).click();
  await strip.focus();
  await strip.press("End");
  await strip.press("Enter");
  await expect(panel).toBeVisible();
  await panel.getByRole("button", { name: "Close", exact: true }).click();
  await page.screenshot({ path: testInfo.outputPath("health-unavailable-320.png") });
});

test("Health identifies a download seek failure independently of playback seeking", async ({ page }, testInfo) => {
  await page.setViewportSize({ width: 390, height: 900 });
  const view = snapshot(true);
  view.runs.push({
    id: "download-range",
    protocol: "Jellyfin",
    startedAt: "2026-10-23T12:00:00Z",
    completedAt: "2026-10-23T12:00:20Z",
    passed: false,
    steps: [
      { name: "seek", status: "passed", latencyMilliseconds: 50, reason: null },
      { name: "download", status: "passed", latencyMilliseconds: 800, reason: null },
      { name: "download-seek", status: "failed", latencyMilliseconds: 40, reason: "invalid_range" },
      { name: "cleanup", status: "passed", latencyMilliseconds: 20, reason: null },
    ],
    alertStatus: "none",
  });
  await mockHealth(page, route => respond(route, view));
  await page.goto("/#/settings/health");
  const latest = page.getByRole("region", { name: "Latest health check", exact: true });
  await expect(latest).toContainText("Seek in download failed.");
  await expect(latest).toContainText("The source did not return the requested byte range.");
  const steps = latest.getByRole("table", { name: "Check steps", exact: true });
  await expect(steps.getByRole("row").filter({ has: page.getByText("Seek", { exact: true }) })).toContainText("Passed");
  await expect(
    steps.getByRole("row").filter({ has: page.getByText("Seek in download", { exact: true }) }),
  ).toContainText("Failed");
  await expectContainedMobileGeometry(page);
  await page.screenshot({ path: testInfo.outputPath("health-download-seek-390.png") });
});

test("Health conflicts keep edits and offer a safe reload", async ({ page }) => {
  const view = snapshot(true);
  let conflict = true;
  const writes: unknown[] = [];
  await mockHealth(page, async route => {
    if (route.request().method() === "PUT") {
      writes.push(route.request().postDataJSON());
      if (conflict) return respond(route, { code: "revision_conflict", error: "revision_conflict" }, 409);
    }
    return respond(route, view);
  });
  await page.goto("/#/settings/health");
  await page.getByLabel("Check interval (minutes)").fill("60");
  await page.getByLabel("Check interval (minutes)").blur();
  await expect(page.getByRole("alert")).toContainText("Health settings changed. Reload settings and try again.");
  await expect(page.getByLabel("Check interval (minutes)")).toHaveValue("60");
  view.configuration.revision = 2;
  conflict = false;
  await page.getByRole("button", { name: "Try again", exact: true }).click();
  await expect(page.getByLabel("Check interval (minutes)")).toHaveValue("30");
  await page.getByLabel("Check interval (minutes)").fill("45");
  await page.getByLabel("Check interval (minutes)").blur();
  await expect.poll(() => writes.length).toBe(2);
  expect(writes[1]).toMatchObject({ expectedRevision: 2, intervalMinutes: 45 });
});

for (const [code, message] of [
  ["check_running", "A health check is already running. Refresh results to follow it."],
  ["not_configured", "Save health settings before running a check."],
]) {
  test(`Health explains ${code} without exposing a response payload`, async ({ page }) => {
    await mockHealth(page, route =>
      route.request().method() === "POST" ? respond(route, { code, error: code }, 409) : respond(route, snapshot(true)),
    );
    await page.goto("/#/settings/health");
    await page.getByRole("button", { name: "Run now", exact: true }).click();
    await expect(page.getByRole("alert")).toContainText(message);
    await expect(page.getByRole("button", { name: "Refresh results", exact: true })).toBeEnabled();
  });
}

test("Health is inaccessible to a non-administrator", async ({ page }) => {
  let healthRequests = 0;
  await mockHealth(
    page,
    async route => {
      healthRequests++;
      return respond(route, snapshot());
    },
    false,
  );
  await page.goto("/#/settings/health");
  await expect(page.getByRole("heading", { name: "This workspace is for administrators.", exact: true })).toBeVisible();
  await expect(page.getByRole("form", { name: "Health monitoring", exact: true })).toHaveCount(0);
  expect(healthRequests).toBe(0);
});

test("The media test shows what the server found, also when it failed", async ({ page }) => {
  await mockHealth(page, route => respond(route, snapshot()));
  let success = false;
  const failed = "Song details work, but Allstarr could not load artwork from Jellyfin.";
  const passed = "Song details, artwork and playback all work through Allstarr.";
  await page.route("**/api/admin/media-probe", route =>
    respond(route, { success, message: success ? passed : failed }),
  );
  await page.goto("/#/settings/health");
  const button = page.getByRole("button", { name: "Test media pipeline", exact: true });
  await button.click();
  await expect(page.getByText(failed, { exact: true })).toBeVisible();
  success = true;
  await button.click();
  await expect(page.getByText(passed, { exact: true })).toBeVisible();
});

test("Old Backups and health addresses open Health, and Backups keeps only backups", async ({ page }) => {
  await mockHealth(page, route => respond(route, snapshot()));
  await page.route("**/api/admin/storage", route =>
    respond(route, { storage: { readiness: "Ready" }, backups: [], restorePending: false }),
  );
  await page.goto("/#/settings/backups?provider=a-check&setting=DEBUG_LOG_ALL_REQUESTS");
  await expect(page).toHaveURL(/#\/settings\/health\?provider=a-check&setting=DEBUG_LOG_ALL_REQUESTS$/);
  await expect(page.getByRole("heading", { name: "Health", level: 2, exact: true })).toBeVisible();
  await page.goto("/#/settings/diagnostics");
  await expect(page.getByRole("heading", { name: "Health", level: 2, exact: true })).toBeVisible();
  await expect(page.getByRole("button", { name: "Test media pipeline", exact: true })).toBeVisible();
  await page.goto("/#/settings/backups");
  await expect(page.getByRole("heading", { name: "Backups", level: 2, exact: true })).toBeVisible();
  await expect(page.getByRole("form", { name: "Health monitoring", exact: true })).toHaveCount(0);
  await expect(page.getByRole("button", { name: "Test media pipeline", exact: true })).toHaveCount(0);
  await expect(page.getByText("Walk through setup again", { exact: true })).toHaveCount(0);
  await expect(page.getByText("Bring settings over from Allstarr 2", { exact: true })).toHaveCount(0);
  const categories = page.getByRole("navigation", { name: "Settings categories", exact: true });
  await expect(categories.getByRole("link", { name: /^Health/ })).toBeVisible();
  await expect(categories.getByRole("link", { name: /^Setup guide/ })).toBeVisible();
});

test("Health requires saved media-server access and never offers a Jellyfin listener login", async ({ page }) => {
  const view = snapshot();
  view.configuration.serviceCredentialReady = false;
  await mockHealth(page, route => respond(route, view));
  await page.goto("/#/settings/health");
  await expect(page.getByText("Media-server access needed", { exact: true })).toBeVisible();
  await expect(page.getByRole("button", { name: "Run now", exact: true })).toBeDisabled();
  await expect(page.getByLabel("Listener username", { exact: true })).toHaveCount(0);
  await expect(page.getByLabel("Listener password", { exact: true })).toHaveCount(0);
  await expect(page.getByRole("link", { name: "Open People and sign-in", exact: true })).toHaveAttribute(
    "href",
    "#/settings/people",
  );
});

test("Health keeps unavailable optional media neutral and identifies legacy listener results", async ({ page }) => {
  const view = snapshot(true);
  view.runs.push({
    id: "partial",
    mode: "server-api-key",
    protocol: "Jellyfin",
    startedAt: "2026-10-26T12:00:00Z",
    completedAt: "2026-10-26T12:00:01Z",
    passed: true,
    steps: [
      { name: "backend", status: "passed", latencyMilliseconds: 40, reason: null },
      { name: "artwork", status: "skipped", latencyMilliseconds: 0, reason: "artwork_unavailable" },
    ],
    alertStatus: "none",
  });
  view.runs.push({
    id: "legacy",
    mode: "listener",
    protocol: "Jellyfin",
    startedAt: "2026-10-25T12:00:00Z",
    completedAt: "2026-10-25T12:00:01Z",
    passed: true,
    steps: [{ name: "heart", status: "passed", latencyMilliseconds: 40, reason: null }],
    alertStatus: "none",
  });
  await mockHealth(page, route => respond(route, view));
  await page.goto("/#/settings/health");
  const latest = page.getByRole("region", { name: "Latest health check", exact: true });
  await expect(latest).toContainText("Passing");
  await expect(latest).toContainText("Skipped");
  await expect(latest).toContainText("Server connection");
  await expect(page.getByRole("region", { name: "Check history", exact: true })).toContainText("Listener check");
});

test("Subsonic Health keeps its existing optional listener setup", async ({ page }) => {
  const view = snapshot(false, "Subsonic");
  await mockHealth(page, route => respond(route, view));
  await page.goto("/#/settings/health");
  await expect(page.getByLabel("Listener username", { exact: true })).toBeVisible();
  await expect(page.getByLabel("Listener password", { exact: true })).toBeVisible();
  await expect(page.getByText("Media-server access ready", { exact: true })).toHaveCount(0);
});
