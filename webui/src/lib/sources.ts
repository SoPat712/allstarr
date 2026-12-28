import type {
  AccountSummary,
  CtsMeasurement,
  ProviderAccount,
  ProviderDefinition,
  ProviderHealth,
  ProviderScore,
  ProviderSetting,
  ProviderSummary,
} from "./api";

import { humanize } from "./activity";
import { scopeLabel } from "./components/patterns/helpers";
import type { UpdateEvent } from "./live-updates.svelte";
export { humanize };

export const sourceHasChecks = (provider: ProviderDefinition, checks: ProviderHealth[]) =>
  (provider.runtimeCapabilities ?? []).some(check => check.canTest) ||
  checks.some(check => check.supported && check.canTest);

export const providerReadinessLabel = (reason: string) =>
  reason === "apple-download-sign-in-required"
    ? "Apple download needs sign-in"
    : reason === "apple-download-gateway-update-required"
      ? "Apple download gateway needs an update"
      : humanize(reason);

export interface SourceCheck {
  id: string;
  ready: boolean;
  health?: string | null;
  reasonCode?: string | null;
  configuration?: string | null;
}

export interface CheckGuide {
  label: string;
  step: string;
  signIn?: boolean;
}

// Plain labels and one next step for the reasons automatic checks report.
const checkGuides: Record<string, CheckGuide> = {
  probe_not_available: { label: "Not checked yet", step: "This capability has no automatic check." },
  "download-not-verified": {
    label: "Not verified",
    step: "Downloads have not been verified. Run a playback check to verify the download path.",
  },
  "account-lower-quality": {
    label: "Lower quality only",
    step: "This account gets lower quality than you set for this source, so Allstarr doesn't save songs from it and uses your other sources. Playing still works. To download from it, use an account with that quality.",
  },
  "sample-unavailable": { label: "Sample unavailable", step: "Sample unavailable, retrying another recording." },
  // A connection left over from an older catalog or a removed connection: nothing uses it, so it isn't checked.
  "connection-not-used": {
    label: "Not used",
    step: "Allstarr doesn't use this connection, so there's nothing to check or sign in to. Remove it; the service keeps working through its other connection.",
  },
  "authentication-required": {
    label: "Source requires authentication",
    step: "The source endpoint requires authentication. Check its sign-in.",
  },
  "access-denied": { label: "Source denied access", step: "The source endpoint denied access. Try again later." },
  "playlist-not-found": {
    label: "Test playlist unavailable",
    step: "The source returned no test playlist. Try again later.",
  },
  "playlist-empty": {
    label: "Test playlist is empty",
    step: "The source returned a playlist without songs. Try again later.",
  },
  "playlist-invalid": {
    label: "Invalid playlist response",
    step: "The source returned unusable playlist data. Try again later.",
  },
  "metadata-not-found": { label: "Test song unavailable", step: "The source returned no test song. Try again later." },
  "metadata-invalid": {
    label: "Invalid song response",
    step: "The source returned unusable song data. Try again later.",
  },
  "probe-limit-exceeded": {
    label: "Check limit reached",
    step: "The source exceeded the check's request or time limit. Try again later.",
  },
  sign_in_needed: { label: "Needs sign-in", step: "Sign in again.", signIn: true },
  verification_required: { label: "Needs sign-in", step: "Sign in again.", signIn: true },
  "track-selection": {
    label: "No test song found",
    step: "The service returned no search results. This is usually on the service's side; it is checked again every 6 hours.",
  },
  resolve: {
    label: "Playback didn't start",
    step: "The service found the song but sent no audio in time. This is usually on the service's side; it is checked again every 6 hours.",
  },
  "blocked-by-challenge": {
    label: "Blocked by a Cloudflare check",
    step: "This source is behind a Cloudflare check. Add a FlareSolverr or Byparr URL in Settings to use it.",
  },
  "provider-contract-changed": {
    label: "Source changed its API",
    step: "The service now answers in a way this version of Allstarr doesn't understand. Update Allstarr; until then its songs come from other sources.",
  },
  "browser-check-required": {
    label: "Needs a browser check",
    step: "The service asks for a check in a web browser before it plays songs. The session helper that comes with Allstarr passes it and renews it by itself; if the helper is off or still working on it, songs come from your other sources until it's done.",
  },
  service_unavailable: {
    label: "Source service unavailable",
    step: "The source service is unavailable. Try again later.",
  },
  "lyrics-upstream-busy-or-timed-out": {
    label: "Lyrics upstream busy or timed out",
    step: "The lyrics upstream is busy or timed out. Try another lyrics source.",
  },
  timeout: { label: "Timed out", step: "The service took too long to answer. It is checked again every 6 hours." },
  unreachable: { label: "Can't reach the service", step: "Check the server's internet connection, then use Test." },
  administrator_required: {
    label: "Needs an administrator",
    step: "Add an administrator in Settings so checks can run.",
  },
  "lastfm-pro-required": {
    label: "Reads need Last.fm Pro",
    step: "Since 1 December 2026 Last.fm answers reads only for API keys whose owner has Last.fm Pro. Scrobbling is not affected; similar songs and tags come from the other sources until then.",
  },
};
// Playback checks can also report the provider's error kind.
checkGuides.TransientFailure = checkGuides["transient-failure"] = checkGuides.service_unavailable;
for (let status = 500; status < 600; status++) checkGuides[`http-${status}`] = checkGuides.service_unavailable;
checkGuides.AccountNeedsReauthentication = checkGuides.Unauthorized = checkGuides.sign_in_needed;
checkGuides.NotFound = {
  label: "Test song unavailable",
  step: "The service couldn't play the song it picked. It is checked again every 6 hours.",
};
// "Too many requests" means the service asked Allstarr to wait. Nothing is broken and nothing needs doing.
checkGuides.RateLimited = {
  label: "Paused by the service",
  step: "The service asked Allstarr to slow down for a while. Allstarr waits and tries again by itself; other sources fill in until then.",
};
checkGuides["rate-limited"] = checkGuides.RateLimited;
checkGuides["account-needs-reauthentication"] = checkGuides["verification-required"] = checkGuides.sign_in_needed;
// An account test that passed only on checks that work without the account: nothing usable is saved for its sign-in.
checkGuides.missing_provider_account_secret = {
  label: "Sign-in missing",
  step: "No working sign-in is saved for this account. Sign in again.",
  signIn: true,
};
checkGuides.account_needs_configuration = checkGuides["account-needs-configuration"] =
  checkGuides.missing_provider_account_secret;

