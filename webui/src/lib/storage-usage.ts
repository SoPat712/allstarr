import type { StatusSegment } from "$lib/components/patterns/helpers";
import { formatSize } from "$lib/format-size";

export function storageSegments(
  cached: number | null,
  kept: number | null,
  maximum: number,
  database: number | null,
): StatusSegment[] {
  if (cached === null || kept === null) return [];
  const segment = (label: string, bytes: number, tone: StatusSegment["tone"]) => ({
    label,
    value: bytes,
    text: formatSize(bytes),
    tone,
  });
  return [
    segment("Cached songs", cached, "info"),
    segment("Kept songs", kept, "good"),
    ...(database === null ? [] : [segment("Database", database, "warn")]),
    segment("Cache room left", Math.max(0, maximum - cached), "empty"),
  ];
}
