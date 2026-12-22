import { describe, expect, it } from "vitest";
import { bundleSize, suggestedMusicClientUrl } from "./support";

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

describe("suggestedMusicClientUrl", () => {
  it.each([
    ["http:", "192.0.2.10", "http://192.0.2.10:5274"],
    ["http:", "music.test", "http://music.test:5274"],
    ["http:", "[2001:db8::10]", "http://[2001:db8::10]:5274"],
    ["http:", "127.0.0.1", null],
    ["http:", "localhost", null],
    ["http:", "allstarr.localhost", null],
    ["http:", "[::1]", null],
    ["https:", "music.test", null],
  ])("%s//%s suggests %s", (protocol, hostname, expected) => {
    expect(suggestedMusicClientUrl({ protocol, hostname })).toBe(expected);
  });
});
