import { describe, expect, it } from "vitest";
import type { DamagedFile } from "./library-damaged-files";
import {
  allBreaks,
  breakSummary,
  checkedMessage,
  checkOutcome,
  damagedSubtitle,
  filterDamaged,
  rangeLabel,
  sortDamaged,
} from "./library-damaged-files-presentation";

const file = (values: Partial<DamagedFile> = {}): DamagedFile => ({
  id: "f1",
  libraryTrackId: "t1",
  title: "Blue morning",
  artist: "North",
  album: "Open skies",
  filePath: "/music/North/Open skies/01 Blue morning.flac",
  ranges: [{ startMs: 21_180, endMs: 29_910 }],
  checkedAt: "2026-12-20T10:00:00Z",
  unopened: false,
  hidden: false,
  ...values,
});

describe("damaged files wording", () => {
  it("says where a file breaks, and never the same time twice", () => {
    expect(rangeLabel({ startMs: 21_180, endMs: 29_910 })).toBe("0:21 to 0:30");
    expect(rangeLabel({ startMs: 21_180, endMs: 21_400 })).toBe("0:21 to 0:22");
    expect(rangeLabel({ startMs: 21_000, endMs: 21_000 })).toBe("0:21");
  });

  it("names the first break and counts the rest", () => {
    const three = [
      { startMs: 8_000, endMs: 11_000 },
      { startMs: 60_000, endMs: 61_000 },
      { startMs: 3_600_000, endMs: 3_605_000 },
    ];
    expect(breakSummary(file({ ranges: three.slice(0, 1) }))).toEqual({ first: "0:08 to 0:11", more: "" });
    expect(breakSummary(file({ ranges: three.slice(0, 2) })).more).toBe("and 1 more place");
    expect(breakSummary(file({ ranges: three })).more).toBe("and 2 more places");
    expect(breakSummary(file({ ranges: [] }))).toEqual({ first: "Unknown", more: "" });
    expect(allBreaks(three)).toBe("0:08 to 0:11, 1:00 to 1:01, 1:00:00 to 1:00:05");
  });

  it("names the artist and album it knows", () => {
    expect(damagedSubtitle(file())).toBe("North · Open skies");
    expect(damagedSubtitle(file({ artist: "", album: null }))).toBe("Unknown artist");
  });
});

describe("damaged files list", () => {
  const files = [
    file({ id: "b", title: "Track 10", checkedAt: "2026-12-20T10:00:00Z" }),
    file({ id: "a", title: "track 2", checkedAt: "2026-12-21T10:00:00Z", hidden: true }),
    file({ id: "c", title: "Afterglow", checkedAt: "2026-12-19T10:00:00Z" }),
  ];

  it("keeps hidden files apart", () => {
    expect(filterDamaged(files, "shown").map(item => item.id)).toEqual(["b", "c"]);
    expect(filterDamaged(files, "hidden").map(item => item.id)).toEqual(["a"]);
  });

  it("sorts by song and by the last check, without changing the list it was given", () => {
    const ids = (key: "song" | "checked", direction: "ascending" | "descending") =>
      sortDamaged(files, { key, direction }).map(item => item.id);
    expect(ids("song", "ascending")).toEqual(["c", "a", "b"]);
    expect(ids("song", "descending")).toEqual(["b", "a", "c"]);
    expect(ids("checked", "descending")).toEqual(["a", "b", "c"]);
    expect(files.map(item => item.id)).toEqual(["b", "a", "c"]);
  });
});

describe("checking a file again", () => {
  it("follows the job until it ends", () => {
    for (const state of ["Pending", "Running", "RetryScheduled", "Deferred", "Something new", undefined])
      expect(checkOutcome(state)).toBe("waiting");
    expect(checkOutcome("Succeeded")).toBe("finished");
    expect(checkOutcome("Failed")).toBe("failed");
    expect(checkOutcome("Cancelled")).toBe("failed");
  });

  it("says what the check found", () => {
    expect(checkedMessage("Blue morning", [], "f1")).toEqual({
      ok: true,
      message: "No damage found in “Blue morning” any more.",
    });
    expect(checkedMessage("Blue morning", [file()], "f1")).toEqual({
      ok: false,
      message: "“Blue morning” still can't be read at 0:21 to 0:30.",
    });
  });

  it("says when the media server can't open a file at all", () => {
    const refused = file({ ranges: [], unopened: true });
    expect(breakSummary(refused)).toEqual({ first: "The whole file", more: "Your media server can't open it" });
    expect(checkedMessage("Blue morning", [refused], "f1").message).toBe(
      "Your media server still can't open “Blue morning”.",
    );
  });
});
