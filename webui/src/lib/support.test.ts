import { describe, expect, it } from "vitest";
import { bundleSize } from "./support";

describe("support bundle sizes", () => {
  it("reads small parts in bytes and larger ones in KB or MB", () => {
    expect(bundleSize(0)).toBe("0 bytes");
    expect(bundleSize(1)).toBe("1 byte");
    expect(bundleSize(1023)).toBe("1023 bytes");
    expect(bundleSize(1536)).toBe("1.5 KB");
    expect(bundleSize(5 * 1024 ** 2 + 200 * 1024)).toBe("5.2 MB");
  });
  it("never shows a broken number", () => {
    expect(bundleSize(Number.NaN)).toBe("Size unavailable");
    expect(bundleSize(-5)).toBe("Size unavailable");
  });
});
