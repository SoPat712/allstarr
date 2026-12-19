import { describe, expect, it } from "vitest";
import { ApiError } from "./api";
import { playlistExportError, playlistExportFileName } from "./playlist-export";

describe("playlist export", () => {
  it("names the file after the playlist, cleaned like the server cleans it", () => {
    expect(playlistExportFileName("Road trip", "m3u8")).toBe("Road trip.m3u8");
    expect(playlistExportFileName('Hits/2026: "best"', "csv")).toBe("Hits_2026_ _best_.csv");
    expect(playlistExportFileName("Café Sessions", "json")).toBe("Café Sessions.json");
    expect(playlistExportFileName(" ..Late\nnight.. ", "m3u8")).toBe("Late night.m3u8");
    expect(playlistExportFileName("", "csv")).toBe("playlist.csv");
    expect(playlistExportFileName("???", "csv")).toBe("___.csv");
    expect(playlistExportFileName("x".repeat(140), "json")).toBe(`${"x".repeat(100)}.json`);
  });

  it("explains a playlist that hasn't synced yet in plain words", () => {
    expect(
      playlistExportError(new ApiError(409, "Conflict", { code: "playlist_not_synced", error: "not synced" })),
    ).toBe(
      "This playlist hasn't finished its first update, so its songs aren't known yet. Export it once the update finishes.",
    );
    expect(playlistExportError(new ApiError(404, "Not Found", null))).toBe("This playlist is no longer available.");
    expect(
      playlistExportError(
        new ApiError(403, "Forbidden", { error: "This playlist is outside the authenticated scope" }),
      ),
    ).toBe("This playlist is outside the authenticated scope");
    expect(playlistExportError(null)).toBe("The playlist couldn't be exported. Try again.");
  });
});
