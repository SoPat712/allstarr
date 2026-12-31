import { expect, test, type Page } from "@playwright/test";
import { appearance, mockForYou } from "./for-you-fixtures";
import { expectContainedMobileGeometry } from "./mobile-geometry";

// A listener's first visit: the steps on Home, how each one ticks or is skipped, and that they stay away afterwards.
// The server decides which steps there are and remembers what was skipped or hidden, so the fixture does the same.
type Step = { id: string; title: string; explanation: string; href: string | null; required: boolean; state: string };
const guide: Step[] = [
  [
    "apps",
    "Connect a music app",
    "Music apps connect to Allstarr instead of your media server. This is done once you play a song in one.",
    null,
  ],
  [
    "account",
    "Connect your own account",
    "Sign in to a music or listening service you use. The account is encrypted, owned by you, and kept separate from other listeners.",
    "#/sources/accounts",
  ],
  [
    "playlist",
    "Bring a playlist",
    "Add one from a service, paste a link or upload a file. Songs you already have play from your library.",
    "#/library/playlists",
  ],
  [
    "artists",
    "Pick a few artists",
    "Your first mixes start from the artists you pick, until you have played enough music of your own.",
    null,
  ],
].map(([id, title, explanation, href]) => ({
  id: id!,
  title: title!,
  explanation: explanation!,
  href,
  required: false,
  state: "pending",
}));

async function firstVisit(
  page: Page,
  options: { admin?: boolean; done?: string[]; off?: string[]; closed?: boolean } = {},
) {
  await mockForYou(page, { admin: options.admin, brandNew: true });
  const server = {
    done: new Set(options.done),
    skipped: new Set<string>(),
    closed: options.closed ?? false,
    artists: [] as string[],
    requests: [] as string[],
  };
  const answer = () => {
    if (server.closed) return { show: false, steps: [] };
    const steps = guide
      .filter(step => !options.off?.includes(step.id))
      .map(step => ({
        ...step,
        state: server.done.has(step.id) ? "done" : server.skipped.has(step.id) ? "skipped" : "pending",
      }));
    server.closed = steps.every(step => step.state !== "pending");
    return { show: !server.closed, steps };
  };
  await page.route("**/api/admin/onboarding/first-visit", route => {
    const body = route.request().method() === "POST" ? route.request().postDataJSON() : null;
    server.requests.push(body ? `${body.action}${body.stepId ? ` ${body.stepId}` : ""}` : "read");
    if (body?.action === "hide") server.closed = true;
    if (body?.action === "skip") server.skipped.add(body.stepId);
    if (body?.action === "reset") server.skipped.delete(body.stepId);
    if (body?.action === "reset" || body?.action === "show") server.closed = false;
    return route.fulfill({ json: answer() });
  });
  await page.route("**/api/admin/ui/home*", route =>
    route.fulfill({
      json: {
        schema: { providers: [], configSections: [] },
        status: { backendType: "Jellyfin", version: "fixture" },
        stats: { currentWeekListens: 0, previousWeekListens: 0, completedListens: 0, topArtist: null },
        activity: { items: [] },
        providerHealth: { providers: [] },
        signInExpiredAccounts: [],
      },
    }),
  );
  await page.route("**/api/admin/ui/now-playing", route => route.fulfill({ json: { items: [] } }));
  await page.route("**/api/admin/stats?*", route => route.fulfill({ json: { timeline: [], timelineUnit: "day" } }));
  await page.route("**/api/admin/releases", route => route.fulfill({ json: { entries: [] } }));
  await page.route("**/api/admin/ui/listener-context", route =>
    route.fulfill({
      json: {
        backend: "Jellyfin",
        username: "avery",
        musicClientUrl: "http://192.0.2.10:5274",
        addressSource: "configured",
      },
    }),
  );
  await page.route("**/api/admin/preferences/starting-artists", route => {
    if (route.request().method() === "PUT") {
      server.artists = route.request().postDataJSON().names;
      if (server.artists.length) server.done.add("artists");
    }
    return route.fulfill({ json: { names: server.artists, maximum: 10, revision: server.artists.length } });
  });
  await page.route("**/api/admin/releases/artists/search?*", route =>
    route.fulfill({
      json: [
        { providerId: "deezer", artistId: "1", displayName: "North" },
        { providerId: "deezer", artistId: "2", displayName: "Northern Lights" },
      ],
    }),
  );
  return server;
}
const card = (page: Page) => page.getByRole("region", { name: "Get started" });
const step = (page: Page, title: string) =>
  card(page)
    .getByRole("listitem")
    .filter({ has: page.getByRole("heading", { name: title }) });

test("a new listener gets the address, their username and every step", async ({ page }) => {
  await firstVisit(page);
  await page.goto("/#/");
  await expect(card(page)).toContainText("0 of 4 done");
  await expect(card(page).getByRole("heading", { level: 3 })).toHaveText(guide.map(item => item.title));

  const apps = step(page, "Connect a music app");
  await expect(apps.getByLabel("Server address", { exact: true })).toHaveValue("http://192.0.2.10:5274");
  await expect(apps.getByLabel("Username", { exact: true })).toHaveValue("avery");
  await expect(apps.getByRole("button", { name: "Copy server address" })).toBeVisible();
  await apps.getByRole("button", { name: "Close" }).click();
  await expect(apps.getByLabel("Server address", { exact: true })).toHaveCount(0);

  await expect(card(page).getByRole("link", { name: "Connect account" })).toHaveAttribute("href", "#/sources/accounts");
  await expect(card(page).getByRole("link", { name: "Add playlist" })).toHaveAttribute("href", "#/library/playlists");
});

