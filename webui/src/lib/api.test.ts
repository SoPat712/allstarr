import { afterEach, describe, expect, it, vi } from "vitest";
import {
  ApiError,
  activityWork,
  auth,
  failureReason,
  normalizeResponse,
  playlistLinks,
  playTraces,
  settings,
  sources,
} from "./api";
import { json, signInRefused } from "./api-client";
import { savedBeforeRestart } from "./restart";

afterEach(() => vi.unstubAllGlobals());

describe("a refused sign-in", () => {
  it("is announced for a dashboard address, and not for the sign-in's own or another refusal", async () => {
    const heard = vi.fn();
    const page = new EventTarget();
    page.addEventListener(signInRefused, heard);
    vi.stubGlobal("window", page);
    const refuse = (status: number) =>
      vi.stubGlobal(
        "fetch",
        vi.fn(() => Promise.resolve(new Response('{"error":"Authentication required"}', { status }))),
      );

    refuse(401);
    await expect(json("/api/admin/jobs")).rejects.toThrow("Authentication required");
    expect(heard).toHaveBeenCalledTimes(1);
    await expect(json("/api/admin/auth/login", { method: "POST" })).rejects.toThrow("Authentication required");
    refuse(403);
    await expect(json("/api/admin/jobs")).rejects.toBeInstanceOf(ApiError);
    expect(heard).toHaveBeenCalledTimes(1);
  });
});

describe("a request without an answer", () => {
  it("says so in words, and stays the kind of error a restart is told by", async () => {
    vi.stubGlobal("fetch", vi.fn().mockRejectedValue(new TypeError("Load failed")));
    const cause = await json("/api/admin/jobs").catch((error: unknown) => error);
    expect(cause).toMatchObject({ message: expect.stringContaining("Allstarr didn't answer") });
    expect(savedBeforeRestart(cause)).toBe(true);
  });

  it("leaves a request the page itself gave up on alone", async () => {
    const given = new DOMException("Left the page", "AbortError");
    vi.stubGlobal("fetch", vi.fn().mockRejectedValue(given));
    await expect(json("/api/admin/jobs")).rejects.toBe(given);
  });
});

