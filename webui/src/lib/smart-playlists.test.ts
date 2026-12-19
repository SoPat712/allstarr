import { afterEach, describe, expect, it, vi } from "vitest";
import { smartPlaylists, type SmartPlaylistInput } from "./smart-playlists";
afterEach(() => {
  vi.unstubAllGlobals();
  vi.restoreAllMocks();
});
describe("smart playlist requests", () => {
  it("sends rules in the nsp shape with the listener's time zone", async () => {
    const fetch = vi.fn(async (_path: string, _options?: RequestInit) => Response.json({}));
    vi.stubGlobal("fetch", fetch);
    vi.spyOn(Intl.DateTimeFormat.prototype, "resolvedOptions").mockReturnValue({
      timeZone: "Europe/Lisbon",
    } as Intl.ResolvedDateTimeFormatOptions);
    const input: SmartPlaylistInput = {
      name: "Forgotten hearts",
      rules: { all: [{ is: { loved: true } }, { notInTheLast: { lastPlayed: 90 } }] },
      limit: 100,
    };
    await smartPlaylists.preview(input);
    await smartPlaylists.create(input);
    await smartPlaylists.update("a/b", { ...input, expectedRevision: 3 });
    await smartPlaylists.refresh("a/b");
    expect(fetch.mock.calls).toEqual([
      [
        "/api/admin/smart-playlists/preview",
        expect.objectContaining({ method: "POST", body: JSON.stringify({ timeZoneId: "Europe/Lisbon", ...input }) }),
      ],
      [
        "/api/admin/smart-playlists",
        expect.objectContaining({ method: "POST", body: JSON.stringify({ timeZoneId: "Europe/Lisbon", ...input }) }),
      ],
      [
        "/api/admin/smart-playlists/a%2Fb",
        expect.objectContaining({
          method: "PUT",
          body: JSON.stringify({ timeZoneId: "Europe/Lisbon", ...input, expectedRevision: 3 }),
        }),
      ],
      ["/api/admin/smart-playlists/a%2Fb/refresh", expect.objectContaining({ method: "POST" })],
    ]);
  });
});
