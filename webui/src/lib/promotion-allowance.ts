import { formatLocalDateTime } from "./dates";
import { formatDownloadSize } from "./downloads";
import type { PromotionAllowanceStatus } from "./library-promotion-api";
import type { PromotionAllowance } from "./promotion-profile-api";

const GiB = 1024 ** 3;
export const allowanceRequestRange = { min: 1, max: 10_000 } as const;
export const allowancePeriodRange = { min: 1, max: 365 } as const;
/** A household that turns the allowance on starts from this, then adjusts it. */
export const suggestedAllowance: PromotionAllowance = { requests: 10, periodDays: 7, storageBytes: null };

export function allowanceEnabled(allowance: PromotionAllowance | undefined | null) {
  return Boolean(allowance && (allowance.requests != null || allowance.storageBytes != null));
}

export function periodLabel(days: number) {
  if (days === 1) return "day";
  if (days === 7) return "week";
  if (days === 30) return "30 days";
  return `${days.toLocaleString()} days`;
}

/** The household's allowance in one line, as Settings shows it. */
export function allowanceSummary(allowance: PromotionAllowance | undefined | null) {
  if (!allowance || !allowanceEnabled(allowance)) return "Off: no limit on what listeners add";
  const parts = [
    allowance.requests != null
      ? `${allowance.requests.toLocaleString()} ${allowance.requests === 1 ? "addition" : "additions"}`
      : null,
    allowance.storageBytes != null ? `${formatDownloadSize(allowance.storageBytes)} of files` : null,
  ].filter(Boolean);
  return `${parts.join(" and ")} per listener every ${periodLabel(allowance.periodDays)}`;
}

export function periodOptions(current: number) {
  const days = [1, 7, 14, 30, 90, 365];
  const options = days.map(value => ({
    value: String(value),
    label: value === 1 ? "1 day" : value === 7 ? "7 days (a week)" : `${value} days`,
  }));
  return days.includes(current)
    ? options
    : [...options, { value: String(current), label: `${current.toLocaleString()} days` }];
}

export function storageOptions(current: number | null) {
  const sizes = [1, 5, 10, 25, 50, 100, 250].map(value => value * GiB);
  const options = [
    { value: "", label: "No storage limit" },
    ...sizes.map(value => ({ value: String(value), label: formatDownloadSize(value) })),
  ];
  return current == null || sizes.includes(current)
    ? options
    : [...options, { value: String(current), label: formatDownloadSize(current) }];
}

/** Reads the additions field: blank is no limit; anything else must be a whole number in range. */
export function parseAllowanceRequests(text: string): { value: number | null } | { error: string } {
  const trimmed = text.trim();
  if (!trimmed) return { value: null };
  const value = Number(trimmed);
  if (!Number.isInteger(value) || value < allowanceRequestRange.min || value > allowanceRequestRange.max)
    return {
      error: `Choose 1 to ${allowanceRequestRange.max.toLocaleString()} additions, or leave it blank for no limit.`,
    };
  return { value };
}

type MeterTone = "info" | "warn";
export type AllowanceMeter = {
  title: string;
  usedUp: boolean;
  bars: { label: string; used: number; limit: number; text: string; tone: MeterTone }[];
  notes: string[];
};

/** What a listener sees about their own allowance; null when they have none (administrators, or the household turned it off). */
export function allowanceMeter(
  status: PromotionAllowanceStatus | null | undefined,
  locale?: string,
): AllowanceMeter | null {
  if (!status?.limited) return null;
  const bars: AllowanceMeter["bars"] = [];
  if (status.limit != null)
    bars.push({
      label: "Additions",
      used: status.used,
      limit: status.limit,
      text: `${status.used.toLocaleString()} of ${status.limit.toLocaleString()} ${status.limit === 1 ? "addition" : "additions"}`,
      tone: status.used >= status.limit ? "warn" : "info",
    });
  if (status.storageBytes != null)
    bars.push({
      label: "Storage",
      used: status.usedBytes,
      limit: status.storageBytes,
      text: `${formatDownloadSize(status.usedBytes)} of ${formatDownloadSize(status.storageBytes)}`,
      tone: status.usedBytes >= status.storageBytes ? "warn" : "info",
    });
  const notes: string[] = [];
  if (status.usedUp)
    notes.push(
      status.freesAt
        ? `Used up. Room frees up ${formatLocalDateTime(status.freesAt, "soon", { locale })}.`
        : "Used up. Room frees up as older additions leave the window.",
    );
  if (status.waiting > 0)
    notes.push(
      `${status.waiting.toLocaleString()} ${status.waiting === 1 ? "addition waits" : "additions wait"} for room and ${status.waiting === 1 ? "starts" : "start"} by ${status.waiting === 1 ? "itself" : "themselves"} then.`,
    );
  if (!status.usedUp && !status.waiting) notes.push("An album counts as one addition.");
  return { title: `Your allowance · every ${periodLabel(status.periodDays)}`, usedUp: status.usedUp, bars, notes };
}
