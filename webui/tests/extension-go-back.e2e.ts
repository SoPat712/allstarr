import { expect, test, type Page } from "@playwright/test";
import { chooseMenuItem, mockApi, schema } from "./app-api-mocks";
import type { ExtensionPackage } from "../src/lib/api";

test.afterEach(async ({ page }) => {
  expect(await page.pageErrors()).toEqual([]);
});

const pkg = (id: string, version: string, overrides: Partial<ExtensionPackage> = {}): ExtensionPackage => ({
  id,
  extensionId: "lumen-audio",
  displayName: "Lumen Audio",
  version,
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
  stagedAt: "2026-01-01",
  revision: 1,
  ...overrides,
});

// The server's side: 2.0.0 runs, 1.0.0 is kept, and the catalog offers 2.0.0 until the test puts out a newer one.
async function mockGoingBack(
  page: Page,
  options: { kept?: Partial<ExtensionPackage>; refuse?: string; failStart?: string; offered?: string } = {},
) {
  await mockApi(page);
  const kept = pkg("one", "1.0.0", {
    state: "uninstalled",
    active: false,
    installed: false,
    kept: true,
    ...options.kept,
  });
  const running = pkg("two", "2.0.0", { stagedAt: "2026-02-01", previousPackageId: "one", revision: 4 });
  const state = { packages: [running, kept], offered: options.offered ?? "2.0.0", calls: [] as string[] };
  const replace = (id: string, change: Partial<ExtensionPackage>) => {
    state.packages = state.packages.map(item => (item.id === id ? { ...item, ...change } : item));
    return state.packages.find(item => item.id === id)!;
  };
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
  await page.route("**/api/admin/extensions/store", route =>
    route.fulfill({
      json: {
        items: [
          {
            id: "lumen-audio",
            displayName: "Lumen Audio",
            version: state.offered,
            downloadUrl: "https://example.test/lumen.zip",
            sha256: "a".repeat(64),
            registryId: "registry",
          },
        ],
        errors: [],
      },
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
          decision: "pending",
        },
      ],
    }),
  );
  await page.route("**/api/admin/extensions/packages/two/go-back", route => {
    state.calls.push(`go-back:${route.request().postDataJSON().expectedRevision}`);
    if (options.refuse) {
      replace("one", { kept: false });
      return route.fulfill({ status: 400, json: { error: options.refuse } });
    }
    const copy = pkg("back", "1.0.0", {
      state: "reviewrequired",
      active: false,
      installed: false,
      permissionReviewRequired: true,
      previousPackageId: "two",
      goingBack: true,
      heldVersion: "2.0.0",
      stagedAt: "2026-03-01",
    });
    state.packages = [copy, ...state.packages];
    return route.fulfill({ json: copy });
  });
  await page.route("**/api/admin/extensions/packages/back/review", route => {
    const approved = route.request().postDataJSON().decisions[0].approved;
    state.calls.push(`review:${approved}`);
    return route.fulfill({
      json: replace("back", {
        state: approved ? "staged" : "uninstalled",
        permissionReviewRequired: false,
        goingBack: approved,
        revision: 2,
      }),
    });
  });
  await page.route("**/api/admin/extensions/packages/back/activate", route => {
    state.calls.push("activate");
    if (options.failStart) {
      replace("back", { state: "uninstalled", goingBack: false });
      replace("one", { kept: false });
      return route.fulfill({ status: 400, json: { error: options.failStart } });
    }
    replace("two", { state: "uninstalled", active: false, installed: false });
    replace("one", { kept: false });
    return route.fulfill({
      json: replace("back", { state: "active", active: true, installed: true, goingBack: false, revision: 3 }),
    });
  });
  await page.route("**/api/admin/extensions/packages/back", route => {
    state.calls.push(route.request().method());
    return route.fulfill({ json: replace("back", { state: "uninstalled", goingBack: false }) });
  });
  return state;
}

const card = (page: Page) => page.getByRole("list", { name: "Lumen Audio extension", exact: true });

// The extension's card is in the page's fold, with the service's settings and accounts.
async function openCard(page: Page) {
  await page.goto("/#/sources/services/lumen-audio");
  const fold = page.locator("details.source-more");
  await expect(fold).toBeVisible();
  if ((await fold.getAttribute("open")) === null) await fold.locator("summary").first().click();
  await expect(card(page)).toBeVisible();
}

