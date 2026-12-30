import { recall, remember } from "./browser-storage";

export type ActivityScope = "mine" | "everyone";
export const activityScopeKey = "allstarr.activity.scope";

export function readActivityScope(administrator: boolean): ActivityScope {
  return administrator && recall(activityScopeKey) === "everyone" ? "everyone" : "mine";
}

export const rememberActivityScope = (scope: ActivityScope) => remember(activityScopeKey, scope);
