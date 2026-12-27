import { expect, test, type Page, type Route } from "@playwright/test";
import { mockApi, responses } from "./app-api-mocks";

const signedIn = responses["/api/admin/auth/me"];
const signedOut = { authenticated: false, backend: "Jellyfin" };
const sso = {
  enabled: true,
  linked: true,
  displayName: "Example SSO",
  loginUrl: "/api/admin/auth/oidc/login",
  passwordSignIn: true,
};
const refuse = (route: Route) => route.fulfill({ status: 401, json: { error: "Authentication required" } });
// What the Sources page asks first when it opens. The open page may ask for it by itself first, and then the menu is
// already gone when the click comes: either way a request was refused.
const afterStart = "**/api/admin/ui/schema";
const openSources = (page: Page) =>
  page
    .getByRole("link", { name: "Sources" })
    .first()
    .click({ timeout: 5_000 })
    .catch(() => {});
const place = /^#\/(activity|sources\/services)$/;
// Single sign-on answers by sending the browser back to the dashboard's first page.
const backToDashboard = { contentType: "text/html", body: '<script>location.replace("/")</script>' };

async function openActivity(page: Page, oidc?: object) {
  await mockApi(page);
  if (oidc) await page.route("**/api/admin/auth/oidc/status", route => route.fulfill({ json: oidc }));
  await page.goto("/#/activity");
  await expect(page.getByRole("heading", { level: 1, name: "Activity" })).toBeVisible();
}

test("a sign-in that ran out leads back to the sign-in screen, on the same page", async ({ page }) => {
  await openActivity(page);

  await page.route("**/api/admin/auth/me", route => route.fulfill({ json: signedOut }));
  await page.route(afterStart, refuse);
  await openSources(page);

  await expect(page.getByRole("heading", { level: 1, name: "Sign in" })).toBeVisible();
  await expect(page.getByRole("alert")).toHaveText("Your sign-in ended. Sign in again to continue.");
  await expect(page.getByText("Authentication required")).toHaveCount(0);
  expect(new URL(page.url()).hash).toMatch(place);
});

test("a refusal while still signed in leaves the page as it is", async ({ page }) => {
  await openActivity(page);

  const asked = page.waitForRequest("**/api/admin/auth/me");
  await page.route(afterStart, refuse);
  await openSources(page);
  await asked;

  await expect(page.getByRole("link", { name: "Activity" }).first()).toBeVisible();
  await expect(page.getByRole("heading", { level: 1, name: "Sign in" })).toHaveCount(0);
});

test("someone who came in by single sign-on goes back through it and returns to their page", async ({ page }) => {
  await openActivity(page, { ...sso, signedInWithSso: true });

  let trips = 0;
  const nobody = (route: Route) => route.fulfill({ json: signedOut });
  await page.route("**/api/admin/auth/oidc/login", async route => {
    trips++;
    await page.unroute(afterStart, refuse);
    await page.unroute("**/api/admin/auth/me", nobody);
    await route.fulfill(backToDashboard);
  });
  await page.route("**/api/admin/auth/me", nobody);
  await page.route(afterStart, refuse);
  await openSources(page);

  // The page they were on is still there until the trip begins.
  await expect.poll(() => trips).toBe(1);
  await expect(page.getByRole("link", { name: "Activity" }).first()).toBeVisible();
  await expect(page.getByRole("heading", { level: 1, name: "Sign in" })).toHaveCount(0);
  expect(new URL(page.url()).hash).toMatch(place);
  expect(trips).toBe(1);
});

test("single sign-on that doesn't hold is tried once, then the sign-in screen is shown", async ({ page }) => {
  await openActivity(page, { ...sso, signedInWithSso: true });

  // Coming back, the dashboard's first page is told they are signed in, and the next request is refused all the same.
  let trips = 0,
    cameBack = false;
  await page.route("**/api/admin/auth/oidc/login", route => {
    trips++;
    cameBack = true;
    return route.fulfill(backToDashboard);
  });
  await page.route("**/api/admin/auth/me", route => {
    const answer = cameBack ? signedIn : signedOut;
    cameBack = false;
    return route.fulfill({ json: answer });
  });
  await page.route(afterStart, refuse);
  await openSources(page);
  // Back on the page they were on, which asks again when it is Sources and when Sources is opened.
  await openSources(page);

  await expect(page.getByRole("heading", { level: 1, name: "Sign in" })).toBeVisible();
  await expect(page.getByRole("alert")).toHaveText("Your sign-in ended. Sign in again to continue.");
  expect(trips).toBe(1);
});

test("words somebody typed stay when their sign-in ends, and signing in elsewhere is offered", async ({ page }) => {
  await openActivity(page, { ...sso, signedInWithSso: true });
  let trips = 0;
  await page.context().route("**/api/admin/auth/oidc/login", route => {
    trips++;
    return route.fulfill({ contentType: "text/html", body: "Signing in" });
  });
  await page.goto("/#/report");
  const note = page.getByRole("textbox").first();
  await note.fill("The second song of every mix is silent.");

  await page.route("**/api/admin/auth/me", route => route.fulfill({ json: signedOut }));
  await page.evaluate(() => window.dispatchEvent(new Event("allstarr:sign-in-refused")));

  const told = page.getByText("Your sign-in ended. Sign in in a new tab, then carry on here");
  await expect(told).toBeVisible();
  await expect(note).toHaveValue("The second song of every mix is silent.");
  expect(trips).toBe(0);
  const other = page.waitForEvent("popup");
  await page.getByRole("button", { name: "Sign in", exact: true }).click();
  await (await other).waitForLoadState();
  expect(trips).toBe(1);
  await expect(note).toHaveValue("The second song of every mix is silent.");
});
