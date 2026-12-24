import { countLabel } from "./count-label";
import { formatSize } from "./format-size";
import type { CoverSuggestion, LyricsSuggestion, SongWithoutLyrics } from "./library-lyrics-and-covers";

export type MissingFilter = "lyrics" | "covers";
/** What this visit is doing with a row, on top of what its suggestion says. */
export type RowWork = "looking" | "saving" | "failed";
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
  if (work === "failed") return { tone: "stop", label: "Not saved", detail: "File unchanged" };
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
  return suggestion.state === "pending"
    ? { tone: "info", label: "No answer yet", detail: "Try again soon" }
    : { tone: "neutral", label: "Nothing found", detail: "" };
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

/** Only a suggestion Allstarr can write can be ticked and approved. */
export const canApprove = (suggestion: LyricsSuggestion | null, work?: RowWork) =>
  suggestion?.state === "found" && suggestion.canSave && Boolean(suggestion.revision) && work !== "saving";

/** Rows worth asking about: nobody asked yet, or not every source had answered. */
export const needsLookup = (suggestion: { state: string } | null) => !suggestion || suggestion.state === "pending";

/** What came of saving one or more songs' lyrics, as one message. */
export function savedMessage(saved: readonly string[], failed: readonly string[], waiting: readonly string[]) {
  const name = (titles: readonly string[]) =>
    titles.length === 1 ? `“${titles[0]}”` : countLabel(titles.length, "song");
  const parts: string[] = [];
  if (saved.length) parts.push(`Saved lyrics for ${name(saved)}.`);
  if (failed.length)
    parts.push(
      `Lyrics for ${name(failed)} couldn't be saved. ${failed.length === 1 ? "The file is" : "The files are"} unchanged.`,
    );
  if (waiting.length) parts.push(`Lyrics for ${name(waiting)} are still waiting to be saved. Refresh in a while.`);
  const kind: "success" | "error" | "info" = failed.length ? "error" : waiting.length ? "info" : "success";
  return { kind, message: parts.join(" ") };
}
