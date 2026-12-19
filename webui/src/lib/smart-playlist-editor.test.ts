import { describe, expect, it } from "vitest";
import {
  cardSummary,
  draftFromCard,
  draftProblem,
  emptyDraft,
  fieldFor,
  inputFromDraft,
  newRow,
  operatorLabel,
  rowProblem,
  rowsFromRules,
  rulesFromRows,
  shareTotal,
  sortOptions,
  starters,
  toggleSource,
  valueKind,
  withOperator,
  type SmartRow,
} from "./smart-playlist-editor";
import type { SmartPlaylistCard, SmartPlaylistFields } from "./smart-playlists";

const text = ["is", "isNot", "contains", "notContains", "startsWith", "endsWith"];
const fields: SmartPlaylistFields = {
  fields: [
    { name: "artist", type: "text", label: "Artist", operators: text, unit: null },
    { name: "genre", type: "tags", label: "Genre", operators: ["is", "isNot", "contains", "notContains"], unit: null },
    { name: "year", type: "number", label: "Year", operators: ["is", "isNot", "gt", "lt", "inTheRange"], unit: null },
    {
      name: "duration",
      type: "number",
      label: "Length",
      operators: ["is", "isNot", "gt", "lt", "inTheRange"],
      unit: "seconds",
    },
    {
      name: "dateAdded",
      type: "date",
      label: "Added",
      operators: ["before", "after", "inTheLast", "notInTheLast", "inTheRange"],
      unit: "days or YYYY-MM-DD",
    },
    {
      name: "playCount",
      type: "number",
      label: "Plays",
      operators: ["is", "isNot", "gt", "lt", "inTheRange"],
      unit: null,
    },
    {
      name: "lastPlayed",
      type: "date",
      label: "Last played",
      operators: ["before", "after", "inTheLast", "notInTheLast", "inTheRange"],
      unit: null,
    },
    { name: "loved", type: "boolean", label: "Hearted", operators: ["is", "isNot"], unit: null },
    { name: "source", type: "text", label: "Source", operators: ["is", "isNot"], unit: null },
  ],
  playlistOperators: ["inPlaylist", "notInPlaylist"],
  sorts: ["artist", "year", "dateAdded", "playCount", "random"],
  maximumLimit: 1000,
  maximumRules: 50,
  recipeSources: ["followed", "similar", "rediscover", "hearted", "top", "unplayed"],
};
const row = (field: string, operator: string, value = "", value2 = ""): SmartRow => ({
  key: field + operator,
  field,
  operator,
  value,
  value2,
});

