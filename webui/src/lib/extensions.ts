import type { ExtensionPackage, ExtensionSession, ExtensionStoreItem } from "$lib/api";
import { humanize } from "./activity";
import { formatLocalDateTime } from "./dates";

export type SessionSummary = {
  label: string;
  badge: "healthy" | "degraded" | "suggested";
  detail: string;
};

export function sessionSummary(session: ExtensionSession, locale?: string): SessionSummary {
  switch (session.state) {
    case "signed_in":
      return {
        label: "Signed in",
        badge: "healthy",
        detail: session.expiresAt
          ? `${session.renewsAutomatically ? "Renews automatically. " : ""}Session valid until ${formatSessionTime(session.expiresAt, locale)}.`
          : "The extension can use its service.",
      };
    case "verification_pending":
      return {
        label: "Verification needed",
        badge: "suggested",
        detail: "Open the verification page, finish there, then paste the link or code it shows you.",
      };
    case "expired":
      return {
        label: "Sign in needed",
        badge: "degraded",
        detail: "Sign in again to keep using this service.",
      };
    default:
      return {
        label: "Not signed in",
        badge: "suggested",
        detail: "This extension needs a one-time verification before it can use its service.",
      };
  }
}

const sessionReasons: Record<string, string> = {
  grant_required: "Paste the link or code shown after verification.",
  grant_invalid: "That isn't a sign-in link. Copy the full link or code shown after verification.",
  grant_wrong_extension:
    "That sign-in link belongs to a different extension. Start verification here and use the new link.",
  grant_rejected: "The service rejected this code. It may have expired or already been used. Start verification again.",
  session_rejected: "The service refused to start a sign-in for this extension version. Check for an extension update.",
  provider_unavailable: "The sign-in service is unavailable right now. Try again in a few minutes.",
  origin_not_approved:
    "The sign-in service isn't in this extension's approved network access. Use Review access to allow it, then try again.",
  unexpected_response:
    "The sign-in service returned an unexpected response. Try again, or check for an extension update.",
  session_unreadable:
    "The saved sign-in couldn't be read, usually after restoring a backup made by an older version. Sign in again.",
};

export function renewalFailureText(reasonCode?: string | null, expiresAt?: string | null) {
  if (!reasonCode) return "";
  if (reasonCode === "renewal_capped") {
    const limit = expiresAt
      ? `past ${new Date(expiresAt).toLocaleString(undefined, { weekday: "short", hour: "numeric", minute: "2-digit" })}`
      : "any further";
    return `This service limits how long a sign-in lasts, so it can't be renewed ${limit}. Sign in again before then to avoid an interruption.`;
  }
  if (reasonCode === "verification_required")
    return "The sign-in reached the service's time limit and needs verifying again. Use Sign in to do that.";
  const reasons: Record<string, string> = {
    provider_unavailable: "The sign-in service is unavailable.",
    renewal_rejected: "The sign-in service refused renewal.",
    origin_not_approved: "The sign-in service needs approved network access.",
    unexpected_response: "The sign-in service returned an unexpected response.",
  };
  return `Last automatic renewal failed. ${reasons[reasonCode] ?? "Renewal could not complete."} Your sign-in was kept; renewal will be retried while the session is valid.`;
}

const packageFailureReasons: Record<string, string> = {
  required_permission_denied: "A required permission was denied during review.",
  staged_contents_invalid: "The staged package changed before it could be enabled.",
  runtime_validation_failed: "The extension failed runtime validation before it could start.",
  activation_failed: "The extension could not be enabled.",
  staging_cancelled: "Package staging was cancelled before the extension could start.",
};

export function sessionReasonText(reasonCode?: string | null) {
  if (!reasonCode) return "";
  return sessionReasons[reasonCode] ?? "Sign-in didn't complete. Try again.";
}

export function extensionFailureReason(reasonCode?: string | null) {
  if (!reasonCode) return "The extension could not be enabled.";
  return (
    packageFailureReasons[reasonCode.trim().toLowerCase()] ??
    "The extension failed before it could start. Retry the package or install it again."
  );
}

