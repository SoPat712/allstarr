<!--
  The one table every page uses. Columns describe the header; the page renders the body rows
  (<tr><td>…) through the children snippet. Spacing, header style, row hover, the action column,
  sorting with a direction arrow and the narrow-screen layout all live here, so a table never
  needs its own CSS for those.
-->
<script lang="ts" module>
  export type SortDirection = "ascending" | "descending";
  export type DataColumn<K extends string = string> = {
    key: K;
    /** Header text. Empty for an action column; give `srLabel` instead. */
    label: string;
    /** Header text read by screen readers when the visible label is empty. */
    srLabel?: string;
    align?: "start" | "end";
    /** CSS width for the column, e.g. "8rem" or "30%". Columns without one share the rest. */
    width?: string;
    sortable?: boolean;
    /** Hide this column below 650px; the row's first cell should carry the detail instead. */
    wide?: boolean;
    class?: string;
  };
</script>

<script lang="ts" generics="K extends string">
  import type { Snippet } from "svelte";
  import { ArrowDown, ArrowUp } from "@lucide/svelte";

  let {
    label,
    columns,
    sort,
    onsort,
    head,
    children,
    minWidth,
    fixed = false,
    frameClass = "",
    class: className = "",
  }: {
    label: string;
    columns: DataColumn<K>[];
    /** The sorted column and its direction, or nothing when the order is the page's own. */
    sort?: { key: K; direction: SortDirection };
    onsort?: (key: K) => void;
    /** A replacement header row, for the rare table whose header is not a plain list of columns. */
    head?: Snippet;
    children: Snippet;
    /** Below this width the table scrolls sideways instead of squeezing, e.g. "48rem". */
    minWidth?: string;
    /** Use the column widths exactly (table-layout: fixed). */
    fixed?: boolean;
    class?: string;
    /** A class for the scrolling frame around the table, for a page that caps its height. */
    frameClass?: string;
  } = $props();

  function direction(key: K): SortDirection | "none" {
    return sort?.key === key ? sort.direction : "none";
  }
</script>

<div class={`data-table-frame ${frameClass}`}>
  <table
    class={`data-table ${className}`}
    class:layout-fixed={fixed}
    aria-label={label}
    style={minWidth ? `--data-table-min:${minWidth}` : undefined}
  >
    {#if columns.some(column => column.width)}<colgroup>
        {#each columns as column (column.key)}<col style={column.width ? `width:${column.width}` : undefined} />{/each}
      </colgroup>{/if}
    <thead>
      {#if head}{@render head()}{:else}<tr>
          {#each columns as column (column.key)}<th
              scope="col"
              class={column.class}
              class:end={column.align === "end"}
              class:wide={column.wide}
              aria-sort={column.sortable && onsort ? direction(column.key) : undefined}
            >
              {#if column.sortable && onsort}<button type="button" class="sort" onclick={() => onsort?.(column.key)}>
                  <span>{column.label}</span>
                  {#if direction(column.key) === "ascending"}<ArrowUp
                      class="sort-arrow"
                      size={14}
                      aria-hidden="true"
                    />{:else if direction(column.key) === "descending"}<ArrowDown
                      class="sort-arrow"
                      size={14}
                      aria-hidden="true"
                    />{/if}
                </button>{:else if column.label}{column.label}{:else if column.srLabel}<span class="sr-only">
                  {column.srLabel}
                </span>{/if}
            </th>{/each}
        </tr>{/if}
    </thead>
    {@render children()}
  </table>
</div>

<style>
  .data-table-frame {
    min-width: 0;
    overflow-x: auto;
  }
  .data-table {
    width: 100%;
    min-width: var(--data-table-min, 0);
    border-collapse: collapse;
    font-size: var(--text-sm);
    text-align: left;
  }
  /* Not "fixed": Tailwind's .fixed utility would make the table position: fixed. */
  .data-table.layout-fixed {
    table-layout: fixed;
  }
  .data-table :global(:is(th, td)) {
    padding: var(--space-3) var(--space-4);
    border-bottom: 1px solid var(--color-edge);
    vertical-align: middle;
    overflow-wrap: normal;
  }
  .data-table :global(thead th) {
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
    font-weight: 600;
    white-space: nowrap;
  }
  .data-table :global(tbody tr:last-child > :is(td, th)) {
    border-bottom: 0;
  }
  .data-table :global(tbody tr) {
    position: relative;
  }
  .data-table :global(tbody tr:hover),
  .data-table :global(tbody tr:focus-within) {
    background: var(--color-panel-raised);
  }
  .data-table :global(td small) {
    display: block;
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
  }
  .data-table :global(:is(th, td).end) {
    text-align: right;
  }
  .data-table :global(.number) {
    font-variant-numeric: tabular-nums;
  }
  /* A row-wide open button: the cell's button covers the whole row, other controls sit above it. */
  .data-table :global(.row-button) {
    border: 0;
    padding: 0;
    min-width: 44px;
    min-height: 44px;
    background: transparent;
    color: var(--color-ink);
    text-align: left;
    cursor: pointer;
    font: inherit;
    font-weight: 600;
  }
  .data-table :global(.row-button::after) {
    position: absolute;
    inset: 0;
    content: "";
  }
  .data-table :global(.table-control) {
    position: relative;
    z-index: 1;
  }
  .sort {
    display: inline-flex;
    align-items: center;
    gap: var(--space-1);
    min-height: var(--control-sm);
    border: 0;
    padding: 0;
    background: transparent;
    color: inherit;
    cursor: pointer;
    font: inherit;
    white-space: nowrap;
  }
  th.end .sort {
    flex-direction: row-reverse;
  }
  th[aria-sort="ascending"] .sort,
  th[aria-sort="descending"] .sort {
    color: var(--color-signal-text);
  }
  @media (max-width: 650px) {
    .data-table :global(:is(th, td)) {
      padding: var(--space-2) var(--space-3);
    }
    .data-table :global(.wide),
    .data-table :global(td.wide) {
      display: none;
    }
  }
</style>
