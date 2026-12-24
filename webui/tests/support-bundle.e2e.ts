import { expect, test, type Page, type Route } from "@playwright/test";
import { expectContainedMobileGeometry } from "./mobile-geometry";

const parts = [
  { name: "version.json", description: "Allstarr version, build and runtime", bytes: 412 },
  {
    name: "settings.json",
    description: "Deployment settings with every secret, address and identifier removed",
    bytes: 6 * 1024 + 300,
  },
  { name: "log.jsonl", description: "The last 500 log lines, redacted", bytes: 2 * 1024 ** 2 + 400 * 1024 },
];
const texts: Record<string, string> = {
  "version.json": JSON.stringify({ version: "3.0.0-beta.10", runtime: ".NET" }, null, 2),
  "settings.json": JSON.stringify(
    {
      backend: { type: "Jellyfin", url: "[redacted address]", apiKey: "[redacted]" },
      playback: { lastFmSimilarEnabled: true },
    },
    null,
    2,
  ),
  "log.jsonl": Array.from({ length: 30 }, (_, index) =>
    JSON.stringify({
      at: `2026-12-13T10:${String(index).padStart(2, "0")}:00Z`,
      level: "Warning",
      message: `A long redacted log line number ${index} that keeps going to check that wrapping keeps it inside the panel without a sideways scroll bar`,
    }),
  ).join("\n"),
};

async function reply(route: Route, data: unknown, status = 200) {
  return route.fulfill({ status, contentType: "application/json", body: JSON.stringify(data) });
}
async function mockBundle(page: Page) {
  const state = { previews: 0, partReads: [] as string[], failPart: "" };
  await page.route("**/api/admin/**", async route => {
    const path = new URL(route.request().url()).pathname;
    if (path === "/api/admin/auth/me")
      return reply(route, {
        authenticated: true,
        backend: "Jellyfin",
        user: { id: "viewer", name: "Viewer", isAdministrator: true },
      });
    if (path === "/api/admin/auth/oidc/status") return reply(route, { enabled: false });
    if (path === "/api/admin/onboarding/status")
      return reply(route, {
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
    if (path === "/api/admin/ui/schema") return reply(route, { configSections: [] });
    if (path === "/api/admin/config") return reply(route, {});
    if (path === "/api/admin/updates/stream")
      return route.fulfill({ contentType: "text/event-stream", body: ": fixture\n\n" });
    if (path === "/api/admin/storage")
      return reply(route, {
        storage: { provider: "Sqlite", readiness: "Ready" },
        restorePending: false,
        backups: [],
        backupPolicy: {
          enabled: true,
          timeUtc: "03:00",
          timeZone: "UTC",
          directory: "",
          dailyRetentionCount: 14,
          weeklyRetentionCount: 8,
          manualRetentionCount: 10,
          revision: "first",
        },
        backupStatus: {
          state: "idle",
          directoryState: "ready",
          activeJobId: null,
          lastSuccessAt: null,
          nextRunAt: "2026-12-14T03:00:00Z",
          lastBytes: null,
          lastFailure: null,
        },
      });
    if (path === "/api/admin/support-bundle") {
      state.previews++;
      return reply(route, {
        createdAt: "2026-12-13T10:30:00Z",
        parts,
        totalBytes: parts.reduce((sum, item) => sum + item.bytes, 0),
      });
    }
    if (path.startsWith("/api/admin/support-bundle/parts/")) {
      const name = decodeURIComponent(path.split("/").at(-1)!);
      state.partReads.push(name);
      if (state.failPart === name) return reply(route, { error: "That part is not in the support bundle." }, 404);
      return route.fulfill({
        status: 200,
        contentType: name.endsWith(".json") ? "application/json" : "text/plain",
        body: texts[name],
      });
    }
    return reply(route, {});
  });
  return state;
}

for (const width of [360, 768, 1280])
  for (const theme of ["light", "dark"] as const) {
    test(`Support bundle card and part viewer fit at ${width}px ${theme}`, async ({ page }) => {
      await page.setViewportSize({ width, height: 900 });
      await page.emulateMedia({ colorScheme: theme, reducedMotion: "reduce" });
      await mockBundle(page);
      await page.goto("/#/settings/health");
      const card = page.getByRole("region", { name: "Support bundle", exact: true });
      await expect(card).toContainText("settings.json");
      await expect(card).toContainText("412 bytes");
      await expect(card).toContainText("6.3 KB");
      await expect(card).toContainText("2.4 MB");
      await card.scrollIntoViewIfNeeded();
      await expectContainedMobileGeometry(page);
      await page.screenshot({ path: `test-results/shots-support-bundle/card-${width}-${theme}.png`, fullPage: true });
      await card.getByRole("button", { name: "View log.jsonl", exact: true }).click();
      const panel = page.getByRole("dialog", { name: "log.jsonl", exact: true });
      await expect(panel).toContainText("A long redacted log line number 29");
      await expectContainedMobileGeometry(page);
      await page.screenshot({ path: `test-results/shots-support-bundle/part-${width}-${theme}.png` });
    });
  }

test("Parts open from the keyboard, step through in order, and the zip downloads from one link", async ({ page }) => {
  // The panel slides in, and a click on a busy machine can land beside a button that is still moving.
  await page.emulateMedia({ reducedMotion: "reduce" });
  const state = await mockBundle(page);
  await page.goto("/#/settings/health");
  const card = page.getByRole("region", { name: "Support bundle", exact: true });
  const download = card.getByRole("link", { name: "Download zip", exact: true });
  await expect(download).toHaveAttribute("href", "/api/admin/support-bundle/download");
  await expect(download).toHaveAttribute("download", "");
  expect(state.partReads).toEqual([]);
  const opener = card.getByRole("button", { name: "View settings.json", exact: true });
  await opener.focus();
  await page.keyboard.press("Enter");
  const panel = page.getByRole("dialog", { name: "settings.json", exact: true });
  await expect(panel).toContainText("[redacted address]");
  await expect(panel).toContainText("Deployment settings with every secret");
  await panel.getByRole("button", { name: "Next part", exact: true }).click();
  await expect(page.getByRole("dialog", { name: "log.jsonl", exact: true })).toContainText("log line number 0");
  await page.getByRole("button", { name: "Previous part", exact: true }).click();
  await page.getByRole("button", { name: "Previous part", exact: true }).click();
  await expect(page.getByRole("dialog", { name: "version.json", exact: true })).toContainText("3.0.0-beta.10");
  expect(state.partReads).toEqual(["settings.json", "log.jsonl", "settings.json", "version.json"]);
  await page.keyboard.press("Escape");
  await expect(page.getByRole("dialog")).toHaveCount(0);
  await expect(opener).toBeFocused();

  state.failPart = "log.jsonl";
  await card.getByRole("button", { name: "View log.jsonl", exact: true }).click();
  await expect(page.getByRole("dialog", { name: "log.jsonl", exact: true }).getByRole("alert")).toContainText(
    "This part could not be read. Try again.",
  );
  await page.keyboard.press("Escape");
  const before = state.previews;
  await card.getByRole("button", { name: "Refresh support bundle", exact: true }).click();
  await expect.poll(() => state.previews).toBe(before + 1);
});
