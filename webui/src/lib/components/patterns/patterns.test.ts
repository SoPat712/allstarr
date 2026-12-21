import { afterEach, describe, expect, it, vi } from "vitest";
import { render } from "svelte/server";
import { createRawSnippet } from "svelte";
import RefreshButton from "../RefreshButton.svelte";
import SearchField from "../SearchField.svelte";
import AdvancedFold from "./AdvancedFold.svelte";
import PageStatus from "./PageStatus.svelte";
import FilterSegments from "./FilterSegments.svelte";
import ItemRow from "./ItemRow.svelte";
import GroupedRow from "./GroupedRow.svelte";
import RowsSkeleton from "./RowsSkeleton.svelte";
import ErrorState from "./ErrorState.svelte";
import SplitButton from "./SplitButton.svelte";
import AppMark from "./AppMark.svelte";
import Facts from "./Facts.svelte";
import Fact from "./Fact.svelte";
import CopyButton from "./CopyButton.svelte";

describe("shared pattern accessibility", () => {
  it("shows plain status text with a strong total and separate legend markers", () => {
    const html = render(PageStatus, {
      props: {
        items: [{ label: "6 songs" }, { label: "2 need a look", tone: "warn" }],
        segments: [
          { label: "Matched", value: 4, tone: "good" },
          { label: "Unsure", value: 2, tone: "warn" },
        ],
      },
    }).body;
    expect(html).toMatch(/<strong[^>]*>6 songs<\/strong>/);
    expect(html).not.toContain("status-dot");
    expect(html).toContain("legend-swatch");
    expect(html).toContain('data-tone="warn"');
  });
  it("keeps every count in the status legend, including zero segments", () => {
    const html = render(PageStatus, {
      props: {
        items: [{ label: "6 songs" }],
        segments: [
          { label: "Matched", value: 6, tone: "good" },
          { label: "Waiting", value: 0, tone: "warn" },
        ],
      },
    }).body;
    expect(html).toContain('aria-label="Matched: 6, Waiting: 0"');
    expect(html).toContain('aria-label="Status breakdown"');
    expect(html).toContain("Waiting");
    expect(html).toMatch(/legend-count[^>]*>0</);
    expect(html).toContain('data-tone="neutral"');
  });
  it("offers zero counts as clickable radio options with one tab stop", () => {
    const html = render(FilterSegments, {
      props: {
        options: [
          { id: "all", label: "All", count: 3 },
          { id: "waiting", label: "Waiting", count: 0 },
        ],
        value: "all",
      },
    }).body;
    expect(html.match(/role="radio"/g)).toHaveLength(2);
    expect(html.match(/tabindex="0"/g)).toHaveLength(1);
    expect(html).toContain('aria-checked="true"');
    expect(html).not.toContain("disabled");
  });
  it("formats large filter counts as localized badge text", () => {
    const html = render(FilterSegments, {
      props: { options: [{ id: "all", label: "All", count: 4999 }], value: "all" },
    }).body;
    expect(html).toContain(new Intl.NumberFormat().format(4999));
    expect(html).toMatch(/class="segment-count/);
  });
  it("provides a single named row opener and reflects selection", () => {
    const html = render(ItemRow, {
      props: { title: "Song", subtitle: "Artist", selected: true, attention: true, onclick: () => {} },
    }).body;
    expect(html.match(/<button/g)).toHaveLength(1);
    expect(html).toContain('aria-pressed="true"');
    expect(html).toContain("aria-labelledby=");
    expect(html).toContain("needs-review");
    expect(html).not.toMatch(/class="[^"]*\battention\b/);
    const link = render(ItemRow, { props: { title: "Song", href: "#/song" } }).body;
    expect(link).toContain('href="#/song"');
    expect(link).not.toContain("<button");
  });
  it("allows a descriptive opener name without repeating the visible title", () => {
    const html = render(ItemRow, {
      props: { title: "Song", actionLabel: "Open match for Song", onclick: () => {} },
    }).body;
    expect(html).toContain('aria-label="Open match for Song"');
    expect(html).not.toContain("aria-labelledby=");
    expect(html.match(/>Song</g)).toHaveLength(1);
  });
  it("exposes the group's expanded state and hides only collapsed members", () => {
    const collapsed = render(GroupedRow, { props: { count: 4, summary: "Similar songs" } }).body;
    const expanded = render(GroupedRow, { props: { count: 4, summary: "Similar songs", expanded: true } }).body;
    expect(collapsed).toContain('aria-expanded="false"');
    expect(collapsed).toMatch(/class="group-members[^>]* hidden/);
    expect(expanded).toContain('aria-expanded="true"');
    expect(expanded).not.toMatch(/class="group-members[^>]* hidden/);
  });
  it("keeps the problem reason and action visible when members are collapsed", () => {
    const html = render(GroupedRow, {
      props: {
        count: 6,
        summary: "Listens waiting",
        reason: "The destination needs confirming",
        tone: "warn",
        action: createRawSnippet(() => ({ render: () => '<button type="button">Confirm destination</button>' })),
      },
    }).body;
    expect(html).toContain('data-tone="warn"');
    expect(html).toContain("group-icon");
    expect(html).toContain("The destination needs confirming");
    expect(html.indexOf("Confirm destination")).toBeLessThan(html.indexOf('class="group-members'));
    expect(html).toContain('aria-expanded="false"');
  });
  it("uses a native fold whose label says what it holds", () => {
    const html = render(AdvancedFold, { props: { description: "folder and manual copies" } }).body;
    expect(html).toMatch(/<details class="settings-fold(?:\s|")/);
    expect(html.replaceAll(/<!--.*?-->/g, "")).toContain("Advanced: folder and manual copies");
    expect(html).not.toContain('class="sr-only"');
    expect(html).not.toContain(" open");
  });
  it("preserves a specific fold label when the content needs one", () => {
    const html = render(AdvancedFold, { props: { label: "Exact quality asked from each service" } }).body;
    expect(html).toContain("Exact quality asked from each service");
    expect(html).not.toContain("Advanced");
    expect(html).not.toContain(" open");
  });
  it("renders refresh as a named icon with a tooltip and no visible label", () => {
    const html = render(RefreshButton, { props: { label: "Refresh songs", onrefresh: () => {} } }).body;
    expect(html).toContain('aria-label="Refresh songs"');
    expect(html).toContain('title="Refresh songs"');
    expect(html).toContain('data-variant="text"');
    expect(html).toContain('data-size="icon"');
    expect(html).not.toContain("<span>Refresh songs</span>");
  });
  it("keeps the search label associated with its search input", () => {
    const html = render(SearchField, {
      props: { value: "", label: "Find songs", placeholder: "Search songs", hiddenLabel: true },
    }).body;
    expect(html).toContain('type="search"');
    expect(html).toContain("Find songs");
    expect(html).toContain("sr-only");
  });
  it("bounds invalid skeleton counts and announces busy content once", () => {
    const html = render(RowsSkeleton, { props: { count: 2.8 } }).body;
    expect(html.match(/class="skeleton-row /g)).toHaveLength(2);
    expect(html).toContain('aria-busy="true"');
    expect(render(RowsSkeleton, { props: { count: -1 } }).body).not.toContain('class="skeleton-row ');
  });
  it("keeps page-specific loading and error names", () => {
    const loading = render(RowsSkeleton, { props: { label: "Loading jobs" } }).body;
    expect(loading).toContain('role="status" aria-busy="true" aria-label="Loading jobs"');
    expect(loading).toContain("Loading jobs…");
    expect(loading).not.toContain("Loading items");
    expect(render(RowsSkeleton).body).toContain('aria-label="Loading items"');
    const error = render(ErrorState, { props: { title: "Please try again.", label: "Jobs unavailable" } }).body;
    expect(error).toContain('role="alert" aria-label="Jobs unavailable"');
    expect(error).toContain("Please try again.");
  });
  it("provides retry only when it can run and names the selected split action scope", () => {
    expect(render(ErrorState, { props: { title: "Matches could not load", onretry: async () => {} } }).body).toContain(
      "Try again",
    );
    expect(render(ErrorState, { props: { title: "Matches could not load" } }).body).not.toContain("Try again");
  });
  it("replaces a raw developer error with a plain message and keeps it in Details for administrators", () => {
    const detail = "Cannot read properties of undefined (reading 'values')";
    const listener = render(ErrorState, { props: { title: "Library settings could not be loaded", detail } }).body;
    expect(listener).toContain("Something went wrong. Try again in a moment.");
    expect(listener).not.toContain("Cannot read properties");
    expect(listener).toContain("Try again");
    const admin = render(ErrorState, {
      props: { title: "Library settings could not be loaded", detail, administrator: true },
    }).body;
    expect(admin).toContain(">Details</summary>");
    expect(admin).toContain("Cannot read properties");
    const plain = render(ErrorState, {
      props: { title: "Last backup failed", detail: "The backup folder is not writable." },
    }).body;
    expect(plain).toContain("The backup folder is not writable.");
    expect(plain).not.toContain("Details");
  });
  it("names the selected split action scope", () => {
    const html = render(SplitButton, {
      props: { label: "Use version", value: "personal", options: [{ id: "personal", label: "For me" }] },
    }).body;
    expect(html).toContain("Use version: For me; choose scope");
  });
});

describe("app mark", () => {
  afterEach(() => vi.unstubAllGlobals());

  it("shows the record as a decorative image at the asked size", () => {
    const html = render(AppMark, { props: { size: 32 } }).body;
    expect(html).toContain('src="/images/providers/brands/allstarr/color.svg"');
    expect(html).toContain('width="32"');
    expect(html).toContain('alt=""');
  });

  it("loads the record under the dashboard's base path", () => {
    vi.stubGlobal("document", {
      querySelector: vi.fn().mockReturnValue({ getAttribute: vi.fn().mockReturnValue("/admin") }),
    });
    const html = render(AppMark, {}).body;
    expect(html).toContain('src="/admin/images/providers/brands/allstarr/color.svg"');
  });
});

describe("facts", () => {
  const text = (html: string) => html.replaceAll(/<!--.*?-->/g, "");

  it("lists each label with its value and leaves out facts with no value", () => {
    const html = text(
      render(Facts, {
        props: {
          label: "Song facts",
          items: [
            { label: "Quality", value: "FLAC" },
            { label: "Album", value: null },
            { label: "Plays", value: 0 },
          ],
        },
      }).body,
    );
    expect(html).toMatch(/<dl class="facts[^"]*"[^>]*data-layout="grid"/);
    expect(html).toContain('aria-label="Song facts"');
    expect(html.match(/<div class="fact[^"]*">/g)).toHaveLength(2);
    expect(html).toMatch(/<dt>\s*Quality\s*<\/dt>\s*<dd>\s*FLAC\s*<\/dd>/);
    expect(html).toMatch(/<dt>\s*Plays\s*<\/dt>\s*<dd>\s*0\s*<\/dd>/);
    expect(html).not.toContain("Album");
  });
  it("names the layout and density for the shared styles", () => {
    const inline = render(Facts, { props: { layout: "inline", items: [{ label: "Size", value: "1 MB" }] } }).body;
    expect(inline).toContain('data-layout="inline"');
    expect(inline).not.toContain("data-dense");
    const tiles = render(Facts, { props: { layout: "tiles", dense: true, tile: "10rem", items: [] } }).body;
    expect(tiles).toContain('data-layout="tiles"');
    expect(tiles).toContain('data-dense=""');
    expect(tiles).toContain("--fact-tile: 10rem");
  });
  it("marks identifiers as code and keeps a page's class", () => {
    const html = render(Facts, {
      props: { class: "source-facts", items: [{ label: "Path", value: "/music/a.flac", code: true }] },
    }).body;
    expect(html).toMatch(/class="facts source-facts/);
    expect(html).toContain('<dd data-code="">');
  });
  it("renders a value with markup and a label with markup", () => {
    const html = text(
      render(Fact, {
        props: {
          label: "Saved",
          children: createRawSnippet(() => ({ render: () => '<time datetime="2026-01-01">Jan 1</time>' })),
        },
      }).body,
    );
    expect(html).toMatch(/<dt>\s*Saved\s*<\/dt>\s*<dd>\s*<time datetime="2026-01-01">Jan 1<\/time>\s*<\/dd>/);
    const key = text(
      render(Fact, {
        props: { value: "Open song", term: createRawSnippet(() => ({ render: () => "<kbd>Enter</kbd>" })) },
      }).body,
    );
    expect(key).toMatch(/<dt>\s*<kbd>Enter<\/kbd>\s*<\/dt>/);
    expect(key).toContain("Open song");
  });
  it("compares values side by side and names each column for screen readers", () => {
    const html = text(render(Facts, { props: { columns: ["Now", "Better copy"] } }).body);
    expect(html).toContain('data-compare=""');
    expect(html).toContain("--fact-values: 2");
    expect(html).toMatch(/<div class="fact fact-columns[^"]*" aria-hidden="true">/);
    expect(html).toContain("Better copy");
  });
});

describe("copy button", () => {
  const button = (props: Record<string, unknown>) =>
    render(CopyButton, { props: props as never }).body.replaceAll(/<!--.*?-->/g, "");
  const disabled = /<button[^>]*\sdisabled(?:=""|\s|>)/;

  it("names what it copies and shows Copy with an icon", () => {
    const html = button({ label: "Copy server address", value: "https://music.example.com" });
    expect(html).toContain('aria-label="Copy server address"');
    expect(html).toContain("Copy</button>");
    expect(html).toContain("<svg");
    expect(html).not.toMatch(disabled);
  });
  it("is disabled while there is nothing to copy", () => {
    expect(button({ label: "Copy redirect URI", value: "" })).toMatch(disabled);
  });
  it("keeps its name as a tooltip when it shows only the icon", () => {
    const html = button({ label: "Copy username", value: "listener", iconOnly: true });
    expect(html).toContain('title="Copy username"');
    expect(html).toContain('data-size="icon"');
    expect(html).not.toContain("Copy</button>");
  });
});
