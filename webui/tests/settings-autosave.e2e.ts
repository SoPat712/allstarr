import { expect, test, type Page } from "@playwright/test";
import { chooseMenuItem } from "./app-api-mocks";

async function fixture(page: Page, libraryFailure = false) {
  const writes: Record<string, unknown>[] = [];
  let config = {
    clientApi: { enabled: false },
    backendType: "Jellyfin",
    operatorSettings: { "Backend:MusicLibraryIds": "music", "Cors:AllowedOrigins": "https://app.invalid" },
    audio: { quality: "CdLossless" },
    jellyfin: { url: "http://media.invalid:8096" },
    matching: { localPreferencePercent: 7 },
  };
  await page.route("**/api/admin/**", async route => {
    const path = new URL(route.request().url()).pathname;
    const reply = (json: unknown) => route.fulfill({ json });
    if (path.endsWith("/auth/me"))
      return reply({
        authenticated: true,
        backend: "Jellyfin",
        user: { id: "admin", name: "Alex", isAdministrator: true },
      });
    if (path.endsWith("/auth/oidc/status")) return reply({ enabled: false });
    if (path.endsWith("/updates/stream"))
      return route.fulfill({ contentType: "text/event-stream", body: ": ready\n\n" });
    if (path.endsWith("/onboarding/status"))
      return reply({
        completed: true,
        setupOpen: false,
        shouldRedirectToSetup: false,
        revision: 1,
        recoveryNotices: [],
        migration: {},
        steps: [
          {
            id: "backend-identity",
            title: "Your media server",
            explanation: "Connect your media server.",
            required: true,
            state: "pending",
          },
        ],
      });
    if (path.endsWith("/ui/schema"))
      return reply({
        providers: [
          { id: "first", name: "First source" },
          { id: "second", name: "Second source" },
        ],
        priorityGroups: [
          { id: "metadata", label: "Search", envKey: "METADATA_ORDER", providers: ["first", "second"] },
          { id: "streaming", label: "Streaming", envKey: "STREAMING_ORDER", providers: ["second", "first"] },
        ],
        configSections: [
          {
            id: "general",
            label: "Defaults for everyone",
            fields: [
              {
                key: "CLIENT_API_ENABLED",
                label: "Apps built for Allstarr",
                type: "toggle",
                valuePath: "clientApi.enabled",
              },
              {
                key: "BACKEND_TYPE",
                label: "Music server",
                type: "text",
                valuePath: "backendType",
                ownership: "deployment",
              },
              { key: "AUDIO_QUALITY", label: "Audio quality", type: "audio-quality", valuePath: "audio.quality" },
              {
                key: "MATCHING_LOCAL_PREFERENCE_PERCENT",
                label: "Prefer your own music when unsure",
                type: "number",
                valuePath: "matching.localPreferencePercent",
                min: 0,
                max: 20,
              },
            ],
          },
          {
            id: "operator",
            label: "Library",
            fields: [
              {
                key: "BACKEND_MUSIC_LIBRARY_IDS",
                label: "Libraries to use",
                type: "text",
                valuePath: "operatorSettings.Backend:MusicLibraryIds",
                requiresRestart: true,
              },
              {
                key: "CORS_ALLOWED_ORIGINS",
                label: "Websites that may use the API",
                type: "text",
                valuePath: "operatorSettings.Cors:AllowedOrigins",
                requiresRestart: true,
              },
            ],
          },
        ],
      });
    if (path.endsWith("/ui/music-libraries"))
      return libraryFailure
        ? route.fulfill({
            status: 502,
            json: { error: "Music libraries could not be loaded. Check the media server connection." },
          })
        : reply([
            { id: "music", name: "Music" },
            { id: "books", name: "Concert recordings" },
          ]);
    if (path.endsWith("/config")) {
      if (route.request().method() === "POST") {
        const body = route.request().postDataJSON();
        writes.push(body);
        if (body.updates.CLIENT_API_ENABLED !== undefined)
          config = { ...config, clientApi: { enabled: body.updates.CLIENT_API_ENABLED === "true" } };
        if (body.updates.BACKEND_MUSIC_LIBRARY_IDS !== undefined)
          config.operatorSettings["Backend:MusicLibraryIds"] = body.updates.BACKEND_MUSIC_LIBRARY_IDS;
        if (body.updates.AUDIO_QUALITY) config.audio.quality = body.updates.AUDIO_QUALITY;
        if (body.updates.MATCHING_LOCAL_PREFERENCE_PERCENT !== undefined)
          config.matching.localPreferencePercent = Number(body.updates.MATCHING_LOCAL_PREFERENCE_PERCENT);
        return reply({ updatedKeys: Object.keys(body.updates), requiresRestart: false });
      }
      return reply(config);
    }
    if (path.endsWith("/access/oidc"))
      return reply({
        settings: {
          enabled: false,
          authority: "",
          clientId: "",
          publicUrl: "",
          displayName: "Single sign-on",
          hasClientSecret: false,
          revision: "1",
        },
        csrfToken: "test",
      });
    if (path.endsWith("/access/backend"))
      return reply({
        settings: { supported: true, connectionSaved: true, configured: true, needsReview: false, revision: "1" },
        csrfToken: "test",
      });
    if (path.endsWith("/storage/files"))
      return reply({ settings: { available: true, files: 0, pending: false }, csrfToken: "test" });
    if (path.endsWith("/providers/scores"))
      return reply({
        providers: [
          {
            providerId: "first",
            score: 100,
            uptimePercent: 100,
            checks: 1,
            days: [],
            capabilities: [{ capability: "metadata", score: 100, uptimePercent: 100, checks: 1, failures: 0 }],
          },
        ],
      });
    if (path.endsWith("/provider-accounts"))
      return reply({
        accounts: [],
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
        ],
      });
    if (path.endsWith("/playlist-links")) return reply({ playlistLinks: [] });
    if (path.endsWith("/playlist-forks")) return reply([]);
    if (path.endsWith("/clean-only-lock"))
      return reply({ revision: "1", cleanOnlyLocked: false, values: {}, householdDefaults: {} });
    if (path.endsWith("/alerts/incidents"))
      return reply(
        [1, 2].map(id => ({
          id: String(id),
          kind: "source-failure",
          state: "open",
          message: "A source is repeatedly failing",
          action: "Review source health",
          resource: `Source ${id}`,
        })),
      );
    if (path.endsWith("/alerts"))
      return reply({ channels: [], deliveries: [], revision: 1, permittedDestinations: [], thresholds: null });
    if (path.endsWith("/health"))
      return reply({
        protocol: "Jellyfin",
        configuration: {
          mode: "server-api-key",
          hasConfiguration: true,
          serviceCredentialReady: true,
          enabled: true,
          intervalMinutes: 60,
          searchQuery: "Sample",
          firstByteBudgetSeconds: 15,
          revision: 1,
        },
        listeners: [],
        runs: [
          {
            id: "run",
            protocol: "Jellyfin",
            mode: "server-api-key",
            startedAt: "2026-11-03T12:00:00Z",
            completedAt: "2026-11-03T12:00:01Z",
            passed: false,
            alertStatus: "none",
            steps: [
              { name: "backend", status: "passed", latencyMilliseconds: 5, reason: null },
              { name: "lyrics", status: "skipped", latencyMilliseconds: null, reason: "lyrics_unavailable" },
            ],
          },
        ],
      });
    if (path.endsWith("/storage"))
      return reply({
        storage: { readiness: "Ready" },
        backups: [
          {
            id: "backup",
            fileName: "backup.zip",
            status: "verified",
            createdAt: "2026-11-03T03:00:00Z",
            bytes: 1048576,
            origin: "scheduled",
          },
        ],
        restorePending: false,
        backupPolicy: {
          enabled: true,
          timeUtc: "03:00",
          directory: "",
          dailyRetentionCount: 14,
          weeklyRetentionCount: 8,
          manualRetentionCount: 10,
          revision: "1",
        },
        backupStatus: { state: "idle", directoryState: "ready", lastSuccessAt: null },
      });
    if (path.endsWith("/downloads")) return reply({ totalSize: 1048576, count: 1, files: [] });
    if (path.endsWith("/audiomuse/status")) return reply({ reason: null, analyzedSongs: 10, coverageComplete: true });
    if (path.endsWith("/audiomuse/connection")) return reply({ baseUrl: "", keyConfigured: false, revision: 1 });
    if (path.endsWith("/preferences")) {
      const values = {
        lyricsOrder: "backend,kept",
        explicitFilter: "All",
        showExternalLabel: true,
        showExplicitLabel: true,
        playbackStart: "Balanced",
        qualityLimit: null,
      };
      return reply({
        values,
        householdDefaults: values,
        householdQuality: "BestAvailable",
        usesHouseholdDefaults: true,
        revision: "1",
        cleanOnlyLocked: false,
      });
    }
    return reply({
      enabled: false,
      categories: [],
      media: {},
      memory: {},
      metadata: {},
      activity: {},
      artworkLimits: {},
      extensionStorage: {},
    });
  });
  const profile = {
    namingScript: "%albumartist%/%album%/%title%.%_extension%",
    libraryRootId: null,
    qualityFloor: { codecFamily: "lossless", minBitDepth: 16, minSampleRate: 44100 },
    hiResCeiling: { maxBitDepth: 24, maxSampleRate: 96000 },
    fakeLosslessCheck: true,
    allowLossy: false,
    musicBrainzTags: true,
    coverMode: "both",
    lyricsMode: ".lrc",
    replayGain: true,
    defaultUnit: "album",
    removeKeptCopy: true,
  };
  await page.route("**/api/admin/library-promotions/**", async route => {
    const path = new URL(route.request().url()).pathname;
    if (path.endsWith("/folders"))
      return route.fulfill({
        json: {
          available: true,
          reason: null,
          folders: [{ name: "Music", backendPath: "/media/music", path: "/media/music", writable: true }],
        },
      });
    if (path.endsWith("/setup"))
      return route.fulfill({
        json: {
          ready: true,
          allowedBaseConfigured: true,
          reason: null,
          rootId: "00000000-0000-0000-0000-000000000001",
        },
      });
    if (path.endsWith("/roots"))
      return route.fulfill({ json: [{ id: "00000000-0000-0000-0000-000000000001", name: "Music" }] });
    if (path.endsWith("/preview"))
      return route.fulfill({
        json: {
          script: profile.namingScript,
          scriptOnly: false,
          tokens: [],
          errors: [],
          examples: [
            {
              libraryTrackId: null,
              recordingId: null,
              title: "Cyber Sex",
              kind: "album",
              relativePath: "Doja Cat/Hot Pink/Cyber Sex.flac",
              errors: [],
            },
          ],
        },
      });
    if (path.endsWith("/household"))
      return route.fulfill({ json: { values: profile, addWithoutApproval: "admins-and-trusted-listeners" } });
    return route.fulfill({
      json: {
        values: profile,
        householdDefault: { values: profile, addWithoutApproval: "admins-and-trusted-listeners" },
        usesHouseholdDefault: true,
      },
    });
  });
  return writes;
}

