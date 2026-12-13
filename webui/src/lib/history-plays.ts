import type { HistoryPlay, HistoryPlayEdit } from "./api";
import { dayLabel } from "./activity";

export type PlayDraft = { title: string; artist: string; album: string; playedAt: string };
export type PlayDay = { label: string; plays: HistoryPlay[] };

/** Where a play came from, in the words a listener uses. */
export function playSourceLabel(source: string) {
  return ({ protocol: "Played here", import: "Imported", "listenbrainz-api": "Listening app" } as Record<string, string>)[source] ?? "Other";
}

/** Plays arrive newest first; consecutive plays on one local day share a heading. */
export function groupPlaysByDay(plays: readonly HistoryPlay[], now = new Date()): PlayDay[] {
  const days: PlayDay[] = [];
  for (const play of plays) {
    const label = dayLabel(play.playedAt, now);
    const last = days.at(-1);
    if (last?.label === label) last.plays.push(play);
    else days.push({ label, plays: [play] });
  }
  return days;
}

export function playTime(value: string, locale?: string) {
  const date = new Date(value);
  return Number.isNaN(date.getTime()) ? "" : new Intl.DateTimeFormat(locale, { hour: "numeric", minute: "2-digit" }).format(date);
}

const pad = (value: number) => String(value).padStart(2, "0");

/** The value a `datetime-local` field shows for an instant, in the browser's time zone. */
export function toLocalInput(value: string) {
  const date = new Date(value);
  if (Number.isNaN(date.getTime())) return "";
  return `${date.getFullYear()}-${pad(date.getMonth() + 1)}-${pad(date.getDate())}T${pad(date.getHours())}:${pad(date.getMinutes())}`;
}

/** A `datetime-local` value read in the browser's time zone, as an ISO instant; null when it is not a time. */
export function fromLocalInput(value: string) {
  const match = /^(\d{4})-(\d{2})-(\d{2})T(\d{2}):(\d{2})(?::(\d{2}))?$/.exec(value.trim());
  if (!match) return null;
  const [, year, month, day, hour, minute, second] = match.map(Number);
  const date = new Date(year, month - 1, day, hour, minute, second || 0);
  return date.getMonth() === month - 1 && date.getDate() === day ? date.toISOString() : null;
}

export function playDraft(play: HistoryPlay): PlayDraft {
  return { title: play.title ?? "", artist: play.artist ?? "", album: play.album ?? "", playedAt: toLocalInput(play.playedAt) };
}

/**
 * What changed between a play and the edited fields, as the request sends it; fields left alone are left out, so the
 * server keeps them as recorded. An emptied album clears it. Returns an error in words when the edit can't be saved.
 */
export function playEdit(play: HistoryPlay, draft: PlayDraft, now = new Date()): { edit?: HistoryPlayEdit; error?: string } {
  const title = draft.title.trim(), artist = draft.artist.trim(), album = draft.album.trim();
  const edit: HistoryPlayEdit = {};
  if (title !== (play.title ?? "").trim()) {
    if (!title) return { error: "Enter the song's title." };
    edit.title = title;
  }
  if (artist !== (play.artist ?? "").trim()) {
    if (!artist) return { error: "Enter the artist." };
    edit.artist = artist;
  }
  if (album !== (play.album ?? "").trim()) edit.album = album;
  if (draft.playedAt !== toLocalInput(play.playedAt)) {
    const playedAt = fromLocalInput(draft.playedAt);
    if (!playedAt) return { error: "Enter the date and time it was played." };
    if (new Date(playedAt).getTime() > now.getTime() + 5 * 60_000) return { error: "A play can't be in the future." };
    if (new Date(playedAt).getFullYear() < 2000) return { error: "Plays before 2000 can't be saved." };
    edit.playedAt = playedAt;
  }
  return Object.keys(edit).length ? { edit } : {};
}

/**
 * Puts an edited play back in a newest-first list, moving it when its time changed. `cursor` is the time older pages
 * start before; a play moved past it belongs to a page not loaded yet, so it leaves the list.
 */
export function placePlay(plays: readonly HistoryPlay[], edited: HistoryPlay, cursor: string | null) {
  const rest = plays.filter(item => item.id !== edited.id);
  const time = new Date(edited.playedAt).getTime();
  if (cursor && time < new Date(cursor).getTime()) return rest;
  const index = rest.findIndex(item => new Date(item.playedAt).getTime() < time);
  return index < 0 ? [...rest, edited] : [...rest.slice(0, index), edited, ...rest.slice(index)];
}

/** The ListenBrainz-compatible address other apps send plays to, on the address music apps use. */
export function intakeAddress(musicClientUrl: string | null | undefined) {
  return musicClientUrl ? `${musicClientUrl.replace(/\/+$/, "")}/allstarr/listenbrainz` : null;
}
