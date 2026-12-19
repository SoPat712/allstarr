import { describe, expect, it } from "vitest";
import { playlistFileColumns, playlistFileFormatName, playlistFileMapping } from "./playlist-files";

describe("playlist file columns", () => {
  it("offers every column for each fact and shows the guessed one", () => {
    const facts = playlistFileColumns({ columns: ["Song", "", "Record"], mapping: { title: 0, album: 2 } });
    expect(facts.map(fact => [fact.id, fact.value])).toEqual([
      ["title", "0"],
      ["artist", ""],
      ["album", "2"],
      ["duration", ""],
      ["isrc", ""],
      ["link", ""],
    ]);
    expect(facts[0].options).toEqual([
      { value: "", label: "Not in this file" },
      { value: "0", label: "Song" },
      { value: "1", label: "Column 2" },
      { value: "2", label: "Record" },
    ]);
  });

  it("moves one fact and leaves out facts with no column", () => {
    expect(playlistFileMapping({ title: 0, album: 2 }, "artist", "1")).toEqual({ title: 0, artist: 1, album: 2 });
    expect(playlistFileMapping({ title: 0, album: 2 }, "album", "")).toEqual({ title: 0 });
    expect(playlistFileMapping(null, "title", "3")).toEqual({ title: 3 });
  });

  it("names formats in plain words", () => {
    expect(playlistFileFormatName("exportify-csv")).toBe("Exportify CSV");
    expect(playlistFileFormatName("m3u")).toBe("M3U playlist");
    expect(playlistFileFormatName("text")).toBe("text file");
  });
});