const pages = [
  "quality",
  "sources",
  "library",
  "apps",
  "mixes",
  "history",
  "people",
  "alerts",
  "storage",
  "backups",
  "health",
  "advanced",
  "setup",
  "appearance",
  "listening",
];
const headings: Record<string, string> = {
  quality: "Sound quality",
  sources: "Music sources",
  library: "Library",
  apps: "Apps",
  mixes: "Mixes and discovery",
  history: "History and scrobbling",
  people: "People and sign-in",
  alerts: "Alerts",
  storage: "Storage and speed",
  backups: "Backups",
  health: "Health",
  advanced: "Advanced",
  setup: "Setup guide",
  appearance: "Appearance",
  listening: "Listening",
};
for (const [width, theme] of [
  [1280, "light"],
  [1280, "dark"],
  [390, "light"],
  [390, "dark"],
] as const) {
  test(`Settings pages and panels ${width} ${theme}`, async ({ page }) => {
    await page.setViewportSize({ width, height: 900 });
    await page.addInitScript(value => localStorage.setItem("allstarr.theme", value), theme);
    await page.emulateMedia({ reducedMotion: "reduce" });
    await fixture(page);
    await page.goto("/#/settings");
    await expect(page.getByRole("navigation", { name: "Settings categories", exact: true })).toBeVisible();
    await page.screenshot({ path: `test-results/ui-settings/categories-${width}-${theme}.png`, fullPage: true });
    for (const section of pages) {
      await page.goto(`/#/settings/${section}`);
      await expect(page.getByRole("heading", { name: headings[section], level: 2, exact: true })).toBeVisible();
      await expect(page.getByLabel("Loading items", { exact: true })).toHaveCount(0, { timeout: 20_000 });
      expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true);
      await page.screenshot({ path: `test-results/ui-settings/${section}-${width}-${theme}.png`, fullPage: true });
      const open =
        section === "people"
          ? page.getByRole("button", { name: "Open Sam", exact: true })
          : section === "health"
            ? page.getByRole("button", { name: "Open Server connection", exact: true })
            : null;
      if (open) {
        await open.click();
        await expect(page.getByRole("dialog")).toBeVisible();
        await page.screenshot({
          path: `test-results/ui-settings/${section}-panel-${width}-${theme}.png`,
          fullPage: true,
        });
        await page.getByRole("button", { name: "Close", exact: true }).click();
        await expect(page.getByRole("dialog")).toHaveCount(0);
      }
      const capture = async (name: string) =>
        page.screenshot({ path: `test-results/ui-settings/${name}-${width}-${theme}.png`, fullPage: true });
      if (section === "library") {
        await page.getByRole("checkbox", { name: "Concert recordings", exact: true }).check();
        await expect(page.getByRole("button", { name: "Apply and restart", exact: true })).toBeVisible();
        await capture("restart-staged");
        await page
          .locator('[data-setting="BACKEND_MUSIC_LIBRARY_IDS"]')
          .getByRole("button", { name: "Cancel", exact: true })
          .click();
        // Adding songs to the library sits on this page now, not behind a panel.
        await expect(page.locator("#adding-to-library")).toBeVisible();
        await expect(page.getByRole("button", { name: /How added songs are saved/ })).toHaveCount(0);
        await capture("adding-inline");
      } else if (section === "quality") {
        await page.getByRole("button", { name: /What each source sends/ }).click();
        await expect(page.getByRole("dialog", { name: "What each source sends", exact: true })).toBeVisible();
        await capture("sends-panel");
        await page.getByRole("dialog").getByRole("button", { name: "Close", exact: true }).click();
      } else if (section === "alerts") {
        await page.getByRole("button", { name: "Add personal channel", exact: true }).click();
        await expect(page.getByRole("dialog")).toBeVisible();
        await capture("alert-channel-dialog");
        await page.getByRole("dialog").getByRole("button", { name: "Cancel", exact: true }).click();
      } else if (section === "backups") {
        await page.getByRole("button", { name: /^Actions for / }).click();
        await chooseMenuItem(page, "Restore…");
        const dialog = page.getByRole("dialog");
        await expect(dialog).toBeVisible();
        await expect(dialog.getByRole("button", { name: "Restore on restart", exact: true })).toBeDisabled();
        await dialog.getByLabel("Type RESTORE to confirm", { exact: true }).fill("RESTORE");
        await expect(dialog.getByRole("button", { name: "Restore on restart", exact: true })).toBeEnabled();
        await capture("restore-dialog");
        await dialog.getByRole("button", { name: "Cancel", exact: true }).click();
      } else if (section === "mixes") {
        await page.getByRole("button", { name: "Edit connection", exact: true }).click();
        const connection = page.getByRole("form", { name: "AudioMuse connection", exact: true });
        await expect(connection).toBeVisible();
        await capture("sound-connection");
        await connection.getByRole("button", { name: "Cancel", exact: true }).click();
        await expect(connection).toHaveCount(0);
      } else if (section === "setup") {
        await page.getByRole("button", { name: "Open", exact: true }).click();
        await expect(page.getByRole("heading", { name: "Your media server", exact: true })).toBeVisible();
        await expect(page.getByLabel("Loading items", { exact: true })).toHaveCount(0);
        await capture("setup-first-step");
      } else if (section === "sources") {
        await page.locator(".routing-group li.has-score .routing-copy").click();
        await expect(page.getByRole("dialog", { name: "First source", exact: true })).toBeVisible();
        await capture("quality-score-panel");
        await page.getByRole("dialog").getByRole("button", { name: "Close", exact: true }).click();
        const filters = page.getByRole("radiogroup", { name: "Source orders", exact: true });
        await expect(filters.getByRole("radio", { name: /Search/ })).toContainText("2");
        await filters.getByRole("radio", { name: /Streaming/ }).click();
        await expect(page.getByRole("heading", { name: "Streaming source order", exact: true })).toBeVisible();
      }
    }
  });
}

