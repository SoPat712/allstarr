import { expect, test, type Page } from "@playwright/test";
import type { SongReplacement } from "../src/lib/song-replacements";
import { mockForYou } from "./for-you-fixtures";
import { expectNoEscapedText } from "./layout-geometry";
import { expectContainedMobileGeometry } from "./mobile-geometry";

const token = "csrf-fixture-token";
const id = (index: number) => `e0000000-0000-4000-8000-00000000000${index}`;
const track = "f0000000-0000-4000-8000-000000000001";

const side = (values: object = {}) => ({
  format: "flac",
  codec: "flac",
  bitDepth: 16,
  sampleRate: 44_100,
  bitrate: null,
  durationSeconds: 20,
  size: 20_000_000,
  isrc: "QZAAA2600001",
  rating: null,
  hasLyrics: true,
  check: null,
  ...values,
});
const replacement = (values: Partial<SongReplacement> = {}): SongReplacement => ({
  id: id(1),
  state: "ready",
  message: null,
  reason: "clean",
  libraryTrackId: track,
  backendItemId: "item-1",
  title: "Paper lanterns",
  artist: "Mara Quill",
  album: "Harbour lights",
  providerId: "deezer",
  externalId: "2",
  song: {
    title: "Paper lanterns",
    artist: "Mara Quill",
    album: "Harbour lights",
    isrc: "QZAAA2600002",
    rating: "explicit",
    durationMilliseconds: 20_000,
  },
  path: "Mara Quill/Harbour lights/01 Paper lanterns.flac",
  old: side({ rating: "clean" }) as SongReplacement["old"],
  new: side({ rating: "explicit", isrc: "QZAAA2600002", bitDepth: 24, size: 31_000_000 }) as SongReplacement["new"],
  createdAt: "2026-12-27T10:00:00Z",
  replacedAt: null,
  oldDeletedAt: null,
  working: false,
  lastTryFailed: false,
  canReplace: true,
  canRetry: false,
  canDiscard: true,
  canUndo: false,
  canDeleteOld: false,
  ...values,
});
const busy = { working: true, canReplace: false, canDiscard: true };
const replaced = {
  state: "replaced" as const,
  replacedAt: "2026-12-27T11:00:00Z",
  canReplace: false,
  canDiscard: false,
  canUndo: true,
  canDeleteOld: true,
};

// Twenty seconds of silence, long enough to seek in: the browser needs a file it can really play.
function silence(seconds = 20) {
  const rate = 8_000,
    data = Buffer.alloc(rate * seconds, 128),
    head = Buffer.alloc(44);
  head.write("RIFF", 0);
  head.writeUInt32LE(36 + data.length, 4);
  head.write("WAVEfmt ", 8);
  head.writeUInt32LE(16, 16);
  head.writeUInt16LE(1, 20);
  head.writeUInt16LE(1, 22);
  head.writeUInt32LE(rate, 24);
  head.writeUInt32LE(rate, 28);
  head.writeUInt16LE(1, 32);
  head.writeUInt16LE(8, 34);
  head.write("data", 36);
  head.writeUInt32LE(data.length, 40);
  return Buffer.concat([head, data]);
}
const sound = silence();

const words = (text: string, at: number) => {
  let position = 0;
  return text.split(" ").map((word, index) => {
    const cue = {
      position,
      endPosition: position + word.length,
      startMilliseconds: at + index * 600,
      endMilliseconds: null,
    };
    position += word.length + 1;
    return cue;
  });
};
const lines = ["Paper lanterns on the water", "Carry every word I said", "", "Over to the other harbour"].map(
  (text, index) => ({
    startMilliseconds: 1_000 + index * 4_000,
    text,
    cues: text ? words(text, 1_000 + index * 4_000) : [],
  }),
);

const found = (externalId: string, values: object = {}) => ({
  id: externalId,
  externalId,
  externalProvider: "deezer",
  title: "Paper lanterns",
  artist: "Mara Quill",
  album: "Harbour lights",
  durationMilliseconds: 20_000,
  isrc: "QZAAA2600001",
  isExplicit: false,
  routingPriority: 0,
  ...values,
});

