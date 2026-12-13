import type { AlertChannelKind, AlertDelivery, AlertQuietHours, NotificationEventInfo, ProblemAlertThresholds } from "./api";
import { formatLocalDateTime } from "./dates";

export function alertDeliveryLabel(delivery?: { status: string }) {
  if (!delivery) return "No deliveries yet";
  return ({ queued: "Waiting to send", sending: "Sending", delivered: "Delivered", retrying: "Retrying",
    failed: "Could not deliver", cancelled: "Cancelled", pending: "Waiting to send" } as Record<string, string>)[delivery.status] ?? "Delivery pending";
}

export function alertDate(value?: string | null) {
  return formatLocalDateTime(value, "Time unavailable");
}

export function destinationHost(value: string) {
  try {
    const url = new URL(value.trim());
    return ["https:", "http:"].includes(url.protocol) && !url.username && !url.password && !url.hash && value.length <= 2048 ? url.host : "";
  } catch { return ""; }
}

export function parsePermittedHosts(value: string): string[] | null {
  const entries = value.split(/\r?\n/).map(host => host.trim()).filter(Boolean);
  if (entries.length > 32) return null;
  const result: string[] = [];
  for (const host of entries) {
    if (host.length > 255 || /[/?#@\s]/.test(host)) return null;
    try { if (!new URL(`https://${host}`).hostname) return null; } catch { return null; }
    if (!result.some(existing => existing.toLowerCase() === host.toLowerCase())) result.push(host);
  }
  return result;
}

export type AlertThresholdDraft = Record<"warningGiB" | "warningPercent" | "criticalGiB" | "criticalPercent" | "hysteresisGiB" | "hysteresisPercent" | "cooldownMinutes", number | undefined>;
const gib = 1024 ** 3;
export function thresholdDraft(value: ProblemAlertThresholds): AlertThresholdDraft {
  return { warningGiB: value.warningBytes / gib, warningPercent: value.warningPercent,
    criticalGiB: value.criticalBytes / gib, criticalPercent: value.criticalPercent,
    hysteresisGiB: value.hysteresisBytes / gib, hysteresisPercent: value.hysteresisPercent, cooldownMinutes: value.cooldownMinutes };
}

export function thresholdsFromDraft(draft: AlertThresholdDraft): ProblemAlertThresholds | null {
  if (Object.values(draft).some(value => typeof value !== "number" || !Number.isFinite(value))) return null;
  const value = { warningBytes: Math.round(Number(draft.warningGiB) * gib), warningPercent: Number(draft.warningPercent),
    criticalBytes: Math.round(Number(draft.criticalGiB) * gib), criticalPercent: Number(draft.criticalPercent),
    hysteresisBytes: Math.round(Number(draft.hysteresisGiB) * gib), hysteresisPercent: Number(draft.hysteresisPercent), cooldownMinutes: Number(draft.cooldownMinutes) };
  return value.criticalBytes >= 0 && value.warningBytes >= value.criticalBytes && value.warningBytes <= 2 ** 50 &&
    value.criticalPercent >= 0 && value.warningPercent >= value.criticalPercent && value.warningPercent <= 99 &&
    value.hysteresisBytes >= 0 && value.hysteresisBytes <= 2 ** 50 && value.hysteresisPercent >= 0 && value.hysteresisPercent <= 50 &&
    Number.isInteger(value.cooldownMinutes) && value.cooldownMinutes >= 1 && value.cooldownMinutes <= 1440 ? value : null;
}

export const channelKinds: { value: AlertChannelKind; label: string }[] = [
  { value: "ntfy", label: "ntfy" }, { value: "discord", label: "Discord" }, { value: "telegram", label: "Telegram" },
  { value: "gotify", label: "Gotify" }, { value: "webhook", label: "Webhook" },
];
export const channelKindLabel = (kind: string) => channelKinds.find(item => item.value === kind)?.label ?? "Webhook";
/** Telegram and Gotify keep a token beside the address, so their destination never carries over to another kind. */
export const hasCredentials = (kind: string) => kind === "telegram" || kind === "gotify";

export type DestinationDraft = { destination: string; token: string; chatId: string };
export type DestinationInput = { destination?: string; token?: string; chatId?: string };
export type DestinationResult = { input: DestinationInput; problem: "" } | { input: null; problem: string };
const telegramToken = /^[0-9]{3,20}:[A-Za-z0-9_-]{20,100}$/;
const telegramChat = /^(-?[0-9]{1,20}|@[A-Za-z0-9_]{5,64})$/;
const gotifyToken = /^[A-Za-z0-9._-]{6,128}$/;

/**
 * What a channel save sends for its destination. Blank fields keep the saved destination when that is possible: the
 * same kind, or two address-only kinds. The server checks the same rules; this only explains them before saving.
 */
export function destinationInput(kind: AlertChannelKind, draft: DestinationDraft, saved: { kind: string; hasDestination: boolean } | null): DestinationResult {
  const destination = draft.destination.trim(), token = draft.token.trim(), chatId = draft.chatId.trim();
  const keeps = Boolean(saved?.hasDestination && (saved.kind === kind || !hasCredentials(saved.kind) && !hasCredentials(kind)));
  if (!destination && !token && !chatId)
    return keeps ? { input: {}, problem: "" } : { input: null, problem: saved?.hasDestination ? "Enter the destination again for the new channel type." : "Enter where to send messages." };
  if (kind === "telegram") {
    if (!telegramToken.test(token)) return { input: null, problem: "Enter the bot token BotFather gave you." };
    if (!telegramChat.test(chatId)) return { input: null, problem: "Enter a chat id (a number) or a public channel name starting with @." };
    if (destination && !destinationHost(destination)) return { input: null, problem: "Enter the Bot API server as an http or https address, or leave it blank." };
    return { input: { token, chatId, ...(destination ? { destination } : {}) }, problem: "" };
  }
  if (kind === "gotify") {
    if (!destinationHost(destination)) return { input: null, problem: "Enter the Gotify server as an http or https address." };
    if (!gotifyToken.test(token)) return { input: null, problem: "Enter the Gotify application token." };
    return { input: { destination, token }, problem: "" };
  }
  if (!destinationHost(destination)) return { input: null, problem: "Enter an http or https address without a username or #fragment." };
  return { input: { destination }, problem: "" };
}

export function eventGroups(events: NotificationEventInfo[]) {
  return { problems: events.filter(item => item.group === "problem"), goodNews: events.filter(item => item.group === "good-news") };
}

/** "All 4 problems · 6 of 11 good news", from the channel's effective choices. */
export function eventSummary(chosen: Record<string, boolean> | undefined, events: NotificationEventInfo[]) {
  const { problems, goodNews } = eventGroups(events);
  const part = (items: NotificationEventInfo[], noun: string) => {
    const on = items.filter(item => chosen?.[item.kind]).length;
    return on === 0 ? `no ${noun}` : on === items.length ? `all ${items.length} ${noun}` : `${on} of ${items.length} ${noun}`;
  };
  return events.length ? `Sends ${part(problems, "problems")} and ${part(goodNews, "good news")}` : "";
}

const placeholderPattern = /\{([^{}]*)\}/g;
/** Why the wording can't be saved, or "" when it can; the server applies the same limits. */
export function templateProblem(text: string, placeholders: readonly string[]) {
  if (!text.trim()) return "Enter the message wording.";
  if (text.length > 400) return "Keep the wording to 400 characters.";
  if (/[\u0000-\u001f\u007f]/.test(text)) return "Keep the wording on one line.";
  const unknown = [...text.matchAll(placeholderPattern)].map(match => match[1]).filter(name => !placeholders.includes(name));
  return unknown.length ? `{${unknown[0]}} is not a placeholder. Use ${placeholders.map(name => `{${name}}`).join(", ")}.` : "";
}

/** Inserts a placeholder where the cursor was, replacing any selection. */
export function insertPlaceholder(text: string, name: string, start = text.length, end = start) {
  const at = Math.max(0, Math.min(start, text.length)), until = Math.max(at, Math.min(end, text.length));
  const token = `{${name}}`;
  return { text: text.slice(0, at) + token + text.slice(until), cursor: at + token.length };
}

const timePattern = /^([01][0-9]|2[0-3]):[0-5][0-9]$/;
export function validTimeZone(value: string) {
  if (!value.trim() || value.length > 100) return false;
  try { new Intl.DateTimeFormat("en", { timeZone: value.trim() }); return true; } catch { return false; }
}
export function quietHoursProblem(value: AlertQuietHours) {
  if (!timePattern.test(value.start) || !timePattern.test(value.end) || value.start === value.end) return "Choose two different times, such as 22:00 and 07:00.";
  return validTimeZone(value.timeZoneId) ? "" : "Enter a time zone such as Europe/Berlin or America/New_York.";
}
export function browserTimeZone() {
  try { return Intl.DateTimeFormat().resolvedOptions().timeZone || "UTC"; } catch { return "UTC"; }
}
export const defaultQuietHours = (timeZoneId = browserTimeZone()): AlertQuietHours => ({ enabled: false, start: "22:00", end: "07:00", timeZoneId });
export const quietSummary = (value: AlertQuietHours | null | undefined) => value?.enabled ? `Quiet ${value.start}–${value.end}` : "";

/** What a delivery was about: a test, a piece (or batch) of good news, or a problem opening or clearing. */
export function deliverySubject(delivery: AlertDelivery, events: NotificationEventInfo[]) {
  const heading = events.find(item => item.kind === delivery.kind)?.heading;
  if (delivery.event === "test") return heading ? `Test: ${heading}` : "Test message";
  if (delivery.event === "listener") return heading ?? "Good news";
  const base = heading ?? "Problem alert";
  return delivery.event === "resolved" ? `${base} (cleared)` : delivery.event === "escalated" ? `${base} (worse)` : base;
}

/** The delivery's state in words; good news held for batching or quiet hours says when it goes out. */
export function deliveryStatus(delivery: AlertDelivery, now = Date.now()) {
  if (delivery.status === "pending" && delivery.nextAttemptAt && Date.parse(delivery.nextAttemptAt) > now) return `Waits until ${alertDate(delivery.nextAttemptAt)}`;
  if (delivery.status === "retrying" && delivery.nextAttemptAt) return `Retrying at ${alertDate(delivery.nextAttemptAt)}`;
  return alertDeliveryLabel(delivery);
}
export const deliveryTone = (status: string): "ok" | "warn" | "stop" | "neutral" =>
  status === "delivered" ? "ok" : status === "failed" ? "stop" : status === "retrying" ? "warn" : "neutral";
