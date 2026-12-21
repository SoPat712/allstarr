import { mkdir } from "node:fs/promises";
import { expect, test, type Page, type Route } from "@playwright/test";
import { chooseOption, clickWhenStable } from "./app-api-mocks";
import { expectContainedMobileGeometry } from "./mobile-geometry";

const listenerId = "11111111-1111-4111-8111-111111111111";
const reportId = "22222222-2222-4222-8222-222222222222";
const snapshotId = "33333333-3333-4333-8333-333333333333";
const captured = {
  schemaVersion: 1,
  capturedAt: "2026-10-25T03:00:00Z",
  subjectUserId: listenerId,
  subjectName: "Listener",
  song: {
    itemId: "ext-deezer-song-fixture",
    externalSnapshotId: snapshotId,
    canonicalRecordingId: null,
    libraryTrackId: null,
    title: "A track with a long title for the phone layout",
    artist: "Fixture artist",
    album: null,
    durationMilliseconds: 180000,
    catalogProviderId: "deezer",
  },
  match: {
    decisionId: null,
    state: "accepted",
    decisionVersion: 1,
    confidence: 0.95,
    authorityScope: "automatic",
    reasonCodes: [],
  },
  playback: {
    providerId: "deezer",
    sourceConfirmed: true,
    providerAccountId: null,
    accountRevision: null,
    openedAt: "2026-10-25T02:59:00Z",
    observedAt: "2026-10-25T03:00:00Z",
    cached: false,
    seekRung: "buffered",
    selectionReason: "preference-balanced-fast",
    positionTicks: 10000000,
    clientName: "Feishin",
  },
  checks: [],
};

async function reply(route: Route, value: unknown, status = 200) {
  return route.fulfill({ status, contentType: "application/json", body: JSON.stringify(value) });
}

