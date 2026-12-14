import { mkdir } from "node:fs/promises";
import { expect, test, type Page } from "@playwright/test";
import type { HistoryPlay, ListeningApp } from "../src/lib/api";
import { appearance, mockIntelligence } from "./intelligence-fixtures";
import { expectContainedMobileGeometry } from "./mobile-geometry";

// A fixed afternoon, so plays an hour or two old are always "Today" whatever time the suite runs.
const now = new Date("2026-12-13T15:00:00Z");
const hours = (count: number) => new Date(now.getTime() - count * 3_600_000).toISOString();
const firstPage: HistoryPlay[] = [
  { id: "aaaaaaaa-0000-4000-8000-000000000001", title: "Midnight City", artist: "M83", album: "Hurry Up, We're Dreaming", playedAt: hours(1), source: "protocol", matched: true },
  { id: "aaaaaaaa-0000-4000-8000-000000000002", title: "Dreams", artist: "Fleetwood Mac", album: "Rumours", playedAt: hours(2), source: "listenbrainz-api", matched: true },
  { id: "aaaaaaaa-0000-4000-8000-000000000003", title: "Untitled demo", artist: "Unknown Band", album: null, playedAt: hours(30), source: "import", matched: false },
];
const olderPage: HistoryPlay[] = [
  { id: "aaaaaaaa-0000-4000-8000-000000000004", title: "Heroes", artist: "David Bowie", album: "\"Heroes\"", playedAt: hours(24 * 9), source: "protocol", matched: true },
];
const app: ListeningApp = { id: "bbbbbbbb-0000-4000-8000-000000000001", relayExternally: false, createdAt: "2026-12-01T18:00:00Z" };
const token = "als_test-token-not-real";

async function mockHistoryPlays(page: Page, options: { failPlays?: boolean; empty?: boolean; noAddress?: boolean } = {}) {
  await mockIntelligence(page);
  const state = { plays: options.empty ? [] as HistoryPlay[] : structuredClone(firstPage), older: structuredClone(olderPage), apps: options.empty ? [] as ListeningApp[] : [structuredClone(app)],
    listQueries: [] as string[], edits: [] as { id: string; body: unknown }[], removed: [] as string[], created: [] as unknown[], revoked: [] as string[] };
  await page.route("**/api/admin/ui/listener-context", route => route.fulfill({ json: { backend: "Jellyfin", username: "listener", musicClientUrl: options.noAddress ? null : "https://music.example.com", addressSource: options.noAddress ? "unconfigured" : "configured" } }));
  await page.route("**/api/admin/history/plays**", async route => {
    const request = route.request(), url = new URL(request.url());
    const id = url.pathname.split("/").at(-1)!;
    if (request.method() === "PATCH") {
      const body = request.postDataJSON() as Partial<HistoryPlay>;
      state.edits.push({ id, body });
      const index = state.plays.findIndex(item => item.id === id);
      const edited = { ...state.plays[index], ...body, matched: body.title || body.artist ? false : state.plays[index].matched };
      state.plays[index] = edited;
      return route.fulfill({ json: edited });
    }
    if (request.method() === "DELETE") {
      state.removed.push(id);
      state.plays = state.plays.filter(item => item.id !== id);
      return route.fulfill({ status: 204 });
    }
    state.listQueries.push(url.search);
    if (options.failPlays) return route.fulfill({ status: 403, json: { error: "A linked backend listener is required." } });
    if (url.searchParams.get("before")) return route.fulfill({ json: { plays: state.older, next: null } });
    return route.fulfill({ json: { plays: state.plays, next: options.empty ? null : state.plays.at(-1)?.playedAt ?? null } });
  });
  await page.route("**/api/admin/history/listening-apps**", async route => {
    const request = route.request(), id = new URL(request.url()).pathname.split("/").at(-1)!;
    if (request.method() === "POST") {
      const body = request.postDataJSON() as { sendToConnectedServices: boolean };
      state.created.push(body);
      const created = { id: "bbbbbbbb-0000-4000-8000-000000000002", relayExternally: body.sendToConnectedServices, createdAt: "2026-12-13T12:00:00Z", token };
      state.apps.unshift({ id: created.id, relayExternally: created.relayExternally, createdAt: created.createdAt });
      return route.fulfill({ json: created });
    }
    if (request.method() === "DELETE") {
      state.revoked.push(id);
      state.apps = state.apps.filter(item => item.id !== id);
      return route.fulfill({ status: 204 });
    }
    return route.fulfill({ json: { items: state.apps } });
  });
  return state;
}

async function openHistory(page: Page) {
  await page.clock.setFixedTime(now);
  await page.goto("/#/for-you?section=history");
  await expect(page.getByRole("heading", { name: "Your plays", exact: true })).toBeVisible();
}

async function shot(page: Page, name: string, width: number, theme: "light" | "dark") {
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth)).toBe(true);
  if (width <= 390) await expectContainedMobileGeometry(page);
  const folder = process.env.ALLSTARR_SCREENSHOT_DIR ?? "test-results/shots-history";
  await mkdir(folder, { recursive: true });
  await page.evaluate(() => (document.activeElement as HTMLElement | null)?.blur());
  const dialog = await page.getByRole("dialog").count() + await page.getByRole("alertdialog").count();
  await page.screenshot({ path: `${folder}/${name}-${width}-${theme}.png`, fullPage: !dialog });
}

