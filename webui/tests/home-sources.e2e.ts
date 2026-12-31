import { expect, test } from "@playwright/test";
import { expectContainedMobileGeometry } from "./mobile-geometry";
import { schema, responses, routeRelease, mockApi } from "./app-api-mocks";

test.afterEach(async ({ page }) => {
  expect(await page.pageErrors()).toEqual([]);
});

for (const theme of ["light", "dark"] as const) {
  for (const state of ["streaming", "cached", "unknown", "library", "unavailable"] as const) {
    test(`Home playback source labels remain honest and contained — ${theme} ${state}`, async ({ page }) => {
      await page.emulateMedia({ colorScheme: theme, reducedMotion: "reduce" });
      await page.setViewportSize({ width: 390, height: 844 });
      await mockApi(page);
      const fixture = structuredClone(responses["/api/admin/ui/now-playing"]) as { items: Record<string, unknown>[] };
      fixture.items[0].sourceConfirmed = state !== "unknown";
      if (state === "library") fixture.items[0].providerId = "jellyfin";
      if (state === "unavailable") fixture.items[0].providerId = "unknown";
      fixture.items[0].cached = state === "cached";
      fixture.items[0].seekRung = state === "cached" ? "progressive-cache" : "sequential";
      await page.route("**/api/admin/ui/now-playing", route => route.fulfill({ json: fixture }));
      await page.goto("#/");
      const playing = page.getByRole("region", { name: "Now playing" });
      if (state === "unavailable")
        await expect(playing.locator(".playback-meta")).toHaveText("Tester on Feishin, Desktop");
      else
        await expect(playing.locator(".playback-meta")).toContainText(
          state === "unknown"
            ? "catalog: Lumen Audio (playback unconfirmed)"
            : state === "library"
              ? "from your library"
              : "from Lumen Audio",
        );
      await expect(playing.locator(".playback-meta")).not.toContainText("Unknown source");
      await expect(playing.locator(".listener-profile, .playback-route")).toHaveCount(0);
      await expectContainedMobileGeometry(page);
      await page.screenshot({ path: `test-results/playback-source-${theme}-${state}.png`, fullPage: true });
      await page.setViewportSize({ width: 1280, height: 900 });
      expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(1280);
      expect(await playing.evaluate(panel => panel.scrollWidth <= panel.clientWidth)).toBe(true);
    });
  }
}

test("Home shows no account count for sources that need no account", async ({ page }) => {
  await mockApi(page);
  const definitions = [
    { id: "artistgrid", name: "ArtistGrid" },
    { id: "genius", name: "Genius" },
    { id: "deezer", name: "Deezer" },
    { id: "spotify", name: "Spotify" },
  ];
  const needsAccount: Record<string, boolean | undefined> = { artistgrid: false, genius: false, deezer: true };
  await page.route("**/api/admin/ui/home*", route =>
    route.fulfill({
      json: {
        ...(responses["/api/admin/ui/home"] as Record<string, unknown>),
        schema: { ...schema, providers: definitions },
        providerHealth: {
          providers: definitions.map(provider => ({
            providerId: provider.id,
            needsAccount: needsAccount[provider.id],
            connectedAccounts: [],
            enabledAccountCount: 0,
            capabilityTotal: 0,
            healthyCapabilityCount: 0,
            failedCapabilityCount: 0,
          })),
        },
      },
    }),
  );
  // The two that need no account passed their checks; "working" means checked and passing.
  await page.route("**/api/admin/providers/status", route =>
    route.fulfill({
      json: ["artistgrid", "genius"].map(provider => ({
        provider,
        capability: "metadata",
        supported: true,
        enabled: true,
        configuration: "configured",
        health: "healthy",
        ready: true,
        canAttempt: true,
        canTest: true,
      })),
    }),
  );
  await page.goto("#/");
  const setup = page.getByRole("region", { name: "Your setup", exact: true });
  const sources = setup
    .locator(".setup-tile")
    .filter({ has: page.getByRole("heading", { name: "Sources", exact: true }) });
  // As the Services page counts them: the two that need no account are in use and working; Deezer and Spotify,
  // with no account connected, are not in use. Neither of the two plays music, so the household plays its library only.
  await expect(sources).toContainText("Library only");
  await expect(sources.locator(".tile-number")).toHaveText("2");
  await expect(sources.locator(".tile-label")).toHaveText("working");
  await expect(sources).toContainText(
    "Song details and lyrics work. Add an account or extension to play music you don't own.",
  );
  await expect(setup).not.toContainText(/connected accounts/);
});

