import { describe, expect, it } from "vitest";
import type { CoverSuggestion, LyricsSuggestion } from "./library-lyrics-and-covers";
import { lyricsAndCovers } from "./library-lyrics-and-covers";
import {
  canApprove,
  coverSize,
  coverState,
  lyricsState,
  needsLookup,
  readableLyrics,
  savedMessage,
  saveOutcome,
  songSubtitle,
} from "./library-lyrics-and-covers-presentation";

const lyrics = (values: Partial<LyricsSuggestion> = {}): LyricsSuggestion => ({
  state: "found",
  sourceId: "lrclib",
  source: "LRCLIB",
  timing: "line",
  lyrics: "[00:01.00]First line",
  revision: "r1",
  canSave: true,
  saveProblem: null,
  ...values,
});
const cover = (values: Partial<CoverSuggestion> = {}): CoverSuggestion => ({
  state: "found",
  source: "Deezer",
  title: "Open skies",
  artist: "North",
  width: 1000,
  height: 1000,
  bytes: 86_016,
  fileName: "cover.jpg",
  revision: "r1",
  ...values,
});

describe("rows without lyrics or a cover", () => {
  it("says what was found, and stays silent until somebody asked", () => {
    expect(lyricsState(null)).toBeNull();
    expect(lyricsState(lyrics())).toEqual({ tone: "ok", label: "Found", detail: "LRCLIB · Line timed" });
    expect(lyricsState(lyrics({ timing: "word" }))?.detail).toBe("LRCLIB · Word timed");
    expect(lyricsState(lyrics({ timing: "plain" }))?.detail).toBe("LRCLIB · Not timed");
    expect(lyricsState(lyrics({ canSave: false }))).toMatchObject({ tone: "warn", detail: "LRCLIB · Can't be saved" });
    expect(lyricsState(lyrics({ state: "none" }))?.label).toBe("Nothing found");
    expect(lyricsState(lyrics({ state: "instrumental" }))?.label).toBe("Instrumental");
    expect(lyricsState(lyrics({ state: "pending" }))?.label).toBe("No answer yet");
    expect(coverState(cover())?.detail).toBe("Deezer · 1000 × 1000");
    expect(coverState(cover({ state: "none" }))?.label).toBe("Nothing found");
  });

  it("puts what is happening now before what was found", () => {
    expect(lyricsState(lyrics(), "saving")?.label).toBe("Saving…");
    expect(lyricsState(lyrics(), "unchanged")).toMatchObject({ label: "Not saved", detail: "File unchanged" });
    expect(lyricsState(lyrics(), "read-only")).toMatchObject({
      label: "Not saved",
      detail: "Can't write in its folder",
    });
    expect(lyricsState(lyrics(), "failed")).toMatchObject({ label: "Not saved", detail: "" });
    // The file did get them, so this one isn't "Not saved".
    expect(lyricsState(lyrics(), "file-only")).toEqual({
      tone: "warn",
      label: "In the file only",
      detail: "Not in your media server",
    });
    expect(lyricsState(null, "looking")?.label).toBe("Looking…");
    expect(coverState(null, "looking")?.label).toBe("Looking…");
  });

  it("lets only a suggestion that can be written be approved, and not twice at once", () => {
    expect(canApprove(lyrics())).toBe(true);
    expect(canApprove(lyrics(), "failed")).toBe(true);
    expect(canApprove(lyrics(), "file-only")).toBe(true);
    expect(canApprove(lyrics(), "saving")).toBe(false);
    expect(canApprove(lyrics({ canSave: false }))).toBe(false);
    expect(canApprove(lyrics({ state: "none" }))).toBe(false);
    expect(canApprove(null)).toBe(false);
  });

  it("asks again only where nobody has an answer yet", () => {
    expect([null, lyrics({ state: "pending" }), lyrics({ state: "none" }), lyrics()].map(needsLookup)).toEqual([
      true,
      true,
      false,
      false,
    ]);
  });

  it("names the artist, album and picture size it knows", () => {
    expect(songSubtitle({ artist: "North", album: "Open skies" })).toBe("North · Open skies");
    expect(songSubtitle({ artist: "", album: null })).toBe("Unknown artist");
    expect(coverSize(cover())).toBe("1000 × 1000 · 84 KB");
    expect(coverSize(cover({ width: null, height: null, bytes: null }))).toBe("");
  });

  it("shows word-timed lyrics as lines to read", () => {
    expect(readableLyrics("[00:01.00]<00:01.00>Two <00:01.40>words\n[00:04.00]Next line")).toBe(
      "[00:01.00]Two words\n[00:04.00]Next line",
    );
    expect(readableLyrics("I <3 you\n\nTwice")).toBe("I <3 you\n\nTwice");
  });
});

