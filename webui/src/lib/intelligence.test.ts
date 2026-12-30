import { describe, expect, it } from "vitest";
import { formatCount, releaseArtistImage, listeningTime, releaseDate, yearStory } from "./intelligence";

describe("listening presentation", () => {
  it("formats counts and estimates from full song lengths", () => {
    expect(formatCount(12345)).toBe("12,345");
    expect(formatCount(0)).toBe("0");
    expect(listeningTime(0)).toBe("0 min");
    expect(listeningTime(30000)).toBe("1 min");
    expect(listeningTime(3600000 + 120000)).toBe("1 hr 2 min");
    expect(listeningTime(25 * 3600000)).toBe("25 hr");
  });

  it("uses the native picture and tag for a library follow instead of a name lookup", () => {
    const artist = { providerId: "deezer", artistId: "wrong", displayName: "FLO" };
    expect(releaseArtistImage(artist)).toBe("/api/admin/stats/art?artist=FLO");
    expect(releaseArtistImage({ ...artist, libraryArtistId: "native artist", libraryImageTag: "picture+2" })).toBe(
      "/api/admin/stats/art?artist=FLO&libraryArtistId=native+artist&tag=picture%2B2",
    );
    expect(releaseArtistImage({ ...artist, libraryArtistId: "native", libraryImageTag: null })).toBe(
      "/api/admin/stats/art?artist=FLO&libraryArtistId=native",
    );
  });

  it("keeps the precision of release dates", () => {
    expect(releaseDate("2026")).toBe("2026");
    expect(releaseDate("2026-10")).toBe("October 2026");
    expect(releaseDate("2026-10-28")).toBe("Oct 28, 2026");
    expect(releaseDate(null)).toBe("Date unavailable");
    expect(releaseDate("2026-02-31")).toBe("Date unavailable");
  });
});

describe("year story", () => {
  const first = {
    title: "Evening Light",
    artist: "The Coast",
    album: "Open Water",
    playCount: 1,
    artworkUrl: "/art.png",
  };
  it("counts the first song's plays from the top songs and names the biggest month", () => {
    const story = yearStory(
      {
        firstSong: first,
        topMonth: { key: "2025-03", plays: 312 },
        topSongs: [{ title: "evening light ", artist: "The Coast", album: null, playCount: 31 }],
      },
      "2025",
    );
    expect(story).toEqual({
      first: { ...first, playCount: 31 },
      firstLabel: "Your first song of 2025",
      month: { label: "March 2025", plays: 312 },
    });
  });
  it("keeps the first song's own count when it isn't a top song, and labels each period", () => {
    expect(yearStory({ firstSong: first, topMonth: null, topSongs: [] }, "all")).toMatchObject({
      first: { playCount: 1 },
      firstLabel: "The first song you played",
      month: null,
    });
    expect(yearStory({ firstSong: first, topSongs: [] }, "year")?.firstLabel).toBe("Your first song this year");
    expect(yearStory({ firstSong: first, topSongs: [] }, "30d")?.firstLabel).toBe("Your first song in this period");
  });
  it("leaves out an unreadable month and returns nothing when there's no story", () => {
    expect(yearStory({ firstSong: null, topMonth: { key: "2025-13", plays: 4 }, topSongs: [] }, "all")).toBeNull();
    expect(yearStory({ topSongs: [] }, "all")).toBeNull();
    expect(
      yearStory({ firstSong: null, topMonth: { key: "2025-07", plays: 9 }, topSongs: [] }, "all")?.month?.label,
    ).toBe("July 2025");
  });
});
