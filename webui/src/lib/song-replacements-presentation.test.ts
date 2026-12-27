import { describe, expect, it } from "vitest";
import type { MatchTarget } from "./api";
import type { ReplacementFile } from "./song-replacements";
import {
  comparisonRows,
  currentLine,
  lineParts,
  orderVersions,
  replaceHref,
  replacementChip,
  sameRecordingNote,
  soundLabel,
  soundWarning,
  versionNotes,
} from "./song-replacements-presentation";

const song = {
  title: "Paper Lanterns",
  artist: "Mara Quill",
  album: "Harbour Lights",
  isrc: "QZAAA2600001",
  durationMilliseconds: 187_000,
};
const found = (values: Partial<MatchTarget>): MatchTarget => ({
  id: "1",
  externalId: "1",
  externalProvider: "deezer",
  title: "Paper Lanterns",
  artist: "Mara Quill",
  album: "Harbour Lights",
  durationMilliseconds: 187_000,
  ...values,
});
const file = (values: Partial<ReplacementFile> = {}): ReplacementFile => ({
  format: "flac",
  codec: "flac",
  bitDepth: 16,
  sampleRate: 44_100,
  bitrate: null,
  durationSeconds: 187,
  size: 20_000_000,
  isrc: "QZAAA2600001",
  rating: null,
  hasLyrics: true,
  check: null,
  ...values,
});

describe("the versions offered", () => {
  const clean = found({ externalId: "clean", isrc: "QZAAA2600001", isExplicit: false, routingPriority: 0 }),
    explicit = found({ externalId: "explicit", isrc: "QZAAA2600002", isExplicit: true, routingPriority: 1 }),
    unknown = found({ externalId: "unknown", isExplicit: null, routingPriority: 0 }),
    cover = found({ externalId: "cover", artist: "Somebody Else", isExplicit: true, routingPriority: 0 }),
    live = found({
      externalId: "live",
      title: "Paper Lanterns (Live)",
      album: "On Stage",
      durationMilliseconds: 241_000,
      routingPriority: 0,
    });
  const ids = (reason: "clean" | "version" | "damaged") =>
    orderVersions(song, [cover, clean, live, unknown, explicit], reason).map(item => item.externalId);

  it("puts the explicit one by the same artist first when the file is the clean one", () => {
    expect(ids("clean")[0]).toBe("explicit");
    expect(ids("clean").indexOf("cover")).toBeGreaterThan(ids("clean").indexOf("unknown"));
  });
  it("puts the same recording first for a damaged file, and last of the artist's for another version", () => {
    expect(ids("damaged")[0]).toBe("clean");
    expect(ids("version").indexOf("clean")).toBeGreaterThan(ids("version").indexOf("explicit"));
  });
  it("leaves out songs of the library", () => {
    expect(orderVersions(song, [found({ externalProvider: null })], "version")).toEqual([]);
  });
  it("says how a version differs", () => {
    expect(versionNotes(song, clean)).toBe("Same recording as yours · 3:07");
    expect(versionNotes(song, live)).toBe("4:01, 54 s longer");
    expect(versionNotes(song, found({ durationMilliseconds: null }))).toBe("");
  });
});

describe("the two files", () => {
  it("are compared side by side", () => {
    const rows = comparisonRows({ old: file(), new: file({ rating: "explicit", isrc: null, hasLyrics: false }) });
    expect(rows.map(row => [row.label, ...row.values])).toEqual([
      ["Version", "Not marked", "Explicit"],
      ["Sound", "FLAC · 16-bit · 44.1 kHz", "FLAC · 16-bit · 44.1 kHz"],
      ["Length", "3:07", "3:07"],
      ["Size", "19.1 MB", "19.1 MB"],
      ["Lyrics", "In the file", "None"],
      ["ISRC", "QZAAA2600001", "None"],
    ]);
    expect(comparisonRows({ old: file(), new: null })[0].values).toEqual(["Not marked", "—"]);
  });
  it("give a bitrate only where it tells something", () => {
    expect(soundLabel(file({ format: "mp3", codec: "mp3", bitDepth: null, bitrate: 320 }))).toBe(
      "MP3 · 44.1 kHz · 320 kbps",
    );
    expect(soundLabel(file({ format: "mp3", codec: "mp3", bitDepth: null, bitrate: 320_000 }))).toBe(
      "MP3 · 44.1 kHz · 320 kbps",
    );
  });
  it("warn about a file that isn't what it says", () => {
    expect(soundWarning("lossy-transcode-suspected")).toContain("isn't truly lossless");
    expect(soundWarning("genuine")).toBe("");
    expect(soundWarning(null)).toBe("");
  });
  it("say when a clean version and the new one are the same recording", () => {
    const files = (reason: "clean" | "version" | "damaged", old: string | null, fresh: string | null) =>
      sameRecordingNote({ reason, old: file({ isrc: old }), new: file({ isrc: fresh }) });
    expect(files("clean", "QZAAA2600001", "QZAAA2600001")).toContain("may be this version already");
    expect(files("clean", "QZAAA2600001", "QZAAA2600002")).toBe("");
    expect(files("clean", null, null)).toBe("");
    expect(files("damaged", "QZAAA2600001", "QZAAA2600001")).toBe("");
  });
});

it("says where a replacement stands", () => {
  const chip = (state: "ready" | "replaced" | "preparing", canRetry = false, oldDeletedAt: string | null = null) =>
    replacementChip({ state, canRetry, oldDeletedAt }).label;
  expect([
    chip("ready"),
    chip("preparing", true),
    chip("replaced"),
    chip("replaced", false, "2026-12-27T12:00:00Z"),
  ]).toEqual(["Ready to compare", "Stopped", "Replaced, old file kept", "Replaced"]);
});

it("links to the page with the song picked", () => {
  expect(replaceHref({ id: "t1", title: "Paper & Lanterns", artist: "Mara Quill" }, "damaged")).toBe(
    "#/library/replace?find=Paper+%26+Lanterns+Mara+Quill&track=t1&reason=damaged",
  );
});

describe("lyrics that follow", () => {
  const lines = [
    { startMilliseconds: 1_000, text: "Paper lanterns" },
    { startMilliseconds: 4_000, text: "" },
    { startMilliseconds: 6_000, text: "Over the water" },
  ];
  it("know the line being sung", () => {
    expect([0, 1_000, 3_999, 4_000, 90_000].map(at => currentLine(lines, at))).toEqual([-1, 0, 0, 1, 2]);
  });
  it("cut a line into its words without losing a letter", () => {
    const parts = lineParts({
      startMilliseconds: 1_000,
      text: "Paper lanterns!",
      cues: [
        { position: 0, endPosition: 5, startMilliseconds: 1_000, endMilliseconds: null },
        { position: 6, endPosition: 14, startMilliseconds: 1_600, endMilliseconds: 2_000 },
        // A word that overlaps the one before, or runs past the line, is left as plain text.
        { position: 10, endPosition: 99, startMilliseconds: 2_100, endMilliseconds: null },
      ],
    });
    expect(parts).toEqual([
      { text: "Paper", start: 1_000 },
      { text: " ", start: null },
      { text: "lanterns", start: 1_600 },
      { text: "!", start: null },
    ]);
    expect(lineParts({ startMilliseconds: 0, text: "No words timed" })).toEqual([
      { text: "No words timed", start: null },
    ]);
  });
});
