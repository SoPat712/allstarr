import { json } from "./api-client";
import { scopeLabel } from "./components/patterns/helpers";

// Matches asks the same question about artists and albums: is this one on a service the one in the library? One page
// (LinkReviewView) lists either, and a LinkReview says how its rows read and what the page calls things.

export type LinkState = "songs" | "musicbrainz" | "same" | "not-same" | "candidate";
export type LinkScope = "household" | "you";
export type LinkStatus = "needs-look" | "linked" | "decided" | "apart" | "library-only";
export type LinkFilter = "needs-look" | "linked" | "decided" | "apart" | "all";
export type LinkService = {
  providerId: string;
  providerName: string;
  state: LinkState;
  scope: LinkScope | null;
  checkedAt?: string;
  reason?: string;
};
export type LinkRow<S extends LinkService> = {
  id: string;
  imageUrl: string | null;
  status: LinkStatus;
  checkedAt?: string | null;
  services: S[];
};
export type LinkCounts = {
  needsLook: number;
  linked: number;
  decided: number;
  apart: number;
  all: number;
  unchecked?: number;
};
export type LinkPage<R> = {
  counts: LinkCounts;
  rows: R[];
  nextCursor: string | null;
  checking?: boolean;
  problem?: string | null;
};
export type LinkSection<S> = { id: "ask" | "songs" | "musicbrainz" | "decisions"; label: string; services: S[] };

export type LinkReview<R extends LinkRow<S>, S extends LinkService> = {
  kind: "artists" | "albums";
  client: ReturnType<typeof linkClient<R, S>>;
  key: (service: S) => string;
  name: (row: R) => string;
  // The line under a row, and the one under the panel's title.
  summary: (row: R) => string;
  facts: (row: R) => string;
  serviceName: (service: S) => string;
  serviceDetail: (service: S) => string;
  // Albums are told apart by their covers and dates, artists by the service they are on.
  serviceCover?: (service: S) => { url: string | null; facts: string };
  // What only one of the two has, for a question a person has to answer.
  differences?: (service: S) => { label: string; items: string[] }[];
  pill: (status: LinkStatus) => { tone: "warn" | "ok" | "neutral"; text: string };
  inAppsNow: (row: R) => string;
  words: LinkWords;
};
export type LinkWords = {
  one: string;
  many: string;
  linkedBy: string;
  // For the count above the list, when songs aren't the only thing that links on its own.
  linkedByAny?: string;
  ask: string;
  same: string;
  how: string;
  none: string;
  quiet: string;
  first: string;
  checking: string;
  nowSame: (service: string, name: string, row: string) => string;
  undone: string;
};

export function linkClient<R extends LinkRow<S>, S extends LinkService>(
  base: string,
  rowsName: string,
  key: (service: S) => string,
) {
  const path = (row: string, service: S) =>
    `${base}/${[row, service.providerId, key(service)].map(encodeURIComponent).join("/")}`;
  return {
    list: async (filter: LinkFilter, q = "", cursor?: string | null, limit = 50): Promise<LinkPage<R>> => {
      const page = await json<Omit<LinkPage<R>, "rows"> & Record<string, unknown>>(
        `${base}?${new URLSearchParams({ filter, limit: String(limit), ...(q ? { q } : {}), ...(cursor ? { cursor } : {}) })}`,
      );
      return { ...page, rows: page[rowsName] as R[] };
    },
    get: (id: string, signal?: AbortSignal) => json<R>(`${base}/${encodeURIComponent(id)}`, { signal }),
    set: (row: string, service: S, same: boolean, scope: LinkScope) =>
      json<R>(path(row, service), {
        method: "PUT",
        headers: { "Content-Type": "application/json" },
        body: JSON.stringify({ same, scope }),
      }),
    undo: (row: string, service: S, scope: LinkScope) =>
      json<R>(`${path(row, service)}?${new URLSearchParams({ scope })}`, { method: "DELETE" }),
    review: (newOnly = false) =>
      json<{ queued: boolean; running: boolean }>(`${base}/review${newOnly ? "?newOnly=true" : ""}`, {
        method: "POST",
      }),
  };
}

export const linkScopes = [
  { id: "household", label: scopeLabel("household") },
  { id: "you", label: scopeLabel("personal") },
] as const;
export const scopeText = (scope: LinkScope | null) => (scope === "you" ? "just for you" : "for the household");

export function linkPill(status: LinkStatus) {
  return (
    {
      "needs-look": { tone: "warn", text: "Needs a look" },
      linked: { tone: "ok", text: "Linked" },
      decided: { tone: "neutral", text: "By you" },
      apart: { tone: "neutral", text: "Kept apart" },
      "library-only": { tone: "neutral", text: "Library only" },
    } as const
  )[status];
}

// Questions first, then what linked on its own, then what someone decided.
export function linkSections<S extends LinkService>(
  services: S[],
  words: Pick<LinkWords, "ask" | "linkedBy">,
): LinkSection<S>[] {
  const of = (...states: LinkState[]) => services.filter(service => states.includes(service.state));
  return (
    [
      { id: "ask", label: words.ask, services: of("candidate") },
      { id: "songs", label: `Linked by ${words.linkedBy}`, services: of("songs") },
      { id: "musicbrainz", label: "Linked by MusicBrainz", services: of("musicbrainz") },
      { id: "decisions", label: "Your decisions", services: of("same", "not-same") },
    ] satisfies LinkSection<S>[]
  ).filter(section => section.services.length);
}

export function listNames(items: string[], and = "and") {
  const unique = [...new Set(items)];
  return unique.length <= 2 ? unique.join(` ${and} `) : `${unique.slice(0, -1).join(", ")} ${and} ${unique.at(-1)}`;
}
export const serviceNames = (services: LinkService[]) => listNames(services.map(service => service.providerName));
export const sentence = (text: string) => (text ? text[0].toUpperCase() + text.slice(1) : text);
