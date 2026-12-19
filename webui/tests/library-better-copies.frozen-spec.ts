import { mkdir } from "node:fs/promises";
import { expect, test, type Page } from "@playwright/test";
import { mockApi } from "./app-api-mocks";
import { expectContainedMobileGeometry } from "./mobile-geometry";

// Better copies are frozen for 3.0, and the test run allows no skipped tests, so this spec is kept out of the run by its
// name (only *.e2e.ts files run); library-better-copies-frozen.e2e.ts checks the tab is gone. When the feature is
// switched back on (BETTER_COPIES_OFFERED in src/lib/library-better-copies.ts), rename this file back to
// library-better-copies.e2e.ts.
test.afterEach(async ({ page }) => {
  expect(await page.pageErrors()).toEqual([]);
});

const quality = {
  mp3: {
    format: "mp3",
    codec: "mp3",
    bitDepth: null,
    sampleRate: 44100,
    bitrate: 320,
    lossless: false,
    label: "MP3 320 kbps",
  },
  flac: {
    format: "flac",
    codec: "flac",
    bitDepth: 16,
    sampleRate: 44100,
    bitrate: null,
    lossless: true,
    label: "FLAC 16-bit/44.1 kHz",
  },
  hires: {
    format: "flac",
    codec: "flac",
    bitDepth: 24,
    sampleRate: 96000,
    bitrate: null,
    lossless: true,
    label: "FLAC 24-bit/96 kHz",
  },
};

function proposal(id: string, title: string, overrides: Record<string, unknown> = {}) {
  return {
    id,
    state: "proposed",
    libraryTrackId: `track-${id}`,
    backendItemId: `item-${id}`,
    recordingId: null,
    ownerUserId: "listener",
    ownerName: null,
    title,
    artist: "Daft Punk",
    album: "Random Access Memories",
    filePath: `/music/Daft Punk/Random Access Memories/${title}.mp3`,
    durationMilliseconds: 369000,
    current: quality.mp3,
    proposed: quality.hires,
    providerId: "qobuz",
    proposedDurationMilliseconds: 368600,
    reason: "lossless",
    reasonText: "Lossless instead of MP3 320 kbps.",
    evidence: ["identity", "isrc", "duration"],
    replaceable: true,
    notReplaceableReason: null,
    notReplaceableText: null,
    approvalFrom: "you",
    canApprove: true,
    canDismiss: true,
    canRestore: false,
    decidedByUserId: null,
    decidedAt: null,
    outcome: null,
    newFilePath: null,
    quarantineId: null,
    jobId: null,
    createdAt: "2026-12-14T09:00:00Z",
    updatedAt: "2026-12-14T09:00:00Z",
    ...overrides,
  };
}

async function mockCopies(page: Page) {
  const calls: string[] = [];
  let proposals = [
    proposal("11111111-1111-4111-8111-111111111111", "Get Lucky"),
    proposal("22222222-2222-4222-8222-222222222222", "Instant Crush", {
      current: quality.flac,
      reason: "bit-depth",
      reasonText: "24-bit instead of 16-bit.",
    }),
    proposal("33333333-3333-4333-8333-333333333333", "Doin' It Right", {
      canApprove: false,
      canDismiss: false,
      approvalFrom: "listener",
      ownerName: "Sam",
    }),
    proposal("44444444-4444-4444-8444-444444444444", "Lose Yourself to Dance", {
      state: "replaced",
      canApprove: false,
      canDismiss: false,
      canRestore: true,
      newFilePath: "/music/Daft Punk/Random Access Memories/Lose Yourself to Dance.flac",
      outcome: "Replaced on 14 Dec; the MP3 is in the holding folder.",
    }),
  ];
  await page.route("**/api/admin/library/better-copies?*", route =>
    route.fulfill({
      json: {
        proposals,
        counts: { proposed: 3, canApprove: 2, notReplaceable: 0, inProgress: 0, failed: 0 },
        scan: {
          lastScanAt: "2026-12-14T06:15:00Z",
          lastScanState: "Completed",
          running: false,
          nextScanAt: "2026-12-21T06:15:00Z",
          jobId: null,
        },
        canScan: true,
        csrfToken: "csrf-token",
      },
    }),
  );
  await page.route("**/api/admin/library/better-copies/*/approve", route => {
    calls.push(`approve ${route.request().headers()["x-allstarr-csrf"]}`);
    const id = route.request().url().split("/").at(-2)!;
    proposals = proposals.map(item =>
      item.id === id ? { ...item, state: "approved", canApprove: false, canDismiss: false } : item,
    );
    return route.fulfill({ json: proposals.find(item => item.id === id) });
  });
  await page.route("**/api/admin/library/better-copies/*/dismiss", route => {
    calls.push("dismiss");
    const id = route.request().url().split("/").at(-2)!;
    proposals = proposals.map(item =>
      item.id === id ? { ...item, state: "dismissed", canApprove: false, canDismiss: false } : item,
    );
    return route.fulfill({ json: proposals.find(item => item.id === id) });
  });
  return calls;
}

