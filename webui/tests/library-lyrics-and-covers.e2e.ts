import { Buffer } from "node:buffer";
import { deflateSync } from "node:zlib";
import { expect, test, type Page } from "@playwright/test";
import type {
  AlbumWithoutCover,
  CoverSuggestion,
  LyricsSuggestion,
  SongWithoutLyrics,
} from "../src/lib/library-lyrics-and-covers";
import { mockForYou } from "./for-you-fixtures";
import { expectNoEscapedText } from "./layout-geometry";
import { expectContainedMobileGeometry } from "./mobile-geometry";

const token = "csrf-fixture-token";
const address = "**/api/admin/library/lyrics-and-covers/**";
const songId = (index: number) => `e0000000-0000-4000-8000-${String(index).padStart(12, "0")}`;
const jobId = (id: string) => id.replace(/^e/, "c");

const lineTimed =
  "[00:12.40]The kettle sings before the sun\n[00:16.10]And all the lamps go out as one\n\n[00:21.75]Blue morning, stay";
const wordTimed =
  "[00:09.20]<00:09.20>Hold <00:09.60>the <00:09.80>line\n[00:12.00]<00:12.00>Hold <00:12.40>it <00:12.70>longer";

const found = (values: Partial<LyricsSuggestion> = {}): LyricsSuggestion => ({
  state: "found",
  sourceId: "lrclib",
  source: "LRCLIB",
  timing: "line",
  lyrics: lineTimed,
  revision: "rev-1",
  canSave: !values.saveProblem,
  saveProblem: null,
  ...values,
});
const empty = (state: "none" | "pending" | "has-lyrics"): LyricsSuggestion => ({
  state,
  sourceId: null,
  source: null,
  timing: null,
  lyrics: null,
  revision: null,
  canSave: false,
  saveProblem: null,
});

const songs = (): SongWithoutLyrics[] =>
  [
    { title: "Blue morning", artist: "North", album: "Open skies" },
    { title: "Hold the line longer", artist: "North", album: "Open skies" },
    { title: "Interlude", artist: "North", album: "Open skies" },
    {
      title: "A very long song title that keeps going and going (Live at the Extremely Long Venue Name)",
      artist: "Willow and the Extremely Long Band Name",
      album: null,
    },
    { title: "Paper boats", artist: "Willow", album: "Harbour" },
  ].map((song, index) => ({ ...song, id: songId(index + 1), durationMs: 201_000, suggestion: null }));

const suggestions = (): Record<string, LyricsSuggestion> => ({
  [songId(1)]: found(),
  [songId(2)]: found({ timing: "word", lyrics: wordTimed, source: "LyricsPlus", sourceId: "lyricsplus" }),
  [songId(3)]: empty("none"),
  [songId(4)]: found({ saveProblem: "unreachable" }),
  [songId(5)]: found({ sourceId: "file", source: "The song's own file" }),
});

const albums = (): AlbumWithoutCover[] => [
  { id: "a1", title: "Open skies", artist: "North", folder: "/music/North/Open skies", suggestion: null },
  {
    id: "a2",
    title: "Songs From the Extremely Long Venue Name, Volume Two (Expanded Edition)",
    artist: "Willow and the Extremely Long Band Name",
    folder: "/music/Willow and the Extremely Long Band Name/Songs From the Extremely Long Venue Name, Volume Two",
    suggestion: null,
  },
];
const cover: CoverSuggestion = {
  state: "found",
  source: "Deezer",
  title: "Open skies",
  artist: "North",
  width: 1000,
  height: 1000,
  bytes: 86_016,
  fileName: "cover.jpg",
  revision: "pic-1",
};

