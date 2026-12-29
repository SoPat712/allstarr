import { promotionProfiles, type PromotionProfile } from "./promotion-profile-api";

export function loadPromotionSettings(administrator: boolean) {
  return Promise.all([
    promotionProfiles.mine(),
    promotionProfiles.roots(),
    administrator ? promotionProfiles.household() : Promise.resolve(null),
    administrator ? promotionProfiles.setup() : Promise.resolve(null),
    administrator ? promotionProfiles.folders().catch(() => null) : Promise.resolve(null),
  ]);
}

/**
 * One profile's settings put into another, or null when they already agree. The folder and the way its files are named
 * stay: they belong to the library a profile adds to, and the other profile may add to a different one.
 */
export function copyProfileSettings(from: PromotionProfile, to: PromotionProfile): PromotionProfile | null {
  const { namingScript, namingConfirmed, libraryRootId } = to;
  const next = { ...to, ...from, namingScript, namingConfirmed, libraryRootId };
  const same = (Object.keys(next) as (keyof PromotionProfile)[]).every(
    key => JSON.stringify(next[key]) === JSON.stringify(to[key]),
  );
  return same ? null : next;
}
