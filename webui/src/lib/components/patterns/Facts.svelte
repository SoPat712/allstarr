<!--
  The one list of facts: label and value pairs about a song, job, source or file, as a <dl>.
  - grid (the default): labels in a column as wide as the longest label (at most 40%), values beside them. A long
    value wraps inside its own column and never runs under the labels. On phones (650px and narrower) each label sits
    above its value.
  - inline: one line, "Label value · Label value", wrapping between facts.
  - tiles: equal tiles with the label above the value, for counts and measurements. `tile` is the narrowest a tile
    may get before the row wraps.
  `dense` packs a grid's rows closer, for technical details, and makes tile values smaller.

  Plain facts come as `items`; one whose value is null or undefined is left out, so optional facts need no {#if}.
  A value that needs markup (a time, a mark, a control) is a Fact child, after or instead of the items:
    <Facts><Fact label="Saved"><time datetime={at}>{when}</time></Fact></Facts>
  `columns` turns a grid into a side-by-side comparison ("Now", "Better copy"): each Fact then gives `values`.
-->
<script lang="ts" module>
  export type FactItem = {
    label: string;
    value: string | number | null | undefined;
    /** Identifiers, paths and raw values: small monospace text that may break anywhere. */
    code?: boolean;
  };
</script>

<script lang="ts">
  import { setContext, type Snippet } from "svelte";
  import Fact, { factColumnsKey } from "./Fact.svelte";

  let {
    items = [],
    layout = "grid",
    dense = false,
    columns,
    tile = "9rem",
    label,
    class: className = "",
    children,
  }: {
    items?: FactItem[];
    layout?: "grid" | "inline" | "tiles";
    dense?: boolean;
    /** Value column names for a comparison grid. */
    columns?: string[];
    /** The narrowest a tile may get, as a CSS length. */
    tile?: string;
    /** An accessible name for the list, when the heading above doesn't already say what it holds. */
    label?: string;
    class?: string;
    children?: Snippet;
  } = $props();

  setContext(factColumnsKey, () => columns);
  const shown = $derived(items.filter(item => item.value != null));
</script>

<dl
  class={["facts", className]}
  data-layout={layout}
  data-dense={dense ? "" : undefined}
  data-compare={columns?.length ? "" : undefined}
  aria-label={label}
  style:--fact-values={columns?.length || undefined}
  style:--fact-tile={layout === "tiles" ? tile : undefined}
>
  {#if columns?.length}<div class="fact fact-columns" aria-hidden="true">
      <dt></dt>
      {#each columns as column}<dd>{column}</dd>{/each}
    </div>{/if}
  {#each shown as item}<Fact label={item.label} value={item.value} code={item.code} />{/each}
  {@render children?.()}
</dl>

<style>
  /* Labels and values use the small type every dt and dd has (app.css); tiles make the value larger. Margins are
     left to the page (the reset clears the browser's), so a page can space the list from what is around it. */
  .facts {
    min-width: 0;
    font-size: var(--text-xs);
    line-height: 1.5;
  }
  .facts :global(dt) {
    color: var(--color-ink-muted);
  }
  .facts :global(dd) {
    min-width: 0;
    color: var(--color-ink);
    overflow-wrap: anywhere;
  }
  .facts :global(dd[data-code]) {
    font-family: ui-monospace, SFMono-Regular, Menlo, monospace;
  }

  /* Each fact is a row of the list's own columns, so every label shares one column and every value the next. */
  .facts[data-layout="grid"] {
    display: grid;
    grid-template-columns: fit-content(40%) repeat(var(--fact-values, 1), minmax(0, 1fr));
    gap: var(--space-3) var(--space-4);
  }
  .facts[data-layout="grid"] > :global(.fact) {
    display: grid;
    grid-column: 1 / -1;
    grid-template-columns: subgrid;
    row-gap: 0.125rem;
    align-items: baseline;
  }
  .facts[data-layout="grid"][data-dense] {
    gap: var(--space-2) var(--space-3);
  }
  .fact-columns dd {
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
    font-weight: 600;
  }

  .facts[data-layout="inline"] {
    display: flex;
    flex-wrap: wrap;
    align-items: baseline;
    gap: 0 var(--space-1);
  }
  .facts[data-layout="inline"] > :global(.fact) {
    display: inline-flex;
    min-width: 0;
    align-items: baseline;
    gap: var(--space-1);
  }
  .facts[data-layout="inline"] > :global(.fact + .fact)::before {
    color: var(--color-ink-muted);
    content: "·" / "";
  }

  .facts[data-layout="tiles"] {
    display: grid;
    grid-template-columns: repeat(auto-fit, minmax(min(100%, var(--fact-tile)), 1fr));
    gap: var(--space-4) var(--space-6);
  }
  .facts[data-layout="tiles"] > :global(.fact) {
    display: grid;
    min-width: 0;
    align-content: start;
    gap: 0.125rem;
  }
  .facts[data-layout="tiles"] :global(dt) {
    font-size: var(--text-xs);
  }
  .facts[data-layout="tiles"] :global(dd) {
    font-size: var(--text-md);
    font-variant-numeric: tabular-nums;
    font-weight: 600;
  }
  .facts[data-layout="tiles"][data-dense] :global(dd) {
    font-size: var(--text-sm);
    font-weight: 500;
  }

  @media (max-width: 650px) {
    .facts[data-layout="grid"]:not([data-compare]) {
      grid-template-columns: minmax(0, 1fr);
    }
  }
</style>