/** A small two-tone picture, so the panel shows something like a cover. */
function picture(side = 320) {
  const crc = (bytes: Buffer) => {
    let value = ~0;
    for (const byte of bytes) {
      value ^= byte;
      for (let bit = 0; bit < 8; bit++) value = (value >>> 1) ^ (value & 1 ? 0xedb88320 : 0);
    }
    return ~value >>> 0;
  };
  const chunk = (type: string, data: Buffer) => {
    const body = Buffer.concat([Buffer.from(type, "latin1"), data]),
      length = Buffer.alloc(4),
      sum = Buffer.alloc(4);
    length.writeUInt32BE(data.length);
    sum.writeUInt32BE(crc(body));
    return Buffer.concat([length, body, sum]);
  };
  const header = Buffer.from([0, 0, 0, 0, 0, 0, 0, 0, 8, 2, 0, 0, 0]);
  header.writeUInt32BE(side, 0);
  header.writeUInt32BE(side, 4);
  const pixels = Buffer.alloc(side * (side * 3 + 1));
  for (let y = 0; y < side; y++)
    for (let x = 0; x < side; x++)
      pixels.set(
        (x - side / 2) ** 2 + (y - side * 0.62) ** 2 < (side / 4) ** 2
          ? [250, 214, 137]
          : [58, 92 + (y * 80) / side, 140],
        y * (side * 3 + 1) + 1 + x * 3,
      );
  return Buffer.concat([
    Buffer.from([137, 80, 78, 71, 13, 10, 26, 10]),
    chunk("IHDR", header),
    chunk("IDAT", deflateSync(pixels)),
    chunk("IEND", Buffer.alloc(0)),
  ]);
}

type Options = {
  admin?: boolean;
  songs?: SongWithoutLyrics[];
  albums?: AlbumWithoutCover[];
  suggestions?: Record<string, LyricsSuggestion>;
  server?: "jellyfin" | "subsonic";
  notRead?: number;
  /** The states a song's job goes through, by song id, each with its reason after a colon; one that isn't named succeeds at once. */
  jobs?: Record<string, string[]>;
  refuse?: { status: number; code?: string; error: string };
  fail?: string;
};

/** The page's own API, keeping the state a server would: a saved song leaves the list, and a suggestion stays known. */
async function mockMissing(page: Page, options: Options = {}) {
  await mockForYou(page, { admin: options.admin ?? true });
  const state = {
    songs: options.songs ?? songs(),
    albums: options.albums ?? albums(),
    suggestions: options.suggestions ?? suggestions(),
    asked: [] as string[],
    approved: [] as { id: string; revision: string; csrf: string | null }[],
    lists: [] as string[],
    atOnce: 0,
    mostAtOnce: 0,
    refuse: options.refuse,
    fail: options.fail,
  };
  await page.route("**/api/admin/jobs/c0000000-**", route => {
    const id = new URL(route.request().url()).pathname.split("/").at(-1)!,
      song = id.replace(/^c/, "e"),
      [next, lastErrorCode = null] = (options.jobs?.[song]?.shift() ?? "Succeeded").split(":");
    if (next === "Succeeded" && !lastErrorCode) state.songs = state.songs.filter(item => item.id !== song);
    return route.fulfill({
      json: {
        job: { id, type: "lyrics.write-file", state: next, lastErrorCode },
        attempts: [],
        progress: [],
        hasMore: false,
      },
    });
  });
  await page.route(address, async route => {
    const request = route.request(),
      url = new URL(request.url()),
      [kind, id, action, image] = url.pathname.split("/lyrics-and-covers/")[1].split("/");
    if (state.fail) return route.fulfill({ status: 503, json: { error: state.fail } });
    if (!id) {
      state.lists.push(kind + url.search);
      const search = (url.searchParams.get("search") ?? "").toLowerCase(),
        offset = Number(url.searchParams.get("offset")),
        limit = Number(url.searchParams.get("limit"));
      const cut = <T extends { title: string; artist: string }>(items: T[]) => {
        const matching = items.filter(item => `${item.title} ${item.artist}`.toLowerCase().includes(search));
        return { items: matching.slice(offset, offset + limit), total: matching.length };
      };
      if (kind === "songs") {
        const supported = options.server !== "subsonic",
          part = cut(supported ? state.songs : []);
        return route.fulfill({
          json: { supported, songs: part.items, total: part.total, notRead: options.notRead ?? 0, csrfToken: token },
        });
      }
      const part = cut(state.albums);
      return route.fulfill({
        json: { albums: part.items, total: part.total, server: options.server ?? "jellyfin" },
      });
    }
    if (image === "image")
      return route.fulfill({
        contentType: "image/png",
        body: picture(),
        headers: url.searchParams.has("download") ? { "content-disposition": 'attachment; filename="cover.jpg"' } : {},
      });
    if (action === "suggestion") {
      state.asked.push(id);
      state.mostAtOnce = Math.max(state.mostAtOnce, ++state.atOnce);
      await new Promise(resolve => setTimeout(resolve, 60));
      state.atOnce--;
      if (kind === "albums") {
        const answer = id === "a1" ? cover : { ...cover, state: "none" as const };
        state.albums = state.albums.map(item => (item.id === id ? { ...item, suggestion: answer } : item));
        return route.fulfill({ json: answer });
      }
      const answer = state.suggestions[id];
      // Like the server, the list remembers the suggestion without its text, and drops a song that has lyrics.
      state.songs = state.songs
        .filter(item => item.id !== id || answer.state !== "has-lyrics")
        .map(item =>
          item.id === id && answer.state !== "pending" ? { ...item, suggestion: { ...answer, lyrics: null } } : item,
        );
      return route.fulfill({ json: answer });
    }
    const { revision } = request.postDataJSON() as { revision: string };
    state.approved.push({ id, revision, csrf: request.headers()["x-allstarr-csrf"] ?? null });
    if (state.refuse) {
      const { status, code, error } = state.refuse;
      return route.fulfill({ status, json: { error, code } });
    }
    return route.fulfill({ status: 202, json: { jobId: jobId(id) } });
  });
  return state;
}

