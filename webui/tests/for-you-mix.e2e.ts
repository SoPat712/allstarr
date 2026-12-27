import { expect, test } from "@playwright/test";
import { chooseMenuItem } from "./app-api-mocks";
import { appearance, capture, mockForYou, openHome, songs } from "./for-you-fixtures";

test.afterEach(async ({ page }) => {
  expect(await page.pageErrors()).toEqual([]);
});
for (const width of [390, 1280])
  for (const theme of ["light", "dark"] as const)
    test(`Mix sheet at ${width}px ${theme}`, async ({ page }) => {
      await appearance(page, width, theme);
      await mockForYou(page);
      await openHome(page);
      await page
        .getByRole("region", { name: "Made for you", exact: true })
        .getByRole("button", { name: "Open Blend 1", exact: true })
        .click();
      await expect(page).toHaveURL(/mix=daily-1/);
      await expect(page.getByRole("dialog").getByText("Played 6 times in 30 days")).toBeVisible();
      await expect(
        page.getByRole("dialog").getByRole("list", { name: "Songs", exact: true }).getByRole("listitem"),
      ).toHaveCount(songs.length);
      await capture(page, "mix", width, theme);
      await page.goBack();
      await expect(page.getByRole("dialog")).toHaveCount(0);
    });
test("Mix explanation is omitted when recipe evidence is unavailable", async ({ page }) => {
  await mockForYou(page);
  await page.goto("/#/for-you?mix=daily-1");
  await expect(page.getByRole("dialog")).toBeVisible();
  await expect(page.getByText("How this mix is made", { exact: true })).toHaveCount(0);
  await expect(page.getByText("Refresh this mix to see its recipe details.", { exact: true })).toHaveCount(0);
});
test("Song feedback and preference undo", async ({ page }) => {
  const state = await mockForYou(page);
  await page.goto("/#/for-you?mix=daily-1");
  await page.getByRole("button", { name: "Actions for Blue morning", exact: true }).click();
  await page.getByRole("menuitem", { name: "Not for me", exact: true }).focus();
  await page.keyboard.press("Enter");
  await expect(page.getByRole("dialog").getByText("Blue morning", { exact: true })).toHaveCount(0);
  await page.getByRole("button", { name: "Undo", exact: true }).click();
  await expect.poll(() => state.taste.nudges.length).toBe(0);
  expect(state.calls.some(call => call.method === "DELETE" && call.path === "/api/admin/taste/nudge")).toBe(true);
});
test("Adding a mix is one click and the same place removes it", async ({ page }) => {
  const state = await mockForYou(page);
  state.cards[0].inApps = false;
  await page.goto("/#/for-you?mix=daily-1");
  await page.getByRole("dialog").getByRole("button", { name: "Add to apps", exact: true }).click();
  await expect(page.getByRole("dialog").getByText("✓ In your apps", { exact: true })).toBeVisible();
  // One wording everywhere: no separate switch label or Playlists link.
  await expect(page.getByRole("dialog").getByRole("link", { name: "Manage in Playlists" })).toHaveCount(0);
  await expect(page.getByRole("dialog").getByRole("switch", { name: "In your apps" })).toHaveCount(0);
  expect(state.calls.filter(call => call.path.endsWith("/in-apps"))).toEqual([
    { path: "/api/admin/mixes/daily-1/in-apps", method: "POST", body: null },
  ]);
  await expect(page.getByRole("dialog").getByRole("button", { name: "Remove from apps", exact: true })).toBeEnabled();
  await expect(page.getByRole("dialog").getByRole("button", { name: "Add to apps", exact: true })).toHaveCount(0);
});
for (const admin of [false, true])
  test(`Household availability gates adding for ${admin ? "administrators" : "listeners"}`, async ({ page }) => {
    const state = await mockForYou(page, { admin, publish: false });
    state.cards[0].inApps = false;
    await page.goto("/#/for-you?mix=daily-1");
    await expect(page.getByRole("dialog").getByRole("button", { name: "Add to apps", exact: true })).toBeDisabled();
    await expect(
      page.getByRole("dialog").getByText("Your admin hasn't allowed adding mixes.", { exact: true }),
    ).toBeVisible();
    state.publish = true;
    await page.getByRole("button", { name: "Update now", exact: true }).click();
    await expect(page.getByRole("dialog").getByRole("button", { name: "Add to apps", exact: true })).toBeEnabled();
    expect(state.calls.some(call => call.path === "/api/admin/mixes/publish-setting")).toBe(false);
  });
