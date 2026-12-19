import { describe, expect, it } from "vitest";
import {
  fieldValue,
  localTimeToUtc,
  mergeRoutingOrders,
  move,
  moveToTop,
  routingOrder,
  utcTimeToLocal,
} from "./settings";

describe("settings presentation", () => {
  it("reads nested schema values without provider-specific branches", () => {
    expect(
      fieldValue(
        { library: { storageMode: "Cache" } },
        {
          key: "STORAGE_MODE",
          label: "Storage mode",
          type: "select",
          valuePath: "library.storageMode",
        },
      ),
    ).toBe("Cache");
  });

  it("reads normalized operator dictionary keys using their schema paths", () => {
    expect(
      fieldValue(
        { operatorSettings: { "challengeSolver:Url": "http://saved-solver:8191" } },
        {
          key: "CHALLENGE_SOLVER_URL",
          label: "Challenge solver URL",
          type: "text",
          valuePath: "operatorSettings.ChallengeSolver:Url",
        },
      ),
    ).toBe("http://saved-solver:8191");
  });

  it("preserves configured routing order and appends new providers", () => {
    expect(
      routingOrder(
        { providers: { streamingOrder: "future-extension,deezer" } },
        {
          id: "streaming",
          label: "Streaming",
          envKey: "MULTI_PROVIDER_STREAMING_ORDER",
          providers: ["deezer", "future-extension", "new-extension"],
        },
      ),
    ).toEqual(["future-extension", "deezer", "new-extension"]);
  });

  it("refreshes saved routing groups without overwriting another unsaved order", () => {
    const groups = [
      { id: "streaming", label: "Streaming", envKey: "STREAMING", providers: ["a", "b"] },
      { id: "lyrics", label: "Lyrics", envKey: "LYRICS", providers: ["a", "b"] },
    ];
    expect(
      mergeRoutingOrders(
        { providers: { streamingOrder: "a,b", lyricsOrder: "a,b" } },
        groups,
        { streaming: ["a", "b"], lyrics: ["b", "a"] },
        ["lyrics"],
      ),
    ).toEqual({ streaming: ["a", "b"], lyrics: ["b", "a"] });
  });

  it("moves routes without crossing list bounds", () => {
    expect(move(["a", "b", "c"], 1, -1)).toEqual(["b", "a", "c"]);
    expect(move(["a"], 0, -1)).toEqual(["a"]);
  });

  it("moves one source to the top and keeps the rest in order", () => {
    expect(moveToTop(["a", "b", "c", "d"], 2)).toEqual(["c", "a", "b", "d"]);
    expect(moveToTop(["a", "b"], 0)).toEqual(["a", "b"]);
  });

  it("shows a stored UTC time in local time and stores what is entered as UTC", () => {
    const on = "2026-07-01T03:00:00Z";
    const local = utcTimeToLocal("03:00", on);
    expect(local).toMatch(/^\d{2}:\d{2}$/);
    expect(localTimeToUtc(local, on)).toBe("03:00");
    const expected = new Date(on);
    expect(local).toBe(
      `${String(expected.getHours()).padStart(2, "0")}:${String(expected.getMinutes()).padStart(2, "0")}`,
    );
    expect(utcTimeToLocal("not a time")).toBe("not a time");
  });
});