const songTable = (page: Page) => page.getByRole("table", { name: "Songs without lyrics" });
const albumTable = (page: Page) => page.getByRole("table", { name: "Albums without a cover" });
const songRow = (page: Page, name: string | RegExp) => songTable(page).getByRole("row", { name });
const panel = (page: Page) => page.getByRole("dialog");
const open = (page: Page, name: string) => page.getByRole("button", { name: `Open ${name}`, exact: true }).click();

test("Lists songs without lyrics and looks nothing up until somebody asks", async ({ page }) => {
  const state = await mockMissing(page, { notRead: 12 });
  await page.goto("/#/library/lyrics-and-covers");
  await expect(page.getByRole("tab", { name: "Lyrics and covers" })).toHaveAttribute("aria-selected", "true");
  await expect(songRow(page, "Blue morning")).toContainText("North · Open skies");
  await expect(songRow(page, "Blue morning")).toContainText("Not looked for yet");
  await expect(page.getByRole("radio", { name: /^No lyrics/ })).toContainText("5");
  await expect(page.getByText("12 songs haven't been checked for lyrics yet.")).toBeVisible();
  // Nothing has a suggestion, so there is nothing to tick or approve.
  await expect(page.getByRole("button", { name: /^Approve/ })).toHaveCount(0);
  await expect(page.getByRole("checkbox", { name: "Select Blue morning" })).toBeDisabled();
  expect(state.asked).toEqual([]);
  expect(state.lists).toEqual(["songs?offset=0&limit=50"]);
});

test("Shows one song's suggestion and saves it only after it is approved", async ({ page }) => {
  const state = await mockMissing(page, { jobs: { [songId(1)]: ["Running", "Succeeded"] } });
  await page.goto("/#/library/lyrics-and-covers");
  await open(page, "Blue morning");
  await expect(panel(page).getByLabel("Suggested lyrics")).toHaveValue(lineTimed);
  await expect(panel(page)).toContainText("LRCLIB");
  await expect(panel(page)).toContainText("Line timed");
  await expect(panel(page)).toContainText("Approving saves these lyrics in the song's own file");
  await expect(songRow(page, "Blue morning")).toContainText("LRCLIB · Line timed");
  expect(state.asked).toEqual([songId(1)]);
  expect(state.approved).toEqual([]);

  // Word times are only for apps: the page shows lines to read.
  await panel(page).getByRole("button", { name: "Next song" }).click();
  await expect(panel(page).getByLabel("Suggested lyrics")).toHaveValue(
    "[00:09.20]Hold the line\n[00:12.00]Hold it longer",
  );
  await expect(panel(page)).toContainText("Word timed");
  await panel(page).getByRole("button", { name: "Previous song" }).click();
  await expect(panel(page).getByLabel("Suggested lyrics")).toHaveValue(lineTimed);
  // The first song's text is still there, so it isn't asked for twice.
  expect(state.asked).toEqual([songId(1), songId(2)]);

  await panel(page).getByRole("button", { name: "Approve these lyrics" }).click();
  await expect(panel(page)).toHaveCount(0);
  await expect(songRow(page, "Blue morning")).toContainText("Saving…");
  await expect(page.getByText("Saved lyrics for “Blue morning”.")).toBeVisible({ timeout: 15_000 });
  await expect(songRow(page, "Blue morning")).toHaveCount(0);
  await expect(page.getByRole("radio", { name: /^No lyrics/ })).toContainText("4");
  expect(state.approved).toEqual([{ id: songId(1), revision: "rev-1", csrf: token }]);
});

