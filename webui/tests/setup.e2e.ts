import { expect, test } from "@playwright/test";

for (const width of [390, 1280])
  for (const theme of ["light", "dark"]) {
    test(`Fresh setup verifies and waits for restart ${width} ${theme}`, async ({ page }) => {
      await page.setViewportSize({ width, height: 844 });
      await page.addInitScript(theme => localStorage.setItem("allstarr.theme", theme), theme);
      let saved = false;
      let pending = true,
        pendingPolls = 0;
      await page.route("**/api/admin/auth/me", route => {
        if (saved && pending) pendingPolls++;
        return route.fulfill({
          json: {
            authenticated: false,
            backend: "Jellyfin",
            backendConfigured: saved,
            restartPending: saved && pending,
          },
        });
      });
      await page.route("**/api/admin/auth/oidc/**", route => route.fulfill({ json: { enabled: false } }));
      await page.route("**/api/admin/auth/setup", async route => {
        if (route.request().method() === "GET")
          return route.fulfill({ json: { storageReady: true, configured: false, csrfToken: "fixture-csrf" } });
        const body = route.request().postDataJSON();
        expect(body.backend).toBe("Subsonic");
        // Subsonic is asked, ticked by default, to let Allstarr read the library in the background.
        expect(body.useForLibraryScans).toBe(true);
        expect(route.request().headers()["x-allstarr-csrf"]).toBe("fixture-csrf");
        saved = true;
        return route.fulfill({ json: { requiresRestart: true } });
      });
      await page.route("**/api/admin/auth/setup/discover", route =>
        route.fulfill({
          json: {
            candidates: [
              {
                backend: "Jellyfin",
                url: "http://jellyfin:8096",
                product: "Jellyfin Server",
                version: "10.11.0",
                serverName: "Household media",
                openSubsonic: false,
              },
              {
                backend: "Subsonic",
                url: "http://navidrome:4533",
                product: "Navidrome",
                version: "0.58.0",
                serverName: null,
                openSubsonic: true,
              },
            ],
          },
        }),
      );
      await page.route("**/health", route => route.fulfill({ json: { status: "healthy" } }));
      await page.goto("#/");
      await expect(page.getByRole("heading", { name: "Connect your media server" })).toBeVisible();
      await expect(page).toHaveTitle("Set up · Allstarr");
      // Servers Allstarr found are offered as choices that fill in the type and address, which stay editable.
      const found = page.getByRole("radiogroup", { name: "Found media servers" });
      await expect(found.getByRole("radio")).toHaveCount(2);
      await expect(page.getByLabel("Media server address")).toHaveValue("");
      await found.getByText("Navidrome", { exact: true }).click();
      await expect(page.getByLabel("Media server type")).toHaveText("Subsonic");
      await expect(page.getByLabel("Media server address")).toHaveValue("http://navidrome:4533");
      await expect(page.getByLabel("Let Allstarr tell Jellyfin when it adds songs")).toHaveCount(0);
      await expect(page.getByLabel("Allow Subsonic access")).toBeChecked();
      await page.getByLabel("Media server address").fill("http://fixture.invalid:4533");
      await expect(found.getByRole("radio", { checked: true })).toHaveCount(0);
      await expect(page.getByRole("button", { name: /Check/ })).toHaveCount(0);
      await page.getByLabel("Administrator username").fill("fixture");
      await page.getByLabel("Administrator password").fill("fixture-only");
      await page.getByRole("button", { name: "Verify and save" }).click();
      await expect(page.getByRole("status")).toContainText("saved");
      await expect.poll(() => pendingPolls).toBeGreaterThan(0);
      await expect(page.getByRole("heading", { name: "Sign in", exact: true })).toBeHidden();
      pending = false;
      await expect(page.getByRole("heading", { name: "Sign in", exact: true })).toBeVisible();
      // Setup couldn't keep this administrator signed in, so the page says why it asks again, with the name filled in.
      await expect(page.getByText(/couldn't keep you signed in/)).toBeVisible();
      await expect(page.getByLabel("Username")).toHaveValue("fixture");
      expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true);
    });
  }

for (const width of [390, 1280])
  test(`Fresh setup keeps the administrator it verified signed in across the restart ${width}`, async ({ page }) => {
    await page.setViewportSize({ width, height: 844 });
    await guideFixture(page);
    let saved = false,
      restarted = false;
    // Routes added later win: until the restart, the page is the unconfigured one setup starts from.
    await page.route("**/api/admin/auth/me", route =>
      restarted
        ? route.fallback()
        : route.fulfill({
            json: { authenticated: false, backend: "Jellyfin", backendConfigured: saved, restartPending: saved },
          }),
    );
    await page.route("**/api/admin/auth/setup", route => {
      if (route.request().method() === "GET")
        return route.fulfill({ json: { storageReady: true, configured: false, csrfToken: "fixture-csrf" } });
      saved = true;
      return route.fulfill({ json: { requiresRestart: true, signedIn: true } });
    });
    await page.route("**/api/admin/auth/setup/discover", route => route.fulfill({ json: { candidates: [] } }));
    await page.route("**/health", route => route.fulfill({ json: { status: "healthy" } }));
    await page.goto("#/");
    await page.getByLabel("Media server address").fill("http://jellyfin.invalid:8096");
    await page.getByLabel("Administrator username").fill("fixture");
    await page.getByLabel("Administrator password").fill("fixture-only");
    await page.getByRole("button", { name: "Verify and save" }).click();
    await expect(page.getByRole("status")).toHaveText(
      "Your connection is saved and you're signed in. Waiting for Allstarr to restart…",
    );
    await page.screenshot({ path: `test-results/setup-signed-in-saving-${width}.png`, fullPage: true });
    restarted = true;
    // Straight into the guide: no second sign-in with the account that was just verified.
    const guide = page.getByRole("region", { name: "Set up Allstarr" });
    await expect(guide.getByRole("heading", { name: "Your media server", exact: true })).toBeVisible();
    await expect(page.getByRole("heading", { name: "Sign in", exact: true })).toHaveCount(0);
    expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true);
  });

