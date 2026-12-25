import { expect, test, type Page } from "@playwright/test";
import { chooseMenuItem } from "./app-api-mocks";
import { appearance, capture, mockForYou } from "./for-you-fixtures";

async function routing(page: Page, conflict = false, slow = false) {
  await mockForYou(page, { admin: true });
  let order = "deezer,soundcloud,backend",
    release: (() => void) | undefined;
  const writes: Record<string, string>[] = [];
  await page.route("**/api/admin/ui/schema", route =>
    route.fulfill({
      json: {
        providers: [
          { id: "deezer", name: "Deezer" },
          { id: "soundcloud", name: "SoundCloud" },
          { id: "backend", name: "Media server" },
        ],
        configSections: [],
        priorityGroups: [
          { id: "metadata", label: "Search", envKey: "MULTI_PROVIDER_METADATA_ORDER", providers: order.split(",") },
        ],
      },
    }),
  );
  await page.route("**/api/admin/providers/scores", route =>
    route.fulfill({
      json: {
        providers: [
          { providerId: "deezer", capabilities: [{ capability: "metadata", score: 50 }] },
          { providerId: "soundcloud", capabilities: [{ capability: "metadata", score: 90 }] },
        ],
      },
    }),
  );
  await page.route("**/api/admin/config", async route => {
    if (route.request().method() === "POST") {
      const updates = route.request().postDataJSON().updates;
      writes.push(updates);
      if (slow && writes.length === 1)
        await new Promise<void>(resolve => {
          release = resolve;
        });
      if (conflict) {
        order = "backend,soundcloud,deezer";
        return route.fulfill({ status: 409, json: { error: "Order changed in another session." } });
      }
      order = updates.MULTI_PROVIDER_METADATA_ORDER;
      return route.fulfill({ json: { message: "Saved", updatedKeys: Object.keys(updates) } });
    }
    return route.fulfill({ json: { providers: { metadataOrder: order } } });
  });
  await page.goto("/#/settings/routing");
  await expect(page.locator(".routing-group li strong")).toHaveText(["Deezer", "SoundCloud", "Media server"]);
  return { writes, release: () => release?.() };
}

for (const width of [390, 1280])
  for (const theme of ["light", "dark"] as const)
    test(`Source order saves and undoes at ${width}px ${theme}`, async ({ page }) => {
      await appearance(page, width, theme);
      const fixture = await routing(page);
      if (width <= 560) {
        const heights = await page
          .locator(".score-toggle")
          .evaluateAll(buttons => buttons.map(button => button.getBoundingClientRect().height));
        expect(heights).toHaveLength(2);
        expect(Math.min(...heights)).toBeGreaterThanOrEqual(44);
      }
      await expect(page.locator(".routing-group").getByText("Save order", { exact: true })).toHaveCount(0);
      // The Move button opens Move up, Move down and Move to top; a keyboard lands on the first choice. The menu
      // moves focus on a timer, so this runs before the clock is paused.
      const soundcloud = page.getByRole("button", { name: "Move SoundCloud", exact: true });
      await soundcloud.focus();
      await page.keyboard.press("Enter");
      await expect(page.getByRole("menuitem", { name: "Move up", exact: true })).toBeFocused();
      await expect(page.getByRole("menuitem", { name: "Move to top", exact: true })).toBeVisible();
      await page.keyboard.press("Escape");
      await expect(page.getByRole("menuitem")).toHaveCount(0);
      await expect(soundcloud).toBeFocused();
      expect(fixture.writes).toEqual([]);
      await page.clock.install();
      await page.clock.pauseAt(new Date());
      await soundcloud.click();
      await chooseMenuItem(page, "Move up");
      await expect(page.locator(".routing-group").getByRole("status")).toHaveText("SoundCloud moved to position 1.");
      await expect(page.getByRole("region", { name: "Notifications", exact: true }).getByRole("status")).toHaveCount(0);
      await page.clock.runFor(600);
      await page.getByRole("button", { name: "Move Media server", exact: true }).click();
      await chooseMenuItem(page, "Move up");
      await page.clock.runFor(799);
      expect(fixture.writes).toEqual([]);
      await page.clock.runFor(1);
      await expect.poll(() => fixture.writes).toEqual([{ MULTI_PROVIDER_METADATA_ORDER: "soundcloud,backend,deezer" }]);
      await expect(page.getByText("Order saved", { exact: true })).toBeVisible();
      await expect(page.getByRole("menuitem")).toHaveCount(0);
      await capture(page, "routing-undo", width, theme);
      await page.getByRole("button", { name: "Undo", exact: true }).click();
      await page.clock.runFor(800);
      await expect
        .poll(() => fixture.writes.at(-1))
        .toEqual({ MULTI_PROVIDER_METADATA_ORDER: "deezer,soundcloud,backend" });
      await expect(page.locator(".routing-group li strong")).toHaveText(["Deezer", "SoundCloud", "Media server"]);
    });