async function mockReplace(
  page: Page,
  options: {
    admin?: boolean;
    supported?: boolean;
    items?: SongReplacement[];
    fail?: string;
    refuse?: Record<string, object>;
  } = {},
) {
  await mockForYou(page, { admin: options.admin ?? true });
  const state = {
    items: options.items ?? [replacement()],
    posts: [] as { path: string; csrf: string | null; body: unknown }[],
    lists: 0,
    asked: [] as string[],
  };
  await page.route("**/api/admin/providers/scores", route =>
    route.fulfill({
      json: {
        providers: [
          {
            providerId: "deezer",
            score: 90,
            capabilities: [],
            days: [],
            checks: 9,
            uptimePercent: 100,
            quality: {
              typical: "Lossless 16-bit/44.1 kHz",
              best: null,
              lossless: true,
              samples: 9,
              bitDepth: 16,
              sampleRate: 44_100,
            },
          },
        ],
      },
    }),
  );
  await page.route("**/api/admin/ui/schema", route =>
    route.fulfill({ json: { providers: [{ id: "deezer", name: "Deezer", capabilities: [] }], configSections: [] } }),
  );
  await page.route("**/api/admin/track-matches/targets/local**", route =>
    route.fulfill({
      json: {
        tracks: [
          { ...found("1"), id: track, externalId: null, externalProvider: null, isExplicit: null },
          {
            ...found("1", { title: "Paper boats", album: null, isrc: null }),
            id: id(9),
            externalId: null,
            externalProvider: null,
          },
        ],
      },
    }),
  );
  await page.route("**/api/admin/track-matches/targets/provider**", route =>
    route.fulfill({
      json: {
        tracks: [
          found("1"),
          found("3", { artist: "Somebody Else", album: "Covers", isrc: "QZAAA2600003", isExplicit: true }),
          found("2", { isrc: "QZAAA2600002", isExplicit: true, durationMilliseconds: 27_000 }),
        ],
        providers: ["deezer"],
      },
    }),
  );
  await page.route("**/api/admin/library/replacements**", async route => {
    const request = route.request(),
      [, target, action, which] = new URL(request.url()).pathname
        .replace("/api/admin/library/replacements", "")
        .split("/");
    if (target === "file") return route.fulfill({ json: side({ rating: null }) });
    if (target === "sound") {
      const asked = new URL(request.url()).searchParams.get("song");
      state.asked.push(asked!);
      return route.fulfill({
        json: { sound: asked === "3" ? null : side({ bitDepth: asked === "2" ? 24 : 16, size: 31_000_000 }) },
      });
    }
    if (action === "audio") {
      const range = /bytes=(\d+)-(\d*)/.exec(request.headers().range ?? ""),
        from = Number(range?.[1] ?? 0),
        to = range?.[2] ? Math.min(Number(range[2]), sound.length - 1) : sound.length - 1;
      return route.fulfill({
        status: range ? 206 : 200,
        contentType: "audio/wav",
        headers: {
          "Accept-Ranges": "bytes",
          ...(range ? { "Content-Range": `bytes ${from}-${to}/${sound.length}` } : {}),
        },
        body: sound.subarray(from, to + 1),
      });
    }
    if (action === "lyrics")
      return route.fulfill({ json: which === "new" ? { timing: "word", lines } : { timing: "none", lines: [] } });
    if (request.method() === "GET") {
      state.lists++;
      return options.fail
        ? route.fulfill({ status: 500, json: { error: options.fail } })
        : route.fulfill({
            json: { supported: options.supported ?? true, replacements: state.items, csrfToken: token },
          });
    }
    state.posts.push({
      path: [action ?? "start", target].filter(Boolean).join(" "),
      csrf: request.headers()["x-allstarr-csrf"] ?? null,
      body: request.postDataJSON(),
    });
    const refused = options.refuse?.[action ?? "start"];
    if (refused) return route.fulfill({ status: 409, json: refused });
    if (!target) {
      const item = replacement({
        ...busy,
        state: "preparing",
        message: "Getting the new version.",
        // Named by another id of the same song, as a source may do.
        externalId: `also-${(request.postDataJSON() as { externalId: string }).externalId}`,
        old: null,
        new: null,
      });
      state.items = [item];
      return route.fulfill({ status: 202, json: item });
    }
    if (action === "discard") {
      state.items = state.items.filter(item => item.id !== target);
      return route.fulfill({ json: { discarded: true } });
    }
    const item = state.items.find(entry => entry.id === target)!;
    if (action === "replace")
      Object.assign(item, busy, { state: "replacing", message: "Putting the new file in place." });
    if (action === "undo") Object.assign(item, busy, { state: "restoring", message: "Putting your old file back." });
    if (action === "delete-old")
      Object.assign(item, { oldDeletedAt: "2026-12-27T12:00:00Z", canUndo: false, canDeleteOld: false });
    return route.fulfill({ status: 202, json: item });
  });
  return state;
}