for (const width of [360, 768, 1280]) for (const theme of ["light", "dark"] as const) {
  test(`History plays, edit panel, remove and listening apps at ${width}px ${theme}`, async ({ page }) => {
    await appearance(page, width, theme);
    await page.addInitScript(() => Object.defineProperty(navigator, "clipboard", { configurable: true, value: { writeText: async () => undefined } }));
    await mockHistoryPlays(page);
    await openHistory(page);
    await expect(page.getByRole("tab", { name: "History", exact: true })).toHaveAttribute("aria-selected", "true");
    const plays = page.getByRole("region", { name: "Your plays", exact: true });
    await expect(plays.getByRole("heading", { name: "Today", exact: true })).toBeVisible();
    await expect(plays).toContainText("Midnight City");
    await expect(plays).toContainText("Listening app");
    await expect(plays).toContainText("Not matched");
    await expect(page.getByRole("region", { name: "Listening apps", exact: true }).getByRole("textbox", { name: "Address for apps" })).toHaveValue("https://music.example.com/allstarr/listenbrainz");
    await shot(page, "history-plays", width, theme);

    await plays.getByRole("button", { name: /^Edit Dreams by Fleetwood Mac/ }).click();
    const panel = page.getByRole("dialog", { name: "Dreams", exact: true });
    await expect(panel.getByRole("textbox", { name: "Title", exact: true })).toHaveValue("Dreams");
    await expect(panel.getByRole("button", { name: "Save", exact: true })).toBeDisabled();
    await shot(page, "history-plays-panel", width, theme);

    await panel.getByRole("button", { name: "Remove play", exact: true }).click();
    const confirm = page.getByRole("alertdialog", { name: "Remove this play?", exact: true });
    await expect(confirm).toContainText("Scrobbles already sent to Last.fm or ListenBrainz stay there.");
    await shot(page, "history-plays-remove", width, theme);
    await confirm.getByRole("button", { name: "Cancel", exact: true }).click();
    await page.keyboard.press("Escape");
    await expect(panel).toBeHidden();

    const apps = page.getByRole("region", { name: "Listening apps", exact: true });
    await apps.getByRole("button", { name: "Create token", exact: true }).click();
    await expect(apps.getByRole("textbox", { name: "New listening app token" })).toHaveValue(token);
    await apps.scrollIntoViewIfNeeded();
    await shot(page, "history-apps-token", width, theme);
  });
}

test("Editing a play sends only what changed and keeps the list in order", async ({ page }) => {
  const state = await mockHistoryPlays(page);
  await openHistory(page);
  const plays = page.getByRole("region", { name: "Your plays", exact: true });
  await plays.getByRole("button", { name: /^Edit Untitled demo/ }).click();
  const panel = page.getByRole("dialog", { name: "Untitled demo", exact: true });
  await expect(panel).toContainText("Not matched");
  await panel.getByRole("textbox", { name: "Title", exact: true }).fill("   ");
  await expect(panel.getByRole("alert")).toHaveText("Enter the song's title.");
  await expect(panel.getByRole("button", { name: "Save", exact: true })).toBeDisabled();
  await panel.getByRole("textbox", { name: "Title", exact: true }).fill("Teardrop");
  await panel.getByRole("textbox", { name: "Artist", exact: true }).fill("Massive Attack");
  await panel.getByRole("button", { name: "Save", exact: true }).click();
  await expect.poll(() => state.edits).toEqual([{ id: firstPage[2].id, body: { title: "Teardrop", artist: "Massive Attack" } }]);
  await expect(page.getByText("Play updated. It will be matched to the corrected song.")).toBeVisible();
  await expect(plays).toContainText("Teardrop");
  await expect(page.getByRole("dialog", { name: "Teardrop", exact: true }).getByRole("button", { name: "Save", exact: true })).toBeDisabled();

  // A new time moves the play to its place among the loaded plays.
  const local = await page.evaluate(() => { const date = new Date(Date.now() - 90 * 60_000); const pad = (n: number) => String(n).padStart(2, "0"); return `${date.getFullYear()}-${pad(date.getMonth() + 1)}-${pad(date.getDate())}T${pad(date.getHours())}:${pad(date.getMinutes())}`; });
  await page.getByRole("dialog", { name: "Teardrop", exact: true }).getByLabel("Played at").fill(local);
  await page.getByRole("dialog", { name: "Teardrop", exact: true }).getByRole("button", { name: "Save", exact: true }).click();
  await expect.poll(() => state.edits.length).toBe(2);
  expect(Object.keys(state.edits[1].body as object)).toEqual(["playedAt"]);
  await expect(plays.getByRole("button", { name: /^Edit / }).nth(1)).toHaveAccessibleName(/^Edit Teardrop/);
});

