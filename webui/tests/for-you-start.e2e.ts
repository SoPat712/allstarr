import { expect, test } from "@playwright/test";
import { appearance, capture, mockForYou, openHome } from "./for-you-fixtures";
for (const width of [390, 1280])
  for (const theme of ["light", "dark"] as const)
    test(`Seed preview and save at ${width}px ${theme}`, async ({ page }) => {
      await appearance(page, width, theme);
      const state = await mockForYou(page);
      await openHome(page);
      await page.getByRole("button", { name: "Start a mix", exact: true }).click();
      await page.getByRole("searchbox", { name: "Start a mix from a song or artist" }).fill("gold");
      await page.getByRole("button", { name: "Golden hour by Mira", exact: true }).click();
      const dialog = page.getByRole("dialog", { name: "Start a mix" });
      await expect(dialog.getByText("Calm sound").first()).toBeVisible();
      await expect(dialog.getByRole("list", { name: "Songs", exact: true }).getByRole("listitem")).toHaveCount(3);
      expect(
        await dialog.locator(".preview-songs").evaluate(element => {
          const bounds = element.getBoundingClientRect();
          return [...element.querySelectorAll("li")].every(row => {
            const rect = row.getBoundingClientRect();
            return rect.top >= bounds.top - 1 && rect.bottom <= bounds.bottom + 1;
          });
        }),
      ).toBe(true);
      const previewBounds = await dialog.locator(".preview-songs").boundingBox(),
        optionsBounds = await dialog.locator(".mix-options").boundingBox();
      expect(optionsBounds!.y).toBeGreaterThanOrEqual(previewBounds!.y + previewBounds!.height);
      await expect(dialog.getByRole("switch", { name: "Add to apps", exact: true })).toBeVisible();
      // The search label repeats the description, so only screen readers hear it.
      await expect(dialog.getByText("Start a mix from a song or artist", { exact: true })).toHaveClass(/sr-only/);
      // On a phone the dialog is a bottom sheet from edge to edge.
      if (width === 390) {
        const sheet = (await dialog.boundingBox())!;
        expect(Math.round(sheet.x)).toBe(0);
        expect(Math.round(sheet.width)).toBe(390);
        await dialog.getByLabel("Mix name").focus();
        await page.keyboard.press("Tab");
        const apps = dialog.getByRole("switch", { name: "Add to apps", exact: true });
        await expect(apps).toBeFocused();
        await expect(apps).toBeInViewport({ ratio: 1 });
      }
      await capture(page, "preview", width, theme);
      await dialog.getByLabel("Mix name").fill("Evening listening");
      await dialog.getByRole("button", { name: "Start mix", exact: true }).click();
      await expect(
        page.getByRole("region", { name: "Your mixes", exact: true }).getByText("Evening listening"),
      ).toBeVisible();
      expect(state.calls.find(call => call.path === "/api/admin/mixes/start")?.body).toEqual({
        seedKind: "song",
        seedId: "seed",
        length: 25,
      });
    });