const row = (page: Page, name: string | RegExp) =>
  page.getByRole("table", { name: "Replaced songs" }).getByRole("row", { name });
const panel = (page: Page) =>
  page
    .locator("aside, [role=dialog]")
    .filter({ hasText: /Paper lanterns|Replace a song/ })
    .last();
const lyric = (page: Page, text: string) => page.getByRole("button", { name: text });
const heard = (page: Page) =>
  page.locator("audio:visible").evaluate((player: HTMLAudioElement) => ({
    which: player.getAttribute("aria-label"),
    at: Math.round(player.currentTime),
  }));

test("Picks a song and gets the explicit version of a clean one", async ({ page }) => {
  const state = await mockReplace(page, { items: [] });
  await page.goto("/#/library/replace");
  await expect(page.getByText("Nothing replaced yet")).toBeVisible();
  await page.getByRole("button", { name: "Replace a song" }).click();
  await page.getByLabel("Search your library").fill("paper lanterns");
  await page.getByLabel("Search your library").press("Enter");
  await page.getByRole("radio", { name: "Paper lanterns" }).click();
  await expect(page.getByRole("radio", { name: "It's clean" })).toBeChecked();

  // The explicit one by the same artist comes first, and says how it differs; the copy that is there already is named as such.
  const versions = page.getByRole("radiogroup", { name: "The version you want" }).getByRole("radio");
  await expect(versions).toHaveCount(3);
  const list = page.getByRole("radiogroup", { name: "The version you want" });
  await expect(list).toContainText("0:27, 7 s longer · 29.6 MB");
  await expect(list).toContainText("Same recording code");
  // What each version is stands there before one is picked: from its service, or else what that source usually sends.
  await expect(panel(page).getByText("FLAC · 16-bit · 44.1 kHz · 0:20 · 19.1 MB")).toBeVisible();
  await expect(list).toContainText("FLAC · 24-bit · 44.1 kHz");
  await expect(list).toContainText("Usually Lossless 16-bit/44.1 kHz");
  await expect(list).toContainText("0:20 · about 19 MB");
  const replace = page.getByRole("button", { name: "Replace my file" });
  await expect(replace).toBeDisabled();
  await versions.first().click();

  await expect.poll(() => state.posts.length).toBe(1);
  expect(state.posts).toEqual([
    {
      path: "start",
      csrf: token,
      body: { libraryTrackId: track, providerId: "deezer", externalId: "2", reason: "clean" },
    },
  ]);
  await expect(panel(page).getByText("Getting the new version…")).toBeVisible();
  // It is ready without anybody reloading the page.
  state.items = [replacement()];
  await expect(replace).toBeEnabled({ timeout: 10_000 });
  // The versions are still there, with the one that was picked.
  await expect(versions.first()).toBeChecked();
  await expect(versions).toHaveCount(3);
});

