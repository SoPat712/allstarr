import { afterEach, describe, expect, it, vi } from "vitest";
import type { ReleaseFollowRule, ReleaseRulePreview } from "./api";
import {
  editionNames,
  labelStatus,
  previewGroups,
  ruleSummary,
  sameRule,
  skipReason,
  upcomingType,
  upcomingWhen,
} from "./release-follows";

const rule = (overrides: Partial<ReleaseFollowRule> = {}): ReleaseFollowRule => ({
  action: "addToLibrary",
  types: ["album", "ep", "single"],
  includeLive: false,
  includeRemixes: false,
  includeCompilations: false,
  ...overrides,
});

describe("release follow rules", () => {
  it("says what a rule does in one line", () => {
    expect(ruleSummary(rule({ action: "notify" }))).toBe("Lists new releases");
    expect(ruleSummary(rule())).toBe("Adds every new release to your library");
    expect(ruleSummary(rule({ types: ["album"] }))).toBe("Adds new albums to your library");
    expect(ruleSummary(rule({ types: ["single", "album"] }))).toBe("Adds new albums and singles to your library");
    expect(ruleSummary(rule({ types: ["ep", "album"] }))).toBe("Adds new albums and EPs to your library");
  });
  it("compares rules whatever order their kinds are in", () => {
    expect(sameRule(rule({ types: ["single", "album"] }), rule({ types: ["album", "single"] }))).toBe(true);
    expect(sameRule(rule(), rule({ includeLive: true }))).toBe(false);
    expect(sameRule(rule({ types: ["album"] }), rule({ types: ["album", "ep"] }))).toBe(false);
    expect(sameRule(null, undefined)).toBe(true);
    expect(sameRule(null, rule())).toBe(false);
  });
  it("names why a release is skipped", () => {
    expect(skipReason("type")).toBe("Type not added");
    expect(skipReason("covered")).toBe("Already in your library");
    expect(skipReason("live")).toBe("Live recording");
    expect(skipReason("something-new")).toBe("Left out");
  });
  it("keeps kinds a listing rule doesn't add among the listed releases", () => {
    const preview = (action: ReleaseFollowRule["action"]): ReleaseRulePreview => ({
      rule: rule({ action, types: ["album"] }),
      status: "known",
      added: [{ title: "Long Album", type: "album", releaseDate: "2026-03-01" }],
      skipped: [
        { title: "New Single", type: "single", releaseDate: "2026-05-01", reason: "type" },
        { title: "Live Night", type: "album", releaseDate: "2026-04-01", reason: "live" },
      ],
    });
    const adding = previewGroups(preview("addToLibrary"));
    expect(adding.keptTitle).toBe("Would be added");
    expect(adding.kept.map(item => item.title)).toEqual(["Long Album"]);
    expect(adding.left.map(item => item.title)).toEqual(["New Single", "Live Night"]);
    const listing = previewGroups(preview("notify"));
    expect(listing.keptTitle).toBe("Would be listed");
    expect(listing.kept.map(item => item.title)).toEqual(["New Single", "Long Album"]);
    expect(listing.left.map(item => item.title)).toEqual(["Live Night"]);
  });
});

describe("upcoming releases", () => {
  const now = new Date(2026, 9, 28);
  it("shows a known day, and only the month while the day isn't announced", () => {
    expect(upcomingWhen({ releaseDate: "2026-11-06", datePrecision: "day" }, now)).toBe("Fri, Nov 6");
    expect(upcomingWhen({ releaseDate: "2027-01-15", datePrecision: "day" }, now)).toBe("Fri, Jan 15, 2027");
    expect(upcomingWhen({ releaseDate: "2027-03", datePrecision: "month" }, now)).toBe(
      "March 2027, day to be announced",
    );
    expect(upcomingWhen({ releaseDate: "soon", datePrecision: "day" }, now)).toBe("Date to be announced");
  });
  it("names the kind with its extra types", () => {
    expect(upcomingType({ type: "ep", secondaryTypes: [] })).toBe("EP");
    expect(upcomingType({ type: "album", secondaryTypes: ["Live"] })).toBe("Album · Live");
    expect(upcomingType({ type: "other", secondaryTypes: [] })).toBe("Release");
  });
});

describe("followed labels", () => {
  afterEach(() => vi.useRealTimers());
  it("says when a label was checked and how much it found", () => {
    vi.useFakeTimers();
    vi.setSystemTime(new Date("2026-10-28T12:00:00Z"));
    const label = { musicBrainzLabelId: "label", name: "Harbor Records" };
    expect(labelStatus({ label, status: "unknown", checkedAt: null, releases: 0 })).toBe("Not checked yet");
    expect(labelStatus({ label, status: "known", checkedAt: "2026-10-28T10:00:00Z", releases: 3 })).toBe(
      "3 new releases · checked 2 hours ago",
    );
    expect(labelStatus({ label, status: "partial", checkedAt: "2026-10-28T11:59:30Z", releases: 1 })).toMatch(
      /^1 new release so far · some couldn't be read, checked /,
    );
  });
});

describe("editions", () => {
  it("names each edition, falling back to its title", () => {
    const edition = (id: string, name: string) => ({
      id,
      title: `Aurora ${id}`,
      artist: "North",
      releaseDate: null,
      datePrecision: "day",
      type: "album",
      isExplicit: null,
      edition: name,
      exclusionReason: null,
      sources: [],
      artworkUrl: "",
    });
    expect(
      editionNames({ editions: [edition("deluxe", "Deluxe edition"), edition("clean", "")] }).map(item => item.name),
    ).toEqual(["Deluxe edition", "Aurora clean"]);
    expect(editionNames({})).toEqual([]);
  });
});
