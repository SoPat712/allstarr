import { countLabel } from "./count-label";
import {
  linkClient,
  linkPill,
  linkSections,
  listNames,
  scopeText,
  sentence,
  serviceNames,
  type LinkReview,
  type LinkRow,
  type LinkService,
  type LinkState,
  type LinkStatus,
} from "./link-review";

export type ArtistLinkService = LinkService & {
  artistId: string;
  name: string;
  sharedSongs: number | null;
  sharedSongTitles?: string[];
};
export type ArtistLinkRow = LinkRow<ArtistLinkService> & { name: string; songCount: number };

const key = (service: ArtistLinkService) => service.artistId;
export const artistLinks = linkClient<ArtistLinkRow, ArtistLinkService>("/api/admin/artist-links", "artists", key);

export const artistPill = (status: LinkStatus) =>
  status === "linked" ? ({ tone: "ok", text: "One entry" } as const) : linkPill(status);

// One line under each artist says why it has the status it has.
export function artistSummary(row: ArtistLinkRow) {
  const songs = countLabel(row.songCount, "song");
  const of = (state: LinkState) => row.services.filter(service => service.state === state);
  if (row.status === "needs-look") return `${songs} · ${serviceNames(of("candidate"))}: same name, no shared songs yet`;
  const [same] = of("same"),
    [apart] = of("not-same");
  if (row.status === "decided" && same)
    return `${songs} · ${same.providerName} marked as the same artist ${scopeText(same.scope)}`;
  if (row.status === "apart" && apart) return `${songs} · ${apart.providerName} kept apart ${scopeText(apart.scope)}`;
  if (row.status === "linked")
    return `${songs} · linked by ${listNames([
      ...of("songs").map(() => "shared songs"),
      ...of("musicbrainz").map(() => "MusicBrainz"),
    ])}`;
  return `${songs} · no service artist found`;
}

export function serviceDetail(service: ArtistLinkService) {
  if (service.state === "same") return `You said same artist, ${scopeText(service.scope)}`;
  if (service.state === "not-same") return `You said not the same, ${scopeText(service.scope)}`;
  if (service.state === "songs") {
    const titles = service.sharedSongTitles ?? [];
    const count = service.sharedSongs ?? titles.length;
    if (!count) return "Linked by shared songs";
    return `${countLabel(count, "song")} ${count === 1 ? "matches" : "match"} yours${titles.length ? `: ${titles.join(", ")}${count > titles.length ? "…" : ""}` : ""}`;
  }
  if (service.state === "musicbrainz") return "MusicBrainz lists this as the artist's page";
  return `${sentence(service.reason ?? "same name, no shared songs")}. Apps show it as a separate entry for now.`;
}

// What a listening app shows for this artist right now.
export function inAppsNow(row: ArtistLinkRow) {
  const joined = row.services.filter(service => service.state !== "candidate" && service.state !== "not-same");
  const separate = row.services.filter(service => service.state === "candidate" || service.state === "not-same");
  const one = joined.length
    ? `One "${row.name}" with ${listNames(["library", ...joined.map(service => service.providerName)])} songs`
    : `"${row.name}" with your library's songs`;
  return separate.length
    ? `${one}; ${serviceNames(separate)} ${separate.length === 1 ? "shows as a separate artist" : "show as separate artists"}`
    : one;
}

const words = {
  one: "artist",
  many: "artists",
  linkedBy: "shared songs",
  linkedByAny: "shared songs or MusicBrainz",
  ask: "Not linked yet",
  same: "Same artist",
  how: "When a service artist shares songs with your library artist, or MusicBrainz lists it as that artist's page, Allstarr treats them as one artist: apps show one entry with every song from both. Without either it keeps them apart, so a different person with the same name never gets mixed in.",
  none: "No service has an artist by this name yet. Allstarr looks again when it next checks your artists.",
  quiet:
    "Artists that share songs or that MusicBrainz knows link on their own. Allstarr asks here only about the other same-named ones.",
  first: "",
  checking: "Checking every library artist on your services. This runs in the background.",
  nowSame: (service: string, name: string, row: string) => `${service}'s ${name} now joins your ${row}.`,
  undone: "Decision undone. Allstarr decides again.",
};
export const artistSections = (row: ArtistLinkRow) => linkSections(row.services, words);

export const artistReview: LinkReview<ArtistLinkRow, ArtistLinkService> = {
  kind: "artists",
  client: artistLinks,
  key,
  name: row => row.name,
  summary: artistSummary,
  facts: row => `${countLabel(row.songCount, "song")} in your library`,
  serviceName: service => service.name,
  serviceDetail,
  pill: artistPill,
  inAppsNow,
  words,
};
