import { expect, test, type Page } from "@playwright/test";
import type { DamagedFile } from "../src/lib/library-damaged-files";
import { mockForYou } from "./for-you-fixtures";
import { expectNoEscapedText } from "./layout-geometry";
import { expectContainedMobileGeometry } from "./mobile-geometry";

const token = "csrf-fixture-token";
const jobId = "c0000000-0000-4000-8000-000000000001";
const id = (index: number) => `d0000000-0000-4000-8000-00000000000${index}`;

const files = (): DamagedFile[] => [
  {
    id: id(1),
    libraryTrackId: "f0000000-0000-4000-8000-000000000001",
    title: "Blue morning",
    artist: "North",
    album: "Open skies",
    filePath: "/music/North/Open skies/01 Blue morning.flac",
    ranges: [{ startMs: 21_180, endMs: 29_910 }],
    checkedAt: "2026-12-20T10:00:00Z",
    unopened: false,
    hidden: false,
  },
  {
    id: id(2),
    libraryTrackId: "f0000000-0000-4000-8000-000000000002",
    title: "A very long song title that keeps going and going (Live at the Extremely Long Venue Name)",
    artist: "Willow and the Extremely Long Band Name",
    album: null,
    filePath:
      "/music/Willow and the Extremely Long Band Name/Open skies/07 A very long song title that keeps going.mp3",
    ranges: [
      { startMs: 8_000, endMs: 11_000 },
      { startMs: 60_000, endMs: 61_000 },
      { startMs: 95_000, endMs: 99_000 },
    ],
    checkedAt: "2026-12-21T10:00:00Z",
    unopened: false,
    hidden: false,
  },
];

async function mockDamaged(
  page: Page,
  options: { admin?: boolean; files?: DamagedFile[]; states?: string[]; repaired?: boolean; fail?: string } = {},
) {
  await mockForYou(page, { admin: options.admin ?? true });
  const state = {
    files: options.files ?? files(),
    posts: [] as { path: string; csrf: string | null }[],
    lists: 0,
    states: [...(options.states ?? ["Succeeded"])],
  };
  await page.route(`**/api/admin/jobs/${jobId}**`, route =>
    route.fulfill({
      json: {
        job: { id: jobId, type: "library.file-check", state: state.states.shift() ?? "Succeeded" },
        attempts: [],
        progress: [],
        hasMore: false,
      },
    }),
  );
  await page.route("**/api/admin/library/damaged-files**", async route => {
    const request = route.request(),
      path = new URL(request.url()).pathname.replace("/api/admin/library/damaged-files", "");
    if (path === "") {
      state.lists++;
      return options.fail
        ? route.fulfill({ status: 500, json: { error: options.fail } })
        : route.fulfill({ json: { files: state.files, csrfToken: token } });
    }
    const [, target, action] = path.split("/");
    state.posts.push({ path: `${action} ${target}`, csrf: request.headers()["x-allstarr-csrf"] ?? null });
    const file = state.files.find(item => item.id === target);
    if (!file)
      return route.fulfill({
        status: 404,
        json: { error: "This file isn't marked as damaged any more. Reload the list." },
      });
    if (action === "check") {
      if (options.repaired) state.files = state.files.filter(item => item.id !== target);
      return route.fulfill({ status: 202, json: { jobId } });
    }
    file.hidden = action === "hide";
    return route.fulfill({ json: { hidden: file.hidden } });
  });
  return state;
}

const table = (page: Page) => page.getByRole("table", { name: "Damaged files" });
const row = (page: Page, name: string | RegExp) => table(page).getByRole("row", { name });

test("Lists damaged files with where they break, and sorts them", async ({ page }) => {
  await mockDamaged(page);
  await page.goto("/#/library/damaged");
  await expect(page.getByRole("tab", { name: "Damaged" })).toHaveAttribute("aria-selected", "true");
  const blue = row(page, "Blue morning");
  await expect(blue).toContainText("North · Open skies");
  await expect(blue).toContainText("0:21 to 0:30");
  await expect(blue).toContainText("/music/North/Open skies/01 Blue morning.flac");
  await expect(row(page, /^A very long/)).toContainText("and 2 more places");
  // Nothing is hidden, so there is nothing to choose between.
  await expect(page.getByRole("radiogroup", { name: "Damaged file filters" })).toHaveCount(0);
  await expect(table(page).locator("tbody tr").first()).toContainText("A very long song title");
  await page.getByRole("button", { name: "Song", exact: true }).click();
  await expect(table(page).locator("tbody tr").first()).toContainText("Blue morning");
});

test("Lists a song the media server can't open", async ({ page }) => {
  await mockDamaged(page, { files: [{ ...files()[0], ranges: [], unopened: true }], states: ["Failed"] });
  await page.goto("/#/library/damaged");
  await expect(row(page, "Blue morning")).toContainText("The whole file");
  await expect(row(page, "Blue morning")).toContainText("Your media server can't open it");
  await page.getByRole("button", { name: "Check Blue morning again" }).click();
  await expect(page.getByText("Your media server still can't open “Blue morning”.")).toBeVisible({ timeout: 15_000 });
});

test("Checks a replaced file again and drops it from the list", async ({ page }) => {
  const state = await mockDamaged(page, { states: ["Running", "Succeeded"], repaired: true });
  await page.goto("/#/library/damaged");
  await page.getByRole("button", { name: "Check Blue morning again" }).click();
  await expect(page.getByRole("button", { name: "Check Blue morning again" })).toBeDisabled();
  await expect(page.getByText("No damage found in “Blue morning” any more.")).toBeVisible({ timeout: 15_000 });
  await expect(row(page, "Blue morning")).toHaveCount(0);
  expect(state.posts).toEqual([{ path: `check ${id(1)}`, csrf: token }]);
});

