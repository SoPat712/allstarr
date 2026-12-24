import { expect, test, type Locator, type Page } from "@playwright/test";
import { mockApi, schema } from "./app-api-mocks";
import type { ExtensionPackage } from "../src/lib/api";

test.afterEach(async ({ page }) => {
  expect(await page.pageErrors()).toEqual([]);
});

const pkg = (overrides: Partial<ExtensionPackage> = {}): ExtensionPackage => ({
  id: "one",
  extensionId: "lumen-audio",
  displayName: "Lumen Audio",
  version: "1.0.0",
  author: "Example publisher",
  description: "Search the catalog and stream songs from your connected account.",
  lifecycle: "active",
  state: "active",
  active: true,
  installed: true,
  permissionReviewRequired: false,
  hasPermissions: true,
  capabilities: ["metadata", "streaming"],
  registryId: "registry",
  updatesItself: false,
  stagedAt: "2026-01-01",
  revision: 4,
  ...overrides,
});

const waiting = pkg({
  id: "two",
  version: "2.0.0",
  state: "reviewrequired",
  active: false,
  installed: false,
  permissionReviewRequired: true,
  previousPackageId: "one",
  stagedAt: "2026-02-01",
  revision: 1,
});

async function mockUpdates(page: Page, packages: ExtensionPackage[], refuse = "") {
  await mockApi(page);
  const state = { packages, newExtensions: false, refuse, calls: [] as string[] };
  await page.route("**/api/admin/ui/schema", route =>
    route.fulfill({
      json: {
        ...schema,
        providers: schema.providers.map(item =>
          item.id === "lumen-audio" ? { ...item, implementationOrigin: "extension" } : item,
        ),
      },
    }),
  );
  await page.route("**/api/admin/extensions/packages", route => route.fulfill({ json: state.packages }));
  await page.route("**/api/admin/extensions/registries", route =>
    route.fulfill({
      json: [
        {
          id: "registry",
          name: "Example catalog",
          registryUrl: "https://catalog.example.test/index.json",
          enabled: true,
          revision: 1,
        },
      ],
    }),
  );
  await page.route("**/api/admin/extensions/packages/*/permissions", route =>
    route.fulfill({
      json: [
        {
          id: "network",
          permissionKind: "network",
          permissionValue: "https://api.example.test/",
          required: true,
          decision: "approved",
        },
        ...(route.request().url().includes("/two/")
          ? [
              {
                id: "added",
                permissionKind: "network",
                permissionValue: "https://second.example.test/",
                required: true,
                decision: "pending",
              },
            ]
          : []),
      ],
    }),
  );
  await page.route("**/api/admin/extensions/packages/one/updates", route => {
    const { enabled, expectedRevision } = route.request().postDataJSON();
    state.calls.push(`one:${enabled}:${expectedRevision}`);
    if (state.refuse) return route.fulfill({ status: 409, json: { error: state.refuse } });
    state.packages = state.packages.map(item =>
      item.id === "one" ? { ...item, updatesItself: enabled, revision: item.revision + 1 } : item,
    );
    return route.fulfill({ json: state.packages.find(item => item.id === "one") });
  });
  await page.route("**/api/admin/extensions/updates", route => {
    if (route.request().method() === "PUT") {
      state.newExtensions = route.request().postDataJSON().newExtensions;
      state.calls.push(`new:${state.newExtensions}`);
    }
    return route.fulfill({ json: { newExtensions: state.newExtensions } });
  });
  return state;
}

const card = (page: Page) => page.getByRole("region", { name: "Extension", exact: true });
const ownSwitch = (page: Page) => card(page).getByRole("switch", { name: "Lumen Audio: update by itself" });

// The extension's card is in the page's fold, with the service's settings and accounts.
async function openCard(page: Page) {
  await page.goto("/#/sources/services/lumen-audio");
  const fold = page.locator("details.source-more");
  await expect(fold).toBeVisible();
  if ((await fold.getAttribute("open")) === null) await fold.locator("summary").first().click();
  await expect(card(page)).toBeVisible();
}

/** The heading, the package and the switch's row share one left edge, and the switch is beside its label. */
async function expectAlignedRow(page: Page) {
  const box = async (target: Locator) => (await target.boundingBox())!;
  const heading = await box(card(page).getByRole("heading", { name: "Extension", exact: true }));
  const packageRow = await box(card(page).locator(".extension-layout"));
  const row = card(page).locator(".settings-row");
  const label = await box(row.getByText("Update by itself", { exact: true }));
  const help = await box(row.locator("small"));
  const toggle = await box(ownSwitch(page));
  expect(Math.abs(packageRow.x - heading.x)).toBeLessThanOrEqual(1);
  expect(Math.abs(label.x - heading.x)).toBeLessThanOrEqual(1);
  expect(toggle.x).toBeGreaterThanOrEqual(help.x + help.width);
  expect(toggle.y).toBeLessThan(help.y + help.height);
  // The usual row spacing above the label, with a divider.
  expect(label.y - (packageRow.y + packageRow.height)).toBeLessThanOrEqual(48);
  expect(await row.evaluate(element => getComputedStyle(element).borderTopWidth)).toBe("1px");
}