test("a step ticks itself, and the last one finishes the card for good", async ({ page }) => {
  const server = await firstVisit(page, { done: ["apps", "playlist"] });
  await page.goto("/#/");
  await expect(card(page)).toContainText("2 of 4 done");
  await expect(step(page, "Connect a music app")).toContainText("Done");
  await expect(step(page, "Connect a music app").getByRole("button")).toHaveCount(0);

  await card(page).getByRole("button", { name: "Skip for now: Connect your own account" }).click();
  await expect(step(page, "Connect your own account")).toContainText("Skipped");
  await card(page).getByRole("button", { name: "Bring back: Connect your own account" }).click();
  await card(page).getByRole("button", { name: "Skip for now: Connect your own account" }).click();
  expect(server.requests.filter(item => item !== "read")).toEqual(["skip account", "reset account", "skip account"]);

  // The last step ticks on the first artist and stays open, so there is time to pick a few.
  const artists = step(page, "Pick a few artists");
  await artists.getByRole("button", { name: "Pick artists" }).click();
  await artists.getByRole("searchbox", { name: "Add an artist" }).fill("north");
  await artists.getByRole("button", { name: "Add North", exact: true }).click();
  await expect(card(page)).toContainText("That's everything.");
  await expect(artists).toContainText("Done");
  await artists.getByRole("searchbox", { name: "Add an artist" }).fill("north");
  await artists.getByRole("button", { name: "Add Northern Lights" }).click();
  await expect(artists.getByRole("list", { name: "Your starting artists" }).getByRole("listitem")).toHaveCount(2);
  await card(page).getByRole("button", { name: "Done" }).click();
  await expect(card(page)).toHaveCount(0);

  await page.reload();
  await expect(page.getByRole("region", { name: "Your week" })).toBeVisible();
  await expect(card(page)).toHaveCount(0);
});

test("a step the household switched off is not there", async ({ page }) => {
  await firstVisit(page, { off: ["account"] });
  await page.goto("/#/");
  await expect(card(page)).toContainText("0 of 3 done");
  await expect(card(page)).not.toContainText("Connect your own account");
});

test("hidden steps stay hidden, and Undo brings them back", async ({ page }) => {
  const server = await firstVisit(page);
  await page.goto("/#/");
  await card(page).getByRole("button", { name: "Hide these steps" }).click();
  await expect(card(page)).toHaveCount(0);
  await page.getByRole("button", { name: "Undo" }).click();
  await expect(card(page)).toContainText("0 of 4 done");
  await card(page).getByRole("button", { name: "Hide these steps" }).click();
  await expect(card(page)).toHaveCount(0);
  await page.reload();
  await expect(page.getByRole("region", { name: "Your week" })).toBeVisible();
  await expect(card(page)).toHaveCount(0);
  expect(server.requests.filter(item => item !== "read")).toEqual(["hide", "show", "hide"]);
  // The choice is the server's to remember: the browser keeps nothing about it.
  expect(await page.evaluate(() => Object.keys(localStorage).join())).not.toMatch(/visit|step/i);
});

test("a listener who is past their first visit sees the Home they had", async ({ page }) => {
  await firstVisit(page, { closed: true });
  await page.goto("/#/");
  await expect(page.getByRole("region", { name: "Your week" })).toBeVisible();
  await expect(card(page)).toHaveCount(0);
});

test("a server that can't answer leaves Home as it was", async ({ page }) => {
  await firstVisit(page);
  await page.route("**/api/admin/onboarding/first-visit", route => route.fulfill({ status: 503, json: {} }));
  await page.goto("/#/");
  await expect(page.getByRole("region", { name: "Your week" })).toBeVisible();
  await expect(card(page)).toHaveCount(0);
});

test("an administrator's Home neither shows nor asks for these steps", async ({ page }) => {
  const server = await firstVisit(page, { admin: true });
  await page.goto("/#/");
  await expect(page.getByRole("region", { name: "Your setup", exact: true })).toBeVisible();
  await expect(card(page)).toHaveCount(0);
  expect(server.requests).toEqual([]);
});

for (const width of [1440, 1024, 390])
  for (const theme of ["light", "dark"] as const)
    test(`the first visit fits at ${width} ${theme}`, async ({ page }) => {
      await appearance(page, width, theme);
      const server = await firstVisit(page, { done: ["playlist"] });
      const shot = (name: string) =>
        page.screenshot({ path: `test-results/first-visit/${name}-${width}-${theme}.png`, fullPage: true });
      await page.goto("/#/");
      await expect(step(page, "Connect a music app").getByLabel("Username", { exact: true })).toBeVisible();
      await expectContainedMobileGeometry(page);
      await shot("steps");
      await card(page).getByRole("button", { name: "Skip for now: Connect a music app" }).click();
      await card(page).getByRole("button", { name: "Skip for now: Connect your own account" }).click();
      await card(page).getByRole("button", { name: "Pick artists" }).click();
      await card(page).getByRole("searchbox", { name: "Add an artist" }).fill("north");
      await card(page).getByRole("button", { name: "Add North", exact: true }).click();
      await expect(card(page)).toContainText("That's everything.");
      expect(server.artists).toEqual(["North"]);
      await expectContainedMobileGeometry(page);
      await shot("finished");
    });
