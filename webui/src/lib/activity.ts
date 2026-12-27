import { countLabel } from "./count-label";
import { formatLocalDateTime } from "./dates";
import type { ActivityItem, Job, JobAttempt, PlayTrace } from "./api";

export type ActivityFilters = {
  query: string;
  category: string;
  provider: string;
  problemsOnly: boolean;
};

export const activityCategories = [
  { id: "listening", label: "Listening", kinds: ["streaming", "scrobble"] },
  { id: "playlists", label: "Playlists", kinds: ["playlist"] },
  { id: "matching", label: "Matching", kinds: ["matching", "library"] },
  { id: "sources", label: "Sources", kinds: ["provider_health", "extension"] },
  { id: "system", label: "System", kinds: ["job", "caching", "administration"] },
] as const;

export function activityCategory(kind: string) {
  return activityCategories.find(category => (category.kinds as readonly string[]).includes(kind))?.id ?? "system";
}

export function isProblem(item: ActivityItem) {
  const severity = (item.severity || "info").toLowerCase();
  return severity === "error" || severity === "warning" || outcomeClass(item.state) === "rejected";
}

/** Plumbing that succeeded: useful when asked for, noise in a list of what happened. */
export function isRoutineActivity(item: ActivityItem) {
  if (item.isRoutine !== undefined) return item.isRoutine;
  const routine =
    /background.?task|runtime settings source use|record[\s_-]+(?:a[\s_-]+)?listen|playback\.signal|track.?identity|canonical.?recording|history.?resolution/i.test(
      item.label,
    );
  const waiting = ["pending", "waiting", "deferred", "retryscheduled"].includes(
    item.state.toLowerCase().replaceAll(/[-_ ]/g, ""),
  );
  const automatic = [
    "track-match.rematch",
    "automatic.review",
    "recording.odesli.enrich",
    "recording.library-link",
    "library-recording-link.complete",
    "track.create",
    "track.update",
  ].includes(item.action ?? "");
  return !isProblem(item) && (routine || waiting || automatic);
}

export function dayLabel(value: string, now = new Date(), options: { weekday?: boolean } = {}) {
  const date = new Date(value);
  if (Number.isNaN(date.getTime())) return "Earlier";
  const startOfDay = (input: Date) => new Date(input.getFullYear(), input.getMonth(), input.getDate()).getTime();
  const days = Math.round((startOfDay(now) - startOfDay(date)) / 86_400_000);
  if (days === 0) return "Today";
  if (days === 1) return "Yesterday";
  return new Intl.DateTimeFormat(undefined, {
    weekday: days < 7 && options.weekday !== false ? "long" : undefined,
    month: "long",
    day: "numeric",
    year: date.getFullYear() === now.getFullYear() ? undefined : "numeric",
  }).format(date);
}

export type ActivityGroup = {
  key: string;
  operationKey: string;
  entries: ActivityItem[];
  title: string;
};

const displayWords = [
  "ISRC",
  "LRC",
  "ID",
  "API",
  "URL",
  "OIDC",
  "Jellyfin",
  "Navidrome",
  "Subsonic",
  "Apple Music",
  "Spotify",
  "Deezer",
  "Qobuz",
  "Tidal",
  "YouTube Music",
  "YouTube",
  "SoundCloud",
  "Last.fm",
  "ListenBrainz",
  "AudioMuse",
  "SpicyLyrics",
  "MusicBrainz",
  "LRCLib",
  "Amazon Music",
  "Musixmatch",
  "Genius",
  "Multi-Scrobbler",
  "Koito",
  "Maloja",
  "Allstarr",
];
const wordCode = (value: string) =>
  value
    .replaceAll(/([A-Z]+)([A-Z][a-z])/g, "$1 $2")
    .replaceAll(/([a-z])([A-Z])/g, "$1 $2")
    .replaceAll(/[-_.]+/g, " ")
    .toLowerCase();