test("Home counts sources the way the Services page does", async ({ page }) => {
  await mockApi(page);
  await page.goto("#/");
  const sources = page
    .getByRole("region", { name: "Your setup", exact: true })
    .locator(".setup-tile")
    .filter({ has: page.getByRole("heading", { name: "Sources", exact: true }) });
  await expect(sources.locator(".tile-number")).toBeVisible();
  const working = (await sources.locator(".tile-number").textContent())?.trim();
  const rest = (await sources.locator(".tile-label").textContent())?.trim().replace(/^working( · )?/, "") ?? "";
  // The card gives one count, "N working", and what the other sources in use are; no "of M" that reads as M - N broken.
  await expect(sources).not.toContainText(/in use of|Checked| of \d+ working/);
  await page.goto("#/sources/services");
  const status = page.getByRole("region", { name: "Services status" });
  await expect(status).toContainText(`${working} working`);
  for (const part of rest.split(" · ").filter(Boolean)) await expect(status).toContainText(part);
  await expect(status).not.toContainText(/ of \d+ working/);
});

test("Services tells same-named sources apart and doesn't count a healthy new install as broken", async ({ page }) => {
  await mockApi(page);
  await page.addInitScript(() => localStorage.setItem("allstarr.sources.filter", "in-use"));
  const definitions = [
    { id: "deezer-fixture", name: "Deezer", implementationOrigin: "built-in", categories: ["streaming"] },
    { id: "mornye-deezer", name: "Deezer", implementationOrigin: "extension", categories: ["streaming"] },
    { id: "genius", name: "Genius", categories: ["lyrics"] },
    { id: "playlist-file", name: "Playlist file", status: "unknown", categories: ["playlist"] },
    { id: "artistgrid", name: "ArtistGrid", useMode: "manualOnly", categories: ["metadata"] },
  ];
  await page.route("**/api/admin/ui/schema", route => route.fulfill({ json: { ...schema, providers: definitions } }));
  await page.route("**/api/admin/provider-accounts", route =>
    route.fulfill({ json: { accounts: [], audienceUsers: [] } }),
  );
  await page.route("**/api/admin/providers/status", route =>
    route.fulfill({
      json: [
        ["deezer-fixture", "streaming"],
        ["genius", "lyrics"],
      ].map(([provider, capability]) => ({
        provider,
        capability,
        supported: true,
        enabled: true,
        configuration: "configured",
        health: "healthy",
        ready: true,
        canAttempt: true,
        canTest: true,
      })),
    }),
  );
  await page.goto("#/sources/services");
  const services = page.getByRole("list", { name: "Services", exact: true });
  // The two Deezers say which is which; a name nothing else shares stays as it is.
  await expect(services.getByRole("link", { name: "Open Deezer · built-in", exact: true })).toBeVisible();
  await expect(services.getByRole("link", { name: "Open Deezer · extension", exact: true })).toBeVisible();
  await expect(services.getByRole("link", { name: "Open Genius", exact: true })).toBeVisible();
  // Two pass their checks; the other three are in use with nothing wrong, and the page says so instead of "2 of 5".
  const status = page.getByRole("region", { name: "Services status" });
  await expect(status).toContainText("2 working");
  await expect(status).toContainText("3 ready to use");
  await expect(status).not.toContainText(/of \d+ working|need/);
  // Something with nothing to check is available, not "Unknown".
  const playlistFile = services.getByRole("listitem").filter({ hasText: "Playlist file" });
  await expect(playlistFile).toContainText("Available");
  await expect(services).not.toContainText("Unknown");
  await services.getByRole("link", { name: "Open Deezer · extension", exact: true }).click();
  await expect(page.getByRole("dialog", { name: "Deezer · extension", exact: true })).toBeVisible();
});