export const checkGuide = (reasonCode?: string | null): CheckGuide | null =>
  reasonCode ? (checkGuides[reasonCode] ?? null) : null;

/** The plain reason a source is failing, for its status badge instead of a generic "Degraded". */
/**
 * An optional add-on nobody set up: every failing check says its address is missing, and no account is connected.
 * It is not failing; it is simply not in use yet.
 */
export function sourceNotSetUp(provider: ProviderDefinition, accounts: ProviderAccount[], health: ProviderHealth[]) {
  if (accounts.some(item => item.providerId.toLowerCase() === provider.id.toLowerCase() && item.enabled)) return false;
  const failing = sourceChecks(provider, health)
    .filter(isChecked)
    .filter(item => item.health === "degraded" || item.health === "unavailable");
  return failing.length > 0 && failing.every(item => item.reasonCode === "invalid_or_missing_endpoint");
}

export function sourceProblemLabel(
  provider: ProviderDefinition,
  accounts: ProviderAccount[],
  health: ProviderHealth[],
) {
  if (sourceNotSetUp(provider, accounts, health)) return null;
  const ids = new Set(
    accounts
      .filter(item => item.providerId.toLowerCase() === provider.id.toLowerCase() && item.enabled)
      .map(item => item.id),
  );
  const failing = health.filter(
    item =>
      isChecked(item) &&
      item.health === "degraded" &&
      ((item.providerAccountId != null && ids.has(item.providerAccountId)) ||
        item.provider?.toLowerCase() === provider.id.toLowerCase()),
  );
  for (const item of failing) {
    const guide = checkGuide(item.reasonCode);
    if (guide) return guide.label;
  }
  return null;
}

export function sourceStatusLabel(state: string) {
  if (state === "needs_config") return "Needs setup";
  if (state === "needs_verification") return "Needs sign-in";
  if (state === "disabled") return "Turned off";
  return humanize(state);
}

