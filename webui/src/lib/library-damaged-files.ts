import { json, jsonBody } from "./api-client";

/** A stretch of a file that can't be read, on the song's own clock. */
export type DamageRange = { startMs: number; endMs: number };

/** A library song whose file has parts that can't be read. */
export type DamagedFile = {
  id: string;
  /** The song in the library, for replacing its file. */
  libraryTrackId: string;
  title: string;
  artist: string;
  album: string | null;
  /** The path as the media server names it. */
  filePath: string;
  ranges: DamageRange[];
  checkedAt: string;
  /** The media server can't open the file at all, so there are no ranges. */
  unopened: boolean;
  /** Kept out of the list until the file changes or someone shows it again. */
  hidden: boolean;
};

const base = "/api/admin/library/damaged-files";
const action = <T>(id: string, name: "check" | "hide" | "show", csrf: string) =>
  json<T>(`${base}/${encodeURIComponent(id)}/${name}`, jsonBody("POST", {}, csrf));

export const damagedFiles = {
  list: () => json<{ files: DamagedFile[]; csrfToken: string }>(base),
  /** Reads the file again in the background; the job says how it went. */
  check: (id: string, csrf: string) => action<{ jobId: string }>(id, "check", csrf),
  hide: (id: string, csrf: string) => action<{ hidden: boolean }>(id, "hide", csrf),
  show: (id: string, csrf: string) => action<{ hidden: boolean }>(id, "show", csrf),
};
