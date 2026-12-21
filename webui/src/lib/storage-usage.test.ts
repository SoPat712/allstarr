import { describe, expect, it } from "vitest";
import { storageSegments } from "./storage-usage";

describe("Storage segments", () => {
  it("includes the measured database without estimating missing bytes", () => {
    const mib = 1024 ** 2;
    expect(storageSegments(mib, 2 * mib, 8 * mib, 3 * mib).map(item => [item.label, item.text])).toEqual([
      ["Cached songs", "1 MB"],
      ["Kept songs", "2 MB"],
      ["Database", "3 MB"],
      ["Cache room left", "7 MB"],
    ]);
    expect(storageSegments(mib, 0, 8 * mib, null).some(item => item.label.startsWith("Database"))).toBe(false);
    expect(storageSegments(null, 0, 8 * mib, 3 * mib)).toEqual([]);
  });
  it("keeps fractional measured usage and does not invent free space above the limit", () => {
    expect(storageSegments(2 * 1024 ** 2, 0, 1024 ** 2, 512 * 1024).map(item => item.value)).toEqual([
      2 * 1024 ** 2,
      0,
      512 * 1024,
      0,
    ]);
    expect(storageSegments(2 * 1024 ** 2, 0, 1024 ** 2, 512 * 1024).map(item => item.text)).toEqual([
      "2 MB",
      "0 B",
      "512 KB",
      "0 B",
    ]);
  });
});