test("Goes on with the version a song is waiting for already", async ({ page }) => {
  const state = await mockReplace(page);
  await page.goto("/#/library/replace");
  await expect(row(page, "Paper lanterns")).toBeVisible();
  await page.getByRole("button", { name: "Replace a song" }).click();
  await page.getByLabel("Search your library").fill("paper lanterns");
  await page.getByLabel("Search your library").press("Enter");
  await page.getByRole("radio", { name: "Paper lanterns" }).click();
  await expect(panel(page).getByRole("heading", { name: "Listen to both" })).toBeVisible();
  await expect(page.getByRole("button", { name: "Replace my file" })).toBeEnabled();
  expect(state.posts).toEqual([]);
});

test("Opens with a damaged song picked, and its own recording first", async ({ page }) => {
  await mockReplace(page, { items: [] });
  await page.goto(`/#/library/replace?find=Paper+lanterns+Mara+Quill&track=${track}&reason=damaged`);
  await expect(page.getByRole("radio", { name: "It's damaged" })).toBeChecked();
  await expect(page.getByRole("button", { name: "Choose another song" })).toBeVisible();
  const first = page.getByRole("radiogroup", { name: "The version you want" }).getByRole("radio").first();
  await expect(first).toBeVisible();
  await expect(first.locator("xpath=ancestor-or-self::*[contains(., 'Same recording code')][1]")).toHaveCount(1);
});

test("Plays both at the same place, with lyrics that follow", async ({ page }) => {
  await mockReplace(page);
  await page.goto("/#/library/replace");
  await row(page, "Paper lanterns").getByRole("button", { name: "Compare Paper lanterns" }).click();
  await expect(lyric(page, "Carry every word I said")).toBeVisible();

  // A line takes the song to its place, and it is the one that is marked.
  await lyric(page, "Carry every word I said").click();
  await expect.poll(() => heard(page)).toEqual({ which: "New version", at: 5 });
  await expect(page.locator('[aria-current="true"]').filter({ hasText: "Carry every word I said" })).toBeVisible();
  // Only the words that were sung are lit.
  await expect(page.locator(".lyrics .ahead").last()).toHaveText("said");

  await page.getByRole("radio", { name: /^Your file/ }).click();
  await expect.poll(() => heard(page)).toEqual({ which: "Your file", at: 5 });
  await expect(page.getByText("Your file has no lyrics.")).toBeVisible();

  const files = page.getByRole("region", { name: "The two files" });
  await expect(files).toContainText("FLAC · 24-bit · 44.1 kHz");
  await expect(files).toContainText("QZAAA2600002");
});

test("Replaces the file, puts it back, and deletes the old one only after asking", async ({ page }) => {
  const state = await mockReplace(page);
  await page.goto("/#/library/replace");
  await row(page, "Paper lanterns").getByRole("button", { name: "Compare Paper lanterns" }).click();
  await page.getByRole("button", { name: "Replace my file" }).click();
  await expect(panel(page).getByText("Putting the new file in place…")).toBeVisible();
  state.items = [replacement(replaced)];
  await expect(page.getByRole("button", { name: "Put my old file back" })).toBeVisible({ timeout: 10_000 });
  await expect(row(page, "Paper lanterns")).toContainText("Replaced, old file kept");

  await page.getByRole("button", { name: "Delete the old file" }).click();
  const question = page.getByRole("alertdialog").or(page.getByRole("dialog", { name: "Delete the old file?" }));
  await expect(question).toContainText("You can't put it back after this.");
  await question.getByRole("button", { name: "Cancel" }).click();
  expect(state.posts.map(post => post.path)).toEqual([`replace ${id(1)}`]);

  await page.getByRole("button", { name: "Delete the old file" }).click();
  await question.getByRole("button", { name: "Delete the old file" }).click();
  await expect(question).toBeHidden();
  await expect(panel(page).getByText("Your old file is deleted.")).toBeVisible();
  // Only the new file is left to hear.
  await expect(panel(page).getByRole("radio", { name: /Your old file/ })).toHaveCount(0);
  await expect(panel(page).locator("audio")).toHaveCount(1);
  await expect(page.getByRole("button", { name: "Put my old file back" })).toHaveCount(0);
  expect(state.posts.map(post => post.path)).toEqual([`replace ${id(1)}`, `delete-old ${id(1)}`]);
  expect(state.posts.every(post => post.csrf === token)).toBe(true);
});

