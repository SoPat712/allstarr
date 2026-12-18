import { expect, test, type Page } from "@playwright/test";
import { mkdir, writeFile } from "node:fs/promises";
import { mockShowcase, now, type ShowcaseOptions } from "./showcase-data";

// Two sets of pictures from the same invented data. "website" (the default) makes one picture per page and theme for
// the project website, in website/assets/screens/. "guide" makes the user guide's pictures, light theme only, in
// docs/images/. ALLSTARR_SHOT_SET=guide or all picks the set; ALLSTARR_SHOT_ONLY=home,for-you limits a run to some
// pictures. Pictures are encoded as WebP by the browser itself (a canvas re-encode), which writes no metadata, so no
// image tool is needed.
const set = process.env.ALLSTARR_SHOT_SET ?? "website";
const outFor = (group: "website" | "guide") => process.env.ALLSTARR_SHOT_DIR
  ?? new URL(group === "guide" ? "../../docs/images/" : "../assets/screens/", import.meta.url).pathname;
const scale = Number(process.env.ALLSTARR_SHOT_SCALE ?? 2);
const only = process.env.ALLSTARR_SHOT_ONLY?.split(",");
const desktop = { width: 1360, height: 850 }, tall = { width: 1360, height: 1000 }, phone = { width: 390, height: 844 };

type Shot = { name: string; url: string; viewport: typeof desktop; ready: (page: Page) => Promise<unknown>; before?: (page: Page) => Promise<unknown>; fullPage?: boolean } & ShowcaseOptions;
const heading = (name: string) => (page: Page) => expect(page.getByRole("heading", { name, exact: true }).first()).toBeVisible();
const openMatch = async (page: Page) => { await page.getByRole("button", { name: "Open match for Low Tide" }).click(); await page.waitForTimeout(800); };
const shots: Shot[] = [
  { name: "home", url: "/#/", viewport: desktop, ready: heading("Home") },
  { name: "playlists", url: "/#/library/playlists", viewport: desktop, ready: heading("Playlists") },
  { name: "matches", url: "/#/library/matches", viewport: desktop, ready: heading("Matches"), before: openMatch },
  { name: "for-you", url: "/#/for-you", viewport: desktop, ready: heading("Made for you") },
  { name: "sources", url: "/#/sources/services", viewport: desktop, ready: heading("Sources") },
  { name: "settings", url: "/#/settings", viewport: desktop, ready: heading("Settings"), settings: true },
  { name: "activity", url: "/#/activity", viewport: desktop, ready: heading("Activity") },
  { name: "phone-home", url: "/#/", viewport: phone, ready: heading("Home") },
  { name: "phone-for-you", url: "/#/for-you", viewport: phone, ready: heading("Made for you") },
];
// The user guide's pictures, named guide-<page>.webp; docs/user-guide.md shows them where each page is explained.
const guideShots: Shot[] = [
  { name: "guide-setup-connect", url: "/#/", viewport: desktop, fullPage: true, ready: heading("Connect your media server"), firstRun: true,
    before: async page => { await page.getByRole("radiogroup", { name: "Found media servers" }).getByText("Jellyfin Server", { exact: false }).first().click(); } },
  { name: "guide-setup-guide", url: "/#/settings/setup", viewport: tall, ready: heading("Choose your sources"), settings: true, setupGuide: true },
  { name: "guide-home", url: "/#/", viewport: desktop, ready: heading("Home") },
  { name: "guide-sources", url: "/#/sources/services", viewport: desktop, ready: heading("Sources") },
  { name: "guide-connect-service", url: "/#/sources/accounts", viewport: desktop, ready: heading("Sources"),
    before: async page => { await page.getByRole("button", { name: "Connect account" }).first().click(); await page.waitForTimeout(800); } },
  { name: "guide-playlists", url: "/#/library/playlists", viewport: desktop, ready: heading("Playlists") },
  { name: "guide-import-playlist", url: "/#/library/playlists", viewport: tall, ready: heading("Playlists"),
    before: async page => { await page.getByRole("button", { name: "Import playlist" }).first().click();
      await page.getByRole("checkbox", { name: "Rainy Day Records" }).click(); await page.getByRole("button", { name: "Next" }).click();
      await page.getByRole("radio", { name: /Keep in sync/ }).check(); await page.waitForTimeout(800); } },
  { name: "guide-matches", url: "/#/library/matches", viewport: desktop, ready: heading("Matches"), before: openMatch },
  { name: "guide-for-you", url: "/#/for-you", viewport: desktop, ready: heading("Made for you") },
  { name: "guide-settings-sound-quality", url: "/#/settings/quality", viewport: desktop, ready: heading("Sound quality"), settings: true },
  { name: "guide-activity", url: "/#/activity", viewport: desktop, ready: heading("Activity") },
  { name: "guide-phone-home", url: "/#/", viewport: phone, ready: heading("Home") },
];
const runs = [
  ...(set === "website" || set === "all" ? shots.flatMap(shot => (["light", "dark"] as const).map(theme => ({ shot, theme, out: outFor("website"), suffix: `-${theme}` }))) : []),
  ...(set === "guide" || set === "all" ? guideShots.map(shot => ({ shot, theme: "light" as const, out: outFor("guide"), suffix: "" })) : []),
].filter(run => !only || only.includes(run.shot.name));

for (const { shot, theme, out, suffix } of runs) {
  test(`${shot.name} ${theme}`, async ({ browser }, testInfo) => {
    test.setTimeout(60_000);
    const context = await browser.newContext({ viewport: shot.viewport, deviceScaleFactor: scale, colorScheme: theme, reducedMotion: "reduce",
      serviceWorkers: "block", locale: "en-US", timezoneId: "America/New_York", baseURL: testInfo.project.use.baseURL });
    const page = await context.newPage();
    await page.clock.setFixedTime(new Date(now));
    await page.addInitScript(value => localStorage.setItem("allstarr.theme", value), theme);
    const unhandled = await mockShowcase(page, { admin: shot.admin ?? true, settings: shot.settings, firstRun: shot.firstRun, setupGuide: shot.setupGuide });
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
    const png = await page.screenshot({ type: "png", fullPage: shot.fullPage ?? false });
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
    await writeFile(`${out}/${shot.name}${suffix}.webp`, Buffer.from(webp, "base64"));
    if (process.env.ALLSTARR_SHOT_PNG) await writeFile(`${out}/${shot.name}${suffix}.png`, png);
    if (unhandled.size) console.log(`${shot.name}: answered by test fixtures: ${[...unhandled].join(", ")}`);
    await context.close();
  });
}
