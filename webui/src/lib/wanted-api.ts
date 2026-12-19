import { json } from "./api-client";

export type WantedCause =
  "noMatch" | "needsReview" | "rejected" | "unavailable" | "additionFailed" | "additionNeedsLook";

/** A song that could not be played or added, with when it is tried again (at once, 4 h, 24 h, 7 days, then weekly). */
export type WantedSong = {
  id: string;
  kind: "playlist" | "addition";
  cause: WantedCause;
  reason: string;
  title: string;
  artist: string;
  album: string | null;
  playlistName: string | null;
  playlistLinkId: string | null;
  promotionRunId: string | null;
  itemId: string | null;
  attempts: number;
  firstSeenAt: string;
  lastTriedAt: string | null;
  nextTryAt: string;
  /** A failing service's id, or "library", when its last turn waited instead of counting as a try. */
  waitingOn: string | null;
};

const base = "/api/admin/wanted";
const owner = (userId?: string) => (userId ? `?${new URLSearchParams({ userId })}` : "");

export const wantedSongs = {
  list: (userId?: string) => json<{ songs: WantedSong[] }>(`${base}${owner(userId)}`),
  retry: (id: string, userId?: string) =>
    json<WantedSong>(`${base}/${encodeURIComponent(id)}/retry${owner(userId)}`, { method: "POST" }),
};