test("Finds suggestions for the songs on screen and approves several together", async ({ page }) => {
  const state = await mockMissing(page);
  await page.goto("/#/library/lyrics-and-covers");
  await page.getByRole("button", { name: "Find suggestions" }).click();
  await expect(page.getByText("Found lyrics for 4 of 5 songs.")).toBeVisible();
  await expect(page.getByRole("button", { name: "Find suggestions" })).toHaveCount(0);
  await expect(songRow(page, "Interlude")).toContainText("Nothing found");
  await expect(songRow(page, /^A very long/)).toContainText("Can't be saved");
  await expect(page.getByRole("checkbox", { name: "Select Interlude" })).toBeDisabled();
  await expect(page.getByRole("checkbox", { name: /^Select A very long/ })).toBeDisabled();
  expect(state.asked.toSorted()).toEqual([1, 2, 3, 4, 5].map(songId));
  expect(state.mostAtOnce).toBeLessThanOrEqual(2);

  await expect(page.getByRole("button", { name: "Approve selected" })).toBeDisabled();
  await page.getByRole("checkbox", { name: "Select every song with a suggestion" }).click();
  await page.getByRole("checkbox", { name: "Select Paper boats" }).click();
  await page.getByRole("button", { name: "Approve 2 selected" }).click();
  await expect(page.getByText("Saved lyrics for 2 songs.")).toBeVisible({ timeout: 15_000 });
  await expect(songTable(page).locator("tbody tr")).toHaveCount(3);
  expect(state.approved.map(item => item.id)).toEqual([songId(1), songId(2)]);
});

test("Says when lyrics couldn't be saved and keeps the song", async ({ page }) => {
  const state = await mockMissing(page, { jobs: { [songId(1)]: ["Failed:lyrics_file_write_failed", "Succeeded"] } });
  await page.goto("/#/library/lyrics-and-covers");
  const approve = async () => {
    await open(page, "Blue morning");
    await panel(page).getByRole("button", { name: "Approve these lyrics" }).click();
  };
  await approve();
  await expect(page.getByText("Lyrics for “Blue morning” couldn't be saved. The file is unchanged.")).toBeVisible({
    timeout: 15_000,
  });
  await expect(songRow(page, "Blue morning")).toContainText("Not saved");
  await expect(songRow(page, "Blue morning")).toContainText("File unchanged");

  // A suggestion that has changed since is asked for again before anything is saved.
  state.refuse = {
    status: 409,
    code: "changed",
    error: "The suggestion has changed. Open the song again to see the new one.",
  };
  await approve();
  await expect(page.getByText("The suggestion has changed.")).toBeVisible();
  await expect(songRow(page, "Blue morning")).toContainText("Not looked for yet");
  state.refuse = {
    status: 400,
    code: "lyrics_covers_csrf_required",
    error: "Reload the list before approving lyrics.",
  };
  const lists = state.lists.length;
  await approve();
  await expect(page.getByText("This page was open too long to save safely.")).toBeVisible();
  expect(state.lists.length).toBe(lists + 1);
  await expect(songRow(page, "Blue morning")).toContainText("Found");
  state.refuse = undefined;
  await approve();
  await expect(page.getByText("Saved lyrics for “Blue morning”.")).toBeVisible({ timeout: 15_000 });
});