export function extensionAttentionRow(
  item: ExtensionPackage,
  update?: ExtensionStoreItem,
  previous?: ExtensionPackage,
) {
  const state = item.state.toLowerCase();
  const review = item.permissionReviewRequired || state === "reviewrequired";
  if (item.goingBack)
    return {
      subtitle: `Going back ${previous ? `${previous.version} → ` : "to version "}${item.version}`,
      pill: "Going back",
      tone: "neutral" as const,
      action: review ? "review" : "enable",
    };
  if (review && !update && previous?.updatesItself)
    return {
      subtitle: `Update needs your review · ${previous.version} → ${item.version}`,
      pill: "New access",
      tone: "warn" as const,
      action: "review",
    };
  const change = update
    ? `${item.version} → ${update.version}`
    : previous
      ? `${previous.version} → ${item.version}`
      : "";
  const action = update ? "update" : review ? "review" : state === "failed" ? "retry" : "enable";
  // Every update with access waits for a review; only one that asks for more than before is "new access".
  const newAccess = review && !item.asksNothingNew;
  if (update || review || state === "staged")
    return {
      subtitle: change
        ? `Update ${change}${newAccess ? " · asks for new access" : review ? " · no new access" : ""}`
        : review
          ? "Access needs review"
          : "Ready to enable",
      pill: newAccess ? "New access" : change || review ? "New version" : "Off",
      tone: newAccess ? ("warn" as const) : ("neutral" as const),
      action,
    };
  if (state === "failed")
    return {
      subtitle: `Couldn't load: ${extensionFailureReason(item.failureCode)}`,
      pill: "Failed",
      tone: "stop" as const,
      action,
    };
  return { subtitle: "Turned off", pill: "Off", tone: "neutral" as const, action };
}

export function verificationHost(url?: string | null) {
  if (!url) return "";
  try {
    const parsed = new URL(url);
    return parsed.protocol === "https:" ? parsed.host : "";
  } catch {
    return "";
  }
}

// The host an extension asks to reach, as the person reads it: URL parsing writes a wildcard as "%2A".
export function permissionHost(value: string) {
  try {
    return decodeURIComponent(new URL(value).host);
  } catch {
    return value;
  }
}

// How one requested permission reads in the review. A cache permission for "*" is the extension's whole cache.
export function permissionWording(kind: string, value: string) {
  const normalized = kind.toLowerCase();
  if (normalized === "network")
    return { title: `Connect to ${permissionHost(value)}`, detail: `Only this address: ${value}` };
  if (normalized === "secret")
    return { title: `Read the saved “${value}” setting`, detail: "Only this one encrypted account setting." };
  return {
    title: value === "*" ? "Keep its own cache" : `Store “${value}” data in its own cache`,
    detail: "Uses a size-limited cache only this extension can see.",
  };
}

function formatSessionTime(value: string, locale?: string) {
  return formatLocalDateTime(value, "at an unknown time", { locale });
}

export function compareVersions(left: string, right: string) {
  const parts = (value: string) =>
    value
      .replace(/^v/i, "")
      .split(/[.+-]/)
      .map(part => (/^\d+$/.test(part) ? Number(part) : part.toLowerCase()));
  const a = parts(left);
  const b = parts(right);
  for (let index = 0; index < Math.max(a.length, b.length); index++) {
    const av = a[index] ?? 0;
    const bv = b[index] ?? 0;
    if (av === bv) continue;
    if (typeof av === "number" && typeof bv === "number") return av - bv;
    if (typeof av === "number") return 1;
    if (typeof bv === "number") return -1;
    return av.localeCompare(bv);
  }
  return 0;
}

export function currentPackages(items: ExtensionPackage[]) {
  const current = new Map<string, ExtensionPackage>();
  for (const item of items) {
    if (!["active", "disabled", "staged", "reviewrequired", "failed"].includes(item.state.toLowerCase())) continue;
    const key = item.extensionId.toLowerCase();
    const existing = current.get(key);
    if (!existing || new Date(item.stagedAt ?? 0) >= new Date(existing.stagedAt ?? 0)) current.set(key, item);
  }
  return [...current.values()];
}

