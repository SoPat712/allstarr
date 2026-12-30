import { expect, test, type Page, type Route } from "@playwright/test";
import { expectContainedMobileGeometry, widenText } from "./mobile-geometry";
import { expectPageSurface, expectSingleRowFooter, expectSubtleSelection, expectToolbarLayout } from "./library-layout";

async function json(route: Route, body: unknown, status = 200) {
  return route.fulfill({ status, contentType: "application/json", body: JSON.stringify(body) });
}

const file = {
  path: "cache/apple/Take On Me.flac",
  storage: "cache",
  title: "Take On Me",
  artist: "a-ha",
  album: "Hunting High and Low",
  fileName: "Take On Me.flac",
  size: 29_000_000,
  sizeFormatted: "29 MB",
  lastModified: "2026-11-03T12:00:00Z",
  lastAccessedAt: "2026-11-04T12:00:00Z",
  expiresAt: "2026-11-05T12:00:00Z",
  codec: "FLAC",
  quality: "Lossless",
  bitrateKbps: 1064,
  sampleRateHz: 44100,
  bitDepth: 16,
  channels: 2,
  durationMilliseconds: 229000,
  provider: "apple-musickit",
  externalId: "take-on-me",
  artworkUrl: null,
  publicationState: "Indexed",
  referenceCount: 0,
  explicitlyKept: false,
  removable: true,
};

async function mockLibrary(
  page: Page,
  options: { cacheOff?: boolean; error?: boolean; empty?: boolean; delay?: boolean } = {},
) {
  const mutations: string[] = [];
  await page.clock.install({ time: new Date("2026-11-04T14:00:00Z") });
  await page.route("**/images/providers/**", route =>
    route.fulfill({ contentType: "image/svg+xml", body: '<svg xmlns="http://www.w3.org/2000/svg"/>' }),
  );
  await page.route("**/api/admin/**", async route => {
    const request = route.request();
    const url = new URL(request.url());
    if (url.pathname.endsWith("/auth/me"))
      return json(route, {
        authenticated: true,
        backend: "Jellyfin",
        user: { id: "admin", name: "Administrator", isAdministrator: true },
      });
    if (url.pathname.endsWith("/auth/oidc/status")) return json(route, { enabled: false });
    if (url.pathname.endsWith("/onboarding/status"))
      return json(route, {
        completed: true,
        setupOpen: false,
        shouldRedirectToSetup: false,
        schemaVersion: "fixture-v1",
        completedSteps: ["backend-identity"],
        completionSource: "fixture",
        revision: 1,
        recoveryNotices: [],
        migration: { available: false, completed: false, firstRun: false },
      });
    if (url.pathname.endsWith("/updates/stream"))
      return route.fulfill({ contentType: "text/event-stream", body: ": fixture\n\n" });
    if (url.pathname.endsWith("/ui/schema"))
      return json(route, {
        activeBackend: "Jellyfin",
        providers: [{ id: "apple-musickit", name: "Apple Music", categories: ["streaming"] }],
        settings: [],
        priorityGroups: [],
      });
    if (url.pathname.endsWith("/config"))
      return json(route, { library: { storageMode: options.cacheOff ? "Off" : "Cache", cacheDurationHours: 72 } });
    if (url.pathname === "/api/admin/downloads" && request.method() === "GET") {
      if (options.delay) await new Promise(resolve => setTimeout(resolve, 600));
      if (options.error) return json(route, { error: "Fixture storage is unavailable." }, 503);
      const kept = url.searchParams.get("storage") === "kept";
      const files = options.empty
        ? []
        : [
            {
              ...file,
              ...(kept
                ? {
                    storage: "kept",
                    explicitlyKept: true,
                    canDeleteKeptCopy: true,
                    referenceCount: 2,
                    publicationState: "Referenced",
                  }
                : {}),
            },
            {
              ...file,
              path: "cache/apple/Nicole-24.flac",
              title: "Nicole Kidman",
              artist: "ADÉLA",
              album: "PRIMA",
              externalId: "nicole",
              quality: "Hi-Res",
              sampleRateHz: 48000,
              bitDepth: 24,
              expiresAt: "2026-11-07T12:00:00Z",
              ...(kept ? { storage: "kept", removable: false, referenceCount: 1 } : {}),
            },
            {
              ...file,
              path: "cache/apple/Nicole-16.flac",
              title: "Nicole Kidman",
              artist: "ADÉLA",
              album: "PRIMA",
              externalId: "nicole",
              expiresAt: "2026-11-07T12:00:00Z",
              ...(kept ? { storage: "kept", removable: false, referenceCount: 1 } : {}),
            },
            {
              ...file,
              path: "cache/apple/Low.mp3",
              title: "Lower quality song",
              externalId: "low",
              codec: "MP3",
              quality: "MP3 128",
              bitrateKbps: 128,
              bitDepth: null,
              ...(kept ? { storage: "kept", removable: false, referenceCount: 1 } : {}),
            },
          ];
      return json(route, {
        storage: kept ? "kept" : "cache",
        files,
        count: files.length,
        managedCount: files.length,
        diagnosticCount: 0,
        totalSize: files.length * file.size,
        totalSizeFormatted: files.length ? "116 MB" : "0 B",
      });
    }
    if (url.pathname === "/api/admin/library-promotions/kept")
      return json(route, {
        backendLibraryId: "music",
        items: [file.path, "cache/apple/Nicole-24.flac", "cache/apple/Nicole-16.flac", "cache/apple/Low.mp3"].map(
          (path, index) => ({
            path,
            recordingId: `10000000-0000-4000-8000-00000000000${index + 1}`,
            backendLibraryId: "music",
            inLibrary: false,
          }),
        ),
      });
    if (url.pathname === "/api/admin/library-promotions/preview") {
      const nicole = /[23]$/.test(request.postDataJSON().recordingId);
      return json(route, {
        album: { title: nicole ? "PRIMA" : file.album, artist: nicole ? "ADÉLA" : file.artist, songCount: 1 },
        canAddDirectly: true,
        alreadyInLibrary: 0,
        backendLibraryId: "music",
        destinationPath: nicole
          ? "/music/ADÉLA/PRIMA/01 - Nicole Kidman.flac"
          : "/music/a-ha/Hunting High and Low/01 - Take On Me.flac",
        bestCopies: [
          { provider: "apple-musickit", codec: "FLAC", bitDepth: 16, sampleRate: 44100, verdict: "meets-your-floor" },
        ],
        profileSteps: [],
      });
    }
    if (request.method() !== "GET") mutations.push(request.method() + " " + url.pathname);
    return json(route, { success: true, deletedCount: 4 });
  });
  return mutations;
}

