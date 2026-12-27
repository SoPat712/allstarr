import type { MatchTarget } from "./api";
import { formatSampleRate } from "./downloads";
import { formatSize } from "./format-size";
import { formatDuration } from "./playlists";
import type { LyricLine, ReplacementFile, ReplacementReason, SongRating, SongReplacement } from "./song-replacements";

export const reasonOptions: { value: ReplacementReason; label: string; description: string }[] = [
  { value: "clean", label: "It's the clean version", description: "Explicit versions come first below." },
  { value: "version", label: "I want another version", description: "Another recording, mix or edition." },
  { value: "damaged", label: "The file is damaged", description: "The same recording again, from a good file." },
];

/** Where the replace page opens with a song already picked. The words find it again when its row has changed. */
export function replaceHref(
  song: { id?: string | null; title: string; artist?: string | null },
  reason?: ReplacementReason,
) {
  const query = new URLSearchParams({ find: [song.title, song.artist].filter(Boolean).join(" ") });
  if (song.id) query.set("track", song.id);
  if (reason) query.set("reason", reason);
  return `#/library/replace?${query}`;
}

export function replacementChip(item: Pick<SongReplacement, "state" | "canRetry" | "oldDeletedAt">): {
  label: string;
  tone: "ok" | "info" | "stop" | "neutral";
} {
  if (item.canRetry) return { label: "Stopped", tone: "stop" };
  switch (item.state) {
    case "ready":
      return { label: "Ready to compare", tone: "info" };
    case "replaced":
      return { label: item.oldDeletedAt ? "Replaced" : "Replaced, old file kept", tone: "ok" };
    case "replacing":
      return { label: "Replacing", tone: "neutral" };
    case "restoring":
      return { label: "Putting it back", tone: "neutral" };
    default:
      return { label: "Getting it ready", tone: "neutral" };
  }
}

export const ratingLabel = (rating: SongRating) =>
  rating === "explicit" ? "Explicit" : rating === "clean" ? "Clean" : "Not marked";

export function soundLabel(file: ReplacementFile) {
  return [
    (file.codec || file.format).toUpperCase(),
    file.bitDepth ? `${file.bitDepth}-bit` : "",
    file.sampleRate ? `${formatSampleRate(file.sampleRate)} kHz` : "",
    !file.bitDepth && file.bitrate
      ? `${Math.round(file.bitrate > 10_000 ? file.bitrate / 1000 : file.bitrate)} kbps`
      : "",
  ]
    .filter(Boolean)
    .join(" · ");
}

/** What the sound check found, when it is something to know before choosing the new file. */
export function soundWarning(check: string | null | undefined) {
  if (check === "upsampled")
    return "The new file looks blown up from a lower quality, so it isn't as good as its numbers say.";
  if (check === "padded-bit-depth") return "The new file's extra bits are empty, so it is really a 16-bit file.";
  if (check === "lossy-transcode-suspected")
    return "The new file looks converted from a compressed one, so it isn't truly lossless.";
  return "";
}

/** Said when somebody replaces a clean version and both files turn out to be one recording. */
export function sameRecordingNote(item: Pick<SongReplacement, "old" | "new" | "reason">) {
  return item.reason === "clean" && item.old?.isrc && item.old.isrc === item.new?.isrc
    ? "Both files have the same recording code, so yours may be this version already. Listen to both to be sure."
    : "";
}

export function comparisonRows(item: Pick<SongReplacement, "old" | "new">) {
  const { old, new: fresh } = item;
  const both = (label: string, of: (file: ReplacementFile) => string) => ({
    label,
    values: [old ? of(old) : "—", fresh ? of(fresh) : "—"],
  });
  return [
    both("Version", file => ratingLabel(file.rating)),
    both("Sound", soundLabel),
    both("Length", file => (file.durationSeconds ? formatDuration(file.durationSeconds * 1000) : "Unknown")),
    both("Size", file => formatSize(file.size)),
    both("Lyrics", file => (file.hasLyrics ? "In the file" : "None")),
    both("ISRC", file => file.isrc ?? "None"),
  ];
}

