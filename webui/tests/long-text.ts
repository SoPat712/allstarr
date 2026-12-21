import type { Page, Route } from "@playwright/test";

/**
 * Long-text fixtures: the shared mock data with names, titles and messages stretched the way translations and real
 * libraries stretch them (pseudo-localization). Every stretched string gains accents and about 60% more length, and
 * one in four also gains a long word with no break in it, like a pasted address or a compound name.
 *
 * Only display text changes. Ids, codes, states, dates, addresses and option values stay as they are, so the pages
 * behave exactly as with the normal mocks.
 */

// Keys whose string values are shown to people as names, titles or messages.
const displayKeys = new Set([
  "accessLabel",
  "accountLabel",
  "album",
  "albumArtist",
  "artist",
  "artistName",
  "backendPlaylistName",
  "client",
  "connectedAccountName",
  "creatorDisplayName",
  "description",
  "detail",
  "device",
  "deviceName",
  "displayName",
  "error",
  "explanation",
  "helpText",
  "label",
  "message",
  "name",
  "owner",
  "ownerDisplayName",
  "ownerName",
  "playlist",
  "playlistName",
  "providerAccountName",
  "providerName",
  "reason",
  "sourceDisplayName",
  "sourcePlaylistName",
  "subtitle",
  "summary",
  "targetPlaylistName",
  "text",
  "title",
  "track",
  "trackTitle",
  "userName",
]);
// Keys whose values are lists of display strings.
const displayLists = new Set(["artists", "genres"]);

const accents: Record<string, string> = {
  a: "á",
  c: "ç",
  e: "é",
  i: "í",
  n: "ñ",
  o: "ö",
  s: "š",
  u: "ü",
  y: "ý",
  A: "Å",
  C: "Ç",
  E: "É",
  I: "Î",
  N: "Ñ",
  O: "Ø",
  S: "Š",
  U: "Ü",
};
const filler = ["lóñg", "wörðš", "fór", "tráñšláţíöñ", "ţéšţ", "ëxţrá", "ţéxţ"];
export const unbroken = "ŜüþërçåłïƒŕåĝïłïšţïçÉxþïåłïðöçïöüšRémášţéréð";

function hash(value: string) {
  let result = 0;
  for (const character of value) result = (result * 31 + character.codePointAt(0)!) >>> 0;
  return result;
}

/** One string, stretched by about 60%, with a long unbroken word in one of four. */
export function stretchString(value: string) {
  if (!value.trim() || /^(https?:|\/|#)/.test(value)) return value;
  const accented = value.replace(/[a-zA-Z]/g, letter => accents[letter] ?? letter);
  const seed = hash(value);
  const words: string[] = [];
  for (let length = 0, index = seed; length < Math.ceil(value.length * 0.6); index++) {
    const word = filler[index % filler.length];
    words.push(word);
    length += word.length + 1;
  }
  if (seed % 4 === 0) words.push(unbroken);
  return `${accented} ${words.join(" ")}`;
}

/** A copy of a mock response with its display strings stretched. */
export function stretchText<T>(value: T, key = ""): T {
  if (typeof value === "string")
    return (displayKeys.has(key) || displayLists.has(key) ? stretchString(value) : value) as T;
  if (Array.isArray(value)) return value.map(item => stretchText(item, displayLists.has(key) ? key : "")) as T;
  if (value && typeof value === "object")
    return Object.fromEntries(Object.entries(value).map(([name, item]) => [name, stretchText(item, name)])) as T;
  return value;
}

type Fulfill = NonNullable<Parameters<Route["fulfill"]>[0]>;

function stretchFulfill(options: Fulfill, url: string): Fulfill {
  if (!new URL(url).pathname.startsWith("/api/")) return options;
  if (options.json !== undefined) return { ...options, json: stretchText(options.json) };
  if (typeof options.body !== "string" || !/json/.test(options.contentType ?? "application/json")) return options;
  try {
    return { ...options, body: JSON.stringify(stretchText(JSON.parse(options.body))) };
  } catch {
    return options;
  }
}

/**
 * Stretches the display text of every API answer the page's mocks give from now on, whichever fixture sends it
 * (`mockApi`, `panelFixture`, a spec's own route). Call it before installing the mocks.
 */
export function stretchFixtures(page: Page) {
  const route = page.route.bind(page);
  page.route = ((url, handler, options) =>
    route(
      url,
      (original, request) =>
        handler(
          new Proxy(original, {
            get(target, property) {
              if (property === "fulfill")
                return (options: Fulfill = {}) => target.fulfill(stretchFulfill(options, target.request().url()));
              const value = Reflect.get(target, property);
              return typeof value === "function" ? value.bind(target) : value;
            },
          }),
          request,
        ),
      options,
    )) as Page["route"];
}