describe("smart playlist rows", () => {
  it("write each kind of value in the shape the server reads and read it back", () => {
    const rows = [
      row("loved", "is"),
      row("lastPlayed", "notInTheLast", "90"),
      row("year", "inTheRange", "1980", "1989"),
      row("dateAdded", "inTheRange", "2026-01-01", "2026-03-31"),
      row("genre", "contains", " rock "),
      row("playlist", "notInPlaylist", "abc"),
    ];
    const rules = rulesFromRows("all", rows, fields);
    expect(rules).toEqual({
      all: [
        { is: { loved: true } },
        { notInTheLast: { lastPlayed: 90 } },
        { inTheRange: { year: [1980, 1989] } },
        { inTheRange: { dateAdded: ["2026-01-01", "2026-03-31"] } },
        { contains: { genre: "rock" } },
        { notInPlaylist: { id: "abc" } },
      ],
    });
    const back = rowsFromRules(rules, fields)!;
    expect(back.match).toBe("all");
    expect(back.rows.map(({ field, operator, value, value2 }) => [field, operator, value, value2])).toEqual([
      ["loved", "is", "", ""],
      ["lastPlayed", "notInTheLast", "90", ""],
      ["year", "inTheRange", "1980", "1989"],
      ["dateAdded", "inTheRange", "2026-01-01", "2026-03-31"],
      ["genre", "contains", "rock", ""],
      ["playlist", "notInPlaylist", "abc", ""],
    ]);
    expect(rulesFromRows("any", [row("artist", "is", "Burial")], fields)).toEqual({
      any: [{ is: { artist: "Burial" } }],
    });
  });

  it("leave rules with groups inside groups to the JSON editor", () => {
    expect(rowsFromRules({ all: [{ any: [{ is: { artist: "Burial" } }] }] }, fields)).toBeNull();
    expect(rowsFromRules({ all: [{ is: { mood: "calm" } }] }, fields)).toBeNull();
    const card = {
      ...cardFixture(),
      rules: { all: [{ any: [{ is: { artist: "Burial" } }, { is: { artist: "Kode9" } }] }] },
    } as SmartPlaylistCard;
    const draft = draftFromCard(card, fields);
    expect(draft.rows).toEqual([]);
    expect(JSON.parse(draft.json!)).toEqual(card.rules);
    expect(inputFromDraft(draft, fields).rules).toEqual(card.rules);
    expect(draftProblem({ ...draft, json: "{ nope" }, fields)).toBe("The rules aren't valid JSON.");
  });

  it("choose values that suit the field and operator and say what is missing", () => {
    const added = fieldFor("dateAdded", fields)!;
    expect(newRow(added).operator).toBe("before");
    const days = withOperator(newRow(added), added, "inTheLast");
    expect(days.value).toBe("30");
    expect(withOperator(days, added, "notInTheLast").value).toBe("30");
    expect(withOperator(days, added, "after").value).toBe("");
    expect(valueKind(row("loved", "is"), fieldFor("loved", fields))).toBe("none");
    expect(valueKind(row("source", "is"), fieldFor("source", fields))).toBe("source");
    expect(valueKind(row("playlist", "inPlaylist"), fieldFor("playlist", fields))).toBe("playlist");
    expect(rowProblem(row("year", "gt", "x"), fieldFor("year", fields))).toBe("Year needs a number.");
    expect(rowProblem(row("dateAdded", "inTheLast", "0"), added)).toBe("Added needs a number of days.");
    expect(rowProblem(row("dateAdded", "before", "2026-1-1"), added)).toBe("Added needs a date.");
    expect(rowProblem(row("artist", "is", "  "), fieldFor("artist", fields))).toBe("Artist needs a value.");
    expect(rowProblem(row("loved", "isNot"), fieldFor("loved", fields))).toBeNull();
    expect(operatorLabel("isNot", fieldFor("loved", fields))).toBe("no");
    expect(operatorLabel("notInTheLast")).toBe("is not in the last");
  });
});

