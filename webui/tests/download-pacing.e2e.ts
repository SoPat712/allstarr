import { expect, test, type Page } from "@playwright/test";
import type { DownloadPacing } from "../src/lib/download-pacing";
import { mockForYou } from "./for-you-fixtures";
import { expectContainedMobileGeometry } from "./mobile-geometry";

const family = "80000000-0000-4000-8000-000000000001",
  robin = "80000000-0000-4000-8000-000000000002",
  apple = "80000000-0000-4000-8000-000000000003";
const defaults: Record<string, [number, number]> = {
  qobuz: [30, 400],
  deezer: [30, 400],
  "apple-musickit": [60, 200],
  "community-store": [0, 0],
};

function initial(): DownloadPacing {
  const soon = new Date(Date.now() + 25_000).toISOString(),
    earlier = new Date(Date.now() - 5 * 60_000).toISOString();
  return {
    services: [
      {
        providerId: "apple-musickit",
        name: "Apple Music",
        gapSeconds: 60,
        dailyLimit: 200,
        isDefault: true,
        defaultGapSeconds: 60,
        defaultDailyLimit: 200,
      },
      {
        providerId: "community-store",
        name: "Community store with a long extension name",
        gapSeconds: 0,
        dailyLimit: 0,
        isDefault: true,
        defaultGapSeconds: 0,
        defaultDailyLimit: 0,
      },
      {
        providerId: "deezer",
        name: "Deezer",
        gapSeconds: 120,
        dailyLimit: 100,
        isDefault: false,
        defaultGapSeconds: 30,
        defaultDailyLimit: 400,
      },
      {
        providerId: "qobuz",
        name: "Qobuz",
        gapSeconds: 30,
        dailyLimit: 400,
        isDefault: true,
        defaultGapSeconds: 30,
        defaultDailyLimit: 400,
      },
    ],
    accounts: [
      {
        providerId: "qobuz",
        providerAccountId: family,
        lastStartAt: earlier,
        nextStartAt: soon,
        waiting: 12,
        startsToday: 37,
      },
      {
        providerId: "deezer",
        providerAccountId: robin,
        lastStartAt: null,
        nextStartAt: null,
        waiting: 0,
        startsToday: 0,
      },
    ],
    stopped: [
      {
        providerId: "apple-musickit",
        providerAccountId: apple,
        reason: "This account now sends 30-second previews instead of whole songs.",
        stoppedAt: new Date(Date.now() - 3 * 3_600_000).toISOString(),
      },
    ],
  };
}

async function mockPacing(page: Page, options: { empty?: boolean } = {}) {
  await mockForYou(page, { admin: true });
  const state = {
    pacing: options.empty ? ({ services: [], accounts: [], stopped: [] } as DownloadPacing) : initial(),
    puts: [] as { providerId: string; body: unknown }[],
    resumes: [] as unknown[],
  };
  await page.route("**/api/admin/provider-accounts", route =>
    route.fulfill({
      json: {
        audienceUsers: [],
        accounts: [
          {
            id: family,
            providerId: "qobuz",
            displayName: "Qobuz",
            customLabel: "Family plan",
            scope: "Shared",
            canManage: true,
            enabled: true,
            revision: 1,
          },
          {
            id: robin,
            providerId: "deezer",
            displayName: "Deezer",
            ownerDisplayName: "Robin Lake",
            scope: "Personal",
            canManage: true,
            enabled: true,
            revision: 1,
          },
          {
            id: apple,
            providerId: "apple-musickit",
            displayName: "Apple Music",
            ownerDisplayName: "Avery Quinn",
            scope: "Personal",
            canManage: true,
            enabled: true,
            revision: 1,
          },
        ],
      },
    }),
  );
  await page.route("**/api/admin/downloads/pacing**", async route => {
    const path = new URL(route.request().url()).pathname,
      method = route.request().method();
    if (path.endsWith("/resume") && method === "POST") {
      const body = route.request().postDataJSON();
      state.resumes.push(body);
      state.pacing.stopped = state.pacing.stopped.filter(
        item => item.providerId !== body.providerId || item.providerAccountId !== body.providerAccountId,
      );
      return route.fulfill({ json: state.pacing });
    }
    const put = path.match(/\/pacing\/([^/]+)$/);
    if (put && method === "PUT") {
      const providerId = decodeURIComponent(put[1]),
        body = route.request().postDataJSON() as { gapSeconds: number; dailyLimit: number } | null;
      state.puts.push({ providerId, body });
      const [gapSeconds, dailyLimit] = body ? [body.gapSeconds, body.dailyLimit] : defaults[providerId];
      state.pacing.services = state.pacing.services.map(item =>
        item.providerId === providerId ? { ...item, gapSeconds, dailyLimit, isDefault: body === null } : item,
      );
      return route.fulfill({ json: state.pacing });
    }
    return route.fulfill({ json: state.pacing });
  });
  await page.goto("/#/settings/library");
  await expect(page.getByRole("heading", { name: "Download pacing" })).toBeVisible();
  return state;
}

const card = (page: Page) => page.getByRole("region", { name: "Download pacing" });
const row = (page: Page, name: string) => card(page).getByRole("group", { name, exact: true });

