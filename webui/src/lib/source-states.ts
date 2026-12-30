// What the Sources pages say about each service and account: its one word, the sentence after it and what to do next.
import { relativeTime } from "./activity";
import type {
  AppleDownloadStatus,
  ExtensionSessionState,
  ProviderAccount,
  ProviderDefinition,
  ProviderHealth,
  ProviderScore,
  ProviderSetting,
  ProviderSummary,
  ScrobbleDelivery,
  UiSchema,
} from "./api";
import { sessionSummary } from "./extensions";
import { deliveryBreakdown } from "./source-deliveries";
import {
  accountDisplayLabel,
  checkGuide,
  checkName,
  isPausedCheck,
  providerDisplayName,
  serviceWorkSentence,
  settingDefault,
  sourceDescription,
  sourceMetrics,
  sourceNeedsAccount,
  sourceOriginLabel,
  sourceProblemLabel,
  sourceStatus,
  sourceStatusLabel,
  sourceTimingLabel,
  sourceWordTone,
  summaryWords,
  workSentence,
  workSplit,
} from "./sources";

/** The server's answers the page has so far. */
export type KnownSources = {
  providers: ProviderDefinition[];
  accounts: ProviderAccount[];
  health: ProviderHealth[];
  summaries: ProviderSummary[];
  scores: ProviderScore[];
  deliveries: ScrobbleDelivery[];
  currentUserId: string;
};

const sameId = (left: string, right: string) => left.toLowerCase() === right.toLowerCase();

export const serviceOf = (id: string, { providers }: Pick<KnownSources, "providers">) =>
  providers.find(item => sameId(item.id, id));
export const accountsOf = (id: string, { accounts }: Pick<KnownSources, "accounts">) =>
  accounts.filter(account => sameId(account.providerId, id));
export const checksOf = (id: string, { health }: Pick<KnownSources, "health">) =>
  health.filter(item => sameId(item.provider, id));
export const scoreOf = (id: string, { scores }: Pick<KnownSources, "scores">) =>
  scores.find(item => sameId(item.providerId, id));

/** Services in use first, those that need something at the top; then ones without an account, then ones turned off. */
export function sortServices(
  providers: ProviderDefinition[],
  { accounts, health }: Pick<KnownSources, "accounts" | "health">,
) {
  const section = (item: ProviderDefinition) =>
    sourceStatus(item, accounts, health) === "disabled"
      ? 2
      : !sourceNeedsAccount(item) || accountsOf(item.id, { accounts }).some(account => account.enabled)
        ? 0
        : 1;
  const order: Record<string, number> = {
    degraded: 0,
    needs_verification: 1,
    needs_config: 1,
    partial_config: 1,
    available: 2,
    configured: 3,
    healthy: 4,
    disabled: 5,
  };
  const rank = (item: ProviderDefinition) => order[sourceStatus(item, accounts, health)] ?? 2;
  return providers.toSorted(
    (left, right) => section(left) - section(right) || rank(left) - rank(right) || left.name.localeCompare(right.name),
  );
}

/** The services a lyrics search can ask, in the search order, each with the account it would use. */
export function lyricSearchSources(
  schema: UiSchema | null,
  { accounts, currentUserId }: Pick<KnownSources, "accounts" | "currentUserId">,
) {
  const ordered = schema?.priorityGroups?.find(group => group.id === "metadata")?.providers ?? [];
  const rank = (id: string) => (ordered.includes(id) ? ordered.indexOf(id) : ordered.length);
  return (schema?.providers ?? [])
    .filter(
      item =>
        item.useMode !== "off" &&
        item.status !== "disabled" &&
        (item.categories?.includes("metadata") ||
          item.runtimeCapabilities?.some(capability => capability.id === "metadata" && capability.canAttempt)),
    )
    .toSorted((left, right) => rank(left.id) - rank(right.id))
    .map(provider => {
      const usable = accounts.filter(item => item.providerId === provider.id && item.enabled);
      return {
        provider,
        account:
          usable.find(item => item.ownerUserId === currentUserId) ??
          usable.find(item => item.scope === "Shared") ??
          null,
      };
    });
}

