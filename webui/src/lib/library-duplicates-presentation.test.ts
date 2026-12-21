import { describe, expect, it } from "vitest";
import type { DuplicateCopy, DuplicateGroup, QuarantineEntry } from "./library-duplicates";
import {
  copyAction,
  copyFacts,
  copySummary,
  duplicateEvidence,
  fileName,
  filterCounts,
  filterGroups,
  groupChip,
  groupPlan,
  groupSubtitle,
  heldEntries,
  heldState,
  heldSubtitle,
  heldWhen,
  quarantineOutcome,
  quarantinePlan,
  statusItems,
} from "./library-duplicates-presentation";

const copy = (values: Partial<DuplicateCopy> = {}): DuplicateCopy => ({
  libraryTrackId: "t1",
  backendItemId: "b1",
  backendLibraryId: "music",
  filePath: "/music/North/Open skies/01 Blue morning.flac",
  title: "Blue morning",
  artist: "North",
  album: "Open skies",
  durationMilliseconds: 215_000,
  format: "flac",
  placedByAllstarr: false,
  playlistUses: 0,
  chosen: false,
  action: "keep",
  reason: "Kept: the best format, on its album.",
  ...values,
});
const group = (copies: DuplicateCopy[], values: Partial<DuplicateGroup> = {}): DuplicateGroup => ({
  key: "k1",
  title: "Blue morning",
  artist: "North",
  evidence: ["isrc", "tags"],
  copies,
  ...values,
});
const kept = copy();
const movable = copy({
  libraryTrackId: "t2",
  filePath: "/music/North/Blue morning/Blue morning.m4a",
  format: "m4a",
  placedByAllstarr: true,
  action: "quarantine",
  reason: "Allstarr added this copy.",
});
const manual = copy({
  libraryTrackId: "t3",
  filePath: "/music/Singles/Blue morning.mp3",
  format: "mp3",
  action: "manual",
  reason: "Delete it yourself.",
});
const held = (values: Partial<QuarantineEntry> = {}): QuarantineEntry => ({
  id: "h1",
  title: "Blue morning",
  artist: "North",
  album: "Open skies",
  originalPath: "/music/North/Blue morning/Blue morning.m4a",
  backendItemId: "b2",
  keptBackendItemId: "b1",
  quarantinedAt: "2026-12-12T10:00:00Z",
  restoredAt: null,
  ...values,
});