test("Keeps the lyrics a song got by itself, and shows them instead", async ({ page }) => {
  const state = await mockMissing(page, {
    jobs: {
      [songId(1)]: ["Succeeded:lyrics_file_has_lyrics"],
      [songId(2)]: ["Succeeded:lyrics_file_has_lyrics"],
    },
  });
  await page.goto("/#/library/lyrics-and-covers");
  await open(page, "Blue morning");
  await expect(panel(page).getByLabel("Suggested lyrics")).toHaveValue(lineTimed);
  // Tagged by hand in the meantime: the media server doesn't show them yet, so they are what can be handed over.
  state.suggestions[songId(1)] = found({
    sourceId: "file",
    source: "The song's own file",
    lyrics: "[00:02.00]My own words",
    revision: "rev-2",
  });
  await panel(page).getByRole("button", { name: "Approve these lyrics" }).click();
  await expect(page.getByText("“Blue morning” has its own lyrics now, so nothing was saved.")).toBeVisible({
    timeout: 15_000,
  });
  await expect(songRow(page, "Blue morning")).toContainText("The song's own file · Line timed");
  await open(page, "Blue morning");
  await expect(panel(page).getByLabel("Suggested lyrics")).toHaveValue("[00:02.00]My own words");

  // This one has them where its media server finds them, so it leaves the list, with one message and not two.
  await panel(page).getByRole("button", { name: "Next song" }).click();
  await expect(panel(page)).toContainText("Word timed");
  state.suggestions[songId(2)] = empty("has-lyrics");
  await panel(page).getByRole("button", { name: "Approve these lyrics" }).click();
  await expect(page.getByText("“Hold the line longer” has its own lyrics now, so nothing was saved.")).toBeVisible({
    timeout: 15_000,
  });
  await expect(songRow(page, "Hold the line longer")).toHaveCount(0);
  await expect(page.getByText("has lyrics by now.")).toHaveCount(0);
});

test("Never calls a file unchanged that did get its lyrics", async ({ page }) => {
  const state = await mockMissing(page, { jobs: { [songId(1)]: ["Failed:lyrics_file_server_unavailable"] } });
  await page.goto("/#/library/lyrics-and-covers");
  await open(page, "Blue morning");
  await expect(panel(page).getByLabel("Suggested lyrics")).toHaveValue(lineTimed);
  state.suggestions[songId(1)] = found({ sourceId: "file", source: "The song's own file", revision: "rev-2" });
  await panel(page).getByRole("button", { name: "Approve these lyrics" }).click();
  await expect(
    page.getByText("The lyrics for “Blue morning” are in the song's file, but your media server didn't take them."),
  ).toBeVisible({ timeout: 15_000 });
  await expect(songRow(page, "Blue morning")).toContainText("In the file only");
  await expect(page.getByText(/unchanged/)).toHaveCount(0);
  // Approving again hands over what the file holds.
  await open(page, "Blue morning");
  await expect(panel(page)).toContainText("Approving hands them to it; the file stays as it is.");
  await panel(page).getByRole("button", { name: "Approve these lyrics" }).click();
  await expect(page.getByText("Saved lyrics for “Blue morning”.")).toBeVisible({ timeout: 15_000 });
  expect(state.approved.map(item => item.revision)).toEqual(["rev-1", "rev-2"]);
});

test("Says when Allstarr can't write in a song's folder, and notices when it can", async ({ page }) => {
  const state = await mockMissing(page, {
    suggestions: { ...suggestions(), [songId(2)]: found({ saveProblem: "read-only" }) },
    jobs: { [songId(1)]: ["Failed:lyrics_file_read_only"] },
  });
  await page.goto("/#/library/lyrics-and-covers");
  await open(page, "Hold the line longer");
  await expect(panel(page).getByText("Allstarr can't write in this song's folder")).toBeVisible();
  await expect(panel(page)).toContainText("mounted read-only or belongs to another user");
  await expect(panel(page).getByRole("button", { name: "Approve these lyrics" })).toBeDisabled();
  await panel(page).getByRole("button", { name: "Close" }).click();
  await expect(songRow(page, "Hold the line longer")).toContainText("Can't be saved");
  // Given access since, a refresh of the list is enough.
  state.songs = state.songs.map(song =>
    song.id === songId(2) ? { ...song, suggestion: { ...song.suggestion!, canSave: true, saveProblem: null } } : song,
  );
  await page.getByRole("button", { name: "Refresh", exact: true }).click();
  await expect(songRow(page, "Hold the line longer")).toContainText("LRCLIB · Line timed");
  await open(page, "Hold the line longer");
  await expect(panel(page).getByLabel("Suggested lyrics")).toHaveValue(lineTimed);
  await expect(panel(page).getByRole("button", { name: "Approve these lyrics" })).toBeEnabled();

  // The save itself has the last word.
  await panel(page).getByRole("button", { name: "Previous song" }).click();
  await panel(page).getByRole("button", { name: "Approve these lyrics" }).click();
  await expect(
    page.getByText(
      "Lyrics for “Blue morning” couldn't be saved. Allstarr isn't allowed to write in the song's folder.",
    ),
  ).toBeVisible({ timeout: 15_000 });
  await expect(songRow(page, "Blue morning")).toContainText("Can't write in its folder");
});

