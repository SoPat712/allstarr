import type { PlaylistDiscoveryItem, PlaylistLink } from "./api";

/** The built-in source that follows public charts with no account. */
export const chartsProviderId = "charts";
export type ChartSource = "all" | "deezer" | "apple";
export const chartSources: ReadonlyArray<{ id: ChartSource; label: string }> = [
  { id: "all", label: "All" },
  { id: "deezer", label: "Deezer" },
  { id: "apple", label: "Apple Music" },
];

/** The service a chart comes from, by its id (`apple:<storefront>`, `deezer:<playlist>` or `deezer-genre:<genre>`). */
export function chartService(id: string) {
  return id.startsWith("apple:") ? { id: "applemusic", label: "Apple Music" } : { id: "deezer", label: "Deezer" };
}

/** Charts whose name has every word typed, in any order. */
export function filterCharts(items: readonly PlaylistDiscoveryItem[], query: string) {
  const words = query.toLocaleLowerCase().split(/\s+/).filter(Boolean);
  return words.length
    ? items.filter(item => words.every(word => item.name.toLocaleLowerCase().includes(word)))
    : [...items];
}

export function chartFollowed(links: readonly PlaylistLink[], chartId: string) {
  return links.some(
    link => link.enabled && link.sourceProviderId === chartsProviderId && link.sourcePlaylistId === chartId,
  );
}
