import { relativeTime } from "./activity";
import type { WantedCause, WantedSong } from "./wanted-api";

type Tone = "ok" | "warn" | "stop" | "neutral" | "info";
export type WantedFilter = "all" | "not-found" | "needs-look" | "cant-play" | "failed";

const causes: Record<WantedCause, { label: string; tone: Tone; filter: Exclude<WantedFilter, "all"> }> = {
  noMatch: { label: "Not found", tone: "neutral", filter: "not-found" },
  rejected: { label: "Match turned down", tone: "neutral", filter: "not-found" },
  needsReview: { label: "Needs a look", tone: "warn", filter: "needs-look" },
  additionNeedsLook: { label: "Needs a look", tone: "warn", filter: "needs-look" },
  unavailable: { label: "Can't play now", tone: "info", filter: "cant-play" },
  additionFailed: { label: "Adding stopped", tone: "stop", filter: "failed" },
};

/** The short chip for why a song is on the wanted list; a cause this version does not know reads as not found. */
export function wantedCause(cause: string) {
  return causes[cause as WantedCause] ?? causes.noMatch;
}

export const wantedFilterLabels: { id: WantedFilter; label: string }[] = [
  { id: "all", label: "All" },
  { id: "not-found", label: "Not found" },
  { id: "needs-look", label: "Needs a look" },
  { id: "cant-play", label: "Can't play" },
  { id: "failed", label: "Adding stopped" },
];

export function wantedFilterCounts(songs: readonly WantedSong[]) {
  const counts: Record<WantedFilter, number> = {
    all: songs.length,
    "not-found": 0,
    "needs-look": 0,
    "cant-play": 0,
    failed: 0,
  };
  for (const song of songs) counts[wantedCause(song.cause).filter]++;
  return counts;
}

export function filterWanted(songs: readonly WantedSong[], filter: WantedFilter) {
  return filter === "all" ? [...songs] : songs.filter(song => wantedCause(song.cause).filter === filter);
}

/**
 * Songs grouped by where they came from: one group per playlist, in name order, then library additions. Songs inside a
 * group are in the order they are next tried.
 */
export function groupWanted(songs: readonly WantedSong[]) {
  const groups = new Map<string, { key: string; label: string; href: string | null; songs: WantedSong[] }>();
  for (const song of songs) {
    const playlist = song.kind === "playlist";
    const key = playlist ? `playlist:${song.playlistLinkId ?? song.playlistName ?? ""}` : "addition";
    const label = playlist ? song.playlistName || "A playlist" : "Library additions";
    const href =
      playlist && song.playlistLinkId
        ? `#/library/playlists?${new URLSearchParams({ playlist: song.playlistLinkId })}`
        : null;
    const group = groups.get(key) ?? { key, label, href, songs: [] };
    group.songs.push(song);
    groups.set(key, group);
  }
  for (const group of groups.values()) group.songs.sort((a, b) => Date.parse(a.nextTryAt) - Date.parse(b.nextTryAt));
  return [...groups.values()].sort((a, b) =>
    a.key === "addition" ? 1 : b.key === "addition" ? -1 : a.label.localeCompare(b.label),
  );
}

/** Where the song can be seen in full: its playlist, or the library addition it belongs to. */
export function wantedSourceLink(song: WantedSong) {
  if (song.kind === "playlist" && song.playlistLinkId)
    return {
      href: `#/library/playlists?${new URLSearchParams({ playlist: song.playlistLinkId })}`,
      label: song.playlistName ? `Open ${song.playlistName}` : "Open the playlist",
    };
  if (song.kind === "addition" && song.promotionRunId)
    return {
      href: `#/library/to-library?${new URLSearchParams({ run: song.promotionRunId })}`,
      label: "Open the addition",
    };
  return null;
}

/** What a song's last turn waited for: a service that is failing, or the listener's media server library. */
export function wantedWaitingOn(waitingOn: string | null, names: ReadonlyMap<string, string> = new Map()) {
  if (!waitingOn) return null;
  if (waitingOn === "library") return "Waiting for your media server library to answer";
  return `Waiting for ${names.get(waitingOn) ?? waitingOn} to work again`;
}

export function wantedNextTry(song: Pick<WantedSong, "nextTryAt">, now = Date.now()) {
  const due = Date.parse(song.nextTryAt);
  if (!Number.isFinite(due)) return "Next try time unknown";
  if (due <= now + 30_000) return "Trying again now";
  return `Next try ${relativeTime(song.nextTryAt, "")}`;
}

/** The next try as a short phrase beside its date: "in 4 hours", or "due now". */
export function wantedNextTryShort(song: Pick<WantedSong, "nextTryAt">, now = Date.now()) {
  const due = Date.parse(song.nextTryAt);
  if (!Number.isFinite(due)) return "time unknown";
  return due <= now + 30_000 ? "due now" : relativeTime(song.nextTryAt, "");
}

export function wantedAttempts(attempts: number) {
  return attempts === 0 ? "Not tried yet" : attempts === 1 ? "Tried once" : `Tried ${attempts.toLocaleString()} times`;
}

/** One quiet line under the song: how often it was tried and when the next try is, or what it waits for. */
export function wantedSummary(song: WantedSong, names: ReadonlyMap<string, string> = new Map(), now = Date.now()) {
  return [wantedAttempts(song.attempts), wantedWaitingOn(song.waitingOn, names) ?? wantedNextTry(song, now)].join(
    " · ",
  );
}

export function wantedSubtitle(song: Pick<WantedSong, "artist" | "album">) {
  return [song.artist, song.album].filter(Boolean).join(" · ");
}
