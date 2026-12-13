import { describe, expect, it } from "vitest";
import { alertDate, alertDeliveryLabel, defaultQuietHours, deliveryStatus, deliverySubject, deliveryTone, destinationHost, destinationInput, eventSummary,
  hasCredentials, insertPlaceholder, parsePermittedHosts, quietHoursProblem, quietSummary, templateProblem, thresholdDraft, thresholdsFromDraft } from "./alerts";
import type { NotificationEventInfo } from "./api";

const event = (kind: string, group: "problem" | "good-news", heading: string): NotificationEventInfo =>
  ({ kind, group, heading, defaults: { household: true, personal: true }, template: null, defaultTemplate: null, customized: false });
const events = [event("disk-space", "problem", "Disk space is low"), event("health-check", "problem", "A health check is failing"),
  event("release-added", "good-news", "New release on its way"), event("playlist-changed", "good-news", "Playlist changed"), event("weekly-mixes-ready", "good-news", "Weekly mixes")];
const telegramToken = "123456:abcdefghijklmnopqrstuvwxyz_-AB";

describe("channel destinations", () => {
  const blank = { destination: "", token: "", chatId: "" };
  it("knows which kinds keep a token beside the address", () => {
    expect(["telegram", "gotify"].every(hasCredentials)).toBe(true);
    expect(["ntfy", "discord", "webhook"].some(hasCredentials)).toBe(false);
  });
  it("keeps a saved destination only when the kind can carry it over", () => {
    expect(destinationInput("ntfy", blank, { kind: "ntfy", hasDestination: true })).toEqual({ input: {}, problem: "" });
    expect(destinationInput("webhook", blank, { kind: "discord", hasDestination: true })).toEqual({ input: {}, problem: "" });
    expect(destinationInput("telegram", blank, { kind: "telegram", hasDestination: true })).toEqual({ input: {}, problem: "" });
    expect(destinationInput("telegram", blank, { kind: "ntfy", hasDestination: true }).problem).toContain("again");
    expect(destinationInput("ntfy", blank, { kind: "gotify", hasDestination: true }).problem).toContain("again");
    expect(destinationInput("ntfy", blank, null).problem).toBe("Enter where to send messages.");
  });
  it("sends only the fields each kind takes, trimmed", () => {
    expect(destinationInput("ntfy", { ...blank, destination: " https://notify.example/topic " }, null)).toEqual({ input: { destination: "https://notify.example/topic" }, problem: "" });
    expect(destinationInput("telegram", { destination: "", token: ` ${telegramToken} `, chatId: "-1001234" }, null))
      .toEqual({ input: { token: telegramToken, chatId: "-1001234" }, problem: "" });
    expect(destinationInput("telegram", { destination: "https://bots.example", token: telegramToken, chatId: "@example_channel" }, null).input)
      .toEqual({ token: telegramToken, chatId: "@example_channel", destination: "https://bots.example" });
    expect(destinationInput("gotify", { destination: "https://gotify.example", token: "AbC.123_x", chatId: "" }, null))
      .toEqual({ input: { destination: "https://gotify.example", token: "AbC.123_x" }, problem: "" });
  });
  it("explains incomplete or malformed credentials without echoing them", () => {
    const cases: Array<[Parameters<typeof destinationInput>[0], typeof blank, string]> = [
      ["telegram", { ...blank, chatId: "12345" }, "bot token"],
      ["telegram", { ...blank, token: "not-a-token" }, "bot token"],
      ["telegram", { ...blank, token: telegramToken, chatId: "@ab" }, "chat id"],
      ["telegram", { destination: "ftp://bots.example", token: telegramToken, chatId: "12" }, "Bot API server"],
      ["gotify", { ...blank, token: "AbC.123_x" }, "Gotify server"],
      ["gotify", { ...blank, destination: "https://gotify.example", token: "short" }, "application token"],
      ["webhook", { ...blank, destination: "https://name:pw@hooks.example" }, "username"],
    ];
    for (const [kind, draft, expected] of cases) {
      const result = destinationInput(kind, draft, { kind, hasDestination: true });
      expect(result.input).toBeNull();
      expect(result.problem).toContain(expected);
      for (const value of Object.values(draft).filter(Boolean)) expect(result.problem).not.toContain(value);
    }
  });
});

