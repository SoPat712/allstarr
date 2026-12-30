// What the Playlists page shows of each playlist, and of the songs in the one that is open.
import type {
  PlaylistConsentStatus,
  PlaylistCopy,
  PlaylistDetails,
  PlaylistLink,
  PlaylistTrack,
  ProviderDefinition,
} from "./api";
import type { DataColumn } from "./components/patterns/DataTable.svelte";
import { countLabel } from "./count-label";
import { formatLocalTime } from "./dates";
import {
  isPlaylistMix,
  jellyfinPlaylistWarning,
  mediaServerName,
  syncsToJellyfin,
  type PlaylistMix,
} from "./playlists";
import { providerDisplayName } from "./sources";

type Consent = PlaylistConsentStatus | null;

export function playlistProviderName(providers: ProviderDefinition[], providerId?: string | null) {
  // A playlist imported from a file has no service behind it.
  if (providerId === "file") return "File";
  return mediaServerName(providerId) ?? providerDisplayName(providers, providerId, "Unresolved");
}

/** Allstarr may edit the Jellyfin copy and puts its order back at the next sync, so nothing needs the listener. */
export function orderUpdating(item: PlaylistLink, consent: Consent) {
  const codes = item.lastRunCode?.split(",").map(code => code.trim()) ?? [];
  return (
    syncsToJellyfin(item) &&
    codes.includes("order") &&
    !codes.includes("credential_expired") &&
    Boolean(consent?.granted && !consent.needsSignIn)
  );
}

export function needsLook(item: PlaylistLink | PlaylistMix, consent: Consent) {
  if (isPlaylistMix(item)) return !item.publication || item.publication.status === "needsLook";
  return (
    !item.enabled ||
    item.firstSync?.state === "failed" ||
    item.metrics.review > 0 ||
    item.unmatchedCount > 0 ||
    item.metrics.rejected > 0 ||
    (Boolean(jellyfinPlaylistWarning(item, "")) && !orderUpdating(item, consent)) ||
    item.lastRunCode === "backend_access_missing"
  );
}

export function rowState(item: PlaylistLink | PlaylistMix, consent: Consent) {
  if (isPlaylistMix(item))
    return item.publication?.status === "updating" ? "Updating" : needsLook(item, consent) ? "Needs a look" : "Healthy";
  if (!item.enabled) return "Paused";
  if (item.firstSync) return item.firstSync.state === "failed" ? "First sync failed" : "First sync";
  if (item.lastRunCode === "backend_access_missing") return "Access needed";
  if (needsLook(item, consent)) return "Needs a look";
  return orderUpdating(item, consent) ? "Updating order" : "Healthy";
}

/** What a playlist that has never finished a sync says where its song count would be. */
export function firstSyncText(sync: NonNullable<PlaylistLink["firstSync"]>, paused = false) {
  // A paused playlist doesn't sync until it is resumed, so it isn't waiting for anything.
  if (paused && sync.state !== "running") return "Paused before its first sync";
  if (sync.state === "running") return "Syncing for the first time";
  if (sync.state === "failed") return "First sync failed";
  if (sync.state === "queued")
    return sync.scheduledAt ? `First sync at ${formatLocalTime(sync.scheduledAt)}` : "First sync is queued";
  return "Not synced yet";
}

// Only shown where a playlist differs from its group: a feed whose songs fill the library, or your own that doesn't.
function libraryNote(item: PlaylistLink) {
  const own = (item.playlistKind ?? "yours") === "yours";
  const counts = item.countsTowardLibrary ?? own;
  return own === counts ? "" : counts ? "Songs in your library" : "Playlist only";
}

/** The line under a playlist's name: where it comes from and goes to, its songs, and what is unusual about it. */
export function rowSubtitle(item: PlaylistLink, providers: ProviderDefinition[], copied: boolean) {
  const route = `${playlistProviderName(providers, item.sourceProviderId)} → ${playlistProviderName(providers, item.targetProtocol)}`;
  if (item.firstSync) return `${route} · ${firstSyncText(item.firstSync, !item.enabled)}`;
  const owned = item.routeCoverage.filter(entry => ["local", item.targetProtocol].includes(entry.providerId));
  return [
    route,
    countLabel(item.trackCount, "song"),
    owned.length ? `${owned.reduce((sum, entry) => sum + entry.count, 0)} from your library` : "",
    copied ? "Your copy" : "",
    libraryNote(item),
  ]
    .filter(Boolean)
    .join(" · ");
}

/** Playlists you made first, then the ones a service makes for you, then ones followed from someone else. */
export function groupPlaylists(items: (PlaylistLink | PlaylistMix)[]) {
  const kind = (item: PlaylistLink | PlaylistMix) => (isPlaylistMix(item) ? "feed" : (item.playlistKind ?? "yours"));
  return [
    { id: "yours", label: "Your playlists", note: "" },
    { id: "feed", label: "Feeds", note: "Made for you by a service" },
    { id: "followed", label: "Followed", note: "Made by someone else" },
  ]
    .map(group => ({ ...group, items: items.filter(item => kind(item) === group.id) }))
    .filter(group => group.items.length);
}

