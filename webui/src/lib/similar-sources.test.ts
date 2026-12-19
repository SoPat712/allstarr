import { describe, expect, it } from "vitest";
import { similarSourceStatus } from "./similar-sources";
import type { SimilarSourceState } from "./api";

const source = (changes: Partial<SimilarSourceState>): SimilarSourceState => ({
  id: "deezer",
  name: "Deezer",
  enabled: true,
  needsAccount: false,
  state: "ok",
  checkedAt: "2026-12-13T10:00:00Z",
  detail: null,
  ...changes,
});

describe("similar-song source status", () => {
  it("names every state the server reports, with a tone beside the words", () => {
    const expected: Record<string, [string, string]> = {
      ok: ["Working", "ok"],
      empty: ["No suggestions last time", "neutral"],
      refused: ["Refused", "stop"],
      "token-required": ["Needs an account", "warn"],
      "rate-limited": ["Resting after too many requests", "warn"],
      unavailable: ["Unavailable", "warn"],
      timeout: ["Timed out", "warn"],
      disabled: ["Turned off", "neutral"],
      "not-set-up": ["Not set up", "neutral"],
      "not-used-yet": ["Not asked yet", "neutral"],
      surprise: ["Unknown", "neutral"],
    };
    for (const [state, [text, tone]] of Object.entries(expected))
      expect(similarSourceStatus(source({ state }))).toMatchObject({ text, tone });
  });
  it("says when it was checked and keeps the server's detail", () => {
    expect(similarSourceStatus(source({ state: "rate-limited", detail: "Try again in a few minutes." })).line).toMatch(
      /^Checked .+ · Try again in a few minutes\.$/,
    );
    expect(similarSourceStatus(source({ state: "not-used-yet", checkedAt: null })).line).toBe(
      "Not asked since Allstarr started",
    );
  });
  it("shows a source turned off in settings as off, whatever it last answered", () => {
    expect(similarSourceStatus(source({ enabled: false, state: "refused", detail: "Old refusal" }))).toMatchObject({
      text: "Turned off",
      tone: "neutral",
      needsAccount: false,
    });
    expect(similarSourceStatus(source({ enabled: false, state: "refused", detail: "Old refusal" })).line).not.toContain(
      "Old refusal",
    );
  });
  it("points to accounts only for a source that needs one and has none", () => {
    expect(
      similarSourceStatus(source({ id: "lastfm", needsAccount: true, state: "token-required" })).needsAccount,
    ).toBe(true);
    expect(similarSourceStatus(source({ id: "lastfm", needsAccount: true, state: "not-set-up" })).needsAccount).toBe(
      true,
    );
    expect(similarSourceStatus(source({ id: "lastfm", needsAccount: true, state: "ok" })).needsAccount).toBe(false);
    expect(similarSourceStatus(source({ state: "token-required" })).needsAccount).toBe(false);
  });
});