async function openMenu(page: Page) {
  await openCard(page);
  await card(page).getByRole("button", { name: "Actions for Lumen Audio", exact: true }).click();
}

async function approve(page: Page) {
  const review = page.getByRole("dialog", { name: "Review permissions" });
  await expect(review.getByText("Go back from 2.0.0 to 1.0.0")).toBeVisible();
  await review.getByRole("button", { name: "Allow all" }).click();
  await review.getByRole("checkbox").check();
  await review.getByRole("button", { name: "Approve and go back" }).click();
  await expect(review).toBeHidden();
}

for (const width of [1440, 1024, 390])
  for (const theme of ["light", "dark"] as const)
    test(`An extension goes back to its previous version at ${width}px ${theme}`, async ({ page }) => {
      await page.setViewportSize({ width, height: 900 });
      await page.emulateMedia({ colorScheme: theme, reducedMotion: "reduce" });
      const state = await mockGoingBack(page);
      const shot = async (name: string) => {
        expect(await page.evaluate(() => document.documentElement.scrollWidth)).toBeLessThanOrEqual(width);
        await page.screenshot({ path: `test-results/go-back-${name}-${width}-${theme}.png` });
      };

      await openMenu(page);
      await expect(page.getByRole("menuitem", { name: "Go back to version 1.0.0", exact: true })).toBeVisible();
      await shot("menu");
      await chooseMenuItem(page, "Go back to version 1.0.0");
      const confirm = page.getByRole("alertdialog", { name: "Go back to Lumen Audio 1.0.0?" });
      await expect(confirm).toContainText("Version 1.0.0 replaces version 2.0.0");
      await expect(confirm).toContainText("Its accounts and settings stay.");
      await shot("confirm");
      await confirm.getByRole("button", { name: "Review and go back" }).click();

      const review = page.getByRole("dialog", { name: "Review permissions" });
      await expect(
        review.getByText("Version 1.0.0 replaces version 2.0.0. Allstarr won't offer 2.0.0 again."),
      ).toBeVisible();
      await shot("review");
      await approve(page);

      await expect(page.getByText("Lumen Audio is back on version 1.0.0.")).toBeVisible();
      await expect(card(page)).toContainText(
        "You went back from version 2.0.0, so Allstarr won't offer it again. It will offer the next one.",
      );
      await expect(card(page).getByRole("button", { name: /^Update/ })).toHaveCount(0);
      expect(state.calls).toEqual(["go-back:4", "review:true", "activate"]);
      await shot("held");
    });

test("The held version comes back only on purpose, and a newer one is offered as usual", async ({ page }) => {
  const state = await mockGoingBack(page);
  await openMenu(page);
  await chooseMenuItem(page, "Go back to version 1.0.0");
  await page.getByRole("button", { name: "Review and go back" }).click();
  await approve(page);
  await card(page).getByRole("button", { name: "Actions for Lumen Audio", exact: true }).click();
  await expect(page.getByRole("menuitem", { name: "Update to version 2.0.0 anyway", exact: true })).toBeVisible();
  await expect(page.getByRole("menuitem", { name: /^Go back/ })).toHaveCount(0);
  await page.keyboard.press("Escape");
  // Nothing on the list of extensions that need a look, and nothing to update together.
  await page.goto("/#/sources/services");
  await expect(page.getByRole("list", { name: "Services", exact: true })).toBeVisible();
  await expect(page.getByRole("list", { name: "Extensions", exact: true })).toHaveCount(0);

  state.offered = "2.0.1";
  // A fresh load, so the page asks for the catalog again.
  await page.goto("about:blank");
  await openCard(page);
  await expect(card(page).getByRole("button", { name: "Update 1.0.0 → 2.0.1" })).toBeVisible();
});

