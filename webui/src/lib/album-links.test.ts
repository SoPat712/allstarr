import { describe, expect, it } from "vitest";
import {
  albumDifferences,
  albumInAppsNow,
  albumReview,
  albumServiceDetail,
  albumSummary,
  type AlbumLinkRow,
  type AlbumLinkService,
} from "./album-links";
import { linkSections } from "./link-review";

const service = (
  providerName: string,
  state: AlbumLinkService["state"],
  extra: Partial<AlbumLinkService> = {},
): AlbumLinkService => ({
  providerId: providerName.toLowerCase(),
  providerName,
  albumId: `${providerName}-1`,
  title: "Badlands",
  year: 2015,
  songCount: 16,
  imageUrl: "/api/admin/releases/artwork/deezer/1",
  state,
  scope: null,
  ...extra,
});
const row = (status: AlbumLinkRow["status"], services: AlbumLinkService[], extra: Partial<AlbumLinkRow> = {}) =>
  ({
    id: "a1",
    title: "Badlands",
    artist: "Halsey",
    year: 2015,
    songCount: 11,
    imageUrl: null,
    status,
    checkedAt: "2026-12-27T12:00:00Z",
    services,
    ...extra,
  }) satisfies AlbumLinkRow;

describe("album links", () => {
  it("says on each row whose album it is and why it has its status", () => {
    expect(albumSummary(row("needs-look", [service("Deezer", "candidate"), service("Qobuz", "songs")]))).toBe(
      "Halsey · 11 songs · Deezer: same title, but the songs don't match",
    );
    expect(albumSummary(row("linked", [service("Deezer", "songs")]))).toBe("Halsey · 11 songs · linked by its songs");
    expect(albumSummary(row("decided", [service("Deezer", "same", { scope: "household" })]))).toBe(
      "Halsey · 11 songs · Deezer marked as the same album for the household",
    );
    expect(albumSummary(row("apart", [service("Deezer", "not-same", { scope: "you" })], { songCount: 1 }))).toBe(
      "Halsey · 1 song · Deezer kept apart just for you",
    );
    expect(albumSummary(row("library-only", []))).toBe("Halsey · 11 songs · not found on a service");
    expect(albumSummary(row("library-only", [], { checkedAt: null, songCount: null }))).toBe(
      "Halsey · not checked yet",
    );
  });
  it("tells a service's album apart by its date and songs, and gives the reason", () => {
    const asked = service("Deezer", "candidate", { reason: "Same title and artist. Has 1 of the 11 songs here." });
    expect(albumReview.serviceCover!(asked)).toEqual({
      url: "/api/admin/releases/artwork/deezer/1",
      facts: "Deezer · 2015 · 16 songs",
    });
    expect(albumReview.serviceCover!(service("Deezer", "same", { year: null, songCount: null })).facts).toBe("Deezer");
    expect(albumServiceDetail(asked)).toBe("Same title and artist. Has 1 of the 11 songs here.");
    expect(albumServiceDetail(service("Deezer", "songs"))).toBe("Its songs match yours");
    expect(albumServiceDetail(service("Deezer", "same", { scope: "you" }))).toBe("You said same album, just for you");
  });
  it("names the songs only one of the two has", () => {
    const asked = service("Deezer", "candidate", {
      onlyHere: [{ title: "Mi Gente", durationMs: 189_000 }],
      onlyThere: [
        { title: "Mi Gente (feat. Beyoncé)", durationMs: 209_000 },
        { title: "Bonus", durationMs: null },
      ],
    });
    expect(albumDifferences(asked)).toEqual([
      { label: "Only in yours", items: ["Mi Gente · 3:09"] },
      { label: "Only on Deezer", items: ["Mi Gente (feat. Beyoncé) · 3:29", "Bonus"] },
    ]);
    expect(albumDifferences(service("Deezer", "candidate"))).toEqual([]);
  });
  it("asks first and names what apps can use", () => {
    const badlands = row("needs-look", [
      service("Qobuz", "songs"),
      service("Deezer", "candidate"),
      service("Apple Music", "same", { scope: "household" }),
    ]);
    expect(linkSections(badlands.services, albumReview.words).map(section => section.label)).toEqual([
      "Same album or not?",
      "Linked by their songs",
      "Your decisions",
    ]);
    expect(albumInAppsNow(badlands)).toBe("Your album. Songs you don't have can play from Qobuz or Apple Music");
    expect(albumInAppsNow(row("needs-look", [service("Deezer", "candidate")]))).toBe(
      "Your album, with only the songs in your library",
    );
  });
});