export function checkStatusLabel(check: Omit<SourceCheck, "id">) {
  if (check.reasonCode === "probe_not_available") return "Not checked yet";
  if (check.reasonCode === "download-not-verified") return "Not verified";
  if (check.reasonCode === "sample-unavailable") return "Sample unavailable";
  // The same word the account and the service use.
  if (check.ready) return "Working";
  const guide = checkGuide(check.reasonCode);
  if (guide) return guide.label;
  if (check.reasonCode) return providerReadinessLabel(check.reasonCode);
  if (check.configuration === "needs_configuration") return "Needs setup";
  if (check.configuration === "unsupported") return "Not supported";
  if (check.health === "testing") return "Checking…";
  if (check.health === "degraded") return "Not working";
  if (check.health === "unavailable") return "Unavailable";
  return "Not checked yet";
}

export function checkStatusState(check: Omit<SourceCheck, "id">) {
  if (isNeutralCheck(check)) return "";
  if (check.ready) return "healthy";
  // Paused by the service: a wait, not a fault.
  if (isPausedCheck(check)) return "suggested";
  if (checkGuide(check.reasonCode)?.signIn) return "needs_verification";
  if (check.health === "degraded" || check.health === "unavailable") return "degraded";
  if (check.reasonCode || check.configuration === "needs_configuration") return "suggested";
  return "";
}

const checkNames: Record<string, string> = {
  metadata: "Metadata",
  streaming: "Streaming",
  download: "Downloads",
  playlist: "Playlists",
  lyrics: "Lyrics",
  intelligence: "Recommendations",
  health: "Health",
};

export const checkName = (id: string) => checkNames[id.toLowerCase()] ?? humanize(id);

const listLabel = (items: string[]) =>
  items.length < 2 ? items.join("") : `${items.slice(0, -1).join(", ")} and ${items.at(-1)}`;

/** Merges checks that fail for the same reason so one cause is shown once. */
export function groupSourceChecks<T extends SourceCheck>(checks: T[]) {
  const groups: { label: string; checks: T[] }[] = [];
  for (const check of checks) {
    const group =
      !check.ready && check.reasonCode
        ? groups.find(item => !item.checks[0].ready && item.checks[0].reasonCode === check.reasonCode)
        : undefined;
    if (group) group.checks.push(check);
    else groups.push({ label: "", checks: [check] });
  }
  for (const group of groups) {
    const names = group.checks.map((item, index) => {
      const name = checkName(item.id);
      return index === 0 ? name : name.toLowerCase();
    });
    group.label = listLabel(names);
  }
  return groups;
}

export const canonicalProviderId = (id: string) =>
  ["apple-download", "applemusic", "apple-music", "apple_music"].includes(id.toLowerCase())
    ? "apple-musickit"
    : id.toLowerCase();

export const findProviderDefinition = (providers: ProviderDefinition[], providerId?: string | null) =>
  providerId
    ? providers.find(provider => canonicalProviderId(provider.id) === canonicalProviderId(providerId))
    : undefined;

export const providerDisplayName = (
  providers: ProviderDefinition[],
  providerId?: string | null,
  fallback = "Unknown source",
) => (providerId ? (findProviderDefinition(providers, providerId)?.name ?? fallback) : fallback);

export function formatPlaybackSource(
  providers: Pick<ProviderDefinition, "id" | "name">[],
  providerId?: string | null,
  {
    cached = false,
    confirmed = true,
    libraryName,
  }: {
    cached?: boolean | null;
    confirmed?: boolean;
    libraryName?: string | null;
  } = {},
) {
  if (cached && confirmed) return { label: "Saved copy", text: "from a saved copy" };
  const key = canonicalProviderId(providerId?.trim() ?? "");
  const readableName = (value?: string | null) =>
    value?.trim() && !/^unknown source$/i.test(value.trim()) ? value.trim() : "";
  const catalogName = readableName(providers.find(provider => canonicalProviderId(provider.id) === key)?.name);
  const local = ["library", "local", "jellyfin", "subsonic", "jellyfin-local", "subsonic-local"].includes(key);
  const serviceNames: Record<string, string> = {
    "apple-musickit": "Apple Music",
    spotify: "Spotify",
    tidal: "Tidal",
    qobuz: "Qobuz",
    deezer: "Deezer",
    youtube: "YouTube",
  };
  const name = local ? readableName(libraryName) || catalogName : catalogName || serviceNames[key] || "";
  const label =
    local && (!name || /^(?:your library|local library|library|jellyfin|subsonic)$/i.test(name))
      ? "Your library"
      : name;
  const sentenceName = label === "Your library" ? "your library" : label;
  return {
    label,
    text: !label ? "" : confirmed ? `from ${sentenceName}` : `catalog: ${sentenceName} (playback unconfirmed)`,
  };
}

