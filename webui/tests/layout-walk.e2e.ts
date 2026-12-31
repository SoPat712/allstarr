import { expect, test, type Page, type TestInfo } from "@playwright/test";
import { mockApi, responses, schema, waitForPanel } from "./app-api-mocks";
import { expectNoEscapedText, findEscapedText } from "./layout-geometry";
import { stretchFixtures } from "./long-text";
import { expectContainedMobileGeometry } from "./mobile-geometry";
import { homeFixture, panelFixture } from "./shared-design-fixtures";

// Every page and tab, at desktop widths first, with normal and with stretched text (long-text.ts): no text runs out of
// its box or under a button. Phones get one pass at the end with the phone checks as well.

const pages = [
  "#/",
  "#/library/playlists",
  "#/library/smart",
  "#/library/matches",
  "#/library/cached",
  "#/library/kept",
  "#/library/to-library",
  "#/library/duplicates",
  "#/library/damaged",
  "#/library/replace",
  "#/library/lyrics-and-covers",
  "#/library/wanted",
  "#/library/import",
  "#/for-you",
  "#/for-you?section=releases",
  "#/for-you?section=taste",
  "#/for-you?section=recap",
  "#/for-you?section=history",
  "#/sources/services",
  "#/sources/accounts",
  "#/activity?view=events",
  "#/activity?view=plays",
  "#/activity?view=jobs",
  "#/activity?view=tasks",
  "#/activity?view=reports",
  "#/report",
  "#/settings",
];

// Side panels opened from a first row; their structural openers work with stretched names too.
const panels = [
  { url: "#/sources/services", opener: ".source-row .row-action" },
  { url: "#/sources/accounts", opener: 'a[aria-label^="Open "][aria-label*=" account"]' },
  { url: "#/library/playlists", opener: 'button[aria-label^="Open "][aria-label$=" playlist details"]' },
  { url: "#/library/cached", opener: 'button[aria-label^="Open song details for "]' },
  { url: "#/library/kept", opener: 'button[aria-label^="Open song details for "]' },
  { url: "#/library/matches", opener: 'button[aria-label^="Open match for "]:visible' },
  { url: "#/activity?view=jobs", opener: ".job-row .row-action" },
  { url: "#/activity?view=tasks", opener: ".task-open" },
  { url: "#/activity?view=reports", opener: ".report-list .row-action" },
  { url: "#/activity?view=plays", opener: ".play-row .row-action" },
  { url: "#/for-you", opener: '.mix-shelf button[aria-label^="Open "]' },
];

// Dialogs a page's main button opens.
const dialogs = [
  { url: "#/library/playlists", button: "Import playlist" },
  { url: "#/sources/accounts", button: "Connect account" },
];

// Desktop comes first: the common widths, a narrowed window and a wide screen. Each page loads once and is measured at
// every width by resizing the window, which is what a person dragging its edge sees.
const desktop = [1024, 1280, 1440, 1920, 900];
// A docked side panel narrows the page beside it.
const panelWidths = [1280, 1440];
const textModes = ["normal", "stretched"] as const;
const height = (width: number) => (width >= 1920 ? 1080 : width <= 430 ? 844 : 900);

async function prepare(page: Page, width: number, mode: (typeof textModes)[number]) {
  await page.setViewportSize({ width, height: height(width) });
  await page.emulateMedia({ colorScheme: "light", reducedMotion: "reduce" });
  await page.addInitScript(() => localStorage.setItem("allstarr.theme", "light"));
  if (mode === "stretched") stretchFixtures(page);
}

// A page is ready when its loading rows and spinners are gone; a page that keeps loading is measured anyway.
async function settlePage(page: Page) {
  await expect(page.locator("main.workspace")).toBeVisible();
  await expect
    .poll(
      () =>
        page.evaluate(
          () =>
            !document.querySelector(
              ".workspace [aria-busy=true], .workspace .rows-skeleton, .workspace .inline-loading, .workspace .animate-pulse",
            ),
        ),
      { timeout: 4_000 },
    )
    .toBe(true)
    .catch(() => {});
}