test("Settings changes save with Undo and restart changes wait for confirmation", async ({ page }) => {
  const writes = await fixture(page);
  await page.goto("/#/settings/apps");
  await page.getByRole("switch", { name: "Apps built for Allstarr", exact: true }).check();
  await expect.poll(() => writes.length).toBe(1);
  await page.getByRole("button", { name: "Undo", exact: true }).click();
  await expect.poll(() => writes.length).toBe(2);
  expect(writes[1]).toEqual({ updates: { CLIENT_API_ENABLED: "false" } });
  await page.goto("/#/settings/library");
  // A checklist that restarts Allstarr collects every tick, then asks once.
  const libraries = page.locator('[data-setting="BACKEND_MUSIC_LIBRARY_IDS"]');
  await page.getByRole("checkbox", { name: "Concert recordings", exact: true }).check();
  await expect(page.getByRole("alertdialog")).toHaveCount(0);
  await expect(page.getByRole("checkbox", { name: "Concert recordings", exact: true })).toBeChecked();
  await page.getByRole("checkbox", { name: "Music", exact: true }).uncheck();
  await expect(libraries.getByRole("button", { name: "Apply and restart", exact: true })).toBeVisible();
  await expect(libraries).toContainText("Not applied yet.");
  expect(writes.length).toBe(2);
  await libraries.getByRole("button", { name: "Cancel", exact: true }).click();
  await expect(page.getByRole("checkbox", { name: "Music", exact: true })).toBeChecked();
  await expect(page.getByRole("checkbox", { name: "Concert recordings", exact: true })).not.toBeChecked();
  await expect(libraries.getByRole("button", { name: "Apply and restart", exact: true })).toHaveCount(0);
  // Ticking a box back to where it was leaves nothing to apply.
  await page.getByRole("checkbox", { name: "Concert recordings", exact: true }).check();
  await page.getByRole("checkbox", { name: "Concert recordings", exact: true }).uncheck();
  await expect(libraries.getByRole("button", { name: "Apply and restart", exact: true })).toHaveCount(0);
  expect(writes.length).toBe(2);
  await page.getByRole("checkbox", { name: "Concert recordings", exact: true }).check();
  await libraries.getByRole("button", { name: "Apply and restart", exact: true }).click();
  await expect.poll(() => writes.length).toBe(3);
  expect(writes[2]).toEqual({ updates: { BACKEND_MUSIC_LIBRARY_IDS: "music,books" } });
  await expect(libraries.getByRole("button", { name: "Apply and restart", exact: true })).toHaveCount(0);
  await expect(page.getByRole("checkbox", { name: "Concert recordings", exact: true })).toBeChecked();
  await page.goto("/#/settings/advanced");
  await expect(page.getByText("Set in your deployment")).toBeVisible();
});