for (const width of [1440, 1024, 390])
  for (const theme of ["light", "dark"] as const)
    test(`An extension updates itself and says when it needs a review at ${width}px ${theme}`, async ({ page }) => {
      await page.setViewportSize({ width, height: 900 });
      await page.emulateMedia({ colorScheme: theme, reducedMotion: "reduce" });
      const state = await mockUpdates(page, [pkg()]);
      const shot = async (name: string) => {
        expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(width);
        await page.screenshot({ path: `test-results/extension-updates-${name}-${width}-${theme}.png` });
      };

      await openCard(page);
      await expect(ownSwitch(page)).not.toBeChecked();
      await ownSwitch(page).click();
      await expect(page.getByText("Lumen Audio updates itself from now on.")).toBeVisible();
      await expect(ownSwitch(page)).toBeChecked();
      expect(state.calls).toEqual(["one:true:4"]);
      await expectAlignedRow(page);
      await page.getByRole("button", { name: "Dismiss notification", exact: true }).click();
      await card(page).locator(".settings-row").scrollIntoViewIfNeeded();
      await shot("switch");

      state.packages = [waiting, ...state.packages];
      await page.goto("/#/sources/services");
      const row = page.getByRole("list", { name: "Extensions", exact: true }).getByRole("listitem");
      await expect(row).toContainText("Update needs your review · 1.0.0 → 2.0.0");
      await shot("list");
      await row.getByRole("button", { name: "Review", exact: true }).click();
      const review = page.getByRole("dialog", { name: "Review permissions" });
      await expect(review.getByText("Update from 1.0.0 to 2.0.0")).toBeVisible();
      await expect(review.getByText("second.example.test").first()).toBeVisible();
      await review.getByRole("button", { name: "Close review" }).click();

      await openCard(page);
      await expect(card(page)).toContainText("Update needs your review. Version 1.0.0 keeps running until then.");
      // The switch is the installed version's, also while the next one waits.
      await expect(ownSwitch(page)).toBeChecked();
      await card(page).scrollIntoViewIfNeeded();
      await shot("review");

      await page.goto("/#/sources/services");
      await page.getByRole("button", { name: "Add extension", exact: true }).click();
      const dialog = page.getByRole("dialog", { name: "Add an extension" });
      await dialog.getByRole("tab", { name: /Manage catalogs/ }).click();
      const everyNew = dialog.getByRole("switch", { name: "New extensions update by themselves" });
      await expect(everyNew).not.toBeChecked();
      await everyNew.click();
      await expect(page.getByText("New extensions update themselves.")).toBeVisible();
      await expect(everyNew).toBeChecked();
      expect(state.calls).toEqual(["one:true:4", "new:true"]);
      // A full dialog scrolls; it doesn't squeeze the card.
      const updates = dialog.getByRole("region", { name: "Updates" });
      const [frame, content] = await Promise.all(
        [".settings-card", ".settings-row"].map(name => updates.locator(name).boundingBox()),
      );
      expect(frame!.height).toBeGreaterThanOrEqual(content!.height);
      await page.getByRole("button", { name: "Dismiss notification", exact: true }).click();
      await updates.scrollIntoViewIfNeeded();
      await shot("new");
    });

test("A switch the server refuses goes back to what is saved", async ({ page }) => {
  const state = await mockUpdates(page, [pkg()], "The extension package changed before this update.");
  await openCard(page);
  await ownSwitch(page).click();
  await expect(page.getByText("The extension package changed before this update.")).toBeVisible();
  await expect(ownSwitch(page)).not.toBeChecked();
  await expect(ownSwitch(page)).toBeEnabled();

  state.refuse = "";
  await ownSwitch(page).click();
  await expect(ownSwitch(page)).toBeChecked();
  await ownSwitch(page).click();
  await expect(page.getByText("Lumen Audio no longer updates itself.")).toBeVisible();
  await expect(ownSwitch(page)).not.toBeChecked();
  expect(state.calls).toEqual(["one:true:4", "one:true:4", "one:false:5"]);
});

test("A version that didn't work is held, and says so", async ({ page }) => {
  await mockUpdates(page, [pkg({ updatesItself: true, heldVersion: "2.0.0", heldVersionFailed: true })]);
  await openCard(page);
  await expect(card(page)).toContainText(
    "Version 2.0.0 didn't work, so Allstarr won't try it again. The extension updates itself to the next one.",
  );
  await page.screenshot({ path: "test-results/extension-updates-held-1280-light.png" });
});

test("An extension that came from a file has no switch", async ({ page }) => {
  await mockUpdates(page, [pkg({ registryId: null })]);
  await openCard(page);
  await expect(card(page)).toContainText("Version 1.0.0");
  await expect(ownSwitch(page)).toHaveCount(0);
});