const displayWordPatterns = displayWords.map(word => ({
  word,
  pattern: new RegExp(`\\b${wordCode(word).split(" ").join(" ?")}\\b`, "gi"),
}));

export function humanize(value?: string | null) {
  if (!value) return "Unknown";
  if (value.toLowerCase() === "deferred") return "Waiting";
  let sentence = wordCode(value.replace(/reviewrequired/gi, "review required")).trim();
  sentence = sentence.replace(/^./, letter => letter.toUpperCase());
  for (const { word, pattern } of displayWordPatterns) sentence = sentence.replace(pattern, word);
  return sentence;
}

export function relativeTime(value?: string | null, fallback = "Not checked") {
  if (!value) return fallback;
  const seconds = Math.round((new Date(value).getTime() - Date.now()) / 1_000);
  if (!Number.isFinite(seconds)) return fallback;
  const formatter = new Intl.RelativeTimeFormat(undefined, { numeric: "auto" });
  if (Math.abs(seconds) < 60) return formatter.format(seconds, "second");
  const minutes = Math.round(seconds / 60);
  if (Math.abs(minutes) < 60) return formatter.format(minutes, "minute");
  const hours = Math.round(minutes / 60);
  if (Math.abs(hours) < 24) return formatter.format(hours, "hour");
  return formatter.format(Math.round(hours / 24), "day");
}

export function filterActivity(items: ActivityItem[], filters: ActivityFilters) {
  const query = filters.query.trim().toLowerCase();
  const jobs = new Map<string, ActivityItem[]>();
  for (const item of items) {
    const key = activityJobKey(item);
    if (key) jobs.set(key, [...(jobs.get(key) ?? []), item]);
  }
  const matches = (item: ActivityItem) => {
    if (filters.category && activityCategory(item.kind) !== filters.category) return false;
    if (filters.provider && item.providerId !== filters.provider) return false;
    return (
      !query ||
      [
        item.actorDisplayName,
        item.label,
        item.detail,
        item.source,
        item.providerId,
        item.playlistName,
        item.correlationId,
        item.sourceTitle,
        item.targetTitle,
        item.jobId,
        item.recovery,
      ].some(value => value?.toLowerCase().includes(query))
    );
  };
  return items.filter(item => {
    const family = jobs.get(activityJobKey(item));
    const latest = family?.toSorted((a, b) => b.occurredAt.localeCompare(a.occurredAt))[0] ?? item;
    if (filters.problemsOnly && !isProblem(latest)) return false;
    return family ? family.some(matches) : matches(item);
  });
}

function listenReceipt(item: ActivityItem) {
  return (
    item.kind === "scrobble" ||
    (item.kind === "job" && /^(?:Record a listen|playback\.signal(?:\.process)?)$/i.test(item.label))
  );
}

function activityJobKey(item: ActivityItem) {
  return item.jobId ? `${item.actorUserId ?? "household"}|job:${item.jobId.toLowerCase().replaceAll("-", "")}` : "";
}

export function mergeActivity(current: ActivityItem[], incoming: ActivityItem[]) {
  return [...new Map([...current, ...incoming].map(item => [item.id, item])).values()].toSorted(
    (left, right) => right.occurredAt.localeCompare(left.occurredAt) || right.id.localeCompare(left.id),
  );
}

