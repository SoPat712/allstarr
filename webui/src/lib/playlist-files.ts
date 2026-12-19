import type { PlaylistFileMapping, PlaylistFilePreview } from "$lib/api";

type Fact = keyof PlaylistFileMapping;
const facts: Array<{ id: Fact; label: string }> = [
  { id: "title", label: "Title" },
  { id: "artist", label: "Artist" },
  { id: "album", label: "Album" },
  { id: "duration", label: "Length" },
  { id: "isrc", label: "ISRC" },
  { id: "link", label: "Link" },
];

/** A select per fact a table can hold, listing the file's columns and "Not in this file". */
export function playlistFileColumns(preview: Pick<PlaylistFilePreview, "columns" | "mapping">) {
  const options = [
    { value: "", label: "Not in this file" },
    ...preview.columns.map((column, index) => ({ value: String(index), label: column || `Column ${index + 1}` })),
  ];
  return facts.map(fact => {
    const column = preview.mapping?.[fact.id];
    return { ...fact, value: typeof column === "number" ? String(column) : "", options };
  });
}

/** The mapping with one fact moved to another column; a fact with no column is left out. */
export function playlistFileMapping(
  current: PlaylistFileMapping | null,
  fact: Fact,
  value: string,
): PlaylistFileMapping {
  const next: PlaylistFileMapping = {};
  for (const { id } of facts) {
    const column = id === fact ? (value === "" ? null : Number(value)) : current?.[id];
    if (typeof column === "number" && Number.isInteger(column) && column >= 0) next[id] = column;
  }
  return next;
}

export function playlistFileFormatName(format: string) {
  switch (format) {
    case "exportify-csv":
      return "Exportify CSV";
    case "csv":
      return "CSV file";
    case "tsv":
      return "TSV file";
    case "m3u":
      return "M3U playlist";
    case "json":
      return "JSON file";
    default:
      return "text file";
  }
}