test("Home stays inside runtime and request budgets", async ({ page }) => {
  const requests: string[] = [];
  page.on("request", request => requests.push(new URL(request.url()).pathname));
  await page.addInitScript(() => {
    const metrics = { cls: 0, lcp: 0, navigation: 0 };
    Object.assign(window, { __allstarrMetrics: metrics });
    new PerformanceObserver(list => {
      metrics.lcp = Math.max(metrics.lcp, ...list.getEntries().map(entry => entry.startTime));
    }).observe({ type: "largest-contentful-paint", buffered: true });
    new PerformanceObserver(list => {
      for (const entry of list.getEntries()) {
        if (!(entry as PerformanceEntry & { hadRecentInput?: boolean }).hadRecentInput) {
          metrics.cls += (entry as PerformanceEntry & { value: number }).value;
        }
      }
    }).observe({ type: "layout-shift", buffered: true });
  });
  await mockApi(page);
  await page.goto("#/");
  await expect(page.getByLabel("Loading Home")).toBeHidden();
  await expect(
    page
      .getByRole("region", { name: "Your setup", exact: true })
      .getByRole("heading", { name: "Library", exact: true }),
  ).toBeVisible();
  await expect(page.getByText("Legacy .env import")).toHaveCount(0);
  await expect(page.locator(".setup-tile").filter({ hasText: "Sources" })).toBeVisible();
  await expect(page.getByRole("heading", { name: "playlist check", exact: true })).toBeVisible();
  await expect(page.locator(".setup-tile")).toHaveCount(6);
  await expect(page.getByRole("region", { name: "Recent activity", exact: true }).locator("svg").first()).toBeVisible();
  const nowPlaying = page.getByRole("region", { name: "Now playing" });
  await expect(nowPlaying).toContainText("Rocket");
  await expect(nowPlaying.locator(".playback-meta")).toContainText("Tester on Feishin, Desktop");
  await expect(nowPlaying.locator(".scrobble-state")).toContainText("Listening");

  const apiRequests = requests.filter(path => path.startsWith("/api/admin/"));
  // 20 since the Sources tile reads the same source checks as the Services page.
  expect(apiRequests.length).toBeLessThanOrEqual(20);

  await page.evaluate(() => {
    const metrics = window.__allstarrMetrics;
    const start = { value: 0 };
    document.querySelector('a[href="#/library/playlists"]')?.addEventListener(
      "click",
      () => {
        start.value = performance.now();
      },
      { once: true },
    );
    new MutationObserver((_, observer) => {
      if (document.querySelector("h1")?.textContent === "Library") {
        metrics.navigation = performance.now() - start.value;
        observer.disconnect();
      }
    }).observe(document.body, { childList: true, subtree: true, characterData: true });
  });
  await page.getByRole("link", { name: "Library" }).first().click();
  await expect.poll(() => page.evaluate(() => window.__allstarrMetrics.navigation)).toBeGreaterThan(0);

  const metrics = await page.evaluate(() => window.__allstarrMetrics);
  expect(metrics.lcp).toBeGreaterThan(0);
  expect(metrics.lcp).toBeLessThanOrEqual(2_500);
  expect(metrics.cls).toBeLessThanOrEqual(0.1);
  expect(metrics.navigation).toBeLessThanOrEqual(100);
});

