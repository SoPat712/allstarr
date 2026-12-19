import { describe, expect, it } from "vitest";
import type { BetterCopy } from "./library-better-copies";
import {
  approvalPlan,
  comparison,
  evidence,
  filterCounts,
  filterOf,
  firstFilter,
  qualityChange,
  stateChip,
  statusItems,
  subtitle,
} from "./library-better-copies-presentation";

function copy(overrides: Partial<BetterCopy> = {}): BetterCopy {
  return {
    id: "1",
    state: "proposed",
    libraryTrackId: "t1",
    backendItemId: "b1",
    recordingId: null,
    ownerUserId: null,
    ownerName: null,
    title: "Get Lucky",
    artist: "Daft Punk",
    album: "Random Access Memories",
    filePath: "/music/Daft Punk/Get Lucky.mp3",
    durationMilliseconds: 369_000,
    current: {
      format: "mp3",
      codec: "mp3",
      bitDepth: null,
      sampleRate: 44_100,
      bitrate: 320,
      lossless: false,
      label: "MP3 320 kbps",
    },
    proposed: {
      format: "flac",
      codec: "flac",
      bitDepth: 24,
      sampleRate: 96_000,
      bitrate: null,
      lossless: true,
      label: "FLAC 24-bit/96 kHz",
    },
    providerId: "qobuz",
    proposedDurationMilliseconds: 368_500,
    reason: "lossless",
    reasonText: "Lossless instead of MP3.",
    evidence: ["identity", "isrc", "duration", "future"],
    replaceable: true,
    notReplaceableReason: null,
    notReplaceableText: null,
    approvalFrom: "you",
    canApprove: true,
    canDismiss: true,
    canRestore: false,
    decidedByUserId: null,
    decidedAt: null,
    outcome: null,
    newFilePath: null,
    quarantineId: null,
    jobId: null,
    createdAt: "2026-12-14T00:00:00Z",
    updatedAt: "2026-12-14T00:00:00Z",
    ...overrides,
  };
}

describe("better copies presentation", () => {
  it("files each proposal under the tab of who acts next", () => {
    expect(filterOf(copy())).toBe("review");
    expect(filterOf(copy({ canApprove: false }))).toBe("waiting");
    expect(filterOf(copy({ state: "replacing" }))).toBe("working");
    expect(filterOf(copy({ state: "replaced" }))).toBe("done");
    expect(filterOf(copy({ state: "failed" }))).toBe("done");
    expect(filterOf(copy({ state: "dismissed" }))).toBe("dismissed");
    const counts = filterCounts([copy(), copy({ id: "2", canApprove: false }), copy({ id: "3", state: "replaced" })]);
    expect(counts).toEqual({ review: 1, waiting: 1, working: 0, done: 1, dismissed: 0 });
    expect(firstFilter([copy({ state: "replaced" })])).toBe("done");
    expect(firstFilter([])).toBe("review");
  });

  it("names who a waiting proposal waits for, and files Allstarr may not touch", () => {
    expect(stateChip(copy({ canApprove: false, approvalFrom: "listener" })).label).toBe(
      "Waiting for the person who added it",
    );
    expect(stateChip(copy({ canApprove: false, approvalFrom: "administrator" })).label).toBe(
      "Waiting for an administrator",
    );
    expect(stateChip(copy({ replaceable: false, canApprove: false })).label).toBe("Replace by hand");
    expect(stateChip(copy({ state: "failed" }))).toEqual({ label: "Didn't work", tone: "warn" });
  });

  it("shows the change, the owner and only the evidence it can explain", () => {
    expect(qualityChange(copy())).toBe("MP3 320 kbps → FLAC 24-bit/96 kHz");
    expect(subtitle(copy({ ownerName: "Sam" }))).toBe("Daft Punk · Random Access Memories · added by Sam");
    expect(evidence(copy()).map(item => item.label)).toEqual(["Same recording", "Same ISRC", "Same length"]);
    expect(comparison(copy())).toEqual([
      { label: "Quality", now: "MP3 320 kbps", after: "FLAC 24-bit/96 kHz" },
      { label: "Length", now: "6:09", after: "6:09" },
    ]);
  });

  it("says before approval that the original is held, not deleted, and that a failed check changes nothing", () => {
    const plan = approvalPlan(copy(), "Qobuz");
    expect(plan.title).toBe("Replace Get Lucky with the FLAC 24-bit/96 kHz copy?");
    expect(plan.steps.join(" ")).toContain("Nothing is deleted, and Restore puts it back.");
    expect(plan.steps.join(" ")).toContain("Get Lucky.mp3");
    expect(plan.steps.join(" ")).toContain("If any check fails, nothing changes.");
    expect(statusItems({ review: 2, waiting: 0, working: 0, done: 1, dismissed: 0 }).map(item => item.label)).toEqual([
      "2 songs to review",
      "1 done",
    ]);
  });
});
