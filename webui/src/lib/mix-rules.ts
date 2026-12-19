import type { TargetPlaylist, TasteProfile, TogetherListener } from "$lib/api";
import { countLabel } from "$lib/count-label";

export type TastePlaylistRow = { id: string; name: string; songs: number | null; counted: boolean };

/** The listener's playlists by name with whether each counts, including left-out ones the media server no longer lists. */
export function tastePlaylistRows(
  uncounted: NonNullable<TasteProfile["uncountedPlaylists"]>,
  playlists: TargetPlaylist[],
): TastePlaylistRow[] {
  const left = uncounted.map(item => ({ id: item.id, name: item.name, songs: item.songs, counted: false }));
  const seen = new Set(left.map(item => item.id));
  const rest = playlists
    .filter(item => !seen.has(item.id) && seen.add(item.id))
    .map(item => ({ id: item.id, name: item.name, songs: item.trackCount ?? null, counted: true }));
  return [...left, ...rest].sort((a, b) => a.name.localeCompare(b.name, undefined, { sensitivity: "base" }));
}

/**
 * The rows a folded list shows: the first few, every playlist left out, and any changed since the page opened, so a
 * row never jumps out of sight when its switch is turned.
 */
export function foldedPlaylistRows(rows: TastePlaylistRow[], changed: ReadonlySet<string>, limit = 6) {
  return rows.filter((row, index) => index < limit || !row.counted || changed.has(row.id));
}

export function filterPlaylistRows(rows: TastePlaylistRow[], query: string) {
  const value = query.trim().toLocaleLowerCase();
  return value ? rows.filter(row => row.name.toLocaleLowerCase().includes(value)) : rows;
}

/** Where a shared mix with another listener stands: it is made once both have agreed. */
export function togetherStatus(listener: TogetherListener) {
  if (listener.youShare && listener.theyShare) return `You both agreed. Your mix together is in For you.`;
  if (listener.youShare) return `Waiting for ${listener.name} to agree.`;
  if (listener.theyShare) return `${listener.name} would like a mix together.`;
  return "Not shared.";
}

/** Counts of the listener's own seasonal marks. */
export function seasonalSummary(marks: TasteProfile["seasonalMarks"]) {
  const values = Object.values(marks ?? {});
  const seasonal = values.filter(Boolean).length,
    allYear = values.length - seasonal;
  if (!values.length) return "";
  return [
    seasonal ? `${countLabel(seasonal, "song")} ${seasonal === 1 ? "plays" : "play"} only in season` : "",
    allYear ? `${countLabel(allYear, "song")} ${allYear === 1 ? "plays" : "play"} all year` : "",
  ]
    .filter(Boolean)
    .join(" · ");
}