test("A play is removed from the keyboard after an in-page confirm", async ({ page }) => {
  const state = await mockHistoryPlays(page);
  await openHistory(page);
  const row = page.getByRole("button", { name: /^Edit Midnight City/ });
  await row.focus();
  await page.keyboard.press("Enter");
  const panel = page.getByRole("dialog", { name: "Midnight City", exact: true });
  await expect(panel).toBeVisible();
  await panel.getByRole("button", { name: "Next play", exact: true }).click();
  await expect(page.getByRole("dialog", { name: "Dreams", exact: true })).toBeVisible();
  await page.getByRole("dialog", { name: "Dreams", exact: true }).getByRole("button", { name: "Previous play", exact: true }).click();
  await expect(panel).toBeVisible();
  await panel.getByRole("button", { name: "Remove play", exact: true }).focus();
  await page.keyboard.press("Enter");
  const confirm = page.getByRole("alertdialog", { name: "Remove this play?", exact: true });
  await expect(confirm).toBeVisible();
  await confirm.getByRole("button", { name: "Remove", exact: true }).focus();
  await page.keyboard.press("Enter");
  await expect.poll(() => state.removed).toEqual([firstPage[0].id]);
  await expect(confirm).toBeHidden();
  await expect(panel).toBeHidden();
  await expect(page.getByRole("button", { name: /^Edit Midnight City/ })).toHaveCount(0);
  await expect(page.getByText("Play removed.")).toBeVisible();
  await expect(page.getByRole("button", { name: /^Edit Dreams/ })).toBeFocused();
});

test("Older plays load from the cursor the list returned", async ({ page }) => {
  const state = await mockHistoryPlays(page);
  await openHistory(page);
  await page.getByRole("button", { name: "Load older plays", exact: true }).click();
  await expect(page.getByRole("button", { name: /^Edit Heroes/ })).toBeVisible();
  await expect(page.getByRole("button", { name: "Load older plays", exact: true })).toHaveCount(0);
  expect(new URLSearchParams(state.listQueries.at(-1)).get("before")).toBe(firstPage[2].playedAt);
  expect(new URLSearchParams(state.listQueries.at(-1)).get("limit")).toBe("50");
});

test("A listening app token is created once with the relay choice, copied and revoked", async ({ page, context }) => {
  await context.grantPermissions(["clipboard-read", "clipboard-write"]);
  const state = await mockHistoryPlays(page);
  await openHistory(page);
  const apps = page.getByRole("region", { name: "Listening apps", exact: true });
  await expect(apps).toContainText("Keeps plays here only.");
  await apps.getByRole("switch", { name: /Send to connected services/ }).check();
  await expect(apps).toContainText("Plays from this app are also scrobbled to your Last.fm or ListenBrainz.");
  await apps.getByRole("button", { name: "Create token", exact: true }).click();
  await expect.poll(() => state.created).toEqual([{ sendToConnectedServices: true }]);
  await expect(apps).toContainText("Copy this token now");
  await apps.getByRole("button", { name: "Copy token", exact: true }).click();
  expect(await page.evaluate(() => navigator.clipboard.readText())).toBe(token);
  await apps.getByRole("button", { name: "Copy address for apps", exact: true }).click();
  expect(await page.evaluate(() => navigator.clipboard.readText())).toBe("https://music.example.com/allstarr/listenbrainz");
  await expect(apps.getByRole("listitem")).toHaveCount(2);
  await expect(apps.getByRole("listitem").first()).toContainText("Also sends plays to your connected services.");
  await apps.getByRole("button", { name: "Done", exact: true }).click();
  await expect(apps.getByRole("textbox", { name: "New listening app token" })).toHaveCount(0);

  await apps.getByRole("button", { name: /^Revoke token created/ }).last().click();
  const confirm = page.getByRole("alertdialog", { name: "Revoke this token?", exact: true });
  await confirm.getByRole("button", { name: "Revoke", exact: true }).click();
  await expect.poll(() => state.revoked).toEqual([app.id]);
  await expect(apps.getByRole("listitem")).toHaveCount(1);
});

test("Without a music-client address the card says which address to use", async ({ page }) => {
  await mockHistoryPlays(page, { noAddress: true, empty: true });
  await openHistory(page);
  await expect(page.getByRole("region", { name: "Your plays", exact: true })).toContainText("No plays yet");
  const apps = page.getByRole("region", { name: "Listening apps", exact: true });
  await expect(apps.getByRole("button", { name: "Copy address for apps", exact: true })).toBeDisabled();
  await expect(apps).toContainText("Use the address your music apps connect to, followed by /allstarr/listenbrainz.");
  await expect(apps).toContainText("No tokens yet.");
});

test("A refused history explains itself and offers a retry", async ({ page }) => {
  const state = await mockHistoryPlays(page, { failPlays: true });
  await openHistory(page);
  const error = page.getByRole("region", { name: "Your plays", exact: true }).getByRole("alert");
  await expect(error).toContainText("A linked backend listener is required.");
  await error.getByRole("button", { name: /Try again|Retry/ }).click();
  await expect.poll(() => state.listQueries.length).toBeGreaterThan(1);
});