/** Whether the listener has a copy of this playlist of their own on the media server. */
export function hasCopy(playlist: PlaylistLink, copies: PlaylistCopy[]) {
  const same = (left?: string | null, right?: string | null) =>
    Boolean(left && right && left.replaceAll("-", "").toLowerCase() === right.replaceAll("-", "").toLowerCase());
  return copies.some(
    copy =>
      copy.backendInstanceId === playlist.targetBackendInstanceId &&
      (same(copy.originalPlaylistId, playlist.virtualPlaylistId) ||
        same(copy.id, playlist.virtualPlaylistId) ||
        same(copy.originalTargetPlaylistId, playlist.targetPlaylistId)),
  );
}

const routeKind = (kind: PlaylistTrack["routeKind"]) => (kind === "unresolved" ? "unmatched" : kind);

/** The songs of an opened playlist as apps get them, each with what its source song says about it. */
export function playlistSongs(details: PlaylistDetails | null): PlaylistTrack[] {
  if (!details) return [];
  // Playlists written into the media server have no separate listener projection; show their source rows.
  if (!details.clientProjection)
    return details.tracks.map(track => ({ ...track, routeKind: routeKind(track.routeKind) }));
  const sourceTracks = new Map(details.tracks.map(track => [track.sourcePosition, track]));
  return details.clientProjection.tracks.map(track => {
    const source = sourceTracks.get(track.sourcePosition);
    return {
      sourcePosition: track.sourcePosition,
      position: track.position,
      externalSnapshotId: source?.externalSnapshotId ?? "",
      title: track.title,
      artists: track.artists,
      album: track.album,
      isrc: source?.isrc,
      durationMs: track.durationMs,
      // A song added on the media server has no source song to take a cover from; its file has one.
      artworkUrl:
        source || !track.itemId
          ? source?.artworkUrl
          : `/api/admin/downloads/artwork/${encodeURIComponent(track.itemId)}`,
      backendItemId: track.itemId,
      routeKind: routeKind(track.routeKind),
      routeProviderId: track.routeProviderId,
      matchState: source?.matchState,
      targetEligible: source?.targetEligible,
      outcomeCode: source?.outcomeCode,
      targetStatus: source?.targetStatus,
      providerRoutes: source?.providerRoutes ?? [],
      // A row with no source song behind it is one the listener put into the playlist on the media server.
      addedInTarget: !source,
    };
  });
}

/** How the source playlist changed since the last update: "3 added, 1 moved". */
export function sourceChanges(changes: PlaylistDetails["reconciliation"]) {
  if (!changes) return "";
  const counts = [
    [changes.addedPositions, "added"],
    [changes.removedPositions, "removed"],
    [changes.movedPositions, "moved"],
    [changes.duplicatedPositions, "duplicated"],
    [changes.changedPositions, "changed"],
  ] as const;
  return (
    counts
      .filter(([positions]) => positions.length)
      .map(([positions, label]) => `${positions.length} ${label}`)
      .join(", ") || "No changes"
  );
}

export const trackColumnOptions = [
  { id: "position", label: "Playlist number" },
  { id: "artist", label: "Artist" },
  { id: "album", label: "Album" },
  { id: "route", label: "Plays from" },
  { id: "duration", label: "Duration" },
] as const;
export type TrackColumn = (typeof trackColumnOptions)[number]["id"];
export type TrackColumns = Record<TrackColumn, boolean>;

const columnsKey = "allstarr.playlist-track-columns";

/** The song table's columns this browser last chose; all of them until then. */
export function savedTrackColumns(): TrackColumns {
  let saved: Partial<TrackColumns> = {};
  try {
    saved = JSON.parse(localStorage.getItem(columnsKey) ?? "{}");
  } catch {
    /* every column shows without storage */
  }
  return Object.fromEntries(
    trackColumnOptions.map(({ id }) => [id, typeof saved?.[id] === "boolean" ? saved[id] : true]),
  ) as TrackColumns;
}

export const saveTrackColumns = (shown: TrackColumns) => localStorage.setItem(columnsKey, JSON.stringify(shown));

export function trackTableColumns(shown: TrackColumns): DataColumn[] {
  const columns: (DataColumn | false)[] = [
    shown.position && { key: "position", label: "#", width: "3.75rem", class: "track-index", sortable: true },
    { key: "title", label: "Track", sortable: true },
    shown.artist && { key: "artist", label: "Artist", width: "12rem" },
    shown.album && { key: "album", label: "Album", width: "14rem" },
    shown.route && { key: "route", label: "Plays from", width: "12rem", sortable: true },
    shown.duration && {
      key: "duration",
      label: "Time",
      width: "5rem",
      sortable: true,
      align: "end",
      class: "track-duration",
    },
    { key: "details", label: "", srLabel: "Details", width: "3.25rem" },
  ];
  return columns.filter((column): column is DataColumn => Boolean(column));
}

/** In rem: the title keeps 20, and each column shown adds its own width. */
export const trackTableMinWidth = (shown: TrackColumns) =>
  20 +
  (shown.position ? 3.75 : 0) +
  (shown.artist ? 12 : 0) +
  (shown.album ? 14 : 0) +
  (shown.route ? 12 : 0) +
  (shown.duration ? 5 : 0);