test("Fresh setup keeps verification errors recoverable and refuses unavailable storage", async ({ page }) => {
  await page.route("**/api/admin/auth/me", route =>
    route.fulfill({ json: { authenticated: false, backendConfigured: false } }),
  );
  await page.route("**/api/admin/auth/oidc/**", route => route.fulfill({ json: { enabled: false } }));
  let storageReady = false;
  let scans: unknown = null;
  await page.route("**/api/admin/auth/setup", route => {
    if (route.request().method() === "GET") return route.fulfill({ json: { storageReady, csrfToken: "fixture" } });
    scans = route.request().postDataJSON().useForLibraryScans;
    return route.fulfill({ status: 403, json: { error: "The media server did not verify an administrator." } });
  });
  // Nothing found: the page says nothing about it.
  await page.route("**/api/admin/auth/setup/discover", route => route.fulfill({ json: { candidates: [] } }));
  await page.goto("#/");
  await expect(page.getByText(/data folder is not ready/i)).toBeVisible();
  await expect(page.getByRole("button", { name: "Verify and save" })).toBeDisabled();
  await expect(page.getByText("Looking for media servers…")).toHaveCount(0);
  await expect(page.getByRole("radiogroup")).toHaveCount(0);
  storageReady = true;
  await page.getByRole("button", { name: "Check the data folder again" }).click();
  await expect(page.getByRole("button", { name: "Check the data folder again" })).toHaveCount(0);
  // Telling Jellyfin about added songs is on unless the administrator turns it off.
  await expect(page.getByLabel("Let Allstarr tell Jellyfin when it adds songs")).toBeChecked();
  await page.getByLabel("Media server address").fill("http://fixture.invalid");
  await page.getByLabel("Administrator username").fill("fixture");
  await page.getByLabel("Administrator password").fill("fixture-only");
  await page.getByRole("button", { name: "Verify and save" }).click();
  await expect(page.getByRole("alert")).toContainText("did not verify");
  expect(scans).toBe(true);
  await expect(page.getByLabel("Administrator password")).toHaveValue("");
  await expect(page.getByRole("button", { name: "Verify and save" })).toBeEnabled();
});

const guideSteps = [
  {
    id: "backend-identity",
    title: "Your media server",
    explanation: "Your verified account owns library access.",
    required: true,
    href: null,
  },
  {
    id: "legacy-environment",
    title: "Review previous settings",
    explanation: "Preview first. Original files stay read-only.",
    required: false,
    href: "#/settings/setup",
  },
  {
    id: "sources",
    title: "Choose your sources",
    explanation:
      "SquidWTF is no longer available, and nothing is chosen in its place. To search and play music you do not own, connect a Deezer or Qobuz account or install an extension. Accounts brought over from version 2 are switched on only if their sign-in still works.",
    required: false,
    href: "#/sources/services",
  },
  {
    id: "apple",
    title: "Optional Apple downloads",
    explanation: "Apple downloads are off by default. Run the displayed host command only when you want downloads.",
    required: false,
    href: "#/integrations/services/apple-musickit",
  },
];
async function guideFixture(
  page: import("@playwright/test").Page,
  finished = false,
  steps = guideSteps,
  options: {
    migration?: Record<string, unknown>;
    migrationStatus?: Record<string, unknown>;
    completeCalls?: string[];
    open?: boolean;
    libraryIndex?: Record<string, unknown>;
    acknowledged?: string[];
  } = {},
) {
  const reviewed = new Set<string>();
  const skipped = new Set<string>();
  if (finished) reviewed.add("backend-identity");
  // "finished" signs the administrator's media server in; "open" keeps setup itself unfinished.
  let revision = 0,
    complete = finished && !options.open;
  const state = () => ({
    completed: complete,
    setupOpen: true,
    shouldRedirectToSetup: !reviewed.has("backend-identity"),
    completedSteps: [...reviewed],
    skippedSteps: [...skipped],
    revision,
    recoveryNotices: [],
    migration: options.migration ?? { available: true, completed: false },
    libraryIndex: options.libraryIndex ?? null,
    steps: steps.map(step => ({
      ...step,
      state: reviewed.has(step.id) ? "reviewed" : skipped.has(step.id) ? "skipped" : "pending",
    })),
  });
  await page.route("**/api/admin/**", async route => {
    const path = new URL(route.request().url()).pathname;
    if (path.endsWith("/auth/me"))
      return route.fulfill({
        json: {
          authenticated: true,
          backend: "Jellyfin",
          backendConfigured: true,
          user: { id: "fixture", name: "Fixture", isAdministrator: true },
        },
      });
    if (path.endsWith("/onboarding/status") || path.endsWith("/onboarding/reopen"))
      return route.fulfill({ json: state() });
    if (path.endsWith("/onboarding/step")) {
      const body = route.request().postDataJSON();
      expect(body.expectedRevision).toBe(revision);
      reviewed.delete(body.stepId);
      skipped.delete(body.stepId);
      (body.action === "skip" ? skipped : reviewed).add(body.stepId);
      revision++;
      return route.fulfill({ json: state() });
    }
    if (path.endsWith("/onboarding/legacy-import/acknowledge")) {
      options.acknowledged?.push(route.request().postDataJSON().importId);
      return route.fulfill({ json: state() });
    }
    if (path.endsWith("/onboarding/complete")) {
      options.completeCalls?.push(path);
      complete = true;
      revision++;
      return route.fulfill({ json: state() });
    }
    if (path.endsWith("/ui/home"))
      return route.fulfill({
        json: {
          schema: { providers: [] },
          status: {},
          stats: {},
          activity: { items: [] },
          providerHealth: { providers: [] },
        },
      });
    if (path.endsWith("/ui/now-playing")) return route.fulfill({ json: { items: [] } });
    if (path.endsWith("/ui/schema"))
      return route.fulfill({ json: { configSections: [], providers: [], priorityGroups: [] } });
    if (path.endsWith("/config")) return route.fulfill({ json: {} });
    if (path.endsWith("/migration/status"))
      return route.fulfill({
        json: options.migrationStatus ?? { available: true, sourcePresent: true, completed: false },
      });
    if (path.endsWith("/access/backend"))
      return route.fulfill({ json: { settings: { supported: false, revision: "r1" }, csrfToken: "fixture" } });
    return route.fulfill({ json: {} });
  });
}
for (const width of [390, 1280])
  for (const theme of ["light", "dark"]) {
    test(`Shared guide saves review, skip and resume ${width} ${theme}`, async ({ page }) => {
      await page.setViewportSize({ width, height: 844 });
      await page.addInitScript(theme => localStorage.setItem("allstarr.theme", theme), theme);
      await guideFixture(page);
      await page.goto("#/");
      const guide = page.getByRole("region", { name: "Set up Allstarr" });
      await expect(guide).toBeVisible();
      await expect(guide.getByRole("heading", { name: "Your media server", exact: true })).toBeVisible();
      // A first visit is not greeted as a return.
      await expect(page.getByText(/^Set up Allstarr one step at a time/)).toBeVisible();
      await expect(page.getByText(/setup again/)).toHaveCount(0);
      await guide.getByRole("button", { name: "Continue", exact: true }).focus();
      await page.keyboard.press("Enter");
      // Focus follows to the next step's heading; routine progress shows no notification over the buttons.
      await expect(guide.getByRole("heading", { name: "Review previous settings", exact: true })).toBeFocused();
      await expect(page.getByText("Setup progress saved.")).toHaveCount(0);
      await guide.getByRole("button", { name: "Skip for now" }).click();
      await expect(guide.getByRole("heading", { name: "Choose your sources", exact: true })).toBeVisible();
      await expect(guide.getByRole("link", { name: "Open Sources", exact: true })).toHaveAttribute(
        "href",
        "#/sources/services",
      );
      await expect(guide.getByText(/nothing is chosen in its place/)).toBeVisible();
      // Every installation is asked about the extension catalog; only one from version 2 hears about SquidWTF.
      const offer = guide.getByRole("region", { name: "Use the SpotiFLAC extensions?" });
      await expect(offer.getByRole("button", { name: "Yes, add this catalog" })).toBeVisible();
      await expect(offer).not.toContainText("SquidWTF");
      await page.reload();
      await expect(guide.getByRole("heading", { name: "Choose your sources", exact: true })).toBeVisible();
      // On a phone the list of steps folds away behind the current step's number.
      if (width === 390) {
        await expect(page.getByRole("button", { name: /Review previous settings Skipped/ })).toBeHidden();
        await guide.getByRole("button", { name: /^Step \d+ of \d+/ }).click();
      }
      await expect(page.getByRole("button", { name: /Review previous settings Skipped/ })).toBeVisible();
      await page.getByRole("button", { name: /Optional Apple downloads Optional/ }).click();
      await expect(guide.getByText(/Apple downloads are off by default/)).toBeVisible();
      await expect(guide.getByRole("link", { name: "Open Apple downloads", exact: true })).toBeVisible();
      expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true);
      await page.screenshot({ path: `test-results/setup-guide-${width}-${theme}.png`, fullPage: true });
      await guide.getByRole("button", { name: "Finish setup", exact: true }).click();
      await expect(page.getByRole("heading", { name: "Home", exact: true, level: 1 })).toBeVisible();
      await page.reload();
      await expect(guide).toBeHidden();
    });
  }