test("Home follows fresh progress, pauses and backward seeks", async ({ page }) => {
  await page.clock.install({ time: new Date("2026-01-01T00:00:00Z") });
  await page.clock.pauseAt(new Date("2026-01-01T00:00:01Z"));
  await page.emulateMedia({ reducedMotion: "no-preference" });
  await mockApi(page);
  let state = { position: 30.25, paused: false, anchor: "2026-01-01T00:00:00Z", captured: "2026-01-01T00:00:00Z" };
  await page.route("**/api/admin/ui/now-playing", route => {
    const fixture = structuredClone(responses["/api/admin/ui/now-playing"]) as { items: Record<string, unknown>[] };
    Object.assign(fixture.items[0], {
      positionSeconds: state.position,
      isPaused: state.paused,
      positionUpdatedAt: state.anchor,
    });
    return route.fulfill({ json: { ...fixture, capturedAt: state.captured } });
  });
  await page.goto("#/");
  const playing = page.getByRole("region", { name: "Now playing" });
  await expect(playing.locator(".playback-time")).toHaveText("0:30 / 2:00");
  await page.clock.runFor(2_000);
  await expect(playing.locator(".playback-time")).toHaveText("0:32 / 2:00");
  state = { position: 32.25, paused: true, anchor: "2026-01-01T00:00:02Z", captured: "2026-01-01T00:00:05Z" };
  await page.clock.runFor(3_000);
  await expect(playing.locator(".scrobble-state")).toHaveText("Paused");
  await page.clock.runFor(4_000);
  await expect(playing.locator(".playback-time")).toHaveText("0:32 / 2:00");
  state = { position: 10.25, paused: false, anchor: "2026-01-01T00:00:10Z", captured: "2026-01-01T00:00:10Z" };
  await page.clock.runFor(1_000);
  await expect(playing.locator(".playback-time")).toHaveText("0:10 / 2:00");
  await page.clock.runFor(2_000);
  await expect(playing.locator(".playback-time")).toHaveText("0:12 / 2:00");
});

test("Home keeps unknown and stale progress honest across clock skew", async ({ page }) => {
  await page.clock.install({ time: new Date("2026-01-01T00:00:00Z") });
  await page.clock.pauseAt(new Date("2026-01-01T00:00:01Z"));
  await mockApi(page);
  const fixture = structuredClone(responses["/api/admin/ui/now-playing"]) as { items: Record<string, unknown>[] };
  const base = fixture.items[0];
  fixture.items = [
    {
      ...base,
      deviceId: "unknown",
      positionSeconds: null,
      durationSeconds: null,
      progress: null,
      isPaused: null,
      positionUpdatedAt: null,
    },
    {
      ...base,
      deviceId: "stale",
      title: "Stale report",
      positionSeconds: 30.25,
      isPaused: false,
      positionUpdatedAt: "2026-01-01T00:00:00Z",
    },
  ];
  await page.route("**/api/admin/ui/now-playing", route =>
    route.fulfill({
      json: {
        ...fixture,
        capturedAt: "2026-01-01T00:00:20Z",
      },
    }),
  );
  await page.goto("#/");
  const cards = page.getByRole("region", { name: "Now playing" }).locator(".now-playing-card");
  await expect(cards.first().locator(".playback-time")).toHaveCount(0);
  await expect(cards.first().getByRole("progressbar")).not.toHaveAttribute("aria-valuenow");
  await expect(cards.last().locator(".playback-time")).toHaveText("~0:45 / 2:00");
  await expect(cards.last().locator(".scrobble-state")).toHaveText("Awaiting update");
  await page.clock.runFor(4_000);
  await expect(cards.last().locator(".playback-time")).toHaveText("~0:45 / 2:00");
});

test("Home does not report silence when playback status is unavailable", async ({ page }) => {
  await mockApi(page, { fail: ["/api/admin/ui/now-playing"] });
  await page.goto("#/");
  const playing = page.getByRole("region", { name: "Now playing" });
  await expect(playing.getByRole("heading", { name: "Playback status unavailable" })).toBeVisible();
  await expect(playing.getByRole("heading", { name: "Nothing is playing" })).toHaveCount(0);
  await expect(playing.getByRole("button", { name: "Try again", exact: true })).toBeEnabled();
});