// A service whose only connections are ones its extension made by itself: nobody signs in to it.
export function connectsByItself(item: ProviderDefinition, known: KnownSources) {
  const own = accountsOf(item.id, known).filter(account => !account.leftover);
  return own.length > 0 && own.every(account => account.automatic);
}

// The checks of a service that count: its own and those of accounts in use, never a leftover's.
const inUseChecks = (item: ProviderDefinition, known: KnownSources) =>
  checksOf(item.id, known).filter(check => !check.accountLeftover && !check.stale);

// An account that is connected but switched off (an imported one whose sign-in failed) is not missing setup.
const accountOff = (item: ProviderDefinition, known: KnownSources) =>
  accountsOf(item.id, known).some(account => !account.enabled);

// When the service lets Allstarr use what it paused again: the soonest retry it gave.
function sourceRetryAt(item: ProviderDefinition, known: KnownSources) {
  const soonest = (times: (string | null | undefined)[]) =>
    times.filter((value): value is string => Boolean(value)).toSorted()[0];
  return (
    soonest(
      inUseChecks(item, known)
        .filter(check => isPausedCheck(check))
        .map(check => check.retryAt ?? check.automaticRetryAt),
    ) ?? soonest(accountsOf(item.id, known).map(account => account.retryAt))
  );
}

function sourceWorkLine(item: ProviderDefinition, known: KnownSources) {
  return serviceWorkSentence(
    inUseChecks(item, known),
    id => {
      const account = known.accounts.find(entry => entry.id === id);
      if (!account) return "one account";
      const label = accountDisplayLabel(account, item.name);
      if (label) return label;
      if (account.scope === "Shared") return "the shared account";
      if (account.ownerUserId === known.currentUserId) return "your account";
      return account.ownerDisplayName ? `${account.ownerDisplayName}'s account` : "a personal account";
    },
    sourceRetryAt(item, known),
  );
}

// What a service row and the panel's summary say about a service, after its one word.
function sourceState(item: ProviderDefinition, known: KnownSources) {
  const { accounts, health, summaries } = known;
  const problem = sourceProblemLabel(item, accounts, health);
  const state = sourceStatus(item, accounts, health);
  if (item.useMode === "off" || state === "disabled") return "Not used";
  if (problem || state === "degraded") return sourceWorkLine(item, known) || problem || "Some checks aren't passing";
  if (state === "needs_verification") return "Sign in again to use it";
  if (state === "needs_config")
    return accountOff(item, known) ? "Sign in again to switch the account on" : "Connect an account to use this source";
  const timing = sourceTimingLabel(
    item,
    summaries.find(entry => sameId(entry.providerId, item.id)),
  );
  const measured = [
    scoreOf(item.id, known)?.quality?.typical,
    ["Not applicable", "Not measured yet"].includes(timing) ? "" : timing,
  ]
    .filter(Boolean)
    .join(" · ");
  if (measured) return measured;
  if (sourceNeedsAccount(item)) return "Account connected";
  return connectsByItself(item, known) ? "Connects by itself" : "No account needed";
}

export const sourceFact = (item: ProviderDefinition, known: KnownSources) =>
  `${sourceOriginLabel(item)} · ${sourceState(item, known)}`;

/** When the panel's summary says the service was last checked; the check history below agrees with it. */
export function sourceCheckedAt(item: ProviderDefinition, known: KnownSources) {
  if (item.useMode === "off" || sourceStatus(item, known.accounts, known.health) === "disabled") return null;
  return sourceMetrics(item, inUseChecks(item, known)).checkedAt;
}

/** The panel's summary: the service's state and when it was last checked. The header already names its origin. */
export function sourceSentence(item: ProviderDefinition, known: KnownSources) {
  const checked = ["healthy", "degraded"].includes(sourceStatus(item, known.accounts, known.health));
  const line = (checked && sourceWorkLine(item, known)) || sourceState(item, known);
  const checkedAt = sourceCheckedAt(item, known);
  return checkedAt ? `${line} Checked ${relativeTime(checkedAt)}.`.replace(/([^.])\s+Checked/, "$1. Checked") : line;
}