test("Added state survives the household gate and readiness", async ({ page }) => {
  const state = await mockForYou(page, { publish: false });
  state.cards[0].readiness.ready = false;
  await page.goto("/#/for-you?mix=daily-1");
  await expect(page.getByRole("dialog").getByText("✓ In your apps", { exact: true })).toBeVisible();
  await expect(page.getByRole("dialog").getByRole("button", { name: "Remove from apps", exact: true })).toBeEnabled();
});
test("An add failure leaves the action available for retry", async ({ page }) => {
  const state = await mockForYou(page);
  state.cards[0].inApps = false;
  let failing = true;
  await page.route("**/api/admin/mixes/daily-1/in-apps", route =>
    failing ? route.fulfill({ status: 503, json: {} }) : route.fallback(),
  );
  await page.goto("/#/for-you?mix=daily-1");
  const add = page.getByRole("dialog").getByRole("button", { name: "Add to apps", exact: true });
  await add.click();
  await expect(page.getByRole("alert")).toContainText("Your mix could not be updated. Try again.");
  await expect(add).toBeEnabled();
  const boxes = await Promise.all([add.boundingBox(), page.getByRole("alert").boundingBox()]);
  expect(boxes[0] && boxes[1]).toBeTruthy();
  // The error and the button never cover each other.
  const [control, alert] = [boxes[0]!, boxes[1]!];
  expect(
    alert.y + alert.height <= control.y ||
      control.y + control.height <= alert.y ||
      alert.x + alert.width <= control.x ||
      control.x + control.width <= alert.x,
  ).toBe(true);
  failing = false;
  await add.click();
  await expect(page.getByRole("dialog").getByText("✓ In your apps", { exact: true })).toBeVisible();
});
test("Mix detail can retry after the first load fails", async ({ page }) => {
  await mockForYou(page);
  let failing = true;
  await page.route("**/api/admin/mixes/daily-1", route =>
    failing ? route.fulfill({ status: 503, json: {} }) : route.fallback(),
  );
  await page.goto("/#/for-you?mix=daily-1");
  await expect(page.getByRole("dialog").getByRole("alert")).toContainText("Couldn't load this mix.");
  failing = false;
  await page.getByRole("dialog").getByRole("button", { name: "Try again", exact: true }).click();
  await expect(
    page.getByRole("dialog").getByRole("list", { name: "Songs", exact: true }).getByRole("listitem"),
  ).toHaveCount(songs.length);
});
test("Not-ready mix artwork keeps its colour and explanation", async ({ page }) => {
  const state = await mockForYou(page, { partial: true });
  state.cards.find(card => card.id === "daily-4")!.inApps = false;
  await page.goto("/#/for-you?mix=daily-4");
  await expect(page.getByRole("dialog").locator(".mix-artwork")).toHaveCSS("opacity", "1");
  await expect(
    page.getByText("Play about 80 more songs, or import your listening history.", { exact: true }),
  ).toBeVisible();
  await expect(page.getByRole("dialog").getByRole("button", { name: "Add to apps", exact: true })).toBeEnabled();
});
test("Refresh throttle stays in effect after a rejected request", async ({ page }) => {
  await mockForYou(page);
  await page.goto("/#/for-you?mix=daily-1");
  await page.getByRole("button", { name: "Update now", exact: true }).click();
  await expect(page.getByRole("button", { name: "Update now", exact: true })).toBeDisabled();
});
test("Undo preserves other and subsequently edited preferences", async ({ page }) => {
  const state = await mockForYou(page);
  await page.goto("/#/for-you?mix=daily-1");
  // Chosen from the keyboard, so the docked panel's resize can't move the menu item from under the pointer.
  await page.getByRole("button", { name: "Actions for Blue morning", exact: true }).click();
  await page.getByRole("menuitem", { name: "Not for me", exact: true }).focus();
  await page.keyboard.press("Enter");
  await expect(page.getByRole("button", { name: "Undo", exact: true })).toBeVisible();
  state.taste.nudges.push({ kind: "tag", name: "pop", mode: "more", expiresAt: null });
  state.taste.nudges[0].mode = "never";
  await page.getByRole("button", { name: "Undo", exact: true }).click();
  await expect(page.getByText("Your choice has changed since then. You can edit it in Your taste.")).toBeVisible();
  expect(state.taste.nudges.map(item => item.mode)).toEqual(["never", "more"]);
});
test("More today and hiding an artist use song actions", async ({ page }) => {
  const state = await mockForYou(page);
  state.songs.push(structuredClone(state.songs[1]));
  await page.goto("/#/for-you?mix=daily-1");
  await page.getByRole("button", { name: "Actions for Blue morning", exact: true }).click();
  // The submenu is opened from the keyboard, so the docked panel's resize can't move it under the pointer.
  await page.getByRole("menuitem", { name: "More like this", exact: true }).focus();
  await page.keyboard.press("ArrowRight");
  await expect(page.getByRole("menuitem", { name: "Today only", exact: true })).toBeFocused();
  await page.keyboard.press("Enter");
  await expect.poll(() => state.calls.find(call => call.body?.kind === "moreLikeThis")?.body.todayOnly).toBe(true);
  // A song you want more of stays in the mix.
  await expect(page.getByText("Your mixes will follow your choice")).toBeVisible();
  await expect(page.getByRole("button", { name: "Actions for Blue morning", exact: true })).toBeVisible();
  const quietActions = page
    .getByRole("listitem")
    .filter({ hasText: "Quiet water" })
    .first()
    .getByRole("button", { name: "Actions for Quiet water", exact: true });
  await expect(quietActions).toBeEnabled();
  await quietActions.click();
  await chooseMenuItem(page, "Don't play this artist");
  await expect.poll(() => state.calls.some(call => call.body?.kind === "neverArtist")).toBe(true);
});