test("A kept version that can't be used any more says so and leaves the running one", async ({ page }) => {
  const message =
    "Version 1.0.0 can't be used any more: its files are missing, were changed or don't work with this version of Allstarr. Lumen Audio stays on version 2.0.0.";
  const state = await mockGoingBack(page, { refuse: message });
  await openMenu(page);
  await chooseMenuItem(page, "Go back to version 1.0.0");
  const confirm = page.getByRole("alertdialog", { name: "Go back to Lumen Audio 1.0.0?" });
  await confirm.getByRole("button", { name: "Review and go back" }).click();
  await expect(confirm.getByRole("alert")).toHaveText(message);
  await page.screenshot({ path: "test-results/go-back-refused-1280-light.png" });
  await confirm.getByRole("button", { name: "Cancel" }).click();
  await expect(card(page)).toContainText("Version 2.0.0");
  await card(page).getByRole("button", { name: "Actions for Lumen Audio", exact: true }).click();
  await expect(page.getByRole("menuitem", { name: "Uninstall", exact: true })).toBeVisible();
  await expect(page.getByRole("menuitem", { name: /^Go back/ })).toHaveCount(0);
  expect(state.calls).toEqual(["go-back:4"]);
});

test("A version that fails its start leaves the running one and says why", async ({ page }) => {
  const message = "Version 1.0.0 couldn't be put back. Lumen Audio stays on version 2.0.0. Try again.";
  const state = await mockGoingBack(page, { failStart: message });
  await openMenu(page);
  await chooseMenuItem(page, "Go back to version 1.0.0");
  await page.getByRole("button", { name: "Review and go back" }).click();
  await approve(page);
  await expect(page.getByText(message)).toBeVisible();
  await expect(card(page)).toContainText("Version 2.0.0");
  await expect(card(page)).not.toContainText("won't offer it again");
  expect(state.calls).toEqual(["go-back:4", "review:true", "activate"]);
});

test("Denied access and a change of mind both leave the running version", async ({ page }) => {
  const state = await mockGoingBack(page);
  await openMenu(page);
  await chooseMenuItem(page, "Go back to version 1.0.0");
  await page.getByRole("button", { name: "Review and go back" }).click();
  const review = page.getByRole("dialog", { name: "Review permissions" });
  await review.getByRole("button", { name: "Close review" }).click();
  // The copy waits for its review, and the menu gives it up again.
  await expect(card(page).getByRole("button", { name: "Review permissions" })).toBeVisible();
  await page.goto("/#/sources/services");
  const row = page.getByRole("list", { name: "Extensions", exact: true }).getByRole("listitem");
  await expect(row).toContainText("Going back 2.0.0 → 1.0.0");
  await row.getByRole("button", { name: "Actions for Lumen Audio" }).click();
  await chooseMenuItem(page, "Stay on version 2.0.0");
  await expect(page.getByText("Lumen Audio stays on version 2.0.0.")).toBeVisible();
  await expect(page.getByRole("list", { name: "Extensions", exact: true })).toHaveCount(0);
  expect(state.calls).toEqual(["go-back:4", "DELETE"]);

  state.calls.length = 0;
  await openMenu(page);
  await chooseMenuItem(page, "Go back to version 1.0.0");
  await page.getByRole("button", { name: "Review and go back" }).click();
  await review.getByRole("button", { name: "Deny all" }).click();
  await review.getByRole("checkbox").check();
  await review.getByRole("button", { name: "Approve and go back" }).click();
  await expect(
    page.getByText("Version 1.0.0 needs the access you denied. Lumen Audio stays on version 2.0.0."),
  ).toBeVisible();
  expect(state.calls).toEqual(["go-back:4", "review:false"]);
});

test("Going back to another catalog's version says what happens to the sign-in", async ({ page }) => {
  await mockGoingBack(page, { kept: { registryId: "other", usesSignedSession: true } });
  await openMenu(page);
  await chooseMenuItem(page, "Go back to version 1.0.0");
  const confirm = page.getByRole("alertdialog", { name: "Go back to Lumen Audio 1.0.0?" });
  await expect(confirm).toContainText("Its settings stay. Version 1.0.0 came from another catalog");
  await expect(confirm).not.toContainText("Its accounts and settings stay.");
});

test("Nothing is offered when no earlier version is kept", async ({ page }) => {
  await mockGoingBack(page, { kept: { kept: false } });
  await openMenu(page);
  await expect(page.getByRole("menuitem", { name: "Uninstall", exact: true })).toBeVisible();
  await expect(page.getByRole("menuitem", { name: /^Go back/ })).toHaveCount(0);
});