for (const width of [1100, 1280])
  for (const storage of ["cached", "kept"]) {
    test(`${storage} titles keep room beside optional columns at ${width}px`, async ({ page }) => {
      await page.setViewportSize({ width, height: 900 });
      await page.emulateMedia({ colorScheme: "dark", reducedMotion: "reduce" });
      await page.addInitScript(() => localStorage.setItem("allstarr.theme", "dark"));
      await mockLibrary(page);
      await page.goto(`/#/library/${storage}`);
      const drawer = page.locator(".sidebar-expander");
      if ((await drawer.getAttribute("aria-expanded")) !== "true") await drawer.click();
      await expect(drawer).toHaveAttribute("aria-expanded", "true");
      await page.getByRole("button", { name: "Show 2 copies of Nicole Kidman", exact: true }).click();
      for (const open of [false, true]) {
        if (open) {
          await page.getByRole("button", { name: "Open song details for Take On Me", exact: true }).click();
          await expect(page.getByRole("dialog")).toBeVisible();
        }
        await expect(page.getByRole("table", { name: "Copies of Nicole Kidman", exact: true })).toBeVisible();
        const titles = page.locator(".library-download-row .song-title > strong");
        await expect(titles).toHaveCount(5);
        await page.evaluate(async () => {
          await document.fonts.ready;
        });
        await page.screenshot({
          path: `test-results/library-titles/${storage}-${width}-${open ? "details" : "list"}-dark.png`,
          fullPage: true,
        });
        const widths = await titles.evaluateAll(elements =>
          elements.map(element => {
            return {
              title: element.textContent,
              width: element.getBoundingClientRect().width,
              cell: element.closest("td")!.getBoundingClientRect().width,
              table: element.closest("table")!.getBoundingClientRect().width,
            };
          }),
        );
        expect(
          widths.filter(item => item.width < 120),
          "song titles retain at least 120px, including grouped and expanded copies",
        ).toEqual([]);
        expect(
          await page.locator(".quality-labels > span:not([aria-hidden])").evaluateAll(labels =>
            labels.every(label => {
              const range = document.createRange();
              range.selectNodeContents(label);
              return [...range.getClientRects()].filter(rect => rect.width > 0).length === 1;
            }),
          ),
          "common quality values wrap as whole labels",
        ).toBe(true);
        expect(await page.evaluate(() => document.documentElement.scrollWidth - innerWidth)).toBeLessThanOrEqual(1);
      }
    });
  }