export const lyricsSourceDisplayName = (providers: ProviderDefinition[], id: string) =>
  id === "backend"
    ? "Media server lyrics"
    : id === "kept"
      ? "Kept LRC"
      : providerDisplayName(providers, id, humanize(id));

// Who can use an account, in the words the whole page uses: the household, the listener reading, or one named person.
export function accountAudience(
  account: { scope: string; ownerUserId?: string | null; ownerDisplayName?: string | null },
  currentUserId = "",
) {
  if (account.scope === "Shared") return scopeLabel("household");
  if (currentUserId && account.ownerUserId === currentUserId) return scopeLabel("personal");
  return scopeLabel("personal", account.ownerDisplayName);
}

// When a pause ends, in words: "at 6:30 PM", "Sunday at 9:00 AM", or "" when the time has passed or is unknown.
export function retryTime(retryAt?: string | null, now = new Date()) {
  const at = new Date(retryAt ?? "");
  if (!retryAt || Number.isNaN(at.getTime()) || at <= now) return "";
  const time = at.toLocaleTimeString([], { hour: "numeric", minute: "2-digit" });
  return at.toDateString() === now.toDateString()
    ? `at ${time}`
    : `${at.toLocaleDateString([], { weekday: "long" })} at ${time}`;
}

// A service that said "too many requests" isn't broken: it asked Allstarr to wait, and Allstarr tries again on its own.
export function retryLine(retryAt: string, now = new Date()) {
  const when = retryTime(retryAt, now);
  return `The service asked Allstarr to slow down. Allstarr tries again ${when || "soon"}.`;
}

export function accountSubtitle(
  account: {
    scope: string;
    customLabel?: string | null;
    ownerUserId?: string | null;
    ownerDisplayName?: string | null;
  },
  currentUserId = "",
) {
  const audience = accountAudience(account, currentUserId);
  return account.customLabel ? `${audience} · ${account.customLabel}` : audience;
}

export function accountDisplayLabel(account: ProviderAccount, serviceName: string) {
  for (const value of [
    account.customLabel,
    account.configuration?.username,
    account.configuration?.userName,
    account.displayName !== serviceName ? account.displayName : "",
  ])
    if (typeof value === "string" && value.trim()) return value.trim();
  return "";
}

export function audienceLabel(account: ProviderAccount, currentUserId = "") {
  return accountAudience(account, currentUserId);
}

// Who can use an account and who added it; the account's own label is left out when the card already shows it as its
// title.
export function accountOwnershipLabel(account: ProviderAccount, currentUserId = "", withLabel = true) {
  const differentCreator =
    account.scope === "Personal" &&
    account.creatorDisplayName &&
    (account.createdByUserId && account.ownerUserId
      ? account.createdByUserId !== account.ownerUserId
      : account.creatorDisplayName !== account.ownerDisplayName);
  const audience = accountAudience(account, currentUserId);
  const label = differentCreator ? `${audience} · added by ${account.creatorDisplayName}` : audience;
  return withLabel && account.customLabel ? `${label} · ${account.customLabel}` : label;
}

/** The one word the Sources page, Home and the accounts table use for an account or a service. */
export type SourceWord = "Working" | "Partly working" | "Sign in needed" | "Not working" | "Off" | "Not checked yet";

export const summaryWords: Record<AccountSummary, SourceWord> = {
  working: "Working",
  partly: "Partly working",
  "sign-in": "Sign in needed",
  failing: "Not working",
  off: "Off",
  unchecked: "Not checked yet",
};

export function sourceWordTone(word: string): "ok" | "stop" | "warn" | "neutral" {
  if (word === "Working") return "ok";
  if (word === "Not working") return "stop";
  if (word === "Partly working" || word === "Sign in needed" || word.endsWith(" waiting")) return "warn";
  return "neutral";
}