describe("duplicate presentation", () => {
  it("names the evidence in plain words and skips reasons it doesn't know", () => {
    expect(duplicateEvidence(group([kept], { evidence: ["audio", "musicbrainz"] })).map(item => item.label)).toEqual([
      "Identical audio",
      "Same MusicBrainz recording",
    ]);
    expect(duplicateEvidence({ evidence: ["isrc", "fingerprint" as "isrc"] }).map(item => item.id)).toEqual(["isrc"]);
    expect(duplicateEvidence(group([kept], { evidence: ["tags"] }))[0].detail).toContain("within two seconds");
  });

  it("labels each planned action and treats an unknown one as left alone", () => {
    expect(copyAction("keep")).toEqual({ label: "Keep", tone: "ok" });
    expect(copyAction("quarantine")).toEqual({ label: "Move aside", tone: "info" });
    expect(copyAction("manual")).toEqual({ label: "For you to decide", tone: "warn" });
    expect(copyAction("delete").label).toBe("For you to decide");
  });

  it("counts what Allstarr can move and what is left for you", () => {
    expect(groupPlan(group([kept, movable, manual]))).toEqual({ movable: 1, manual: 1 });
    expect(groupChip(group([kept, movable, manual])).label).toBe("1 to move, 1 for you to decide");
    expect(groupChip(group([kept, movable, { ...movable, libraryTrackId: "t4" }])).label).toBe("2 to move aside");
    expect(groupChip(group([kept, manual]))).toEqual({ label: "Kept for you to decide", tone: "warn" });
    expect(groupSubtitle(group([kept, manual]))).toBe("North · 2 copies");
    expect(groupSubtitle(group([kept, manual], { artist: "" }))).toBe("Unknown artist · 2 copies");
  });

  it("filters groups and counts held copies still in the holding folder", () => {
    const groups = [
      group([kept, movable], { key: "a" }),
      group([kept, manual], { key: "b" }),
      group([kept, movable, manual], { key: "c" }),
    ];
    const entries = [held(), held({ id: "h2", restoredAt: "2026-12-13T09:00:00Z" })];
    expect(filterCounts(groups, entries)).toEqual({ all: 3, movable: 2, manual: 2, held: 1 });
    expect(filterGroups(groups, "movable").map(item => item.key)).toEqual(["a", "c"]);
    expect(filterGroups(groups, "manual").map(item => item.key)).toEqual(["b", "c"]);
    expect(filterGroups(groups, "all")).toHaveLength(3);
    expect(filterGroups(groups, "held")).toEqual([]);
    // Held copies lists exactly what it counts; restored copies show only under All.
    expect(heldEntries(entries, "held").map(item => item.id)).toHaveLength(filterCounts(groups, entries).held);
    expect(heldEntries(entries, "held").every(item => !item.restoredAt)).toBe(true);
    expect(heldEntries(entries, "all").map(item => item.id)).toEqual(["h2"]);
    expect(heldEntries(entries, "movable")).toEqual([]);
  });

  it("describes a copy with its path, format, length, origin and playlist uses", () => {
    const facts = Object.fromEntries(copyFacts(movable).map(item => [item.label, item.value]));
    expect(facts).toMatchObject({
      File: movable.filePath,
      Format: "M4A",
      Length: "3:35",
      Album: "Open skies",
      "Added by": "Allstarr",
      Playlists: "Not used",
    });
    expect(facts.Chosen).toBeUndefined();
    const used = Object.fromEntries(
      copyFacts(copy({ playlistUses: 3, chosen: true, album: null, durationMilliseconds: null, format: "" })).map(
        item => [item.label, item.value],
      ),
    );
    expect(used).toMatchObject({
      Playlists: "Used 3 times",
      Length: "Unknown",
      Format: "Unknown",
      "Added by": "Your library (not Allstarr)",
      Chosen: "Someone picked this copy for a match",
    });
    expect(used.Album).toBeUndefined();
    expect(copyFacts(copy({ playlistUses: 1 })).find(item => item.label === "Playlists")?.value).toBe("Used once");
    expect(copySummary(movable)).toBe("M4A · 3:35 · Added by Allstarr");
    expect(fileName("C:\\Music\\North\\Blue morning.flac")).toBe("Blue morning.flac");
  });

  it("spells out exactly what moves where before quarantining, and that it can be restored", () => {
    const plan = quarantinePlan(group([kept, movable, manual]));
    expect(plan.title).toBe("Move 1 copy of Blue morning aside?");
    expect(plan.confirmLabel).toBe("Move 1 copy aside");
    expect(plan.moves).toEqual([{ id: "t2", from: movable.filePath, to: ".allstarr-quarantine/…/Blue morning.m4a" }]);
    expect(plan.where).toContain("hidden folder at the top of the library folder Allstarr adds songs to");
    expect(plan.follows).toContain(kept.filePath);
    expect(plan.safe).toBe("Nothing is deleted. You can restore it from Held copies at any time.");
    expect(plan.untouched).toBe("1 copy from your library stays where it is. Allstarr never changes those files.");
    const two = quarantinePlan(group([kept, movable, { ...movable, libraryTrackId: "t4" }]));
    expect(two.confirmLabel).toBe("Move 2 copies aside");
    expect(two.safe).toContain("restore them");
    expect(two.untouched).toBe("");
  });

  it("reports a quarantine that moved less than planned", () => {
    expect(quarantineOutcome("Blue morning", 1, 1)).toMatchObject({ ok: true });
    expect(quarantineOutcome("Blue morning", 2, 0)).toMatchObject({
      ok: false,
      message: expect.stringContaining("Nothing was moved"),
    });
    expect(quarantineOutcome("Blue morning", 2, 1).message).toBe(
      "Moved 1 of 2 copies of Blue morning. The others changed on disk since the list was made; check again to see them.",
    );
  });

  it("shows when a copy was moved aside or restored", () => {
    expect(heldSubtitle(held())).toBe("North · Open skies");
    expect(heldSubtitle(held({ album: null, artist: "" }))).toBe("Unknown artist");
    expect(heldState(held())).toEqual({ label: "Held", tone: "info" });
    expect(heldState(held({ restoredAt: "2026-12-13T09:00:00Z" })).label).toBe("Restored");
    expect(heldWhen(held(), { locale: "en-US", timeZone: "UTC" })).toBe("Moved aside Dec 12, 10:00 AM");
    expect(heldWhen(held({ restoredAt: "2026-12-13T09:05:00Z" }), { locale: "en-US", timeZone: "UTC" })).toBe(
      "Restored Dec 13, 9:05 AM",
    );
  });

  it("counts copies once and leaves songs and held copies to the filter chips", () => {
    expect(statusItems({ groups: 2, canQuarantine: 1, leftForYou: 3 }).map(item => item.label)).toEqual([
      "1 copy Allstarr can move aside",
      "3 copies kept for you to decide",
    ]);
    expect(statusItems({ groups: 0, canQuarantine: 0, leftForYou: 0 }).map(item => item.label)).toEqual([
      "No songs with more than one copy right now",
    ]);
  });
});