test("The review steps say when there is nothing to review yet", async ({ page }) => {
  await guideFixture(page, false, [
    guideSteps[0],
    {
      id: "playlists",
      title: "Review playlists",
      explanation: "Check the playlists you follow.",
      required: false,
      href: "#/library/playlists",
    },
    {
      id: "matching",
      title: "Review matches",
      explanation: "Look through the matches.",
      required: false,
      href: "#/library/matches",
    },
  ]);
  await page.route("**/api/admin/playlist-links", route => route.fulfill({ json: { playlistLinks: [] } }));
  await page.route("**/api/admin/track-matches?*", route =>
    route.fulfill({
      json: {
        matches: [],
        total: 0,
        stats: {
          total: 0,
          playlistCount: 0,
          matched: 0,
          accepted: 0,
          unresolved: 0,
          suggested: 0,
          review: 0,
          rejected: 0,
        },
      },
    }),
  );
  await page.goto("#/settings/setup");
  await page.getByRole("button", { name: /Review playlists Optional/ }).click();
  await expect(page.getByText(/There are no playlists yet, so there is nothing to review/)).toBeVisible();
  await expect(page.getByRole("link", { name: "Open Playlists", exact: true })).toBeVisible();
  await page.getByRole("button", { name: /Review matches Optional/ }).click();
  await expect(page.getByText(/There are no matches to review yet/)).toBeVisible();
  await expect(page.getByRole("link", { name: "Open Matches", exact: true })).toBeVisible();
});

test("The source order step opens both the source order and the sound quality", async ({ page }) => {
  await guideFixture(page, false, [
    guideSteps[0],
    {
      id: "routing-quality",
      title: "Set source order and quality",
      explanation: "Choose which service Allstarr tries first.",
      required: false,
      href: "#/settings/quality",
    },
  ]);
  await page.goto("#/settings/setup");
  await page.getByRole("button", { name: /Set source order and quality Optional/ }).click();
  await expect(page.getByRole("link", { name: "Open Music sources", exact: true })).toHaveAttribute(
    "href",
    "#/settings/sources",
  );
  await expect(page.getByRole("link", { name: "Open Sound quality", exact: true })).toHaveAttribute(
    "href",
    "#/settings/quality",
  );
});

test("A new installation is asked for three things, and the apps step suggests the address and saves it", async ({
  page,
  baseURL,
}, testInfo) => {
  // Opened over the network, as from another computer: the same dashboard, answered under an address of its own.
  const network = "http://192.0.2.10:5275";
  await page.route(`${network}/**`, async route =>
    route.fulfill({
      response: await route.fetch({ url: route.request().url().replace(network, baseURL!.replace(/\/$/, "")) }),
    }),
  );
  const writes: Record<string, string>[] = [];
  const address = () => writes.find(write => "PUBLIC_LISTENER_URL" in write)?.PUBLIC_LISTENER_URL ?? "";
  const apps = () => writes.some(write => write.CLIENT_API_ENABLED === "true");
  await guideFixture(page, false, [
    guideSteps[0],
    {
      id: "sources",
      title: "Connect music sources",
      explanation: "Connect a streaming account or install an extension to search and play music you do not own.",
      required: false,
      href: "#/sources/services",
    },
    {
      id: "apps",
      title: "Connect your music apps",
      explanation: "Music apps connect to Allstarr instead of your media server.",
      required: false,
      href: "#/settings/apps",
    },
  ]);
  await page.route("**/api/admin/ui/schema", route =>
    route.fulfill({
      json: {
        activeBackend: "Jellyfin",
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
            ],
          },
          {
            id: "client-address",
            label: "Music-client address",
            fields: [
              {
                key: "PUBLIC_LISTENER_URL",
                label: "Music-client address",
                type: "text",
                valuePath: "operatorSettings.Gateway:PublicListenerUrl",
                requiresRestart: false,
              },
            ],
          },
        ],
        providers: [],
        priorityGroups: [],
      },
    }),
  );
  await page.route("**/api/admin/config", route => {
    if (route.request().method() !== "POST")
      return route.fulfill({
        json: { clientApi: { enabled: apps() }, operatorSettings: { "Gateway:PublicListenerUrl": address() } },
      });
    writes.push(route.request().postDataJSON().updates);
    return route.fulfill({ json: { updatedKeys: Object.keys(writes.at(-1)!), requiresRestart: false } });
  });
  await page.route("**/api/admin/ui/listener-context", route =>
    route.fulfill({
      json: {
        backend: "Jellyfin",
        username: "Fixture",
        musicClientUrl: address() || null,
        addressSource: address() ? "configured" : "unconfigured",
      },
    }),
  );
  await page.goto(`${network}/#/settings/setup`);
  await expect(page.getByRole("navigation", { name: "Setup steps" }).getByRole("button")).toHaveCount(3);
  await expect(page.getByText(/already have sensible defaults/)).toBeVisible();
  await page.getByRole("button", { name: /Connect your music apps Optional/ }).click();
  const card = page.getByRole("region", { name: "Connect a music app", exact: true });
  await expect(card).toContainText("http://192.0.2.10:5274");
  await page.screenshot({ path: testInfo.outputPath("setup-apps-step.png"), fullPage: true });
  await card.getByRole("button", { name: "Use this address", exact: true }).click();
  await expect(card.getByLabel("Server address", { exact: true })).toHaveValue("http://192.0.2.10:5274");
  expect(writes).toEqual([{ PUBLIC_LISTENER_URL: "http://192.0.2.10:5274" }]);
  await expect(page.getByRole("textbox", { name: "Music-client address", exact: true })).toHaveValue(
    "http://192.0.2.10:5274",
  );
  await expect(page.getByRole("button", { name: "Use this address", exact: true })).toHaveCount(0);

  // What the switch below is for: Songbird, with pictures that load.
  const songbird = page.getByRole("region", { name: "Songbird", exact: true });
  await expect(songbird.getByRole("link", { name: "See Songbird" })).toBeVisible();
  await expect(songbird.getByRole("img")).toHaveCount(3);
  for (const picture of await songbird.getByRole("img").all()) {
    await picture.scrollIntoViewIfNeeded();
    await expect.poll(() => picture.evaluate(image => (image as HTMLImageElement).naturalWidth)).toBe(480);
  }
  for (const [width, scheme] of [
    [1440, "light"],
    [1024, "dark"],
    [390, "light"],
  ] as const) {
    await page.setViewportSize({ width, height: 900 });
    await page.emulateMedia({ colorScheme: scheme });
    await expect(songbird.getByRole("img")).toHaveCount(3);
    expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(width);
    await songbird.scrollIntoViewIfNeeded();
    await page.screenshot({ path: testInfo.outputPath(`setup-songbird-${width}-${scheme}.png`), fullPage: true });
  }

  const builtForAllstarr = page.getByRole("switch", { name: "Apps built for Allstarr", exact: true });
  await expect(builtForAllstarr).not.toBeChecked();
  await builtForAllstarr.click();
  await expect(builtForAllstarr).toBeChecked();
  expect(writes.at(-1)).toEqual({ CLIENT_API_ENABLED: "true" });
  await page.screenshot({ path: testInfo.outputPath("setup-apps-step-on.png"), fullPage: true });
});