test("Lyrics translation fields save through the existing settings renderer", async ({ page }) => {
  await fixture(page);
  const values: Record<string, unknown> = {
    "Lyrics:Translation:Enabled": true,
    "Lyrics:Translation:LibreTranslateUrl": "",
    "Lyrics:WriteChosenToFile": false,
  };
  const writes: Record<string, string>[] = [];
  await page.route("**/api/admin/ui/schema", route =>
    route.fulfill({
      json: {
        providers: [],
        configSections: [
          {
            id: "lyrics",
            label: "Lyrics",
            fields: [
              {
                key: "LYRICS_TRANSLATION_ENABLED",
                label: "Translate lyrics for apps",
                type: "toggle",
                valuePath: "operatorSettings.Lyrics:Translation:Enabled",
              },
              {
                key: "LYRICS_TRANSLATION_LIBRETRANSLATE_URL",
                label: "Optional LibreTranslate URL",
                type: "url",
                valuePath: "operatorSettings.Lyrics:Translation:LibreTranslateUrl",
              },
              {
                key: "LYRICS_WRITE_CHOSEN_TO_FILE",
                label: "Save a chosen lyrics version to the song's file",
                type: "toggle",
                valuePath: "operatorSettings.Lyrics:WriteChosenToFile",
                helpText:
                  "When an administrator picks another lyrics version for a library song, Allstarr writes it into the file's lyrics tags and hands it to the media server, so everyone gets it. The earlier lyrics are kept in Allstarr's data folder. Default: off.",
              },
            ],
          },
        ],
      },
    }),
  );
  await page.route("**/api/admin/config", async route => {
    if (route.request().method() === "POST") {
      const updates = route.request().postDataJSON().updates as Record<string, string>;
      writes.push(updates);
      if (updates.LYRICS_TRANSLATION_ENABLED !== undefined)
        values["Lyrics:Translation:Enabled"] = updates.LYRICS_TRANSLATION_ENABLED === "true";
      if (updates.LYRICS_TRANSLATION_LIBRETRANSLATE_URL !== undefined)
        values["Lyrics:Translation:LibreTranslateUrl"] = updates.LYRICS_TRANSLATION_LIBRETRANSLATE_URL;
      if (updates.LYRICS_WRITE_CHOSEN_TO_FILE !== undefined)
        values["Lyrics:WriteChosenToFile"] = updates.LYRICS_WRITE_CHOSEN_TO_FILE === "true";
      return route.fulfill({ json: { updatedKeys: Object.keys(updates), requiresRestart: false } });
    }
    return route.fulfill({ json: { operatorSettings: values } });
  });
  await page.goto("/#/settings/sources");
  const enabled = page.getByRole("switch", { name: "Translate lyrics for apps", exact: true });
  await expect(enabled).toBeChecked();
  await enabled.uncheck();
  await expect.poll(() => writes).toEqual([{ LYRICS_TRANSLATION_ENABLED: "false" }]);
  const url = page.getByLabel("Optional LibreTranslate URL", { exact: true });
  await url.fill("https://translate.invalid/base");
  await url.press("Tab");
  await expect
    .poll(() => writes)
    .toEqual([
      { LYRICS_TRANSLATION_ENABLED: "false" },
      { LYRICS_TRANSLATION_LIBRETRANSLATE_URL: "https://translate.invalid/base" },
    ]);
  // Saving a chosen version into the song's file sits in the same card, off until someone turns it on.
  const save = page.getByRole("switch", { name: "Save a chosen lyrics version to the song's file", exact: true });
  await expect(page.getByRole("heading", { name: "Lyrics", exact: true })).toBeVisible();
  await expect(save).not.toBeChecked();
  await save.check();
  await expect.poll(() => writes.at(-1)).toEqual({ LYRICS_WRITE_CHOSEN_TO_FILE: "true" });
  await page.reload();
  await expect(enabled).not.toBeChecked();
  await expect(url).toHaveValue("https://translate.invalid/base");
  await expect(save).toBeChecked();
});