export function sourceLabel(item: ProviderDefinition, known: KnownSources) {
  const state = sourceStatus(item, known.accounts, known.health);
  if (item.useMode === "off" || state === "disabled") return "Off";
  if (state === "needs_config" && accountOff(item, known)) return "Off";
  if (item.useMode === "manualOnly") return "Manual only";
  if (state === "needs_verification") return "Sign in needed";
  if (state === "degraded") {
    const { working } = workSplit(checksOf(item.id, known).filter(check => !check.accountLeftover));
    return working.length ? "Partly working" : "Not working";
  }
  if (state === "healthy") return "Working";
  // Connected but not checked since the server started: nothing yet says it works.
  if (state === "configured") return "Not checked yet";
  // A source in use with nothing to check (a playlist file, public charts) is there to use, not in doubt.
  if (state === "unknown" && !checksOf(item.id, known).length) return "Available";
  return sourceStatusLabel(state);
}

export function sourceTone(item: ProviderDefinition, known: KnownSources): "ok" | "stop" | "warn" | "neutral" {
  const label = sourceLabel(item, known);
  return ["Off", "Manual only", "Available", "Not checked yet"].includes(label) ? "neutral" : sourceWordTone(label);
}

const deliveriesFor = (account: ProviderAccount, { deliveries }: KnownSources) =>
  deliveries.filter(
    item =>
      item.destinationAccountId === account.id ||
      (!item.destinationAccountId && item.suggestedDestinationAccountId === account.id),
  );

/** Why an account's listens are waiting, so "35 waiting" says what kind of problem it is. */
export const waitingDetail = (account: ProviderAccount, known: KnownSources) =>
  deliveryBreakdown(deliveriesFor(account, known));

/**
 * One word per account, the same everywhere on the page: Working, Partly working, Sign in needed, Not working, Off or
 * Not checked yet. Listens waiting to be sent say so instead.
 */
export function accountState(account: ProviderAccount, known: KnownSources): string {
  if (account.leftover) return "Not used";
  if (!account.enabled) return "Off";
  const waiting = deliveriesFor(account, known).length;
  if (waiting) return `${waiting} waiting`;
  if (account.summary) return summaryWords[account.summary];
  if (
    !serviceOf(account.providerId, known)?.usesSignedSession &&
    (!account.secret.configured || account.secret.revoked)
  )
    return "Sign in needed";
  const checks = checksOf(account.providerId, known).filter(
    item => (!item.providerAccountId || item.providerAccountId === account.id) && !item.stale,
  );
  if (checks.some(item => item.providerAccountId === account.id && item.signInExpired)) return "Sign in needed";
  const { working, failing, paused } = workSplit(checks);
  if (failing.length || paused.length) return working.length ? "Partly working" : "Not working";
  return working.length ? "Working" : "Not checked yet";
}

/** What an account can and can't do, in one sentence. */
export function accountWork(account: ProviderAccount, checks: ProviderHealth[]) {
  if (!account.working && !account.failing) {
    const split = workSplit(checks);
    return workSentence(split.working, split.failing, split.paused, account.retryAt);
  }
  // The server's failing list doesn't say why; a retry time means the service paused them.
  const failing = account.failing ?? [];
  return account.retryAt
    ? workSentence(account.working ?? [], [], failing, account.retryAt)
    : workSentence(account.working ?? [], failing, [], account.retryAt);
}

/** One banner per account says what needs a sign-in, instead of the same sentence on every check. */
export function accountSignIn(account: ProviderAccount, checks: ProviderHealth[], known: KnownSources) {
  if (account.leftover || !account.enabled) return null;
  // A session extension's sign-in is its session: an older check that said "sign in" doesn't count once it's signed in.
  const signedSession = serviceOf(account.providerId, known)?.usesSignedSession;
  if (signedSession && account.session?.state === "signed-in") return null;
  const needing = checks
    .filter(item => !item.stale && !item.ready && checkGuide(item.reasonCode)?.signIn)
    .map(item => checkName(item.capability));
  if (!needing.length && accountState(account, known) !== "Sign in needed") return null;
  const name = providerDisplayName(known.providers, account.providerId);
  const otherWorks = accountsOf(account.providerId, known).some(
    item => item.id !== account.id && !item.leftover && accountState(item, known) === "Working",
  );
  return {
    title: !signedSession && !account.secret.configured ? `${name} isn't signed in` : `Sign in to ${name} again`,
    detail: otherWorks
      ? "Another account for this service works. If you don't need this one, remove it."
      : needing.length
        ? `${new Intl.ListFormat("en", { type: "conjunction" }).format(needing)} ${needing.length === 1 ? "needs" : "need"} it.`
        : "Its checks can't run until then.",
  };
}