export function groupActivity(items: ActivityItem[]) {
  const groups: ActivityGroup[] = [];
  const operations = new Map<string, ActivityGroup>();
  for (const item of items) {
    const jobKey = activityJobKey(item);
    const listenKey =
      listenReceipt(item) && item.correlationId
        ? `${item.actorUserId ?? "household"}|listen:${item.correlationId}`
        : "";
    const correlated = Boolean(listenKey || jobKey || (item.correlationId && item.action));
    const operationKey =
      listenKey ||
      jobKey ||
      (correlated ? `${item.actorUserId ?? "household"}|${item.correlationId}|${item.action}` : item.id);
    const group = correlated ? operations.get(operationKey) : undefined;
    if (group) {
      const duplicate = group.entries.some(
        entry =>
          entry.label === item.label &&
          entry.state === item.state &&
          entry.detail === item.detail &&
          entry.action === item.action,
      );
      if (!duplicate) group.entries.push(item);
      group.entries.sort((a, b) => b.occurredAt.localeCompare(a.occurredAt));
      group.title = groupTitle(group.entries);
    } else {
      const created = {
        key: operationKey,
        operationKey,
        entries: [item],
        title: item.kind === "job" || activityJobKey(item) ? activityHeadline(item) : humanize(item.label),
      };
      groups.push(created);
      if (correlated) operations.set(operationKey, created);
    }
  }
  const consolidated: ActivityGroup[] = [];
  for (const group of groups) {
    const previous = consolidated.at(-1);
    if (previous && canConsolidate(previous.entries, group.entries)) {
      previous.entries.push(...group.entries);
      previous.entries.sort((a, b) => b.occurredAt.localeCompare(a.occurredAt));
      const first = previous.entries[0];
      const count = new Set(previous.entries.map(entry => activityJobKey(entry) || entry.id)).size;
      const unit =
        first.kind === "playlist"
          ? "playlist"
          : first.kind === "matching" || first.kind === "caching" || first.action?.startsWith("recording.")
            ? "song"
            : first.jobId
              ? "task"
              : "event";
      previous.title =
        first.kind === "matching"
          ? groupTitle(previous.entries)
          : listenTitle(first, count) || `${activityHeadline(first)} · ${countLabel(count, unit)}`;
    } else consolidated.push(group);
  }
  // Library refreshes, scans and health checks repeat all day; while they keep succeeding the same way they fold into
  // their latest line of the day, so what differs stands out.
  const folded: ActivityGroup[] = [];
  const routine = new Map<string, ActivityGroup>();
  for (const group of consolidated) {
    const first = group.entries[0];
    const maintenance =
      first.kind === "library" ||
      first.action === "library.index" ||
      first.action === "health.smoke" ||
      first.label === "health.smoke";
    const key =
      maintenance && activityTone(groupOutcome(group.entries)) === "success"
        ? [
            new Date(first.occurredAt).toDateString(),
            first.kind,
            first.label,
            first.action,
            first.actorUserId,
            first.source,
            first.providerId,
            first.severity,
            first.detail,
          ].join("|")
        : "";
    const kept = key ? routine.get(key) : undefined;
    if (!kept) {
      folded.push(group);
      if (key) routine.set(key, group);
      continue;
    }
    kept.entries.push(...group.entries);
    kept.title = `${activityHeadline(kept.entries[0])} · ${countLabel(new Set(kept.entries.map(entry => activityJobKey(entry) || entry.id)).size, "time")}`;
  }
  return folded;
}

function canConsolidate(left: ActivityItem[], right: ActivityItem[]) {
  const first = left[0],
    next = right[0];
  if (
    first.kind !== next.kind ||
    first.label !== next.label ||
    first.action !== next.action ||
    first.actorUserId !== next.actorUserId ||
    first.source !== next.source ||
    first.providerId !== next.providerId ||
    groupOutcome(left) === "mixed" ||
    groupOutcome(left) !== groupOutcome(right) ||
    groupSeverity(left) !== groupSeverity(right)
  )
    return false;
  const times = [...left, ...right].map(entry => Date.parse(entry.occurredAt));
  return Math.max(...times) - Math.min(...times) <= 10 * 60_000;
}