for (const width of [320, 390])
  for (const storage of ["cached"]) {
    test(`${storage} actions fit with wider text at ${width}px`, async ({ page }) => {
      await page.setViewportSize({ width, height: 900 });
      await page.emulateMedia({ reducedMotion: "reduce" });
      await mockLibrary(page);
      await page.goto(`/#/library/${storage}`);
      await expect(page.getByRole("button", { name: "Open song details for Take On Me", exact: true })).toBeVisible();
      await widenText(page.locator(".track-cache-link [data-slot=button]"));
      await expectContainedMobileGeometry(page);
      const opener = page.getByRole("button", { name: "Open song details for Take On Me", exact: true });
      await opener.focus();
      await opener.press("Enter");
      const panel = page.getByRole("dialog", { name: "Take On Me", exact: true });
      await expect(panel).toBeVisible();
      await widenText(panel.locator(".panel-footer [data-slot=button]"));
      await expectSingleRowFooter(panel);
      expect(
        await panel
          .locator(".panel-footer [data-slot=button]")
          .evaluateAll(elements => elements.every(element => element.scrollWidth <= element.clientWidth + 1)),
      ).toBe(true);
      await expectContainedMobileGeometry(page);
    });
  }

test("A cached song past its leaving date says it is leaving soon", async ({ page }) => {
  await page.setViewportSize({ width: 1280, height: 900 });
  await mockLibrary(page);
  await page.clock.setSystemTime(new Date("2026-11-20T12:00:00Z"));
  await page.goto("/#/library/cached");
  const table = page.locator(".downloads-table-scroll > .data-table-frame > .library-downloads-table");
  const leaves = table.locator("tbody > .download-row .lifecycle-cell");
  await expect(leaves.first()).toHaveText("Leaving soon");
  await expect(leaves.filter({ hasText: /ago/ })).toHaveCount(0);
  await page.setViewportSize({ width: 390, height: 844 });
  const phone = table.locator("tbody > .download-row .phone-facts");
  await expect(phone.first()).toContainText("Leaving soon");
  await expect(phone.filter({ hasText: /ago|Leaves Leaving/ })).toHaveCount(0);
});

