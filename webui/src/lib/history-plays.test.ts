import { describe, expect, it } from "vitest";
import type { HistoryPlay } from "./api";
import { fromLocalInput, groupPlaysByDay, intakeAddress, placePlay, playDraft, playEdit, playSourceLabel, toLocalInput } from "./history-plays";

const play = (id: string, playedAt: string, extra: Partial<HistoryPlay> = {}): HistoryPlay =>
  ({ id, title: "Song", artist: "Artist", album: "Album", playedAt, source: "protocol", matched: true, ...extra });

describe("history plays", () => {
  it("names each source in plain words", () => {
    expect(playSourceLabel("protocol")).toBe("Played here");
    expect(playSourceLabel("import")).toBe("Imported");
    expect(playSourceLabel("listenbrainz-api")).toBe("Listening app");
    expect(playSourceLabel("something-new")).toBe("Other");
  });

  it("groups newest-first plays under one heading per local day", () => {
    const now = new Date(2026, 11, 13, 20, 0);
    const days = groupPlaysByDay([
      play("a", new Date(2026, 11, 13, 18, 0).toISOString()),
      play("b", new Date(2026, 11, 13, 9, 0).toISOString()),
      play("c", new Date(2026, 11, 12, 23, 0).toISOString()),
    ], now);
    expect(days.map(day => [day.label, day.plays.map(item => item.id)])).toEqual([["Today", ["a", "b"]], ["Yesterday", ["c"]]]);
  });

  it("round-trips a time through the date and time field in local time", () => {
    const instant = new Date(2026, 4, 2, 7, 5).toISOString();
    expect(toLocalInput(instant)).toBe("2026-05-02T07:05");
    expect(fromLocalInput("2026-05-02T07:05")).toBe(instant);
    expect(fromLocalInput("2026-02-30T07:05")).toBeNull();
    expect(fromLocalInput("")).toBeNull();
    expect(toLocalInput("not a time")).toBe("");
  });

  it("sends only what changed, and nothing when nothing did", () => {
    const original = play("a", new Date(2026, 4, 2, 7, 5).toISOString());
    const now = new Date(2026, 11, 13);
    expect(playEdit(original, playDraft(original), now)).toEqual({});
    expect(playEdit(original, { ...playDraft(original), title: "  Other song " }, now)).toEqual({ edit: { title: "Other song" } });
    expect(playEdit(original, { ...playDraft(original), album: "" }, now)).toEqual({ edit: { album: "" } });
    expect(playEdit(original, { ...playDraft(original), playedAt: "2026-05-01T22:30" }, now))
      .toEqual({ edit: { playedAt: new Date(2026, 4, 1, 22, 30).toISOString() } });
  });

  it("refuses an empty title or artist, a future time and an unreadable time", () => {
    const original = play("a", new Date(2026, 4, 2, 7, 5).toISOString());
    const now = new Date(2026, 11, 13, 12, 0);
    expect(playEdit(original, { ...playDraft(original), title: " " }, now).error).toBe("Enter the song's title.");
    expect(playEdit(original, { ...playDraft(original), artist: "" }, now).error).toBe("Enter the artist.");
    expect(playEdit(original, { ...playDraft(original), playedAt: "2026-12-14T12:00" }, now).error).toBe("A play can't be in the future.");
    expect(playEdit(original, { ...playDraft(original), playedAt: "1999-12-31T12:00" }, now).error).toBe("Plays before 2000 can't be saved.");
    expect(playEdit(original, { ...playDraft(original), playedAt: "soon" }, now).error).toBe("Enter the date and time it was played.");
  });

  it("keeps a missing title as an untouched field rather than an edit", () => {
    const original = play("a", "2026-05-02T07:05:00Z", { title: null, album: null });
    expect(playEdit(original, playDraft(original))).toEqual({});
  });

  it("moves an edited play to its new place, or out of a partly loaded list", () => {
    const list = [play("a", "2026-12-13T10:00:00Z"), play("b", "2026-12-12T10:00:00Z"), play("c", "2026-12-11T10:00:00Z")];
    const cursor = "2026-12-11T10:00:00Z";
    expect(placePlay(list, { ...list[0], playedAt: "2026-12-11T12:00:00Z" }, cursor).map(item => item.id)).toEqual(["b", "a", "c"]);
    expect(placePlay(list, { ...list[0], playedAt: "2026-12-01T12:00:00Z" }, cursor).map(item => item.id)).toEqual(["b", "c"]);
    expect(placePlay(list, { ...list[0], playedAt: "2026-12-01T12:00:00Z" }, null).map(item => item.id)).toEqual(["b", "c", "a"]);
    expect(placePlay(list, { ...list[1], title: "Fixed" }, cursor).map(item => item.title)).toEqual(["Song", "Fixed", "Song"]);
    // The oldest loaded play keeps its place when only its song changes.
    expect(placePlay(list, { ...list[2], title: "Fixed" }, cursor).map(item => item.title)).toEqual(["Song", "Song", "Fixed"]);
  });

  it("builds the intake address on the music-client address", () => {
    expect(intakeAddress("https://music.example.com/")).toBe("https://music.example.com/allstarr/listenbrainz");
    expect(intakeAddress("https://music.example.com/jf")).toBe("https://music.example.com/jf/allstarr/listenbrainz");
    expect(intakeAddress(null)).toBeNull();
  });
});