function groupTitle(entries: ActivityItem[]) {
  if (entries.length === 1 || activityJobKey(entries[0])) return activityHeadline(entries[0]);
  const first = entries[0];
  if (first.kind === "matching") {
    const accepted = entries.every(item => ["accepted", "pinned"].includes(item.state.toLowerCase()));
    const playlists = new Set(entries.map(item => item.playlistName).filter(Boolean));
    return (
      `${accepted ? "Matched" : "Checked"} ${countLabel(entries.length, "song")}` +
      (playlists.size ? ` in ${countLabel(playlists.size, "playlist")}` : "")
    );
  }
  if (first.kind === "playlist") return `${humanize(first.label)} · ${countLabel(entries.length, "playlist")}`;
  return listenTitle(first, entries.length) || `${humanize(first.label)} · ${countLabel(entries.length, "event")}`;
}

export function groupOutcome(entries: ActivityItem[]) {
  if (entries.every(listenReceipt) && entries.some(item => item.kind === "scrobble")) {
    const receipts = entries.filter(item => item.kind === "scrobble");
    if (receipts.every(item => activityTone(item.state) === "success")) return "delivered";
  }
  if (activityJobKey(entries[0])) return entries[0].state.toLowerCase();
  const states = uniqueStates(entries.map(item => item.state));
  return states.length === 1 ? states[0] : "mixed";
}

export function groupSeverity(entries: ActivityItem[]) {
  if (activityJobKey(entries[0])) return entries[0].severity || "info";
  const severities = uniqueStates(entries.map(item => item.severity || "info"));
  return severities.includes("error") ? "error" : severities.includes("warning") ? "warning" : "info";
}

function uniqueStates(values: string[]) {
  return [...new Set(values.map(value => value.toLowerCase()))];
}

export function activityIcon(kind: string) {
  return (
    (
      {
        administration: "⚙",
        caching: "↓",
        extension: "◇",
        job: "↻",
        library: "♫",
        matching: "↔",
        playlist: "≡",
        provider_health: "♥",
        scrobble: "♪",
        streaming: "▶",
      } as Record<string, string>
    )[kind] ?? "•"
  );
}

export function activityLink(item: ActivityItem) {
  if (internalActivityLink(item.actionHref)) return item.actionHref!;
  if (validJobId(item.jobId)) return `#/activity?view=jobs&job=${encodeURIComponent(item.jobId!)}`;
  if (item.playlistLinkId) return `#/library/playlists?playlist=${encodeURIComponent(item.playlistLinkId)}`;
  if (item.kind === "caching") return "#/library/cached";
  if (item.kind === "matching") {
    const search = item.sourceTitle || item.sourceProviderTrackId || item.detail;
    return `#/library/matches?search=${encodeURIComponent(search)}`;
  }
  if (item.providerId && item.providerId !== "library")
    return `#/sources/services/${encodeURIComponent(item.providerId)}`;
  return null;
}

export function activityAction(item: ActivityItem, providerName: (id: string) => string) {
  const href = activityLink(item);
  if (!href) return null;
  if (internalActivityLink(item.actionHref) && item.actionLabel) return { href, label: item.actionLabel };
  if (validJobId(item.jobId)) return { href, label: "Open related work" };
  if (item.playlistLinkId) return { href, label: `Open ${item.playlistName || "playlist"}` };
  if (item.kind === "caching") return { href, label: "Open cached songs" };
  if (item.kind === "matching") return { href, label: "Review match" };
  return { href, label: `Open ${providerName(item.providerId ?? "")}` };
}

export function outcomeClass(state: string) {
  const tone = activityTone(state);
  return tone === "success" ? "accepted" : tone === "warning" ? "suggested" : tone === "danger" ? "rejected" : "";
}