describe("notification events and wording", () => {
  it("summarizes a channel's choices per group", () => {
    expect(eventSummary({ "disk-space": true, "health-check": true, "release-added": true }, events)).toBe("Sends all 2 problems and 1 of 3 good news");
    expect(eventSummary({}, events)).toBe("Sends no problems and no good news");
    expect(eventSummary({}, [])).toBe("");
  });
  it("accepts only listed placeholders on one line within the limit", () => {
    const placeholders = ["title", "artist", "count", "removed", "link"];
    expect(templateProblem("{artist} released {title}. {link}", placeholders)).toBe("");
    expect(templateProblem("  ", placeholders)).toBe("Enter the message wording.");
    expect(templateProblem("x".repeat(401), placeholders)).toContain("400");
    expect(templateProblem("one\ntwo", placeholders)).toContain("one line");
    expect(templateProblem("{album} is out", placeholders)).toContain("{album} is not a placeholder");
    expect(templateProblem("{} is out", placeholders)).toContain("{} is not a placeholder");
  });
  it("inserts a placeholder at the cursor and replaces a selection", () => {
    expect(insertPlaceholder("New ", "title")).toEqual({ text: "New {title}", cursor: 11 });
    expect(insertPlaceholder("By now", "artist", 3, 6)).toEqual({ text: "By {artist}", cursor: 11 });
    expect(insertPlaceholder("abc", "count", 99, 2)).toEqual({ text: "abc{count}", cursor: 10 });
  });
});

describe("quiet hours", () => {
  it("starts off with an evening window in the browser's zone", () => {
    expect(defaultQuietHours("Europe/Berlin")).toEqual({ enabled: false, start: "22:00", end: "07:00", timeZoneId: "Europe/Berlin" });
    expect(quietHoursProblem(defaultQuietHours())).toBe("");
  });
  it("rejects equal or malformed times and unknown zones", () => {
    const base = defaultQuietHours("America/New_York");
    expect(quietHoursProblem({ ...base, end: "22:00" })).toContain("two different times");
    expect(quietHoursProblem({ ...base, start: "24:00" })).toContain("two different times");
    expect(quietHoursProblem({ ...base, timeZoneId: "Mars/Olympus" })).toContain("time zone");
    expect(quietHoursProblem({ ...base, timeZoneId: " " })).toContain("time zone");
  });
  it("says the window only while it is on", () => {
    expect(quietSummary({ ...defaultQuietHours("UTC"), enabled: true })).toBe("Quiet 22:00–07:00");
    expect(quietSummary(defaultQuietHours("UTC"))).toBe("");
    expect(quietSummary(null)).toBe("");
  });
});

