// What the Services page and Home say about the sources in use. Kept apart from sources.ts, which every page loads.
import type { ProviderAccount, ProviderDefinition, ProviderHealth } from "./api";
import { sourceCounts, sourceOnlyPaused, sourceStatus } from "./sources";

/**
 * The source counts plus what the rest of the sources in use are, so a healthy new install doesn't read as half broken:
 * paused ones (the service asked Allstarr to wait; nobody needs to act), and ready ones, with nothing wrong but no
 * passing check either: no account to check, used only when picked, or not checked since the server started.
 */
export function sourceSummary(providers: ProviderDefinition[], accounts: ProviderAccount[], health: ProviderHealth[]) {
  const counts = sourceCounts(providers, accounts, health);
  const paused = counts.inUse.filter(
    item =>
      !counts.attention.includes(item) &&
      sourceStatus(item, accounts, health) !== "healthy" &&
      sourceOnlyPaused(item, health),
  ).length;
  return { ...counts, paused, ready: counts.inUse.length - counts.attention.length - counts.working - paused };
}

/** The parts of "11 working · 8 ready to use" for the sources in use. */
export function sourceCountParts(
  counts: Pick<ReturnType<typeof sourceSummary>, "inUse" | "working" | "ready" | "paused">,
) {
  if (!counts.inUse.length) return ["None in use"];
  return [
    `${counts.working} working`,
    ...(counts.ready ? [`${counts.ready} ready to use`] : []),
    ...(counts.paused ? [`${counts.paused} paused for now`] : []),
  ];
}

/**
 * A source's name, with where it comes from added when another source has the same name, so the Deezer extension and
 * the built-in Deezer read "Deezer · extension" and "Deezer · built-in".
 */
export function sourceDisplayName(provider: ProviderDefinition, providers: ProviderDefinition[]) {
  const key = (item: ProviderDefinition) => item.name.trim().toLowerCase();
  const origin = (item: ProviderDefinition) => (item.implementationOrigin === "extension" ? "extension" : "built-in");
  const twins = providers.filter(item => item !== provider && item.id !== provider.id && key(item) === key(provider));
  return twins.some(item => origin(item) !== origin(provider))
    ? `${provider.name} · ${origin(provider)}`
    : provider.name;
}
