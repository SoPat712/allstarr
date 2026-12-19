import { describe, expect, it } from "vitest";
import { formatSize } from "./format-size";

describe("formatSize", () => {
  it.each([
    [0, "0 B"],
    [512, "512 B"],
    [999, "999 B"],
    [1000, "1 KB"],
    [1536, "1.5 KB"],
    [1000 * 1024, "1 MB"],
    [3 * 1024 ** 2, "3 MB"],
    [1.26 * 1024 ** 3, "1.3 GB"],
    [2 * 1024 ** 4, "2 TB"],
  ])("writes %s bytes as %s", (bytes, text) => {
    expect(formatSize(bytes)).toBe(text);
  });

  it("never shows four digits in a unit", () => {
    expect(formatSize(1023.9 * 1024)).toBe("1 MB");
    expect(formatSize(999.96 * 1024 ** 2)).toBe("1 GB");
  });

  it("writes nothing for a size it can't read", () => {
    expect(formatSize(Number.NaN)).toBe("");
    expect(formatSize(-1)).toBe("");
  });
});
