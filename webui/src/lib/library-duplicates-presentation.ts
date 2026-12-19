import { countLabel } from "./count-label";
import { formatLocalDateTime } from "./dates";
import { formatDuration } from "./playlists";
import type { DuplicateAction, DuplicateCopy, DuplicateGroup, QuarantineEntry } from "./library-duplicates";

type Tone = "ok" | "warn" | "stop" | "neutral" | "info";
export type DuplicateFilter = "all" | "movable" | "manual" | "held";

/** The folder, inside the library folder Allstarr adds songs to, where moved copies wait. Media servers skip it. */
export const holdingFolder = ".allstarr-quarantine";

const evidence: Record<DuplicateGroup["evidence"][number], { label: string; detail: string }> = {
  isrc: { label: "Same ISRC", detail: "The files carry the same recording code (ISRC)." },
  musicbrainz: { label: "Same MusicBrainz recording", detail: "MusicBrainz tags name the same recording." },
  audio: { label: "Identical audio", detail: "The audio in the files is byte for byte the same." },
  tags: {
    label: "Same title, artist and length",
    detail: "Title and artist match, and the lengths are within two seconds.",
  },
};

/** Why the copies count as one song, in words; a reason this version doesn't know is left out. */
export function duplicateEvidence(group: Pick<DuplicateGroup, "evidence">) {
  return group.evidence.filter(item => item in evidence).map(item => ({ id: item, ...evidence[item] }));
}

const actions: Record<DuplicateAction, { label: string; tone: Tone }> = {
  keep: { label: "Keep", tone: "ok" },
  quarantine: { label: "Move aside", tone: "info" },
  manual: { label: "For you to decide", tone: "warn" },
};

/** The planned action's chip. Anything this version doesn't know is yours to decide, the one that changes nothing. */
export function copyAction(action: string) {
  return actions[action as DuplicateAction] ?? actions.manual;
}

export function groupPlan(group: Pick<DuplicateGroup, "copies">) {
  const movable = group.copies.filter(copy => copy.action === "quarantine").length;
  const manual = group.copies.filter(copy => copy.action !== "keep" && copy.action !== "quarantine").length;
  return { movable, manual };
}

/** The row chip: what Allstarr can do for this song, or that the rest is up to you. */
export function groupChip(group: Pick<DuplicateGroup, "copies">): { label: string; tone: Tone } {
  const { movable, manual } = groupPlan(group);
  if (movable && manual) return { label: `${movable} to move, ${manual} for you to decide`, tone: "info" };
  if (movable) return { label: movable === 1 ? "1 to move aside" : `${movable} to move aside`, tone: "info" };
  return { label: "Kept for you to decide", tone: "warn" };
}

export function groupSubtitle(group: Pick<DuplicateGroup, "artist" | "copies">) {
  return `${group.artist || "Unknown artist"} · ${countLabel(group.copies.length, "copy", "copies")}`;
}

export function filterCounts(
  groups: readonly DuplicateGroup[],
  held: readonly QuarantineEntry[],
): Record<DuplicateFilter, number> {
  return {
    all: groups.length,
    movable: groups.filter(group => groupPlan(group).movable > 0).length,
    manual: groups.filter(group => groupPlan(group).manual > 0).length,
    held: held.filter(entry => !entry.restoredAt).length,
  };
}

export const filterLabels: { id: DuplicateFilter; label: string }[] = [
  { id: "all", label: "All" },
  { id: "movable", label: "Can move aside" },
  { id: "manual", label: "Kept for you to decide" },
  { id: "held", label: "Held copies" },
];

/** Held copies still wait in the holding folder; restored ones are history, listed under All only. */
export function heldEntries(held: readonly QuarantineEntry[], filter: DuplicateFilter) {
  if (filter === "held") return held.filter(entry => !entry.restoredAt);
  return filter === "all" ? held.filter(entry => entry.restoredAt) : [];
}

export function filterGroups(groups: readonly DuplicateGroup[], filter: DuplicateFilter) {
  if (filter === "movable") return groups.filter(group => groupPlan(group).movable > 0);
  if (filter === "manual") return groups.filter(group => groupPlan(group).manual > 0);
  return filter === "held" ? [] : [...groups];
}

export function fileName(path: string) {
  return path.replace(/\\/g, "/").replace(/\/+$/, "").split("/").at(-1) || path;
}