export const jobNames: Record<string, string> = {
  "health.smoke": "Check music server",
  "health.cleanup": "Clean up earlier checks",
  "health.alert": "Send health alert",
  "storage.backup": "Back up database and keyring",
  "playlist.materialize": "Update playlist",
  "playback.signal": "Record a listen",
  "favorite.process": "Update favorites",
  "favorite.display-backfill": "Recover favorite details",
  "recording.kept-cleanup": "Remove unused kept copy",
  "recording.keep": "Keep a song",
  "playlist.retain-track": "Keep playlist song",
  "track-match.rematch": "Refresh matches",
  "library.index": "Refresh library index",
  "recording.library-link": "Link library songs to their recordings",
  "recording.musicbrainz.enrich": "Identify recording",
  "recording.odesli.enrich": "Find recording links",
  "library-artist.link": "Match an artist's songs",
  "library-artist.review": "Look for artists to review",
  "library-album.review": "Look for albums to review",
  "recording.tags.refresh": "Update song details",
  "listening.musicbrainz.enrich": "Identify listened song",
  "listening-history.import": "History import",
  "favorite.link-union": "Merge linked favorites",
  "downloads.quality-check": "Audio quality check",
  "extension.session.verify": "Verify source sign-in",
  "problem-alert.delivery": "Send problem alert",
  "recommendation.generate": "Generate recommendations",
  "playlist.provider-source-update": "Update source playlist",
  "storage.verify-files": "Verify stored files",
  "configuration.legacy-media": "Import existing media",
  "releases.poll": "New releases check",
  "library.refresh": "Library refresh",
  "library.promote": "Promote song to library",
  "library.replace-song": "Replace a song",
  "playback.signal.process": "Record a listen",
  "spotify-likes.import": "Import Spotify likes",
  "mixes.refresh": "Mix refresh",
  "collection.migrate": "Moving your music",
  compilation: "Compilation",
  "listening-history.resolve": "Find imported songs",
  "artistgrid.index": "Store ArtistGrid's lists for title search",
  "smart-playlist.materialize": "Update smart playlist",
};
export function jobName(type: string, displayName?: string | null) {
  return displayName?.trim() && !/^Background task$/i.test(displayName.trim())
    ? displayName.trim()
    : jobNames[type] || "Background task";
}
export function jobState(state: string) {
  const normalized = state.toLowerCase().replaceAll(/[-_ ]/g, "");
  return (
    (
      {
        pending: "Waiting",
        running: "Running",
        retryscheduled: "Retry scheduled",
        deferred: "Waiting",
        succeeded: "Completed",
        partiallysucceeded: "Partly done",
        failed: "Failed",
        cancelled: "Cancelled",
      } as Record<string, string>
    )[normalized] ?? humanize(state)
  );
}
export function progressPercent(completed?: number | null, total?: number | null) {
  return typeof total === "number" &&
    Number.isFinite(total) &&
    total > 0 &&
    typeof completed === "number" &&
    Number.isFinite(completed)
    ? Math.min(100, Math.max(0, Math.round((completed / total) * 100)))
    : null;
}