test("Source rows label their measured columns and leave unmeasured ones out", async ({ page }) => {
  await routing(page);
  const group = page.locator(".routing-group");
  // Search has scores but no audio quality: a Score heading, no Quality column, and no bare dashes.
  await expect(group.locator(".routing-columns span:not(:empty)")).toHaveText(["Source", "Score"]);
  await expect(group.locator(".routing-quality-label")).toHaveCount(0);
  await expect(group.locator("ol")).not.toContainText("—");
  const header = await group.locator(".routing-score-head").boundingBox();
  const chip = await group.locator("li .score-toggle").first().boundingBox();
  expect(Math.abs(header!.x + header!.width / 2 - (chip!.x + chip!.width / 2))).toBeLessThanOrEqual(12);
  await expect(page.getByRole("button", { name: /^Reorder / })).toHaveCount(0);
});

for (const width of [390, 1280])
  test(`A long source list keeps its heading and its Show more row on the list at ${width}px`, async ({ page }) => {
    await appearance(page, width, "dark");
    await mockForYou(page, { admin: true });
    const names = ["Deezer", "SoundCloud", "Qobuz", "Tidal", "Beatport", "Bandcamp", "Lumen Audio", "Media server"];
    const ids = names.map(name => (name === "Media server" ? "backend" : name.toLowerCase().replace(" ", "-")));
    await page.route("**/api/admin/ui/schema", route =>
      route.fulfill({
        json: {
          providers: names.map((name, index) => ({
            id: ids[index],
            name,
            ...(name === "Lumen Audio" ? { useMode: "manualOnly" } : {}),
          })),
          configSections: [],
          priorityGroups: [
            { id: "metadata", label: "Search", envKey: "MULTI_PROVIDER_METADATA_ORDER", providers: ids },
            { id: "download", label: "Downloads", envKey: "MULTI_PROVIDER_DOWNLOAD_ORDER", providers: ids.slice(0, 3) },
          ],
        },
      }),
    );
    await page.route("**/api/admin/providers/scores", route =>
      route.fulfill({
        json: {
          providers: ids.slice(0, 7).map((providerId, index) => ({
            providerId,
            capabilities: [{ capability: "metadata", score: 100 - index * 9 }],
          })),
        },
      }),
    );
    await page.route("**/api/admin/config", route =>
      route.fulfill({ json: { providers: { metadataOrder: ids.join(",") } } }),
    );
    await page.goto("/#/settings/routing");
    const group = page.locator(".routing-group");
    const rows = group.locator("ol > li");
    await expect(rows).toHaveCount(5);
    const box = async (selector: string) => (await group.locator(selector).first().boundingBox())!;
    // The heading's rule is the top of the first row: no loose band between them.
    const heading = await box(".routing-columns");
    const first = await box("ol > li");
    expect(Math.abs(heading.y + heading.height - first.y)).toBeLessThanOrEqual(1);
    // Show more follows the last row at once, and its words start where the names do.
    const more = group.getByRole("button", { name: "Show 3 more", exact: true });
    const last = (await rows.last().boundingBox())!;
    const footer = await box("footer.routing-more");
    expect(Math.abs(last.y + last.height - footer.y)).toBeLessThanOrEqual(1);
    const name = await box("ol > li strong");
    await capture(page, "routing-long-list", width, "dark");
    const words = await more.evaluate(button => {
      const text = [...button.childNodes].find(node => node.nodeType === Node.TEXT_NODE && node.textContent?.trim())!;
      const range = document.createRange();
      range.selectNodeContents(text);
      return [...range.getClientRects()].find(rect => rect.width > 0)!.x;
    });
    expect(Math.abs(words - name.x), `words at ${words}, names at ${name.x}`).toBeLessThanOrEqual(2);
    // The list starts under the card's title, on the same inset.
    const title = await box("h3");
    expect(Math.abs(heading.x - title.x)).toBeLessThanOrEqual(1);
    await more.click();
    await expect(rows).toHaveCount(8);
    await expect(group.getByRole("button", { name: "Show fewer", exact: true })).toBeVisible();
    // A manual source's pill holds its whole word, inside its own column.
    const pill = rows.filter({ hasText: "Lumen Audio" }).locator(".score-chip");
    await expect(pill).toHaveText("Manual");
    const fit = await pill.evaluate(chip => {
      const range = document.createRange();
      range.selectNodeContents(chip);
      const [word, edge, button] = [range, chip, chip.parentElement!].map(item => item.getBoundingClientRect());
      const move = chip.closest("li")!.querySelector(".routing-move")!.getBoundingClientRect();
      const head = chip.closest(".routing-group")!.querySelector(".routing-score-head")!.getBoundingClientRect();
      return {
        inside: word.left >= edge.left + 1 && word.right <= edge.right - 1,
        clear: button.right <= move.left,
        centred: Math.abs((edge.left + edge.right) / 2 - (head.left + head.right) / 2),
      };
    });
    expect(fit.inside, "the word sits inside its pill").toBe(true);
    expect(fit.clear, "the pill stays clear of the move button").toBe(true);
    expect(fit.centred, "the pill sits under its Score heading").toBeLessThanOrEqual(1);
    await capture(page, "routing-long-list-open", width, "dark");
  });

