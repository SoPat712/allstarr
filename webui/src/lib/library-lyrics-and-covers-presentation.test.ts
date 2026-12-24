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
    expect(lyricsState(lyrics({ state: "pending" }))?.label).toBe("No answer yet");
    expect(coverState(cover())?.detail).toBe("Deezer · 1000 × 1000");
    expect(coverState(cover({ state: "none" }))?.label).toBe("Nothing found");
  });

  it("puts what is happening now before what was found", () => {
    expect(lyricsState(lyrics(), "saving")?.label).toBe("Saving…");
    expect(lyricsState(lyrics(), "failed")).toMatchObject({ label: "Not saved", detail: "File unchanged" });
    expect(lyricsState(null, "looking")?.label).toBe("Looking…");
    expect(coverState(null, "looking")?.label).toBe("Looking…");
  });

  it("lets only a suggestion that can be written be approved, and not twice at once", () => {
    expect(canApprove(lyrics())).toBe(true);
    expect(canApprove(lyrics(), "failed")).toBe(true);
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
  it("says what was saved and what wasn't", () => {
    expect(savedMessage(["Blue morning"], [], [])).toEqual({
      kind: "success",
      message: "Saved lyrics for “Blue morning”.",
    });
    expect(savedMessage(["a", "b"], ["Afterglow"], [])).toEqual({
      kind: "error",
      message: "Saved lyrics for 2 songs. Lyrics for “Afterglow” couldn't be saved. The file is unchanged.",
    });
    expect(savedMessage([], ["a", "b"], []).message).toBe(
      "Lyrics for 2 songs couldn't be saved. The files are unchanged.",
    );
    expect(savedMessage([], [], ["Blue morning"])).toEqual({
      kind: "info",
      message: "Lyrics for “Blue morning” are still waiting to be saved. Refresh in a while.",
    });
  });

  it("addresses a suggested cover by the version that was shown", () => {
    expect(lyricsAndCovers.coverUrl("a/b", "r1")).toBe(
      "/api/admin/library/lyrics-and-covers/albums/a%2Fb/suggestion/image?v=r1",
    );
    expect(lyricsAndCovers.coverUrl("a", "r1", true)).toContain("download=true");
  });
});
