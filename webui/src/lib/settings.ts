import type { ConfigField, PlaybackStart, PriorityGroup } from "./api";

export const audioQualityOptions = [
  { value: "DataSaver", label: "Data saver · about 128 kbps" },
  { value: "High", label: "High lossy · about 320 kbps" },
  { value: "CdLossless", label: "CD lossless · 16-bit/44.1 kHz" },
  { value: "HiResLossless", label: "Hi-Res lossless · up to 24-bit/96 kHz" },
  { value: "BestAvailable", label: "Best available" },
] as const;

export const playbackStartOptions = [
  { value: "FastStart", label: "Fast start" },
  { value: "Balanced", label: "Balanced" },
  { value: "BestQuality", label: "Best quality" },
] as const satisfies readonly { value: PlaybackStart; label: string }[];

export const playbackStartLabel = (value?: PlaybackStart | null) =>
  playbackStartOptions.find(option => option.value === value)?.label ?? "Balanced";

export function pathValue(source: Record<string, unknown>, path?: string | null): unknown {
  return path
    ?.split(".")
    .reduce<unknown>(
      (value, key) =>
        value && typeof value === "object"
          ? ((value as Record<string, unknown>)[key] ??
            (value as Record<string, unknown>)[key.charAt(0).toLowerCase() + key.slice(1)])
          : undefined,
      source,
    );
}

export function fieldValue(source: Record<string, unknown>, field: ConfigField) {
  const value = pathValue(source, field.valuePath);
  return field.type === "toggle" ? Boolean(value) : value == null ? "" : String(value);
}

export function routingOrder(config: Record<string, unknown>, group: PriorityGroup) {
  const providers = pathValue(config, `providers.${group.id}Order`);
  const configured =
    typeof providers === "string"
      ? providers
          .split(",")
          .map(value => value.trim())
          .filter(Boolean)
      : [];
  return [...configured, ...group.providers.filter(provider => !configured.includes(provider))];
}

export function mergeRoutingOrders(
  config: Record<string, unknown>,
  groups: PriorityGroup[],
  current: Record<string, string[]>,
  dirtyGroupIds: string[],
) {
  const dirty = new Set(dirtyGroupIds);
  return Object.fromEntries(
    groups.map(group => [
      group.id,
      dirty.has(group.id) && current[group.id] ? current[group.id] : routingOrder(config, group),
    ]),
  );
}

export function move<T>(items: T[], index: number, direction: -1 | 1) {
  const next = index + direction;
  if (next < 0 || next >= items.length) return items;
  const result = [...items];
  [result[index], result[next]] = [result[next], result[index]];
  return result;
}

export function moveToTop<T>(items: T[], index: number) {
  if (index <= 0 || index >= items.length) return items;
  return [items[index], ...items.slice(0, index), ...items.slice(index + 1)];
}

// A daily time stored in UTC, shown and entered in the browser's own time. `on` is the day the time is read for
// (the next scheduled run, when known), so the field and that run's local time agree across daylight saving.
const twoDigits = (value: number) => String(value).padStart(2, "0");
function referenceDay(on?: string | null) {
  const parsed = on ? Date.parse(on) : NaN;
  return Number.isFinite(parsed) ? new Date(parsed) : new Date();
}
function clock(time: string) {
  const match = /^(\d{1,2}):(\d{2})/.exec(time.trim());
  return match ? [Number(match[1]), Number(match[2])] : null;
}
export function utcTimeToLocal(time: string, on?: string | null) {
  const parts = clock(time);
  if (!parts) return time;
  const day = referenceDay(on);
  const at = new Date(Date.UTC(day.getUTCFullYear(), day.getUTCMonth(), day.getUTCDate(), parts[0], parts[1]));
  return `${twoDigits(at.getHours())}:${twoDigits(at.getMinutes())}`;
}
export function localTimeToUtc(time: string, on?: string | null) {
  const parts = clock(time);
  if (!parts) return time;
  const day = referenceDay(on);
  const at = new Date(day.getFullYear(), day.getMonth(), day.getDate(), parts[0], parts[1]);
  return `${twoDigits(at.getUTCHours())}:${twoDigits(at.getUTCMinutes())}`;
}