const sameExtension = (left: ExtensionPackage, right: ExtensionPackage) =>
  left.extensionId.toLowerCase() === right.extensionId.toLowerCase();

/** The version an extension runs on, or ran on before it was turned off, whatever waits to replace it. */
export function installedPackage(items: ExtensionPackage[], item: ExtensionPackage) {
  return items.find(entry => sameExtension(entry, item) && ["active", "disabled"].includes(entry.state.toLowerCase()));
}

export type GoBack = { from: ExtensionPackage; to: ExtensionPackage };

/** The step back an extension can take: from its installed version to the one the last update replaced. */
export function goBackChoice(items: ExtensionPackage[], item: ExtensionPackage): GoBack | null {
  const from = installedPackage(items, item);
  const to = items.find(entry => entry.kept && sameExtension(entry, item));
  return from && to ? { from, to } : null;
}

/** Whether an extension's sign-ins stay when it goes back. One made in another catalog isn't used by this one. */
export function goBackKeepsSignIn({ from, to }: GoBack) {
  return from.registryId === to.registryId || !(from.usesSignedSession || to.usesSignedSession);
}

/** A held version isn't offered again until a newer one appears. */
export function isHeldVersion(version: string, heldVersion?: string | null) {
  return Boolean(heldVersion) && compareVersions(version, heldVersion!) <= 0;
}

/** The held version, while a catalog still offers it for this extension. */
export function heldUpdate(store: ExtensionStoreItem[], item: ExtensionPackage) {
  return store.find(
    entry =>
      entry.id.toLowerCase() === item.extensionId.toLowerCase() &&
      compareVersions(entry.version, item.version) > 0 &&
      isHeldVersion(entry.version, item.heldVersion),
  );
}

/** Why a version isn't offered now, and what ends that. */
export function heldVersionText(item: ExtensionPackage) {
  if (!item.heldVersion) return "";
  const why = item.heldVersionFailed
    ? `Version ${item.heldVersion} didn't work, so Allstarr won't try it again.`
    : `You went back from version ${item.heldVersion}, so Allstarr won't offer it again.`;
  return `${why} ${item.updatesItself ? "The extension updates itself to the next one." : "It will offer the next one."}`;
}

/** The running version of an extension that updates itself, while its next version waits for a review. */
export function updateNeedsReview(items: ExtensionPackage[], item: ExtensionPackage) {
  const running = installedPackage(items, item);
  return running?.updatesItself && running.id !== item.id && item.permissionReviewRequired && !item.goingBack
    ? running
    : null;
}

/**
 * What extensions added to the sources: those turned on, one per extension, and those downloaded but waiting for their
 * review before they can be turned on. One the administrator turned off isn't listed.
 */
export function addedExtensions(items: ExtensionPackage[]) {
  const on = new Map<string, ExtensionPackage>();
  for (const item of items) if (item.active) on.set(item.extensionId.toLowerCase(), item);
  const waiting = currentPackages(items).filter(
    item =>
      !item.active &&
      !on.has(item.extensionId.toLowerCase()) &&
      (item.permissionReviewRequired || ["staged", "reviewrequired"].includes(item.state.toLowerCase())),
  );
  const byName = (left: ExtensionPackage, right: ExtensionPackage) => left.displayName.localeCompare(right.displayName);
  return { on: [...on.values()].toSorted(byName), waiting: waiting.toSorted(byName) };
}

const capabilityLabels: Readonly<Record<string, string>> = {
  metadata: "Search and song details",
  streaming: "Streaming",
  download: "Downloads",
  downloads: "Downloads",
  playlist: "Playlists",
  playlists: "Playlists",
  lyrics: "Lyrics",
  scrobbling: "Listening history",
};

export const extensionCapabilityLabel = (value: string) => capabilityLabels[value.toLowerCase()] ?? humanize(value);

