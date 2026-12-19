import { json } from "./api-client";

/** How often kept and added downloads may start on each account of one service; 0 switches a limit off. */
export type DownloadPacingService = {
  providerId: string;
  name: string;
  gapSeconds: number;
  dailyLimit: number;
  isDefault: boolean;
  defaultGapSeconds: number;
  defaultDailyLimit: number;
};

/** One service account's turns right now. */
export type DownloadPacingAccount = {
  providerId: string;
  providerAccountId: string | null;
  lastStartAt: string | null;
  nextStartAt: string | null;
  waiting: number;
  startsToday: number;
};

/** A service account whose downloads are stopped because it now delivers less than it is set to. */
export type StoppedDownloadAccount = {
  providerId: string;
  providerAccountId: string | null;
  reason: string;
  stoppedAt: string;
};

export type DownloadPacing = {
  services: DownloadPacingService[];
  accounts: DownloadPacingAccount[];
  stopped: StoppedDownloadAccount[];
};

const base = "/api/admin/downloads/pacing";

/** A reply that lacks one of its lists shows that list as empty instead of breaking the card that reads it. */
export function pacingFrom(value: Partial<DownloadPacing> | null | undefined): DownloadPacing {
  const list = <T>(items: T[] | undefined) => (Array.isArray(items) ? items : []);
  return { services: list(value?.services), accounts: list(value?.accounts), stopped: list(value?.stopped) };
}

export function getDownloadPacing() {
  return json<Partial<DownloadPacing>>(base).then(pacingFrom);
}

/** Saves one service's pacing, or returns it to its default with `null`. */
export function saveDownloadPacing(providerId: string, rule: { gapSeconds: number; dailyLimit: number } | null) {
  return json<Partial<DownloadPacing>>(`${base}/${encodeURIComponent(providerId)}`, {
    method: "PUT",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify(rule),
  }).then(pacingFrom);
}

/** Lets a stopped account download again once its subscription is back. */
export function resumeDownloadAccount(providerId: string, providerAccountId: string | null) {
  return json<Partial<DownloadPacing>>(`${base}/resume`, {
    method: "POST",
    headers: { "Content-Type": "application/json" },
    body: JSON.stringify({ providerId, providerAccountId }),
  }).then(pacingFrom);
}