test("Home keeps newer playback progress when an older poll finishes late", async ({ page }) => {
  await page.clock.install({ time: new Date("2026-01-01T00:00:00Z") });
  await page.clock.pauseAt(new Date("2026-01-01T00:00:01Z"));
  await page.addInitScript(() => {
    const consumed: number[] = [];
    Object.assign(window, { __consumedPlaybackPositions: consumed });
    const fetchResponse = window.fetch.bind(window);
    window.fetch = async (...args) => {
      const response = await fetchResponse(...args);
      if (new URL(response.url).pathname === "/api/admin/ui/now-playing") {
        const read = response.json.bind(response);
        response.json = async () => {
          const body = await read();
          consumed.push(body.items[0].positionSeconds);
          return body;
        };
      }
      return response;
    };
  });
  await mockApi(page);
  const older = routeRelease();
  let reads = 0;
  await page.route("**/api/admin/ui/now-playing", async route => {
    const request = ++reads;
    const fixture = structuredClone(responses["/api/admin/ui/now-playing"]) as { items: Record<string, unknown>[] };
    const position = request === 1 ? 30 : request === 2 ? 40 : 50;
    fixture.items[0].positionSeconds = position;
    fixture.items[0].progress = position / 120;
    if (request === 2) await older.promise;
    return route.fulfill({ json: fixture });
  });
  await page.goto("#/");
  const playing = page.getByRole("region", { name: "Now playing" });
  await expect(playing).toContainText("0:30 / 2:00");
  await page.clock.runFor(10_010);
  await expect(playing).toContainText("0:50 / 2:00");
  const stale = page.waitForResponse(
    async response =>
      new URL(response.url()).pathname === "/api/admin/ui/now-playing" &&
      (await response.json()).items[0].positionSeconds === 40,
  );
  older.release();
  await (await stale).finished();
  await expect
    .poll(() =>
      page.evaluate(() =>
        (window as unknown as { __consumedPlaybackPositions: number[] }).__consumedPlaybackPositions.includes(40),
      ),
    )
    .toBe(true);
  await expect(playing).toContainText("0:50 / 2:00");
  await expect(playing.getByRole("progressbar")).toHaveAttribute("aria-valuenow", "42");
});

test("Home accepts useful progress while a newer poll is still pending", async ({ page }) => {
  await page.clock.install({ time: new Date("2026-01-01T00:00:00Z") });
  await page.clock.pauseAt(new Date("2026-01-01T00:00:01Z"));
  await mockApi(page);
  const first = routeRelease();
  const second = routeRelease();
  let reads = 0;
  await page.route("**/api/admin/ui/now-playing", async route => {
    const request = ++reads;
    const fixture = structuredClone(responses["/api/admin/ui/now-playing"]) as { items: Record<string, unknown>[] };
    fixture.items[0].positionSeconds = request === 1 ? 30 : request === 2 ? 40 : 50;
    if (request === 2) await first.promise;
    if (request === 3) await second.promise;
    return route.fulfill({ json: fixture });
  });
  await page.goto("#/");
  const time = page.getByRole("region", { name: "Now playing" }).locator(".playback-time");
  await expect(time).toHaveText("0:30 / 2:00");
  await page.clock.runFor(11_000);
  await expect.poll(() => reads).toBe(3);
  first.release();
  await expect(time).toHaveText("0:40 / 2:00");
  second.release();
  await expect(time).toHaveText("0:50 / 2:00");
});

