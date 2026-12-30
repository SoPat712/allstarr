import { recall, remember } from "./browser-storage";
import type { OidcAccess } from "$lib/api";

export type RestartUndo =
  | { kind: "config"; key: string; value: string; label: string }
  | {
      kind: "oidc";
      settings: Pick<OidcAccess, "enabled" | "authority" | "clientId" | "publicUrl" | "displayName">;
      label: string;
    };
const storageKey = "allstarr.settings.restart-undo";

export function rememberRestartUndo(value: RestartUndo) {
  remember(storageKey, JSON.stringify(value), "this tab");
}

export function takeRestartUndo(): RestartUndo | null {
  try {
    const raw = recall(storageKey, "this tab");
    remember(storageKey, null, "this tab");
    const value = JSON.parse(raw ?? "null");
    return value && ["config", "oidc"].includes(value.kind) && typeof value.label === "string" ? value : null;
  } catch {
    return null;
  }
}
