import { json } from "./api-client";
import type { PromotionSetup } from "./library-promotion-api";

export type PromotionProfile = {
  namingScript: string;
  namingConfirmed?: boolean;
  libraryRootId: string | null;
  qualityFloor: { codecFamily: "lossless" | "lossy" | "any"; minBitDepth: number; minSampleRate: number };
  hiResCeiling: { maxBitDepth: number; maxSampleRate: number };
  fakeLosslessCheck: boolean;
  allowLossy: boolean;
  musicBrainzTags: boolean;
  coverMode: "none" | "embedded" | "cover.jpg" | "both";
  /** Longest side in pixels of the cover inside a song file; 0 embeds it full size. */
  embeddedCoverSize?: number;
  lyricsMode: "off" | ".lrc" | "embedded" | "both";
  replayGain: boolean;
  defaultUnit: "album" | "song";
  removeKeptCopy: boolean;
};
export type ApprovalRoles = "admins" | "admins-and-trusted-listeners";
/** Per-listener limits on additions in a rolling window; a null limit is off. Administrators have none. */
export type PromotionAllowance = { requests: number | null; periodDays: number; storageBytes: number | null };
/** Leave allowance out when saving to keep the saved one. */
export type HouseholdPromotionProfile = {
  values: PromotionProfile;
  addWithoutApproval: ApprovalRoles;
  allowance?: PromotionAllowance;
};
export type PersonalPromotionProfile = {
  values: PromotionProfile;
  householdDefault: HouseholdPromotionProfile;
  usesHouseholdDefault: boolean;
};
export type NamingError = { position: number; length: number; message: string };
export type NamingPreview = {
  script: string;
  scriptOnly: boolean;
  tokens: { kind: number | string; value: string }[];
  examples: {
    libraryTrackId: string | null;
    recordingId: string | null;
    title: string;
    kind: string;
    relativePath: string | null;
    errors: NamingError[];
  }[];
  errors: NamingError[];
};
export type PromotionRoot = { id: string; name: string; path?: string; backendPath?: string | null };
export type PromotionFolder = {
  name: string;
  backendPath: string;
  path: string;
  mapped: boolean;
  reachable: boolean;
  writable: boolean;
  status: string;
  rootId: string | null;
  freeBytes?: number | null;
  linked?: boolean;
  access?: FolderAccess | null;
};
/** Why a reachable folder refused a write: its owner and mode, the user Allstarr runs as, and the exact fix. */
export type FolderAccess = {
  ownerUid: number;
  ownerGid: number;
  mode: string;
  processUid: number;
  processGid: number;
  problem: string;
  fix: string;
  composeUser: string | null;
};
export type PromotionFolders = { available: boolean; reason: string | null; folders: PromotionFolder[] };
/** The naming script that reproduces the files already in a library folder; script is null when none fits well. */
export type NamingDetection = {
  script: string | null;
  matched: number;
  sampled: number;
  examples: { path: string }[];
  reason: string | null;
};
const base = "/api/admin/library-promotions/profiles";
const put = (body: unknown): RequestInit => ({
  method: "PUT",
  headers: { "Content-Type": "application/json" },
  body: JSON.stringify(body),
});
export const promotionProfiles = {
  mine: () => json<PersonalPromotionProfile>(`${base}/me`),
  household: () => json<HouseholdPromotionProfile>(`${base}/household`),
  saveMine: (profile: PromotionProfile) => json<PersonalPromotionProfile>(`${base}/me`, put(profile)),
  saveHousehold: (profile: HouseholdPromotionProfile) =>
    json<HouseholdPromotionProfile>(`${base}/household`, put(profile)),
  preview: (script: string, signal?: AbortSignal) =>
    json<NamingPreview>(`${base}/preview`, {
      method: "POST",
      headers: { "Content-Type": "application/json" },
      body: JSON.stringify({ script }),
      signal,
    }),
  roots: () => json<PromotionRoot[]>("/api/admin/library-promotions/roots"),
  folders: () => json<PromotionFolders>("/api/admin/library-promotions/folders"),
  setup: () => json<PromotionSetup>("/api/admin/library-promotions/setup"),
  saveRoots: (roots: (PromotionRoot & { path: string })[]) => json("/api/admin/library-promotions/roots", put(roots)),
  detectNaming: (rootId: string | null, signal?: AbortSignal) =>
    json<NamingDetection>(
      `/api/admin/library-promotions/naming/detect${rootId ? `?${new URLSearchParams({ rootId })}` : ""}`,
      { signal },
    ),
};
