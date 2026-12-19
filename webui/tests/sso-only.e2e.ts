import { expect, test, type Page } from "@playwright/test";
import { mkdir } from "node:fs/promises";
import { fileURLToPath } from "node:url";
import { settingsFixture } from "./shared-design-fixtures";

const screenshots = new URL("../test-results/sso-shots/", import.meta.url);
const sizes = [
  [390, "light"],
  [390, "dark"],
  [1280, "light"],
  [1280, "dark"],
] as const;

async function prepare(page: Page, width: number, theme: "light" | "dark") {
  await page.setViewportSize({ width, height: 900 });
  await page.emulateMedia({ colorScheme: theme, reducedMotion: "reduce" });
  await page.route("**/*", route => {
    const url = new URL(route.request().url());
    return ["127.0.0.1", "localhost"].includes(url.hostname) ? route.fallback() : route.abort();
  });
}

async function shot(page: Page, name: string) {
  await mkdir(screenshots, { recursive: true });
  await page.screenshot({ path: fileURLToPath(new URL(`${name}.png`, screenshots)), fullPage: true });
}

for (const [width, theme] of sizes) {
  test(`With only single sign-on allowed, sign-in offers just the SSO button at ${width}px in ${theme}`, async ({
    page,
  }) => {
    await prepare(page, width, theme);
    const logins: unknown[] = [];
    await page.route("**/api/admin/**", route => {
      const path = new URL(route.request().url()).pathname;
      if (path === "/api/admin/auth/me")
        return route.fulfill({ json: { authenticated: false, backend: "Jellyfin", backendConfigured: true } });
      if (path === "/api/admin/auth/oidc/status")
        return route.fulfill({
          json: {
            enabled: true,
            displayName: "Home SSO",
            loginUrl: "/api/admin/auth/oidc/login",
            linkPending: false,
            linked: false,
            signedInWithSso: false,
            passwordSignIn: false,
            csrfToken: "fixture-csrf",
          },
        });
      if (path === "/api/admin/auth/login") logins.push(route.request().postDataJSON());
      return route.fulfill({ status: 404, json: {} });
    });

    await page.goto("/?oidc=failed");

    const sso = page.getByRole("link", { name: "Continue with Home SSO", exact: true });
    await expect(sso).toBeVisible();
    await expect(sso).toHaveAttribute("href", "/api/admin/auth/oidc/login");
    await expect(
      page.getByText("Sign in with Home SSO. Your music apps keep using your Jellyfin account"),
    ).toBeVisible();
    await expect(page.getByRole("alert")).toHaveText("SSO sign-in failed. Try again.");
    await expect(page.getByLabel("Username", { exact: true })).toHaveCount(0);
    await expect(page.getByLabel("Password", { exact: true })).toHaveCount(0);
    await expect(page.getByRole("button", { name: "Sign in", exact: true })).toHaveCount(0);
    await expect(page.getByText("Keep me signed in", { exact: true })).toHaveCount(0);
    expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true);
    await sso.focus();
    await expect(sso).toBeFocused();
    expect(logins).toEqual([]);
    await shot(page, `sign-in-sso-only-${width}-${theme}`);
  });

  test(`Linking a new SSO identity still asks for the media-server password once at ${width}px in ${theme}`, async ({
    page,
  }) => {
    await prepare(page, width, theme);
    let pending = true;
    await page.route("**/api/admin/**", route => {
      const path = new URL(route.request().url()).pathname;
      if (path === "/api/admin/auth/me")
        return route.fulfill({ json: { authenticated: false, backend: "Jellyfin", backendConfigured: true } });
      if (path === "/api/admin/auth/oidc/status")
        return route.fulfill({
          json: {
            enabled: true,
            displayName: "Home SSO",
            loginUrl: "/api/admin/auth/oidc/login",
            linkPending: pending,
            passwordSignIn: false,
            csrfToken: "fixture-csrf",
          },
        });
      if (path === "/api/admin/auth/oidc/pending") {
        pending = false;
        return route.fulfill({ json: { success: true } });
      }
      return route.fulfill({ status: 404, json: {} });
    });

    await page.goto("/");

    await expect(page.getByLabel("Username", { exact: true })).toBeVisible();
    await expect(page.getByRole("button", { name: "Link account and sign in", exact: true })).toBeVisible();
    await expect(page.getByText("Keep me signed in", { exact: true })).toHaveCount(0);
    await shot(page, `sign-in-sso-only-link-${width}-${theme}`);
    await page.getByRole("button", { name: "Cancel", exact: true }).click();
    await expect(page.getByRole("link", { name: "Continue with Home SSO", exact: true })).toBeVisible();
    await expect(page.getByLabel("Password", { exact: true })).toHaveCount(0);
  });

  test(`Password sign-in turns off with a confirmation and Disconnect waits for it at ${width}px in ${theme}`, async ({
    page,
  }) => {
    await prepare(page, width, theme);
    await settingsFixture(page);
    const writes: unknown[] = [];
    const unlinks: string[] = [];
    let access = {
      passwordSignIn: true,
      effective: true,
      environmentOverride: null as boolean | null,
      ssoEnabled: true,
      ssoName: "Home SSO",
      linked: true,
      signedInWithSso: true,
      cannotTurnOffReason: null as string | null,
      revision: 3 as number | null,
    };
    await page.route("**/api/admin/auth/oidc/status", route =>
      route.fulfill({
        json: {
          enabled: true,
          displayName: "Home SSO",
          loginUrl: "/api/admin/auth/oidc/login",
          linkPending: false,
          linked: true,
          signedInWithSso: true,
          passwordSignIn: access.effective,
          csrfToken: "fixture-oidc-csrf",
        },
      }),
    );
    await page.route("**/api/admin/access/sign-in", route => {
      if (route.request().method() === "GET") return route.fulfill({ json: { settings: access, csrfToken: "csrf-1" } });
      expect(route.request().method()).toBe("PUT");
      expect(route.request().headers()["x-allstarr-csrf"]).toBe("csrf-1");
      const body = route.request().postDataJSON() as { passwordSignIn: boolean; expectedRevision: number };
      writes.push(body);
      access = {
        ...access,
        passwordSignIn: body.passwordSignIn,
        effective: body.passwordSignIn,
        revision: (access.revision ?? 0) + 1,
      };
      return route.fulfill({ json: { settings: access, csrfToken: "csrf-1" } });
    });
    await page.route("**/api/admin/auth/oidc/link", route => {
      unlinks.push(route.request().method());
      return route.fulfill({ status: 409, json: { error: "Not in this test." } });
    });

    await page.goto("/#/settings/people");
    const card = page.getByRole("article", { name: "Signing in", exact: true });
    const toggle = card.getByRole("switch", { name: "Sign in with media-server password", exact: true });
    const disconnect = card.getByRole("button", { name: "Disconnect…", exact: true });
    const dialog = page.getByRole("alertdialog");
    await expect(toggle).toBeChecked();
    await expect(card.getByText("Your music apps aren't affected.", { exact: false })).toBeVisible();
    await expect(card.getByText("ADMIN_PASSWORD_SIGN_IN=true", { exact: true })).toBeVisible();
    await expect(disconnect).toBeEnabled();
    // The sidebar and the phone menu no longer carry a Disconnect button.
    await expect(page.locator("aside").getByRole("button", { name: /Disconnect/ })).toHaveCount(0);
    expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true);
    await card.scrollIntoViewIfNeeded();
    await shot(page, `settings-sign-in-on-${width}-${theme}`);

    await toggle.uncheck();
    await expect(dialog.getByRole("heading", { name: "Turn off password sign-in?", exact: true })).toBeVisible();
    await expect(
      dialog.getByText("Music apps keep signing in with their media-server accounts.", { exact: false }),
    ).toBeVisible();
    await page.screenshot({
      path: fileURLToPath(new URL(`settings-sign-in-confirm-${width}-${theme}.png`, screenshots)),
    });
    await dialog.getByRole("button", { name: "Cancel", exact: true }).click();
    await expect(dialog).toHaveCount(0);
    await expect(toggle).toBeChecked();
    expect(writes).toEqual([]);

    await toggle.uncheck();
    await dialog.getByRole("button", { name: "Turn off", exact: true }).click();
    await expect(dialog).toHaveCount(0);
    await expect(toggle).not.toBeChecked();
    await expect(toggle).toBeFocused();
    expect(writes).toEqual([{ passwordSignIn: false, expectedRevision: 3 }]);
    await expect(disconnect).toBeDisabled();
    await expect(card.getByText("this is your only way in", { exact: false })).toBeVisible();
    await card.scrollIntoViewIfNeeded();
    await shot(page, `settings-sign-in-off-${width}-${theme}`);

    await toggle.check();
    await expect(toggle).toBeChecked();
    expect(writes).toEqual([
      { passwordSignIn: false, expectedRevision: 3 },
      { passwordSignIn: true, expectedRevision: 4 },
    ]);
    await expect(disconnect).toBeEnabled();
    await disconnect.click();
    await expect(dialog.getByRole("heading", { name: "Disconnect Home SSO?", exact: true })).toBeVisible();
    await expect(dialog.getByText("so you'll be signed out", { exact: false })).toBeVisible();
    await page.screenshot({
      path: fileURLToPath(new URL(`settings-disconnect-confirm-${width}-${theme}.png`, screenshots)),
    });
    await dialog.getByRole("button", { name: "Cancel", exact: true }).click();
    expect(unlinks).toEqual([]);
  });
}

