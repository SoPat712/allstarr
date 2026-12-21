import { mkdtempSync, rmSync } from "node:fs";
import { tmpdir } from "node:os";
import { join } from "node:path";
import { fileURLToPath } from "node:url";
import AxeBuilder from "@axe-core/playwright";
import { test as base, expect, type Page } from "@playwright/test";
import { build, preview } from "vite";
import { expectNoEscapedText, findEscapedText, layoutAllowances } from "./layout-geometry";

// The component gallery (tests/gallery): every shared piece in its worst cases, measured once here instead of on each
// page. It is a separate Vite app that the dashboard's build never includes, so each test worker builds it the same
// way production builds the dashboard and serves it on a port of its own.
const configFile = fileURLToPath(new URL("./gallery/vite.config.ts", import.meta.url));
const shots = fileURLToPath(new URL("../test-results/component-gallery/", import.meta.url));

const test = base.extend<object, { gallery: string }>({
  gallery: [
    // eslint-disable-next-line no-empty-pattern -- Playwright fixtures take their dependencies as a pattern
    async ({}, use) => {
      const outDir = mkdtempSync(join(tmpdir(), "allstarr-gallery-"));
      try {
        await build({ configFile, logLevel: "warn", build: { outDir, emptyOutDir: true } });
        const server = await preview({
          configFile,
          logLevel: "warn",
          build: { outDir },
          preview: { host: "127.0.0.1", port: 0, open: false },
        });
        const address = server.httpServer.address();
        if (!address || typeof address === "string") throw new Error("The gallery server has no port.");
        await use(`http://127.0.0.1:${address.port}/`);
        await server.close();
      } finally {
        rmSync(outDir, { recursive: true, force: true });
      }
    },
    { scope: "worker", timeout: 120_000 },
  ],
});

// Desktop first, then a phone.
const widths = [1024, 1280, 1440, 1920, 390];
const themes = ["light", "dark"] as const;
const height = (width: number) => (width >= 1920 ? 1080 : width <= 430 ? 844 : 900);

// The dialogs and side panels the gallery opens from its first section.
const overlays = [
  "Small dialog",
  "Medium dialog",
  "Large dialog",
  "Long dialog",
  "Side panel",
  "Long side panel",
  "Long side panel, wrapped title",
];

async function open(page: Page, gallery: string, width: number, theme: (typeof themes)[number], section = "") {
  await page.setViewportSize({ width, height: height(width) });
  await page.emulateMedia({ colorScheme: theme, reducedMotion: "reduce" });
  await page.goto(`${gallery}?theme=${theme}${section ? `&section=${section}` : ""}`);
  await expect(page.locator("main.gallery[data-ready]")).toBeVisible();
  await expect(page.locator("html")).toHaveClass(theme === "dark" ? /\bdark\b/ : /^(?!.*\bdark\b)/);
}

// A section of the gallery, top to bottom through a tall window: a full-page capture of a page this tall crashes the
// browser in a CI-sized container. Most sections fit one picture: 1280-light-notice-1.png.
async function saveSection(page: Page, name: string) {
  const viewport = page.viewportSize()!;
  const step = 4_000;
  await page.setViewportSize({ width: viewport.width, height: step });
  const height = await page.evaluate(() => document.documentElement.scrollHeight);
  for (let top = 0, index = 1; top < height; top += step, index++) {
    await page.evaluate(y => window.scrollTo(0, y), top);
    await page.screenshot({ path: `${shots}${name}-${index}.png` });
  }
  await page.setViewportSize(viewport);
}

// The same WCAG rules as the UI audit (ui-audit.e2e.ts), as readable lines.
async function expectAccessible(page: Page, label: string, include?: string) {
  const builder = new AxeBuilder({ page }).withTags(["wcag2a", "wcag2aa", "wcag21aa"]);
  const result = await (include ? builder.include(include) : builder).analyze();
  const findings = result.violations.flatMap(violation =>
    violation.nodes.map(node => `${violation.id}: ${node.target.join(" ")} — ${node.failureSummary ?? ""}`),
  );
  expect.soft(findings, `${label}: accessibility`).toEqual([]);
}

for (const theme of themes)
  for (const width of widths) {
    test(`gallery at ${width}px, ${theme}: every piece stays in its box and passes the accessibility rules`, async ({
      page,
      gallery,
    }) => {
      // One section at a time keeps each page small enough to measure and capture quickly.
      await open(page, gallery, width, theme, "overlays");
      const sections = await page
        .locator(".gallery-contents a[data-section]")
        .evaluateAll(links => links.map(link => (link as HTMLElement).dataset.section!));
      expect(sections.length, "the gallery lists its sections").toBeGreaterThan(10);
      for (const section of sections.filter(section => section !== "overlays")) {
        await open(page, gallery, width, theme, section);
        await expect(page.locator(`section#${section}`)).toBeVisible();
        const label = `${width}px ${theme} ${section}`;
        await expectNoEscapedText(page, undefined, { soft: true, label });
        await expectAccessible(page, label);
        await saveSection(page, `${width}-${theme}-${section}`);
      }
    });

    test(`gallery at ${width}px, ${theme}: dialogs, side panels and menus stay in their boxes`, async ({
      page,
      gallery,
    }) => {
      // Only the overlay section is shown behind them, which keeps each measurement quick.
      await open(page, gallery, width, theme, "overlays");
      for (const name of overlays) {
        const label = `${width}px ${theme} ${name}`;
        await page.getByRole("button", { name, exact: true }).click();
        const dialog = page.getByRole("dialog");
        await expect(dialog).toBeVisible();
        await expectNoEscapedText(page, undefined, { soft: true, label });
        await expectAccessible(page, label, "[role=dialog]");
        if (theme === "light")
          await page.screenshot({ path: `${shots}${width}-${name.replace(/\W+/g, "-").toLowerCase()}.png` });
        await page.keyboard.press("Escape");
        await expect(dialog).toBeHidden();
      }
      // A menu with long items, hints, a submenu and a destructive action.
      await page.getByRole("button", { name: "Actions for a long menu", exact: true }).click();
      const menu = page.getByRole("menu");
      await expect(menu).toBeVisible();
      // A menu floats over the page on purpose, so only its own box and the window count here.
      const floating = { selector: "[role=menu]", check: "overlap" as const, reason: "a menu paints over the page" };
      expect
        .soft(await findEscapedText(page, "[role=menu]", [...layoutAllowances, floating]), `${width}px ${theme} menu`)
        .toEqual([]);
      await expectAccessible(page, `${width}px ${theme} menu`, "[role=menu]");
      await page.keyboard.press("Escape");
      await expect(menu).toBeHidden();
    });
  }