async function resize(page: Page, width: number) {
  if (page.viewportSize()?.width === width) return;
  await page.setViewportSize({ width, height: height(width) });
  // Two frames: one for the resize observers, one for the layout they change.
  await page.evaluate(() => new Promise(done => requestAnimationFrame(() => requestAnimationFrame(done))));
}

async function measure(page: Page, testInfo: TestInfo, label: string) {
  const findings = await findEscapedText(page);
  if (findings.length)
    await page.screenshot({ path: testInfo.outputPath(`${label.replace(/[^a-z0-9]+/gi, "-")}.png`) });
  expect.soft(findings, `${label}: text and controls stay inside their boxes and clear of each other`).toEqual([]);
}

async function walkPages(page: Page, testInfo: TestInfo, mode: string, widths: number[], phone = false) {
  const visit = async (url: string) => {
    await page.goto(url);
    await settlePage(page);
    for (const width of widths) {
      await resize(page, width);
      await measure(page, testInfo, `${width}px ${mode} ${url}`);
      // Recap's chart bars are a hover preview as wide as the chart allows (a month has thirty of them), so they can't
      // all be 44px tap targets; the phone check would ask for that. The text check still runs there.
      if (phone && !url.includes("section=recap"))
        await expectContainedMobileGeometry(page).catch(error =>
          expect.soft(String(error.message ?? error), `${width}px ${mode} ${url}: phone geometry`).toBe(""),
        );
    }
  };
  for (const url of pages) await visit(url);
  // Settings: every category the list offers.
  await page.goto("#/settings");
  await settlePage(page);
  const categories = await page
    .locator('.settings-categories a[href^="#/settings/"]')
    .evaluateAll(links => links.map(link => link.getAttribute("href")!));
  expect(categories.length, "Settings lists its categories").toBeGreaterThan(5);
  for (const url of categories) await visit(url);
}

// Home with its warning: several sources failing checks make the longest line Home shows beside a button.
async function failingSources(page: Page) {
  const providers = [
    { id: "lyrics-genie", name: "Genie Lyrics", categories: ["lyrics"] },
    { id: "orchard", name: "Orchard Music", categories: ["streaming"] },
    { id: "tidewater", name: "Tidewater", categories: ["streaming"] },
  ];
  await page.route("**/api/admin/ui/home*", route =>
    route.fulfill({
      json: {
        ...(responses["/api/admin/ui/home"] as Record<string, unknown>),
        schema: { ...schema, providers },
        providerHealth: {
          providers: providers.map(provider => ({
            providerId: provider.id,
            enabledAccountCount: 0,
            capabilityTotal: 1,
            healthyCapabilityCount: 0,
            failedCapabilityCount: 1,
            lastFailureCode: "service_unavailable",
            consecutiveFailures: 3,
          })),
        },
      },
    }),
  );
}

for (const mode of textModes)
  test(`Desktop pages keep their text in its boxes with ${mode} text`, async ({ page }, testInfo) => {
    test.setTimeout(300_000);
    await prepare(page, desktop[0], mode);
    await mockApi(page);
    await homeFixture(page, true);
    await walkPages(page, testInfo, mode, desktop);
    await failingSources(page);
    await page.goto("#/");
    await expect(page.getByRole("region", { name: "Needs your attention" })).toBeVisible();
    for (const width of desktop) {
      await resize(page, width);
      await measure(page, testInfo, `${width}px ${mode} #/ with failing sources`);
    }
  });