export type ActivityTone = "neutral" | "accent" | "success" | "warning" | "danger";
export function activityTone(state: string, severity = "info"): ActivityTone {
  const normalized = state.toLowerCase().replaceAll(/[-_ ]/g, "");
  if (["cancelled", "canceled", "superseded", "notchecked", "paused", "automatic"].includes(normalized))
    return "neutral";
  if (["failed", "rejected", "unhealthy", "unresolved", "error", "blocked", "unauthorized"].includes(normalized))
    return "danger";
  if (
    normalized.startsWith("skipped") ||
    normalized.startsWith("retry") ||
    [
      "ambiguous",
      "partial",
      "partiallysucceeded",
      "partialfailure",
      "conflict",
      "conflicted",
      "deferred",
      "interrupted",
      "suggested",
      "warning",
      "warn",
      "degraded",
      "needsattention",
      "needsreview",
      "sampleunavailable",
    ].includes(normalized)
  )
    return "warning";
  if (
    [
      "accepted",
      "delivered",
      "healthy",
      "pinned",
      "succeeded",
      "success",
      "passed",
      "partlychecked",
      "completed",
      "verified",
      "placed",
      "saved",
      "resolved",
      "ok",
      "updated",
      "released",
      "created",
      "enriched",
      "merged",
      "alreadylinked",
      "concurrentexisting",
      "rematched",
      "republished",
    ].includes(normalized)
  )
    return "success";
  if (
    ["running", "inprogress", "started", "pending", "waiting", "queued", "scheduled", "checking", "active"].includes(
      normalized,
    )
  )
    return "accent";
  return severity.toLowerCase() === "error"
    ? "danger"
    : ["warning", "warn"].includes(severity.toLowerCase())
      ? "warning"
      : "neutral";
}
export function validJobId(value?: string | null) {
  return Boolean(
    value && /^(?:[0-9a-f]{32}|[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})$/i.test(value),
  );
}
export function internalActivityLink(value?: string | null) {
  return Boolean(
    value &&
    /^#\/(?:activity(?:\?|$)|library\/(?:playlists|mappings|matches|cached|kept)(?:[/?]|$)|(?:integrations|sources)\/(?:services|accounts|routing)(?:[/?]|$)|settings\/(?:health|backups|setup)(?:[/?]|$))/.test(
      value,
    ),
  );
}
const opaqueReference = /\b(?:[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}|[0-9a-f]{24,})\b/gi;
export function activityText(value?: string | null) {
  if (!value) return "";
  if (/^(?:[0-9a-f]{24,}|[0-9a-f-]{36})$/i.test(value.trim())) return "Details were not retained for this older event.";
  return value.replace(opaqueReference, "the recorded item");
}
// Finished work reads in the past tense; work still running or failed keeps its plain name.
const doneNames: Record<string, string> = {
  "Refresh library index": "Library index refreshed",
  "Library refresh": "Library refreshed",
  "Scan Completed": "Library scanned",
  "Prepare service playlists": "Service playlists prepared",
  "Find imported songs": "Imported songs found",
  "Refresh your mixes": "Mixes refreshed",
  "Mix refresh": "Mixes refreshed",
  "Refresh matches": "Matches refreshed",
  "Update playlist": "Playlist updated",
  "Playlist sync": "Playlist synced",
  "Update smart playlist": "Smart playlist updated",
  "Record a listen": "Listen recorded",
  "Keep a song": "Song kept",
  "Keep playlist song": "Playlist song kept",
  "Look for better lyrics": "Lyrics checked",
  "New releases check": "New releases checked",
  "Check new releases": "New releases checked",
  "Check music server": "Server checked",
  "Health check": "Health check passing",
  "Back up database and keyring": "Database backed up",
  "Identify recording": "Recording identified",
  "Update song details": "Song details updated",
  "Find recording links": "Recording links found",
  "Identify listened song": "Listened song identified",
  "Verify stored files": "Stored files verified",
  "Audio quality check": "Audio quality checked",
  "Generate recommendations": "Recommendations made",
  "Verify source sign-in": "Source sign-in verified",
  "Merge linked favorites": "Linked favorites merged",
  "Update favorites": "Favorites updated",
  "Remove unused kept copy": "Unused kept copy removed",
  "Update source playlist": "Source playlist updated",
  "History import": "History imported",
  "Send problem alert": "Problem alert sent",
  "Send health alert": "Health alert sent",
  "Import existing media": "Existing media imported",
  "Promote song to library": "Song added to library",
  "Import Spotify likes": "Spotify likes imported",
  "Moving your music": "Music moved",
  "Clean up earlier checks": "Earlier checks cleaned up",
  "Recover favorite details": "Favorite details recovered",
  "Match an artist's songs": "Artist's songs matched",
};
// "Allstarr sent the listening update to Last.fm, ListenBrainz." names where listens went.
function listenTargets(item: ActivityItem) {
  const match = /sent the listening update to (.+?)\.?$/i.exec(item.detail ?? "");
  const names =
    match?.[1]
      .split(/,\s*|\s+and\s+/)
      .map(name => name.trim())
      .filter(Boolean) ?? [];
  return names.length > 1 ? `${names.slice(0, -1).join(", ")} and ${names.at(-1)}` : (names[0] ?? "");
}
export function listenTitle(item: ActivityItem, count = 1) {
  const targets = item.kind === "scrobble" && activityTone(item.state) === "success" ? listenTargets(item) : "";
  return targets ? `Sent ${count > 1 ? countLabel(count, "listen") : "a listen"} to ${targets}` : "";
}
export function activityHeadline(item: ActivityItem) {
  const listen = listenTitle(item);
  if (listen) return listen;
  const name = baseHeadline(item);
  return activityTone(item.state) === "success" ? (doneNames[name] ?? name) : name;
}
// The version 2 import is recorded under its internal name.
const settingsImport = (item: ActivityItem) => item.action === "legacy-env.apply";
// Library upkeep that is recorded under internal names.
const upkeepNames: Record<string, string> = {
  "library-recording-link.complete": "Library songs linked to their recordings",
  "track.create": "Song added to the library index",
  "track.update": "Song updated in the library index",
};
function baseHeadline(item: ActivityItem) {
  if (settingsImport(item)) return "Allstarr 2 settings imported";
  if (item.kind !== "job" && upkeepNames[item.action ?? ""]) return upkeepNames[item.action!];
  if (item.kind === "job") {
    if (item.displayName?.trim()) return activityText(jobName(item.action || item.label, item.displayName));
    if (jobNames[item.label] || /^[a-z0-9-]+\.[a-z0-9.-]+$/.test(item.label)) return jobName(item.label);
    if (item.label.toLowerCase() === "background task") return jobName(item.action || "");
  }
  return activityText(item.label) || "Activity update";
}
// The short detail under a title: what the icon and title already say is left out.
export function activitySummary(item: ActivityItem) {
  if (settingsImport(item)) {
    const count = (key: string) => Number(item.technicalDetails?.[key] ?? 0) || 0;
    // An administrator's later import may bring only accounts, so those count too.
    const accounts = count("accountsSwitchedOn") + count("accountsLeftOff");
    return [
      [count("settingsImported"), "setting"],
      [count("playlistLinksCreated"), "playlist"],
      [accounts, "account"],
    ]
      .filter(([value]) => value)
      .map(([value, unit]) => countLabel(value as number, unit as string))
      .join(", ");
  }
  const text = activityText(item.detail).trim();
  if (
    /^(?:Completed \(succeeded\)|Running|Waiting|Queued|Pending|Started)\.?$/i.test(text) ||
    (activityTone(item.state) === "success" && /^[^:]{1,80}: completed\.?$/i.test(text))
  )
    return "";
  if (listenTitle(item)) return "";
  const health = /^Health check \([^)]*\): (.+)$/i.exec(text);
  if (health)
    return health[1]
      .replace(/,? 0 failed\.?$/i, "")
      .replace(/\bnot checked\b/i, "skipped")
      .replace(/\.$/, "");
  const own = baseHeadline(item);
  const rest = text.replace(/^[^:]{1,80}: completed\. /i, "");
  // "Prepare service playlists: attempt 5 failed." under that same title reads as "Attempt 5 failed."
  return own && rest.toLowerCase().startsWith(own.toLowerCase() + ": ")
    ? rest.slice(own.length + 2).replace(/^./, letter => letter.toUpperCase())
    : rest;
}
export function activityDuration(value?: number | null) {
  if (value == null || !Number.isFinite(value) || value < 0) return "";
  return value < 1000 ? "less than a second" : countLabel(Number((value / 1000).toFixed(1)), "second");
}

