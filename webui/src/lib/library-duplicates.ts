import { json } from "./api-client";

/** `keep`: the copy kept; `quarantine`: added by Allstarr, can be moved aside; `manual`: a library file Allstarr never changes. */
export type DuplicateAction = "keep" | "quarantine" | "manual";

export type DuplicateCopy = {
  libraryTrackId: string;
  backendItemId: string;
  backendLibraryId: string;
  filePath: string;
  title: string;
  artist: string;
  album: string | null;
  durationMilliseconds: number | null;
  format: string;
  placedByAllstarr: boolean;
  playlistUses: number;
  chosen: boolean;
  action: DuplicateAction;
  /** Why the copy is kept, or what happens to it, or what to do by hand. */
  reason: string;
};

/** One song the library holds more than once; the kept copy comes first. */
export type DuplicateGroup = {
  key: string;
  title: string;
  artist: string;
  evidence: ("isrc" | "musicbrainz" | "audio" | "tags")[];
  copies: DuplicateCopy[];
};

export type QuarantineEntry = {
  id: string;
  title: string;
  artist: string;
  album: string | null;
  originalPath: string;
  backendItemId: string;
  keptBackendItemId: string;
  quarantinedAt: string;
  restoredAt: string | null;
};

export type DuplicateList = { groups: DuplicateGroup[]; canQuarantine: number; leftForYou: number; csrfToken: string };
export type DuplicateActionResult = {
  group: DuplicateGroup;
  quarantined: QuarantineEntry[];
  leftForYou: DuplicateCopy[];
};

const base = "/api/admin/library/duplicates";

function post(csrf: string) {
  return { method: "POST", headers: { "Content-Type": "application/json", "X-Allstarr-CSRF": csrf }, body: "{}" };
}

export const libraryDuplicates = {
  list: () => json<DuplicateList>(base),
  preview: (key: string) => json<DuplicateGroup>(`${base}/${encodeURIComponent(key)}`),
  quarantine: (key: string, csrf: string) =>
    json<DuplicateActionResult>(`${base}/${encodeURIComponent(key)}/quarantine`, post(csrf)),
  held: () => json<{ entries: QuarantineEntry[]; csrfToken: string }>(`${base}/quarantine`),
  restore: (id: string, csrf: string) =>
    json<{ restored: boolean }>(`${base}/quarantine/${encodeURIComponent(id)}/restore`, post(csrf)),
};