test("Settings search results open above the section links", async ({ page }) => {
  await page.setViewportSize({ width: 1280, height: 800 });
  await fixture(page);
  await page.goto("/#/settings/library");
  await page
    .getByRole("navigation", { name: "Settings categories" })
    .getByRole("searchbox", { name: "Find a setting" })
    .fill("Libraries");
  const results = page
    .getByRole("navigation", { name: "Settings categories" })
    .getByRole("list", { name: "Matching settings" });
  await expect(results.getByRole("link").first()).toBeVisible();
  for (const result of await results.getByRole("listitem").all()) {
    const box = (await result.boundingBox())!;
    const onTop = await page.evaluate(
      ({ x, y }) => document.elementFromPoint(x, y)?.closest(".settings-find-results") !== null,
      { x: box.x + box.width / 2, y: box.y + box.height / 2 },
    );
    expect(onTop).toBe(true);
  }
});

test("Settings categories scroll on their own, apart from the page", async ({ page }, testInfo) => {
  await page.setViewportSize({ width: 1280, height: 560 });
  await fixture(page);
  await page.goto("/#/settings/library");
  const categories = page.getByRole("navigation", { name: "Settings categories" });
  await expect(categories.getByRole("link").first()).toBeVisible();
  // The list is taller than the window, so it fits the window and scrolls inside itself.
  expect(await categories.evaluate(node => node.scrollHeight > node.clientHeight)).toBe(true);
  const box = (await categories.boundingBox())!;
  expect(box.y + box.height).toBeLessThanOrEqual(560);
  await page.mouse.move(box.x + box.width / 2, box.y + box.height / 2);
  await page.mouse.wheel(0, 300);
  await expect.poll(() => categories.evaluate(node => node.scrollTop)).toBeGreaterThan(0);
  expect(await page.evaluate(() => window.scrollY)).toBe(0);
  // Reaching the end of the list leaves the page beside it where it was.
  await page.mouse.wheel(0, 5000);
  await expect(categories.getByRole("link").last()).toBeInViewport();
  await page.screenshot({ path: testInfo.outputPath("settings-categories-scrolled.png") });
  await page.mouse.wheel(0, 600);
  await page.waitForTimeout(150);
  expect(await page.evaluate(() => window.scrollY)).toBe(0);
});