test("Mounted import explains changes and queues originals only after review", async ({ page }) => {
  await guideFixture(page);
  let applied = false;
  await page.route("**/api/admin/config/migration/preview-mounted", route =>
    route.fulfill({
      json: {
        previewToken: "preview",
        revision: "r1",
        canApply: true,
        importedSettingCount: 1,
        providerAccountCount: 1,
        playlistLinkCount: 0,
        scheduleCount: 0,
        manualCount: 1,
        media: { files: 2, identified: 1, needsIdentification: 1, notices: [] },
        conflicts: [],
        warnings: [],
        providerAccounts: [
          { providerId: "deezer", reason: "Import encrypted credentials.", enabledAfterImport: false },
        ],
        playlistHandoffs: [
          {
            name: "Road Trip",
            sourcePlaylistId: "source-1",
            action: "import_playlist_link",
            reason: "",
            syncSchedule: "0 8 * * 1",
          },
        ],
        backend: {
          backend: "Jellyfin",
          endpoint: "http://jellyfin:8096",
          savesConnection: true,
          serviceAccessAction: "verify_then_encrypt",
          explanation: "",
        },
        items: [
          {
            key: "DEEZER_QUALITY",
            action: "import_if_absent",
            reason: "Import into household durable runtime settings.",
            sensitive: false,
            valuePreview: "FLAC",
          },
          {
            key: "MUSIC_SERVICE",
            action: "choose_source",
            reason: "SquidWTF is no longer available. Choose a source in Sources.",
            sensitive: false,
            valuePreview: "SquidWTF",
          },
          {
            key: "DEEZER_ARL",
            action: "create_disabled_if_missing",
            reason: "Import the account.",
            sensitive: true,
            providerId: "deezer",
            valuePreview: "must-never-display",
          },
          {
            key: "REDIS_ENABLED",
            action: "deprecated_manual_review",
            reason: "No longer used.",
            sensitive: false,
            valuePreview: "true",
          },
          {
            key: "ADMIN_BIND_ANY_IP",
            action: "retain_in_deployment",
            reason: "Stays in the compose file.",
            sensitive: false,
            valuePreview: "true",
          },
          { key: "QOBUZ_USER_ID", action: "ignore_empty", reason: "Empty.", sensitive: false },
        ],
      },
    }),
  );
  await page.route("**/api/admin/config/migration/apply", route => {
    applied = true;
    return route.fulfill({
      json: {
        success: true,
        mediaFilesQueued: 2,
        playlistLinksCreated: 1,
        accountChecks: [
          {
            providerId: "deezer",
            enabled: false,
            reason: "Deezer rejected the saved sign-in. Sign in again in Sources.",
          },
        ],
      },
    });
  });
  await page.goto("#/settings/setup");
  await page.getByRole("button", { name: /Review previous settings Optional/ }).click();
  const card = page.locator(".env-migration-card");
  await card.getByRole("button", { name: "Show what will be imported" }).click();
  // Plain groups: what comes over, what needs the person, what stays behind.
  const coming = card.getByRole("region", { name: "Will be imported" });
  await expect(coming.getByText("Your Jellyfin connection")).toBeVisible();
  await expect(coming.getByText("Deezer account")).toBeVisible();
  await expect(coming.getByText("1 playlist", { exact: true })).toBeVisible();
  await expect(coming.getByText(/Road Trip\. Each one syncs into the playlist you already have/)).toBeVisible();
  await expect(coming.getByText("1 setting", { exact: true })).toBeVisible();
  await expect(coming.getByText("2 kept or downloaded songs")).toBeVisible();
  await expect(
    card.getByRole("region", { name: "Needs you after the import" }).getByText(/SquidWTF is no longer available/),
  ).toBeVisible();
  const rest = card.getByRole("region", { name: "Not imported" });
  await expect(rest.getByText("1 setting stays where it is")).toBeVisible();
  await expect(rest.getByText("1 setting is no longer used")).toBeVisible();
  await expect(rest.getByText("1 setting was empty")).toBeVisible();
  await expect(page.getByText("must-never-display")).toHaveCount(0);
  await expect(card.getByText("DEEZER_ARL")).toHaveCount(0);
  expect(applied).toBe(false);
  await card.getByRole("button", { name: "Import", exact: true }).click();
  const done = card.getByRole("region", { name: "What was imported" });
  await expect(done.getByText("Deezer: left off")).toBeVisible();
  await expect(done.getByText(/first sync starts in about 15 minutes/)).toBeVisible();
  await expect(done.getByText("2 kept or downloaded songs")).toBeVisible();
  expect(applied).toBe(true);
});