for (const viewport of [
  { width: 1280, theme: "light" },
  { width: 1280, theme: "dark" },
  { width: 390, theme: "light" },
] as const) {
  for (const storage of ["cached"] as const) {
    test(`${storage} table and song panel at ${viewport.width}px ${viewport.theme}`, async ({ page }) => {
      await page.setViewportSize({ width: viewport.width, height: 900 });
      await page.emulateMedia({ colorScheme: viewport.theme, reducedMotion: "reduce" });
      await mockLibrary(page);
      await page.goto(`/#/library/${storage}`);
      const table = page.locator(".downloads-table-scroll > .data-table-frame > .library-downloads-table");
      await expect(
        page.getByRole("table", { name: `${storage === "cached" ? "Cached" : "Kept"} songs`, exact: true }),
      ).toBeVisible();
      await expectPageSurface(page.locator(".library-downloads"));
      if (viewport.width === 1280) {
        // Search and source; the table's headers sort it at this width.
        await expectToolbarLayout(
          page.locator(".downloads-search-sort"),
          page.getByRole("radiogroup", {
            includeHidden: true,
            name: `${storage === "cached" ? "Cached" : "Kept"} song filters`,
          }),
          2,
        );
        await expect(
          table.getByRole("columnheader", { name: storage === "cached" ? "Leaves cache" : "Kept by", exact: true }),
        ).toBeVisible();
        await expect(table.getByRole("columnheader", { name: "Size", exact: true })).toBeVisible();
        await expect(table.locator(".library-download-actions").first()).toHaveCSS("display", "table-cell");
        await expect(table.locator(".song-title > strong").first()).toHaveCSS("white-space", "nowrap");
      }
      await expect(table.locator("tbody > .download-row")).toHaveCount(3);
      await page.getByRole("button", { name: "Show 2 copies of Nicole Kidman" }).click();
      await expect(page.getByRole("table", { name: "Copies of Nicole Kidman", exact: true })).toBeVisible();
      if (viewport.width === 390) await expectContainedMobileGeometry(page);
      await page.getByRole("button", { name: "Hide 2 copies of Nicole Kidman" }).click();
      await expect(table.locator("tbody > .download-row .source-name").first()).toBeVisible();
      if (viewport.width === 390) await expectContainedMobileGeometry(page);
      await page.screenshot({
        path: `test-results/ui-library/${storage}-${viewport.width}-${viewport.theme}.png`,
        fullPage: true,
      });
      const opener = page.getByRole("button", { name: "Open song details for Take On Me", exact: true });
      await opener.focus();
      await page.keyboard.press("Enter");
      const panel = page.getByRole("dialog", { name: "Take On Me", exact: true });
      await expect(panel).toBeVisible();
      await expect(panel).toContainText("1064 kbps");
      await expect(panel.getByRole("region", { name: "In your playlists", exact: true })).toBeVisible();
      await expect(panel.getByText("Source ID", { exact: true })).not.toBeVisible();
      await expect(panel.getByText("Filename", { exact: true })).not.toBeVisible();
      await panel.locator(".settings-fold > summary").click();
      await expect(panel).toContainText("Take On Me.flac");
      await panel.locator(".settings-fold > summary").click();
      const selected = table.locator("tbody > .download-row.selected");
      await expectSubtleSelection(selected, selected.locator("strong"));
      await expectSingleRowFooter(panel);
      if (viewport.width === 1280) {
        const docked = (await panel.getAttribute("data-mode")) === "docked";
        // A docked panel hides some sortable headers, so the sort list joins search and source.
        await expectToolbarLayout(
          page.locator(".downloads-search-sort"),
          page.getByRole("radiogroup", {
            includeHidden: true,
            name: `${storage === "cached" ? "Cached" : "Kept"} song filters`,
          }),
          docked ? 3 : 2,
        );
        await expect(table.locator(".lifecycle-heading")).toBeVisible({ visible: !docked });
        await expect(table.locator(".size-heading")).toBeVisible({ visible: !docked });
        await expect(table.locator(".source-heading")).toBeVisible({ visible: !docked });
        for (const heading of ["song", "quality", "actions"])
          await expect(table.locator(`.${heading}-heading`)).toBeVisible();
        expect(
          await table.evaluate(
            element => element.getBoundingClientRect().width <= element.parentElement!.clientWidth + 1,
          ),
        ).toBe(true);
        const visibleCells = selected
          .locator(".source-cell, .quality-cell, .download-actions")
          .filter({ visible: true });
        await expect(visibleCells).toHaveCount(docked ? 2 : 3);
        expect(
          await visibleCells.evaluateAll(elements =>
            elements.every(element => {
              const cell = element.getBoundingClientRect(),
                container = element.closest(".downloads-table-scroll")!.getBoundingClientRect();
              return (
                cell.x >= container.x - 1 &&
                cell.right <= container.right + 1 &&
                element.scrollWidth <= element.clientWidth
              );
            }),
          ),
        ).toBe(true);
      }
      if (viewport.width === 390) await expectContainedMobileGeometry(page);
      await expect(panel.getByRole("link", { name: "Download", exact: true })).toHaveAttribute(
        "href",
        /downloads\/file/,
      );
      await page.screenshot({
        path: `test-results/ui-library/${storage}-panel-${viewport.width}-${viewport.theme}.png`,
        fullPage: true,
      });
      await panel.getByRole("button", { name: "Next song", exact: true }).click();
      await expect(page.getByRole("dialog", { name: "Nicole Kidman", exact: true })).toBeVisible();
      await page.keyboard.press("ArrowUp");
      await expect(panel).toBeVisible();
      await page.keyboard.press("Tab");
      expect(await page.evaluate(() => Boolean(document.activeElement?.closest("[data-side-panel]")))).toBe(true);
      await page.keyboard.press("Escape");
      await expect(panel).not.toBeVisible();
      await expect(opener).toBeFocused();
      if (viewport.width === 1280) {
        await expect(table.getByRole("columnheader", { name: "Size", exact: true })).toBeVisible();
        await expect(table.getByRole("columnheader", { name: "Source", exact: true })).toBeVisible();
        // Search and source; the table's headers sort it at this width.
        await expectToolbarLayout(
          page.locator(".downloads-search-sort"),
          page.getByRole("radiogroup", {
            includeHidden: true,
            name: `${storage === "cached" ? "Cached" : "Kept"} song filters`,
          }),
          2,
        );
      }
    });
  }
}