const capitalized = (text: string) => text.charAt(0).toUpperCase() + text.slice(1);

/** "Streaming isn't working. Metadata and Playlists work." from what works and what doesn't. A pause says until when
 * when the service said so. */
export function workSentence(working: string[], failing: string[], paused: string[] = [], retryAt?: string | null) {
  const names = (ids: string[]) => listLabel([...new Set(ids.map(checkName))]);
  const parts: string[] = [];
  const until = retryTime(retryAt);
  if (paused.length)
    parts.push(
      until
        ? `The service paused ${names(paused)}. Allstarr tries again ${until}.`
        : `The service paused ${names(paused)} for a while.`,
    );
  if (failing.length)
    parts.push(`${capitalized(names(failing))} ${failing.length === 1 ? "isn't" : "aren't"} working.`);
  if (working.length)
    parts.push(
      failing.length || paused.length
        ? `${capitalized(names(working))} ${working.length === 1 ? "works" : "work"}.`
        : `${capitalized(names(working))} ${working.length === 1 ? "works" : "all work"}.`,
    );
  return parts.join(" ");
}

/**
 * What works for a service across its accounts, in one or two sentences. A capability that works on one account and
 * fails on another is named with the account it fails on, so the sentence never says it both works and doesn't.
 */
export function serviceWorkSentence(
  checks: {
    capability: string;
    ready: boolean;
    health: string;
    reasonCode?: string | null;
    stale?: boolean;
    providerAccountId?: string | null;
  }[],
  accountName: (accountId: string) => string,
  retryAt?: string | null,
) {
  const groups = new Map<string, typeof checks>();
  for (const check of checks) {
    const key = check.providerAccountId ?? "";
    groups.set(key, [...(groups.get(key) ?? []), check]);
  }
  if (groups.size < 2) {
    const split = workSplit(checks);
    return workSentence(split.working, split.failing, split.paused, retryAt);
  }
  const splits = [...groups].map(([id, items]) => ({ id, ...workSplit(items) }));
  const working = new Set(splits.flatMap(item => item.working));
  const failing = new Set(splits.flatMap(item => item.failing));
  const paused = new Set(splits.flatMap(item => item.paused));
  const everywhere = [...failing].filter(capability => !working.has(capability));
  const pausedEverywhere = [...paused].filter(capability => !working.has(capability) && !failing.has(capability));
  const names = (ids: string[]) => listLabel([...new Set(ids.map(checkName))]);
  const parts = [workSentence([], everywhere, pausedEverywhere, retryAt)].filter(Boolean);
  for (const split of splits) {
    const somewhere = split.failing.filter(capability => working.has(capability));
    if (somewhere.length)
      parts.push(
        `${capitalized(names(somewhere))} ${somewhere.length === 1 ? "isn't" : "aren't"} working on ${accountName(split.id)}.`,
      );
  }
  const fine = [...working].filter(capability => !failing.has(capability) && !paused.has(capability));
  if (fine.length)
    parts.push(
      parts.length
        ? `${capitalized(names(fine))} ${fine.length === 1 ? "works" : "work"}.`
        : `${capitalized(names(fine))} ${fine.length === 1 ? "works" : "all work"}.`,
    );
  return parts.join(" ");
}

// Results that say nothing about whether the service works; diagnosticIsNeutral uses the same list.
export const neutralReasons = new Set([
  "probe_not_available",
  "download-not-verified",
  "sample-unavailable",
  "connection-not-used",
]);
// The service asked Allstarr to wait: the capability is paused, not broken.
export const pausedReasons = new Set(["ratelimited", "rate-limited", "rate_limited", "http-429", "http_429"]);

/** Splits an account's or service's checks into what works, what the service paused and what doesn't work; neutral and
 * stale rows count for none. */
export function workSplit(
  checks: { capability: string; ready: boolean; health: string; reasonCode?: string | null; stale?: boolean }[],
) {
  const working: string[] = [];
  const failing: string[] = [];
  const paused: string[] = [];
  for (const check of checks) {
    if (check.stale) continue;
    const reason = (check.reasonCode ?? "").toLowerCase();
    if (check.ready && check.health === "healthy") working.push(check.capability);
    else if (check.health === "degraded" && pausedReasons.has(reason)) paused.push(check.capability);
    else if (check.health === "degraded" && !neutralReasons.has(reason)) failing.push(check.capability);
  }
  return { working, failing, paused };
}

