import { expect, test, type Page, type Route } from "@playwright/test";
import { expectContainedMobileGeometry } from "./mobile-geometry";

type PreferenceState = {
  explicitFilter: string;
  showExternalLabel: boolean;
  showExplicitLabel: boolean;
  lyricsOrder?: string;
  qualityLimit?: string;
  householdQuality?: string;
  revision: string;
  usesHouseholdDefaults: boolean;
  cleanOnlyLocked?: boolean;
};

function response(state: PreferenceState) {
  return {
    Values: {
      LyricsOrder: state.lyricsOrder ?? "spotify,lrclib,lyricsplus",
      QualityLimit: state.qualityLimit ?? null,
      ExplicitFilter: state.explicitFilter,
      ShowExternalLabel: state.showExternalLabel,
      ShowExplicitLabel: state.showExplicitLabel,
    },
    HouseholdDefaults: {
      LyricsOrder: "spotify,lrclib,lyricsplus",
      ExplicitFilter: "All",
      ShowExternalLabel: true,
      ShowExplicitLabel: true,
    },
    HouseholdQuality: state.householdQuality ?? "CdLossless",
    UsesHouseholdDefaults: state.usesHouseholdDefaults,
    Revision: state.revision,
    CleanOnlyLocked: state.cleanOnlyLocked ?? false,
  };
}

for (const width of [390, 1280])
  for (const theme of ["light", "dark"]) {
    test(`listener clean only unlocked and locked at ${width}px ${theme}`, async ({ page }) => {
      await page.setViewportSize({ width, height: 844 });
      await page.addInitScript(value => localStorage.setItem("allstarr.theme", value), theme);
      let locked = false,
        selected = "All";
      await mockShell(page, false, async route => {
        if (route.request().method() === "PUT") {
          expect(route.request().postDataJSON().explicitFilter).toBe("CleanOnly");
          selected = "CleanOnly";
        }
        return fulfillJson(
          route,
          response({
            explicitFilter: locked ? "CleanOnly" : selected,
            showExternalLabel: true,
            showExplicitLabel: true,
            revision: "current",
            usesHouseholdDefaults: false,
            cleanOnlyLocked: locked,
          }),
        );
      });
      await page.goto("/#/preferences");
      const clean = page.getByRole("button", { name: "Explicit songs", exact: true });
      const external = page.getByRole("switch", { name: "Show [A] for external tracks", exact: true });
      await expect(external).toBeVisible();
      const switchBox = await external.boundingBox();
      expect(switchBox!.x + switchBox!.width).toBeGreaterThan(width * 0.8);
      await chooseFilter(page, "Clean only");
      await page.screenshot({
        path: `test-results/shots-uisettings/clean-only-unlocked-${width}-${theme}.png`,
        fullPage: true,
      });
      await expect(page.getByRole("status").filter({ hasText: "Listening preferences saved." }).last()).toBeVisible();
      await expect(clean).toContainText("Clean only");
      locked = true;
      await page.reload();
      await expect(clean).toContainText("Clean only");
      await expect(clean).toBeDisabled();
      await expect(page.getByText("Your administrator turned this on.", { exact: true })).toBeVisible();
      await expect(page.getByRole("switch", { name: "Show [E] for explicit tracks", exact: true })).toBeEnabled();
      await page.screenshot({
        path: `test-results/shots-uisettings/clean-only-locked-${width}-${theme}.png`,
        fullPage: true,
      });
      if (width === 390) await expectContainedMobileGeometry(page);
      expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true);
    });
  }

async function fulfillJson(route: Route, body: unknown, status = 200) {
  await route.fulfill({ status, contentType: "application/json", body: JSON.stringify(body) });
}