for (const width of [320, 390])
  test(`kept actions fit with wider text at ${width}px`, async ({ page }) => {
    await page.setViewportSize({ width, height: 900 });
    await page.emulateMedia({ reducedMotion: "reduce" });
    await mockLibrary(page);
    await page.goto("/#/library/kept");
    const opener = page.getByRole("button", { name: "Open song details for Take On Me", exact: true });
    await expect(opener).toBeVisible();
    await widenText(page.getByRole("button", { name: "Choose songs to add", exact: true }));
    await expectContainedMobileGeometry(page);
    await opener.focus();
    await opener.press("Enter");
    const panel = page.getByRole("dialog", { name: file.album, exact: true });
    await expect(panel.getByRole("button", { name: "Add album to library", exact: true })).toBeVisible();
    await widenText(panel.locator(".panel-footer [data-slot=button]"));
    await expectSingleRowFooter(panel);
    expect(
      await panel
        .locator(".panel-footer [data-slot=button]")
        .evaluateAll(elements => elements.every(element => element.scrollWidth <= element.clientWidth + 1)),
    ).toBe(true);
    await expectContainedMobileGeometry(page);
  });

for (const viewport of [
  { width: 1280, theme: "light" },
  { width: 1280, theme: "dark" },
  { width: 390, theme: "light" },
] as const) {
  test(`kept rows and album panel at ${viewport.width}px ${viewport.theme}`, async ({ page }) => {
    await page.setViewportSize({ width: viewport.width, height: 900 });
    await page.emulateMedia({ colorScheme: viewport.theme, reducedMotion: "reduce" });
    await mockLibrary(page);
    await page.route("**/api/admin/playlist-links", route =>
      json(route, { playlistLinks: [{ id: "road", name: "On the Road" }] }),
    );
    await page.route("**/api/admin/playlist-links/membership?**", route =>
      json(route, { playlists: [{ id: "road", name: "On the Road" }] }),
    );
    await page.goto("/#/library/kept");
    const list = page.getByRole("region", { name: "Kept songs", exact: true });
    await expectPageSurface(list);
    await expect(list.locator(".kept-song-group")).toHaveCount(3);
    await expect(list.getByRole("button", { name: "Choose songs to add", exact: true })).toBeVisible();
    await expect(page.getByRole("button", { name: /^Remove all/ })).toHaveCount(0);
    if (viewport.width === 1280) {
      expect((await list.getByRole("button", { name: "Choose songs to add", exact: true }).boundingBox())!.height).toBe(
        32,
      );
      await expect(list.getByRole("button", { name: "Actions for Take On Me", exact: true })).toBeVisible();
      await expect(list.locator(".song-title > strong").first()).toHaveCSS("white-space", "nowrap");
    }
    await page.getByRole("button", { name: "Show 2 copies of Nicole Kidman", exact: true }).click();
    const copies = page.getByRole("table", { name: "Copies of Nicole Kidman", exact: true });
    await expect(copies.locator(".library-download-row")).toHaveCount(2);
    await expect(copies).toContainText("Apple Music");
    await page.getByRole("button", { name: "Hide 2 copies of Nicole Kidman", exact: true }).click();
    if (viewport.width === 390)
      await expect(list.locator(".phone-facts").filter({ hasText: /Below CD quality/ })).toBeVisible();
    else await expect(list.locator(".quality-check-badge").filter({ hasText: /^Below CD quality$/ })).toBeVisible();
    if (viewport.width === 390) await expectContainedMobileGeometry(page);
    await page.screenshot({
      path: `test-results/ui-library/kept-${viewport.width}-${viewport.theme}.png`,
      fullPage: true,
    });
    const opener = page.getByRole("button", { name: "Open song details for Take On Me", exact: true });
    await opener.focus();
    await opener.press("Enter");
    const panel = page.getByRole("dialog", { name: file.album, exact: true });
    await expect(panel).toContainText("1064 kbps");
    await expect(panel.getByRole("region", { name: "In your playlists", exact: true })).toBeVisible();
    await expect(panel.getByRole("link", { name: "On the Road", exact: true })).toHaveAttribute(
      "href",
      "#/library/playlists?playlist=road",
    );
    await expect(panel.getByText("Source ID", { exact: true })).not.toBeVisible();
    await expect(panel.getByText("Filename", { exact: true })).not.toBeVisible();
    await panel.getByText("Copy details", { exact: true }).click();
    await expect(panel).toContainText("Take On Me.flac");
    await panel.getByText("Copy details", { exact: true }).click();
    const selected = list.locator(".kept-song-group > .library-download-row.selected");
    await expectSubtleSelection(selected, selected.locator("strong"));
    await expectSingleRowFooter(panel);
    await expect(panel.getByRole("link", { name: "Download", exact: true })).toHaveAttribute("href", /downloads\/file/);
    if (viewport.width === 390) await expectContainedMobileGeometry(page);
    await page.screenshot({
      path: `test-results/ui-library/kept-panel-${viewport.width}-${viewport.theme}.png`,
      fullPage: true,
    });
    await panel.getByRole("button", { name: "Next song", exact: true }).click();
    await expect(page.getByRole("dialog", { name: "PRIMA", exact: true })).toBeVisible();
    await page.keyboard.press("ArrowUp");
    await expect(panel).toBeVisible();
    await page.keyboard.press("Tab");
    expect(await page.evaluate(() => Boolean(document.activeElement?.closest("[data-side-panel]")))).toBe(true);
    await page.keyboard.press("Escape");
    await expect(panel).not.toBeVisible();
    await expect(opener).toBeFocused();
  });
}