test("Says where to give access when Allstarr has none", async ({ page }) => {
  const state = await mockMissing(page);
  await page.goto("/#/library/lyrics-and-covers");
  await expect(songRow(page, "Blue morning")).toBeVisible();
  state.fail =
    "Allstarr doesn't have access to your media server yet. Give it access under Settings → People and sign-in → Media-server access.";
  await open(page, "Blue morning");
  await expect(panel(page)).toContainText("Give it access under Settings → People and sign-in → Media-server access.");
});

test("Explains a song that can't be saved, has nothing, or has lyrics by now", async ({ page }) => {
  const state = await mockMissing(page, {
    suggestions: { ...suggestions(), [songId(2)]: empty("has-lyrics"), [songId(3)]: empty("pending") },
  });
  await page.goto("/#/library/lyrics-and-covers");
  await open(page, songs()[3].title);
  await expect(panel(page).getByText("Allstarr can't reach this song's file")).toBeVisible();
  await expect(panel(page).getByRole("button", { name: "Approve these lyrics" })).toBeDisabled();
  await panel(page).getByRole("button", { name: "Next song" }).click();
  await expect(panel(page)).toContainText("Approving hands them to it; the file stays as it is.");
  await panel(page).getByRole("button", { name: "Close" }).click();

  await open(page, "Interlude");
  await expect(panel(page).getByText("Not every service has answered")).toBeVisible();
  state.suggestions[songId(3)] = empty("none");
  await panel(page).getByRole("button", { name: "Look again" }).click();
  await expect(panel(page).getByText("It may be an instrumental.")).toBeVisible();
  // Looking again after nothing was found asks once more.
  state.suggestions[songId(3)] = found();
  await panel(page).getByRole("button", { name: "Look again" }).click();
  await expect(panel(page).getByLabel("Suggested lyrics")).toHaveValue(lineTimed);
  expect(state.asked.filter(id => id === songId(3))).toHaveLength(3);
  await panel(page).getByRole("button", { name: "Close" }).click();

  await open(page, "Hold the line longer");
  await expect(page.getByText("“Hold the line longer” has lyrics by now.")).toBeVisible();
  await expect(panel(page)).toHaveCount(0);
  await expect(songRow(page, "Hold the line longer")).toHaveCount(0);
  expect(state.approved).toEqual([]);
});

test("Suggests a cover and says how to add it by hand", async ({ page }) => {
  const state = await mockMissing(page);
  await page.goto("/#/library/lyrics-and-covers");
  await page.getByRole("radio", { name: /^No cover/ }).click();
  await expect(albumTable(page).getByRole("row", { name: "Open skies" })).toContainText("/music/North/Open skies");
  expect(state.asked).toEqual([]);
  await open(page, "Open skies");
  const image = panel(page).getByRole("img", { name: "Suggested cover for Open skies" });
  await expect(image).toBeVisible();
  await expect.poll(() => image.evaluate(node => (node as HTMLImageElement).naturalWidth)).toBe(320);
  await expect(panel(page)).toContainText("Open skies by North");
  await expect(panel(page)).toContainText("1000 × 1000 · 84 KB");
  await expect(panel(page)).toContainText("choose Edit images");
  // Nothing on this page writes a cover, so there is nothing to approve.
  await expect(panel(page).getByRole("button", { name: /Approve/ })).toHaveCount(0);
  const download = page.waitForEvent("download");
  await panel(page).getByRole("link", { name: "Save picture" }).click();
  expect((await download).suggestedFilename()).toBe("cover.jpg");
  await panel(page).getByRole("button", { name: "Close" }).click();
  await page.getByRole("button", { name: "Find suggestions" }).click();
  await expect(page.getByText("Found a cover for 0 of 1 album.")).toBeVisible();
  expect(state.approved).toEqual([]);
});

