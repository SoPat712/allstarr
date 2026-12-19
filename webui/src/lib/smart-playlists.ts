import { json } from "./api-client";

// Rules use Navidrome's .nsp shape: a group is { all: [...] } or { any: [...] }, a rule is { operator: { field: value } }.
export type SmartRuleValue = string | number | boolean | [number, number] | [string, string];
export type SmartRule = { [operator: string]: { [field: string]: SmartRuleValue } };
export type SmartGroup = { all: SmartCriteria[] } | { any: SmartCriteria[] };
export type SmartCriteria = SmartGroup | SmartRule;

export type SmartPlaylistField = {
  name: string;
  type: "text" | "tags" | "number" | "date" | "boolean";
  label: string;
  operators: string[];
  unit: string | null;
};
export type SmartPlaylistFields = {
  fields: SmartPlaylistField[];
  playlistOperators: string[];
  sorts: string[];
  maximumLimit: number;
  maximumRules: number;
  recipeSources: MixRecipeSource[];
};

// A mix the listener designs: shares of sources adding up to 100, made again every day or on one weekday at an hour.
export type MixRecipeSource = "followed" | "similar" | "rediscover" | "hearted" | "top" | "unplayed";
export type MixRecipe = {
  size: number;
  ingredients: { source: MixRecipeSource; share: number }[];
  hour: number;
  weekday: number | null;
  broaden: boolean;
};

export type SmartPlaylistInput = {
  name: string;
  rules?: SmartGroup | null;
  recipe?: MixRecipe | null;
  sort?: string | null;
  order?: "asc" | "desc" | null;
  limit?: number | null;
  inApps?: boolean;
  timeZoneId?: string | null;
  expectedRevision?: number | null;
};

export type SmartPlaylistCard = {
  id: string;
  kind: "rules" | "recipe";
  name: string;
  description: string;
  rules: SmartGroup | null;
  recipe: MixRecipe | null;
  sort: string | null;
  order: "asc" | "desc" | null;
  limit: number | null;
  inApps: boolean;
  timeZoneId: string;
  revision: number;
  songCount: number;
  matched: number;
  shortfall: string | null;
  updatedAt: string | null;
  definitionUpdatedAt: string;
  playlistId: string;
  coverArtwork: string[];
};

export type SmartPlaylistSong = {
  source: string;
  reason: string | null;
  song: {
    id: string;
    canonicalRecordingId: string | null;
    title: string;
    artist: string;
    album: string;
    duration: number | null;
    year: number | null;
    isLocal: boolean;
  };
};
export type SmartPlaylistDetail = { playlist: SmartPlaylistCard; songs: SmartPlaylistSong[] };
export type SmartPlaylistPreview = {
  matched: number;
  songs: SmartPlaylistSong[];
  description: string;
  shortfall: string | null;
};

const body = (value: object, method = "POST") => ({
  method,
  headers: { "Content-Type": "application/json" },
  body: JSON.stringify(value),
});
const path = (id: string) => `/api/admin/smart-playlists/${encodeURIComponent(id)}`;
const zone = () => Intl.DateTimeFormat().resolvedOptions().timeZone;

export const smartPlaylists = {
  list: () => json<SmartPlaylistCard[]>("/api/admin/smart-playlists"),
  fields: () => json<SmartPlaylistFields>("/api/admin/smart-playlists/fields"),
  get: (id: string) => json<SmartPlaylistDetail>(path(id)),
  preview: (input: SmartPlaylistInput) =>
    json<SmartPlaylistPreview>("/api/admin/smart-playlists/preview", body({ timeZoneId: zone(), ...input })),
  create: (input: SmartPlaylistInput) =>
    json<SmartPlaylistCard>("/api/admin/smart-playlists", body({ timeZoneId: zone(), ...input })),
  update: (id: string, input: SmartPlaylistInput) =>
    json<SmartPlaylistCard>(path(id), body({ timeZoneId: zone(), ...input }, "PUT")),
  delete: (id: string) => json<{ deleted: string }>(path(id), { method: "DELETE" }),
  refresh: (id: string) => json<{ jobId: string }>(`${path(id)}/refresh`, { method: "POST" }),
};