describe("API response normalization", () => {
  it("rebuilds a playlist and returns its updated link", async () => {
    const updated = { Id: "playlist/name", TargetPlaylistId: "replacement", LastRunCode: null };
    const fetch = vi.fn().mockResolvedValue(new Response(JSON.stringify(updated)));
    vi.stubGlobal("fetch", fetch);

    expect(await playlistLinks.rebuild("playlist/name")).toEqual({
      id: "playlist/name",
      targetPlaylistId: "replacement",
      lastRunCode: null,
    });
    expect(fetch).toHaveBeenCalledWith(
      "/api/admin/playlist-links/playlist%2Fname/rebuild",
      expect.objectContaining({ method: "POST" }),
    );
  });

  it("retains the saved playlist sign-in state and sends only the reauthentication password", async () => {
    const status = { Supported: true, Granted: false, UpdatedAt: null, NeedsSignIn: true };
    const fetch = vi.fn().mockResolvedValue(new Response(JSON.stringify(status)));
    vi.stubGlobal("fetch", fetch);
    expect(await auth.grantPlaylistConsent("listener-password")).toEqual({
      supported: true,
      granted: false,
      updatedAt: null,
      needsSignIn: true,
    });
    expect(fetch).toHaveBeenCalledWith(
      "/api/admin/auth/playlist-consent",
      expect.objectContaining({
        method: "POST",
        body: JSON.stringify({ password: "listener-password" }),
      }),
    );
  });

  it("copies the redacted diagnostics response without rewriting its text", async () => {
    const text = '{\n  "schemaVersion": 1, "request": { "presented": { "title": "Evening song" } }\n}';
    vi.stubGlobal("fetch", vi.fn().mockResolvedValue(new Response(text)));
    expect(await playTraces.diagnostics("play-reference")).toBe(text);
  });
  it("normalizes nested ASP.NET property names without changing values", () => {
    expect(
      normalizeResponse({
        Accounts: [{ Id: "account", Secret: { Configured: true } }],
        TechnicalDetails: { sourceId: "track" },
      }),
    ).toEqual({
      accounts: [{ id: "account", secret: { configured: true } }],
      technicalDetails: { sourceId: "track" },
    });
  });

  it("shows the sentence that helps instead of the title beside it", () => {
    const away = new ApiError(503, "Service Unavailable", {
      error: "Backend temporarily unavailable",
      message: "The media backend is temporarily unavailable. Try again.",
    });
    expect(away.message).toBe("The media backend is temporarily unavailable. Try again.");
    expect(failureReason(away, "It didn't work.")).toBe(away.message);
    expect(failureReason(new ApiError(404, "Not Found", null), "It didn't work.")).toBe("It didn't work.");
  });

  it("preserves structured PascalCase diagnostic errors", async () => {
    vi.stubGlobal(
      "fetch",
      vi.fn().mockResolvedValue(
        new Response(
          JSON.stringify({
            Stage: "capability",
            Error: "The selected provider does not expose streaming diagnostics.",
            ValidationDetails: { ProviderId: "deezer" },
          }),
          { status: 400, statusText: "Bad Request" },
        ),
      ),
    );

    const error = await sources.deepStream("deezer", "account").catch(cause => cause);

    expect(error).toBeInstanceOf(ApiError);
    expect(error).toMatchObject({
      message: "The selected provider does not expose streaming diagnostics.",
      details: {
        stage: "capability",
        error: "The selected provider does not expose streaming diagnostics.",
        validationDetails: { providerId: "deezer" },
      },
    });
  });

  it("keeps the stage on short diagnostic codes", async () => {
    vi.stubGlobal(
      "fetch",
      vi.fn().mockResolvedValue(
        new Response(
          JSON.stringify({
            stage: "resolve",
            error: "Unavailable",
          }),
          { status: 422, statusText: "Unprocessable Entity" },
        ),
      ),
    );

    const error = await sources.deepStream("deezer", "account").catch(cause => cause);

    expect(error.message).toBe("resolve: Unavailable");
  });

  it("creates a Personal or Shared provider account without a library scope", async () => {
    const fetch = vi.fn().mockResolvedValue(
      new Response(
        JSON.stringify({
          Id: "account-1",
          ProviderId: "qobuz",
          Scope: "Personal",
          CanManage: true,
          Enabled: true,
          Revision: 1,
          Secret: { Configured: true, Revoked: false },
        }),
        { status: 201 },
      ),
    );
    vi.stubGlobal("fetch", fetch);

    await sources.create({
      providerId: "qobuz",
      displayName: "My Qobuz",
      scope: "Personal",
      enabled: true,
      secret: { userId: "listener" },
    });

    expect(fetch).toHaveBeenCalledWith(
      "/api/admin/provider-accounts",
      expect.objectContaining({
        method: "POST",
        body: JSON.stringify({
          providerId: "qobuz",
          displayName: "My Qobuz",
          scope: "Personal",
          enabled: true,
          secret: { userId: "listener" },
        }),
      }),
    );
  });
});

describe("challenge solver test contract", () => {
  it("reads the server camelCase result and sends the current address", async () => {
    const response = { ok: true, message: "Solver reachable", version: "unknown" };
    const fetch = vi.fn().mockResolvedValue(new Response(JSON.stringify(response), { status: 200 }));
    vi.stubGlobal("fetch", fetch);

    expect(await settings.testChallengeSolver("http://solver:8191")).toEqual(response);
    expect(fetch).toHaveBeenCalledWith(
      "/api/admin/challenge-solver/test",
      expect.objectContaining({
        method: "POST",
        body: JSON.stringify({ url: "http://solver:8191", timeoutSeconds: 60 }),
      }),
    );
  });
});

it("runs an upkeep task through its supplied endpoint", async () => {
  const fetch = vi
    .fn()
    .mockResolvedValue(new Response(JSON.stringify({ JobId: "refresh-job", Created: true }), { status: 202 }));
  vi.stubGlobal("fetch", fetch);
  expect(await activityWork.run("/api/admin/activity/tasks/lyrics/run")).toEqual({
    jobId: "refresh-job",
    created: true,
  });
  expect(fetch).toHaveBeenCalledWith(
    "/api/admin/activity/tasks/lyrics/run",
    expect.objectContaining({ method: "POST" }),
  );
});