export const leftoverReasons: Record<string, string> = {
  "older-catalog": "Left over from an older catalog. Allstarr doesn't use it.",
  "removed-connection": "Left over from a removed connection. Allstarr doesn't use it.",
  "extension-uninstalled": "Its extension isn't installed any more. Allstarr doesn't use it.",
};

export function sourceStatus(provider: ProviderDefinition, accounts: ProviderAccount[], health: ProviderHealth[]) {
  if (provider.status === "disabled") return "disabled";
  if (sourceNotSetUp(provider, accounts, health)) return "needs_config";
  const connected = accounts.filter(
    item => item.providerId.toLowerCase() === provider.id.toLowerCase() && item.enabled,
  );
  const checks = sourceChecks(provider, health).filter(isChecked);
  const failing = checks.filter(item => item.health === "degraded" || item.health === "unavailable");
  if (failing.some(item => checkGuide(item.reasonCode)?.signIn)) return "needs_verification";
  if (failing.length) return "degraded";
  if (checks.some(item => item.health === "healthy")) return "healthy";
  if (connected.length) {
    // Signed extensions keep their sign-in outside the credential store; the sign-in panel shows its state.
    return provider.usesSignedSession || connected.every(item => item.secret.configured && !item.secret.revoked)
      ? "configured"
      : "needs_config";
  }
  if (sourceNeedsAccount(provider)) return "needs_config";
  return ["healthy", "degraded"].includes(provider.status ?? "") ? "available" : provider.status || "available";
}

export function sourceIsInUse(provider: ProviderDefinition, accounts: ProviderAccount[], health: ProviderHealth[]) {
  return (
    provider.implementationOrigin === "extension" ||
    accounts.some(account => account.providerId.toLowerCase() === provider.id.toLowerCase()) ||
    (!sourceNotSetUp(provider, accounts, health) &&
      provider.status !== "needs_config" &&
      (["partial_config", "degraded"].includes(provider.status ?? "") ||
        sourceStatus(provider, accounts, health) !== "needs_config"))
  );
}

/**
 * The source counts the Services page shows and Home repeats: sources in use (set up, not turned off), those of them
 * that need attention, and the rest, which are working.
 */
export function sourceCounts(providers: ProviderDefinition[], accounts: ProviderAccount[], health: ProviderHealth[]) {
  const inUse = providers.filter(
    item =>
      sourceIsInUse(item, accounts, health) &&
      item.useMode !== "off" &&
      sourceStatus(item, accounts, health) !== "disabled",
  );
  // A source the service only paused (rate limits) needs nobody: Allstarr waits and tries again by itself.
  const attention = inUse.filter(
    item =>
      ["degraded", "needs_verification", "needs_config", "partial_config"].includes(
        sourceStatus(item, accounts, health),
      ) && !sourceOnlyPaused(item, health),
  );
  // Sources that can play music nobody here owns: in use, with a streaming check that is set up and switched on.
  // Song details and lyrics services count as working without being one of these.
  const playing = inUse.filter(item =>
    health.some(
      check =>
        check.provider.toLowerCase() === item.id.toLowerCase() &&
        check.capability.toLowerCase() === "streaming" &&
        check.enabled !== false &&
        check.supported !== false &&
        check.configuration !== "missing" &&
        check.configuration !== "not_configured",
    ),
  );
  // Working means its checks pass. A source nothing has checked yet doesn't count, so "N working" never claims more.
  const working = inUse.filter(item => sourceStatus(item, accounts, health) === "healthy").length;
  return { inUse, attention, working, total: providers.length, playing };
}

/** True when everything failing about a source is a pause the service asked for. */
export function sourceOnlyPaused(provider: ProviderDefinition, health: ProviderHealth[]) {
  const failing = sourceChecks(provider, health)
    .filter(isChecked)
    .filter(item => item.health === "degraded" || item.health === "unavailable");
  return failing.length > 0 && failing.every(item => isPausedCheck(item));
}

