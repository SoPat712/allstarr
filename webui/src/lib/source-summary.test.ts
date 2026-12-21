import { describe, expect, it } from "vitest";
import type { ProviderHealth } from "./api";
import { sourceCountParts, sourceDisplayName, sourceSummary } from "./source-summary";

const check = (provider: string, health: string, reasonCode: string | null = null): ProviderHealth => ({
  provider,
  providerAccountId: null,
  providerAccountName: null,
  capability: "lyrics",
  accountScope: "public",
  supported: true,
  enabled: true,
  configuration: "configured",
  health,
  ready: health === "healthy",
  canAttempt: true,
  canTest: true,
  reasonCode,
});

describe("source summary", () => {
  it("says what the sources in use are, so a healthy new install doesn't read as half broken", () => {
    const summary = sourceSummary(
      [
        { id: "lrclib", name: "LRCLib", status: "available" },
        { id: "musixmatch", name: "Musixmatch", status: "available" },
        { id: "artistgrid", name: "ArtistGrid", status: "available", useMode: "manualOnly" },
        { id: "playlist-file", name: "Playlist file", status: "unknown" },
      ],
      [],
      [check("lrclib", "healthy")],
    );
    expect(summary.inUse).toHaveLength(4);
    expect(summary.attention).toEqual([]);
    expect([summary.working, summary.ready, summary.paused]).toEqual([1, 3, 0]);
    expect(sourceCountParts(summary)).toEqual(["1 working", "3 ready to use"]);
    expect(sourceCountParts(sourceSummary([], [], []))).toEqual(["None in use"]);
  });

  it("keeps broken and paused sources out of the ready ones", () => {
    const summary = sourceSummary(
      [
        { id: "lrclib", name: "LRCLib", status: "available" },
        { id: "genius", name: "Genius", status: "available" },
        { id: "kugou", name: "Kugou", status: "available" },
        { id: "netease", name: "NetEase", status: "available" },
      ],
      [],
      [check("lrclib", "healthy"), check("kugou", "degraded"), check("netease", "degraded", "rate-limited")],
    );
    expect(summary.attention.map(item => item.id)).toEqual(["kugou"]);
    expect([summary.working, summary.ready, summary.paused]).toEqual([1, 1, 1]);
    expect(sourceCountParts(summary)).toEqual(["1 working", "1 ready to use", "1 paused for now"]);
  });

  it("names the origin only of sources that share a name", () => {
    const providers = [
      { id: "deezer", name: "Deezer", implementationOrigin: "built-in" },
      { id: "mornye-deezer", name: "Deezer", implementationOrigin: "extension" },
      { id: "lrclib", name: "LRCLib", implementationOrigin: "built-in" },
    ];
    expect(providers.map(item => sourceDisplayName(item, providers))).toEqual([
      "Deezer · built-in",
      "Deezer · extension",
      "LRCLib",
    ]);
    // Without its twin, Deezer is just Deezer.
    expect(sourceDisplayName(providers[0], [providers[0], providers[2]])).toBe("Deezer");
  });
});