/** One copy's facts, labelled for people: where it is, what it is, and what holds on to it. */
export function copyFacts(copy: DuplicateCopy) {
  return [
    { label: "File", value: copy.filePath },
    { label: "Format", value: copy.format ? copy.format.toUpperCase() : "Unknown" },
    {
      label: "Length",
      value: copy.durationMilliseconds == null ? "Unknown" : formatDuration(copy.durationMilliseconds),
    },
    ...(copy.album ? [{ label: "Album", value: copy.album }] : []),
    { label: "Added by", value: copy.placedByAllstarr ? "Allstarr" : "Your library (not Allstarr)" },
    {
      label: "Playlists",
      value: copy.playlistUses
        ? `Used ${copy.playlistUses === 1 ? "once" : `${copy.playlistUses.toLocaleString()} times`}`
        : "Not used",
    },
    ...(copy.chosen ? [{ label: "Chosen", value: "Someone picked this copy for a match" }] : []),
  ];
}

/** The short line under a copy's name in the side panel. */
export function copySummary(copy: DuplicateCopy) {
  return [
    copy.format ? copy.format.toUpperCase() : "",
    copy.durationMilliseconds == null ? "" : formatDuration(copy.durationMilliseconds),
    copy.placedByAllstarr ? "Added by Allstarr" : "From your library",
  ]
    .filter(Boolean)
    .join(" · ");
}

/** What the in-page confirmation says will happen, copy by copy, before anything moves. */
export function quarantinePlan(group: DuplicateGroup) {
  const moving = group.copies.filter(copy => copy.action === "quarantine");
  const kept = group.copies.find(copy => copy.action === "keep") ?? group.copies[0];
  const manual = group.copies.filter(copy => copy.action !== "keep" && copy.action !== "quarantine");
  const count = countLabel(moving.length, "copy", "copies");
  return {
    title: `Move ${count} of ${group.title} aside?`,
    confirmLabel: `Move ${count} aside`,
    moves: moving.map(copy => ({
      id: copy.libraryTrackId,
      from: copy.filePath,
      to: `${holdingFolder}/…/${fileName(copy.filePath)}`,
    })),
    where: `${moving.length === 1 ? "It goes" : "They go"} into ${holdingFolder}, a hidden folder at the top of the library folder Allstarr adds songs to, with ${moving.length === 1 ? "its" : "their"} lyrics file if there is one. Media servers don't look there, so the media server stops listing ${moving.length === 1 ? "that copy" : "those copies"} after its next library scan.`,
    follows: `Playlists, matches, plays and hearts that use ${moving.length === 1 ? "it" : "them"} switch to the copy that's kept${kept ? `: ${kept.filePath}` : ""}.`,
    safe: `Nothing is deleted. You can restore ${moving.length === 1 ? "it" : "them"} from Held copies at any time.`,
    untouched: manual.length
      ? `${countLabel(manual.length, "copy", "copies")} from your library ${manual.length === 1 ? "stays" : "stay"} where ${manual.length === 1 ? "it is" : "they are"}. Allstarr never changes those files.`
      : "",
  };
}

/** How a quarantine came out, compared with what was planned. */
export function quarantineOutcome(title: string, planned: number, moved: number) {
  if (moved === planned)
    return {
      ok: true,
      message: `Moved ${countLabel(moved, "copy", "copies")} of ${title} to the holding folder. Restore ${moved === 1 ? "it" : "them"} from Held copies if you change your mind.`,
    };
  if (!moved)
    return {
      ok: false,
      message: `Nothing was moved: the ${planned === 1 ? "copy has" : "copies have"} changed on disk since the list was made. Check again and look at ${title} once more.`,
    };
  return {
    ok: false,
    message: `Moved ${moved} of ${planned} copies of ${title}. The others changed on disk since the list was made; check again to see them.`,
  };
}

export function heldSubtitle(entry: Pick<QuarantineEntry, "artist" | "album">) {
  return [entry.artist || "Unknown artist", entry.album].filter(Boolean).join(" · ");
}

export function heldState(entry: Pick<QuarantineEntry, "restoredAt">): { label: string; tone: Tone } {
  return entry.restoredAt ? { label: "Restored", tone: "ok" } : { label: "Held", tone: "info" };
}

export function heldWhen(
  entry: Pick<QuarantineEntry, "quarantinedAt" | "restoredAt">,
  options: Parameters<typeof formatLocalDateTime>[2] = {},
) {
  return entry.restoredAt
    ? `Restored ${formatLocalDateTime(entry.restoredAt, "at an unknown time", options)}`
    : `Moved aside ${formatLocalDateTime(entry.quarantinedAt, "at an unknown time", options)}`;
}

export function statusItems(counts: { groups: number; canQuarantine: number; leftForYou: number; held: number }) {
  return [
    { label: `${countLabel(counts.groups, "song")} with more than one copy`, emphasis: true },
    { label: `${countLabel(counts.canQuarantine, "copy", "copies")} Allstarr can move aside` },
    { label: `${countLabel(counts.leftForYou, "copy", "copies")} kept for you to decide` },
    ...(counts.held ? [{ label: `${counts.held.toLocaleString()} in the holding folder` }] : []),
  ];
}
