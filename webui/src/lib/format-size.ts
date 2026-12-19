const units = ["B", "KB", "MB", "GB", "TB"];

/**
 * The one way the dashboard writes a size: 1024-based, labelled KB, MB, GB and TB, with one decimal at most.
 * A value that would round to 1000 or more moves up a unit, so it reads "1 MB", never "1000 KB".
 */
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
