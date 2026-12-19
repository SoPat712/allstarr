import { countLabel } from "./count-label";
import type {
  MixRecipe,
  MixRecipeSource,
  SmartCriteria,
  SmartGroup,
  SmartPlaylistCard,
  SmartPlaylistField,
  SmartPlaylistFields,
  SmartPlaylistInput,
  SmartRuleValue,
} from "./smart-playlists";

/** One line of the editor: a field, how it is tested and the value, with a second value for ranges. */
export type SmartRow = { key: string; field: string; operator: string; value: string; value2: string };

export type SmartDraft = {
  kind: "rules" | "recipe";
  name: string;
  match: "all" | "any";
  rows: SmartRow[];
  // Rules the row editor can't show (groups inside groups), kept as JSON text.
  json: string | null;
  sort: string;
  order: "asc" | "desc";
  limit: string;
  inApps: boolean;
  recipe: MixRecipe;
};

export const playlistField: SmartPlaylistField = {
  name: "playlist",
  type: "text",
  label: "Playlist",
  operators: ["inPlaylist", "notInPlaylist"],
  unit: null,
};

const operatorLabels: Record<string, string> = {
  is: "is",
  isNot: "is not",
  contains: "contains",
  notContains: "doesn't contain",
  startsWith: "starts with",
  endsWith: "ends with",
  gt: "is over",
  lt: "is under",
  inTheRange: "is between",
  before: "is before",
  after: "is after",
  inTheLast: "is in the last",
  notInTheLast: "is not in the last",
  inPlaylist: "includes the song",
  notInPlaylist: "doesn't include the song",
};

export function operatorLabel(operator: string, field?: SmartPlaylistField) {
  if (field?.type === "boolean") return operator === "is" ? "yes" : "no";
  return operatorLabels[operator] ?? operator;
}

export const sourceLabels: Record<MixRecipeSource, { label: string; detail: string }> = {
  followed: {
    label: "Artists you follow",
    detail: "Their songs from your library and their top songs on your services.",
  },
  similar: { label: "Similar artists", detail: "Artists like the ones you follow." },
  rediscover: { label: "Rediscoveries", detail: "Songs you played often and haven't played for months." },
  hearted: { label: "Hearted songs", detail: "Songs you hearted." },
  top: { label: "Most played lately", detail: "Your most played songs of the last month." },
  unplayed: { label: "Not played yet", detail: "Library songs you've never played." },
};

export const weekdays = ["Sunday", "Monday", "Tuesday", "Wednesday", "Thursday", "Friday", "Saturday"];

export function hourLabel(hour: number) {
  return new Date(2026, 0, 1, hour).toLocaleTimeString(undefined, { hour: "numeric" });
}

let next = 0;
const rowKey = () => `row-${++next}`;

export function fieldFor(name: string, fields: SmartPlaylistFields | null): SmartPlaylistField | undefined {
  if (name === playlistField.name) return playlistField;
  return fields?.fields.find(field => field.name === name);
}

/** A new row for a field, with the first operator that suits it and an empty or sensible value. */
export function newRow(field: SmartPlaylistField, previous?: SmartRow): SmartRow {
  const operator = previous && field.operators.includes(previous.operator) ? previous.operator : field.operators[0];
  return {
    key: previous?.key ?? rowKey(),
    field: field.name,
    operator,
    value: defaultValue(field, operator),
    value2: "",
  };
}

function defaultValue(field: SmartPlaylistField, operator: string) {
  if (field.type === "boolean") return "";
  if (field.type === "date" && (operator === "inTheLast" || operator === "notInTheLast")) return "30";
  return "";
}