export function activityRecovery(value?: string | null, now = new Date()) {
  const text = activityText(value);
  const match = /^Retry scheduled for (\d{4}-\d{2}-\d{2}) (\d{2}:\d{2}:\d{2}) UTC\.$/.exec(text);
  if (!match) return text;
  const date = new Date(`${match[1]}T${match[2]}Z`);
  if (Number.isNaN(date.getTime())) return text;
  const today = date.toDateString() === now.toDateString();
  return `Retrying at ${today ? new Intl.DateTimeFormat(undefined, { timeStyle: "short" }).format(date) : formatLocalDateTime(date.toISOString())}`;
}

export function jobResultLabel(job: Pick<Job, "type" | "state" | "displayState">) {
  if (job.type === "health.smoke") {
    if (["passed", "partly_checked"].includes(job.displayState ?? "")) return "Passing";
    if (job.displayState === "not_checked") return "Not checked";
  }
  return jobState(job.displayState || job.state);
}

export function jobSummary(value?: string | null) {
  return /^Completed \(succeeded\)\.?$/i.test(value?.trim() ?? "") ? "" : activityText(value);
}

/** The time of day, such as "4:05 PM", or the fallback when the value isn't a time. */
export function clockTime(value?: string | null, fallback = "") {
  return value && Number.isFinite(Date.parse(value))
    ? new Intl.DateTimeFormat(undefined, { timeStyle: "short" }).format(new Date(value))
    : fallback;
}