test("Tries another version on the same screen, at the same place in the song", async ({ page }) => {
  const state = await mockReplace(page);
  await page.goto("/#/library/replace");
  await row(page, "Paper lanterns").getByRole("button", { name: "Compare Paper lanterns" }).click();
  await lyric(page, "Carry every word I said").click();
  const versions = page.getByRole("radiogroup", { name: "The version you want" }).getByRole("radio");
  await expect(versions).toHaveCount(3);
  await expect(versions.first()).toBeChecked();
  // Somebody who walks down the list with the arrow keys gets the version they stop at, not each one on the way.
  await versions.first().focus();
  await page.keyboard.press("ArrowDown");
  await page.keyboard.press("ArrowDown");
  await expect(versions.nth(2)).toBeChecked();
  await expect.poll(() => state.posts.map(post => post.path)).toEqual([`discard ${id(1)}`, "start"]);
  const wanted = (state.posts[1].body as { externalId: string }).externalId;
  expect(wanted).not.toBe("2");
  state.items = [replacement({ externalId: wanted })];
  await expect(page.getByRole("button", { name: "Replace my file" })).toBeEnabled({ timeout: 10_000 });
  await expect.poll(() => heard(page)).toEqual({ which: "New version", at: 5 });

  await page.getByRole("button", { name: "Keep my file" }).click();
  await expect(page.getByText("Nothing replaced yet")).toBeVisible();
  expect(state.posts.at(-1)?.path).toBe(`discard ${id(1)}`);
});

test("Says why something stopped or was refused, and offers another try", async ({ page }) => {
  await mockReplace(page, {
    items: [
      replacement({
        state: "failed",
        message: "Deezer didn't answer.",
        canReplace: false,
        canRetry: true,
        old: null,
        new: null,
      }),
    ],
    refuse: { retry: { error: "Another replacement of this song is already open." } },
  });
  await page.goto("/#/library/replace");
  await expect(row(page, "Paper lanterns")).toContainText("Stopped");
  await row(page, "Paper lanterns").getByRole("button", { name: "Open Paper lanterns" }).click();
  await expect(panel(page).getByText("Deezer didn't answer.")).toBeVisible();
  await page.getByRole("button", { name: "Try again" }).click();
  await expect(page.getByRole("alert")).toContainText("Another replacement of this song is already open.");
});

for (const [name, values, open] of [
  ["swap", {}, "Compare"],
  ["put-back", replaced, "Open"],
] as const)
  test(`Says why a ${name} didn't happen`, async ({ page }) => {
    const message = "Allstarr isn't allowed to write in that folder.";
    await mockReplace(page, { items: [replacement({ ...values, lastTryFailed: true, message })] });
    await page.goto("/#/library/replace");
    await row(page, "Paper lanterns")
      .getByRole("button", { name: `${open} Paper lanterns` })
      .click();
    await expect(panel(page).getByText(message)).toBeVisible();
  });

test("Offers a retry when the list can't load", async ({ page }) => {
  await mockReplace(page, { fail: "The library is busy." });
  await page.goto("/#/library/replace");
  await expect(page.getByText("Your replacements are unavailable")).toBeVisible();
  await expect(page.getByRole("button", { name: "Try again" })).toBeVisible();
});

test("Says so when the media server isn't Jellyfin", async ({ page }) => {
  await mockReplace(page, { items: [], supported: false });
  await page.goto("/#/library/replace?find=Paper%20lanterns");
  await expect(page.getByText("Works with Jellyfin only")).toBeVisible();
  await expect(page.getByRole("button", { name: "Replace a song" })).toHaveCount(0);
  await expect(panel(page)).toHaveCount(0);
});