/** Changes a row's operator, clearing a value that no longer fits it (a date where days are now asked for). */
export function withOperator(row: SmartRow, field: SmartPlaylistField, operator: string): SmartRow {
  const kind = (op: string) =>
    field.type === "date"
      ? op === "inTheLast" || op === "notInTheLast"
        ? "days"
        : op === "inTheRange"
          ? "range"
          : "date"
      : op === "inTheRange"
        ? "range"
        : "single";
  if (kind(operator) === kind(row.operator)) return { ...row, operator };
  return { ...row, operator, value: defaultValue(field, operator), value2: "" };
}

/** What the value of a row looks like on screen: a text box, a number, a date, two of them, or nothing. */
export function valueKind(
  row: SmartRow,
  field: SmartPlaylistField | undefined,
): "none" | "text" | "number" | "days" | "date" | "number-range" | "date-range" | "playlist" | "source" {
  if (!field || field.type === "boolean") return "none";
  if (field.name === playlistField.name) return "playlist";
  if (field.name === "source") return "source";
  if (field.type === "number") return row.operator === "inTheRange" ? "number-range" : "number";
  if (field.type === "date")
    return row.operator === "inTheLast" || row.operator === "notInTheLast"
      ? "days"
      : row.operator === "inTheRange"
        ? "date-range"
        : "date";
  return "text";
}

/** Why a row can't be saved yet, in words, or null when it is complete. */
export function rowProblem(row: SmartRow, field: SmartPlaylistField | undefined): string | null {
  const kind = valueKind(row, field);
  const label = field?.label ?? "This rule";
  const number = (value: string) => value.trim() !== "" && Number.isFinite(Number(value));
  const date = (value: string) => /^\d{4}-\d{2}-\d{2}$/.test(value);
  switch (kind) {
    case "none":
      return null;
    case "text":
    case "source":
      return row.value.trim() ? null : `${label} needs a value.`;
    case "playlist":
      return row.value ? null : "Choose a playlist.";
    case "number":
      return number(row.value) ? null : `${label} needs a number.`;
    case "number-range":
      return number(row.value) && number(row.value2) ? null : `${label} needs two numbers.`;
    case "days":
      return /^\d+$/.test(row.value.trim()) && Number(row.value) >= 1 ? null : `${label} needs a number of days.`;
    case "date":
      return date(row.value) ? null : `${label} needs a date.`;
    case "date-range":
      return date(row.value) && date(row.value2) ? null : `${label} needs two dates.`;
  }
}

function rowValue(row: SmartRow, field: SmartPlaylistField): SmartRuleValue {
  switch (valueKind(row, field)) {
    case "none":
      return true;
    case "number":
    case "days":
      return Number(row.value);
    case "number-range":
      return [Number(row.value), Number(row.value2)];
    case "date-range":
      return [row.value, row.value2];
    default:
      return row.value.trim();
  }
}

/** The rows written as rules in the nsp shape the server reads. */
export function rulesFromRows(match: "all" | "any", rows: SmartRow[], fields: SmartPlaylistFields | null): SmartGroup {
  const items: SmartCriteria[] = rows.flatMap(row => {
    const field = fieldFor(row.field, fields);
    if (!field) return [];
    const value = rowValue(row, field);
    return [{ [row.operator]: { [field.name === playlistField.name ? "id" : field.name]: value } }];
  });
  return match === "all" ? { all: items } : { any: items };
}

/** Saved rules as rows, or null when they hold groups inside groups, which only the JSON editor shows. */
export function rowsFromRules(
  rules: SmartGroup | null | undefined,
  fields: SmartPlaylistFields | null,
): { match: "all" | "any"; rows: SmartRow[] } | null {
  if (!rules) return { match: "all", rows: [] };
  const match = "any" in rules ? "any" : "all";
  const items = ("any" in rules ? rules.any : rules.all) ?? [];
  const rows: SmartRow[] = [];
  for (const item of items) {
    const [operator] = Object.keys(item);
    if (operator === "all" || operator === "any") return null;
    const body = (item as Record<string, Record<string, SmartRuleValue>>)[operator];
    const [name] = Object.keys(body ?? {});
    if (!name) return null;
    const value = body[name];
    const fieldName = name === "id" ? playlistField.name : name;
    const field = fieldFor(fieldName, fields);
    if (!field) return null;
    const [first, second] = Array.isArray(value) ? value : [value, ""];
    rows.push({
      key: rowKey(),
      field: field.name,
      operator,
      value: field.type === "boolean" ? "" : String(first),
      value2: String(second ?? ""),
    });
  }
  return { match, rows };
}

