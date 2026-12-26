import { json } from "./api-client";

/** What Allstarr holds of ArtistGrid's song lists, and the build that fills it. */
export type ArtistGridIndexStatus = {
  state: "not_built" | "building" | "built";
  index: { builtAt: string; lists: number; songs: number; unreadLists: number; sizeLimitReached: boolean } | null;
  build: {
    jobId: string;
    refresh: boolean;
    cancelling: boolean;
    /** Null until the job has reported, for example while it waits for its turn. */
    done: number | null;
    total: number | null;
    message?: string | null;
    startedAt?: string | null;
  } | null;
  lastBuild: {
    state: "succeeded" | "failed" | "cancelled";
    at: string;
    code?: string | null;
    message?: string | null;
  } | null;
  storedLists: number;
  bytes: number;
};

const base = "/api/admin/artistgrid/index";

function send(method: "POST" | "DELETE", csrf: string) {
  return { method, headers: { "X-Allstarr-CSRF": csrf } };
}

export const artistGridIndex = {
  status: () => json<{ status: ArtistGridIndexStatus; csrfToken: string }>(base),
  build: (csrf: string) => json<{ jobId: string; status: ArtistGridIndexStatus }>(`${base}/build`, send("POST", csrf)),
  refresh: (csrf: string) =>
    json<{ jobId: string; status: ArtistGridIndexStatus }>(`${base}/refresh`, send("POST", csrf)),
  remove: (csrf: string) => json<{ status: ArtistGridIndexStatus }>(base, send("DELETE", csrf)),
};

/** How far a build is, as a whole percentage; nothing until ArtistGrid has said how many lists there are. */
export function buildPercent(build: ArtistGridIndexStatus["build"]) {
  if (!build?.total || build.total <= 0) return null;
  return Math.max(0, Math.min(100, Math.round(((build.done ?? 0) / build.total) * 100)));
}