test("Pages and searches go to the server", async ({ page }) => {
  const many = Array.from({ length: 120 }, (_, index) => ({
    ...songs()[0],
    id: songId(index + 1),
    title: `Track ${index + 1}`,
  }));
  const state = await mockMissing(page, { songs: many });
  await page.goto("/#/library/lyrics-and-covers");
  await expect(page.getByText("Page 1 of 3")).toBeVisible();
  await page.getByRole("button", { name: "Next", exact: true }).click();
  await expect(songRow(page, "Track 51")).toBeVisible();
  await page.getByRole("searchbox", { name: "Search songs" }).fill("track 12");
  await expect(songTable(page).locator("tbody tr")).toHaveCount(2);
  await expect(page.getByRole("searchbox", { name: "Search songs" })).toBeFocused();
  expect(state.lists).toEqual([
    "songs?offset=0&limit=50",
    "songs?offset=50&limit=50",
    "songs?offset=0&limit=50&search=track+12",
  ]);
  await page.getByRole("searchbox", { name: "Search songs" }).fill("nothing like it");
  await expect(page.getByText("No songs match this search")).toBeVisible();
});

test("Says what a Subsonic server can't tell", async ({ page }) => {
  await mockMissing(page, { server: "subsonic" });
  await page.goto("/#/library/lyrics-and-covers");
  await expect(page.getByText("Your media server doesn't say which songs have lyrics")).toBeVisible();
  await page.getByRole("radio", { name: /^No cover/ }).click();
  await expect(page.getByText("name a picture for every album")).toBeVisible();
  await open(page, "Open skies");
  await expect(panel(page).getByRole("link", { name: "Save picture" })).toBeVisible();
  await expect(panel(page)).not.toContainText("Jellyfin");
});

test("Explains empty lists and offers a retry when one can't load", async ({ page }) => {
  const state = await mockMissing(page, { songs: [], albums: [] });
  await page.goto("/#/library/lyrics-and-covers");
  await expect(page.getByText("Every song has lyrics")).toBeVisible();
  await page.getByRole("radio", { name: /^No cover/ }).click();
  await expect(page.getByText("Every album has a cover")).toBeVisible();
  state.fail = "Your media server didn't answer. Try again in a moment.";
  await page.reload();
  await expect(page.getByText("The list is unavailable")).toBeVisible();
  state.fail = undefined;
  await page.getByRole("button", { name: "Try again" }).click();
  await expect(page.getByText("Every song has lyrics")).toBeVisible();
});

test("Listeners don't get the page", async ({ page }) => {
  const state = await mockMissing(page, { admin: false });
  await page.goto("/#/library/playlists");
  await expect(page.getByRole("tab", { name: "Playlists", exact: true })).toBeVisible();
  await expect(page.getByRole("tab", { name: "Lyrics and covers" })).toHaveCount(0);
  await page.goto("/#/library/lyrics-and-covers");
  await expect(songTable(page)).toHaveCount(0);
  expect(state.lists).toEqual([]);
});

const shots = "test-results/shots-ui-lyrics-and-covers";
for (const width of [1440, 1024, 390])
  for (const theme of ["light", "dark"] as const)
    test(`Saves that ended differently fit at ${width}px in ${theme}`, async ({ page }) => {
      await page.setViewportSize({ width, height: 900 });
      await page.emulateMedia({ colorScheme: theme, reducedMotion: "reduce" });
      const state = await mockMissing(page, {
        suggestions: { ...suggestions(), [songId(3)]: found(), [songId(4)]: found({ saveProblem: "read-only" }) },
        jobs: {
          [songId(1)]: ["Failed:lyrics_file_server_unavailable"],
          [songId(2)]: ["Failed:lyrics_file_read_only"],
          [songId(3)]: ["Succeeded:lyrics_file_has_lyrics"],
        },
      });
      await page.goto("/#/library/lyrics-and-covers");
      await page.getByRole("button", { name: "Find suggestions" }).click();
      await expect(page.getByText("Found lyrics for 5 of 5 songs.")).toBeVisible();
      await page.getByRole("button", { name: "Dismiss notification" }).click();
      for (const index of [1, 3])
        state.suggestions[songId(index)] = found({
          sourceId: "file",
          source: "The song's own file",
          revision: "rev-2",
        });
      state.suggestions[songId(2)] = found({ saveProblem: "read-only" });
      for (const name of ["Blue morning", "Hold the line longer", "Interlude"])
        await page.getByRole("checkbox", { name: `Select ${name}` }).click();
      await page.getByRole("button", { name: "Approve 3 selected" }).click();
      await expect(songRow(page, "Hold the line longer")).toContainText("Can't write in its folder", {
        timeout: 15_000,
      });
      await expect(songRow(page, "Interlude")).toContainText("The song's own file");
      await expectNoEscapedText(page);
      await page.evaluate(() => scrollTo(0, 0));
      await page.screenshot({ path: `${shots}/save-results-${width}-${theme}.png` });
      await page.getByRole("button", { name: "Dismiss notification" }).click();
      await open(page, songs()[3].title);
      await expect(panel(page).getByText("Allstarr can't write in this song's folder")).toBeVisible();
      await expectNoEscapedText(page);
      await page.screenshot({ path: `${shots}/read-only-panel-${width}-${theme}.png` });
    });
