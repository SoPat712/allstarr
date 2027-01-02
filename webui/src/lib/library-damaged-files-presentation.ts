import { countLabel } from "./count-label";
import { formatDuration } from "./playlists";
import type { DamagedFile, DamageRange } from "./library-damaged-files";

export type DamagedFilter = "shown" | "hidden";
export type DamagedSort = "song" | "checked";

export function damagedSubtitle(file: Pick<DamagedFile, "artist" | "album">) {
  return [file.artist || "Unknown artist", file.album].filter(Boolean).join(" · ");
}

// A break shorter than a second would otherwise read "0:21 to 0:21".
export function rangeLabel(range: DamageRange) {
  const start = formatDuration(Math.floor(range.startMs / 1_000) * 1_000),
    end = formatDuration(Math.ceil(range.endMs / 1_000) * 1_000);
  return start === end ? start : `${start} to ${end}`;
}

/** The first break, and how many more there are. */
export function breakSummary({ ranges, unopened }: Pick<DamagedFile, "ranges" | "unopened">) {
  if (unopened) return { first: "The whole file", more: "Your media server can't open it" };
  if (!ranges.length) return { first: "Unknown", more: "" };
  return {
    first: rangeLabel(ranges[0]),
    more: ranges.length > 1 ? `and ${countLabel(ranges.length - 1, "more place")}` : "",
  };
}

/** Every break in full, for a tooltip beside the short form. */
export function allBreaks(ranges: readonly DamageRange[]) {
  return ranges.map(rangeLabel).join(", ");
}

export function filterDamaged(files: readonly DamagedFile[], filter: DamagedFilter) {
  return files.filter(file => file.hidden === (filter === "hidden"));
}

export function sortDamaged(
  files: readonly DamagedFile[],
  sort: { key: DamagedSort; direction: "ascending" | "descending" },
) {
  const by =
    sort.key === "checked"
      ? (a: DamagedFile, b: DamagedFile) => Date.parse(a.checkedAt) - Date.parse(b.checkedAt)
      : (a: DamagedFile, b: DamagedFile) =>
          a.title.localeCompare(b.title, undefined, { sensitivity: "base", numeric: true }) ||
          a.artist.localeCompare(b.artist, undefined, { sensitivity: "base" });
  const sorted = [...files].sort(by);
  return sort.direction === "ascending" ? sorted : sorted.reverse();
}

export type CheckOutcome = "waiting" | "finished" | "failed";

/** How a queued check is doing, from its job's state. A state this version doesn't know counts as still waiting. */
export function checkOutcome(state: string | null | undefined): CheckOutcome {
  const value = (state ?? "").toLowerCase();
  if (value === "succeeded") return "finished";
  return value === "failed" || value === "cancelled" ? "failed" : "waiting";
}

export const stillUnopened = (title: string) => `Your media server still can't open “${title}”.`;

/** What a finished check found. A file also leaves the list when it is now in a format that can't be checked. */
export function checkedMessage(title: string, files: readonly DamagedFile[], id: string) {
  const still = files.find(file => file.id === id);
  if (!still) return { ok: true, message: `No damage found in “${title}” any more.` };
  if (still.unopened) return { ok: false, message: stillUnopened(title) };
  return { ok: false, message: `“${title}” still can't be read at ${breakSummary(still).first}.` };
}