test("cached filters remember their selection and bulk removal confirms exact copies and size", async ({ page }) => {
  const mutations = await mockLibrary(page);
  await page.goto("/#/library/cached");
  await page.getByRole("radio", { name: "Lower quality 1", exact: true }).click();
  await expect(page.locator(".download-row")).toHaveCount(1);
  await page.reload();
  await expect(page.getByRole("radio", { name: "Lower quality 1", exact: true })).toBeChecked();
  await page.getByRole("button", { name: "Remove all…", exact: true }).click();
  const dialog = page.getByRole("alertdialog", { name: "Remove all cached songs?" });
  await expect(dialog).toContainText("4 cached copies");
  await expect(dialog).toContainText("116 MB");
  await expect(dialog.locator(".notice-safe")).toContainText("Kept songs and original library files stay");
  expect(mutations).toHaveLength(0);
  await dialog.getByRole("button", { name: "Cancel", exact: true }).click();
  expect(mutations).toHaveLength(0);
});

test("The sorted cached column shows an arrow that flips when pressed again", async ({ page }) => {
  await mockLibrary(page);
  await page.goto("/#/library/cached");
  const table = page.locator("table.library-downloads-table");
  const source = table.locator("th", { hasText: "Source" });
  await source.getByRole("button").click();
  await expect(source).toHaveAttribute("aria-sort", "ascending");
  await expect(source.locator(".sort-arrow")).toBeVisible();
  await expect(table.locator("th .sort-arrow")).toHaveCount(1);
  const first = await source.locator(".sort-arrow").innerHTML();
  await source.getByRole("button").click();
  await expect(source).toHaveAttribute("aria-sort", "descending");
  await expect(source.locator(".sort-arrow")).toBeVisible();
  expect(await source.locator(".sort-arrow").innerHTML()).not.toBe(first);
  // The headers are the sort control while they show; a phone, which shows none, gets the same orders in one list.
  await expect(page.getByRole("button", { name: "Sort songs", exact: true })).toHaveCount(0);
  // A narrowed window drops the "Leaves cache" and Size headers, so the list comes back with those orders.
  await page.setViewportSize({ width: 1024, height: 844 });
  await expect(table.locator("thead")).toBeVisible();
  await expect(table.locator("th.lifecycle-heading")).toHaveCSS("visibility", "hidden");
  await expect(page.getByRole("button", { name: "Sort songs", exact: true })).toBeVisible();
  await page.setViewportSize({ width: 390, height: 844 });
  await expect(table.locator("thead")).toBeHidden();
  await page.getByRole("button", { name: "Sort songs", exact: true }).click();
  await expect(page.getByRole("option")).toHaveText(["Leaves soonest", "Song", "Source", "Quality", "Size"]);
  await page.keyboard.press("Escape");
});

