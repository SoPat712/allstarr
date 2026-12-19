import { mkdir } from "node:fs/promises";
import { expect, test, type Page } from "@playwright/test";
import { mockApi, schema } from "./app-api-mocks";

test.afterEach(async ({ page }) => {
  expect(await page.pageErrors()).toEqual([]);
});

const tidal = {
  id: "tidal",
  name: "Tidal",
  categories: ["metadata", "streaming"],
  accountSettings: [
    {
      key: "refreshToken",
      label: "Tidal sign-in",
      type: "password",
      sensitive: true,
      required: true,
      helpText:
        "Choose Sign in with Tidal and sign in there. Then paste the address Tidal sends you to (it starts with https://tidal.com/login/auth?code=) within ten minutes.",
    },
    { key: "clientId", label: "Client ID (optional)", type: "text", required: false },
  ],
};

async function openTidal(page: Page) {
  await page.route("**/api/admin/ui/schema", route =>
    route.fulfill({ json: { ...schema, providers: [...schema.providers, tidal] } }),
  );
  await page.goto("#/sources?source=tidal&section=configuration");
  await expect(page.getByRole("heading", { name: "Tidal", level: 2 })).toBeVisible({ timeout: 15_000 });
  await page.getByRole("button", { name: "Connect account", exact: true }).click();
  return page.locator(".connect-source-dialog");
}

for (const width of [390, 1280])
  for (const theme of ["light", "dark"] as const) {
    test(`Tidal's account form offers its sign-in at ${width}px ${theme}`, async ({ page }) => {
      await page.setViewportSize({ width, height: 844 });
      await page.emulateMedia({ colorScheme: theme, reducedMotion: "reduce" });
      await page.addInitScript(value => localStorage.setItem("allstarr.theme", value), theme);
      await mockApi(page);
      const dialog = await openTidal(page);
      const signIn = dialog.getByRole("link", { name: "Sign in with Tidal", exact: true });
      await expect(signIn).toBeVisible();
      await expect(signIn).toHaveAttribute("href", "/api/admin/provider-accounts/tidal/sign-in");
      await expect(signIn).toHaveAttribute("target", "_blank");
      expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true);
      const folder = process.env.ALLSTARR_SCREENSHOT_DIR ?? "test-results/shots-tidal";
      await mkdir(folder, { recursive: true });
      await page.screenshot({ path: `${folder}/tidal-sign-in-${width}-${theme}.png` });
    });
  }

test("Other services' account forms have no Tidal sign-in", async ({ page }) => {
  await mockApi(page);
  await page.goto("#/sources?source=lumen-audio&section=configuration");
  await page.getByRole("button", { name: "Connect account", exact: true }).click();
  await expect(page.locator(".connect-source-dialog").getByLabel("Access token")).toBeVisible();
  await expect(page.getByRole("link", { name: "Sign in with Tidal" })).toHaveCount(0);
});