async function shot(page: Page, name: string, width: number, theme: "light" | "dark") {
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true);
  if (width <= 390) await expectContainedMobileGeometry(page);
  const folder = process.env.ALLSTARR_SCREENSHOT_DIR ?? "test-results/shots-better-copies";
  await mkdir(folder, { recursive: true });
  await page.screenshot({ path: `${folder}/${name}-${width}-${theme}.png` });
}

for (const width of [390, 1280])
  for (const theme of ["light", "dark"] as const) {
    test(`Better copies lists proposals and explains approval at ${width}px ${theme}`, async ({ page }) => {
      await page.setViewportSize({ width, height: 844 });
      await page.emulateMedia({ colorScheme: theme, reducedMotion: "reduce" });
      await page.addInitScript(value => localStorage.setItem("allstarr.theme", value), theme);
      await mockApi(page);
      await mockCopies(page);
      await page.goto("#/library/better-copies");
      await expect(page.getByRole("tab", { name: "Better copies" })).toHaveAttribute("aria-selected", "true");
      const list = page.getByRole("list", { name: "Songs with a better copy" });
      await expect(list.getByRole("listitem")).toHaveCount(2);
      await expect(list).toContainText("MP3 320 kbps → FLAC 24-bit/96 kHz");
      await shot(page, "better-copies-list", width, theme);
      await list.getByRole("button", { name: "Open Get Lucky by Daft Punk" }).click();
      const panel = page.getByRole("dialog", { name: "Get Lucky" });
      await panel.getByRole("button", { name: "Replace with better copy…" }).click();
      await expect(
        panel.getByRole("heading", { name: "Replace Get Lucky with the FLAC 24-bit/96 kHz copy?" }),
      ).toBeVisible();
      await expect(panel).toContainText("Nothing is deleted, and Restore puts it back.");
      await shot(page, "better-copies-confirm", width, theme);
    });
  }

test("Nothing changes until the listener confirms, and approval sends the page's anti-forgery token", async ({
  page,
}) => {
  await mockApi(page);
  const calls = await mockCopies(page);
  await page.goto("#/library/better-copies");
  const list = page.getByRole("list", { name: "Songs with a better copy" });
  await list.getByRole("button", { name: "Open Get Lucky by Daft Punk" }).click();
  const panel = page.getByRole("dialog", { name: "Get Lucky" });
  await panel.getByRole("button", { name: "Replace with better copy…" }).click();
  await panel.getByRole("button", { name: "Cancel", exact: true }).click();
  expect(calls).toEqual([]);
  await panel.getByRole("button", { name: "Replace with better copy…" }).click();
  await panel.getByRole("button", { name: "Approve and replace", exact: true }).click();
  await expect(page.getByText("Get Lucky is being replaced.", { exact: false })).toBeVisible();
  expect(calls).toEqual(["approve csrf-token"]);
  await page
    .getByRole("radiogroup", { name: "Better copy filters" })
    .getByRole("radio", { name: /Replacing/ })
    .click();
  await expect(page.getByRole("list", { name: "Songs with a better copy" })).toContainText("Get Lucky");
});

test("A song someone else added can only wait, and a replaced song offers its original back", async ({ page }) => {
  await mockApi(page);
  await mockCopies(page);
  await page.goto("#/library/better-copies");
  await page
    .getByRole("radiogroup", { name: "Better copy filters" })
    .getByRole("radio", { name: /Waiting/ })
    .click();
  await page.getByRole("button", { name: "Open Doin' It Right by Daft Punk" }).click();
  const waiting = page.getByRole("dialog", { name: "Doin' It Right" });
  await expect(waiting).toContainText("Only Sam can approve it.");
  await expect(waiting.getByRole("button", { name: "Replace with better copy…" })).toHaveCount(0);
  await waiting.getByRole("button", { name: "Close" }).first().click();
  await page.getByRole("radiogroup", { name: "Better copy filters" }).getByRole("radio", { name: /Done/ }).click();
  await page.getByRole("button", { name: "Open Lose Yourself to Dance by Daft Punk" }).click();
  await expect(
    page.getByRole("dialog", { name: "Lose Yourself to Dance" }).getByRole("button", { name: "Restore original" }),
  ).toBeVisible();
});