test("Single sign-on fields stay folded until needed and allowed websites live under Apps", async ({ page }) => {
  await fixture(page);
  await page.goto("/#/settings/people");
  await expect(page.getByLabel("Issuer address", { exact: true })).toHaveCount(0);
  await page.getByRole("switch", { name: "Enable single sign-on", exact: true }).check();
  await expect(page.getByLabel("Issuer address", { exact: true })).toBeVisible();
  await expect(page.getByLabel("Websites that may use the API", { exact: true })).toHaveCount(0);
  await page.goto("/#/settings/apps");
  await expect(page.getByLabel("Websites that may use the API", { exact: true })).toBeVisible();
});

test("Health skips are neutral and repeated open problems are grouped", async ({ page }) => {
  await fixture(page);
  await page.goto("/#/settings/health");
  await expect(page.getByLabel("Health summary").first()).toContainText("Passing");
  await expect(page.getByLabel("Health summary").first()).toContainText("1 check passed");
  await expect(page.getByText("Partly checked", { exact: true })).toHaveCount(0);
  await expect(page.getByRole("group", { name: "Last 30 checks", exact: true })).toBeVisible();
  await page.goto("/#/settings/alerts");
  const group = page.getByRole("button", { name: /A source is repeatedly failing/ });
  await expect(group).toContainText("2");
  await group.click();
  await expect(page.getByText("Source 1", { exact: true })).toBeVisible();
  await page.getByRole("button", { name: "Add personal channel", exact: true }).click();
  await expect(page.getByRole("dialog", { name: "Add an alert channel", exact: true })).toBeVisible();
});

test("Restore waits for a verified safety backup before staging state", async ({ page }) => {
  await fixture(page);
  let staged = 0,
    created = 0;
  await page.route("**/api/admin/storage/backups", route => {
    created++;
    return route.fulfill({ json: { jobId: "safety", created: true } });
  });
  await page.route("**/api/admin/storage/backups/backup/download", route =>
    route.fulfill({ contentType: "application/zip", body: "test archive" }),
  );
  await page.route("**/api/admin/storage/restore", route => {
    staged++;
    return route.fulfill({ json: { restartRequired: true, message: "Restore staged for the next restart." } });
  });
  await page.goto("/#/settings/backups");
  await page.getByRole("button", { name: /^Actions for / }).click();
  await chooseMenuItem(page, "Restore…");
  const dialog = page.getByRole("dialog");
  await expect(dialog.getByRole("checkbox", { name: "Back up the current state first", exact: true })).toBeChecked();
  await dialog.getByLabel("Type RESTORE to confirm", { exact: true }).fill("RESTORE");
  await page.route("**/api/admin/storage", route =>
    route.fulfill({
      json: {
        storage: { readiness: "Ready" },
        backups: [],
        restorePending: false,
        backupStatus: { state: "idle", activeJobId: null, lastSuccessAt: "2026-11-04T03:00:00Z" },
      },
    }),
  );
  await dialog.getByRole("button", { name: "Restore on restart", exact: true }).click();
  await expect.poll(() => staged).toBe(1);
  expect(created).toBe(1);
});