test("Source order saves drag and score changes automatically", async ({ page }) => {
  const fixture = await routing(page);
  const rows = page.locator(".routing-group li");
  await rows.nth(1).dispatchEvent("dragstart");
  await rows.first().dispatchEvent("drop");
  await rows.first().dispatchEvent("dragend");
  await expect(page.locator(".routing-group").getByRole("status")).toHaveText("SoundCloud moved to position 1.");
  await expect
    .poll(() => fixture.writes.at(-1))
    .toEqual({ MULTI_PROVIDER_METADATA_ORDER: "soundcloud,deezer,backend" });
  await page.getByRole("button", { name: "Sort by score", exact: true }).click();
  await expect
    .poll(() => fixture.writes.at(-1))
    .toEqual({ MULTI_PROVIDER_METADATA_ORDER: "backend,soundcloud,deezer" });
});

test("Source order reloads after a conflict without retrying stale moves", async ({ page }) => {
  const fixture = await routing(page, true);
  await page.getByRole("button", { name: "Move SoundCloud", exact: true }).click();
  await chooseMenuItem(page, "Move up");
  await expect(page.getByText("Order changed in another session.", { exact: true })).toBeVisible();
  await expect(page.locator(".routing-group li strong")).toHaveText(["Media server", "SoundCloud", "Deezer"]);
  expect(fixture.writes).toHaveLength(1);
});

test("Source order retains moves made while a save is pending", async ({ page }) => {
  const fixture = await routing(page, false, true);
  await page.getByRole("button", { name: "Move SoundCloud", exact: true }).click();
  await chooseMenuItem(page, "Move up");
  await expect.poll(() => fixture.writes.length).toBe(1);
  await page.getByRole("button", { name: "Move Media server", exact: true }).click();
  await chooseMenuItem(page, "Move up");
  fixture.release();
  await expect
    .poll(() => fixture.writes.at(-1))
    .toEqual({ MULTI_PROVIDER_METADATA_ORDER: "soundcloud,backend,deezer" });
  await expect(page.locator(".routing-group li strong")).toHaveText(["SoundCloud", "Media server", "Deezer"]);
});

test("Source order conflict waits for a pending refresh before reloading", async ({ page }) => {
  await page.addInitScript(() => {
    const json = Response.prototype.json;
    Response.prototype.json = async function () {
      try {
        return await json.call(this);
      } finally {
        if (this.status === 409) Object.assign(window, { orderConflictRead: true });
      }
    };
  });
  const fixture = await routing(page, true);
  let release!: () => void,
    held = false;
  const pending = new Promise<void>(resolve => {
    release = resolve;
  });
  await page.route("**/api/admin/config", async route => {
    if (route.request().method() !== "GET" || held) return route.fallback();
    held = true;
    await pending;
    return route.fulfill({ json: { providers: { metadataOrder: "deezer,soundcloud,backend" } } });
  });
  await page.evaluate(() => window.dispatchEvent(new Event("focus")));
  await expect.poll(() => held).toBe(true);
  await page.getByRole("button", { name: "Move SoundCloud", exact: true }).click();
  await chooseMenuItem(page, "Move up");
  await page.waitForFunction(() => (window as unknown as { orderConflictRead?: boolean }).orderConflictRead);
  release();
  await expect(page.locator(".routing-group li strong")).toHaveText(["Media server", "SoundCloud", "Deezer"]);
  await expect(page.getByText("Order changed in another session.", { exact: true })).toBeVisible();
  expect(fixture.writes).toHaveLength(1);
});