for (const mode of textModes)
  test(`Side panels and the pages beside them keep their text in its boxes with ${mode} text`, async ({
    page,
  }, testInfo) => {
    test.setTimeout(180_000);
    await prepare(page, panelWidths[0], mode);
    await panelFixture(page);
    for (const { url, opener } of panels) {
      await resize(page, panelWidths[0]);
      await page.goto(url);
      await settlePage(page);
      const row = page.locator(opener).first();
      await expect(row, `${url}: the first row opens a panel`).toBeVisible();
      await row.click();
      const panel = await waitForPanel(page.locator("[data-side-panel]"));
      for (const width of panelWidths) {
        await resize(page, width);
        await waitForPanel(panel);
        await expect
          .soft(panel, `${url} at ${width}px: the panel docks beside the page`)
          .toHaveAttribute("data-mode", "docked");
        await measure(page, testInfo, `${width}px ${mode} ${url} panel`);
      }
      await page.keyboard.press("Escape");
      await expect(panel).toBeHidden();
    }
  });

for (const mode of textModes)
  test(`Dialogs keep their text in its boxes with ${mode} text`, async ({ page }, testInfo) => {
    test.setTimeout(120_000);
    await prepare(page, 1280, mode);
    await panelFixture(page);
    for (const { url, button } of dialogs) {
      await resize(page, 1280);
      await page.goto(url);
      await settlePage(page);
      await page.getByRole("button", { name: button, exact: true }).first().click();
      const dialog = await waitForPanel(page.getByRole("dialog"));
      for (const width of [1024, 1280, 1440]) {
        await resize(page, width);
        await measure(page, testInfo, `${width}px ${mode} ${url} ${button} dialog`);
      }
      await page.keyboard.press("Escape");
      await expect(dialog).toBeHidden();
    }
  });

// Phones last, with the phone checks as well.
for (const mode of textModes)
  test(`Phone pages keep their text in its boxes with ${mode} text`, async ({ page }, testInfo) => {
    test.setTimeout(300_000);
    await prepare(page, 390, mode);
    await mockApi(page);
    await homeFixture(page, true);
    await walkPages(page, testInfo, mode, [390], true);
  });

// The check itself: a grid column that sizes itself to an unwrapped line pushes text under the button beside it.
test("The layout check reports text that runs under a button and text that leaves its box", async ({ page }) => {
  await page.setViewportSize({ width: 1024, height: 600 });
  await page.setContent(`
    <style>
      body { font: 14px/1.4 sans-serif; margin: 24px; }
      .card { display: grid; grid-template-columns: minmax(0, 1fr) auto; gap: 12px; width: 420px; padding: 12px;
        background: #eef; }
      .copy { display: grid; min-width: 0; }
      .copy span { display: block; white-space: nowrap; }
      .chip { display: inline-block; width: 80px; padding: 2px 8px; border-radius: 99px; background: #dde; }
      .cut { width: 120px; overflow: hidden; text-overflow: ellipsis; white-space: nowrap; }
      .sr-only { position: absolute; width: 1px; height: 1px; overflow: hidden; clip: rect(0 0 0 0); }
    </style>
    <div class="card" id="broken"><div class="copy"><span>A sentence long enough to run past the column and under the button</span></div><button>Review sources</button></div>
    <p><span class="chip">Averyveryveryverylongword</span></p>
    <p class="cut">This line is cut off with an ellipsis on purpose</p>
    <p class="sr-only">Hidden text for screen readers that would overflow anything</p>
  `);
  const findings = await findEscapedText(page);
  expect(findings.some(line => /^overlap: .*Review sources/.test(line))).toBe(true);
  expect(findings.some(line => /^escape: .*span\.chip/.test(line))).toBe(true);
  expect(findings.join("\n")).not.toContain("ellipsis");
  expect(findings.join("\n")).not.toContain("Hidden text");

  await page.addStyleTag({
    content:
      ".copy { grid-template-columns: minmax(0, 1fr); } .copy span { overflow: hidden; } .chip { overflow-wrap: anywhere; }",
  });
  await expectNoEscapedText(page);
});