for (const width of [390, 1280]) {
  for (const theme of ["light", "dark"] as const) {
    test(`Home pause and stale progress remain contained at ${width}px in ${theme}`, async ({ page }) => {
      await page.setViewportSize({ width, height: 900 });
      await page.emulateMedia({ colorScheme: theme, reducedMotion: "reduce" });
      await page.addInitScript(value => localStorage.setItem("allstarr.theme", value), theme);
      await mockApi(page);
      let paused = true;
      await page.route("**/api/admin/ui/now-playing", route => {
        const fixture = structuredClone(responses["/api/admin/ui/now-playing"]) as { items: Record<string, unknown>[] };
        Object.assign(fixture.items[0], {
          positionSeconds: 30.25,
          isPaused: paused,
          positionUpdatedAt: "2026-01-01T00:00:00Z",
        });
        return route.fulfill({ json: { ...fixture, capturedAt: "2026-01-01T00:00:20Z" } });
      });
      await page.goto("#/");
      const playing = page.getByRole("region", { name: "Now playing" });
      await expect(playing.locator(".scrobble-state")).toHaveText("Paused");
      await expect(playing.locator(".playback-bar > span")).toHaveCSS("transition-property", "none");
      if (width === 390) await expectContainedMobileGeometry(page);
      expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(width);
      await page.screenshot({
        path: `${process.env.ALLSTARR_SCREENSHOT_DIR ?? "test-results"}/home-paused-${width}-${theme}.png`,
        fullPage: true,
      });
      paused = false;
      await page.reload();
      await expect(playing.locator(".scrobble-state")).toHaveText("Awaiting update");
      await expect(playing.locator(".playback-time")).toHaveText("~0:45 / 2:00");
      if (width === 390) await expectContainedMobileGeometry(page);
      expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(width);
      await page.screenshot({
        path: `${process.env.ALLSTARR_SCREENSHOT_DIR ?? "test-results"}/home-stale-${width}-${theme}.png`,
        fullPage: true,
      });
      if (width === 390) {
        await page.setViewportSize({ width: 320, height: 844 });
        await expectContainedMobileGeometry(page);
      }
    });
  }
}

for (const run of [1, 3]) {
  test(`Home says a source's single hiccup quietly and an outage loudly — ${run} failure${run === 1 ? "" : "s"} in a row`, async ({
    page,
  }) => {
    await mockApi(page);
    const definitions = [{ id: "lumen", name: "Lumen Audio" }];
    await page.route("**/api/admin/ui/home*", route =>
      route.fulfill({
        json: {
          ...(responses["/api/admin/ui/home"] as Record<string, unknown>),
          schema: { ...schema, providers: definitions },
          providerHealth: {
            providers: [
              {
                providerId: "lumen",
                enabledAccountCount: 0,
                capabilityTotal: 1,
                healthyCapabilityCount: 0,
                failedCapabilityCount: 1,
                lastFailureCode: "transient-failure",
                consecutiveFailures: run,
              },
            ],
          },
        },
      }),
    );
    await page.goto("#/");
    const banner = page.getByRole("region", { name: "Needs your attention" });
    if (run === 1) {
      await expect(banner.locator("strong")).toHaveText("Lumen Audio didn't pass its last check");
      await expect(banner).toHaveClass(/quiet/);
    } else {
      await expect(banner.locator("strong")).toHaveText("1 source is failing checks");
      await expect(banner).not.toHaveClass(/quiet/);
    }
  });
}

for (const width of [1024, 1280, 1700])
  test(`Home's source warning keeps its text clear of its button at ${width}px`, async ({ page }, testInfo) => {
    await page.setViewportSize({ width, height: 900 });
    await page.emulateMedia({ colorScheme: "dark", reducedMotion: "reduce" });
    await mockApi(page);
    const definitions = [
      { id: "lyrics-genie", name: "Genie Lyrics", categories: ["lyrics"] },
      { id: "orchard", name: "Orchard Music", categories: ["streaming"] },
      { id: "tidewater", name: "Tidewater", categories: ["streaming"] },
    ];
    const failed = (providerId: string) => ({
      providerId,
      enabledAccountCount: 0,
      capabilityTotal: 1,
      healthyCapabilityCount: 0,
      failedCapabilityCount: 1,
      lastFailureCode: "service_unavailable",
      consecutiveFailures: 3,
    });
    await page.route("**/api/admin/ui/home*", route =>
      route.fulfill({
        json: {
          ...(responses["/api/admin/ui/home"] as Record<string, unknown>),
          schema: { ...schema, providers: definitions },
          providerHealth: { providers: definitions.map(item => failed(item.id)) },
        },
      }),
    );
    await page.goto("#/");
    const banner = page.getByRole("region", { name: "Needs your attention" });
    await expect(banner.locator("strong")).toHaveText("3 sources are failing checks");
    const line = await banner.locator(".attention-line").boundingBox();
    const button = await banner.getByRole("link", { name: "Review sources" }).boundingBox();
    expect(line && button).toBeTruthy();
    // The text ends before the button starts, and the button sits inside the warning.
    expect(line!.x + line!.width).toBeLessThanOrEqual(button!.x);
    const box = await banner.boundingBox();
    expect(button!.x + button!.width).toBeLessThanOrEqual(box!.x + box!.width);
    await banner.screenshot({ path: testInfo.outputPath(`home-warning-${width}.png`) });
  });

