import { describe, expect, it } from "vitest";
import type { PlaylistLink } from "./api";
import { chartFollowed, chartService, filterCharts } from "./playlist-charts";

const chart = (id: string, name: string) => ({ id, providerId: "charts", name, trackCount: 100 });

describe("playlist charts", () => {
  it("knows each chart's service from its id", () => {
    expect(chartService("apple:us")).toEqual({ id: "applemusic", label: "Apple Music" });
    expect(chartService("deezer-genre:0")).toEqual({ id: "deezer", label: "Deezer" });
    expect(chartService("deezer:3155776842")).toEqual({ id: "deezer", label: "Deezer" });
  });

  it("filters charts by every typed word", () => {
    const items = [
      chart("deezer-genre:0", "Deezer Top 100"),
      chart("deezer:1", "Deezer Top France"),
      chart("apple:fr", "Apple Music Top Songs (FR)"),
    ];
    expect(filterCharts(items, "").map(item => item.id)).toEqual(["deezer-genre:0", "deezer:1", "apple:fr"]);
    expect(filterCharts(items, "  top   FRANCE ").map(item => item.id)).toEqual(["deezer:1"]);
    expect(filterCharts(items, "fr").map(item => item.id)).toEqual(["deezer:1", "apple:fr"]);
  });

  it("marks a chart already followed only by an enabled charts link", () => {
    const links = [
      { enabled: true, sourceProviderId: "charts", sourcePlaylistId: "apple:us" },
      { enabled: false, sourceProviderId: "charts", sourcePlaylistId: "apple:gb" },
      { enabled: true, sourceProviderId: "deezer", sourcePlaylistId: "deezer-genre:0" },
    ] as PlaylistLink[];
    expect(chartFollowed(links, "apple:us")).toBe(true);
    expect(chartFollowed(links, "apple:gb")).toBe(false);
    expect(chartFollowed(links, "deezer-genre:0")).toBe(false);
  });
});
