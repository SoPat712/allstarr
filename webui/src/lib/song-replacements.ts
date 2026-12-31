import { json, jsonBody } from "./api-client";

export type ReplacementReason = "clean" | "version" | "damaged";
export type ReplacementState = "preparing" | "ready" | "replacing" | "replaced" | "restoring" | "failed";
export type SongRating = "explicit" | "clean" | null;
/** Which of the two files: the one in the library now, or the version that may take its place. */
export type ReplacementSide = "old" | "new";

/** What one of the two files is. `check` is what the sound check found, for the new one. */
export type ReplacementFile = {
  format: string;
  codec: string | null;
  bitDepth: number | null;
  sampleRate: number | null;
  bitrate: number | null;
  durationSeconds: number | null;
  size: number;
  isrc: string | null;
  rating: SongRating;
  hasLyrics: boolean;
  check: string | null;
};

/** What a service would send for one version, read from its first bytes. Fields it doesn't say are null. */
export type VersionSound = Pick<
  ReplacementFile,
  "codec" | "bitDepth" | "sampleRate" | "bitrate" | "durationSeconds"
> & { size: number | null };

export type SongReplacement = {
  id: string;
  state: ReplacementState;
  message: string | null;
  reason: ReplacementReason;
  libraryTrackId: string;
  backendItemId: string;
  title: string;
  artist: string;
  album: string | null;
  providerId: string;
  externalId: string;
  /** The service song chosen to take its place, as the service describes it. */
  song: {
    title: string;
    artist: string;
    album: string | null;
    isrc: string | null;
    rating: SongRating;
    durationMilliseconds: number | null;
  };
  /** The file inside its music folder. */
  path: string;
  old: ReplacementFile | null;
  new: ReplacementFile | null;
  createdAt: string;
  replacedAt: string | null;
  oldDeletedAt: string | null;
  working: boolean;
  /** The last swap or put-back didn't happen, and `message` says why. */
  lastTryFailed: boolean;
  canReplace: boolean;
  canRetry: boolean;
  canDiscard: boolean;
  canUndo: boolean;
  canDeleteOld: boolean;
};

/** A word or part of one in a line, by its place in the line's text. */
export type LyricCue = {
  position: number;
  endPosition: number;
  startMilliseconds: number;
  endMilliseconds: number | null;
};
export type LyricLine = { startMilliseconds: number; text: string; cues?: LyricCue[] | null };
export type ReplacementLyrics = { timing: "word" | "line" | "none"; lines: LyricLine[] };

const base = "/api/admin/library/replacements";
const one = (id: string) => `${base}/${encodeURIComponent(id)}`;
const post = <T>(url: string, csrf: string, body: unknown = {}) => json<T>(url, jsonBody("POST", body, csrf));

export const songReplacements = {
  /** `supported` is false with a media server whose files Allstarr can't replace. */
  list: (signal?: AbortSignal) =>
    json<{ supported: boolean; replacements: SongReplacement[]; csrfToken: string }>(base, { signal }),
  /** The file a library song has now. */
  file: (libraryTrackId: string, signal?: AbortSignal) =>
    json<ReplacementFile>(`${base}/file?track=${encodeURIComponent(libraryTrackId)}`, { signal }),
  /** The sound and size of a version before it is fetched; null when its service doesn't say. */
  sound: async (providerId: string, externalId: string, signal?: AbortSignal) =>
    (
      await json<{ sound: VersionSound | null }>(
        `${base}/sound?${new URLSearchParams({ provider: providerId, song: externalId })}`,
        { signal },
      )
    ).sound,
  /** Gets the chosen version and checks it. Nothing in the library changes until `replace`. */
  start: (
    request: { libraryTrackId: string; providerId: string; externalId: string; reason: ReplacementReason },
    csrf: string,
  ) => post<SongReplacement>(base, csrf, request),
  replace: (id: string, csrf: string) => post<SongReplacement>(`${one(id)}/replace`, csrf),
  undo: (id: string, csrf: string) => post<SongReplacement>(`${one(id)}/undo`, csrf),
  retry: (id: string, csrf: string) => post<SongReplacement>(`${one(id)}/retry`, csrf),
  deleteOld: (id: string, csrf: string) => post<SongReplacement>(`${one(id)}/delete-old`, csrf),
  discard: (id: string, csrf: string) => post<{ discarded: boolean }>(`${one(id)}/discard`, csrf),
  lyrics: (id: string, side: ReplacementSide, signal?: AbortSignal) =>
    json<ReplacementLyrics>(`${one(id)}/lyrics/${side}`, { signal }),
  audioUrl: (id: string, side: ReplacementSide) => `${one(id)}/audio/${side}`,
};
