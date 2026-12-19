import { countLabel } from "./count-label";
import { formatLocalDateTime } from "./dates";
import { formatDuration } from "./playlists";
import { sourceName } from "./library-promotion-presentation";
import type { BetterCopy, BetterCopyScan } from "./library-better-copies";

type Tone = "ok" | "warn" | "stop" | "neutral" | "info";
export type BetterCopyFilter = "review" | "waiting" | "working" | "done" | "dismissed";

export const filterLabels: { id: BetterCopyFilter; label: string }[] = [
  { id: "review", label: "To review" },
  { id: "waiting", label: "Waiting" },
  { id: "working", label: "Replacing" },
  { id: "done", label: "Done" },
  { id: "dismissed", label: "Dismissed" },
];

/** Which tab a proposal belongs to: yours to decide, someone else's (or by hand), being replaced, finished or dismissed. */
export function filterOf(copy: Pick<BetterCopy, "state" | "canApprove">): BetterCopyFilter {
  switch (copy.state) {
    case "proposed":
      return copy.canApprove ? "review" : "waiting";
    case "approved":
    case "replacing":
      return "working";
    case "dismissed":
      return "dismissed";
    default:
      return "done";
  }
}

export function filterCounts(copies: readonly BetterCopy[]): Record<BetterCopyFilter, number> {
  const counts: Record<BetterCopyFilter, number> = { review: 0, waiting: 0, working: 0, done: 0, dismissed: 0 };
  for (const copy of copies) counts[filterOf(copy)]++;
  return counts;
}

export const filterCopies = (copies: readonly BetterCopy[], filter: BetterCopyFilter) =>
  copies.filter(copy => filterOf(copy) === filter);

/** The first tab with something in it, so the page opens where there is work. */
export function firstFilter(copies: readonly BetterCopy[]): BetterCopyFilter {
  const counts = filterCounts(copies);
  return filterLabels.find(item => counts[item.id] > 0)?.id ?? "review";
}

const waitingFor: Record<string, string> = {
  listener: "Waiting for the person who added it",
  administrator: "Waiting for an administrator",
};

export function stateChip(copy: Pick<BetterCopy, "state" | "canApprove" | "replaceable" | "approvalFrom">): {
  label: string;
  tone: Tone;
} {
  switch (copy.state) {
    case "proposed":
      if (!copy.replaceable) return { label: "Replace by hand", tone: "neutral" };
      return copy.canApprove
        ? { label: "Better copy found", tone: "info" }
        : { label: waitingFor[copy.approvalFrom] ?? "Waiting", tone: "neutral" };
    case "approved":
      return { label: "Approved", tone: "info" };
    case "replacing":
      return { label: "Replacing…", tone: "info" };
    case "replaced":
      return { label: "Replaced", tone: "ok" };
    case "restored":
      return { label: "Original back", tone: "neutral" };
    case "failed":
      return { label: "Didn't work", tone: "warn" };
    case "dismissed":
      return { label: "Dismissed", tone: "neutral" };
    default:
      return { label: copy.state, tone: "neutral" };
  }
}

export const qualityChange = (copy: Pick<BetterCopy, "current" | "proposed">) =>
  `${copy.current.label} → ${copy.proposed.label}`;

export function subtitle(copy: Pick<BetterCopy, "artist" | "album" | "ownerName">) {
  return [copy.artist || "Unknown artist", copy.album, copy.ownerName ? `added by ${copy.ownerName}` : null]
    .filter(Boolean)
    .join(" · ");
}

const evidenceText: Record<string, string> = {
  identity: "The service links this copy to the same recording.",
  isrc: "Both carry the same recording code (ISRC).",
  duration: "The lengths match within three seconds.",
};
const evidenceLabel: Record<string, string> = {
  identity: "Same recording",
  isrc: "Same ISRC",
  duration: "Same length",
};

/** Why the copy is the same song, in words; a reason this version doesn't know is left out. */
export const evidence = (copy: Pick<BetterCopy, "evidence">) =>
  copy.evidence
    .filter(item => evidenceLabel[item])
    .map(item => ({ id: item, label: evidenceLabel[item], detail: evidenceText[item] }));

export function fileName(path: string) {
  const parts = path.split(/[\\/]/);
  return parts[parts.length - 1] || path;
}

/** The facts the side panel compares, now and after. */
export function comparison(copy: BetterCopy) {
  const length = (value: number | null) => (value ? formatDuration(value) : "Unknown");
  return [
    { label: "Quality", now: copy.current.label, after: copy.proposed.label },
    { label: "Length", now: length(copy.durationMilliseconds), after: length(copy.proposedDurationMilliseconds) },
  ];
}

/** What approving does, said before anything happens. */
export function approvalPlan(copy: BetterCopy, service = sourceName(copy.providerId)) {
  return {
    title: `Replace ${copy.title} with the ${copy.proposed.label} copy?`,
    steps: [
      `Allstarr downloads the copy from ${service} and checks it plays all the way through, has the same length, and really is ${copy.proposed.label} rather than a lower quality converted up.`,
      "It copies your tags and cover onto it, then puts it where the current file is.",
      `The current file, ${fileName(copy.filePath)}, moves to the holding folder in your library folder. Nothing is deleted, and Restore puts it back.`,
      "Playlists, plays and hearts move to the new file. If any check fails, nothing changes.",
    ],
    confirmLabel: "Approve and replace",
  };
}

export function scanLine(scan: BetterCopyScan, options: Parameters<typeof formatLocalDateTime>[2] = {}) {
  if (scan.running) return "Checking your library for better copies…";
  const last = scan.lastScanAt
    ? `Last checked ${formatLocalDateTime(scan.lastScanAt, "at an unknown time", options)}`
    : "Not checked yet";
  const next = scan.nextScanAt ? `; next check ${formatLocalDateTime(scan.nextScanAt, "soon", options)}` : "";
  return `${last}${next}.`;
}

export function statusItems(counts: Record<BetterCopyFilter, number>) {
  return [
    { label: `${countLabel(counts.review, "song")} to review`, emphasis: true },
    ...(counts.waiting ? [{ label: `${counts.waiting.toLocaleString()} waiting for someone else or by hand` }] : []),
    ...(counts.working ? [{ label: `${counts.working.toLocaleString()} being replaced` }] : []),
    ...(counts.done ? [{ label: `${counts.done.toLocaleString()} done` }] : []),
  ];
}