describe("saving lyrics", () => {
  const all = (outcome: Parameters<typeof savedMessage>[0][number]["outcome"], ...titles: string[]) =>
    titles.map(title => ({ title, outcome }));

  it("says what was saved and what wasn't", () => {
    expect(savedMessage(all("saved", "Blue morning"))).toEqual({
      kind: "success",
      message: "Saved lyrics for “Blue morning”.",
    });
    expect(savedMessage([...all("unchanged", "Afterglow"), ...all("saved", "a", "b")])).toEqual({
      kind: "error",
      message: "Saved lyrics for 2 songs. Lyrics for “Afterglow” couldn't be saved. The file is unchanged.",
    });
    expect(savedMessage(all("unchanged", "a", "b")).message).toBe(
      "Lyrics for 2 songs couldn't be saved. The files are unchanged.",
    );
    expect(savedMessage(all("waiting", "Blue morning"))).toEqual({
      kind: "info",
      message: "Lyrics for “Blue morning” are still waiting to be saved. Refresh in a while.",
    });
  });

  it("says why a song kept what it had", () => {
    expect(savedMessage(all("own", "Blue morning"))).toEqual({
      kind: "info",
      message: "“Blue morning” has its own lyrics now, so nothing was saved.",
    });
    expect(savedMessage(all("own", "a", "b")).message).toBe("2 songs have their own lyrics now, so nothing was saved.");
    expect(savedMessage(all("read-only", "Blue morning"))).toEqual({
      kind: "error",
      message: "Lyrics for “Blue morning” couldn't be saved. Allstarr isn't allowed to write in the song's folder.",
    });
  });

  it("calls a file unchanged only when that is certain", () => {
    expect(saveOutcome(true, null)).toBe("saved");
    expect(saveOutcome(true, "lyrics_file_has_lyrics")).toBe("own");
    expect(saveOutcome(false, "lyrics_file_write_failed")).toBe("unchanged");
    expect(saveOutcome(false, "lyrics_file_server_away")).toBe("unchanged");
    expect(saveOutcome(false, "lyrics_file_read_only")).toBe("read-only");
    expect(saveOutcome(false, "lyrics_file_server_unavailable")).toBe("file-only");
    expect(saveOutcome(false, "worker_interrupted_repeatedly")).toBe("failed");
    expect(saveOutcome(false, null)).toBe("failed");
    for (const outcome of ["file-only", "failed"] as const)
      expect(savedMessage(all(outcome, "Blue morning")).message).not.toContain("unchanged");
    expect(savedMessage(all("file-only", "Blue morning")).message).toBe(
      "The lyrics for “Blue morning” are in the song's file, but your media server didn't take them. Approve them again to try once more.",
    );
    expect(savedMessage(all("file-only", "a", "b")).message).toContain("are in the songs' files, but");
  });

  it("addresses a suggested cover by the version that was shown", () => {
    expect(lyricsAndCovers.coverUrl("a/b", "r1")).toBe(
      "/api/admin/library/lyrics-and-covers/albums/a%2Fb/suggestion/image?v=r1",
    );
    expect(lyricsAndCovers.coverUrl("a", "r1", true)).toContain("download=true");
  });
});
