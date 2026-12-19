import { readonly, writable } from "svelte/store";

export type ToastKind = "success" | "info" | "error";
export type ToastAction = { label: string; run: () => void | Promise<void> };
export type Toast = {
  id: number;
  message: string;
  kind: ToastKind;
  action?: ToastAction;
  busy?: boolean;
  key?: string;
};
// A key names an area, such as one settings page: a newer message for it replaces the older one in place.
export type ToastOptions = { duration?: number; key?: string };
const store = writable<Toast[]>([]);
export const toasts = readonly(store);
let sequence = 0;
const lifetimes = new Map<
  number,
  { remaining: number; started: number; timer?: ReturnType<typeof setTimeout>; pauses: Set<string> }
>();

function dismiss(id: number) {
  clearTimeout(lifetimes.get(id)?.timer);
  lifetimes.delete(id);
  store.update(items => items.filter(item => item.id !== id));
}
function start(id: number) {
  const life = lifetimes.get(id);
  if (!life || life.pauses.size) return;
  life.started = Date.now();
  life.timer = setTimeout(() => dismiss(id), life.remaining);
}
function show(
  message: string,
  kind: ToastKind = "info",
  action?: ToastAction,
  busy = false,
  options: number | ToastOptions = 5000,
) {
  const { duration = 5000, key } = typeof options === "number" ? { duration: options } : options;
  const id = ++sequence;
  const item: Toast = { id, message, kind, action, ...(busy ? { busy } : {}), ...(key ? { key } : {}) };
  store.update(items => {
    const replaced = key ? items.findIndex(existing => existing.key === key) : -1;
    if (replaced >= 0) {
      const old = items[replaced].id;
      clearTimeout(lifetimes.get(old)?.timer);
      lifetimes.delete(old);
      return items.map((existing, index) => (index === replaced ? item : existing));
    }
    if (items.length >= 3) {
      const oldest = items[0].id;
      clearTimeout(lifetimes.get(oldest)?.timer);
      lifetimes.delete(oldest);
    }
    return [...items.slice(-2), item];
  });
  if (kind !== "error" && !busy) {
    lifetimes.set(id, { remaining: duration, started: Date.now(), pauses: new Set() });
    start(id);
  }
  return id;
}
export const toast = {
  show,
  success: (message: string, action?: ToastAction, options: number | ToastOptions = 5000) =>
    show(message, "success", action, false, options),
  info: (message: string, action?: ToastAction, options?: ToastOptions) =>
    show(message, "info", action, false, options),
  error: (message: string, action?: ToastAction, options?: ToastOptions) =>
    show(message, "error", action, false, options),
  /** A setting saved as it changed. Repeat saves in one area share one toast; Undo stays on the latest. */
  saved: (area: string, message: string, action?: ToastAction) =>
    show(message, "success", action, false, { key: `saved:${area}` }),
  /** Stays until dismissed; replace it with the outcome when the work ends. */
  progress: (message: string) => show(message, "info", undefined, true),
  update: (id: number, changes: Partial<Omit<Toast, "id">>) => {
    let updated: Toast | undefined;
    store.update(items => items.map(item => (item.id === id ? (updated = { ...item, ...changes }) : item)));
    if (!updated) return;
    clearTimeout(lifetimes.get(id)?.timer);
    lifetimes.delete(id);
    if (!updated.busy && updated.kind !== "error") {
      lifetimes.set(id, { remaining: 5000, started: Date.now(), pauses: new Set() });
      start(id);
    }
  },
  dismiss,
  clear: () => {
    for (const life of lifetimes.values()) clearTimeout(life.timer);
    lifetimes.clear();
    store.set([]);
  },
  pause: (id: number, reason: "hover" | "focus") => {
    const life = lifetimes.get(id);
    if (!life || life.pauses.has(reason)) return;
    if (!life.pauses.size) {
      clearTimeout(life.timer);
      life.remaining = Math.max(0, life.remaining - (Date.now() - life.started));
    }
    life.pauses.add(reason);
  },
  resume: (id: number, reason: "hover" | "focus") => {
    const life = lifetimes.get(id);
    if (life?.pauses.delete(reason) && !life.pauses.size) start(id);
  },
};