test("Home's source warning leaves out a source the service only paused, as the Sources card does", async ({
  page,
}) => {
  await mockApi(page);
  const definitions = [
    { id: "orchard", name: "Orchard Music", categories: ["streaming"] },
    { id: "tidewater", name: "Tidewater", categories: ["streaming"] },
    { id: "brightline", name: "Brightline", categories: ["streaming"] },
  ];
  await page.route("**/api/admin/ui/home*", route =>
    route.fulfill({
      json: {
        ...(responses["/api/admin/ui/home"] as Record<string, unknown>),
        schema: { ...schema, providers: definitions },
        providerHealth: {
          providers: definitions.map(item => ({
            providerId: item.id,
            enabledAccountCount: 0,
            capabilityTotal: 1,
            healthyCapabilityCount: 0,
            failedCapabilityCount: 1,
            lastFailureCode: "service_unavailable",
            consecutiveFailures: 3,
          })),
        },
      },
    }),
  );
  // Brightline's only failing check is the service asking Allstarr to wait.
  const check = (provider: string, reasonCode: string) => ({
    provider,
    providerAccountId: null,
    providerAccountName: null,
    capability: "streaming",
    accountScope: "shared",
    supported: true,
    enabled: true,
    configuration: "configured",
    health: "degraded",
    ready: false,
    canAttempt: true,
    testedAt: "2026-12-21T12:00:00Z",
    reasonCode,
  });
  await page.route("**/api/admin/providers/status", route =>
    route.fulfill({
      json: [
        check("orchard", "service_unavailable"),
        check("tidewater", "service_unavailable"),
        check("brightline", "rate_limited"),
      ],
    }),
  );
  await page.goto("#/");
  const banner = page.getByRole("region", { name: "Needs your attention" });
  await expect(banner.locator("strong")).toHaveText("2 sources are failing checks");
  await expect(banner).not.toContainText("Brightline");
});

test("Home and Kept say a paused playlist and version 2's waiting songs as they are", async ({ page }) => {
  await mockApi(page);
  const home = structuredClone(responses["/api/admin/ui/home"]) as { stats: Record<string, unknown> };
  home.stats = { ...home.stats, linkedPlaylists: 1, pausedPlaylists: 1, playableTracks: 0, unresolvedTracks: 0 };
  await page.route("**/api/admin/ui/home*", route => route.fulfill({ json: home }));
  await page.goto("#/");
  const library = page.locator(".setup-tile").filter({ has: page.getByRole("heading", { name: "Library" }) });
  await expect(library).toContainText("Paused");
  await expect(library).toContainText("1 playlist paused");
  await expect(library).not.toContainText("Waiting for first sync");

  const onboarding = structuredClone(responses["/api/admin/onboarding/status"]) as {
    migration?: Record<string, unknown>;
  };
  onboarding.migration = {
    ...onboarding.migration,
    waitingForAdministrator: [{ part: "kept_files", reason: "administrator_unknown", count: 1 }],
  };
  await page.route("**/api/admin/onboarding/status", route => route.fulfill({ json: onboarding }));
  await page.route("**/api/admin/downloads?*", route =>
    route.fulfill({
      json: {
        storage: "kept",
        files: [],
        totalSize: 0,
        totalSizeFormatted: "0 B",
        count: 0,
        managedCount: 0,
        diagnosticCount: 0,
      },
    }),
  );
  await page.goto("#/library/kept");
  await expect(page.getByText("1 song from Allstarr 2 waits for the import.")).toBeVisible();
  await expect(page.getByRole("link", { name: "Open the import" })).toHaveAttribute(
    "href",
    "#/settings/setup?step=legacy-environment",
  );
});
