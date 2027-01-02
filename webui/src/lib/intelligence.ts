import type { FollowedReleaseArtist, ListeningStats } from "./api";

export const lastFmPeriods = [
  { value: "7day", label: "Last 7 days" },
  { value: "1month", label: "Last month" },
  { value: "3month", label: "Last 3 months" },
  { value: "12month", label: "Last year" },
  { value: "overall", label: "All time" },
];

// Numbers and dates are written the way the browser writes them, so neither names a locale.
export function formatCount(value: number) {
  return new Intl.NumberFormat().format(value);
}

export function formatDecimal(value: number, digits = 1) {
  return value.toLocaleString(undefined, { maximumFractionDigits: digits });
}

export function listeningTime(milliseconds: number) {
  const minutes = Math.max(0, Math.round(milliseconds / 60000));
  const hours = Math.floor(minutes / 60);
  return hours ? `${formatCount(hours)} hr${minutes % 60 ? ` ${minutes % 60} min` : ""}` : `${minutes} min`;
}

// Dates here are calendar days the server already placed in the listener's time zone, so they're read as plain dates.
export function recapTimeline(points: { key: string; plays: number }[], unit: string) {
  const months = points.length;
  return points.map((point, index) => {
    const [year, month, day = 1] = point.key.split("-").map(Number);
    const date = new Date(year, (month || 1) - 1, day);
    const label =
      unit === "day"
        ? date.toLocaleDateString(undefined, { month: "short", day: "numeric", year: "numeric" })
        : date.toLocaleDateString(undefined, { month: "long", year: "numeric" });
    const axis =
      unit === "day"
        ? months <= 7
          ? date.toLocaleDateString(undefined, { weekday: "short" })
          : index % 5 === 0
            ? date.toLocaleDateString(undefined, { month: "short", day: "numeric" })
            : ""
        : months > 24
          ? month === 1 && (months <= 84 || year % 2 === 0)
            ? String(year)
            : ""
          : index % (months > 12 ? 3 : 1) === 0
            ? date.toLocaleDateString(undefined, { month: "short" })
            : "";
    return { key: point.key, label, axis, value: point.plays };
  });
}

export function recapClock(hours: number[]) {
  if (!hours.some(value => value > 0)) return [];
  const name = (hour: number) =>
    hour === 0 ? "12 AM" : hour === 12 ? "12 PM" : hour < 12 ? `${hour} AM` : `${hour - 12} PM`;
  return hours.map((value, hour) => ({
    key: String(hour),
    label: name(hour),
    axis: hour % 6 === 0 ? name(hour) : "",
    value,
  }));
}

function exactDate(value: string) {
  if (!/^\d{4}-\d{2}-\d{2}$/.test(value)) return null;
  const [year, month, day] = value.split("-").map(Number);
  const date = new Date(year, month - 1, day);
  return date.getFullYear() === year && date.getMonth() === month - 1 && date.getDate() === day ? date : null;
}

export function releaseDate(value?: string | null) {
  if (!value) return "Date unavailable";
  if (/^\d{4}$/.test(value)) return value;
  if (/^\d{4}-\d{2}$/.test(value) && Number(value.slice(5)) >= 1 && Number(value.slice(5)) <= 12)
    return new Date(`${value}-01T12:00:00`).toLocaleDateString(undefined, { month: "long", year: "numeric" });
  const date = exactDate(value);
  return date
    ? date.toLocaleDateString(undefined, { month: "short", day: "numeric", year: "numeric" })
    : "Date unavailable";
}

export function releaseArtistImage(artist: FollowedReleaseArtist) {
  const query = new URLSearchParams({ artist: artist.displayName });
  if (artist.libraryArtistId) {
    query.set("libraryArtistId", artist.libraryArtistId);
    if (artist.libraryImageTag) query.set("tag", artist.libraryImageTag);
  }
  return `/api/admin/stats/art?${query}`;
}

/** The first song of a period, with its plays when it is among the top songs, and the month with the most plays. */
export function yearStory(stats: Pick<ListeningStats, "firstSong" | "topMonth" | "topSongs">, selection: string) {
  const first = stats.firstSong;
  const same = (value: string, other: string) => value.trim().toLowerCase() === other.trim().toLowerCase();
  const plays = first
    ? (stats.topSongs.find(song => same(song.title, first.title) && same(song.artist, first.artist))?.playCount ??
      first.playCount)
    : 0;
  const key = stats.topMonth?.key ?? "";
  const month =
    /^\d{4}-(0[1-9]|1[0-2])$/.test(key) && stats.topMonth!.plays > 0
      ? {
          label: new Date(Number(key.slice(0, 4)), Number(key.slice(5)) - 1, 1).toLocaleDateString(undefined, {
            month: "long",
            year: "numeric",
          }),
          plays: stats.topMonth!.plays,
        }
      : null;
  if (!first && !month) return null;
  const firstLabel = /^\d{4}$/.test(selection)
    ? `Your first song of ${selection}`
    : selection === "all"
      ? "The first song you played"
      : selection === "year"
        ? "Your first song this year"
        : "Your first song in this period";
  return { first: first ? { ...first, playCount: plays } : null, firstLabel, month };
}