test("Says when a file is still damaged or can't be opened", async ({ page }) => {
  await mockDamaged(page, { states: ["Succeeded", "Failed"] });
  await page.goto("/#/library/damaged");
  await page.getByRole("button", { name: "Check Blue morning again" }).click();
  await expect(page.getByText("“Blue morning” still can't be read at 0:21 to 0:30.")).toBeVisible({ timeout: 15_000 });
  await page.getByRole("button", { name: "Check Blue morning again" }).click();
  await expect(page.getByText("Allstarr couldn't open the file of “Blue morning”")).toBeVisible({ timeout: 15_000 });
  await expect(row(page, "Blue morning")).toBeVisible();
});

test("Hides a file, undoes it, and shows a hidden one again", async ({ page }) => {
  const state = await mockDamaged(page);
  await page.goto("/#/library/damaged");
  const hide = async () => {
    await page.getByRole("button", { name: "Actions for Blue morning" }).click();
    await page.getByRole("menuitem", { name: /^Hide/ }).click();
  };
  await hide();
  await expect(row(page, "Blue morning")).toHaveCount(0);
  await page.getByRole("button", { name: "Undo" }).click();
  await expect(row(page, "Blue morning")).toBeVisible();
  await expect(page.getByRole("radiogroup", { name: "Damaged file filters" })).toHaveCount(0);
  await hide();
  await page.getByRole("radio", { name: /^Hidden/ }).click();
  await expect(row(page, "Blue morning")).toBeVisible();
  await page.getByRole("button", { name: "Actions for Blue morning" }).click();
  await page.getByRole("menuitem", { name: "Show in the list" }).click();
  // The last hidden file is back, so the list returns to the damaged ones by itself.
  await expect(page.getByRole("radiogroup", { name: "Damaged file filters" })).toHaveCount(0);
  await expect(table(page).locator("tbody tr")).toHaveCount(2);
  expect(state.posts.map(item => item.path.split(" ")[0])).toEqual(["hide", "show", "hide", "show"]);
});

test("Explains an empty list and offers a retry when it can't load", async ({ page }) => {
  await mockDamaged(page, { files: [] });
  await page.goto("/#/library/damaged");
  await expect(page.getByText("No damaged files found")).toBeVisible();
  await page.unroute("**/api/admin/library/damaged-files**");
  await mockDamaged(page, { fail: "The library is busy." });
  await page.reload();
  await expect(page.getByText("The damaged files list is unavailable")).toBeVisible();
  await expect(page.getByRole("button", { name: "Try again" })).toBeVisible();
});

test("Replace opens the page for it with the song picked", async ({ page }) => {
  await mockDamaged(page);
  await page.goto("/#/library/damaged");
  await expect(page.getByRole("link", { name: "Replace Blue morning" })).toHaveAttribute(
    "href",
    "#/library/replace?find=Blue+morning+North&track=f0000000-0000-4000-8000-000000000001&reason=damaged",
  );
});

test("Listeners don't get the page", async ({ page }) => {
  const state = await mockDamaged(page, { admin: false });
  await page.goto("/#/library/playlists");
  await expect(page.getByRole("tab", { name: "Playlists", exact: true })).toBeVisible();
  await expect(page.getByRole("tab", { name: "Damaged" })).toHaveCount(0);
  await page.goto("/#/library/damaged");
  await expect(table(page)).toHaveCount(0);
  expect(state.lists).toBe(0);
});

for (const width of [1920, 1440, 1280, 1024, 768])
  test(`Damaged files fit at ${width}px`, async ({ page }) => {
    await page.setViewportSize({ width, height: 900 });
    await mockDamaged(page);
    await page.goto("/#/library/damaged");
    await expect(row(page, "Blue morning")).toBeVisible();
    await expect(row(page, "Blue morning")).toContainText("/music/North/Open skies/01 Blue morning.flac");
    for (const header of ["Song", "Can't be read at", "Checked"])
      await expect(table(page).getByRole("columnheader", { name: header })).toBeVisible();
    await expectNoEscapedText(page);
    await page.screenshot({ path: `test-results/shots-ui-damaged/damaged-${width}.png` });
  });

test("Damaged files stack on a phone and keep their path and actions", async ({ page }) => {
  await page.setViewportSize({ width: 390, height: 844 });
  await mockDamaged(page);
  await page.goto("/#/library/damaged");
  await expect(row(page, "Blue morning")).toContainText("/music/North/Open skies/01 Blue morning.flac");
  await page.getByRole("button", { name: "Actions for Blue morning" }).click();
  await expect(page.getByRole("menuitem", { name: "Check again" })).toBeVisible();
  await page.keyboard.press("Escape");
  await expectContainedMobileGeometry(page);
  // The columns a phone leaves out must not leave their widths behind: the song keeps the most room.
  const cells = await row(page, "Blue morning")
    .getByRole("cell")
    .evaluateAll(found => found.map(cell => cell.getBoundingClientRect().width).filter(width => width > 0));
  expect(cells).toHaveLength(3);
  expect(cells[0]).toBe(Math.max(...cells));
  await page.evaluate(() => scrollTo(0, 0));
  await page.screenshot({ path: "test-results/shots-ui-damaged/damaged-390.png", fullPage: true });
});
