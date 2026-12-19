import { json } from "./api-client";

/**
 * Better copies are frozen for 3.0: no Library → Better copies tab and no page at its address, and the server's routes
 * answer 404. Turn it back on together with `LibraryBetterCopies.Offered` in `allstarr/Core/Matching/LibraryBetterCopies.cs`,
 * and rename `tests/library-better-copies.frozen-spec.ts` back to `library-better-copies.e2e.ts` so its browser tests run.
 */
export const BETTER_COPIES_OFFERED: boolean = false;

export type BetterCopyQuality = {
  format: string;
  codec: string | null;
  bitDepth: number | null;
  sampleRate: number | null;
  bitrate: number | null;
  lossless: boolean;
  label: string;
};

export type BetterCopyState = "proposed" | "approved" | "replacing" | "replaced" | "failed" | "dismissed" | "restored";

/** One better copy Allstarr found for a library song. Nothing changes until the person it belongs to approves it. */
export type BetterCopy = {
  id: string;
  state: BetterCopyState;
  libraryTrackId: string;
  backendItemId: string;
  recordingId: string | null;
  ownerUserId: string | null;
  ownerName: string | null;
  title: string;
  artist: string;
  album: string | null;
  filePath: string;
  durationMilliseconds: number | null;
  current: BetterCopyQuality;
  proposed: BetterCopyQuality;
  providerId: string;
  proposedDurationMilliseconds: number | null;
  reason: "lossless" | "bit-depth" | "sample-rate" | string;
  reasonText: string;
  evidence: string[];
  replaceable: boolean;
  notReplaceableReason: string | null;
  notReplaceableText: string | null;
  /** `you`, `listener` (the person who added the song) or `administrator`. */
  approvalFrom: "you" | "listener" | "administrator" | string;
  canApprove: boolean;
  canDismiss: boolean;
  canRestore: boolean;
  decidedByUserId: string | null;
  decidedAt: string | null;
  outcome: string | null;
  newFilePath: string | null;
  quarantineId: string | null;
  jobId: string | null;
  createdAt: string;
  updatedAt: string;
};

export type BetterCopyScan = {
  lastScanAt: string | null;
  lastScanState: string | null;
  running: boolean;
  nextScanAt: string | null;
  jobId: string | null;
};

export type BetterCopyList = {
  proposals: BetterCopy[];
  counts: { proposed: number; canApprove: number; notReplaceable: number; inProgress: number; failed: number };
  scan: BetterCopyScan;
  canScan: boolean;
  csrfToken: string;
};

export type BetterCopyBatch = { done: BetterCopy[]; refused: { id: string; code: string; error: string }[] };

const base = "/api/admin/library/better-copies";

function post(csrf: string, body: unknown = {}) {
  return {
    method: "POST",
    headers: { "Content-Type": "application/json", "X-Allstarr-CSRF": csrf },
    body: JSON.stringify(body),
  };
}

export const libraryBetterCopies = {
  list: () => json<BetterCopyList>(`${base}?all=true`),
  get: (id: string) => json<BetterCopy>(`${base}/${encodeURIComponent(id)}`),
  scan: (csrf: string) => json<{ jobId: string; scan: BetterCopyScan }>(`${base}/scan`, post(csrf)),
  approve: (id: string, csrf: string) => json<BetterCopy>(`${base}/${encodeURIComponent(id)}/approve`, post(csrf)),
  dismiss: (id: string, csrf: string) => json<BetterCopy>(`${base}/${encodeURIComponent(id)}/dismiss`, post(csrf)),
  restore: (id: string, csrf: string) => json<BetterCopy>(`${base}/${encodeURIComponent(id)}/restore`, post(csrf)),
  approveMany: (ids: string[], csrf: string) => json<BetterCopyBatch>(`${base}/approve`, post(csrf, { ids })),
};