test("Shows each service's pacing, its accounts and the default", async ({ page }) => {
  await mockPacing(page);
  await expect(row(page, "Qobuz")).toContainText("A start every 30 s, up to 400 a day (default)");
  await expect(row(page, "Qobuz")).toContainText("Family plan");
  await expect(row(page, "Qobuz")).toContainText(
    /Last start 5 minutes ago · next in \d+ seconds · 12 waiting · 37 of 400 today/,
  );
  await expect(row(page, "Deezer")).toContainText(
    "A start every 2 min, up to 100 a day. Default: a start every 30 s, up to 400 a day",
  );
  await expect(row(page, "Deezer")).toContainText("Deezer (Robin Lake)");
  await expect(row(page, "Deezer")).toContainText("No start yet · 0 of 100 today");
  await expect(row(page, "Community store with a long extension name")).toContainText("Not paced (default)");
  await expect(row(page, "Qobuz").getByRole("button", { name: /Use the default/ })).toHaveCount(0);
  await expect(row(page, "Deezer").getByRole("button", { name: "Use the default pacing for Deezer" })).toBeVisible();
});

test("Saves a service's pacing, undoes it and returns to the default", async ({ page }) => {
  const state = await mockPacing(page);
  const gap = row(page, "Qobuz").getByRole("spinbutton", { name: "Seconds between starts on Qobuz" });
  await gap.fill("45");
  await gap.press("Enter");
  await expect(page.getByText("Qobuz pacing saved.")).toBeVisible();
  expect(state.puts).toEqual([{ providerId: "qobuz", body: { gapSeconds: 45, dailyLimit: 400 } }]);
  await expect(row(page, "Qobuz")).toContainText(
    "A start every 45 s, up to 400 a day. Default: a start every 30 s, up to 400 a day",
  );
  await page.getByRole("button", { name: "Undo" }).click();
  await expect.poll(() => state.puts.at(-1)).toEqual({ providerId: "qobuz", body: null });
  await expect(row(page, "Qobuz")).toContainText("(default)");
  await expect(gap).toHaveValue("30");

  const daily = row(page, "Deezer").getByRole("spinbutton", { name: "Starts a day on Deezer" });
  await daily.fill("10001");
  await daily.press("Enter");
  await expect(row(page, "Deezer").getByRole("alert")).toContainText("Choose 0 to 10,000 starts a day");
  await expect(daily).toHaveAttribute("aria-invalid", "true");
  expect(state.puts).toHaveLength(2);
  await daily.fill("0");
  await daily.press("Enter");
  await expect
    .poll(() => state.puts.at(-1))
    .toEqual({ providerId: "deezer", body: { gapSeconds: 120, dailyLimit: 0 } });
  await expect(row(page, "Deezer")).toContainText("A start every 2 min, no daily limit");
  await expect(row(page, "Deezer").getByRole("alert")).toHaveCount(0);
  await row(page, "Deezer").getByRole("button", { name: "Use the default pacing for Deezer" }).click();
  await expect.poll(() => state.puts.at(-1)).toEqual({ providerId: "deezer", body: null });
  await expect(page.getByText("Deezer uses its default pacing again.")).toBeVisible();
  await expect(row(page, "Deezer").getByRole("button", { name: /Use the default/ })).toHaveCount(0);
});

test("A stopped account says why and resumes", async ({ page }) => {
  const state = await mockPacing(page);
  const stopped = card(page).getByRole("group", { name: /Downloads stopped on one account/ });
  await expect(stopped).toContainText("Apple Music · Apple Music (Avery Quinn)");
  await expect(stopped).toContainText(
    "This account now sends 30-second previews instead of whole songs. Stopped 3 hours ago.",
  );
  await stopped.getByRole("button", { name: "Resume downloads from Apple Music (Avery Quinn) on Apple Music" }).click();
  await expect(page.getByText("Downloads from Apple Music (Avery Quinn) on Apple Music start again.")).toBeVisible();
  expect(state.resumes).toEqual([{ providerId: "apple-musickit", providerAccountId: apple }]);
  await expect(card(page).getByRole("group", { name: /Downloads stopped/ })).toHaveCount(0);
});

test("Pacing is set from the keyboard", async ({ page }) => {
  const state = await mockPacing(page);
  const gap = row(page, "Qobuz").getByRole("spinbutton", { name: "Seconds between starts on Qobuz" });
  await gap.focus();
  await page.keyboard.press("Tab");
  const daily = row(page, "Qobuz").getByRole("spinbutton", { name: "Starts a day on Qobuz" });
  await expect(daily).toBeFocused();
  await page.keyboard.press("ArrowUp");
  await page.keyboard.press("Tab");
  await expect
    .poll(() => state.puts.at(-1))
    .toEqual({ providerId: "qobuz", body: { gapSeconds: 30, dailyLimit: 401 } });
  await expect(row(page, "Qobuz").getByRole("button", { name: "Use the default pacing for Qobuz" })).toBeVisible();
});

test("Without download services the card says where to add one", async ({ page }) => {
  await mockPacing(page, { empty: true });
  await expect(card(page)).toContainText("No download services yet");
  await expect(card(page).getByRole("link", { name: "Open Sources" })).toHaveAttribute("href", "#/sources/services");
});

for (const width of [360, 768, 1280])
  for (const theme of ["light", "dark"] as const) {
    test(`Download pacing fits at ${width}px ${theme}`, async ({ page }) => {
      await page.setViewportSize({ width, height: 900 });
      await page.emulateMedia({ colorScheme: theme, reducedMotion: "reduce" });
      await mockPacing(page);
      await expect(row(page, "Qobuz")).toContainText("Family plan");
      await card(page).scrollIntoViewIfNeeded();
      expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth)).toBe(true);
      if (width === 360) await expectContainedMobileGeometry(page);
      await card(page).screenshot({ path: `test-results/shots-ui-wanted/pacing-card-${width}-${theme}.png` });
      await page.screenshot({ path: `test-results/shots-ui-wanted/pacing-page-${width}-${theme}.png`, fullPage: true });
    });
  }