export const isPausedCheck = (check: { reasonCode?: string | null }) =>
  pausedReasons.has((check.reasonCode ?? "").toLowerCase());

export function sourceUpdateNeedsRefresh(update: UpdateEvent) {
  if (!update.resource) return true;
  if (["track-match", "playlist-source"].includes(update.resource)) return false;
  if (update.resource === "audit" && update.data?.category)
    return /^(provider-|extension|runtime-settings|configuration|onboarding)/.test(update.data.category);
  if (update.resource === "job" && update.data?.type)
    return /^(provider[.-]|extension[.-]|configuration[.-])/.test(update.data.type);
  return true;
}

const isNeutralCheck = (check: { reasonCode?: string | null }) => neutralReasons.has(check.reasonCode ?? "");

const isChecked = (check: {
  health?: string | null;
  reasonCode?: string | null;
  canTest?: boolean;
  supported?: boolean;
  enabled?: boolean;
}) =>
  check.enabled !== false &&
  check.supported !== false &&
  check.canTest !== false &&
  !isNeutralCheck(check) &&
  ["healthy", "degraded", "unavailable"].includes(check.health ?? "");

function sourceChecks(provider: ProviderDefinition, health: ProviderHealth[]) {
  const checks = health.filter(item => item.provider.toLowerCase() === provider.id.toLowerCase());
  return checks.length ? checks.filter(item => item.enabled !== false) : (provider.runtimeCapabilities ?? []);
}

export function sourceMetrics(provider: ProviderDefinition, health: ProviderHealth[]) {
  const checks = sourceChecks(provider, health).filter(isChecked);
  return {
    total: checks.length,
    passing: checks.filter(item => item.health === "healthy").length,
    failed: checks.filter(item => item.health === "degraded" || item.health === "unavailable").length,
    checkedAt:
      checks
        .map(item => item.testedAt)
        .filter(Boolean)
        .toSorted()
        .at(-1) ?? null,
  };
}

export const supportsPlaybackDiagnostic = (health: ProviderHealth[]) =>
  health.some(item => ["streaming", "download"].includes(item.capability.toLowerCase()) && item.supported);

// Times past a second read better in seconds.
export const durationLabel = (milliseconds: number) =>
  milliseconds < 1000
    ? `${Number(milliseconds.toFixed(1))} ms`
    : `${(milliseconds / 1000).toFixed(milliseconds < 10_000 ? 1 : 0)} s`;

// Some extensions describe themselves in terms of the app they were written for.
export const sourceDescription = (text: string) =>
  text.replace(/\s+for (?:Mornye|SpotiFLAC)(?: Mobile)?\b/gi, "").replace(/\s+\(https?:\/\/[^)]+\)/g, "");

export const ctsMeasurementLabel = (measurement: CtsMeasurement) =>
  measurement.health === "healthy"
    ? durationLabel(measurement.latencyMs)
    : measurement.health === "degraded"
      ? (checkGuide(measurement.failureCode)?.label ?? "Failed")
      : "Not measured yet";

export function sourceStartTimeLabel(measurement?: CtsMeasurement, score?: ProviderScore) {
  const parts = score?.capabilities.find(item => item.capability === "streaming")?.parts;
  if (parts?.timedOnRealPlays && parts.typicalMilliseconds != null)
    return `${durationLabel(parts.typicalMilliseconds)} in real plays`;
  return measurement ? ctsMeasurementLabel(measurement) : "Not measured yet";
}

// The catalog an extension came from means little to most people; that it's an extension is what matters.
export const sourceOriginLabel = (provider: ProviderDefinition) =>
  provider.implementationOrigin === "extension" ? "Extension" : provider.originName || "Built-in";

export function sourceTimingLabel(provider: ProviderDefinition, summary?: ProviderSummary) {
  if (summary?.p95LatencyMilliseconds != null) return `${durationLabel(summary.p95LatencyMilliseconds)} typical`;
  const latest = (provider.runtimeCapabilities ?? [])
    .filter(item => item.latencyMilliseconds != null)
    .toSorted((left, right) => String(right.testedAt ?? "").localeCompare(String(left.testedAt ?? "")))[0];
  if (latest?.latencyMilliseconds != null) return `${durationLabel(latest.latencyMilliseconds)} at last check`;
  if ((provider.runtimeCapabilities ?? []).some(item => item.canTest && item.testedAt)) return "Checked";
  if ((provider.runtimeCapabilities ?? []).some(item => item.canTest)) return "Not measured yet";
  if ((provider.categories ?? []).some(item => ["streaming", "download"].includes(item.toLowerCase())))
    return "Not measured yet";
  return "Not applicable";
}

