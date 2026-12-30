const units = ["B", "KB", "MB", "GB", "TB"];

/** Sizes are 1024-based with one decimal at most; one that would round to 1000 moves up a unit ("1 MB", not "1000 KB"). */
export function formatSize(bytes: number) {
  if (!Number.isFinite(bytes) || bytes < 0) return "";
  let value = bytes,
    unit = 0;
  while (unit < units.length - 1 && Math.round(value * 10) / 10 >= 1000) {
    value /= 1024;
    unit++;
  }
  return `${value.toLocaleString(undefined, { maximumFractionDigits: unit ? 1 : 0 })} ${units[unit]}`;
}
