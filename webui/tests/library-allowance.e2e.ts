import { expect, test, type Page } from "@playwright/test";
import type { PromotionAllowanceStatus, PromotionRun } from "../src/lib/library-promotion-api";
import type { HouseholdPromotionProfile, PromotionAllowance, PromotionProfile } from "../src/lib/promotion-profile-api";
import { waitForSettledOptions } from "./app-api-mocks";
import { mockForYou } from "./for-you-fixtures";
import { expectContainedMobileGeometry } from "./mobile-geometry";

const GiB = 1024 ** 3;
const profile: PromotionProfile = {
  namingScript: "%artist%/%title%.%_extension%",
  namingConfirmed: true,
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

async function settingsFixture(
  page: Page,
  allowance: PromotionAllowance = { requests: null, periodDays: 7, storageBytes: null },
) {
  await mockForYou(page, { admin: true });
  const state = {
    household: {
      values: structuredClone(profile),
      addWithoutApproval: "admins-and-trusted-listeners",
      allowance,
    } as HouseholdPromotionProfile,
    writes: [] as HouseholdPromotionProfile[],
  };
  await page.route("**/api/admin/library-promotions/**", async route => {
    const path = new URL(route.request().url()).pathname,
      method = route.request().method();
    if (path.endsWith("/folders")) return route.fulfill({ json: { available: true, reason: null, folders: [] } });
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
    if (path.endsWith("/naming/detect")) return route.fulfill({ status: 404, json: { error: "Not found" } });
    if (path.endsWith("/preview"))
      return route.fulfill({
        json: {
          script: route.request().postDataJSON().script,
          scriptOnly: false,
          tokens: [],
          examples: [],
          errors: [],
        },
      });
    if (path.endsWith("/household")) {
      if (method === "PUT") {
        const body = route.request().postDataJSON() as HouseholdPromotionProfile;
        state.writes.push(body);
        state.household = { ...body, allowance: body.allowance ?? state.household.allowance };
      }
      return route.fulfill({ json: state.household });
    }
    return route.fulfill({ json: { values: profile, householdDefault: state.household, usesHouseholdDefault: false } });
  });
  await page.goto("/#/settings/adding-to-library");
  await expect(page.getByRole("heading", { name: "How added files are named" })).toBeVisible();
  return state;
}

async function choose(page: Page, label: string, option: string) {
  await page.getByRole("button", { name: label, exact: true }).click();
  // The list slides open; an option picked while it moves can land on its neighbour.
  await waitForSettledOptions(page.getByRole("listbox"), option);
  await page.getByRole("option", { name: option, exact: true }).click();
}

test("An administrator sets each listener's allowance in the household default", async ({ page }) => {
  const state = await settingsFixture(page);
  await expect(page.getByRole("heading", { name: "Each listener's allowance" })).toHaveCount(0);
  await page.getByRole("radio", { name: "Household default", exact: true }).click();
  const card = page.getByRole("region", { name: "Each listener's allowance" });
  await expect(card).toContainText("Off: no limit on what listeners add");
  const limit = card.getByRole("switch", { name: "Limit what listeners add" });
  await limit.click();
  await expect.poll(() => state.writes.at(-1)?.allowance).toEqual({ requests: 10, periodDays: 7, storageBytes: null });
  await expect(card).toContainText("10 additions per listener every week");

  const additions = card.getByRole("spinbutton", { name: "Additions per listener" });
  await additions.fill("0");
  await additions.press("Enter");
  await expect(card.getByRole("alert")).toContainText("Choose 1 to 10,000 additions");
  await expect(additions).toHaveAttribute("aria-invalid", "true");
  const writes = state.writes.length;
  await additions.fill("3");
  await additions.press("Enter");
  await expect(card.getByRole("alert")).toHaveCount(0);
  await expect.poll(() => state.writes.at(-1)?.allowance).toEqual({ requests: 3, periodDays: 7, storageBytes: null });
  expect(state.writes.length).toBe(writes + 1);

  await choose(page, "Storage per listener", "5 GB");
  await expect
    .poll(() => state.writes.at(-1)?.allowance)
    .toEqual({ requests: 3, periodDays: 7, storageBytes: 5 * GiB });
  await choose(page, "Allowance window", "30 days");
  await expect
    .poll(() => state.writes.at(-1)?.allowance)
    .toEqual({ requests: 3, periodDays: 30, storageBytes: 5 * GiB });
  await expect(card).toContainText("3 additions and 5 GB of files per listener every 30 days");
  // The rest of the profile goes along unchanged.
  expect(state.writes.at(-1)).toMatchObject({ values: profile, addWithoutApproval: "admins-and-trusted-listeners" });

  // From the keyboard: turning it off keeps the window, and turning it on again restores the last limits.
  await limit.focus();
  await page.keyboard.press("Space");
  await expect
    .poll(() => state.writes.at(-1)?.allowance)
    .toEqual({ requests: null, periodDays: 30, storageBytes: null });
  await expect(card.getByRole("spinbutton", { name: "Additions per listener" })).toHaveCount(0);
  await page.keyboard.press("Space");
  await expect
    .poll(() => state.writes.at(-1)?.allowance)
    .toEqual({ requests: 3, periodDays: 30, storageBytes: 5 * GiB });
});

test("A saved allowance outside the usual choices shows as it is", async ({ page }) => {
  await settingsFixture(page, { requests: 25, periodDays: 45, storageBytes: 3 * GiB });
  await page.getByRole("radio", { name: "Household default", exact: true }).click();
  const card = page.getByRole("region", { name: "Each listener's allowance" });
  await expect(card.getByRole("spinbutton", { name: "Additions per listener" })).toHaveValue("25");
  await expect(card.getByRole("button", { name: "Storage per listener", exact: true })).toContainText("3 GB");
  await expect(card.getByRole("button", { name: "Allowance window", exact: true })).toContainText("45 days");
  await page.getByRole("radio", { name: "Your profile", exact: true }).click();
  await expect(card).toHaveCount(0);
});

const runId = "50000000-0000-4000-8000-000000000001",
  waitingId = "60000000-0000-4000-8000-000000000001";
function activeRun(): PromotionRun {
  const soon = new Date(Date.now() + 20 * 60_000).toISOString();
  return {
    id: runId,
    title: "Open skies",
    artist: "North",
    unit: "album",
    counts: { total: 2, added: 0, needsLook: 0 },
    state: "active",
    startedAt: new Date().toISOString(),
    step: "Acquire",
    outcome: "Running",
    tracks: [
      {
        recordingId: "r1",
        song: { title: "Blue morning", artist: "North", album: "Open skies", track: 1 },
        step: "Acquire",
        outcome: "Queued",
        reason: "Waiting for a download",
        steps: [],
        waitingUntil: soon,
      },
      {
        recordingId: "r2",
        song: { title: "Golden hour", artist: "North", album: "Open skies", track: 2 },
        step: "Acquire",
        outcome: "Running",
        reason: "Downloading",
        steps: [{ name: "Acquire", outcome: "Running", reason: "Downloading" }],
      },
    ],
  };
}

async function listenerFixture(page: Page, allowance: PromotionAllowanceStatus) {
  await mockForYou(page, { admin: false });
  const state = {
    waiting: [
      {
        id: waitingId,
        requesterUserId: "listener",
        recordingId: "70000000-0000-4000-8000-000000000001",
        title: "Warm light",
        artist: "Mira",
        songCount: 9,
        unit: "album",
        state: "waiting",
        createdAt: "2026-12-13T10:00:00Z",
      },
    ],
    cancels: [] as string[],
  };
  await page.route("**/api/admin/library-promotions**", async route => {
    const url = new URL(route.request().url()),
      path = url.pathname,
      method = route.request().method();
    if (path.endsWith("/allowance")) return route.fulfill({ json: allowance });
    if (path.endsWith("/requests"))
      return route.fulfill({ json: url.searchParams.get("state") === "waiting" ? state.waiting : [] });
    if (path.endsWith(`/requests/${waitingId}/cancel`) && method === "POST") {
      state.cancels.push(waitingId);
      state.waiting = [];
      allowance.waiting = 0;
      return route.fulfill({
        json: {
          id: waitingId,
          state: "cancelled",
          title: "Warm light",
          artist: "Mira",
          songCount: 9,
          unit: "album",
          createdAt: "2026-12-13T10:00:00Z",
          requesterUserId: "listener",
          recordingId: "70000000-0000-4000-8000-000000000001",
        },
      });
    }
    if (path.endsWith(`/requests/${waitingId}`)) return route.fulfill({ json: state.waiting[0] });
    if (path.endsWith(`/${runId}`)) return route.fulfill({ json: activeRun() });
    if (path === "/api/admin/library-promotions") {
      const added = url.searchParams.get("state") === "added";
      return route.fulfill({
        json: {
          items: added ? [] : [activeRun()],
          nextCursor: null,
          counts: { active: 1, needsLook: 0, added: 0, all: 1, addedToday: 0 },
        },
      });
    }
    return route.fulfill({ json: {} });
  });
  return state;
}

const usedUp = (): PromotionAllowanceStatus => ({
  limited: true,
  used: 5,
  limit: 5,
  usedBytes: 6 * GiB,
  storageBytes: 10 * GiB,
  periodDays: 7,
  freesAt: "2026-12-15T15:00:00Z",
  waiting: 1,
  usedUp: true,
});

test("A listener sees their allowance, what waits for it, and when a paced song starts", async ({ page }) => {
  const state = await listenerFixture(page, usedUp());
  await page.goto("/#/library/to-library");
  const meter = page.getByRole("region", { name: "Your allowance", exact: true });
  await expect(meter).toContainText("Your allowance · every week");
  await expect(meter).toContainText("Used up");
  await expect(meter).toContainText("5 of 5 additions");
  await expect(meter).toContainText("6 GB of 10 GB");
  await expect(meter).toContainText("Room frees up Dec 15");
  await expect(meter).toContainText("1 addition waits for room and starts by itself then.");
  await expect(meter.getByRole("img", { name: "Additions: 5 of 5 additions" })).toBeVisible();

  const waiting = page.getByRole("region", { name: "Waiting for your allowance" });
  await expect(waiting).toContainText("Warm light");
  await expect(waiting).toContainText("starts by itself when your allowance frees up");
  await expect(page.locator(".promotion-list")).toContainText(/0 of 2 songs added · next song starts/);

  await page.getByRole("button", { name: "Open Open skies" }).click();
  const panel = page.getByRole("dialog", { name: "Open skies" });
  await expect(panel).toContainText("Waiting its turn");
  await expect(panel).toContainText(/Waiting its turn on a paced account · starts/);
  await page.keyboard.press("Escape");
  await expect(panel).toHaveCount(0);

  await waiting.getByRole("button", { name: "Cancel Warm light" }).click();
  await expect(page.getByText("Request cancelled.")).toBeVisible();
  expect(state.cancels).toEqual([waitingId]);
  await expect(page.getByRole("region", { name: "Waiting for your allowance" })).toHaveCount(0);
});

test("A listener without an allowance sees no meter", async ({ page }) => {
  await listenerFixture(page, {
    limited: false,
    used: 0,
    limit: null,
    usedBytes: 0,
    storageBytes: null,
    periodDays: 7,
    freesAt: null,
    waiting: 0,
    usedUp: false,
  });
  await page.goto("/#/library/to-library");
  await expect(page.getByRole("heading", { name: "Adding to your library" })).toBeVisible();
  await expect(page.locator(".promotion-list")).toContainText("Open skies");
  await expect(page.getByRole("region", { name: "Your allowance", exact: true })).toHaveCount(0);
});

for (const width of [360, 768, 1280])
  for (const theme of ["light", "dark"] as const) {
    test(`Allowance settings and meter fit at ${width}px ${theme}`, async ({ page }) => {
      await page.setViewportSize({ width, height: 900 });
      await page.emulateMedia({ colorScheme: theme, reducedMotion: "reduce" });
      await settingsFixture(page, { requests: 5, periodDays: 7, storageBytes: 10 * GiB });
      await page.getByRole("radio", { name: "Household default", exact: true }).click();
      const card = page.getByRole("region", { name: "Each listener's allowance" });
      await card.scrollIntoViewIfNeeded();
      await expect(card.getByRole("spinbutton", { name: "Additions per listener" })).toHaveValue("5");
      expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);
      if (width === 360) await expectContainedMobileGeometry(page);
      await card.screenshot({ path: `test-results/shots-ui-wanted/allowance-settings-${width}-${theme}.png` });

      await page.unrouteAll({ behavior: "ignoreErrors" });
      await listenerFixture(page, usedUp());
      await page.goto("/#/library/to-library");
      await expect(page.getByRole("region", { name: "Your allowance", exact: true })).toContainText("5 of 5 additions");
      await expect(page.getByRole("region", { name: "Waiting for your allowance" })).toBeVisible();
      expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);
      if (width === 360) await expectContainedMobileGeometry(page);
      await page.screenshot({
        path: `test-results/shots-ui-wanted/allowance-meter-${width}-${theme}.png`,
        fullPage: true,
      });
    });
  }