test("Quality changes save and undo, and source filters remember the selected list", async ({ page }) => {
  const writes = await fixture(page);
  await page.goto("/#/settings/quality");
  const quality = page.getByRole("slider", { name: "Audio quality", exact: true });
  await quality.focus();
  await page.keyboard.press("ArrowRight");
  await expect.poll(() => writes.length).toBe(1);
  expect(writes[0]).toEqual({ updates: { AUDIO_QUALITY: "HiResLossless" } });
  await page.getByRole("button", { name: "Undo", exact: true }).click();
  await expect.poll(() => writes.length).toBe(2);
  expect(writes[1]).toEqual({ updates: { AUDIO_QUALITY: "CdLossless" } });
  // Preferring your own copy is a matching choice: it lives in Library now, with its points beside it.
  await expect(page.getByRole("switch", { name: "Prefer your own music when unsure", exact: true })).toHaveCount(0);
  await page.goto("/#/settings/library");
  const matching = page.getByRole("form", { name: "Matching settings", exact: true });
  await expect(matching).toContainText(
    "When no version is a clear match, prefer your own copy over a service's if it scores within this many points.",
  );
  await expect(matching.getByLabel("Points", { exact: true })).toHaveValue("7");
  await matching.getByRole("switch", { name: "Prefer your own music when unsure", exact: true }).uncheck();
  await expect.poll(() => writes.length).toBe(3);
  expect(writes[2]).toEqual({ updates: { MATCHING_LOCAL_PREFERENCE_PERCENT: "0" } });
  await expect(matching.getByLabel("Points", { exact: true })).toHaveCount(0);
  await page.goto("/#/settings/sources");
  await page
    .getByRole("radiogroup", { name: "Source orders", exact: true })
    .getByRole("radio", { name: /Streaming/ })
    .click();
  await page.reload();
  await expect(page.getByRole("heading", { name: "Streaming source order", exact: true })).toBeVisible();
});

test("Undo after a restart asks before restarting again", async ({ page }) => {
  const writes = await fixture(page);
  await page.goto("/#/settings/library");
  await page.evaluate(() =>
    sessionStorage.setItem(
      "allstarr.settings.restart-undo",
      JSON.stringify({ kind: "config", key: "BACKEND_MUSIC_LIBRARY_IDS", value: "music", label: "Libraries to use" }),
    ),
  );
  await page.reload();
  await page.getByRole("button", { name: "Undo", exact: true }).click();
  await expect(page.getByRole("alertdialog")).toContainText("Restart Allstarr to undo?");
  await page.getByRole("alertdialog").getByRole("button", { name: "Cancel", exact: true }).click();
  expect(writes).toEqual([]);
});

test("A failed safety backup prevents restore staging", async ({ page }) => {
  await fixture(page);
  let staged = 0;
  await page.route("**/api/admin/storage/backups", route =>
    route.fulfill({ status: 503, json: { error: "The backup folder is unavailable." } }),
  );
  await page.route("**/api/admin/storage/restore", route => {
    staged++;
    return route.fulfill({ json: {} });
  });
  await page.goto("/#/settings/backups");
  await page.getByRole("button", { name: /^Actions for / }).click();
  await chooseMenuItem(page, "Restore…");
  const dialog = page.getByRole("dialog");
  await dialog.getByLabel("Type RESTORE to confirm", { exact: true }).fill("RESTORE");
  await dialog.getByRole("button", { name: "Restore on restart", exact: true }).click();
  await expect(dialog.getByRole("alert")).toContainText("The backup folder is unavailable.");
  expect(staged).toBe(0);
});

test("Libraries save named selections and an empty value for all libraries", async ({ page }) => {
  const writes = await fixture(page);
  await page.goto("/#/settings/library");
  await expect(page.getByRole("group", { name: "Libraries to use", exact: true })).toBeVisible();
  const libraries = page.getByRole("group", { name: "Libraries to use", exact: true });
  await page.getByRole("checkbox", { name: "Concert recordings", exact: true }).check();
  await libraries.getByRole("button", { name: "Apply and restart", exact: true }).click();
  await expect.poll(() => writes.length).toBe(1);
  expect(writes[0]).toEqual({ updates: { BACKEND_MUSIC_LIBRARY_IDS: "music,books" } });
  await page.getByRole("checkbox", { name: "All libraries", exact: true }).check();
  await libraries.getByRole("button", { name: "Apply and restart", exact: true }).click();
  await expect.poll(() => writes.length).toBe(2);
  expect(writes[1]).toEqual({ updates: { BACKEND_MUSIC_LIBRARY_IDS: "" } });
  await expect(page.getByRole("checkbox", { name: "All libraries", exact: true })).toBeChecked();
});

test("Libraries retain manual ID entry when discovery fails", async ({ page }) => {
  const writes = await fixture(page, true);
  await page.goto("/#/settings/library");
  await expect(
    page.getByText("Music libraries could not be loaded. Check the media server connection.", { exact: true }),
  ).toBeVisible();
  const input = page.getByRole("textbox", { name: "Libraries to use", exact: true });
  await expect(input).toHaveValue("music");
  await input.fill("music,books");
  await input.blur();
  await page.getByRole("alertdialog").getByRole("button", { name: "Restart and apply", exact: true }).click();
  await expect.poll(() => writes.length).toBe(1);
  expect(writes[0]).toEqual({ updates: { BACKEND_MUSIC_LIBRARY_IDS: "music,books" } });
});