async function mockShell(page: Page, administrator: boolean, preferences: (route: Route) => Promise<void>) {
  await page.route("**/api/admin/**", async route => {
    const path = new URL(route.request().url()).pathname;
    if (path === "/api/admin/auth/me")
      return fulfillJson(route, {
        authenticated: true,
        backend: "Jellyfin",
        user: { id: "listener", name: administrator ? "Administrator" : "Listener", isAdministrator: administrator },
      });
    if (path === "/api/admin/auth/oidc/status") return fulfillJson(route, { enabled: false });
    if (path === "/api/admin/onboarding/status")
      return fulfillJson(route, {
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
    if (path === "/api/admin/preferences") return preferences(route);
    if (path === "/api/admin/updates/stream")
      return route.fulfill({ contentType: "text/event-stream", body: ": fixture\n\n" });
    return fulfillJson(route, {});
  });
}

test("a listener picks their own music libraries and keeps at least one", async ({ page }) => {
  await page.setViewportSize({ width: 1280, height: 900 });
  const available = [
    { id: "kids", name: "Kids" },
    { id: "mine", name: "Avery's music" },
  ];
  const writes: unknown[] = [];
  await mockShell(page, true, route =>
    fulfillJson(
      route,
      response({
        explicitFilter: "All",
        showExternalLabel: true,
        showExplicitLabel: true,
        revision: "current",
        usesHouseholdDefaults: true,
      }),
    ),
  );
  let selected: string[] | null = null;
  await page.route("**/api/admin/preferences/libraries", async route => {
    if (route.request().method() === "PUT") {
      selected = route.request().postDataJSON().selected;
      writes.push(selected);
    }
    return fulfillJson(route, { selected, available });
  });
  await page.goto("/#/preferences");
  const card = page.getByRole("region", { name: "Your music libraries", exact: true });
  const kids = card.getByRole("switch", { name: "Use Kids", exact: true });
  const mine = card.getByRole("switch", { name: "Use Avery's music", exact: true });
  await expect(kids).toBeChecked();
  await expect(mine).toBeChecked();
  await kids.click();
  await expect(kids).not.toBeChecked();
  await expect(mine).toBeDisabled();
  await kids.click();
  await expect(mine).toBeEnabled();
  expect(writes).toEqual([["mine"], null]);
});

for (const [width, theme] of [
  [390, "light"],
  [1280, "dark"],
  [1280, "light"],
  [390, "dark"],
] as const) {
  test(`a listener picks starting artists for their mixes at ${width}px ${theme}`, async ({ page }) => {
    await page.setViewportSize({ width, height: 900 });
    await page.emulateMedia({ colorScheme: theme, reducedMotion: "reduce" });
    const writes: string[][] = [];
    let names = ["Robyn"];
    await mockShell(page, false, route =>
      fulfillJson(
        route,
        response({
          explicitFilter: "All",
          showExternalLabel: true,
          showExplicitLabel: true,
          revision: "current",
          usesHouseholdDefaults: true,
        }),
      ),
    );
    await page.route("**/api/admin/preferences/starting-artists", async route => {
      if (route.request().method() === "PUT") {
        names = route.request().postDataJSON().names;
        writes.push(names);
      }
      return fulfillJson(route, { names, maximum: 10, revision: writes.length });
    });
    await page.route("**/api/admin/releases/artists/search?**", route =>
      fulfillJson(route, [
        { providerId: "deezer", artistId: "1", displayName: "Björk" },
        { providerId: "deezer", artistId: "2", displayName: "Björk Guðmundsdóttir & Tríó Guðmundar Ingólfssonar" },
      ]),
    );
    await page.goto("/#/preferences");
    const card = page.getByRole("region", { name: "Starting artists", exact: true });
    const picked = card.getByRole("list", { name: "Your starting artists" });
    await expect(picked.getByRole("listitem")).toHaveText(["Robyn"]);

    await card.getByRole("searchbox", { name: "Add an artist" }).fill("bjork");
    await card.getByRole("button", { name: "Add Björk", exact: true }).click();
    await expect(picked.getByRole("listitem")).toHaveText(["Robyn", "Björk"]);
    await expect(card.getByRole("searchbox", { name: "Add an artist" })).toHaveValue("");

    // A name no service lists can still be picked as written.
    await card.getByRole("searchbox", { name: "Add an artist" }).fill("The Knife");
    await card.getByRole("button", { name: "Add “The Knife” as written" }).click();
    await expect(picked.getByRole("listitem")).toHaveText(["Robyn", "Björk", "The Knife"]);
    await card.getByRole("searchbox", { name: "Add an artist" }).fill("Robyn");
    await expect(card.getByRole("button", { name: "Add “Robyn” as written" })).toBeDisabled();
    await card.getByRole("searchbox", { name: "Add an artist" }).fill("");
    await page.screenshot({
      path: `test-results/shots-uisettings/starting-artists-${width}-${theme}.png`,
      fullPage: true,
    });

    await card.getByRole("button", { name: "Remove Robyn" }).click();
    await expect(picked.getByRole("listitem")).toHaveText(["Björk", "The Knife"]);
    expect(writes).toEqual([
      ["Robyn", "Björk"],
      ["Robyn", "Björk", "The Knife"],
      ["Björk", "The Knife"],
    ]);
    if (width === 390) await expectContainedMobileGeometry(page);
    expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true);
  });
}

test("a listener with ten starting artists is told to remove one before adding", async ({ page }) => {
  await page.setViewportSize({ width: 1280, height: 900 });
  await mockShell(page, false, route =>
    fulfillJson(
      route,
      response({
        explicitFilter: "All",
        showExternalLabel: true,
        showExplicitLabel: true,
        revision: "current",
        usesHouseholdDefaults: true,
      }),
    ),
  );
  await page.route("**/api/admin/preferences/starting-artists", route =>
    fulfillJson(route, {
      names: Array.from({ length: 10 }, (_, index) => `Artist ${index + 1}`),
      maximum: 10,
      revision: 3,
    }),
  );
  await page.goto("/#/preferences");
  const card = page.getByRole("region", { name: "Starting artists", exact: true });
  await expect(card.getByRole("status")).toHaveText("That's 10, the most you can pick. Remove one to add another.");
  await expect(card.getByRole("searchbox")).toHaveCount(0);
});

test("listener autosaves each change and resets with the latest returned revision", async ({ page }) => {
  await page.setViewportSize({ width: 320, height: 844 });
  await page.emulateMedia({ colorScheme: "dark", reducedMotion: "reduce" });
  const writes: Array<{ method: string; body: Record<string, unknown> }> = [];
  let state: PreferenceState = {
    explicitFilter: "All",
    showExternalLabel: true,
    showExplicitLabel: true,
    revision: "revision-1",
    usesHouseholdDefaults: true,
  };
  await mockShell(page, false, async route => {
    const method = route.request().method();
    if (method === "GET") return fulfillJson(route, response(state));
    const body = route.request().postDataJSON() as Record<string, unknown>;
    writes.push({ method, body });
    if (method === "PUT") {
      expect(body.expectedRevision).toBe(state.revision);
      expect(body.explicitFilter).toBe("ExplicitOnly");
      state = {
        explicitFilter: String(body.explicitFilter),
        showExternalLabel: Boolean(body.showExternalLabel),
        showExplicitLabel: Boolean(body.showExplicitLabel),
        revision: `revision-${writes.length + 1}`,
        usesHouseholdDefaults: false,
      };
      return fulfillJson(route, response(state));
    }
    expect(method).toBe("DELETE");
    expect(body).toEqual({ expectedRevision: "revision-4" });
    state = {
      explicitFilter: "All",
      showExternalLabel: true,
      showExplicitLabel: true,
      revision: "revision-3",
      usesHouseholdDefaults: true,
    };
    return fulfillJson(route, response(state));
  });

  await page.goto("/");
  await page.getByRole("button", { name: "More destinations" }).click();
  await page.getByRole("link", { name: /Listening settings/ }).click();
  await expect(page).toHaveURL(/#\/settings\/listening$/);
  await expect(page.getByRole("heading", { name: "Settings", level: 1 })).toBeVisible();
  await expect(page.getByRole("heading", { name: "Listening", level: 2 })).toBeVisible();

  await chooseFilter(page, "Hide clean/edited versions");
  await expect(page.getByRole("switch", { name: "Show [A] for external tracks", exact: true })).toBeEnabled();
  await page.getByRole("switch", { name: "Show [A] for external tracks", exact: true }).click();
  await expect(page.getByRole("switch", { name: "Show [E] for explicit tracks", exact: true })).toBeEnabled();
  await page.getByRole("switch", { name: "Show [E] for explicit tracks", exact: true }).click();
  await expect(page.getByRole("status").filter({ hasText: "Listening preferences saved." }).last()).toBeVisible();
  await expect(page.getByText("Personal choices", { exact: true })).toBeVisible();

  await page.getByRole("button", { name: "Reset to household defaults" }).click();
  await expect(page.getByRole("status").filter({ hasText: "Household defaults restored." })).toBeVisible();
  await expect(page.getByRole("button", { name: "Explicit songs", exact: true })).toContainText("All");
  await expect(page.locator(".preferences-actions p")).toHaveText(
    /^Household default: all songs, external and explicit marks shown, (balanced start|fast start|best quality first)\.$/,
  );
  await expect(page.getByRole("switch", { name: "Show [A] for external tracks", exact: true })).toBeChecked();
  await expect(page.getByRole("switch", { name: "Show [E] for explicit tracks", exact: true })).toBeChecked();
  expect(writes.map(({ method }) => method)).toEqual(["PUT", "PUT", "PUT", "DELETE"]);
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);
});

test("background refreshes never show Saving or lock the controls when nothing changed", async ({ page }) => {
  await page.setViewportSize({ width: 1280, height: 844 });
  let reads = 0,
    writes = 0;
  await mockShell(page, false, async route => {
    if (route.request().method() !== "GET") {
      writes++;
      return fulfillJson(route, {});
    }
    if (++reads > 1) await new Promise(resolve => setTimeout(resolve, 1_500));
    return fulfillJson(
      route,
      response({
        explicitFilter: "All",
        showExternalLabel: true,
        showExplicitLabel: true,
        revision: "current",
        usesHouseholdDefaults: true,
      }),
    );
  });
  await page.goto("/#/preferences");
  const external = page.getByRole("switch", { name: "Show [A] for external tracks", exact: true });
  await expect(external).toBeEnabled();
  await expect(page.getByText("Changes save automatically", { exact: true })).toBeVisible();
  await page.evaluate(() => window.dispatchEvent(new Event("focus")));
  await expect.poll(() => reads).toBeGreaterThan(1);
  await expect(page.getByText("Saving…", { exact: true })).toHaveCount(0);
  await expect(page.getByText("Changes save automatically", { exact: true })).toBeVisible();
  await expect(external).toBeEnabled();
  await expect(page.locator(".preferences-view")).not.toHaveAttribute("aria-busy", "true");
  expect(writes).toBe(0);
  // The lyrics order is the household's, set in the source orders; there is no personal copy here.
  await expect(page.getByRole("region", { name: "Lyrics source order" })).toHaveCount(0);
});

test("administrator reloads a 409 conflict before saving against the refreshed revision", async ({ page }) => {
  await page.setViewportSize({ width: 1280, height: 800 });
  let getCount = 0;
  const putBodies: Array<Record<string, unknown>> = [];
  await mockShell(page, true, async route => {
    if (route.request().method() === "GET") {
      getCount++;
      return fulfillJson(
        route,
        response(
          getCount === 1
            ? {
                explicitFilter: "All",
                showExternalLabel: true,
                showExplicitLabel: true,
                revision: "revision-1",
                usesHouseholdDefaults: true,
              }
            : {
                explicitFilter: "LegacyMode",
                showExternalLabel: false,
                showExplicitLabel: true,
                revision: "revision-server",
                usesHouseholdDefaults: false,
              },
        ),
      );
    }
    const body = route.request().postDataJSON() as Record<string, unknown>;
    putBodies.push(body);
    if (putBodies.length === 1) return fulfillJson(route, { error: "Preferences changed." }, 409);
    return fulfillJson(
      route,
      response({
        explicitFilter: String(body.explicitFilter),
        showExternalLabel: Boolean(body.showExternalLabel),
        showExplicitLabel: Boolean(body.showExplicitLabel),
        revision: "revision-next",
        usesHouseholdDefaults: false,
      }),
    );
  });

  await page.goto("/");
  await page.getByRole("link", { name: "Your listening settings" }).click();
  await chooseFilter(page, "Clean only");
  await expect(page.locator(".preferences-view").getByRole("alert")).toContainText("changed in another session");
  await page.getByRole("button", { name: "Reload latest" }).click();
  await expect(page.getByRole("status").filter({ hasText: "Saved explicit filter: LegacyMode" })).toBeVisible();
  await expect(page.getByRole("button", { name: "Save preferences" })).toHaveCount(0);
  await chooseFilter(page, "Clean only");
  await expect(page.getByRole("status").filter({ hasText: "Listening preferences saved." }).last()).toBeVisible();

  expect(putBodies[0].expectedRevision).toBe("revision-1");
  expect(putBodies[1].expectedRevision).toBe("revision-server");
});

test("Undo restores one preference without replacing later choices", async ({ page }) => {
  let state: PreferenceState = {
    explicitFilter: "All",
    showExternalLabel: true,
    showExplicitLabel: true,
    revision: "revision-1",
    usesHouseholdDefaults: true,
  };
  const writes: Array<Record<string, unknown>> = [];
  await mockShell(page, false, async route => {
    if (route.request().method() === "GET") return fulfillJson(route, response(state));
    expect(route.request().method()).toBe("PUT");
    const body = route.request().postDataJSON() as Record<string, unknown>;
    expect(body.expectedRevision).toBe(state.revision);
    writes.push(body);
    state = {
      ...state,
      showExternalLabel: Boolean(body.showExternalLabel),
      showExplicitLabel: Boolean(body.showExplicitLabel),
      revision: `revision-${writes.length + 1}`,
      usesHouseholdDefaults: false,
    };
    return fulfillJson(route, response(state));
  });
  await page.goto("/#/preferences");
  const external = page.getByRole("switch", { name: "Show [A] for external tracks", exact: true });
  const explicit = page.getByRole("switch", { name: "Show [E] for explicit tracks", exact: true });
  await external.click();
  await expect(external).toBeEnabled();
  await explicit.click();
  await expect(explicit).toBeEnabled();
  // Repeat saves share one toast, and its Undo takes back only the latest change.
  const saved = page.getByRole("status").filter({ hasText: "Listening preferences saved." });
  await expect(saved).toHaveCount(1);
  await saved.getByRole("button", { name: "Undo", exact: true }).click();
  await expect(explicit).toBeChecked();
  await expect(external).not.toBeChecked();
  await expect.poll(() => writes.length).toBe(3);
  expect(writes[2]).toMatchObject({
    showExternalLabel: false,
    showExplicitLabel: true,
    expectedRevision: "revision-3",
  });
});

for (const administrator of [false, true]) {
  test(`quality autosave inherits the household limit for ${administrator ? "administrators" : "listeners"}`, async ({
    page,
  }) => {
    let state: PreferenceState = {
      explicitFilter: "All",
      showExternalLabel: true,
      showExplicitLabel: true,
      revision: "quality-1",
      usesHouseholdDefaults: false,
      householdQuality: "CdLossless",
    };
    const writes: Array<Record<string, unknown>> = [];
    await mockShell(page, administrator, async route => {
      if (route.request().method() === "GET") return fulfillJson(route, response(state));
      const body = route.request().postDataJSON() as Record<string, unknown>;
      expect(body.expectedRevision).toBe(state.revision);
      writes.push(body);
      state = { ...state, qualityLimit: String(body.qualityLimit), revision: `quality-${writes.length + 1}` };
      return fulfillJson(route, response(state));
    });
    await page.goto("/#/preferences");
    const quality = page.getByRole("button", { name: "Quality limit", exact: true });
    // The household limit sits on the same Playback page now, so there is no link to it.
    await expect(page.getByRole("link", { name: "Change the household limit", exact: true })).toHaveCount(0);
    await quality.click();
    await expect(page.getByRole("option", { name: "Best available", exact: true })).toHaveCount(0);
    await page.getByRole("option", { name: "High lossy · about 320 kbps", exact: true }).click();
    await expect(quality).toBeEnabled();
    await quality.click();
    await page.getByRole("option", { name: "Same as household · CD lossless · 16-bit/44.1 kHz", exact: true }).click();
    await expect.poll(() => writes.length).toBe(2);
    expect(writes.map(body => body.qualityLimit)).toEqual(["High", ""]);
    await expect(quality).toContainText("Same as household");
    await expect(page.getByRole("button", { name: "Save preferences", exact: true })).toHaveCount(0);
  });
}

async function chooseFilter(page: Page, label: string) {
  await page.getByRole("button", { name: "Explicit songs", exact: true }).click();
  await page.getByRole("option", { name: label, exact: true }).click();
}