test("The import step still says what was imported on a later visit", async ({ page }) => {
  await guideFixture(page);
  // Registered after the fixture, so it answers first: an import was applied and its result was kept.
  await page.route("**/api/admin/config/migration/status", route =>
    route.fulfill({
      json: {
        available: true,
        sourcePresent: true,
        completed: true,
        lastAppliedAt: "2026-11-30T15:43:23Z",
        lastResult: {
          settingsImported: 42,
          providerAccountsCreated: 2,
          playlistLinksCreated: 2,
          playlistLinksPaused: 1,
          schedulesCreated: 2,
          mediaFilesQueued: 0,
          mediaMoreThanOnePass: false,
          mediaNotices: [],
          source: "file",
          appliedAt: "2026-11-30T15:43:23Z",
          accountChecks: [
            {
              providerId: "deezer",
              enabled: false,
              code: "sign_in_rejected",
              reason: "Deezer rejected the saved sign-in; it has probably expired.",
            },
            { providerId: "spotify", enabled: true, code: "verified", reason: "Connection verified; account enabled." },
          ],
          playlistResults: [
            { name: "On Repeat", outcome: "linked", enabled: true },
            {
              name: "Road Trip",
              outcome: "linked_paused",
              enabled: false,
              reason: "Spotify playlist sync was off in version 2.",
            },
            {
              name: "Old Mix",
              outcome: "conflict_existing",
              enabled: false,
              reason: "Already linked, with its schedule.",
            },
          ],
        },
      },
    }),
  );
  await page.goto("#/settings/setup");
  await page.getByRole("button", { name: /Review previous settings Optional/ }).click();
  const done = page.locator(".env-migration-card").getByRole("region", { name: /What was imported on / });
  await expect(done.getByText("42 settings")).toBeVisible();
  await expect(done.getByText("Deezer: left off")).toBeVisible();
  await expect(done.getByText(/it has probably expired/)).toBeVisible();
  await expect(done.getByText("Spotify: switched on")).toBeVisible();
  await expect(done.getByText("1 playlist", { exact: true })).toBeVisible();
  await expect(done.getByText("Playlist “Road Trip”: paused")).toBeVisible();
  await expect(done.getByText(/Old Mix/)).toHaveCount(0);
  await expect(done.getByText(/first sync starts in about 15 minutes/)).toHaveCount(0);
});

test("Guide revision conflict preserves the step and supports reload", async ({ page }) => {
  await guideFixture(page);
  await page.route("**/api/admin/onboarding/step", route =>
    route.fulfill({ status: 409, json: { error: "Setup changed in another tab. Reload the guide and try again." } }),
  );
  await page.goto("#/settings/setup");
  await page.getByRole("button", { name: "Continue", exact: true }).click();
  await expect(page.getByRole("alert")).toContainText("another tab");
  await page.getByRole("button", { name: "Try again", exact: true }).click();
  await expect(page.getByRole("alert")).toHaveCount(0);
  await expect(page.getByRole("heading", { name: "Your media server", exact: true })).toBeVisible();
});

for (const width of [390, 1280])
  for (const theme of ["light", "dark"]) {
    test(`Access and copied-file recovery are usable ${width} ${theme}`, async ({ page }) => {
      await page.setViewportSize({ width, height: 844 });
      await page.addInitScript(theme => localStorage.setItem("allstarr.theme", theme), theme);
      await guideFixture(page, true);
      let queued = false;
      await page.route("**/api/admin/storage/files", route =>
        route.fulfill({
          json: {
            settings: {
              available: true,
              pending: queued,
              needsReview: !queued,
              files: 3,
              jobState: queued ? "Pending" : "Failed",
            },
            csrfToken: "storage-csrf",
          },
        }),
      );
      await page.route("**/api/admin/storage/files/verify", route => {
        expect(route.request().headers()["x-allstarr-csrf"]).toBe("storage-csrf");
        queued = true;
        return route.fulfill({ json: { message: "Saved-file verification is queued." } });
      });
      await page.route("**/api/admin/cache**", route =>
        route.fulfill({
          json: {
            categories: [],
            memory: { payloadBytes: 0, misses: 0 },
            media: { payloadBytes: 0, misses: 0, reclaimableBytes: 0 },
            metadata: { reclaimableBytes: 0 },
            activity: {},
            artworkLimits: { maximumEntryBytes: 0, maximumDecodedPixels: 0 },
            extensionStorage: { activeExtensions: 0, entryCount: 0, payloadBytes: 0, maximumBytes: 0 },
            unreferencedArtworkBytes: 0,
          },
        }),
      );
      let attempted = false;
      await page.route("**/api/admin/access/oidc", route => {
        if (route.request().method() === "GET")
          return route.fulfill({
            json: {
              settings: {
                enabled: true,
                authority: "https://issuer.invalid",
                clientId: "fixture",
                publicUrl: "https://allstarr.invalid",
                displayName: "Household sign-in",
                hasClientSecret: true,
                needsReview: false,
                revision: "revision-1",
              },
              csrfToken: "access-csrf",
            },
          });
        attempted = true;
        const body = route.request().postDataJSON();
        expect(body.expectedRevision).toBe("revision-1");
        expect(body.clientSecret).toBeNull();
        expect(route.request().headers()["x-allstarr-csrf"]).toBe("access-csrf");
        return route.fulfill({ status: 409, json: { error: "Access settings changed. Reload and try again." } });
      });
      await page.goto("#/settings/network");
      const access = page.getByRole("article", { name: "Single sign-on" });
      await expect(access.getByLabel("Client secret", { exact: true })).toHaveValue("");
      await expect(access.getByText(/Saved\. Leave blank/)).toBeVisible();
      await access.getByLabel("Sign-in button name", { exact: true }).fill("New sign-in");
      await access.getByLabel("Sign-in button name", { exact: true }).blur();
      await expect(page.getByRole("alertdialog")).toHaveCount(0);
      expect(attempted).toBe(false);
      await access.getByRole("button", { name: "Save and restart", exact: true }).click();
      await page.getByRole("alertdialog").getByRole("button", { name: "Save and restart", exact: true }).click();
      await expect(access.getByRole("alert")).toContainText("Reload and try again");
      expect(attempted).toBe(true);
      await page.getByRole("alertdialog").getByRole("button", { name: "Cancel", exact: true }).click();
      await access.getByRole("button", { name: "Try again", exact: true }).click();
      await expect(access.getByRole("alert")).toHaveCount(0);
      await page.goto("#/settings/storage");
      await page.getByText("Advanced: cache times, file checks and cleanup", { exact: true }).click();
      const files = page.getByRole("article", { name: "Saved-file verification" });
      await expect(files.getByRole("status")).toContainText("changed or went missing");
      await files.getByRole("button", { name: "Verify saved files" }).click();
      await expect(files.getByRole("button", { name: "Verify saved files" })).toBeDisabled();
      await expect(files.getByText(/Checking saved files/)).toBeVisible();
      expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true);
    });
  }

