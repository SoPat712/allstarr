import { json } from "./api-client";

/**
 * How a search for a suggestion went. `pending` means some sources hadn't answered yet; `has-lyrics` means the song
 * got lyrics since the last library scan.
 */
export type SuggestionState = "found" | "none" | "pending" | "has-lyrics";

export type LyricsSuggestion = {
  state: SuggestionState;
  sourceId: string | null;
  source: string | null;
  timing: "word" | "line" | "plain" | null;
  /** The text exactly as it would be saved. The list of songs leaves it out. */
  lyrics: string | null;
  /** Names this suggestion, so only the text that was shown can be approved. */
  revision: string | null;
  canSave: boolean;
  /** Why it can't be saved: Allstarr doesn't find the song's file, or may not write in its folder. */
  saveProblem: "unreachable" | "read-only" | null;
};

export type SongWithoutLyrics = {
  id: string;
  title: string;
  artist: string;
  album: string | null;
  durationMs: number | null;
  suggestion: LyricsSuggestion | null;
};

export type SongsWithoutLyrics = {
  /** False for a media server that doesn't say which songs have lyrics. */
  supported: boolean;
  songs: SongWithoutLyrics[];
  total: number;
  /** Songs no library scan has looked at for lyrics yet. */
  notRead: number;
  csrfToken: string;
};

export type CoverSuggestion = {
  state: SuggestionState;
  source: string | null;
  title: string | null;
  artist: string | null;
  width: number | null;
  height: number | null;
  bytes: number | null;
  /** The name media servers look for beside an album's songs. */
  fileName: string | null;
  revision: string | null;
};

export type AlbumWithoutCover = {
  id: string;
  title: string;
  artist: string;
  /** The album's folder as the media server names it. */
  folder: string | null;
  suggestion: CoverSuggestion | null;
};

export type AlbumsWithoutCover = { albums: AlbumWithoutCover[]; total: number; server: "jellyfin" | "subsonic" };

export const PAGE_SIZE = 50;

const base = "/api/admin/library/lyrics-and-covers";
const pageQuery = (search: string, page: number) => {
  const query = new URLSearchParams({ offset: String((page - 1) * PAGE_SIZE), limit: String(PAGE_SIZE) });
  if (search) query.set("search", search);
  return query;
};

export const lyricsAndCovers = {
  songs: (search: string, page: number) => json<SongsWithoutLyrics>(`${base}/songs?${pageQuery(search, page)}`),
  suggestLyrics: (id: string, signal?: AbortSignal) =>
    json<LyricsSuggestion>(`${base}/songs/${encodeURIComponent(id)}/suggestion`, { signal }),
  /** Saves exactly the suggestion this revision names, in the background; the job says how it went. */
  approveLyrics: (id: string, revision: string, csrf: string) =>
    json<{ jobId: string }>(`${base}/songs/${encodeURIComponent(id)}/approve`, {
      method: "POST",
      headers: { "Content-Type": "application/json", "X-Allstarr-CSRF": csrf },
      body: JSON.stringify({ revision }),
    }),
  /** `refresh` asks the media server again instead of using the list it gave a moment ago. */
  albums: (search: string, page: number, refresh = false) => {
    const query = pageQuery(search, page);
    if (refresh) query.set("refresh", "true");
    return json<AlbumsWithoutCover>(`${base}/albums?${query}`);
  },
  suggestCover: (id: string, signal?: AbortSignal) =>
    json<CoverSuggestion>(`${base}/albums/${encodeURIComponent(id)}/suggestion`, { signal }),
  coverUrl: (id: string, revision: string | null, download = false) =>
    `${base}/albums/${encodeURIComponent(id)}/suggestion/image?${new URLSearchParams({
      v: revision ?? "",
      ...(download ? { download: "true" } : {}),
    })}`,
};