describe("smart playlist drafts", () => {
  it("need a name, a rule and a sensible limit before saving, but preview without a name", () => {
    const draft = { ...emptyDraft(), rows: [row("loved", "is")] };
    expect(draftProblem(draft, fields)).toBe("Give it a name.");
    expect(draftProblem(draft, fields, false)).toBeNull();
    expect(draftProblem({ ...draft, name: "Hearts", rows: [] }, fields)).toBe("Add at least one rule.");
    expect(draftProblem({ ...draft, name: "Hearts", limit: "5000" }, fields)).toBe(
      "Keep 1 to 1,000 songs, or leave the limit empty.",
    );
    expect(draftProblem({ ...draft, name: "Hearts", limit: "25" }, fields)).toBeNull();
  });

  it("send the definition with the revision it was read at", () => {
    const draft = {
      ...emptyDraft(),
      name: " Hearts ",
      rows: [row("loved", "is")],
      sort: "playCount",
      order: "desc" as const,
      limit: "25",
      inApps: false,
    };
    expect(inputFromDraft(draft, fields, 4)).toEqual({
      name: "Hearts",
      rules: { all: [{ is: { loved: true } }] },
      sort: "playCount",
      order: "desc",
      limit: 25,
      inApps: false,
      expectedRevision: 4,
    });
    expect(inputFromDraft({ ...draft, sort: "", order: "asc", limit: "" }, fields)).toEqual({
      name: "Hearts",
      rules: { all: [{ is: { loved: true } }] },
      sort: null,
      order: null,
      limit: null,
      inApps: false,
    });
  });

  it("make a designed mix from shares that add up to 100", () => {
    let recipe = emptyDraft("recipe").recipe;
    expect(shareTotal(recipe)).toBe(100);
    recipe = toggleSource(recipe, "followed", true);
    expect(recipe.ingredients).toEqual([
      { source: "followed", share: 34 },
      { source: "rediscover", share: 33 },
      { source: "hearted", share: 33 },
    ]);
    recipe = toggleSource(recipe, "rediscover", false);
    expect(recipe.ingredients).toEqual([
      { source: "followed", share: 50 },
      { source: "hearted", share: 50 },
    ]);
    const draft = {
      ...emptyDraft("recipe"),
      name: "Friday mix",
      recipe: {
        ...recipe,
        ingredients: [
          { source: "followed" as const, share: 60 },
          { source: "hearted" as const, share: 30 },
        ],
      },
    };
    expect(draftProblem(draft, fields)).toBe("The shares add up to 90%. Make them add up to 100%.");
    const ready = { ...draft, recipe: { ...recipe, weekday: 5, hour: 7 }, rows: [row("year", "gt", "2015")] };
    expect(draftProblem(ready, fields)).toBeNull();
    const input = inputFromDraft(ready, fields);
    expect(input.recipe).toEqual({
      size: 30,
      ingredients: [
        { source: "followed", share: 50 },
        { source: "hearted", share: 50 },
      ],
      hour: 7,
      weekday: 5,
      broaden: true,
    });
    expect(input.limit).toBeNull();
    expect(inputFromDraft({ ...ready, rows: [] }, fields).rules).toBeNull();
  });

  it("open a saved designed mix held in reactive state without sharing its recipe", () => {
    const recipe = {
      size: 20,
      ingredients: [{ source: "followed" as const, share: 100 }],
      hour: 7,
      weekday: 5,
      broaden: false,
    };
    const card = new Proxy(
      { ...cardFixture(), kind: "recipe" as const, rules: null, recipe: new Proxy(recipe, {}) },
      {},
    );
    const draft = draftFromCard(card, fields);
    expect(draft.recipe).toEqual(recipe);
    draft.recipe.ingredients[0].share = 50;
    expect(recipe.ingredients[0].share).toBe(100);
    expect(draft.rows).toEqual([]);
  });

  it("start from ready-made rules that pass their own checks", () => {
    for (const starter of starters) {
      const draft = starter.draft(fields);
      expect(draftProblem(draft, fields)).toBeNull();
      expect(draft.name).toBe(starter.name);
    }
    expect(inputFromDraft(starters[0].draft(fields), fields).rules).toEqual({
      all: [{ is: { loved: true } }, { notInTheLast: { lastPlayed: 90 } }],
    });
  });

  it("offer readable sorts and keep one written elsewhere", () => {
    expect(sortOptions(fields).map(option => option.label)).toEqual([
      "Artist, album, title",
      "Artist",
      "Year",
      "Added",
      "Plays",
      "Shuffled (changes daily)",
    ]);
    expect(sortOptions(fields, "-year,title").at(-1)).toEqual({ value: "-year,title", label: "-year,title" });
  });

  it("summarise a card in one line", () => {
    const card = cardFixture();
    expect(cardSummary(card, () => "2 hours ago")).toBe("25 songs · 140 match · updated 2 hours ago");
    expect(cardSummary({ ...card, matched: 25, updatedAt: null }, () => "")).toBe("25 songs · not worked out yet");
  });
});

function cardFixture(): SmartPlaylistCard {
  return {
    id: "a0000000-0000-4000-8000-000000000001",
    kind: "rules",
    name: "Hearts",
    description: "Hearted",
    rules: { all: [{ is: { loved: true } }] },
    recipe: null,
    sort: null,
    order: null,
    limit: 25,
    inApps: true,
    timeZoneId: "UTC",
    revision: 2,
    songCount: 25,
    matched: 140,
    shortfall: null,
    updatedAt: "2026-12-13T10:00:00Z",
    definitionUpdatedAt: "2026-12-13T10:00:00Z",
    playlistId: "allstarr-vpl-x",
    coverArtwork: [],
  };
}
