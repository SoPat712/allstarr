import { countLabel } from "./count-label";
import {
  linkClient,
  linkPill,
  listNames,
  scopeText,
  serviceNames,
  type LinkReview,
  type LinkRow,
  type LinkService,
  type LinkState,
} from "./link-review";
import { formatDuration } from "./playlists";

type SongDifference = { title: string; durationMs: number | null };
export type AlbumLinkService = LinkService & {
  albumId: string;
  title: string;
  year: number | null;
  songCount: number | null;
  imageUrl: string;
  onlyHere?: SongDifference[];
  onlyThere?: SongDifference[];
};
export type AlbumLinkRow = LinkRow<AlbumLinkService> & {
  title: string;
  artist: string;
  year: number | null;
  songCount: number | null;
};

const key = (service: AlbumLinkService) => service.albumId;
export const albumLinks = linkClient<AlbumLinkRow, AlbumLinkService>("/api/admin/album-links", "albums", key);
const facts = (...parts: (string | number | null | undefined | false)[]) => parts.filter(Boolean).join(" · ");
const songs = (count: number | null) => (count == null ? null : countLabel(count, "song"));

// One line under each album says whose it is and why it has the status it has.
export function albumSummary(row: AlbumLinkRow) {
  const of = (state: LinkState) => row.services.filter(service => service.state === state);
  const [same] = of("same"),
    [apart] = of("not-same");
  const why =
    row.status === "needs-look"
      ? `${serviceNames(of("candidate"))}: same title, but the songs don't match`
      : row.status === "decided" && same
        ? `${same.providerName} marked as the same album ${scopeText(same.scope)}`
        : row.status === "apart" && apart
          ? `${apart.providerName} kept apart ${scopeText(apart.scope)}`
          : row.status === "linked"
            ? "linked by its songs"
            : row.checkedAt
              ? "not found on a service"
              : "not checked yet";
  return facts(row.artist, songs(row.songCount), why);
}

export function albumServiceDetail(service: AlbumLinkService) {
  if (service.state === "same") return `You said same album, ${scopeText(service.scope)}`;
  if (service.state === "not-same") return `You said not the same, ${scopeText(service.scope)}`;
  return service.state === "songs" ? "Its songs match yours" : (service.reason ?? "Same title and artist.");
}

// Up to three songs that only one of the two albums has. The same title on both sides differs in its length.
export function albumDifferences(service: AlbumLinkService) {
  const named = (items: SongDifference[] = []) =>
    items.map(song => facts(song.title, song.durationMs && formatDuration(song.durationMs)));
  return [
    { label: "Only in yours", items: named(service.onlyHere) },
    { label: `Only on ${service.providerName}`, items: named(service.onlyThere) },
  ].filter(side => side.items.length);
}

// What a listening app can do with this album right now.
export function albumInAppsNow(row: AlbumLinkRow) {
  const joined = row.services.filter(service => service.state === "songs" || service.state === "same");
  return joined.length
    ? `Your album. Songs you don't have can play from ${listNames(
        joined.map(service => service.providerName),
        "or",
      )}`
    : "Your album, with only the songs in your library";
}

export const albumReview: LinkReview<AlbumLinkRow, AlbumLinkService> = {
  kind: "albums",
  client: albumLinks,
  key,
  name: row => row.title,
  summary: albumSummary,
  facts: row => facts(row.artist, row.year, songs(row.songCount)),
  serviceName: service => service.title,
  serviceDetail: albumServiceDetail,
  serviceCover: service => ({
    url: service.imageUrl,
    facts: facts(service.providerName, service.year, songs(service.songCount)),
  }),
  differences: albumDifferences,
  pill: linkPill,
  inAppsNow: albumInAppsNow,
  words: {
    one: "album",
    many: "albums",
    linkedBy: "their songs",
    ask: "Same album or not?",
    same: "Same album",
    how: "When most of an album's songs match yours, Allstarr knows it's the same album, and apps can fill in the songs you're missing. Here the title matches but the songs don't, so it needs your answer.",
    none: "No service has this album yet. Allstarr looks again when it next checks your albums.",
    quiet: "Albums whose songs match link on their own. Allstarr asks here only when it isn't sure.",
    first:
      "Allstarr is looking for your albums on your services, a few seconds per album. This runs in the background.",
    checking: "Checking your library albums on your services. This runs in the background.",
    nowSame: (service: string, name: string) => `${service}'s ${name} is now the same album as yours.`,
    undone: "Decision undone. The songs decide again.",
  },
};