/** The sign-in of an extension connection in a sentence, for readers who don't manage it. */
export function accountSessionLine({ session }: ProviderAccount) {
  const states: Record<string, ExtensionSessionState> = {
    "signed-in": "signed_in",
    "needs-verification": "verification_pending",
    expired: "expired",
  };
  const summary = sessionSummary({
    state: states[session?.state ?? ""] ?? "signed_out",
    expiresAt: session?.expiresAt,
    renewsAutomatically: session?.renewsAutomatically,
  });
  return `${summary.label}. ${summary.detail}`;
}

export function accountSettingValue(account: ProviderAccount, field: ProviderSetting) {
  if (field.sensitive) return account.configuredFields?.includes(field.key) ? "Stored" : "Not set";
  const value = account.configuration?.[field.key] ?? settingDefault(field);
  if (value === "" || value == null) return "Not set";
  if (field.type === "toggle") return value === true || value === "true" ? "Enabled" : "Disabled";
  return String(value);
}

type AccountCheck = { providerId: string; reason: string; enabled: boolean };
type ImportStatus = { accountChecks?: AccountCheck[]; lastResult?: { accountChecks?: AccountCheck[] } | null };

/**
 * Why an account brought over from Allstarr 2 was left off, by service: the latest check of each account across every
 * import, so a later import doesn't hide an earlier one's reasons.
 */
export function importedAccountReasons(status: ImportStatus): Record<string, string> {
  const checks = status.accountChecks ?? status.lastResult?.accountChecks ?? [];
  // The reasons were written for the import report; here, on Accounts itself, "in Sources → Accounts" points nowhere.
  return Object.fromEntries(
    checks
      .filter(check => !check.enabled && check.reason)
      .map(check => [
        check.providerId.toLowerCase(),
        check.reason.replace(/\s+(?:in|under) Sources\s*[›→>]\s*Accounts/gi, "").replace(/\s+\./g, "."),
      ]),
  );
}

export const appleLoginState = (status: AppleDownloadStatus | null) =>
  String(status?.login_state || status?.account?.state || "")
    .toLowerCase()
    .replaceAll("-", "_");

export function appleSessionLabel(status: AppleDownloadStatus | null, failed: boolean, administrator: boolean) {
  if (!administrator) return "An administrator manages sign-in";
  if (!status) return failed ? "Couldn't check" : "Checking setup…";
  if (!status.staged || !status.daemon_running || !status.wrapper_healthy) return "Not set up";
  const state = appleLoginState(status);
  if (state.includes("mismatch")) return "Use the same Apple account";
  if (["awaiting_2fa", "awaiting2fa", "needs_2fa", "2fa_required", "two_factor_required"].includes(state))
    return "Waiting for 2FA code";
  return status.logged_in ? "Signed in" : "Signed out";
}

/** What a service is for, in a sentence. */
export function sourcePurpose(item: ProviderDefinition) {
  if (item.id === "apple-musickit")
    return "Browse the public catalog and connect your personal library with a Media User Token and storefront. Playback, downloads and synced lyrics use the same account after step 2.";
  if (item.id === "spotiflac-apple-music")
    return "Apple Music song details, playlists and lyrics through an extension, including configured translation or pronunciation.";
  if (item.description) return sourceDescription(item.description);
  const uses: Record<string, string> = {
    metadata: "song details",
    streaming: "playback",
    download: "downloads",
    playlists: "playlists",
    lyrics: "lyrics",
    scrobbling: "scrobbling",
    intelligence: "recommendations",
  };
  const purposes = (item.categories ?? []).map(category => uses[category.toLowerCase()]).filter(Boolean);
  if (!purposes.length) return "Open to see what this service provides.";
  const list = purposes.length === 1 ? purposes[0] : `${purposes.slice(0, -1).join(", ")} and ${purposes.at(-1)}`;
  return `Used for ${list}.`;
}