export const defaultRecipe = (): MixRecipe => ({
  size: 30,
  ingredients: [
    { source: "hearted", share: 50 },
    { source: "rediscover", share: 50 },
  ],
  hour: 6,
  weekday: null,
  broaden: true,
});

export function emptyDraft(kind: "rules" | "recipe" = "rules"): SmartDraft {
  return {
    kind,
    name: "",
    match: "all",
    rows: [],
    json: null,
    sort: "",
    order: "asc",
    limit: "",
    inApps: true,
    recipe: defaultRecipe(),
  };
}

/** Ready-made starts for a new smart playlist. */
export const starters: {
  id: string;
  name: string;
  description: string;
  draft: (fields: SmartPlaylistFields | null) => SmartDraft;
}[] = [
  {
    id: "forgotten-hearts",
    name: "Forgotten hearts",
    description: "Hearted songs you haven't played in 90 days",
    draft: fields => ({
      ...emptyDraft(),
      name: "Forgotten hearts",
      rows: [row(fields, "loved", "is"), row(fields, "lastPlayed", "notInTheLast", "90")],
      sort: "random",
      limit: "100",
    }),
  },
  {
    id: "recently-added",
    name: "Recently added",
    description: "Songs added to your library in the last 30 days",
    draft: fields => ({
      ...emptyDraft(),
      name: "Recently added",
      rows: [row(fields, "dateAdded", "inTheLast", "30"), row(fields, "source", "is", "library")],
      sort: "dateAdded",
      order: "desc",
    }),
  },
  {
    id: "most-played",
    name: "Most played",
    description: "Your 50 most played songs",
    draft: fields => ({
      ...emptyDraft(),
      name: "Most played",
      rows: [row(fields, "playCount", "gt", "0")],
      sort: "playCount",
      order: "desc",
      limit: "50",
    }),
  },
];

function row(fields: SmartPlaylistFields | null, name: string, operator: string, value = ""): SmartRow {
  const field = fieldFor(name, fields) ?? { name, type: "text", label: name, operators: [operator], unit: null };
  return { ...newRow(field), operator, value };
}

export function draftFromCard(card: SmartPlaylistCard, fields: SmartPlaylistFields | null): SmartDraft {
  const rows = rowsFromRules(card.rules, fields);
  return {
    kind: card.kind,
    name: card.name,
    match: rows?.match ?? "all",
    rows: rows?.rows ?? [],
    json: rows ? null : JSON.stringify(card.rules, null, 2),
    sort: card.sort ?? "",
    order: card.order ?? "asc",
    limit: card.limit == null ? "" : String(card.limit),
    inApps: card.inApps,
    // A plain copy: the card may be reactive state, which structuredClone refuses.
    recipe: card.recipe
      ? { ...card.recipe, ingredients: card.recipe.ingredients.map(item => ({ ...item })) }
      : defaultRecipe(),
  };
}