test("Listeners don't get the page", async ({ page }) => {
  const state = await mockReplace(page, { admin: false });
  await page.goto("/#/library/playlists");
  await expect(page.getByRole("tab", { name: "Playlists", exact: true })).toBeVisible();
  await expect(page.getByRole("tab", { name: "Replace songs" })).toHaveCount(0);
  await page.goto("/#/library/replace");
  await expect(page.getByRole("table", { name: "Replaced songs" })).toHaveCount(0);
  expect(state.lists).toBe(0);
});

/** The song's name has room for whole words, also beside an open panel. */
const expectReadableSongs = async (page: Page) =>
  expect((await row(page, "Paper lanterns").locator("td").first().boundingBox())!.width).toBeGreaterThan(150);

const many = () => [
  replacement(),
  replacement({
    id: id(2),
    title: "A very long song title that keeps going and going (Live at the Extremely Long Venue Name)",
    artist: "Willow and the Extremely Long Band Name",
    ...replaced,
  }),
  replacement({ id: id(3), title: "Night swim", artist: "Cedar", album: null, ...busy, state: "preparing", old: null }),
];

for (const [width, scheme] of [
  [1920, "light"],
  [1440, "dark"],
  [1280, "light"],
  [1024, "light"],
  [768, "dark"],
] as const)
  test(`Replace songs fits at ${width}px in ${scheme}`, async ({ page }) => {
    await page.emulateMedia({ colorScheme: scheme });
    await page.setViewportSize({ width, height: 960 });
    await mockReplace(page, { items: many() });
    await page.goto("/#/library/replace");
    await expect(row(page, "Paper lanterns")).toBeVisible();
    await expectNoEscapedText(page);
    await page.screenshot({ path: `test-results/shots-ui-replace/list-${width}.png` });
    await row(page, "Paper lanterns").getByRole("button", { name: "Compare Paper lanterns" }).click();
    await lyric(page, "Carry every word I said").click();
    await expectNoEscapedText(page);
    // One screen: the versions and the player of the picked one are there together, without scrolling.
    const versions = page.getByRole("radiogroup", { name: "The version you want" }).getByRole("radio");
    await expect(versions).toHaveCount(3);
    await expect(width >= 1024 ? versions.last() : versions.first()).toBeInViewport({ ratio: 1 });
    await expect(panel(page).locator("audio:visible")).toBeInViewport({ ratio: 1 });
    if (width >= 1920) await expectReadableSongs(page);
    await page.screenshot({ path: `test-results/shots-ui-replace/compare-${width}.png` });
    await page.getByRole("heading", { name: "What's wrong with it?" }).scrollIntoViewIfNeeded();
    await expect(page.getByRole("radiogroup", { name: "The version you want" }).getByRole("radio")).toHaveCount(3);
    await expect(panel(page).getByText("Usually Lossless")).toBeVisible();
    await expectNoEscapedText(page);
    await page.screenshot({ path: `test-results/shots-ui-replace/pick-${width}.png` });
  });

for (const width of [390, 320])
  test(`Replace songs works on a ${width}px phone`, async ({ page }) => {
    await page.setViewportSize({ width, height: 844 });
    await mockReplace(page, { items: many() });
    await page.goto("/#/library/replace");
    await expect(row(page, "Paper lanterns")).toBeVisible();
    await expectContainedMobileGeometry(page);
    await expectReadableSongs(page);
    await expect(row(page, "Paper lanterns").getByText("Ready to compare").filter({ visible: true })).toHaveCount(1);
    await page.screenshot({ path: `test-results/shots-ui-replace/list-${width}.png`, fullPage: true });
    await row(page, "Paper lanterns").getByRole("button", { name: "Compare Paper lanterns" }).click();
    await lyric(page, "Carry every word I said").click();
    await expectContainedMobileGeometry(page);
    await expect(panel(page).locator("audio:visible")).toBeInViewport({ ratio: 1 });
    await page.screenshot({ path: `test-results/shots-ui-replace/compare-${width}.png` });
    await page.getByRole("heading", { name: "What's wrong with it?" }).scrollIntoViewIfNeeded();
    await page.screenshot({ path: `test-results/shots-ui-replace/pick-${width}.png` });
  });