for (const dismiss of ["back", "close"] as const)
  test(`Mix ${dismiss} retains the loaded shelves and document`, async ({ page }) => {
    const state = await mockForYou(page);
    const documents: string[] = [];
    page.on("request", request => {
      if (request.isNavigationRequest() && request.resourceType() === "document") documents.push(request.url());
    });
    await page.clock.install({ time: new Date("2026-10-29T12:00:00Z") });
    await page.clock.pauseAt(new Date("2026-10-29T12:00:01Z"));
    await openHome(page);
    const shelf = page.getByRole("region", { name: "Made for you", exact: true });
    await expect(shelf.locator(".mix-open")).toHaveCount(8);
    await shelf.evaluate(element => Reflect.set(element, "retainedShelf", true));
    const initialReads = state.calls.filter(call => call.path === "/api/admin/mixes").length;
    const initialDocuments = documents.length;
    let blockedReads = 0;
    await page.route(
      url => url.pathname === "/api/admin/mixes",
      () => {
        blockedReads++;
        return new Promise(() => {});
      },
    );
    await shelf.getByRole("button", { name: /^Open Blend 1/, exact: false }).click();
    await expect(
      page.getByRole("dialog").getByRole("list", { name: "Songs", exact: true }).getByRole("listitem"),
    ).toHaveCount(songs.length);
    if (dismiss === "back") await page.goBack();
    else await page.getByRole("button", { name: "Close", exact: true }).click();
    await expect(page).toHaveURL(/#\/for-you$/);
    await expect(page.getByRole("dialog")).toHaveCount(0);
    await expect(shelf).toBeVisible();
    expect(await shelf.evaluate(element => Reflect.get(element, "retainedShelf"))).toBe(true);
    await expect(page.getByRole("region", { name: "Loading Made for you", exact: true })).toHaveCount(0);
    expect(blockedReads).toBe(0);
    expect(state.calls.filter(call => call.path === "/api/admin/mixes")).toHaveLength(initialReads);
    expect(documents).toHaveLength(initialDocuments);
    await page.evaluate(() => window.dispatchEvent(new Event("focus")));
    await page.clock.runFor(300);
    await expect.poll(() => blockedReads).toBe(1);
    await expect(shelf).toBeVisible();
    expect(await shelf.evaluate(element => Reflect.get(element, "retainedShelf"))).toBe(true);
    await expect(page.getByRole("region", { name: "Loading Made for you", exact: true })).toHaveCount(0);
  });

test("Available songs remain visible with a readiness warning", async ({ page }) => {
  const state = await mockForYou(page);
  state.cards[0].readiness = { ready: false, message: "More listening will improve this mix." };
  await page.goto("/#/for-you?mix=daily-1");
  await expect(
    page.getByRole("dialog").getByRole("list", { name: "Songs", exact: true }).getByRole("listitem"),
  ).toHaveCount(songs.length);
  await expect(page.getByRole("dialog").getByText("More listening will improve this mix.")).toBeVisible();
});

test("Repeated songs in a service mix render and unchanged refreshes retain rows and scroll", async ({ page }) => {
  const state = await mockForYou(page);
  state.cards.push({
    ...state.cards[0],
    id: "similar",
    name: "Similar to your top tracks",
    kind: "external",
    section: "yourServices",
    sourceLabel: "Last.fm",
  });
  await page.clock.install();
  await page.goto("/#/for-you?mix=similar");
  const dialog = page.getByRole("dialog"),
    rows = dialog.getByRole("list", { name: "Songs", exact: true }).getByRole("listitem");
  await expect(rows).toHaveCount(9);
  await expect(dialog.getByText("Blue morning", { exact: true })).toHaveCount(2);
  await expect(page.locator(".for-you .mix-card").first()).toBeAttached();
  await rows.first().evaluate(element => Reflect.set(element, "retainedRow", true));
  await dialog.locator(".panel-body").evaluate(element => {
    element.scrollTop = 200;
  });
  const scroll = await dialog.locator(".panel-body").evaluate(element => element.scrollTop);
  await page.evaluate(() => window.dispatchEvent(new Event("focus")));
  await page.clock.runFor(300);
  await expect.poll(() => state.calls.filter(call => call.path === "/api/admin/mixes/similar").length).toBe(2);
  expect(await rows.first().evaluate(element => Reflect.get(element, "retainedRow"))).toBe(true);
  expect(await dialog.locator(".panel-body").evaluate(element => element.scrollTop)).toBe(scroll);
  await page.evaluate(() => window.dispatchEvent(new Event("focus")));
  await page.clock.runFor(10_000);
  expect(state.calls.filter(call => call.path === "/api/admin/mixes/similar")).toHaveLength(2);
  await expect.poll(() => state.calls.filter(call => call.path === "/api/admin/mixes").length).toBe(2);
  await page.getByRole("button", { name: "Close", exact: true }).click();
  await page.reload();
  await expect.poll(() => state.calls.filter(call => call.path === "/api/admin/mixes").length).toBe(3);
});

test("Song actions stay enabled during a pending background refresh and its cooldown", async ({ page }) => {
  const state = await mockForYou(page);
  await page.clock.install();
  await page.goto("/#/for-you?mix=daily-1");
  const actions = page.getByRole("button", { name: "Actions for Blue morning", exact: true });
  await expect(actions).toBeEnabled();
  let refreshes = 0,
    release!: () => void;
  const pending = new Promise<void>(resolve => {
    release = resolve;
  });
  await page.route(/\/api\/admin\/mixes\/daily-1(\?.*)?$/, async route => {
    refreshes++;
    await pending;
    await route.fallback();
  });
  await page.evaluate(() => window.dispatchEvent(new Event("focus")));
  await page.clock.runFor(300);
  await expect.poll(() => refreshes).toBe(1);
  await expect(actions).toBeEnabled();
  await actions.click();
  await expect(page.getByRole("menuitem", { name: "Not for me", exact: true })).toBeVisible();
  await page.keyboard.press("Escape");
  release();
  await expect.poll(() => state.calls.filter(call => call.path === "/api/admin/mixes/daily-1").length).toBe(2);
  await page.evaluate(() => window.dispatchEvent(new Event("focus")));
  await page.clock.runFor(1_000);
  expect(refreshes).toBe(1);
  await expect(actions).toBeEnabled();
});

for (const outcome of ["Succeeded", "Failed"] as const)
  test(`Queued mix refresh reports ${outcome} through live updates`, async ({ page }) => {
    await page.addInitScript(() => {
      let stream: FixtureStream;
      class FixtureStream {
        listeners = new Map<string, (event: MessageEvent<string>) => void>();
        constructor() {
          stream = this;
        }
        addEventListener(name: string, listener: (event: MessageEvent<string>) => void) {
          this.listeners.set(name, listener);
        }
        close() {}
      }
      Object.defineProperty(window, "EventSource", { value: FixtureStream });
      Reflect.set(window, "finishMixJob", () =>
        stream.listeners.get("update")?.(
          new MessageEvent("update", {
            data: JSON.stringify({ eventId: "mix-finished", resource: "job", resourceId: "mix-job", revision: 1 }),
          }),
        ),
      );
    });
    const state = await mockForYou(page);
    let jobState = "Running",
      jobReads = 0,
      refreshRequests = 0;
    await page.route("**/api/admin/mixes/daily-1/refresh", route => {
      refreshRequests++;
      return route.fulfill({ json: { jobId: "mix-job" } });
    });
    await page.route("**/api/admin/jobs/mix-job?*", route => {
      jobReads++;
      return route.fulfill({ json: { job: { id: "mix-job", state: jobState } } });
    });
    await page.clock.install();
    await page.goto("/#/for-you?mix=daily-1");
    await page.getByRole("button", { name: "Update now", exact: true }).click();
    await expect(page.getByText("Updating this mix…", { exact: true })).toBeVisible();
    await expect.poll(() => jobReads).toBe(1);
    await page.clock.runFor(10_000);
    expect(jobReads).toBe(1);
    if (outcome === "Succeeded") state.songs[0].song.title = "Freshly refreshed song";
    jobState = outcome;
    await page.evaluate(() => Reflect.get(window, "finishMixJob")());
    await expect(
      page.getByText(
        outcome === "Succeeded" ? "Your mix is up to date." : "Your mix could not be updated. Try again.",
        { exact: true },
      ),
    ).toBeVisible();
    if (outcome === "Succeeded")
      await expect(page.getByRole("dialog").getByText("Freshly refreshed song", { exact: true })).toBeVisible();
    else await expect(page.getByText("Your mix is up to date.", { exact: true })).toHaveCount(0);
    expect(jobReads).toBe(2);
    await page.getByRole("button", { name: "Close", exact: true }).click();
    const before = state.calls.filter(call => call.path === "/api/admin/mixes").length;
    await page.reload();
    await expect.poll(() => state.calls.filter(call => call.path === "/api/admin/mixes").length).toBe(before + 1);
    expect(refreshRequests).toBe(1);
  });

test("Mix visibility recovers from failure, saves immediately and Undo restores it", async ({ page }) => {
  const state = await mockForYou(page);
  let failing = true;
  await page.route("**/api/admin/mixes/daily-1/in-apps", route =>
    failing ? route.fulfill({ status: 503, json: {} }) : route.fallback(),
  );
  await page.goto("/#/for-you?mix=daily-1");
  const dialog = page.getByRole("dialog");
  const remove = dialog.getByRole("button", { name: "Remove from apps", exact: true });
  await expect(dialog.getByText("✓ In your apps", { exact: true })).toBeVisible();
  await remove.click();
  await expect(page.getByRole("alert")).toContainText("Your mix could not be updated");
  await expect(dialog.getByText("✓ In your apps", { exact: true })).toBeVisible();
  await expect(remove).toBeEnabled();
  failing = false;
  await remove.click();
  await expect(dialog.getByRole("button", { name: "Add to apps", exact: true })).toBeEnabled();
  const saved = page.getByRole("status").filter({ hasText: "Removed from your apps" });
  await saved.getByRole("button", { name: "Undo", exact: true }).click();
  await expect(dialog.getByText("✓ In your apps", { exact: true })).toBeVisible();
  await expect(remove).toBeEnabled();
  expect(state.calls.filter(call => call.path.endsWith("/in-apps")).map(call => call.method)).toEqual([
    "DELETE",
    "POST",
  ]);
});