test("The setup guide asks whether to use the SpotiFLAC extension catalog and adds it when the administrator says yes", async ({
  page,
}) => {
  const address = "https://raw.githubusercontent.com/mornyeapp/Mornye-Extension/main/registry.json";
  await guideFixture(page, false, [
    ...guideSteps.map(step =>
      step.id === "sources"
        ? { ...step, explanation: "SquidWTF is no longer available. The built-in Monochrome source can't search." }
        : step,
    ),
    {
      id: "deployment",
      title: "Finish the upgrade",
      explanation: "Download a backup and keep your original folders.",
      required: false,
      href: "#/settings/backups",
    },
  ]);
  const registries: Array<Record<string, unknown>> = [];
  const installed: Array<Record<string, unknown>> = [];
  let posted: Record<string, unknown> | null = null;
  const item = (id: string, displayName: string) => ({
    id,
    displayName,
    version: "1.0.0",
    downloadUrl: `https://example.com/${id}.zip`,
    sha256: "a".repeat(64),
    registryId: "catalog-1",
  });
  await page.route("**/api/admin/extensions/**", async route => {
    const path = new URL(route.request().url()).pathname;
    if (path.endsWith("/extensions/registries") && route.request().method() === "POST") {
      posted = route.request().postDataJSON();
      registries.push({
        id: "catalog-1",
        name: posted!.name,
        registryUrl: posted!.registryUrl,
        enabled: true,
        revision: 1,
      });
      return route.fulfill({ json: registries[0] });
    }
    if (path.endsWith("/extensions/registries")) return route.fulfill({ json: registries });
    if (path.endsWith("/extensions/packages")) return route.fulfill({ json: installed });
    if (path.endsWith("/extensions/store"))
      return route.fulfill({
        json: {
          items: registries.length
            ? [
                item("amazon", "Amazon Music"),
                item("apple-music", "Apple Music"),
                item("soundcloud", "SoundCloud"),
                item("deezer", "Deezer"),
              ]
            : [],
          errors: [],
        },
      });
    return route.fulfill({ json: [] });
  });
  await page.goto("#/");
  const guide = page.getByRole("region", { name: "Set up Allstarr" });
  await guide.getByRole("button", { name: "Continue", exact: true }).click();
  await expect(guide.getByRole("heading", { name: "Review previous settings", exact: true })).toBeVisible();
  await guide.getByRole("button", { name: "Skip for now" }).click();
  await expect(guide.getByRole("heading", { name: "Choose your sources", exact: true })).toBeVisible();
  const hint = guide.getByRole("region", { name: "Use the SpotiFLAC extensions?" });
  // SquidWTF's shutdown is said once, by the step; the card doesn't repeat it.
  await expect(guide.getByText("SquidWTF is no longer available", { exact: false })).toBeVisible();
  await expect(hint).not.toContainText("SquidWTF");
  await hint.screenshot({ path: "test-results/catalog-offer.png" });
  await expect(hint.getByLabel("Catalog address", { exact: true })).toHaveValue(address);
  await expect(hint.getByRole("link", { name: "About these extensions" })).toHaveAttribute(
    "href",
    "https://github.com/mornyeapp/Mornye-Extension",
  );
  expect(posted).toBeNull();
  // "Yes" adds the catalog right away (Allstarr checks the address) and opens its list.
  await hint.getByRole("button", { name: "Yes, add this catalog" }).click();
  await expect
    .poll(() => posted)
    .toEqual({ name: "SpotiFLAC extensions (Mornye)", registryUrl: address, enabled: true });
  const dialog = page.getByRole("dialog");
  const list = dialog.getByRole("list", { name: "Available extensions" });
  // The ones that need no account of your own come first, in the order the card names them, and say so.
  await expect(list.locator(".extension-title strong")).toHaveText([
    "Deezer",
    "SoundCloud",
    "Amazon Music",
    "Apple Music",
  ]);
  await expect(list.getByRole("listitem").filter({ hasText: "Deezer" })).toContainText("No account needed");
  await expect(list.getByRole("listitem").filter({ hasText: "Amazon Music" })).not.toContainText("No account needed");
  await expect(hint.getByRole("region", { name: "Added to your sources" })).toHaveCount(0);
  // Deezer was turned on in the dialog; SoundCloud was downloaded but its review isn't done.
  const pkg = (extensionId: string, displayName: string, active: boolean, capabilities: string[]) => ({
    id: `${extensionId}-package`,
    registryId: "catalog-1",
    extensionId,
    displayName,
    version: "1.0.0",
    lifecycle: active ? "active" : "staged",
    state: active ? "active" : "reviewrequired",
    active,
    installed: active,
    permissionReviewRequired: !active,
    hasPermissions: true,
    capabilities,
    stagedAt: "2026-01-01T00:00:00Z",
    revision: 1,
  });
  installed.push(
    pkg("deezer", "Deezer", true, ["metadata", "streaming", "playlist"]),
    pkg("soundcloud", "SoundCloud", false, ["streaming"]),
  );
  await dialog.getByRole("button", { name: "Cancel" }).click();
  // Once added, the guide says so and offers to choose services instead.
  await expect(hint.getByText("Added", { exact: true })).toBeVisible();
  await expect(hint.getByRole("button", { name: "Choose services" })).toBeVisible();
  // It also says what turning extensions on added, and what comes next.
  const addedHere = hint.getByRole("region", { name: "Added to your sources" });
  const rows = addedHere.getByRole("listitem");
  await expect(rows).toHaveCount(2);
  await expect(rows.first()).toContainText("Deezer");
  await expect(rows.first()).toContainText("Adds search, song details, streaming and playlists.");
  await expect(rows.first()).toContainText("On");
  await expect(addedHere.getByRole("link", { name: "Open Deezer in Sources", exact: true })).toHaveAttribute(
    "href",
    "#/sources/services/deezer",
  );
  await expect(rows.last()).toContainText("SoundCloud");
  await expect(rows.last()).toContainText("Not on yet");
  await expect(addedHere).toContainText("You can choose which source Allstarr asks first in Settings, Music sources.");
  await hint.screenshot({ path: "test-results/catalog-offer-added.png" });
  // The one waiting for its review points to Sources, where its review and the switch to turn it on are.
  await expect(addedHere.getByRole("link", { name: "Review SoundCloud in Sources", exact: true })).toHaveAttribute(
    "href",
    "#/sources/services",
  );
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true);
});

