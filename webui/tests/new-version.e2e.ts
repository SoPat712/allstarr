import { expect, test, type Page } from "@playwright/test";
import { mockApi, responses, schema } from "./app-api-mocks";

const releases = "https://github.com/SoPat712/allstarr/releases/tag";
const toggle = "Check for new versions";

test.afterEach(async ({ page }) => {
  expect(await page.pageErrors()).toEqual([]);
});

// The server's side of it: one version is out, "Not now" is remembered, and the switch turns the whole thing off.
async function mockVersions(
  page: Page,
  options: { administrator?: boolean; failHide?: boolean; unknown?: boolean } = {},
) {
  await mockApi(page);
  const state = { enabled: true, hidden: "", reads: 0, homes: 0, hides: [] as unknown[] };
  if (options.administrator === false)
    await page.route("**/api/admin/auth/me", route =>
      route.fulfill({
        json: {
          ...(responses["/api/admin/auth/me"] as object),
          user: { id: "listener", name: "Listener", isAdministrator: false },
        },
      }),
    );
  const answer = () => {
    const newest = state.enabled && !options.unknown ? "3.0.1" : null;
    return {
      enabled: state.enabled,
      running: "3.0.0",
      runningUrl: `${releases}/v3.0.0`,
      newest,
      newestUrl: newest && `${releases}/v${newest}`,
      newer: newest !== null,
      notice: newest !== null && state.hidden !== newest,
    };
  };
  await page.route("**/api/admin/new-version", route => {
    state.reads++;
    return route.fulfill({ json: answer() });
  });
  // Home gets the same facts with its overview.
  await page.route("**/api/admin/ui/home*", route => {
    state.homes++;
    return route.fulfill({
      json: {
        ...(responses["/api/admin/ui/home"] as object),
        newVersion: options.administrator === false ? null : answer(),
      },
    });
  });
  await page.route("**/api/admin/new-version/hide", route => {
    state.hides.push(route.request().postDataJSON());
    if (options.failHide) return route.fulfill({ status: 503, json: { error: "The settings are busy. Try again." } });
    state.hidden = route.request().postDataJSON().version;
    return route.fulfill({ json: answer() });
  });
  await page.route("**/api/admin/ui/schema", route =>
    route.fulfill({
      json: {
        ...schema,
        configSections: [
          ...schema.configSections,
          {
            id: "operator",
            label: "Library and retention",
            fields: [
              {
                key: "NEW_VERSION_CHECK_ENABLED",
                label: toggle,
                type: "toggle",
                valuePath: "operatorSettings.Updates:CheckEnabled",
              },
            ],
          },
        ],
      },
    }),
  );
  await page.route("**/api/admin/config", route => {
    if (route.request().method() === "POST") {
      const updates = route.request().postDataJSON().updates as Record<string, string>;
      state.enabled = updates.NEW_VERSION_CHECK_ENABLED === "true";
      return route.fulfill({ json: { updatedKeys: Object.keys(updates), requiresRestart: false } });
    }
    return route.fulfill({
      json: {
        ...(responses["/api/admin/config"] as object),
        operatorSettings: { "Updates:CheckEnabled": state.enabled },
      },
    });
  });
  return state;
}

const notice = (page: Page) => page.getByRole("region", { name: "New version", exact: true });

