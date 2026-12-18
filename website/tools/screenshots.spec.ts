import { expect, test, type Page } from "@playwright/test";
import { mkdir, writeFile } from "node:fs/promises";
import { mockShowcase, now } from "./showcase-data";

// One picture per page and theme. Pictures are encoded as WebP by the browser itself (a canvas re-encode), which
// writes no metadata, so no image tool is needed. ALLSTARR_SHOT_ONLY=home,for-you limits a run to some pictures.
const out = process.env.ALLSTARR_SHOT_DIR ?? new URL("../assets/screens/", import.meta.url).pathname;
const scale = Number(process.env.ALLSTARR_SHOT_SCALE ?? 2);
const only = process.env.ALLSTARR_SHOT_ONLY?.split(",");
const desktop = { width: 1360, height: 850 }, phone = { width: 390, height: 844 };

type Shot = { name: string; url: string; viewport: typeof desktop; ready: (page: Page) => Promise<unknown>; admin?: boolean; settings?: boolean; before?: (page: Page) => Promise<unknown> };
const heading = (name: string) => (page: Page) => expect(page.getByRole("heading", { name, exact: true }).first()).toBeVisible();
const shots: Shot[] = [
  { name: "home", url: "/#/", viewport: desktop, ready: heading("Home") },
  { name: "playlists", url: "/#/library/playlists", viewport: desktop, ready: heading("Playlists") },
  { name: "matches", url: "/#/library/matches", viewport: desktop, ready: heading("Matches"),
    before: async page => { await page.getByRole("button", { name: "Open match for Low Tide" }).click(); await page.waitForTimeout(800); } },
  { name: "for-you", url: "/#/for-you", viewport: desktop, ready: heading("Made for you") },
  { name: "sources", url: "/#/sources/services", viewport: desktop, ready: heading("Sources") },
  { name: "settings", url: "/#/settings", viewport: desktop, ready: heading("Settings"), settings: true },
  { name: "activity", url: "/#/activity", viewport: desktop, ready: heading("Activity") },
  { name: "phone-home", url: "/#/", viewport: phone, ready: heading("Home") },
  { name: "phone-for-you", url: "/#/for-you", viewport: phone, ready: heading("Made for you") },
];

for (const theme of ["light", "dark"] as const) for (const shot of shots.filter(item => !only || only.includes(item.name))) {
  test(`${shot.name} ${theme}`, async ({ browser }, testInfo) => {
    test.setTimeout(60_000);
    const context = await browser.newContext({ viewport: shot.viewport, deviceScaleFactor: scale, colorScheme: theme, reducedMotion: "reduce",
      serviceWorkers: "block", locale: "en-US", timezoneId: "America/New_York", baseURL: testInfo.project.use.baseURL });
    const page = await context.newPage();
    await page.clock.setFixedTime(new Date(now));
    await page.addInitScript(value => localStorage.setItem("allstarr.theme", value), theme);
    const unhandled = await mockShowcase(page, { admin: shot.admin ?? true, settings: shot.settings });
    await page.goto(shot.url);
    await shot.ready(page);
    await shot.before?.(page);
    await page.waitForLoadState("networkidle");
    // Covers and fonts settle before the picture, and nothing is focused or hovered.
    await page.evaluate(async () => {
      await document.fonts.ready;
      // Lazy images below the fold never load, so wait only for the visible ones, and never longer than 5 seconds.
      const visible = [...document.images].filter(image => { const box = image.getBoundingClientRect(); return box.bottom > 0 && box.top < innerHeight && !image.complete; });
      await Promise.race([Promise.all(visible.map(image => new Promise(resolve => { image.onload = image.onerror = resolve; }))), new Promise(resolve => setTimeout(resolve, 5000))]);
      (document.activeElement as HTMLElement | null)?.blur();
      window.scrollTo(0, 0);
    });
    await page.mouse.move(0, 0);
    await page.waitForTimeout(400);
    expect(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), "no sideways overflow").toBe(true);
    const png = await page.screenshot({ type: "png" });
    const webp = await page.evaluate(async (data: string) => {
      const image = new Image();
      image.src = `data:image/png;base64,${data}`;
      await image.decode();
      const canvas = document.createElement("canvas");
      canvas.width = image.naturalWidth; canvas.height = image.naturalHeight;
      canvas.getContext("2d")!.drawImage(image, 0, 0);
      return canvas.toDataURL("image/webp", 0.86).split(",")[1];
    }, png.toString("base64"));
    await mkdir(out, { recursive: true });
    await writeFile(`${out}/${shot.name}-${theme}.webp`, Buffer.from(webp, "base64"));
    if (process.env.ALLSTARR_SHOT_PNG) await writeFile(`${out}/${shot.name}-${theme}.png`, png);
    if (unhandled.size) console.log(`${shot.name}: answered by test fixtures: ${[...unhandled].join(", ")}`);
    await context.close();
  });
}