async function mockSupport(page: Page, administrator = false, backend = "Jellyfin") {
  const state = {
    url: "http://music.test:5274" as string | null,
    contextFailure: false,
    createFailure: false,
    conflict: false,
    createContextFailure: false,
    createGate: null as Promise<void> | null,
    reportReads: [] as Array<string | null>,
    creates: [] as Array<Record<string, unknown>>,
    previews: [] as unknown[],
    updates: [] as Array<Record<string, unknown>>,
    status: "new",
    revision: 1,
    note: "No sound after seeking.",
    paged: false,
    matchScope: "automatic",
    matchState: "accepted",
    settingsWrites: [] as Array<Record<string, string>>,
    native: false,
  };
  const summary = () => ({
    id: reportId,
    kind: "seek",
    status: state.status,
    notePreview: "No sound after seeking.",
    reporterName: "Listener",
    subjectName: "Listener",
    songTitle: captured.song.title,
    artist: captured.song.artist,
    providerId: state.native ? backend.toLowerCase() : "deezer",
    clientName: state.native ? null : "Feishin",
    createdAt: captured.capturedAt,
    updatedAt: captured.capturedAt,
    revision: state.revision,
  });
  await page.route("**/api/admin/**", async route => {
    const request = route.request();
    const url = new URL(request.url());
    const path = url.pathname;
    if (path === "/api/admin/auth/me")
      return reply(route, {
        authenticated: true,
        backend,
        user: { id: "listener", allstarrUserId: listenerId, name: "Listener", isAdministrator: administrator },
      });
    if (path === "/api/admin/auth/oidc/status") return reply(route, { enabled: false });
    if (path === "/api/admin/onboarding/status")
      return reply(route, {
        completed: true,
        setupOpen: false,
        shouldRedirectToSetup: false,
        schemaVersion: "onboarding-v1",
        completedSteps: [],
        completionSource: "setup-guide",
        revision: 1,
        recoveryNotices: [],
        migration: { available: false, completed: false, firstRun: false },
      });
    if (path === "/api/admin/ui/schema")
      return reply(route, {
        configSections: [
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
        providers: [{ id: "deezer", name: "Deezer" }],
        priorityGroups: [],
        settings: [],
      });
    if (path === "/api/admin/access/oidc")
      return reply(route, {
        csrfToken: "fixture",
        settings: {
          enabled: false,
          authority: "",
          clientId: "",
          publicUrl: "",
          displayName: "Single sign-on",
          revision: 1,
        },
      });
    if (path === "/api/admin/config") {
      if (request.method() === "POST") {
        const updates = request.postDataJSON().updates as Record<string, string>;
        state.settingsWrites.push(updates);
        state.url = updates.PUBLIC_LISTENER_URL || null;
        return reply(route, { updatedKeys: ["PUBLIC_LISTENER_URL"], requiresRestart: false });
      }
      return reply(route, { operatorSettings: { "Gateway:PublicListenerUrl": state.url ?? "" } });
    }
    // The listener's connect card sits at the end of their listening settings, so those need to load.
    if (path === "/api/admin/preferences") {
      const values = {
        explicitFilter: "All",
        showExternalLabel: true,
        showExplicitLabel: true,
        playbackStart: "Balanced",
        lyricsOrder: "backend,kept,lrclib",
        qualityLimit: null,
      };
      return reply(route, {
        values,
        householdDefaults: values,
        householdQuality: "CdLossless",
        revision: "preferences-1",
        usesHouseholdDefaults: true,
        cleanOnlyLocked: false,
      });
    }
    if (path === "/api/admin/preferences/libraries") return reply(route, { selected: null, available: [] });
    if (path === "/api/admin/ui/listener-context")
      return reply(route, {
        backend,
        username: "Listener",
        musicClientUrl: state.url,
        addressSource: state.url ? "configured" : "unconfigured",
      });
    if (path === "/api/admin/problem-reports/context") {
      const selector = request.postDataJSON();
      state.previews.push(selector);
      if (state.contextFailure)
        return reply(
          route,
          { code: "report_subject_unavailable", error: "Song details are no longer available." },
          404,
        );
      return reply(
        route,
        selector
          ? {
              ...captured,
              song: {
                ...captured.song,
                itemId: state.native ? "native-fixture" : captured.song.itemId,
                externalSnapshotId: state.native ? null : snapshotId,
                catalogProviderId: state.native ? backend.toLowerCase() : "deezer",
              },
              match: state.native
                ? null
                : { ...captured.match, authorityScope: state.matchScope, state: state.matchState },
              ...(!selector.playback ? { subjectUserId: null, subjectName: null, playback: null } : {}),
            }
          : { ...captured, subjectUserId: null, subjectName: null, song: null, match: null, playback: null },
      );
    }
    if (path === "/api/admin/problem-reports" && request.method() === "POST") {
      const input = request.postDataJSON() as Record<string, unknown>;
      state.creates.push(input);
      if (state.createGate) await state.createGate;
      if (state.createContextFailure)
        return reply(
          route,
          { code: "report_subject_unavailable", error: "Song details are no longer available." },
          404,
        );
      if (state.createFailure)
        return reply(route, { code: "report_unavailable", error: "The report could not be saved. Try again." }, 503);
      return reply(route, { id: reportId, status: "new", createdAt: captured.capturedAt, replayed: false }, 201);
    }
    if (path === "/api/admin/problem-reports") {
      const filter = url.searchParams.get("status");
      state.reportReads.push(filter);
      if (filter === "all")
        return reply(route, { code: "report_invalid", error: "The problem report is invalid." }, 400);
      const more = url.searchParams.get("cursor");
      return reply(route, {
        items:
          !filter || filter === state.status
            ? [
                summary(),
                ...(more
                  ? [{ ...summary(), id: "44444444-4444-4444-8444-444444444444", songTitle: "Another reported song" }]
                  : []),
              ]
            : [],
        nextCursor: state.paged && !more ? "next-report-page" : null,
      });
    }
    if (path === `/api/admin/problem-reports/${reportId}`)
      return reply(route, { ...summary(), note: state.note, context: captured });
    if (path === `/api/admin/problem-reports/${reportId}/status`) {
      expect(request.method()).toBe("PATCH");
      const input = request.postDataJSON() as Record<string, unknown>;
      state.updates.push(input);
      if (state.conflict)
        return reply(route, { code: "report_changed", error: "This report changed. Reload it before saving." }, 409);
      state.status = String(input.status);
      state.revision++;
      return reply(route, {
        id: reportId,
        status: state.status,
        revision: state.revision,
        updatedAt: captured.capturedAt,
      });
    }
    if (path === "/api/admin/updates/stream")
      return route.fulfill({ contentType: "text/event-stream", body: ": fixture\n\n" });
    if (path.startsWith("/api/admin/activity")) return reply(route, { items: [], nextCursor: null });
    return reply(route, {});
  });
  return state;
}

test("Subsonic listeners can enter an unconfigured address for themselves", async ({ page }) => {
  const state = await mockSupport(page, false, "Subsonic");
  state.url = null;
  await page.goto("/#/settings/listening");
  const card = page.getByRole("region", { name: "Connect a music app", exact: true });
  await expect(card).toContainText("Add a Subsonic server in your music app");
  await expect(card.getByText("No address has been set for music apps.", { exact: false })).toBeVisible();
  await expect(card.getByRole("link", { name: "Open web player", exact: true })).toHaveCount(0);
  await expect(card.getByRole("button", { name: "Open web player", exact: true })).toHaveCount(0);
  const address = card.getByLabel("Server address", { exact: true });
  await expect(address).toHaveValue("");
  await expect(card.getByRole("button", { name: "Copy server address" })).toBeDisabled();
  await address.fill("http://music.test:5274/gateway");
  await expect(card.getByRole("button", { name: "Copy server address" })).toBeEnabled();
  expect(state.url).toBeNull();
});

for (const backend of ["Jellyfin", "Subsonic"]) {
  test(`native ${backend} report sources have a name without a provider registration`, async ({ page }) => {
    const state = await mockSupport(page, true, backend);
    state.native = true;
    await page.goto("/#/report?item=native-fixture");
    const context = page.getByRole("article", { name: "Included report details" });
    await expect(
      context.getByText(backend === "Jellyfin" ? "Jellyfin" : "Subsonic / OpenSubsonic", { exact: true }),
    ).toBeVisible();
    await page.goto("/#/activity?view=reports");
    await expect(page.getByRole("article", { name: "Report list" })).toContainText(backend);
  });
}

test("the connect card rejects private URL fields and offers copy selection when clipboard access is unavailable", async ({
  page,
}) => {
  await page.addInitScript(() =>
    Object.defineProperty(navigator, "clipboard", { value: undefined, configurable: true }),
  );
  const state = await mockSupport(page);
  state.url = null;
  await page.goto("/#/settings/listening");
  const card = page.getByRole("region", { name: "Connect a music app", exact: true });
  const address = card.getByLabel("Server address", { exact: true });
  await address.fill("https://listener:private@music.test/?api_key=private");
  await expect(card.getByRole("button", { name: "Copy server address" })).toBeDisabled();
  await expect(card.getByRole("button", { name: "Open web player", exact: true })).toBeDisabled();
  await address.fill("https://music.test/gateway%0a");
  await expect(card.getByRole("button", { name: "Copy server address" })).toBeDisabled();
  await address.fill("http://music.test:5274/gateway");
  await expect(card.getByRole("link", { name: "Open web player", exact: true })).toHaveAttribute(
    "href",
    "http://music.test:5274/gateway/web/",
  );
  await card.getByRole("button", { name: "Copy server address" }).click();
  await expect(address).toBeFocused();
  expect(await address.evaluate(input => (input as HTMLInputElement).selectionEnd)).toBe(
    "http://music.test:5274/gateway".length,
  );
});

test("Settings → Apps says so when the app connection details fail, and Try again loads them", async ({ page }) => {
  await mockSupport(page, true);
  let fail = true;
  await page.route("**/api/admin/ui/listener-context", route =>
    fail ? route.fulfill({ status: 502, json: { error: "upstream_unavailable" } }) : route.fallback(),
  );
  await page.goto("/#/settings/apps");
  const error = page.getByRole("alert", { name: "Connect a music app", exact: true });
  await expect(error).toContainText("Couldn't load the app connection details.");
  await expect(error).not.toContainText("upstream_unavailable");
  fail = false;
  await error.getByRole("button", { name: "Try again", exact: true }).click();
  await expect(page.getByRole("region", { name: "Connect a music app", exact: true })).toBeVisible();
  await expect(error).toHaveCount(0);
});

test("the administrator address field loads its durable value and updates the connect card without restart", async ({
  page,
}, testInfo) => {
  const state = await mockSupport(page, true);
  await page.goto("/#/settings/apps");
  const form = page.getByRole("form", { name: "Connecting settings", exact: true });
  const address = form.getByRole("textbox", { name: "Music-client address", exact: true });
  await expect(address).toHaveValue("http://music.test:5274");
  await address.fill("https://music.test/gateway");
  await address.blur();
  await expect.poll(() => state.settingsWrites.length).toBe(1);
  expect(state.settingsWrites[0]).toEqual({ PUBLIC_LISTENER_URL: "https://music.test/gateway" });
  await expect(address).toHaveValue("https://music.test/gateway");
  // The card below the setting is what people copy: it follows the saved address and can't be typed in here.
  const card = page.getByRole("region", { name: "Connect a music app", exact: true });
  await expect(card.getByLabel("Server address", { exact: true })).toHaveValue("https://music.test/gateway");
  await expect(card.getByLabel("Server address", { exact: true })).toHaveAttribute("readonly", "");
  await expect(card.getByLabel("Username", { exact: true })).toHaveValue("Listener");
  await page.evaluate(() => (document.activeElement as HTMLElement)?.blur());
  await page.screenshot({ path: testInfo.outputPath("connect-card-apps.png"), fullPage: true });
  // The page this replaced still opens somewhere useful.
  await page.goto("/#/connect");
  await expect(card).toBeVisible();
  await expect(page.getByRole("form", { name: "Connecting settings", exact: true })).toBeVisible();
});

test("a song report posts only server selectors and saves once while a request is pending", async ({ page }) => {
  const state = await mockSupport(page);
  let release!: () => void;
  state.createGate = new Promise<void>(resolve => (release = resolve));
  await page.goto(
    `/#/report?item=ext-deezer-song-fixture&user=${listenerId}&device=fixture-device&title=Untrusted&source=untrusted&from=%2Flibrary%2Fplaylists`,
  );
  await expect(page.getByText("Playing from", { exact: true })).toBeVisible();
  await expect(page.getByText("Feishin", { exact: true })).toBeVisible();
  await expect(page.getByText("Untrusted", { exact: true })).toHaveCount(0);
  const send = page.getByRole("button", { name: "Send report", exact: true });
  await expect(send).toBeDisabled();
  await page.getByLabel("What's wrong?", { exact: true }).fill(" No sound after seeking. ");
  await send.click();
  await expect.poll(() => state.creates.length).toBe(1);
  await expect(page.getByRole("button", { name: "Saving…" })).toBeDisabled();
  expect(state.creates[0]).toEqual({
    requestId: expect.any(String),
    kind: "other",
    note: "No sound after seeking.",
    selector: {
      itemId: "ext-deezer-song-fixture",
      playback: { subjectUserId: listenerId, deviceId: "fixture-device" },
    },
  });
  expect(Object.keys(state.creates[0])).toEqual(["requestId", "kind", "note", "selector"]);
  release();
  await expect(page.getByRole("heading", { name: "Report saved", level: 2 })).toBeVisible();
  await expect(page.getByRole("link", { name: "Back to music" })).toHaveAttribute("href", "#/library/playlists");
  await expect(page.getByRole("button", { name: "Send report" })).toHaveCount(0);
  expect(state.creates).toHaveLength(1);
});

test("failed report retries preserve the note and request identity, while an edited note gets a new identity", async ({
  page,
}) => {
  const state = await mockSupport(page);
  state.createFailure = true;
  await page.goto("/#/report");
  const note = page.getByLabel("What's wrong?", { exact: true });
  await note.fill("Playback stopped.");
  const send = page.getByRole("button", { name: "Send report", exact: true });
  await send.click();
  await expect(page.getByRole("alert")).toContainText("The report could not be saved.");
  await expect(note).toHaveValue("Playback stopped.");
  await send.click();
  await expect.poll(() => state.creates.length).toBe(2);
  await expect(send).toBeEnabled();
  expect(state.creates[1].requestId).toBe(state.creates[0].requestId);
  await note.fill("Playback stopped after a seek.");
  state.createFailure = false;
  await send.click();
  await expect(page.getByRole("heading", { name: "Report saved", level: 2 })).toBeVisible();
  expect(state.creates[2].requestId).not.toBe(state.creates[0].requestId);
  expect(state.creates.every(input => !("selector" in input))).toBe(true);
});

test("expired playback context keeps the note until the listener explicitly drops those details", async ({ page }) => {
  const state = await mockSupport(page);
  await page.goto(`/#/report?item=ext-deezer-song-fixture&user=${listenerId}&device=fixture-device`);
  await expect(page.getByText("Playing from", { exact: true })).toBeVisible();
  const note = page.getByLabel("What's wrong?", { exact: true });
  await note.fill("The song stopped in Feishin.");
  state.createContextFailure = true;
  await page.getByRole("button", { name: "Send report", exact: true }).click();
  await expect(page.getByRole("button", { name: "Continue without playback details" })).toBeVisible();
  await expect(note).toHaveValue("The song stopped in Feishin.");
  await expect(page.getByRole("button", { name: "Send report", exact: true })).toBeDisabled();
  state.createContextFailure = false;
  await page.getByRole("button", { name: "Continue without playback details" }).click();
  await expect(page.getByText("Where the song came from", { exact: true })).toBeVisible();
  await expect(page.getByText("Not captured", { exact: true })).toBeVisible();
  await expect(note).toHaveValue("The song stopped in Feishin.");
  await page.getByRole("button", { name: "Send report", exact: true }).click();
  await expect(page.getByRole("heading", { name: "Report saved", level: 2 })).toBeVisible();
  expect(state.creates[1].selector).toEqual({ itemId: "ext-deezer-song-fixture" });
});

test("an incomplete report link allows a general report without losing a typed note", async ({ page }) => {
  const state = await mockSupport(page);
  await page.goto(`/#/report?item=ext-deezer-song-fixture&snapshot=${snapshotId}`);
  await expect(page.getByRole("alert")).toContainText("incomplete song details");
  await page.getByLabel("What's wrong?", { exact: true }).fill("I need help connecting my app.");
  await page.getByRole("button", { name: "Continue without song details" }).click();
  await expect(page.getByRole("alert")).toHaveCount(0);
  await expect(page.getByRole("article", { name: "Included report details" })).toHaveCount(0);
  await page.getByRole("button", { name: "Send report", exact: true }).click();
  await expect(page.getByRole("heading", { name: "Report saved", level: 2 })).toBeVisible();
  expect(state.creates[0]).not.toHaveProperty("selector");
  expect(state.creates[0].note).toBe("I need help connecting my app.");
});

test("listener activity never opens or requests the administrator report inbox", async ({ page }) => {
  const state = await mockSupport(page);
  await page.goto(`/#/activity?view=reports&report=${reportId}`);
  await expect(page.getByRole("tab", { name: "Events", exact: true })).toHaveAttribute("aria-selected", "true");
  await expect(page.getByRole("tab", { name: "Reports", exact: true })).toHaveCount(0);
  expect(state.reportReads).toEqual([]);
});

test("administrator inbox opens without changing status and protects a stale edit", async ({ page }) => {
  const state = await mockSupport(page, true);
  await page.goto("/#/activity");
  await expect(page.getByRole("tab", { name: "Reports", exact: true })).toBeVisible();
  expect(state.reportReads).toEqual([]);
  await page.getByRole("tab", { name: "Reports", exact: true }).click();
  await page.getByRole("button", { name: /^Open report for/ }).click();
  await expect(page.getByRole("article", { name: "Report note" })).toBeVisible();
  expect(state.updates).toEqual([]);
  const status = page.getByRole("button", { name: "Report status", exact: true });
  // The status saves as soon as it changes; there is no separate Save button or note about opening reports.
  await expect(page.getByRole("button", { name: "Save status" })).toHaveCount(0);
  await expect(page.locator("[data-side-panel]")).not.toContainText("Opening a report leaves its status unchanged.");
  state.conflict = true;
  state.status = "fixed";
  state.revision = 2;
  await status.click();
  await chooseOption(page, "Seen");
  await expect(page.getByRole("alert")).toContainText("This report changed.");
  await expect(status).toBeDisabled();
  expect(state.updates[0]).toEqual({ status: "seen", expectedRevision: 1 });
  await page.getByRole("button", { name: "Try again", exact: true }).click();
  await expect(status).toContainText("Fixed");
  state.conflict = false;
  await status.click();
  await chooseOption(page, "Seen");
  await expect(page.getByRole("article", { name: "Report note" }).getByRole("status")).toHaveText(
    "Report marked seen.",
  );
  expect(state.updates[1]).toEqual({ status: "seen", expectedRevision: 2 });
  await page.locator("[data-side-panel]").getByRole("button", { name: "Close", exact: true }).click();
  await page.getByRole("radiogroup", { name: "Report status" }).getByRole("radio", { name: /^All/ }).click();
  await expect(page.getByRole("button", { name: /^Open report for/ })).toBeVisible();
  expect(state.reportReads.at(-1)).toBeNull();
  const reports = page.getByRole("tab", { name: "Reports", exact: true });
  await reports.focus();
  await page.keyboard.press("Home");
  await expect(page.getByRole("tab", { name: "Events", exact: true })).toBeFocused();
  await page.keyboard.press("End");
  await expect(reports).toBeFocused();
  await expect(reports).toHaveAttribute("aria-selected", "true");
});

test("inbox paging sends the cursor and keeps existing reports without duplicate rows", async ({ page }) => {
  const state = await mockSupport(page, true);
  state.paged = true;
  await page.goto("/#/activity?view=reports");
  const list = page.getByRole("article", { name: "Report list", exact: true });
  await expect(list.getByRole("button", { name: /^Open report for/ })).toHaveCount(1);
  await page.getByRole("button", { name: "Show more", exact: true }).click();
  await expect(list.getByRole("button", { name: /^Open report for/ })).toHaveCount(2);
  await expect(list).toContainText("Another reported song");
  await expect(page.getByRole("button", { name: "Show more", exact: true })).toHaveCount(0);
});

test("a personal saved pin does not present the automatic match score as its confidence", async ({ page }) => {
  const state = await mockSupport(page);
  state.matchScope = "personal";
  state.matchState = "pinned";
  await page.goto(`/#/report?snapshot=${snapshotId}`);
  const context = page.getByRole("article", { name: "Included report details" });
  await expect(context).toContainText("Personal choice");
  await expect(context.getByText("Pinned", { exact: true })).toBeVisible();
  await expect(context).not.toContainText("95%");
  await expect(context).not.toContainText("version 1");
});

for (const width of [390, 1280])
  for (const theme of ["light", "dark"] as const) {
    test(`Report details and inbox fit ${width}px ${theme}`, async ({ page }, testInfo) => {
      await page.setViewportSize({ width, height: 900 });
      await page.emulateMedia({ colorScheme: theme, reducedMotion: "reduce" });
      const state = await mockSupport(page, true);
      await page.goto(`/#/report?snapshot=${snapshotId}`);
      await expect(page.getByText("Where the song came from", { exact: true })).toBeVisible();
      // An administrator reads reports themselves, so the page points to where they appear.
      await expect(page.getByText("Reports appear in Activity → Reports.", { exact: true })).toBeVisible();
      await expect(page.getByText(/your administrator/)).toHaveCount(0);
      await page
        .getByLabel("What's wrong?", { exact: true })
        .fill("The displayed song differs from the recording. ".repeat(20));
      await page.getByText("Included diagnostics", { exact: true }).click();
      if (width === 390) await expectContainedMobileGeometry(page);
      await page.evaluate(() => {
        (document.activeElement as HTMLElement)?.blur();
        window.scrollTo(0, 0);
      });
      await page.screenshot({ path: testInfo.outputPath(`report-${width}-${theme}.png`), fullPage: true });
      state.note = "The displayed song differs from the recording. ".repeat(20) + "A".repeat(220);
      await page.goto(`/#/activity?view=reports&report=${reportId}`);
      await expect(page.getByRole("article", { name: "Report note" })).toBeVisible();
      await page.getByText("Included diagnostics", { exact: true }).click();
      if (width === 390) await expectContainedMobileGeometry(page);
      await page.evaluate(() => {
        (document.activeElement as HTMLElement)?.blur();
        window.scrollTo(0, 0);
      });
      await page.screenshot({ path: testInfo.outputPath(`inbox-${width}-${theme}.png`), fullPage: true });
    });
  }

for (const width of [390, 1280])
  for (const theme of ["light", "dark"] as const) {
    test(`A listener's settings show what a music app needs at ${width}px ${theme}`, async ({ page }, testInfo) => {
      await page.setViewportSize({ width, height: 900 });
      await page.emulateMedia({ colorScheme: theme, reducedMotion: "reduce" });
      await mockSupport(page);
      // The address of the page this card replaced opens the listener's own settings.
      await page.goto("/#/getting-started");
      const card = page.getByRole("region", { name: "Connect a music app", exact: true });
      await expect(card).toContainText("Add a Jellyfin server in your music app");
      await expect(card.getByLabel("Server address", { exact: true })).toHaveValue("http://music.test:5274");
      await expect(card.getByLabel("Server address", { exact: true })).toHaveAttribute("readonly", "");
      await expect(card.getByLabel("Username", { exact: true })).toHaveValue("Listener");
      await expect(card.getByRole("link", { name: "Open web player", exact: true })).toHaveAttribute(
        "href",
        "http://music.test:5274/web/",
      );
      if (width === 390) await expectContainedMobileGeometry(page);
      await card.scrollIntoViewIfNeeded();
      await page.evaluate(() => (document.activeElement as HTMLElement)?.blur());
      await page.screenshot({ path: testInfo.outputPath(`connect-card-${width}-${theme}.png`), fullPage: true });
    });
  }

const reportRecordingId = "55555555-5555-4555-8555-555555555555";
async function mockReportLyrics(page: Page, options: { snapshot?: boolean; known?: boolean } = {}) {
  const state = await mockSupport(page, true);
  const scopes: string[] = [];
  const writes: Array<Record<string, unknown>> = [];
  let personal: { id: string; sourceId: string; revision: number } | null = null;
  let household: { id: string; sourceId: string; revision: number } | null = null;
  const layers = () => ({
    personal,
    household,
    effective: personal ?? household,
    revision: {
      personal: personal && { id: personal.id, revision: personal.revision },
      household: household && { id: household.id, revision: household.revision },
    },
  });
  await page.route(`**/api/admin/problem-reports/${reportId}`, route =>
    reply(route, {
      id: reportId,
      kind: "wrong-lyrics",
      status: "new",
      note: "The words are for another version.",
      reporterName: "Another listener",
      createdAt: captured.capturedAt,
      revision: 1,
      context: {
        ...captured,
        song: {
          ...captured.song,
          externalSnapshotId: options.snapshot ? snapshotId : null,
          canonicalRecordingId: options.known === false ? null : reportRecordingId,
        },
      },
    }),
  );
  await page.route(`**/api/admin/recordings/${reportRecordingId}/lyrics*`, route => {
    if (route.request().method() === "GET") {
      const scope = new URL(route.request().url()).searchParams.get("scope") ?? "personal";
      scopes.push(scope);
      return reply(route, {
        recordingId: reportRecordingId,
        scope,
        song: { title: captured.song.title, artist: "Fixture artist", album: "", durationSeconds: 180 },
        choices: layers(),
        sources: [
          {
            sourceId: "lrclib",
            available: true,
            preview: scope === "household" ? "Shared fixture words" : "Personal fixture words",
            previewRevision: `sha256:${scope}`,
            format: "plain",
            truncated: false,
          },
        ],
      });
    }
    const input = route.request().postDataJSON();
    writes.push(input);
    const choice = { id: input.scope + "-choice", sourceId: input.sourceId, revision: 1 };
    if (input.scope === "household") household = choice;
    else personal = choice;
    return reply(route, layers());
  });
  return { state, scopes, writes };
}

for (const width of [320, 390, 1280])
  for (const theme of ["light", "dark"] as const) {
    test(`report lyrics review without a saved match at ${width}px in ${theme}`, async ({ page }) => {
      await page.setViewportSize({ width, height: 844 });
      await page.addInitScript(value => localStorage.setItem("allstarr.theme", value), theme);
      const fixture = await mockReportLyrics(page);
      await page.goto(`/#/activity?view=reports&report=${reportId}`);
      const panel = page.getByRole("dialog", { name: "Wrong lyrics", exact: true });
      await expect(panel).toBeVisible();
      const button = page.getByRole("button", { name: "Review lyrics", exact: true });
      await expect(button).toBeVisible();
      await expect(page.getByRole("link", { name: "Review match", exact: true })).toHaveCount(0);
      expect(fixture.scopes).toEqual([]);
      await button.click();
      const dialog = page.getByRole("dialog", { name: "Review lyrics", exact: true });
      await expect(dialog.getByRole("heading", { name: "Review lyrics", exact: true })).toBeVisible();
      await expect(panel).toHaveAttribute("data-state", "open");
      await expect(dialog).toContainText(captured.song.title);
      await expect(dialog).toContainText("Personal choices apply to your signed-in account.");
      await expect(dialog.getByRole("textbox", { name: "Lyrics preview" })).toHaveValue("Personal fixture words");
      expect(fixture.scopes).toEqual(["personal"]);
      expect(fixture.writes).toEqual([]);
      expect(fixture.state.updates).toEqual([]);
      const close = dialog.getByRole("button", { name: "Close lyrics review", exact: true });
      const done = dialog.getByRole("button", { name: "Done", exact: true });
      await expect(close).toBeFocused();
      await page.keyboard.press("Shift+Tab");
      await expect(done).toBeFocused();
      await page.keyboard.press("Tab");
      await expect(close).toBeFocused();
      await dialog.getByRole("radio", { name: "Everyone in the household", exact: true }).check();
      await expect(dialog.getByRole("textbox", { name: "Lyrics preview" })).toHaveValue("Shared fixture words");
      expect(fixture.scopes).toEqual(["personal", "household"]);
      if (width < 768) {
        await expectContainedMobileGeometry(page);
        const done = await dialog.getByRole("button", { name: "Done", exact: true }).boundingBox();
        expect(done).not.toBeNull();
        expect(done!.y + done!.height).toBeLessThanOrEqual(844);
      }
      await page.screenshot({ path: `test-results/report-lyrics-${width}-${theme}.png` });
      await dialog.getByRole("button", { name: "Use this source for this recording", exact: true }).click();
      await expect
        .poll(() => fixture.writes)
        .toEqual([
          {
            sourceId: "lrclib",
            scope: "household",
            expectedRevision: { personal: null, household: null },
            previewRevision: "sha256:household",
          },
        ]);
      expect(fixture.state.updates).toEqual([]);
      await done.click();
      await expect(dialog).toHaveCount(0);
      await expect(panel).toBeVisible();
      await expect(button).toBeFocused();
      await page.keyboard.press("Enter");
      await expect(dialog.getByRole("textbox", { name: "Lyrics preview" })).toHaveValue("Personal fixture words");
      await page.keyboard.press("Escape");
      await expect(dialog).toHaveCount(0);
      await expect(panel).toBeVisible();
      await expect(button).toBeFocused();
      expect(fixture.state.updates).toEqual([]);
    });
  }

test("report review keeps saved-match links and hides unavailable lyric actions", async ({ page }) => {
  const fixture = await mockReportLyrics(page, { snapshot: true, known: false });
  await page.goto(`/#/activity?view=reports&report=${reportId}`);
  await expect(page.getByRole("link", { name: "Review match", exact: true })).toHaveAttribute(
    "href",
    `#/library/matches?review=${snapshotId}`,
  );
  await expect(page.getByRole("button", { name: "Review lyrics", exact: true })).toHaveCount(0);
  expect(fixture.scopes).toEqual([]);
  expect(fixture.state.updates).toEqual([]);
  await page.route("**/api/admin/track-matches?*", route =>
    reply(route, {
      matches: [
        {
          externalSnapshotId: snapshotId,
          providerId: "deezer",
          title: captured.song.title,
          artist: captured.song.artist,
          album: captured.song.album,
          state: "accepted",
          decisionSource: "track_match_decision",
          confidence: 0.95,
          threshold: 0.88,
          providerIdentities: [],
          candidates: [],
          reasons: [],
          warnings: [],
          target: {
            providerId: "qobuz",
            externalId: "saved-target",
            title: "Saved recording",
            artist: captured.song.artist,
          },
        },
      ],
      stats: {
        total: 1,
        playlistCount: 1,
        matched: 1,
        accepted: 1,
        automatic: 1,
        suggested: 0,
        review: 0,
        unresolved: 0,
        rejected: 0,
        attention: 0,
        filters: { needs: 0, automatic: 1, manual: 0, rejected: 0, all: 1 },
      },
      pagination: { page: 1, pageSize: 50, total: 1, totalPages: 1 },
    }),
  );
  await page.getByRole("link", { name: "Review match", exact: true }).click();
  const panel = page.getByRole("dialog", { name: captured.song.title, exact: true });
  await expect(panel).toBeVisible();
  await expect(panel.getByRole("table")).toContainText("Saved recording");
  await panel.getByRole("button", { name: "Close", exact: true }).click();
  await expect(panel).toBeHidden();
  expect(fixture.state.updates).toEqual([]);
});

test("report review actions both fit on a phone without opening sources", async ({ page }) => {
  await page.setViewportSize({ width: 390, height: 844 });
  const fixture = await mockReportLyrics(page, { snapshot: true });
  await page.goto(`/#/activity?view=reports&report=${reportId}`);
  await expect(page.getByRole("link", { name: "Review match", exact: true })).toBeVisible();
  await expect(page.getByRole("button", { name: "Review lyrics", exact: true })).toBeVisible();
  await expectContainedMobileGeometry(page);
  expect(fixture.scopes).toEqual([]);
  expect(fixture.writes).toEqual([]);
});

test("closing report lyrics discards a late preview before reopening", async ({ page }) => {
  await mockReportLyrics(page);
  let release!: () => void;
  const delayed = new Promise<void>(resolve => {
    release = resolve;
  });
  let finish!: () => void;
  const finished = new Promise<void>(resolve => {
    finish = resolve;
  });
  let reads = 0;
  await page.route(`**/api/admin/recordings/${reportRecordingId}/lyrics*`, async route => {
    reads++;
    const first = reads === 1;
    if (first) await delayed;
    await reply(route, {
      recordingId: reportRecordingId,
      scope: "personal",
      song: { title: "Fixture song", artist: "Artist", album: "", durationSeconds: 180 },
      choices: { personal: null, household: null, effective: null, revision: { personal: null, household: null } },
      sources: [
        {
          sourceId: "lrclib",
          available: true,
          preview: first ? "Old preview" : "Current preview",
          previewRevision: "sha256:fixture",
          format: "plain",
          truncated: false,
        },
      ],
    }).catch(() => {});
    if (first) finish();
  });
  await page.goto(`/#/activity?view=reports&report=${reportId}`);
  const button = page.getByRole("button", { name: "Review lyrics", exact: true });
  await button.click();
  const dialog = page.getByRole("dialog", { name: "Review lyrics", exact: true });
  await expect.poll(() => reads).toBe(1);
  await dialog.getByRole("button", { name: "Done", exact: true }).click();
  await expect(dialog).toHaveCount(0);
  await expect(page.getByRole("dialog", { name: "Wrong lyrics", exact: true })).toBeVisible();
  await expect(button).toBeFocused();
  await button.click();
  await expect(dialog.getByRole("textbox", { name: "Lyrics preview" })).toHaveValue("Current preview");
  release();
  await finished;
  await expect(dialog.getByRole("textbox", { name: "Lyrics preview" })).toHaveValue("Current preview");
});

async function mockReportMatch(
  page: Page,
  options: { native?: boolean; missing?: boolean; changed?: boolean; status?: string; failure?: boolean } = {},
) {
  const state = await mockSupport(page, true);
  state.status = options.status ?? "new";
  const reads: string[] = [];
  const writes: Array<{ snapshot: string; input: Record<string, unknown> }> = [];
  let failSave = options.failure ?? false;
  await page.route(`**/api/admin/problem-reports/${reportId}`, route =>
    reply(route, {
      id: reportId,
      kind: "wrong-match",
      status: state.status,
      note: "The wrong recording version plays.",
      reporterName: "Another listener",
      createdAt: captured.capturedAt,
      revision: state.revision,
      context: {
        ...captured,
        song: {
          ...captured.song,
          canonicalRecordingId: reportRecordingId,
          ...(options.native
            ? { itemId: "native-fixture", externalSnapshotId: null, catalogProviderId: "jellyfin" }
            : {}),
        },
      },
    }),
  );
  await page.route("**/api/admin/track-matches/selection", route => reply(route, { matches: [] }));
  await page.route("**/api/admin/track-matches?*", route => {
    const snapshot = new URL(route.request().url()).searchParams.get("externalSnapshotId") ?? "";
    reads.push(snapshot);
    return reply(route, {
      matches: options.missing
        ? []
        : [
            {
              externalSnapshotId: snapshot,
              canonicalRecordingId: options.changed ? "different-recording" : reportRecordingId,
              providerId: "deezer",
              state: "accepted",
              decisionSource: "automatic",
              title: captured.song.title,
              artist: captured.song.artist,
              durationMilliseconds: 180000,
              playlistNames: [],
              allowedAuthorityScopes: ["personal", "household"],
              manualAuthorities: [],
              providerIdentities: [],
              reasons: [],
              warnings: [],
              candidates: [
                {
                  libraryTrackId: "correct-recording",
                  isLocal: true,
                  title: "Correct recording version",
                  artist: captured.song.artist,
                  confidence: 0.97,
                },
              ],
            },
          ],
    });
  });
  await page.route("**/api/admin/track-matches/*/resolve", route => {
    writes.push({
      snapshot: new URL(route.request().url()).pathname.split("/").at(-2)!,
      input: route.request().postDataJSON(),
    });
    return failSave
      ? reply(route, { error: "Could not save the match. Try again." }, 503)
      : reply(route, { success: true });
  });
  return {
    state,
    reads,
    writes,
    allowSave: () => {
      failSave = false;
    },
  };
}

for (const width of [320, 390, 1280])
  for (const theme of ["light", "dark"] as const) {
    test(`wrong match report reviews its captured recording at ${width}px in ${theme}`, async ({ page }) => {
      await page.setViewportSize({ width, height: 844 });
      await page.addInitScript(value => localStorage.setItem("allstarr.theme", value), theme);
      const fixture = await mockReportMatch(page);
      await page.goto(`/#/activity?view=reports&report=${reportId}`);
      const button = page.getByRole("button", { name: "Review match", exact: true });
      await expect(button).toBeVisible();
      expect(fixture.reads).toEqual([]);
      await button.click();
      const dialog = page.getByRole("dialog", { name: captured.song.title, exact: true });
      await expect(dialog).toContainText("Correct recording version");
      expect(fixture.reads).toEqual([snapshotId]);
      expect(fixture.writes).toEqual([]);
      expect(fixture.state.updates).toEqual([]);
      await dialog.getByRole("radio", { name: /^Everyone in the household/ }).check();
      if (width < 768) await expectContainedMobileGeometry(page);
      await page.screenshot({ path: `test-results/report-match-${width}-${theme}.png` });
      await dialog.getByRole("button", { name: "Choose candidate", exact: true }).click();
      await expect(dialog).toHaveCount(0);
      await expect
        .poll(() => fixture.writes)
        .toEqual([
          {
            snapshot: snapshotId,
            input: {
              targetType: "local",
              libraryTrackId: "correct-recording",
              reason: "Selected from automatic candidate evidence",
              authorityScope: "household",
              expectedAuthority: null,
            },
          },
        ]);
      await expect.poll(() => fixture.state.updates).toEqual([{ status: "seen", expectedRevision: 1 }]);
      await expect(page.getByRole("article", { name: "Report note" })).toContainText(
        "Local match saved. Report marked seen.",
      );
      await expect(page.getByRole("button", { name: "Report status", exact: true })).toContainText("Seen");
      await expect(button).toBeFocused();
      await expect(page).toHaveURL(new RegExp(`activity\\?view=reports&report=${reportId}`));
    });
  }

test("cancelling report match review leaves the report untouched", async ({ page }) => {
  const fixture = await mockReportMatch(page);
  await page.goto(`/#/activity?view=reports&report=${reportId}`);
  const button = page.getByRole("button", { name: "Review match", exact: true });
  await button.click();
  const dialog = page.getByRole("dialog", { name: captured.song.title, exact: true });
  await dialog.getByRole("button", { name: "Cancel", exact: true }).click();
  await expect(dialog).toHaveCount(0);
  await expect(button).toBeFocused();
  expect(fixture.writes).toEqual([]);
  expect(fixture.state.updates).toEqual([]);
});

test("native wrong match reports explain the unavailable action", async ({ page }) => {
  const fixture = await mockReportMatch(page, { native: true });
  await page.goto(`/#/activity?view=reports&report=${reportId}`);
  await expect(page.getByRole("article", { name: "Included report details" })).toContainText(
    "This song has no provider match to review.",
  );
  await expect(page.getByRole("button", { name: "Review match", exact: true })).toHaveCount(0);
  await expect(page.getByRole("link", { name: "Review match", exact: true })).toHaveCount(0);
  expect(fixture.reads).toEqual([]);
  expect(fixture.writes).toEqual([]);
  expect(fixture.state.updates).toEqual([]);
});

for (const options of [{ missing: true }, { changed: true }]) {
  test(`report match review does not substitute an unavailable captured recording ${JSON.stringify(options)}`, async ({
    page,
  }) => {
    const fixture = await mockReportMatch(page, options);
    await page.goto(`/#/activity?view=reports&report=${reportId}`);
    await page.getByRole("button", { name: "Review match", exact: true }).click();
    await expect(page.getByRole("alert")).toContainText(
      "The captured recording no longer has a matching review available.",
    );
    await expect(page.getByRole("dialog", { name: captured.song.title, exact: true })).toHaveCount(0);
    expect(fixture.reads).toEqual([snapshotId]);
    expect(fixture.state.updates).toEqual([]);
  });
}

test("a failed report match decision can retry without marking the report seen", async ({ page }) => {
  const fixture = await mockReportMatch(page, { failure: true });
  await page.goto(`/#/activity?view=reports&report=${reportId}`);
  await page.getByRole("button", { name: "Review match", exact: true }).click();
  const dialog = page.getByRole("dialog", { name: captured.song.title, exact: true });
  await dialog.getByRole("button", { name: "Choose candidate", exact: true }).click();
  await expect(dialog.getByRole("alert")).toBeVisible();
  expect(fixture.state.updates).toEqual([]);
  fixture.allowSave();
  await dialog.getByRole("button", { name: "Choose candidate", exact: true }).click();
  await expect(dialog).toHaveCount(0);
  await expect.poll(() => fixture.state.updates.length).toBe(1);
});

test("a saved report match preserves feedback when the report status changed elsewhere", async ({ page }) => {
  const fixture = await mockReportMatch(page);
  fixture.state.conflict = true;
  await page.goto(`/#/activity?view=reports&report=${reportId}`);
  await page.getByRole("button", { name: "Review match", exact: true }).click();
  await page
    .getByRole("dialog", { name: captured.song.title, exact: true })
    .getByRole("button", { name: "Choose candidate", exact: true })
    .click();
  await expect(page.getByRole("article", { name: "Report note" })).toContainText("Local match saved.");
  await expect(page.getByRole("alert")).toContainText("This report changed. Reload it before saving.");
  await expect(page.getByRole("button", { name: "Report status", exact: true })).toBeDisabled();
  expect(fixture.writes).toHaveLength(1);
});

for (const status of ["seen", "fixed"]) {
  test(`saving a report match preserves its ${status} status`, async ({ page }) => {
    const fixture = await mockReportMatch(page, { status });
    await page.goto(`/#/activity?view=reports&report=${reportId}`);
    await page.getByRole("button", { name: "Review match", exact: true }).click();
    await page
      .getByRole("dialog", { name: captured.song.title, exact: true })
      .getByRole("button", { name: "Choose candidate", exact: true })
      .click();
    await expect(page.getByRole("article", { name: "Report note" })).toContainText("Local match saved.");
    expect(fixture.state.updates).toEqual([]);
    await expect(page.getByRole("button", { name: "Report status", exact: true })).toContainText(
      status === "fixed" ? "Fixed" : "Seen",
    );
  });
}

test("reopening a report discards a late match review read", async ({ page }) => {
  const fixture = await mockReportMatch(page);
  let release!: () => void;
  const delayed = new Promise<void>(resolve => {
    release = resolve;
  });
  let reads = 0;
  let completed = false;
  await page.route("**/api/admin/track-matches?*", async route => {
    reads++;
    if (reads !== 1) return route.fallback();
    await delayed;
    await reply(route, {
      matches: [
        {
          externalSnapshotId: snapshotId,
          canonicalRecordingId: reportRecordingId,
          title: "Late recording",
          providerId: "deezer",
          state: "accepted",
          decisionSource: "automatic",
          providerIdentities: [],
          candidates: [],
          reasons: [],
          warnings: [],
        },
      ],
    });
    completed = true;
  });
  await page.goto(`/#/activity?view=reports&report=${reportId}`);
  await page.getByRole("button", { name: "Review match", exact: true }).click();
  await expect(page.getByRole("button", { name: "Loading match…", exact: true })).toBeDisabled();
  await page.locator("[data-side-panel]").getByRole("button", { name: "Close", exact: true }).click();
  await page.getByRole("button", { name: `Open report for ${captured.song.title}`, exact: true }).click();
  await clickWhenStable(page.getByRole("button", { name: "Review match", exact: true }));
  const dialog = page.getByRole("dialog", { name: captured.song.title, exact: true });
  await expect(dialog).toBeVisible();
  release();
  await expect.poll(() => completed).toBe(true);
  await expect(dialog).toBeVisible();
  await expect(page.getByRole("dialog", { name: "Late recording", exact: true })).toHaveCount(0);
  expect(fixture.state.updates).toEqual([]);
});

for (const width of [390, 1280])
  for (const theme of ["light", "dark"] as const) {
    test(`General report opens directly at ${width}px ${theme}`, async ({ page }) => {
      await page.setViewportSize({ width, height: 900 });
      await page.emulateMedia({ colorScheme: theme, reducedMotion: "reduce" });
      await page.addInitScript(value => localStorage.setItem("allstarr.theme", value), theme);
      const state = await mockSupport(page);
      state.contextFailure = true;
      await page.goto("/#/report");
      const form = page.getByRole("form", { name: "Problem report" });
      await expect(form).toBeVisible();
      await expect(page.getByLabel("Problem", { exact: true })).toBeVisible();
      await form.getByLabel("What's wrong?", { exact: true }).fill("The navigation stopped responding.");
      await expect(form.getByRole("button", { name: "Send report", exact: true })).toBeEnabled();
      await expect(page.getByRole("alert")).toHaveCount(0);
      await expect(page.getByRole("button", { name: "Refresh details" })).toHaveCount(0);
      await expect(page.getByRole("article", { name: "Included report details" })).toHaveCount(0);
      expect(state.previews).toEqual([]);
      const folder = new URL("../../test-results/uibugs/", import.meta.url).pathname;
      await mkdir(folder, { recursive: true });
      await page.screenshot({ path: `${folder}/report-general-${width}-${theme}.png`, fullPage: true });
      await form.getByRole("button", { name: "Send report", exact: true }).click();
      await expect(page.getByRole("heading", { name: "Report saved", level: 2 })).toBeVisible();
      expect(state.creates[0]).not.toHaveProperty("selector");
    });
  }

test("Report context failures still offer retry and preserve the note", async ({ page }) => {
  const state = await mockSupport(page);
  state.contextFailure = true;
  await page.goto("/#/report?item=ext-deezer-song-fixture");
  await expect(page.getByRole("alert")).toContainText("Song details are no longer available.");
  await expect(page.getByRole("button", { name: "Refresh details", exact: true })).toBeVisible();
  const note = page.getByLabel("What's wrong?", { exact: true });
  await note.fill("The song would not play.");
  await expect(page.getByRole("button", { name: "Send report", exact: true })).toBeDisabled();
  state.contextFailure = false;
  await page.getByRole("button", { name: "Refresh details", exact: true }).click();
  await expect(page.getByRole("article", { name: "Included report details" })).toBeVisible();
  await expect(note).toHaveValue("The song would not play.");
  expect(state.previews).toHaveLength(2);
});

test("song reason chips use supported report kinds and still require a note", async ({ page }) => {
  const state = await mockSupport(page);
  await page.goto("/#/report?item=ext-deezer-song-fixture");
  const reasons = page.getByRole("radiogroup", { name: "Problem", exact: true });
  await expect(reasons.getByRole("radio")).toHaveCount(6);
  await reasons.getByRole("radio", { name: "Wrong lyrics", exact: true }).click();
  const send = page.getByRole("button", { name: "Send report", exact: true });
  await expect(send).toBeDisabled();
  await page.getByLabel("What's wrong?", { exact: true }).fill("The words belong to another song.");
  await send.click();
  await expect(page.getByRole("heading", { name: "Report saved", level: 2 })).toBeVisible();
  expect(state.creates[0].kind).toBe("wrong-lyrics");
  expect(state.creates[0].selector).toEqual({ itemId: "ext-deezer-song-fixture" });
});

test("General reports start with a neutral reason and a full-width note", async ({ page }) => {
  const state = await mockSupport(page);
  await page.setViewportSize({ width: 390, height: 844 });
  await page.goto("/#/report");
  const form = page.getByRole("form", { name: "Problem report", exact: true });
  const note = form.getByLabel("What's wrong?", { exact: true });
  await expect(note).toBeVisible();
  const noteBox = await note.boundingBox();
  const formBox = await form.boundingBox();
  expect(noteBox!.width).toBeGreaterThan(formBox!.width * 0.8);
  // Nothing is playing to attach, so the choice isn't offered at all, and one tip says how to attach a song.
  await expect(page.getByRole("checkbox", { name: "Include what was playing", exact: true })).toHaveCount(0);
  await expect(form).toContainText("Reporting one song? Use its report action to include the song details.");
  await expect(form).not.toContainText("No playback details are available.");
  await note.fill("The navigation stopped responding.");
  await form.getByRole("button", { name: "Send report", exact: true }).click();
  await expect(page.getByRole("heading", { name: "Report saved", exact: true })).toBeVisible();
  expect(state.creates[0].kind).toBe("other");
});

test("Playback details can be excluded without dropping the song", async ({ page }) => {
  const state = await mockSupport(page);
  await page.goto(`/#/report?item=ext-deezer-song-fixture&user=${listenerId}&device=fixture-device`);
  const include = page.getByRole("checkbox", { name: "Include what was playing", exact: true });
  await expect(include).toBeChecked();
  await include.click();
  await expect(include).not.toBeChecked();
  await page.getByLabel("What's wrong?", { exact: true }).fill("The song title is wrong.");
  await page.getByRole("button", { name: "Send report", exact: true }).click();
  await expect(page.getByRole("heading", { name: "Report saved", exact: true })).toBeVisible();
  expect(state.creates[0].selector).toEqual({ itemId: "ext-deezer-song-fixture" });
});