/** Why the draft can't be saved or previewed yet, or null. */
export function draftProblem(draft: SmartDraft, fields: SmartPlaylistFields | null, forSave = true): string | null {
  if (forSave && !draft.name.trim()) return "Give it a name.";
  if (draft.json !== null) {
    try {
      JSON.parse(draft.json);
    } catch {
      return "The rules aren't valid JSON.";
    }
  } else {
    if (draft.kind === "rules" && draft.rows.length === 0) return "Add at least one rule.";
    for (const row of draft.rows) {
      const problem = rowProblem(row, fieldFor(row.field, fields));
      if (problem) return problem;
    }
  }
  if (
    draft.limit.trim() &&
    !(
      /^\d+$/.test(draft.limit.trim()) &&
      Number(draft.limit) >= 1 &&
      Number(draft.limit) <= (fields?.maximumLimit ?? 1000)
    )
  )
    return `Keep 1 to ${(fields?.maximumLimit ?? 1000).toLocaleString()} songs, or leave the limit empty.`;
  if (draft.kind === "recipe") {
    if (!draft.recipe.ingredients.length) return "Choose at least one source.";
    if (shareTotal(draft.recipe) !== 100)
      return `The shares add up to ${shareTotal(draft.recipe)}%. Make them add up to 100%.`;
    if (draft.recipe.size < 10 || draft.recipe.size > 100) return "A designed mix holds 10 to 100 songs.";
  }
  return null;
}

export const shareTotal = (recipe: MixRecipe) =>
  recipe.ingredients.reduce((sum, item) => sum + (Number(item.share) || 0), 0);

/** The draft as the request the server takes. */
export function inputFromDraft(
  draft: SmartDraft,
  fields: SmartPlaylistFields | null,
  expectedRevision?: number,
): SmartPlaylistInput {
  const rules =
    draft.json !== null
      ? (JSON.parse(draft.json) as SmartGroup)
      : draft.rows.length
        ? rulesFromRows(draft.match, draft.rows, fields)
        : null;
  return {
    name: draft.name.trim(),
    rules,
    sort: draft.sort || null,
    order: draft.order === "desc" ? "desc" : null,
    limit: draft.kind === "rules" && draft.limit.trim() ? Number(draft.limit) : null,
    inApps: draft.inApps,
    ...(draft.kind === "recipe"
      ? {
          recipe: {
            ...draft.recipe,
            ingredients: draft.recipe.ingredients.map(item => ({ source: item.source, share: Number(item.share) })),
          },
        }
      : {}),
    ...(expectedRevision != null ? { expectedRevision } : {}),
  };
}

/** Turns a source on or off in a recipe, sharing out the percentages evenly again. */
export function toggleSource(recipe: MixRecipe, source: MixRecipeSource, on: boolean): MixRecipe {
  const order = Object.keys(sourceLabels) as MixRecipeSource[];
  const chosen = on
    ? order.filter(item => item === source || recipe.ingredients.some(ingredient => ingredient.source === item))
    : recipe.ingredients.map(item => item.source).filter(item => item !== source);
  const even = chosen.length ? Math.floor(100 / chosen.length) : 0;
  return {
    ...recipe,
    ingredients: chosen.map((item, index) => ({
      source: item,
      share: even + (index < 100 - even * chosen.length ? 1 : 0),
    })),
  };
}

/** A card's line under its name: how many songs, how many matched beyond the limit, when it was worked out. */
export function cardSummary(card: SmartPlaylistCard, relative: (value: string) => string) {
  const parts = [countLabel(card.songCount, "song")];
  if (card.kind === "rules" && card.matched > card.songCount) parts.push(`${card.matched.toLocaleString()} match`);
  parts.push(card.updatedAt ? `updated ${relative(card.updatedAt)}` : "not worked out yet");
  return parts.join(" · ");
}

/** The sort choices with readable names; a leading "-" is the same field from the highest down. */
export function sortOptions(fields: SmartPlaylistFields | null, current = "") {
  const label = (name: string) =>
    name === "random" ? "Shuffled (changes daily)" : (fieldFor(name, fields)?.label ?? name);
  const options = [
    { value: "", label: "Artist, album, title" },
    ...(fields?.sorts ?? []).map(name => ({ value: name, label: label(name) })),
  ];
  // A sort written elsewhere, such as "-year,title", stays choosable as written.
  return current && !options.some(option => option.value === current)
    ? [...options, { value: current, label: current }]
    : options;
}