function listeningServiceSettings(required: boolean, tokenLabel = "Listening service token"): ProviderSetting[] {
  return [
    { key: "token", label: tokenLabel, type: "password", sensitive: true, required: true },
    {
      key: "baseUrl",
      label: required ? "Listening address" : "Listening address (optional)",
      type: "url",
      required,
      helpText: required
        ? "Paste the complete ListenBrainz-compatible base URL, including /1/. HTTPS is required outside your private network."
        : "Leave blank for ListenBrainz. A compatible server can use HTTPS, or HTTP on your private network.",
    },
  ];
}

const builtInSettings: Record<string, ProviderSetting[]> = {
  spotify: [
    {
      key: "sessionCookie",
      label: "Spotify browser session (sp_dc)",
      type: "password",
      sensitive: true,
      required: true,
      helpText: "Paste the sp_dc value or full Cookie header.",
    },
  ],
  deezer: [
    {
      key: "arl",
      label: "ARL cookie",
      type: "password",
      sensitive: true,
      required: true,
    },
  ],
  qobuz: [
    { key: "userAuthToken", label: "User auth token", type: "password", sensitive: true, required: true },
    { key: "userId", label: "User ID", type: "text", required: true },
  ],
  lastfm: [
    { key: "apiKey", label: "Application API key", type: "password", sensitive: true, required: true },
    { key: "sharedSecret", label: "Application shared secret", type: "password", sensitive: true, required: true },
    { key: "username", label: "Last.fm username", type: "text", required: true },
    {
      key: "password",
      label: "Last.fm password",
      type: "password",
      sensitive: true,
      required: true,
      helpText: "Used once to request a session and never stored.",
    },
  ],
  listenbrainz: listeningServiceSettings(false, "ListenBrainz token"),
  "multi-scrobbler": listeningServiceSettings(true),
  koito: listeningServiceSettings(true),
};

export function accountSettings(provider: ProviderDefinition) {
  return provider.accountSettings?.length
    ? provider.accountSettings
    : provider.implementationOrigin === "extension"
      ? []
      : (builtInSettings[provider.id] ?? []);
}

export function settingDefault(field: ProviderSetting) {
  if (field.sensitive || field.defaultValueJson == null) return field.type === "toggle" ? false : "";
  try {
    const value: unknown = JSON.parse(field.defaultValueJson);
    return field.type === "toggle" ? value === true : value == null ? "" : String(value);
  } catch {
    return field.type === "toggle" ? false : "";
  }
}

export function sourceServerFields(provider: ProviderDefinition) {
  const fields = provider.configSchema ?? [];
  return {
    standard: fields.filter(field => !field.advanced),
    advanced: fields.filter(field => field.advanced),
  };
}

export const sourceNeedsAccount = (provider: ProviderDefinition) =>
  accountSettings(provider).some(field => field.required);

export function secretFromForm(provider: ProviderDefinition, data: FormData) {
  return Object.fromEntries(
    accountSettings(provider)
      .filter(field => !(provider.id === "lastfm" && field.key === "password"))
      .map(field => [
        field.key,
        field.type === "toggle" ? data.get(field.key) === "on" : String(data.get(field.key) ?? ""),
      ]),
  );
}

export function supportedAudiences(source: { supportedAudiences?: ("Personal" | "Shared")[] }) {
  return source.supportedAudiences ?? ["Personal", "Shared"];
}

export function sharingDescription(source: { providerId?: string; id?: string; sharingDescription?: string | null }) {
  if (source.sharingDescription) return source.sharingDescription;
  if (["lastfm", "listenbrainz", "multi-scrobbler", "koito"].includes(source.providerId ?? source.id ?? ""))
    return "Plays from listeners without their own account are sent here.";
  return "Everyone in the household can use this account. Personal accounts take priority.";
}