test("Library songs show while services are still searching", async ({ page }) => {
  await mockForYou(page);
  let finish!: () => void;
  const answered = new Promise<void>(resolve => {
      finish = resolve;
    }),
    asked: URL[] = [];
  await page.route("**/api/admin/track-matches/targets/provider?*", async route => {
    asked.push(new URL(route.request().url()));
    await answered;
    await route.fulfill({
      json: {
        tracks: [
          {
            id: "lucid",
            externalProvider: "catalog",
            externalId: "lucid",
            title: "Lucid dreams",
            artist: "Juice WRLD",
            artworkUrl: null,
          },
        ],
        providers: ["catalog"],
      },
    });
  });
  await openHome(page);
  await page.getByRole("button", { name: "Start a mix", exact: true }).click();
  await page.getByRole("searchbox", { name: "Start a mix from a song or artist" }).fill("gold");
  const mix = page.getByRole("region", { name: "Start a mix", exact: true }),
    pending = mix.getByRole("status").filter({ hasText: "Still searching services…" });
  await expect(mix.getByRole("button", { name: "Golden hour by Mira", exact: true })).toBeVisible();
  await expect(pending).toBeVisible();
  await expect(mix.getByText("Searching…", { exact: true })).toBeHidden();
  expect(asked.map(url => url.searchParams.get("answer"))).toEqual(["fast"]);
  finish();
  await expect(pending).toBeHidden();
  await expect(mix.getByRole("button")).toHaveCount(2);
  await expect(mix.locator(".seed-results .item-row")).toHaveText([/Golden hour/, /Lucid dreams/]);
});
test("A late service answer for an earlier search is dropped", async ({ page }) => {
  await mockForYou(page);
  let finish!: () => void;
  const answered = new Promise<void>(resolve => {
    finish = resolve;
  });
  await page.route("**/api/admin/track-matches/targets/provider?*", async route => {
    const early = new URL(route.request().url()).searchParams.get("query") === "gold";
    if (early) await answered;
    await route.fulfill({
      json: {
        tracks: [
          {
            id: early ? "early" : "late",
            externalProvider: "catalog",
            externalId: early ? "early" : "late",
            title: early ? "Old answer" : "Golden days",
            artist: "Sol",
            artworkUrl: null,
          },
        ],
        providers: ["catalog"],
      },
    });
  });
  await openHome(page);
  await page.getByRole("button", { name: "Start a mix", exact: true }).click();
  const search = page.getByRole("searchbox", { name: "Start a mix from a song or artist" }),
    mix = page.getByRole("region", { name: "Start a mix", exact: true });
  await search.fill("gold");
  await expect(mix.getByRole("status").filter({ hasText: "Still searching services…" })).toBeVisible();
  await search.fill("golden");
  await expect(mix.getByRole("button")).toHaveCount(2);
  await expect(mix.locator(".seed-results .item-row")).toHaveText([/Golden hour/, /Golden days/]);
  const late = page.waitForResponse(
    response => new URL(response.url()).searchParams.get("query") === "gold" && response.url().includes("/provider?"),
  );
  finish();
  await (await late).finished();
  await page.evaluate(() => new Promise(requestAnimationFrame));
  await expect(mix.getByRole("button")).toHaveCount(2);
  await expect(mix.locator(".seed-results .item-row")).toHaveText([/Golden hour/, /Golden days/]);
});
test("Picking a library song before services answer keeps the list closed", async ({ page }) => {
  await mockForYou(page);
  let finish!: () => void;
  const answered = new Promise<void>(resolve => {
    finish = resolve;
  });
  await page.route("**/api/admin/track-matches/targets/provider?*", async route => {
    await answered;
    await route.fulfill({
      json: {
        tracks: [
          {
            id: "lucid",
            externalProvider: "catalog",
            externalId: "lucid",
            title: "Lucid dreams",
            artist: "Juice WRLD",
            artworkUrl: null,
          },
        ],
        providers: ["catalog"],
      },
    });
  });
  await openHome(page);
  await page.getByRole("button", { name: "Start a mix", exact: true }).click();
  await page.getByRole("searchbox").fill("gold");
  await page.getByRole("button", { name: "Golden hour by Mira", exact: true }).click();
  await expect(page.getByRole("dialog", { name: "Start a mix" })).toBeVisible();
  const late = page.waitForResponse(response => response.url().includes("/provider?"));
  finish();
  await (await late).finished();
  await page.evaluate(() => new Promise(requestAnimationFrame));
  await expect(page.locator(".seed-results")).toHaveCount(0);
});
test("A pending save keeps its preview stable", async ({ page }) => {
  await mockForYou(page);
  let finish!: () => void;
  const saved = new Promise<void>(resolve => {
    finish = resolve;
  });
  await page.route("**/api/admin/mixes/start/preview/save", async route => {
    await saved;
    await route.fallback();
  });
  await openHome(page);
  await page.getByRole("button", { name: "Start a mix", exact: true }).click();
  await page.getByRole("searchbox").fill("gold");
  await page.getByRole("button", { name: "Golden hour by Mira", exact: true }).click();
  const dialog = page.getByRole("dialog");
  await dialog.getByRole("button", { name: "Start mix" }).click();
  await expect(dialog.getByRole("button", { name: "Mix length", exact: true })).toBeDisabled();
  await expect(dialog.getByRole("button", { name: "Cancel" })).toBeDisabled();
  await expect(dialog.getByLabel("Mix name")).toBeDisabled();
  await expect(dialog.getByText("Played 6 times in 30 days", { exact: true })).toBeVisible();
  finish();
  await expect(dialog).toBeHidden();
  await expect(page.getByRole("button", { name: "Open Golden hour Mix", exact: true })).toBeVisible();
});