describe("delivery rows", () => {
  const delivery = { id: "d", channelId: "c", createdAt: "2026-10-28T12:00:00Z", status: "delivered" };
  it("names tests, good news and problems in plain words", () => {
    expect(deliverySubject({ ...delivery, event: "test", kind: "test" }, events)).toBe("Test message");
    expect(deliverySubject({ ...delivery, event: "test", kind: "playlist-changed" }, events)).toBe("Test: Playlist changed");
    expect(deliverySubject({ ...delivery, event: "listener", kind: "weekly-mixes-ready" }, events)).toBe("Weekly mixes");
    expect(deliverySubject({ ...delivery, event: "opened", kind: "disk-space" }, events)).toBe("Disk space is low");
    expect(deliverySubject({ ...delivery, event: "resolved", kind: "disk-space" }, events)).toBe("Disk space is low (cleared)");
    expect(deliverySubject({ ...delivery, event: "opened", kind: "unknown" }, [])).toBe("Problem alert");
  });
  it("says when held news goes out and keeps status tones beside words", () => {
    const now = Date.parse("2026-10-28T12:00:00Z");
    expect(deliveryStatus({ ...delivery, status: "pending", nextAttemptAt: "2026-10-28T13:00:00Z" }, now)).toMatch(/^Waits until /);
    expect(deliveryStatus({ ...delivery, status: "pending", nextAttemptAt: "2026-10-28T11:00:00Z" }, now)).toBe("Waiting to send");
    expect(deliveryStatus({ ...delivery, status: "retrying", nextAttemptAt: "2026-10-28T12:05:00Z" }, now)).toMatch(/^Retrying at /);
    expect(deliveryStatus({ ...delivery, status: "failed" }, now)).toBe("Could not deliver");
    expect([deliveryTone("delivered"), deliveryTone("failed"), deliveryTone("retrying"), deliveryTone("pending")]).toEqual(["ok", "stop", "warn", "neutral"]);
  });
});

describe("alert delivery descriptions", () => {
  it("uses plain words for every delivery outcome", () => {
    expect(alertDeliveryLabel(undefined)).toBe("No deliveries yet");
    for (const [status, label] of Object.entries({ queued: "Waiting to send", sending: "Sending", delivered: "Delivered", retrying: "Retrying", failed: "Could not deliver", cancelled: "Cancelled", other: "Delivery pending" }))
      expect(alertDeliveryLabel({ status })).toBe(label);
  });
  it("handles absent and invalid dates without exposing an invalid date", () => {
    expect(alertDate(null)).toBe("Time unavailable");
    expect(alertDate("invalid")).toBe("Time unavailable");
    expect(alertDate("2026-10-28T12:00:00Z")).not.toBe("Time unavailable");
  });
});

describe("destination inputs", () => {
  it("keeps only a safe host hint and rejects unsupported or credentialed URLs", () => {
    expect(destinationHost(" https://notify.example:8443/private/topic?token=secret ")).toBe("notify.example:8443");
    for (const value of ["bad", "file:///private/topic", "https://name:secret@notify.example", "https://notify.example/topic#fragment"])
      expect(destinationHost(value)).toBe("");
  });
  it("accepts host names with optional ports, deduplicates, and rejects URL paths", () => {
    expect(parsePermittedHosts("notify.example\nNOTIFY.example\nwebhook.example:8443\n")).toEqual(["notify.example", "webhook.example:8443"]);
    expect(parsePermittedHosts("")).toEqual([]);
    for (const value of ["https://notify.example", "notify.example/path", "name@notify.example", "two hosts", "host#fragment", Array.from({ length: 33 }, (_, index) => `host${index}.example`).join("\n")])
      expect(parsePermittedHosts(value)).toBeNull();
  });
});

describe("disk thresholds", () => {
  const value = { warningBytes: 5 * 1024 ** 3, warningPercent: 5, criticalBytes: 1024 ** 3, criticalPercent: 1,
    hysteresisBytes: 1024 ** 3, hysteresisPercent: 1, cooldownMinutes: 30 };
  it("round trips bytes through readable GiB fields", () => {
    expect(thresholdDraft(value).warningGiB).toBe(5);
    expect(thresholdsFromDraft(thresholdDraft(value))).toEqual(value);
    expect(thresholdsFromDraft({ ...thresholdDraft(value), criticalGiB: 0.5 })?.criticalBytes).toBe(536870912);
  });
  it("rejects nonfinite, reversed, empty and out-of-range thresholds", () => {
    for (const changes of [{ warningGiB: NaN }, { warningGiB: undefined }, { criticalGiB: 6 }, { criticalPercent: 6 }, { hysteresisPercent: 51 }, { cooldownMinutes: 0 }, { cooldownMinutes: 1.5 }])
      expect(thresholdsFromDraft({ ...thresholdDraft(value), ...changes })).toBeNull();
  });
});
