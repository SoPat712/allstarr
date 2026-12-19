import { describe, expect, it } from "vitest";
import type { WantedSong } from "./wanted-api";
import {
  filterWanted,
  groupWanted,
  wantedAttempts,
  wantedCause,
  wantedFilterCounts,
  wantedNextTry,
  wantedNextTryShort,
  wantedSourceLink,
  wantedSubtitle,
  wantedSummary,
  wantedWaitingOn,
} from "./wanted";

const now = Date.parse("2026-12-13T12:00:00Z");
function song(overrides: Partial<WantedSong> = {}): WantedSong {
  return {
    id: "11111111-1111-4111-8111-111111111111",
    kind: "playlist",
    cause: "noMatch",
    reason: "No service has this song yet.",
    title: "Blue morning",
    artist: "North",
    album: "Open skies",
    playlistName: "Road trip",
    playlistLinkId: "22222222-2222-4222-8222-222222222222",
    promotionRunId: null,
    itemId: null,
    attempts: 1,
    firstSeenAt: "2026-12-10T12:00:00Z",
    lastTriedAt: "2026-12-13T08:00:00Z",
    nextTryAt: "2026-12-13T16:00:00Z",
    waitingOn: null,
    ...overrides,
  };
}

describe("wanted causes", () => {
  it("names each cause in plain words and puts it under one filter", () => {
    expect(wantedCause("noMatch")).toMatchObject({ label: "Not found", filter: "not-found" });
    expect(wantedCause("rejected")).toMatchObject({ label: "Match turned down", filter: "not-found" });
    expect(wantedCause("needsReview")).toMatchObject({ tone: "warn", filter: "needs-look" });
    expect(wantedCause("additionNeedsLook")).toMatchObject({ tone: "warn", filter: "needs-look" });
    expect(wantedCause("unavailable")).toMatchObject({ label: "Can't play now", filter: "cant-play" });
    expect(wantedCause("additionFailed")).toMatchObject({ tone: "stop", filter: "failed" });
    expect(wantedCause("somethingNew")).toMatchObject({ label: "Not found" });
  });

  it("counts and filters by cause", () => {
    const songs = [
      song(),
      song({ id: "b", cause: "rejected" }),
      song({ id: "c", cause: "needsReview" }),
      song({ id: "d", kind: "addition", cause: "additionFailed" }),
    ];
    expect(wantedFilterCounts(songs)).toEqual({ all: 4, "not-found": 2, "needs-look": 1, "cant-play": 0, failed: 1 });
    expect(filterWanted(songs, "not-found").map(item => item.id)).toEqual([songs[0].id, "b"]);
    expect(filterWanted(songs, "all")).toHaveLength(4);
  });
});

describe("wanted groups", () => {
  it("groups by playlist in name order, then additions, each in next-try order", () => {
    const groups = groupWanted([
      song({ id: "late", nextTryAt: "2026-12-14T00:00:00Z" }),
      song({ id: "addition", kind: "addition", playlistName: null, playlistLinkId: null, promotionRunId: "run-1" }),
      song({ id: "early", nextTryAt: "2026-12-13T13:00:00Z" }),
      song({ id: "other", playlistName: "Mellow", playlistLinkId: "33333333-3333-4333-8333-333333333333" }),
    ]);
    expect(groups.map(group => group.label)).toEqual(["Mellow", "Road trip", "Library additions"]);
    expect(groups[1].songs.map(item => item.id)).toEqual(["early", "late"]);
    expect(groups[1].href).toBe("#/library/playlists?playlist=22222222-2222-4222-8222-222222222222");
    expect(groups[2].href).toBeNull();
  });
});

describe("wanted wording", () => {
  it("links a song to its playlist or its addition", () => {
    expect(wantedSourceLink(song())).toEqual({
      href: "#/library/playlists?playlist=22222222-2222-4222-8222-222222222222",
      label: "Open Road trip",
    });
    expect(wantedSourceLink(song({ kind: "addition", promotionRunId: "run-1" }))).toEqual({
      href: "#/library/to-library?run=run-1",
      label: "Open the addition",
    });
    expect(wantedSourceLink(song({ playlistLinkId: null }))).toBeNull();
  });

  it("says what a song waits for, by the service's name", () => {
    expect(wantedWaitingOn(null)).toBeNull();
    expect(wantedWaitingOn("library")).toBe("Waiting for your media server library to answer");
    expect(wantedWaitingOn("qobuz", new Map([["qobuz", "Qobuz"]]))).toBe("Waiting for Qobuz to work again");
    expect(wantedWaitingOn("unknown-service")).toBe("Waiting for unknown-service to work again");
  });

  it("describes tries and the next try", () => {
    expect(wantedAttempts(0)).toBe("Not tried yet");
    expect(wantedAttempts(1)).toBe("Tried once");
    expect(wantedAttempts(4)).toBe("Tried 4 times");
    expect(wantedNextTry(song({ nextTryAt: "2026-12-13T11:00:00Z" }), now)).toBe("Trying again now");
    expect(wantedNextTry(song({ nextTryAt: "not a date" }), now)).toBe("Next try time unknown");
    expect(wantedNextTryShort(song({ nextTryAt: "2026-12-13T11:00:00Z" }), now)).toBe("due now");
    expect(wantedNextTryShort(song({ nextTryAt: new Date(Date.now() + 2 * 86_400_000).toISOString() }))).toBe(
      "in 2 days",
    );
    expect(wantedNextTry(song({ nextTryAt: new Date(Date.now() + 4 * 3_600_000).toISOString() }))).toMatch(
      /^Next try in 4 hours$/,
    );
  });

  it("puts what a song waits for ahead of its next try", () => {
    expect(wantedSummary(song({ attempts: 2, nextTryAt: "2026-12-13T11:00:00Z" }), new Map(), now)).toBe(
      "Tried 2 times · Trying again now",
    );
    expect(wantedSummary(song({ waitingOn: "deezer" }), new Map([["deezer", "Deezer"]]), now)).toBe(
      "Tried once · Waiting for Deezer to work again",
    );
    expect(wantedSubtitle(song({ album: null }))).toBe("North");
  });
});
