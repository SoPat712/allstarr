<!--
  The one table every page uses. Columns describe the header; the page renders the body rows
  (<tr><td>…) through the children snippet. Spacing, header style, row hover, the action column,
  sorting with a direction arrow, resizable columns and the narrow-screen layout all live here, so a
  table never needs its own CSS for those.

  Columns: a line between header cells marks each column's edge. Dragging it (or focusing it and
  pressing the arrow keys) resizes the column; double-clicking it gives the table back its own
  widths. Widths are remembered per table on this browser. A resized table scrolls sideways when
  it is wider than the page rather than squeezing or dropping columns. On phones (650px and
  narrower) tables keep their stacked layout and can't be resized.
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
    /** Below this width the table scrolls sideways instead of squeezing, e.g. "48rem". Phones ignore it when columns are hidden there. */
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

  let headCells = $state<(HTMLTableCellElement | undefined)[]>([]);
  let widths = $state<Record<string, number>>({});
  let narrow = $state(false);
  let resizing = $state<string | null>(null);

  // The widths someone chose for this table, kept on this browser.
  $effect(() => {
    try {
      const saved = JSON.parse(localStorage.getItem(`allstarr.table-columns.${label}`) ?? "{}") as unknown;
      widths =
        saved && typeof saved === "object"
          ? Object.fromEntries(
              Object.entries(saved).filter(
                ([key, value]) => columns.some(column => column.key === key) && typeof value === "number" && value > 0,
              ),
            )
          : {};
    } catch {
      widths = {};
    }
  });
  $effect(() => {
    const phone = matchMedia("(max-width: 650px)");
    const sync = () => (narrow = phone.matches);
    sync();
    phone.addEventListener("change", sync);
    return () => phone.removeEventListener("change", sync);
  });

  const resizable = $derived(!head && !narrow);
  const resized = $derived(resizable && Object.keys(widths).length > 0);
  const resizedWidth = $derived(Object.values(widths).reduce((sum, value) => sum + value, 0));
  const columnWidth = (column: DataColumn<K>) =>
    resized && widths[column.key] ? `${widths[column.key]}px` : column.width;

  // The resizing code loads when someone first touches a column edge.
  const resizer = () => import("./table-columns");
  const table = () => ({
    label,
    keys: columns.map(column => column.key as string),
    cells: headCells,
    widths: () => widths,
    setWidths: (next: Record<string, number>) => (widths = next),
    setResizing: (key: string | null) => (resizing = key),
  });

  function startResize(event: PointerEvent, index: number) {
    if (event.button !== 0) return;
    event.preventDefault();
    const handle = event.currentTarget as HTMLElement;
    const { pointerId, clientX } = event;
    void resizer().then(module => module.startResize(table(), index, handle, pointerId, clientX));
  }

  function resizeWithKeys(event: KeyboardEvent, index: number) {
    if (!["ArrowLeft", "ArrowRight", "Escape"].includes(event.key)) return;
    event.preventDefault();
    const { key, shiftKey } = event;
    void resizer().then(module => module.resizeWithKey(table(), index, key, shiftKey));
  }

  const resetWidths = () => void resizer().then(module => module.resetWidths(table()));
</script>

<div class={`data-table-frame ${frameClass}`}>
  <table
    class={`data-table ${className}`}
    class:layout-fixed={fixed || resized}
    class:narrows={columns.some(column => column.wide)}
    class:resized
    class:resizing={resizing !== null}
    aria-label={label}
    style={resized ? `--data-table-min:${resizedWidth}px` : minWidth ? `--data-table-min:${minWidth}` : undefined}
  >
    <colgroup>
      {#each columns as column (column.key)}<col
          class:wide={column.wide}
          style={columnWidth(column) ? `width:${columnWidth(column)}` : undefined}
        />{/each}
    </colgroup>
    <thead>
      {#if head}{@render head()}{:else}<tr>
          {#each columns as column, index (column.key)}<th
              bind:this={headCells[index]}
              scope="col"
              aria-label={resizable && index < columns.length - 1
                ? column.label || column.srLabel || undefined
                : undefined}
              class={column.class}
              class:end={column.align === "end"}
              class:wide={column.wide}
              aria-sort={column.sortable && onsort ? direction(column.key) : undefined}
            >
              {#if column.sortable && onsort}<button
                  type="button"
                  class="sort touch-target"
                  onclick={() => onsort?.(column.key)}
                >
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
              {#if resizable && index < columns.length - 1}<!-- A focusable separator is ARIA's window-splitter control: it takes focus, arrow keys and dragging.
                  The header cell names itself, so the handle's name isn't read as part of the column's. -->
                <!-- svelte-ignore a11y_no_noninteractive_tabindex, a11y_no_noninteractive_element_interactions -->
                <span
                  class="column-edge"
                  class:active={resizing === column.key}
                  role="separator"
                  aria-orientation="vertical"
                  aria-label={`Resize ${column.label || column.srLabel || "this"} column`}
                  aria-valuenow={widths[column.key] ?? Math.round(headCells[index]?.getBoundingClientRect().width ?? 0)}
                  aria-valuemin={48}
                  tabindex="0"
                  title="Drag to resize; double-click to reset"
                  onpointerdown={event => startResize(event, index)}
                  ondblclick={resetWidths}
                  onkeydown={event => resizeWithKeys(event, index)}
                ></span>{/if}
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
    position: relative;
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
  /* The line at a header cell's right edge, which is also the handle that resizes the column. */
  .column-edge {
    position: absolute;
    top: 0;
    right: 0;
    bottom: 0;
    z-index: 2;
    width: 10px;
    cursor: col-resize;
    touch-action: none;
  }
  .column-edge::before {
    position: absolute;
    top: 25%;
    right: 0;
    bottom: 25%;
    width: 1px;
    background: var(--color-edge);
    content: "";
  }
  .column-edge:hover::before,
  .column-edge:focus-visible::before,
  .column-edge.active::before {
    top: 0;
    bottom: 0;
    width: 3px;
    border-radius: 2px;
    background: var(--color-signal);
  }
  .column-edge:focus-visible {
    outline: none;
  }
  .data-table.resizing {
    cursor: col-resize;
    user-select: none;
  }
  /* A column made narrower than its content cuts the content off instead of spilling into the next one. */
  .data-table.resized :global(:is(th, td)) {
    overflow: hidden;
    text-overflow: ellipsis;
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
  /* These scoped styles outrank the shared touch-target height, so it is repeated here. */
  @media (max-width: 899px), (pointer: coarse) {
    .sort {
      min-height: 40px;
    }
  }
  @media (max-width: 650px) {
    .data-table.narrows {
      min-width: 0;
    }
    .column-edge {
      display: none;
    }
    .data-table :global(:is(th, td)) {
      padding: var(--space-2) var(--space-3);
    }
    /* The columns' own widths go with them, or the columns still shown would take them over. */
    .data-table :global(.wide),
    .data-table :global(td.wide) {
      display: none;
    }
  }
</style>