test("A refused switch-off explains why and leaves the switch on", async ({ page }) => {
  await settingsFixture(page);
  await page.route("**/api/admin/auth/oidc/status", route =>
    route.fulfill({
      json: { enabled: true, displayName: "Home SSO", linked: false, passwordSignIn: true, csrfToken: "c" },
    }),
  );
  await page.route("**/api/admin/access/sign-in", route => {
    expect(route.request().method()).toBe("GET");
    return route.fulfill({
      json: {
        settings: {
          passwordSignIn: true,
          effective: true,
          environmentOverride: true,
          ssoEnabled: true,
          ssoName: "Home SSO",
          linked: false,
          signedInWithSso: false,
          cannotTurnOffReason: "Link your own account to single sign-on first, so you can still get in.",
          revision: null,
        },
        csrfToken: "c",
      },
    });
  });

  await page.goto("/#/settings/people");
  const card = page.getByRole("article", { name: "Signing in", exact: true });
  await expect(card.getByRole("switch", { name: "Sign in with media-server password", exact: true })).toBeDisabled();
  await expect(card.getByText("Link your own account to single sign-on first", { exact: false })).toBeVisible();
  await expect(card.getByText("ADMIN_PASSWORD_SIGN_IN=true", { exact: true }).last()).toBeVisible();
  await expect(card.getByText("Not linked", { exact: true })).toBeVisible();
  await expect(card.getByRole("button", { name: "Disconnect…" })).toHaveCount(0);
});
