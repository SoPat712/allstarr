import type {
  FollowedReleaseLabelStatus,
  ReleaseFollowRule,
  ReleaseInboxEntry,
  ReleaseRulePreview,
  UpcomingRelease,
} from "$lib/api";
import { countLabel } from "$lib/count-label";
import { relativeTime } from "$lib/activity";

export const releaseKinds = [
  { id: "album", label: "Albums", plural: "albums" },
  { id: "ep", label: "EPs", plural: "EPs" },
  { id: "single", label: "Singles", plural: "singles" },
] as const;

export const releaseSwitches = [
  { id: "includeLive", label: "Live recordings" },
  { id: "includeRemixes", label: "Remixes" },
  { id: "includeCompilations", label: "Compilations" },
] as const;

function list(names: string[]) {
  if (names.length <= 1) return names.join("");
  return `${names.slice(0, -1).join(", ")} and ${names.at(-1)}`;
}

/** One line for a rule, as the followed artist list shows it. */
export function ruleSummary(rule: ReleaseFollowRule) {
  if (rule.action !== "addToLibrary") return "Lists new releases";
  const kinds = releaseKinds.filter(kind => rule.types.includes(kind.id)).map(kind => kind.plural);
  return kinds.length === releaseKinds.length
    ? "Adds every new release to your library"
    : `Adds new ${list(kinds)} to your library`;
}

export function sameRule(a: ReleaseFollowRule | null | undefined, b: ReleaseFollowRule | null | undefined) {
  if (!a || !b) return a == b;
  return (
    a.action === b.action &&
    a.includeLive === b.includeLive &&
    a.includeRemixes === b.includeRemixes &&
    a.includeCompilations === b.includeCompilations &&
    releaseKinds.every(kind => a.types.includes(kind.id) === b.types.includes(kind.id))
  );
}

/** Why a release would be left out of a rule's additions. */
export function skipReason(reason?: string | null) {
  return (
    (
      {
        type: "Type not added",
        edition: "Another edition",
        covered: "Already in your library",
        live: "Live recording",
        remix: "Remix",
        compilation: "Compilation",
        reissue: "Reissue",
        appearance: "Guest appearance",
        "date-unknown": "Date unavailable",
      } as Record<string, string>
    )[reason ?? ""] ?? "Left out"
  );
}

/**
 * A preview split the way the rule acts: added and skipped when it adds to the library; when it only lists releases,
 * the kinds it would not add are still listed, so only what New releases leaves out is set apart.
 */
export function previewGroups(preview: ReleaseRulePreview) {
  if (preview.rule.action === "addToLibrary")
    return { kept: preview.added, keptTitle: "Would be added", left: preview.skipped, leftTitle: "Would be skipped" };
  const typeOnly = preview.skipped.filter(item => item.reason === "type");
  const kept = [...preview.added, ...typeOnly].sort((a, b) => (b.releaseDate ?? "").localeCompare(a.releaseDate ?? ""));
  return {
    kept,
    keptTitle: "Would be listed",
    left: preview.skipped.filter(item => item.reason !== "type"),
    leftTitle: "Would be left out",
  };
}

function plainDate(value: string) {
  const match = /^(\d{4})-(\d{2})(?:-(\d{2}))?$/.exec(value);
  if (!match) return null;
  const date = new Date(Number(match[1]), Number(match[2]) - 1, Number(match[3] ?? 1));
  return Number.isFinite(date.getTime()) ? date : null;
}

/** An announced date: a known day, or only its month while the day isn't announced yet. */
export function upcomingWhen(release: Pick<UpcomingRelease, "releaseDate" | "datePrecision">, now = new Date()) {
  const date = plainDate(release.releaseDate);
  if (!date) return "Date to be announced";
  if (release.datePrecision === "month" || release.releaseDate.length === 7)
    return `${date.toLocaleDateString("en-US", { month: "long", year: "numeric" })}, day to be announced`;
  return date.toLocaleDateString("en-US", {
    weekday: "short",
    month: "short",
    day: "numeric",
    ...(date.getFullYear() === now.getFullYear() ? {} : { year: "numeric" }),
  });
}

export function upcomingType(release: Pick<UpcomingRelease, "type" | "secondaryTypes">) {
  const base =
    ({ album: "Album", ep: "EP", single: "Single" } as Record<string, string>)[release.type.toLowerCase()] ?? "Release";
  const extra = (release.secondaryTypes ?? []).map(value => value.trim()).filter(Boolean);
  return extra.length ? `${base} · ${extra.join(", ")}` : base;
}

/** What the followed label list says about the last label check. */
export function labelStatus(label: FollowedReleaseLabelStatus) {
  if (label.status === "unknown" || !label.checkedAt) return "Not checked yet";
  const checked = `checked ${relativeTime(label.checkedAt)}`;
  const releases = countLabel(label.releases, "new release");
  return label.status === "partial"
    ? `${releases} so far · some couldn't be read, ${checked}`
    : `${releases} · ${checked}`;
}

/** A release's other editions, with a short name for each. */
export function editionNames(entry: Pick<ReleaseInboxEntry, "editions">) {
  return (entry.editions ?? []).map(edition => ({ entry: edition, name: edition.edition || edition.title }));
}