const waitingStates = ["RetryScheduled", "Deferred", "Pending"];

/** When a waiting job is set to run, or null once that time has passed and it only waits for a free worker. */
export function jobWaitsUntil(job: Pick<Job, "state" | "availableAt">, now = new Date()) {
  if (!waitingStates.includes(job.state) || !job.availableAt) return null;
  const due = Date.parse(job.availableAt);
  return Number.isFinite(due) && due > now.getTime() ? new Date(due) : null;
}

/** A waiting job's next try, shown only while it is ahead; a job already due is waiting for its turn. */
export function jobNextTry(job: Pick<Job, "state" | "availableAt">, now = new Date()) {
  if (!waitingStates.includes(job.state)) return "";
  const until = jobWaitsUntil(job, now);
  return until ? "Next try " + until.toLocaleTimeString(undefined, { timeStyle: "short" }) : "Waiting for its turn";
}

export function clockRange(start?: string | null, end?: string | null) {
  const first = clockTime(start),
    last = clockTime(end);
  return !first || first === last ? last : !last ? first : first + "–" + last;
}

export function taskCadence(cadence: string) {
  return cadence
    .split(" · ")[0]
    .replace(
      /\bat (\d{1,2}):(\d{2})\b/,
      (_, hour: string, minute: string) => `${Number(hour) % 12 || 12}:${minute} ${Number(hour) < 12 ? "AM" : "PM"}`,
    );
}

export function taskLastResult(state: string, lastRunAt?: string | null) {
  if (!lastRunAt) return "Not recorded";
  return ["succeeded", "failed", "cancelled", "verified", "completed", "passed"].includes(state.toLowerCase())
    ? jobState(state)
    : "Result not recorded";
}

export function groupAttempts(attempts: JobAttempt[]) {
  const groups: JobAttempt[][] = [];
  for (const attempt of attempts) {
    const previous = groups.at(-1)?.[0];
    if (
      previous &&
      previous.outcome === attempt.outcome &&
      previous.errorCode === attempt.errorCode &&
      previous.errorMessage === attempt.errorMessage
    )
      groups.at(-1)!.push(attempt);
    else groups.push([attempt]);
  }
  return groups;
}

// The song's own cover comes first: the playlist-source route only has art for songs collected from Spotify.
export function playArtwork(play: Pick<PlayTrace, "request" | "resolution">) {
  if (play.request.itemId) return `/api/admin/downloads/artwork/${encodeURIComponent(play.request.itemId)}`;
  const artwork = play.request.presented.artwork;
  if (artwork && artwork !== "available") return artwork;
  return play.resolution.externalSnapshotId
    ? `/api/admin/track-matches/${encodeURIComponent(play.resolution.externalSnapshotId)}/artwork`
    : null;
}