for (const width of [1440, 1024, 390])
  for (const theme of ["light", "dark"] as const)
    test(`A new version shows on Home and in Health at ${width}px ${theme}`, async ({ page }) => {
      await page.setViewportSize({ width, height: 900 });
      await page.emulateMedia({ colorScheme: theme, reducedMotion: "reduce" });
      await mockVersions(page);
      await page.goto("/#/");
      await expect(notice(page)).toContainText("Allstarr 3.0.1 is out");
      await expect(notice(page)).toContainText("This server runs 3.0.0.");
      await expect(notice(page).getByRole("link", { name: "Release notes" })).toHaveAttribute(
        "href",
        `${releases}/v3.0.1`,
      );
      await expect(page.getByRole("region", { name: "This week", exact: true })).toBeVisible();
      expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(width);
      await page.screenshot({ path: `test-results/new-version-home-${width}-${theme}.png`, fullPage: true });

      await page.goto("/#/settings/health");
      const card = page.getByRole("form", { name: "Allstarr version settings", exact: true });
      await expect(card.getByRole("link", { name: "Release notes for 3.0.0" })).toHaveAttribute(
        "href",
        `${releases}/v3.0.0`,
      );
      await expect(card.getByRole("link", { name: "Release notes for 3.0.1" })).toHaveAttribute(
        "href",
        `${releases}/v3.0.1`,
      );
      await expect(card.getByRole("switch", { name: toggle, exact: true })).toBeChecked();
      expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(width);
      await page.screenshot({ path: `test-results/new-version-health-${width}-${theme}.png`, fullPage: true });
    });

test("Not now hides that version for good and leaves it in Health", async ({ page }) => {
  const state = await mockVersions(page);
  await page.goto("/#/");
  await notice(page).getByRole("button", { name: "Not now", exact: true }).click();
  await expect(notice(page)).toHaveCount(0);
  expect(state.hides).toEqual([{ version: "3.0.1" }]);
  // It came with Home's overview; Home asks nothing extra for it.
  expect(state.reads).toBe(0);
  await page.reload();
  await expect(page.getByRole("region", { name: "This week", exact: true })).toBeVisible();
  await expect.poll(() => state.homes).toBeGreaterThan(1);
  await expect(notice(page)).toHaveCount(0);
  await page.goto("/#/settings/health");
  await expect(page.getByRole("link", { name: "Release notes for 3.0.1" })).toBeVisible();
});

test("The notice stays when it couldn't be hidden", async ({ page }) => {
  await mockVersions(page, { failHide: true });
  await page.goto("/#/");
  await notice(page).getByRole("button", { name: "Not now", exact: true }).click();
  await expect(page.getByText("The settings are busy. Try again.", { exact: true })).toBeVisible();
  await expect(notice(page).getByRole("button", { name: "Not now", exact: true })).toBeEnabled();
});

test("Turning the check off in Health takes the notice away", async ({ page }) => {
  await mockVersions(page);
  await page.goto("/#/settings/health");
  const card = page.getByRole("form", { name: "Allstarr version settings", exact: true });
  await expect(card.getByRole("link", { name: "Release notes for 3.0.1" })).toBeVisible();
  await card.getByRole("switch", { name: toggle, exact: true }).uncheck();
  await expect(card).toContainText("Not checked while this is off.");
  await expect(card.getByRole("link", { name: "Release notes for 3.0.1" })).toHaveCount(0);
  await expect(card.getByRole("link", { name: "Release notes for 3.0.0" })).toBeVisible();
  await page.goto("/#/");
  await expect(page.getByRole("region", { name: "This week", exact: true })).toBeVisible();
  await expect(notice(page)).toHaveCount(0);
});

test("Before the first answer Health says so and Home says nothing", async ({ page }) => {
  await mockVersions(page, { unknown: true });
  await page.goto("/#/settings/health");
  await expect(page.getByRole("form", { name: "Allstarr version settings", exact: true })).toContainText(
    "Not known yet. Allstarr asks once a day.",
  );
  await page.goto("/#/");
  await expect(page.getByRole("region", { name: "This week", exact: true })).toBeVisible();
  await expect(notice(page)).toHaveCount(0);
});

test("Listeners never see it", async ({ page }) => {
  const state = await mockVersions(page, { administrator: false });
  await page.goto("/#/");
  await expect(page.getByRole("region", { name: "Your week", exact: true })).toBeVisible();
  await expect(notice(page)).toHaveCount(0);
  expect(state.reads).toBe(0);
});