for (const width of [1920, 1440, 1280, 1024, 768])
  for (const theme of ["light", "dark"] as const)
    test(`Lyrics and covers fit at ${width}px in ${theme}`, async ({ page }) => {
      await page.setViewportSize({ width, height: 900 });
      await page.emulateMedia({ colorScheme: theme, reducedMotion: "reduce" });
      await mockMissing(page, { notRead: 3 });
      await page.goto("/#/library/lyrics-and-covers");
      await page.getByRole("button", { name: "Find suggestions" }).click();
      await expect(songRow(page, "Paper boats")).toContainText("The song's own file");
      await expect(page.getByRole("button", { name: "Stop" })).toHaveCount(0);
      await page.getByRole("checkbox", { name: "Select Blue morning" }).click();
      await page.getByRole("button", { name: "Dismiss notification" }).click();
      await expectNoEscapedText(page);
      await page.screenshot({ path: `${shots}/songs-${width}-${theme}.png` });
      await open(page, "Blue morning");
      await expect(panel(page).getByLabel("Suggested lyrics")).toBeVisible();
      await expectNoEscapedText(page);
      await page.screenshot({ path: `${shots}/song-panel-${width}-${theme}.png` });
      await panel(page).getByRole("button", { name: "Close" }).click();
      await page.getByRole("radio", { name: /^No cover/ }).click();
      await open(page, "Open skies");
      await expect(panel(page).getByRole("img", { name: "Suggested cover for Open skies" })).toBeVisible();
      await expectNoEscapedText(page);
      await page.screenshot({ path: `${shots}/cover-panel-${width}-${theme}.png` });
    });

for (const theme of ["light", "dark"] as const)
  test(`Lyrics and covers fit a phone in ${theme}`, async ({ page }) => {
    await page.setViewportSize({ width: 390, height: 844 });
    await page.emulateMedia({ colorScheme: theme, reducedMotion: "reduce" });
    await mockMissing(page, { notRead: 3 });
    await page.goto("/#/library/lyrics-and-covers");
    await page.getByRole("button", { name: "Find suggestions" }).click();
    await expect(songRow(page, "Paper boats")).toContainText("The song's own file");
    await page.getByRole("button", { name: "Dismiss notification" }).click();
    await expectContainedMobileGeometry(page);
    // The song keeps nearly all the room, with what was found under its title.
    const cells = await songRow(page, "Blue morning")
      .getByRole("cell")
      .evaluateAll(all => all.map(cell => cell.getBoundingClientRect().width).filter(width => width > 0));
    expect(cells).toHaveLength(2);
    expect(cells[1]).toBeGreaterThan(280);
    await expect(
      songRow(page, "Blue morning").getByText("LRCLIB · Line timed").filter({ visible: true }),
    ).toBeVisible();
    await page.evaluate(() => scrollTo(0, 0));
    await page.screenshot({ path: `${shots}/songs-390-${theme}.png`, fullPage: true });
    await open(page, "Blue morning");
    await expect(panel(page).getByRole("button", { name: "Approve these lyrics" })).toBeInViewport();
    await page.screenshot({ path: `${shots}/song-panel-390-${theme}.png` });
    await panel(page).getByRole("button", { name: "Close" }).click();
    await page.getByRole("radio", { name: /^No cover/ }).click();
    await expect(albumTable(page)).toBeVisible();
    await expectContainedMobileGeometry(page);
    await open(page, "Open skies");
    await expect(panel(page).getByRole("img", { name: "Suggested cover for Open skies" })).toBeVisible();
    await expect(panel(page).getByRole("link", { name: "Save picture" })).toBeInViewport();
    await page.screenshot({ path: `${shots}/cover-panel-390-${theme}.png` });
  });
