import { describe, expect, it } from "vitest";
import {
  filterPlaylistRows,
  foldedPlaylistRows,
  seasonalSummary,
  tastePlaylistRows,
  togetherStatus,
} from "./mix-rules";

describe("playlists that count toward taste", () => {
  const playlists = [
    { id: "b", name: "bedtime", trackCount: 12, writable: true },
    { id: "a", name: "Party mix", trackCount: null, writable: true },
    { id: "c", name: "Kids songs", trackCount: 40, writable: false },
  ];
  it("lists each playlist once by name, with its left-out state", () => {
    const rows = tastePlaylistRows([{ id: "c", name: "Kids songs", songs: 38 }], playlists);
    expect(rows).toEqual([
      { id: "b", name: "bedtime", songs: 12, counted: true },
      { id: "c", name: "Kids songs", songs: 38, counted: false },
      { id: "a", name: "Party mix", songs: null, counted: true },
    ]);
  });
  it("folds the list but keeps left-out and just-changed playlists in sight", () => {
    const rows = Array.from({ length: 9 }, (_, index) => ({
      id: `p${index}`,
      name: `P${index}`,
      songs: 1,
      counted: index !== 7,
    }));
    expect(foldedPlaylistRows(rows, new Set(["p8"]), 3).map(row => row.id)).toEqual(["p0", "p1", "p2", "p7", "p8"]);
  });
  it("keeps a left-out playlist the media server no longer lists", () => {
    expect(tastePlaylistRows([{ id: "gone", name: "Old sleep", songs: 5 }], []).map(row => row.id)).toEqual(["gone"]);
  });
  it("filters by name without minding case", () => {
    const rows = tastePlaylistRows([], playlists);
    expect(filterPlaylistRows(rows, "  PARTY ").map(row => row.id)).toEqual(["a"]);
    expect(filterPlaylistRows(rows, "")).toHaveLength(3);
  });
});

describe("together mixes", () => {
  const listener = (youShare: boolean, theyShare: boolean) => ({ id: "x", name: "Rowan", youShare, theyShare });
  it("says where a shared mix stands", () => {
    expect(togetherStatus(listener(true, true))).toBe("You both agreed. Your mix together is in For you.");
    expect(togetherStatus(listener(true, false))).toBe("Waiting for Rowan to agree.");
    expect(togetherStatus(listener(false, true))).toBe("Rowan would like a mix together.");
    expect(togetherStatus(listener(false, false))).toBe("Not shared.");
  });
});

describe("seasonal marks", () => {
  it("counts songs kept for their season and songs kept all year", () => {
    expect(seasonalSummary({})).toBe("");
    expect(seasonalSummary(undefined)).toBe("");
    expect(seasonalSummary({ a: true })).toBe("1 song plays only in season");
    expect(seasonalSummary({ a: true, b: true, c: false })).toBe("2 songs play only in season · 1 song plays all year");
  });
});
