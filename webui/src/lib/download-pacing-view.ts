import { relativeTime } from "./activity";
import type { ProviderAccount } from "./api";
import type {
  DownloadPacing,
  DownloadPacingAccount,
  DownloadPacingService,
  StoppedDownloadAccount,
} from "./download-pacing";

export const pacingLimits = { gapSeconds: 24 * 60 * 60, dailyLimit: 10_000 } as const;
type Rule = { gapSeconds: number; dailyLimit: number };

/** A gap between starts in the largest units that read naturally: "30 s", "2 min", "1 h 30 min"; 0 is off. */
export function formatGap(seconds: number) {
  if (seconds <= 0) return "no gap";
  const hours = Math.floor(seconds / 3600),
    minutes = Math.floor((seconds % 3600) / 60),
    rest = seconds % 60;
  // A number never wraps away from its unit.
  return [hours ? `${hours}\u00a0h` : "", minutes ? `${minutes}\u00a0min` : "", rest ? `${rest}\u00a0s` : ""]
    .filter(Boolean)
    .join(" ");
}

export function ruleSummary(rule: Rule) {
  if (rule.gapSeconds <= 0 && rule.dailyLimit <= 0) return "Not paced";
  const gap = rule.gapSeconds > 0 ? `A start every ${formatGap(rule.gapSeconds)}` : "No gap between starts";
  const daily = rule.dailyLimit > 0 ? `up to ${rule.dailyLimit.toLocaleString()} a day` : "no daily limit";
  return `${gap}, ${daily}`;
}

/** The service's own line: what applies now, and the default when it was changed. */
export function serviceSummary(service: DownloadPacingService) {
  const current = ruleSummary(service);
  if (service.isDefault) return `${current} (default)`;
  return `${current}. Default: ${ruleSummary({ gapSeconds: service.defaultGapSeconds, dailyLimit: service.defaultDailyLimit }).toLowerCase()}`;
}

function whole(text: string, max: number) {
  const trimmed = text.trim();
  if (!/^\d+$/.test(trimmed)) return null;
  const value = Number(trimmed);
  return value <= max ? value : null;
}

/** Reads the two fields; both must be whole numbers in the server's range, and 0 switches either off. */
export function parsePacing(gapText: string, dailyText: string): { rule: Rule } | { error: string } {
  const gapSeconds = whole(gapText, pacingLimits.gapSeconds),
    dailyLimit = whole(dailyText, pacingLimits.dailyLimit);
  if (gapSeconds == null)
    return { error: `Choose a gap of 0 to ${pacingLimits.gapSeconds.toLocaleString()} seconds; 0 switches it off.` };
  if (dailyLimit == null)
    return { error: `Choose 0 to ${pacingLimits.dailyLimit.toLocaleString()} starts a day; 0 switches it off.` };
  return { rule: { gapSeconds, dailyLimit } };
}

/** An account by the name people know it by, or the service itself when downloads use no account. */
export function pacingAccountName(
  providerAccountId: string | null,
  accounts: readonly Pick<ProviderAccount, "id" | "displayName" | "customLabel" | "ownerDisplayName">[],
) {
  if (!providerAccountId) return "Without an account";
  const account = accounts.find(item => item.id === providerAccountId);
  if (!account) return "An account no longer listed";
  const name = account.customLabel || account.displayName;
  return account.ownerDisplayName ? `${name} (${account.ownerDisplayName})` : name;
}

/** How one account's turns stand right now. */
export function pacingAccountLine(
  account: DownloadPacingAccount,
  rule: Pick<DownloadPacingService, "dailyLimit">,
  now = Date.now(),
) {
  const parts = [account.lastStartAt ? `Last start ${relativeTime(account.lastStartAt, "")}` : "No start yet"];
  if (account.nextStartAt && Date.parse(account.nextStartAt) > now)
    parts.push(`next ${relativeTime(account.nextStartAt, "")}`);
  if (account.waiting > 0) parts.push(`${account.waiting.toLocaleString()} waiting`);
  parts.push(
    rule.dailyLimit > 0
      ? `${account.startsToday.toLocaleString()} of ${rule.dailyLimit.toLocaleString()} today`
      : `${account.startsToday.toLocaleString()} today`,
  );
  return parts.join(" · ");
}

export function stoppedLine(stopped: StoppedDownloadAccount) {
  const reason = stopped.reason.trim();
  return `${reason}${/[.!?]$/.test(reason) ? "" : "."} Stopped ${relativeTime(stopped.stoppedAt, "a while ago")}.`;
}

/** Each service with its accounts, in the order the server lists services. */
export function pacingRows(pacing: DownloadPacing) {
  return pacing.services.map(service => ({
    service,
    accounts: pacing.accounts.filter(item => item.providerId === service.providerId),
  }));
}

export function serviceName(providerId: string, pacing: DownloadPacing | null) {
  return pacing?.services.find(item => item.providerId === providerId)?.name ?? providerId;
}
