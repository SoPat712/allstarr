import { describe, expect, it } from "vitest";
import type { PromotionAllowanceStatus } from "./library-promotion-api";
import {
  allowanceEnabled,
  allowanceMeter,
  allowanceSummary,
  parseAllowanceRequests,
  periodOptions,
  storageOptions,
} from "./promotion-allowance";

const GiB = 1024 ** 3;
const status = (values: Partial<PromotionAllowanceStatus> = {}): PromotionAllowanceStatus => ({
  limited: true,
  used: 2,
  limit: 5,
  usedBytes: 0,
  storageBytes: null,
  periodDays: 7,
  freesAt: null,
  waiting: 0,
  usedUp: false,
  ...values,
});

describe("household allowance settings", () => {
  it("is on when either limit is set", () => {
    expect(allowanceEnabled(undefined)).toBe(false);
    expect(allowanceEnabled({ requests: null, periodDays: 7, storageBytes: null })).toBe(false);
    expect(allowanceEnabled({ requests: 3, periodDays: 7, storageBytes: null })).toBe(true);
    expect(allowanceEnabled({ requests: null, periodDays: 7, storageBytes: GiB })).toBe(true);
  });

  it("sums the allowance up in one line", () => {
    expect(allowanceSummary(null)).toBe("Off: no limit on what listeners add");
    expect(allowanceSummary({ requests: 1, periodDays: 1, storageBytes: null })).toBe(
      "1 addition per listener every day",
    );
    expect(allowanceSummary({ requests: 10, periodDays: 7, storageBytes: 5 * GiB })).toBe(
      "10 additions and 5 GB of files per listener every week",
    );
    expect(allowanceSummary({ requests: null, periodDays: 45, storageBytes: 10 * GiB })).toBe(
      "10 GB of files per listener every 45 days",
    );
  });

  it("offers the saved window and storage even when they are not a usual choice", () => {
    expect(periodOptions(7).map(item => item.value)).toEqual(["1", "7", "14", "30", "90", "365"]);
    expect(periodOptions(45).at(-1)).toEqual({ value: "45", label: "45 days" });
    expect(storageOptions(null)[0]).toEqual({ value: "", label: "No storage limit" });
    expect(storageOptions(3 * GiB).at(-1)).toEqual({ value: String(3 * GiB), label: "3 GB" });
    expect(storageOptions(10 * GiB)).toHaveLength(8);
  });

  it("reads the additions field and refuses values the server refuses", () => {
    expect(parseAllowanceRequests("  ")).toEqual({ value: null });
    expect(parseAllowanceRequests("12")).toEqual({ value: 12 });
    expect(parseAllowanceRequests("10000")).toEqual({ value: 10_000 });
    for (const text of ["0", "10001", "2.5", "-1", "many"])
      expect(parseAllowanceRequests(text)).toHaveProperty("error");
  });
});

describe("a listener's allowance meter", () => {
  it("shows nothing to a listener without an allowance", () => {
    expect(allowanceMeter(null)).toBeNull();
    expect(allowanceMeter(status({ limited: false }))).toBeNull();
  });

  it("shows additions and storage used against their limits", () => {
    const meter = allowanceMeter(status({ used: 2, limit: 5, usedBytes: 2 * GiB, storageBytes: 10 * GiB }))!;
    expect(meter.title).toBe("Your allowance · every week");
    expect(meter.bars).toEqual([
      { label: "Additions", used: 2, limit: 5, text: "2 of 5 additions", tone: "info" },
      { label: "Storage", used: 2 * GiB, limit: 10 * GiB, text: "2 GB of 10 GB", tone: "info" },
    ]);
    expect(meter.notes).toEqual(["An album counts as one addition."]);
  });

  it("says when a used-up allowance frees up and what waits for it", () => {
    const meter = allowanceMeter(
      status({ used: 5, limit: 5, usedUp: true, freesAt: "2026-12-15T15:00:00Z", waiting: 2, periodDays: 30 }),
      "en-US",
    )!;
    expect(meter.usedUp).toBe(true);
    expect(meter.title).toBe("Your allowance · every 30 days");
    expect(meter.bars[0]).toMatchObject({ text: "5 of 5 additions", tone: "warn" });
    expect(meter.notes[0]).toMatch(/^Used up\. Room frees up Dec 15, /);
    expect(meter.notes[1]).toBe("2 additions wait for room and start by themselves then.");
    expect(
      allowanceMeter(status({ waiting: 1, limit: null, storageBytes: GiB, usedBytes: GiB, usedUp: true }))!.notes,
    ).toEqual([
      "Used up. Room frees up as older additions leave the window.",
      "1 addition waits for room and starts by itself then.",
    ]);
  });
});