const plain = (text?: string | null) =>
  (text ?? "")
    .normalize("NFD")
    .replace(/\p{M}/gu, "")
    .toLowerCase()
    .replace(/[^\p{L}\p{N}]+/gu, " ")
    .trim();
const withoutNotes = (text?: string | null) =>
  plain((text ?? "").replace(/\s*[([].*$/u, "").replace(/ - .*$/u, "")) || plain(text);

/** Close enough to be the same edit of a song: services round, and add or cut a breath of silence. */
const SAME_LENGTH_MS = 2_000;

type Known = Pick<MatchTarget, "title" | "artist" | "album" | "isrc" | "durationMilliseconds">;
const sameIsrc = (song: Known, found: Known) =>
  Boolean(song.isrc && found.isrc && plain(song.isrc).replace(/ /g, "") === plain(found.isrc).replace(/ /g, ""));

function versionScore(song: Known, found: MatchTarget, reason: ReplacementReason) {
  let score = 0;
  if (plain(found.title) === plain(song.title)) score += 5;
  else if (withoutNotes(found.title) === withoutNotes(song.title)) score += 4;
  const [by, wanted] = [plain(found.artist), plain(song.artist)];
  if (by && wanted && (by.includes(wanted) || wanted.includes(by))) score += 5;
  if (withoutNotes(found.album) && withoutNotes(found.album) === withoutNotes(song.album)) score += 2;
  const near =
    song.durationMilliseconds != null &&
    found.durationMilliseconds != null &&
    Math.abs(song.durationMilliseconds - found.durationMilliseconds) <= SAME_LENGTH_MS;
  if (near && reason !== "version") score += 1;
  if (reason === "clean") score += found.isExplicit === true ? 3 : found.isExplicit === false ? -2 : 0;
  // The same recording is what a damaged file needs, and the one thing somebody after another version has already.
  if (sameIsrc(song, found)) score += reason === "damaged" ? 6 : -4;
  return score;
}

/** The versions found on the services, the likeliest for this reason first; equal ones keep the source order. */
export function orderVersions(song: Known, found: readonly MatchTarget[], reason: ReplacementReason) {
  return found
    .filter(item => item.externalProvider && item.externalId)
    .map((item, index) => ({ item, index, score: versionScore(song, item, reason) }))
    .sort(
      (a, b) =>
        b.score - a.score ||
        (a.item.routingPriority ?? Infinity) - (b.item.routingPriority ?? Infinity) ||
        a.index - b.index,
    )
    .map(({ item }) => item);
}

/** How a version differs from the file somebody has, in a few words. */
export function versionNotes(song: Known, found: MatchTarget) {
  const notes: string[] = [];
  if (sameIsrc(song, found)) notes.push("Same recording as yours");
  if (found.durationMilliseconds != null) {
    const length = formatDuration(found.durationMilliseconds);
    const difference =
      song.durationMilliseconds == null
        ? 0
        : Math.round((found.durationMilliseconds - song.durationMilliseconds) / 1000);
    notes.push(
      Math.abs(difference) * 1000 <= SAME_LENGTH_MS
        ? length
        : `${length}, ${Math.abs(difference)} s ${difference > 0 ? "longer" : "shorter"}`,
    );
  }
  return notes.join(" · ");
}

/** The line being sung: the last one that has started. -1 before the first. */
export function currentLine(lines: readonly LyricLine[], milliseconds: number) {
  let current = -1;
  for (let index = 0; index < lines.length && lines[index].startMilliseconds <= milliseconds; index++) current = index;
  return current;
}

/** A line cut into its timed words and what stands between them. */
export function lineParts(line: LyricLine) {
  const parts: { text: string; start: number | null }[] = [];
  let at = 0;
  for (const cue of line.cues ?? []) {
    if (cue.position < at || cue.endPosition > line.text.length || cue.endPosition <= cue.position) continue;
    if (cue.position > at) parts.push({ text: line.text.slice(at, cue.position), start: null });
    parts.push({ text: line.text.slice(cue.position, cue.endPosition), start: cue.startMilliseconds });
    at = cue.endPosition;
  }
  if (at < line.text.length) parts.push({ text: line.text.slice(at), start: null });
  return parts;
}