/** "Adds search, song details, streaming and playlists." from what an extension says it can do. */
export function extensionAddsSentence(capabilities: string[] = []) {
  const words = [
    ...new Set(
      capabilities.flatMap(value =>
        value.toLowerCase() === "metadata"
          ? ["search", "song details"]
          : [extensionCapabilityLabel(value).toLowerCase()],
      ),
    ),
  ];
  if (!words.length) return "Adds a source.";
  const list = words.length < 2 ? words[0] : `${words.slice(0, -1).join(", ")} and ${words.at(-1)}`;
  return `Adds ${list}.`;
}

// Extensions that only repeat what Allstarr itself does are not offered for install; one already installed keeps its
// updates. Each reason is shown where the catalog would have listed it.
export const redundantExtensions: Readonly<Record<string, string>> = {
  "spotiflac-jellyfin": "Allstarr already uses your Jellyfin server directly.",
};

export function availablePackages(store: ExtensionStoreItem[], installed: ExtensionPackage[]) {
  const own = new Map(installed.map(item => [item.extensionId.toLowerCase(), item]));
  return store.filter(item => {
    const current = own.get(item.id.toLowerCase());
    return current
      ? compareVersions(item.version, current.version) > 0 && !isHeldVersion(item.version, current.heldVersion)
      : !Object.hasOwn(redundantExtensions, item.id.toLowerCase());
  });
}

export function redundantOffers(store: ExtensionStoreItem[], installed: ExtensionPackage[]) {
  const ids = new Set(installed.map(item => item.extensionId.toLowerCase()));
  return store
    .filter(item => !ids.has(item.id.toLowerCase()) && Object.hasOwn(redundantExtensions, item.id.toLowerCase()))
    .map(item => ({ name: item.displayName, reason: redundantExtensions[item.id.toLowerCase()] }));
}

export function valueChanges(current: string[], previous: string[]) {
  const before = new Set(previous);
  const after = new Set(current);
  return [
    ...current.map(value => ({ value, change: before.has(value) ? "unchanged" : "added" })),
    ...previous.filter(value => !after.has(value)).map(value => ({ value, change: "removed" })),
  ] as const;
}

export function extensionReviewAction({
  needsPermissions,
  update,
  back = false,
  keepOff = false,
  busy = false,
  retry = false,
}: {
  needsPermissions: boolean;
  update: boolean;
  back?: boolean;
  keepOff?: boolean;
  busy?: boolean;
  retry?: boolean;
}) {
  if (busy) return back ? "Going back…" : update ? "Updating…" : "Turning on…";
  if (retry) return "Try again";
  const step = back ? "Go back" : update ? "Update" : "Turn on";
  if (!needsPermissions) return step;
  return keepOff ? "Approve, keep off" : `Approve and ${step.toLowerCase()}`;
}

// The catalog the setup guide offers every installation: version 2's built-in source has shut down, and these
// extensions are what plays music nobody here owns without an account. The project was renamed; "SpotiFLAC" is the
// name people know.
export const spotiflacCatalog = {
  name: "SpotiFLAC extensions (Mornye)",
  url: "https://raw.githubusercontent.com/mornyeapp/Mornye-Extension/main/registry.json",
  page: "https://github.com/mornyeapp/Mornye-Extension",
};

// The catalog's extensions that search and play without an account of the listener's own, in the order the setup
// guide names them. The catalog itself doesn't say which need one, so they are listed here and shown first.
const withoutAccount = ["deezer", "tidal-web", "qobuz-web", "ytmusic-spotiflac", "soundcloud"];

/** Where an extension sits among those that need no account, or -1 when it isn't one of them. */
export function noAccountRank(id: string) {
  const key = id.toLowerCase().replace(/^spotiflac-/, "");
  return withoutAccount.indexOf(key);
}

/** Catalog entries with the ones that need no account first, in their guide order; the rest keep their order. */
export function noAccountFirst<T extends { id: string }>(items: T[]) {
  const rank = (item: T) => {
    const index = noAccountRank(item.id);
    return index < 0 ? withoutAccount.length : index;
  };
  return items
    .map((item, index) => ({ item, index }))
    .sort((a, b) => rank(a.item) - rank(b.item) || a.index - b.index)
    .map(entry => entry.item);
}
