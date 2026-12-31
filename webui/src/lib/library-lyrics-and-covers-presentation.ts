import { countLabel } from "./count-label";
import { formatSize } from "./format-size";
import type { CoverSuggestion, LyricsSuggestion, SongWithoutLyrics } from "./library-lyrics-and-covers";

export type MissingFilter = "lyrics" | "covers";
/** `own`: the song had lyrics by then, so nothing was written. `file-only`: the media server didn't take them.
 *  `unchanged`: not saved, and the file is as it was. `failed`: not saved, and nothing more is known. */
export type SaveOutcome = "saved" | "own" | "file-only" | "read-only" | "unchanged" | "failed";
/** What this visit is doing with a row, or how saving it ended, on top of what its suggestion says. */
export type RowWork = "looking" | "saving" | Exclude<SaveOutcome, "saved" | "own">;
export type RowState = { tone: "ok" | "warn" | "stop" | "neutral" | "info"; label: string; detail: string };

export const songSubtitle = (song: Pick<SongWithoutLyrics, "artist" | "album">) =>
  [song.artist || "Unknown artist", song.album].filter(Boolean).join(" · ");

export function timingLabel(timing: LyricsSuggestion["timing"]) {
  if (timing === "word") return "Word timed";
  return timing === "line" ? "Line timed" : "Not timed";
}

/** Null when nobody has asked for a suggestion yet. */
export function lyricsState(suggestion: LyricsSuggestion | null, work?: RowWork): RowState | null {
  if (work === "saving") return { tone: "info", label: "Saving…", detail: "" };
  if (work === "file-only") return { tone: "warn", label: "In the file only", detail: "Not in your media server" };
  if (work === "read-only") return { tone: "stop", label: "Not saved", detail: "Can't write in its folder" };
  if (work === "unchanged") return { tone: "stop", label: "Not saved", detail: "File unchanged" };
  if (work === "failed") return { tone: "stop", label: "Not saved", detail: "" };
  if (work === "looking") return { tone: "info", label: "Looking…", detail: "" };
  if (suggestion?.state === "found")
    return {
      tone: suggestion.canSave ? "ok" : "warn",
      label: "Found",
      detail: [suggestion.source, suggestion.canSave ? timingLabel(suggestion.timing) : "Can't be saved"]
        .filter(Boolean)
        .join(" · "),
    };
  return notFoundState(suggestion);
}

export function coverState(suggestion: CoverSuggestion | null, work?: RowWork): RowState | null {
  if (work === "looking") return { tone: "info", label: "Looking…", detail: "" };
  if (suggestion?.state === "found")
    return { tone: "ok", label: "Found", detail: [suggestion.source, pixels(suggestion)].filter(Boolean).join(" · ") };
  return notFoundState(suggestion);
}

function notFoundState(suggestion: { state: string } | null): RowState | null {
  if (!suggestion) return null;
  if (suggestion.state === "pending") return { tone: "info", label: "No answer yet", detail: "Try again soon" };
  return { tone: "neutral", label: suggestion.state === "instrumental" ? "Instrumental" : "Nothing found", detail: "" };
}

const pixels = (cover: CoverSuggestion) => (cover.width && cover.height ? `${cover.width} × ${cover.height}` : "");

/** "640 × 640 · 84 KB" */
export const coverSize = (cover: CoverSuggestion) =>
  [pixels(cover), cover.bytes ? formatSize(cover.bytes) : ""].filter(Boolean).join(" · ");

/** The words with each line's time, without the time in front of every single word. */
export const readableLyrics = (lyrics: string) =>
  lyrics
    .replace(/<\d+:\d{2}(?:[.:]\d+)?>/g, "")
    .replace(/[^\S\n]{2,}/g, " ")
    .replace(/[^\S\n]+$/gm, "");

/** What the panel says about a row nothing was found for. */
export function nothingFound(state: string | undefined, song: boolean) {
  if (state === "pending") return { title: "Not every service has answered", description: "Look again in a moment." };
  if (state === "instrumental")
    return {
      title: "This song is an instrumental",
      description: "One of your lyrics sources says it has no words. It leaves this list; a search still finds it.",
    };
  return {
    title: "Nothing found",
    description: song
      ? "None of your lyrics sources has this song. It may be an instrumental."
      : "None of your services has a cover for this album.",
  };
}

/** Only a suggestion Allstarr can write can be ticked and approved. */
export const canApprove = (suggestion: LyricsSuggestion | null, work?: RowWork) =>
  suggestion?.state === "found" && suggestion.canSave && Boolean(suggestion.revision) && work !== "saving";

/** Rows worth asking about: nobody asked yet, or not every source had answered. */
export const needsLookup = (suggestion: { state: string } | null) => !suggestion || suggestion.state === "pending";

/** How a finished save went, from the state of its background work and the reason that gave. */
export function saveOutcome(finished: boolean, code: string | null | undefined): SaveOutcome {
  if (finished) return code === "lyrics_file_has_lyrics" ? "own" : "saved";
  if (code === "lyrics_file_server_unavailable") return "file-only";
  if (code === "lyrics_file_read_only") return "read-only";
  // Only these say for certain that the file wasn't touched.
  return ["lyrics_file_write_failed", "lyrics_file_busy", "lyrics_file_server_away"].includes(code ?? "")
    ? "unchanged"
    : "failed";
}

/** What came of saving one or more songs' lyrics, as one message; `waiting` songs haven't had their turn yet. */
export function savedMessage(songs: readonly { title: string; outcome: SaveOutcome | "waiting" }[]) {
  const parts: string[] = [];
  const say = (outcome: SaveOutcome | "waiting", text: (name: string, one: boolean) => string) => {
    const titles = songs.filter(song => song.outcome === outcome).map(song => song.title);
    const one = titles.length === 1;
    if (titles.length) parts.push(text(one ? `“${titles[0]}”` : countLabel(titles.length, "song"), one));
  };
  say("saved", name => `Saved lyrics for ${name}.`);
  say("own", (name, one) => `${name} ${one ? "has its" : "have their"} own lyrics now, so nothing was saved.`);
  say(
    "file-only",
    (name, one) =>
      `The lyrics for ${name} are in ${one ? "the song's file" : "the songs' files"}, but your media server didn't take them. Approve them again to try once more.`,
  );
  say(
    "read-only",
    (name, one) =>
      `Lyrics for ${name} couldn't be saved. Allstarr isn't allowed to write in ${one ? "the song's folder" : "the songs' folders"}.`,
  );
  say(
    "unchanged",
    (name, one) => `Lyrics for ${name} couldn't be saved. ${one ? "The file is" : "The files are"} unchanged.`,
  );
  say("failed", name => `Lyrics for ${name} couldn't be saved.`);
  say("waiting", name => `Lyrics for ${name} are still waiting to be saved. Refresh in a while.`);
  const kind: "success" | "error" | "info" = songs.some(song => !["saved", "own", "waiting"].includes(song.outcome))
    ? "error"
    : songs.some(song => song.outcome !== "saved")
      ? "info"
      : "success";
  return { kind, message: parts.join(" ") };
}
