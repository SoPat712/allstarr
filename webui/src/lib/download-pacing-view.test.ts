import { describe, expect, it } from "vitest";
import { pacingFrom, type DownloadPacingService } from "./download-pacing";
import {
  formatGap,
  pacingAccountLine,
  pacingAccountName,
  pacingRows,
  parsePacing,
  ruleSummary,
  serviceName,
  serviceSummary,
  stoppedLine,
} from "./download-pacing-view";

const service = (values: Partial<DownloadPacingService> = {}): DownloadPacingService => ({
  providerId: "qobuz",
  name: "Qobuz",
  gapSeconds: 30,
  dailyLimit: 400,
  isDefault: true,
  defaultGapSeconds: 30,
  defaultDailyLimit: 400,
  ...values,
});
const now = Date.parse("2026-12-13T12:00:00Z");
// Units stay on the same line as their number, so the wording uses non-breaking spaces there.
const plain = (text: string) => text.replaceAll("\u00a0", " ");

describe("download pacing wording", () => {
  it("writes gaps in natural units", () => {
    expect(plain(formatGap(0))).toBe("no gap");
    expect(plain(formatGap(30))).toBe("30 s");
    expect(plain(formatGap(120))).toBe("2 min");
    expect(plain(formatGap(90))).toBe("1 min 30 s");
    expect(plain(formatGap(5400))).toBe("1 h 30 min");
    expect(plain(formatGap(86400))).toBe("24 h");
  });

  it("sums a rule up, with 0 switching either limit off", () => {
    expect(plain(ruleSummary({ gapSeconds: 30, dailyLimit: 400 }))).toBe("A start every 30 s, up to 400 a day");
    expect(plain(ruleSummary({ gapSeconds: 0, dailyLimit: 1000 }))).toBe("No gap between starts, up to 1,000 a day");
    expect(plain(ruleSummary({ gapSeconds: 60, dailyLimit: 0 }))).toBe("A start every 1 min, no daily limit");
    expect(plain(ruleSummary({ gapSeconds: 0, dailyLimit: 0 }))).toBe("Not paced");
  });

  it("names the default beside a changed rule", () => {
    expect(plain(serviceSummary(service()))).toBe("A start every 30 s, up to 400 a day (default)");
    expect(plain(serviceSummary(service({ isDefault: false, gapSeconds: 60, dailyLimit: 100 })))).toBe(
      "A start every 1 min, up to 100 a day. Default: a start every 30 s, up to 400 a day",
    );
    expect(
      plain(
        serviceSummary(
          service({
            providerId: "extension",
            isDefault: true,
            gapSeconds: 0,
            dailyLimit: 0,
            defaultGapSeconds: 0,
            defaultDailyLimit: 0,
          }),
        ),
      ),
    ).toBe("Not paced (default)");
  });

  it("reads the fields and refuses what the server refuses", () => {
    expect(parsePacing("45", " 300 ")).toEqual({ rule: { gapSeconds: 45, dailyLimit: 300 } });
    expect(parsePacing("0", "0")).toEqual({ rule: { gapSeconds: 0, dailyLimit: 0 } });
    expect(parsePacing("86400", "10000")).toEqual({ rule: { gapSeconds: 86400, dailyLimit: 10000 } });
    for (const [gap, daily] of [
      ["86401", "1"],
      ["-1", "1"],
      ["1.5", "1"],
      ["", "1"],
      ["1", "10001"],
      ["1", "many"],
    ])
      expect(parsePacing(gap, daily)).toHaveProperty("error");
  });

  it("names accounts the way Sources does", () => {
    const accounts = [
      { id: "a", displayName: "Qobuz", customLabel: "Family plan", ownerDisplayName: null },
      { id: "b", displayName: "Deezer", customLabel: null, ownerDisplayName: "Robin Lake" },
    ];
    expect(pacingAccountName(null, accounts)).toBe("Without an account");
    expect(pacingAccountName("a", accounts)).toBe("Family plan");
    expect(pacingAccountName("b", accounts)).toBe("Deezer (Robin Lake)");
    expect(pacingAccountName("gone", accounts)).toBe("An account no longer listed");
  });

  it("says how an account's turns stand", () => {
    const account = {
      providerId: "qobuz",
      providerAccountId: "a",
      lastStartAt: null,
      nextStartAt: null,
      waiting: 0,
      startsToday: 0,
    };
    expect(pacingAccountLine(account, { dailyLimit: 400 }, now)).toBe("No start yet · 0 of 400 today");
    const busy = {
      ...account,
      lastStartAt: new Date(Date.now() - 120_000).toISOString(),
      nextStartAt: new Date(Date.now() + 3 * 3_600_000).toISOString(),
      waiting: 3,
      startsToday: 1200,
    };
    expect(pacingAccountLine(busy, { dailyLimit: 0 })).toBe(
      "Last start 2 minutes ago · next in 3 hours · 3 waiting · 1,200 today",
    );
    expect(pacingAccountLine({ ...busy, nextStartAt: "2026-12-13T11:00:00Z" }, { dailyLimit: 400 }, now)).not.toContain(
      "next",
    );
  });

  it("explains a stopped account and groups accounts under their service", () => {
    expect(
      stoppedLine({
        providerId: "qobuz",
        providerAccountId: "a",
        reason: "It now sends previews",
        stoppedAt: new Date(Date.now() - 2 * 3_600_000).toISOString(),
      }),
    ).toBe("It now sends previews. Stopped 2 hours ago.");
    const pacing = {
      services: [service(), service({ providerId: "deezer", name: "Deezer" })],
      stopped: [],
      accounts: [
        {
          providerId: "deezer",
          providerAccountId: "b",
          lastStartAt: null,
          nextStartAt: null,
          waiting: 0,
          startsToday: 0,
        },
      ],
    };
    expect(pacingRows(pacing).map(row => [row.service.name, row.accounts.length])).toEqual([
      ["Qobuz", 0],
      ["Deezer", 1],
    ]);
    expect(serviceName("deezer", pacing)).toBe("Deezer");
    expect(serviceName("tidal", pacing)).toBe("tidal");
  });

  it("reads a reply that lacks its lists as empty, so the card can still leave its loading state", () => {
    expect(pacingFrom({ enabled: false } as never)).toEqual({ services: [], accounts: [], stopped: [] });
    expect(pacingFrom(null)).toEqual({ services: [], accounts: [], stopped: [] });
    const pacing = pacingFrom({ services: [service()], stopped: undefined });
    expect(pacing.stopped).toEqual([]);
    expect(pacingRows(pacing)).toEqual([{ service: service(), accounts: [] }]);
  });
});
