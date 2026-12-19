import { ApiError } from "./api";

export type PlaylistExportFormat = "m3u8" | "csv" | "json";

export const playlistExportFormats: ReadonlyArray<{ value: PlaylistExportFormat; label: string; description: string }> =
  [
    {
      value: "m3u8",
      label: "M3U8",
      description: "A playlist file music players open. Songs with a source link point to it.",
    },
    {
      value: "csv",
      label: "CSV",
      description: "A spreadsheet with each song's title, artists, album, ISRC and where it plays from.",
    },
    { value: "json", label: "JSON", description: "The same details for scripts and other apps." },
  ];

/** The file name the download is saved as, cleaned like the server cleans it. */
export function playlistExportFileName(name: string | null | undefined, format: PlaylistExportFormat) {
  const oneLine = (name ?? "")
    .split(/[\r\n\t]+/)
    .filter(Boolean)
    .join(" ")
    .trim();
  const cleaned = Array.from(oneLine, character => (/[\p{L}\p{N} ._-]/u.test(character) ? character : "_"))
    .join("")
    .replace(/^[ .]+|[ .]+$/g, "");
  const base = cleaned ? Array.from(cleaned).slice(0, 100).join("") : "playlist";
  return `${base}.${format}`;
}

/** An export failure in plain words; a playlist that hasn't synced yet has no songs to export. */
export function playlistExportError(cause: unknown) {
  if (cause instanceof ApiError && cause.status === 409)
    return "This playlist hasn't finished its first update, so its songs aren't known yet. Export it once the update finishes.";
  if (cause instanceof ApiError && cause.status === 404) return "This playlist is no longer available.";
  return cause instanceof Error && cause.message ? cause.message : "The playlist couldn't be exported. Try again.";
}

export function saveBlob(blob: Blob, fileName: string) {
  const url = URL.createObjectURL(blob);
  try {
    const link = document.createElement("a");
    link.href = url;
    link.download = fileName;
    document.body.appendChild(link);
    link.click();
    link.remove();
  } finally {
    setTimeout(() => URL.revokeObjectURL(url), 0);
  }
}
