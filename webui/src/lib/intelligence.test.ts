import { describe, expect, it } from "vitest";
import {
  formatCount,
  releaseArtistImage,
  listeningTime,
  releaseDate,
  groupByWeek,
  playlistSourceKey,
  brainzDetails,
  brainzPlaylists,
  yearStory,
} from "./intelligence";

describe("listening presentation", () => {
  it("reads generated playlist metadata and keeps the newest edition of each kind", () => {
    expect(
      brainzDetails("Creator: Listener\nCreated: 2026-10-26T12:00:00Z\nAlgorithm: weekly-jams\nSome notes"),
    ).toEqual({ kind: "weekly-jams", created: "2026-10-26T12:00:00Z" });
    expect(brainzDetails("Algorithm: invalid kind\nCreated: nonsense")).toEqual({ kind: "", created: null });
    const item = (id: string, description: string) => ({ id, name: id, providerId: "listenbrainz", description });
    expect(
      brainzPlaylists([
        item("own", ""),
        item("old", "Algorithm: weekly-jams\nCreated: 2026-10-19T12:00:00Z"),
        item("new", "Algorithm: weekly-jams\nCreated: 2026-10-26T12:00:00Z"),
      ]).map(value => value.id),
    ).toEqual(["new", "own"]);
    expect(
      brainzPlaylists([
        item("earlier", "Algorithm: weekly-jams\nCreated: 2026-10-26T06:00:00Z"),
        item("later", "Algorithm: weekly-jams\nCreated: 2026-10-26T00:00:00-07:00"),
      ])[0].id,
    ).toBe("later");
  });
  it("recognizes the default Last.fm count while keeping other selections distinct", () => {
    expect(playlistSourceKey("lastfm", "top:1month")).toBe(playlistSourceKey("lastfm", "top:1month:50"));
    expect(playlistSourceKey("lastfm", "top:1month:25")).not.toBe(playlistSourceKey("lastfm", "top:1month:50"));
    expect(playlistSourceKey("listenbrainz", "top:1month")).toBe("top:1month");
  });
  it("formats counts and estimates from full song lengths", () => {
    expect(formatCount(12345)).toBe("12,345");
    expect(formatCount(0)).toBe("0");
    expect(listeningTime(0)).toBe("0 min");
    expect(listeningTime(30000)).toBe("1 min");
    expect(listeningTime(3600000 + 120000)).toBe("1 hr 2 min");
    expect(listeningTime(25 * 3600000)).toBe("25 hr");
  });

  it("groups by Monday boundaries without treating partial dates as exact days", () => {
    const entries = [
      { date: "2026-10-26", name: "Monday" },
      { date: "2026-10-25", name: "Sunday" },
      { date: "2026-10-19", name: "Last Monday" },
      { date: "2026-10-18", name: "Older" },
      { date: "2026-10", name: "Month only" },
      { date: null, name: "Unknown" },
    ];
    const groups = groupByWeek(entries, item => item.date, new Date(2026, 9, 28, 12));
    expect(groups.map(group => [group.label, group.items.map(item => item.name)])).toEqual([
      ["This week", ["Monday"]],
      ["Last week", ["Sunday", "Last Monday"]],
      ["Earlier", ["Older", "Month only", "Unknown"]],
    ]);
    expect(groupByWeek([], item => String(item))).toEqual([]);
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