test("Reviewing the last step finishes setup and returns Home", async ({ page }) => {
  const completeCalls: string[] = [];
  await guideFixture(
    page,
    true,
    guideSteps.filter(step => step.id === "backend-identity" || step.id === "sources"),
    { completeCalls, open: true },
  );
  await page.goto("#/settings/setup");
  const guide = page.getByRole("region", { name: "Set up Allstarr" });
  await guide
    .getByRole("button", { name: /Choose your sources/ })
    .first()
    .click();
  await guide.getByRole("button", { name: "Continue", exact: true }).click();
  await expect.poll(() => completeCalls.length).toBe(1);
  await expect(page).toHaveURL(/#\/$/);
  // Home doesn't ask to continue setup.
  await expect(page.getByRole("heading", { name: "Home", level: 1 })).toBeVisible();
  await expect(page.getByRole("region", { name: "Setup progress" })).toHaveCount(0);
});

test("After an automatic upgrade, Home shows the import until its result is looked at", async ({ page }) => {
  await guideFixture(page, true, guideSteps, {
    open: true,
    migration: { available: true, completed: true, sourcePresent: true, lastAppliedAt: "2026-12-17T10:00:00Z" },
    migrationStatus: {
      available: true,
      sourcePresent: true,
      completed: true,
      lastResult: {
        appliedAt: "2026-12-17T10:00:00Z",
        settingsImported: 37,
        accountChecks: [
          {
            providerId: "deezer",
            enabled: false,
            reason: "Deezer refused the saved sign-in. Sign in again under Sources › Accounts.",
          },
        ],
        playlistResults: [
          {
            name: "Road trip",
            enabled: false,
            outcome: "linked_paused",
            reason: "Spotify failed its check, so the playlist is paused.",
          },
        ],
      },
    },
  });
  await page.goto("#/");
  const banner = page.getByRole("region", { name: "Setup progress" });
  await expect(banner.getByRole("heading", { name: "Your Allstarr 2 settings were brought over" })).toBeVisible();
  await expect(banner).toContainText("Some accounts or playlists may be off until you sign in to them again.");
  // The automatic import may already mark its step reviewed, so the link names the step rather than the next pending one.
  await expect(banner.getByRole("link", { name: "See what was imported" })).toHaveAttribute(
    "href",
    "#/settings/setup?step=legacy-environment",
  );
  await banner.getByRole("link", { name: "See what was imported" }).click();
  const guide = page.getByRole("region", { name: "Set up Allstarr" });
  // The guide opens on the import's result, and nothing there says the import is still to come.
  await expect(guide.getByRole("heading", { name: "Review previous settings", exact: true })).toBeVisible();
  await expect(guide).toContainText("What came over from version 2 and what still needs you is listed below.");
  await expect(guide).not.toContainText("Nothing changes until you press Import");
  await expect(guide).toContainText("Deezer: left off");
  await expect(guide).toContainText("Playlist “Road trip”: paused");
  await expect(guide.getByRole("button", { name: "Look for anything missed" })).toBeVisible();
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true);
});

test("A later import keeps the first start's import and every account's result in view", async ({ page }) => {
  // On Subsonic the first start imports the household's settings and accounts; an administrator's import later adds
  // their own accounts. The step shows the later one in full, the earlier one in counts, and every account's latest check.
  await guideFixture(page, true, guideSteps, {
    open: true,
    migration: { available: true, completed: true, sourcePresent: true, lastAppliedAt: "2026-12-18T09:00:00Z" },
    migrationStatus: {
      available: true,
      sourcePresent: true,
      completed: true,
      lastResult: {
        appliedAt: "2026-12-18T09:00:00Z",
        settingsImported: 0,
        providerAccountsCreated: 2,
        accountChecks: [
          { providerId: "lastfm", enabled: true, reason: "Signed in." },
          { providerId: "listenbrainz", enabled: true, reason: "Signed in." },
        ],
      },
      accountChecks: [
        { providerId: "lastfm", enabled: true, reason: "Signed in." },
        { providerId: "listenbrainz", enabled: true, reason: "Signed in." },
        {
          providerId: "deezer",
          enabled: false,
          reason: "Deezer refused the saved sign-in. Sign in again under Sources › Accounts.",
        },
      ],
      earlierImports: [
        {
          appliedAt: "2026-12-17T10:00:00Z",
          automatic: true,
          settingsImported: 30,
          providerAccountsCreated: 2,
          playlistLinksCreated: 0,
        },
      ],
    },
  });
  await page.goto("#/settings/setup?step=legacy-environment");
  const guide = page.getByRole("region", { name: "Set up Allstarr" });
  await expect(guide).toContainText(": switched on");
  await expect(guide).toContainText("Deezer: left off");
  await expect(guide).toContainText(/Earlier, on (December 17|17 December): 30 settings, 2 accounts/);
  await expect(guide).toContainText("Imported by itself when version 3 first started.");
});

test("A Subsonic library waiting for access says so on Home and in the first step", async ({ page }) => {
  await guideFixture(page, true, guideSteps, {
    open: true,
    libraryIndex: {
      state: "waiting_for_subsonic_access",
      reason: "subsonic_access_not_granted",
      message: "Allstarr needs one listener to allow Subsonic access before it can read the library.",
      action: { kind: "grant_subsonic_access", href: "#/sources/accounts" },
    },
  });
  await page.goto("#/");
  const notice = page.getByRole("region", { name: "Library index" });
  await expect(notice.getByRole("heading", { name: "Your Subsonic library isn't indexed yet" })).toBeVisible();
  await expect(notice).toContainText(
    "Allstarr needs one listener to allow Subsonic access before it can read the library.",
  );
  await expect(notice.getByRole("link", { name: "Allow Subsonic access" })).toHaveAttribute(
    "href",
    "#/sources/accounts",
  );
  await page.goto("#/settings/setup?step=backend-identity");
  const guide = page.getByRole("region", { name: "Set up Allstarr" });
  await expect(guide.getByRole("heading", { name: "Your media server", exact: true })).toBeVisible();
  await expect(guide.getByRole("link", { name: "Allow Subsonic access" })).toBeVisible();
});

test("The import report link opens the import step, and reviewing it marks the automatic import as looked at", async ({
  page,
}) => {
  const acknowledged: string[] = [];
  await guideFixture(page, true, guideSteps, {
    open: true,
    acknowledged,
    migration: {
      available: true,
      completed: true,
      sourcePresent: true,
      needsReview: true,
      lastResult: { importId: "import-1", automatic: true },
    },
    migrationStatus: {
      available: true,
      sourcePresent: true,
      completed: true,
      lastResult: { appliedAt: "2026-12-17T10:00:00Z", settingsImported: 30 },
    },
  });
  await page.goto("#/settings/setup?step=legacy-environment");
  const guide = page.getByRole("region", { name: "Set up Allstarr" });
  await expect(guide.getByRole("heading", { name: "Review previous settings", exact: true })).toBeVisible();
  await guide.getByRole("button", { name: "Continue", exact: true }).click();
  await expect.poll(() => acknowledged).toEqual(["import-1"]);
});