test("Settings structure keeps source orders inside their card and playlist permissions together", async ({ page }) => {
  await fixture(page);
  await page.goto("/#/settings/sources");
  const card = page.locator(".routing-group");
  await expect(card.getByRole("radiogroup", { name: "Source orders", exact: true })).toBeVisible();
  await expect(card.getByText("Details", { exact: true })).toHaveCount(0);
  await page.goto("/#/settings/quality");
  const policy = page.getByRole("form", { name: "Quality settings", exact: true });
  await policy.getByRole("button", { name: /What each source sends/ }).click();
  await expect(page.getByRole("dialog", { name: "What each source sends" })).toBeVisible();
  await page.getByRole("dialog").getByRole("button", { name: "Close", exact: true }).click();
  await page.goto("/#/settings/people");
  const permissions = page.getByRole("region", { name: "Playlist editing", exact: true });
  // Plain words a new administrator follows: whose permission is used, and what happens without it.
  await expect(permissions).toContainText(
    "Allstarr keeps the playlists it adds to your media server in the same order as their source.",
  );
  await expect(permissions.getByText("Each listener’s permission", { exact: true })).toBeVisible();
  await expect(
    permissions.getByText(
      "Listeners allow it for their own playlists in Sources › Accounts. Allowed by 1 of 1 listener so far.",
      { exact: true },
    ),
  ).toBeVisible();
  await expect(permissions.getByText("If a listener hasn’t allowed it", { exact: true })).toBeVisible();
  await expect(permissions).not.toContainText(/Per listener|Household fallback/);
  await expect(permissions.getByRole("link", { name: "See who", exact: true })).toHaveAttribute(
    "href",
    "#/settings/people",
  );
});

test("Identical passing health runs share one history group", async ({ page }) => {
  await fixture(page);
  await page.route("**/api/admin/health", route =>
    route.fulfill({
      json: {
        protocol: "Jellyfin",
        configuration: {
          mode: "server-api-key",
          hasConfiguration: true,
          serviceCredentialReady: true,
          enabled: true,
          intervalMinutes: 60,
        },
        listeners: [],
        runs: [1, 2].map(index => ({
          id: String(index),
          protocol: "Jellyfin",
          mode: "server-api-key",
          startedAt: `2026-11-0${index}T12:00:00Z`,
          completedAt: `2026-11-0${index}T12:00:01Z`,
          alertStatus: "none",
          steps: [{ name: "backend", status: "passed", latencyMilliseconds: 5, reason: null }],
        })),
      },
    }),
  );
  await page.goto("/#/settings/health");
  const history = page.getByRole("region", { name: "Check history", exact: true });
  await expect(history.locator(".grouped-row")).toHaveCount(1);
  await expect(history.getByRole("button", { name: /Passing/ })).toContainText("2");
  await expect(page.getByRole("group", { name: "Last 30 checks", exact: true }).locator(":scope > *")).toHaveCount(30);
  await history.getByRole("button", { name: /Passing/ }).click();
  await expect(history.locator(".item-row")).toHaveCount(2);
  const strip = page.getByRole("group", { name: "Last 30 checks", exact: true });
  await strip.focus();
  await page.keyboard.press("ArrowLeft");
  await page.keyboard.press("Enter");
  await expect(page.getByRole("dialog", { name: "Jellyfin check", exact: true })).toBeVisible();
});

test("A song.link key is requested with an action before showing a replacement field", async ({ page }) => {
  const writes = await fixture(page);
  await page.route("**/api/admin/ui/schema", route =>
    route.fulfill({
      json: {
        providers: [],
        configSections: [
          {
            id: "operator",
            label: "Links",
            fields: [
              {
                key: "ODESLI_API_KEY",
                label: "song.link API key",
                type: "password",
                valuePath: "operatorSettings.Odesli:ApiKey",
                sensitive: true,
                requiresRestart: true,
              },
            ],
          },
        ],
      },
    }),
  );
  for (const [path, json] of [
    ["**/api/admin/providers/status", []],
    ["**/api/admin/ui/provider-summaries", { providers: [] }],
    ["**/api/admin/providers/scores", { providers: [] }],
    ["**/api/admin/extensions/packages", []],
    ["**/api/admin/extensions/registries", []],
    ["**/api/admin/extensions/store", { items: [], errors: [] }],
  ] as const)
    await page.route(path, route => route.fulfill({ json }));
  await page.goto("/#/settings/advanced");
  await expect(page.getByRole("heading", { name: "Song links", exact: true })).toBeVisible();
  await expect(page.getByLabel("song.link API key", { exact: true })).toHaveCount(0);
  await page.getByRole("button", { name: "Add key…", exact: true }).click();
  await expect(page.getByLabel("song.link API key", { exact: true })).toBeVisible();
  expect(writes).toEqual([]);
});