test("cache off, loading, empty and error states stay useful", async ({ page }) => {
  await mockLibrary(page, { cacheOff: true, empty: true, delay: true });
  await page.goto("/#/library/cached");
  await expect(page.getByRole("region", { name: "Loading Cached tracks", exact: true })).toBeVisible();
  await expect(page.getByRole("status", { name: "Loading items" })).toBeVisible();
  await expect(page.getByText("No cached songs", { exact: true })).toBeVisible();
  await expect(page.getByText("Playback cache off", { exact: true })).toBeVisible();
  await expect(page.getByRole("link", { name: "Cache settings", exact: true })).toBeVisible();
  await page.route("**/api/admin/downloads?**", route =>
    json(route, { error: "Fixture storage is unavailable." }, 503),
  );
  await page.reload();
  await expect(page.getByRole("alert")).toContainText("Fixture storage is unavailable.");
  await expect(page.getByRole("button", { name: "Try again", exact: true })).toBeVisible();
  await page.unroute("**/api/admin/downloads?**");
  await page.getByRole("button", { name: "Try again", exact: true }).click();
  await expect(page.getByText("No cached songs", { exact: true })).toBeVisible();
  await expect(page.getByRole("alert")).toHaveCount(0);
});

test("Cross-service copies share a row and song details show real playlist membership", async ({ page }) => {
  await mockLibrary(page);
  await page.route("**/api/admin/ui/schema", route =>
    json(route, {
      providers: [
        { id: "apple-musickit", name: "Apple Music", categories: ["streaming"] },
        { id: "deezer", name: "Deezer", categories: ["streaming"] },
      ],
    }),
  );
  await page.route("**/api/admin/downloads?**", route =>
    json(route, {
      storage: "cache",
      files: [
        file,
        {
          ...file,
          path: "cache/deezer/take.flac",
          provider: "deezer",
          externalId: "different-service-id",
          album: "Single",
        },
      ],
      managedCount: 2,
      diagnosticCount: 0,
      totalSizeFormatted: "58 MB",
      count: 2,
    }),
  );
  await page.route("**/api/admin/playlist-links", route =>
    json(route, { playlistLinks: [{ id: "road", name: "On the Road" }] }),
  );
  await page.route("**/api/admin/playlist-links/membership?**", route =>
    json(route, { playlists: [{ id: "road", name: "On the Road" }] }),
  );
  await page.goto("/#/library/cached");
  await expect(page.locator(".downloads-table-scroll > .data-table-frame > table > tbody > .download-row")).toHaveCount(
    1,
  );
  await expect(page.getByRole("button", { name: "Show 2 copies of Take On Me", exact: true })).toBeVisible();
  await expect(page.locator(".download-row .source-name")).toContainText("Apple Music + Deezer");
  await page.getByRole("button", { name: "Open song details for Take On Me", exact: true }).click();
  await expect(page.getByRole("dialog").getByRole("link", { name: "On the Road", exact: true })).toHaveAttribute(
    "href",
    "#/library/playlists?playlist=road",
  );
});