test("A Subsonic upgrade lists what waits for an administrator, and the last step lists what's left", async ({
  page,
}) => {
  await guideFixture(
    page,
    true,
    [
      ...guideSteps,
      {
        id: "deployment",
        title: "Finish the upgrade",
        explanation: "Download a backup and keep your original folders.",
        required: false,
        href: "#/settings/backups",
      },
    ],
    {
      open: true,
      migration: { available: true, completed: true, sourcePresent: true },
      migrationStatus: {
        available: true,
        sourcePresent: true,
        completed: true,
        waitingForAdministrator: [
          { part: "personal_accounts", reason: "administrator_unknown", count: 2, items: ["lastfm", "listenbrainz"] },
          { part: "kept_files", reason: "administrator_unknown", count: 2 },
        ],
        lastResult: {
          appliedAt: "2026-12-17T10:00:00Z",
          settingsImported: 30,
          accountChecks: [
            { providerId: "deezer", enabled: false, reason: "Deezer refused the saved sign-in." },
            { providerId: "spotify", enabled: true, reason: "Working." },
          ],
          playlistResults: [
            { name: "Road trip", enabled: false, outcome: "linked_paused", reason: "Spotify failed its check." },
          ],
        },
      },
    },
  );
  await page.goto("#/settings/setup?step=legacy-environment");
  const guide = page.getByRole("region", { name: "Set up Allstarr" });
  const waiting = guide.getByRole("region", { name: "Waiting for you" });
  await expect(waiting).toContainText("2 personal accounts");
  await expect(waiting).toContainText("Last.fm, ListenBrainz");
  await expect(waiting).toContainText("2 kept or downloaded songs");
  await expect(waiting.getByRole("button", { name: "Import them now" })).toBeVisible();
  await page.goto("about:blank");
  await page.goto("/#/settings/setup?step=deployment");
  const checklist = page.getByRole("region", { name: "What's left of the upgrade" });
  await expect(checklist.getByRole("link", { name: /1 imported account is off/ })).toHaveAttribute(
    "href",
    "#/sources/accounts",
  );
  await expect(checklist.getByRole("link", { name: /1 playlist is paused/ })).toHaveAttribute(
    "href",
    "#/library/playlists",
  );
  await expect(checklist.getByRole("link", { name: /4 items wait for you/ })).toHaveAttribute(
    "href",
    "#/settings/setup?step=legacy-environment",
  );
  await expect(checklist.getByRole("link", { name: /Download a backup/ })).toBeVisible();
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true);
});

test("A step already reviewed offers continuing or undoing, and a finished guide no longer offers to finish", async ({
  page,
}) => {
  await guideFixture(page, true);
  await page.goto("#/settings/setup");
  const guide = page.getByRole("region", { name: "Set up Allstarr" });
  await guide
    .getByRole("button", { name: /Your media server/ })
    .first()
    .click();
  await expect(guide.getByRole("heading", { name: "Your media server", exact: true })).toBeVisible();
  await expect(guide.getByRole("button", { name: "Continue", exact: true })).toBeVisible();
  await expect(guide.getByRole("button", { name: "Skip for now" })).toHaveCount(0);
  await expect(guide.getByRole("button", { name: "Finish setup", exact: true })).toHaveCount(0);
  // The page status says the setup is finished, so the guide doesn't repeat it.
  await expect(page.locator(".setup-progress")).toHaveText("Setup finished");
  await expect(guide).not.toContainText("Setup is finished");
});

test("The Subsonic index notice shows above whichever step is open", async ({ page }) => {
  await guideFixture(page, true, guideSteps, {
    open: true,
    libraryIndex: {
      state: "waiting_for_subsonic_access",
      message: "Allow Subsonic access so Allstarr can read the library.",
      action: { kind: "subsonic-access", href: "#/sources/accounts" },
    },
  });
  await page.goto("#/settings/setup?step=sources");
  const guide = page.getByRole("region", { name: "Set up Allstarr" });
  await expect(guide.getByRole("heading", { name: "Choose your sources", exact: true })).toBeVisible();
  await expect(guide.getByRole("status").filter({ hasText: "Your Subsonic library isn't indexed yet." })).toBeVisible();
  await expect(guide.getByRole("link", { name: "Allow Subsonic access" })).toHaveAttribute(
    "href",
    "#/sources/accounts",
  );
});

test("After an upgrade, steps name the playlists and accounts the import left off", async ({ page }) => {
  await guideFixture(
    page,
    true,
    [
      ...guideSteps,
      {
        id: "playlists",
        title: "Review playlists",
        explanation: "Check each playlist.",
        required: false,
        href: "#/library/playlists",
      },
    ],
    {
      open: true,
      migration: { available: true, completed: true, sourcePresent: true },
      migrationStatus: {
        available: true,
        completed: true,
        lastResult: {
          accountChecks: [
            { providerId: "deezer", enabled: false, reason: "Deezer refused the saved sign-in." },
            { providerId: "lastfm", enabled: false, reason: "Last.fm refused the saved sign-in." },
            { providerId: "spotify", enabled: true, reason: "Verified." },
          ],
        },
      },
    },
  );
  await page.route("**/api/admin/playlist-links", route =>
    route.fulfill({
      json: {
        playlistLinks: [
          { id: "a", name: "Road trip", enabled: false },
          { id: "b", name: "On repeat", enabled: true },
          { id: "c", name: "Old mix", enabled: false },
        ],
      },
    }),
  );
  await page.goto("#/settings/setup?step=sources");
  const guide = page.getByRole("region", { name: "Set up Allstarr" });
  await expect(guide.getByRole("status").filter({ hasText: "Deezer was left off after the import." })).toBeVisible();
  await expect(guide).not.toContainText("Last.fm was left off");
  await guide
    .getByRole("button", { name: /Review playlists/ })
    .first()
    .click();
  await expect(
    guide.getByRole("status").filter({ hasText: "2 playlists are paused: Road trip and Old mix." }),
  ).toBeVisible();
});

test("Setup opens by itself once, from Home, and a reload stays on the page it was on", async ({ page }) => {
  await guideFixture(page);
  await page.goto("/#/settings/people");
  await page.waitForLoadState("networkidle");
  await expect(page).toHaveURL(/#\/settings\/people$/);
  // Each visit is a fresh page load in the same tab, as a reload or a bookmark would be.
  await page.goto("about:blank");
  await page.goto("/#/");
  await expect(page).toHaveURL(/#\/settings\/setup$/);
  await page.goto("about:blank");
  await page.goto("/#/");
  await page.waitForLoadState("networkidle");
  await expect(page).toHaveURL(/#\/$/);
});
