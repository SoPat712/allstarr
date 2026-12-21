<!--
  The Cached and Kept song table: the shared DataTable with these pages' columns, sort order and
  the narrow layouts (columns that drop out in a docked panel, a card per song below 900px).
-->
<script lang="ts">
  import type { Snippet } from "svelte";
  import DataTable, { type DataColumn } from "$lib/components/patterns/DataTable.svelte";
  import type { DownloadSort } from "$lib/downloads";

  type Sort = DownloadSort | "lifecycle";
  let {
    label,
    kept = false,
    sort = "track",
    reversed = false,
    onsort,
    children,
    class: className = "",
  }: {
    label: string;
    kept?: boolean;
    sort?: Sort;
    reversed?: boolean;
    onsort?: (value: Sort) => void;
    children: Snippet;
    class?: string;
  } = $props();

  const columns = $derived<DataColumn<Sort | "actions">[]>([
    { key: "track", label: "Song", sortable: true, class: "song-heading" },
    { key: "provider", label: "Source", sortable: true, class: "source-heading" },
    { key: "quality", label: "Quality", sortable: true, class: "quality-heading" },
    { key: "lifecycle", label: kept ? "Kept by" : "Leaves cache", sortable: true, class: "lifecycle-heading" },
    { key: "size", label: "Size", sortable: true, align: "end", class: "size-heading" },
    { key: "actions", label: "", srLabel: "Actions", class: "actions-heading" },
  ]);
  // Size, quality and the newest copy read best largest first; the rest run A to Z.
  const direction = $derived(
    (sort === "quality" || sort === "size" || sort === "updated") !== reversed ? "descending" : "ascending",
  );
</script>

<DataTable
  {label}
  {columns}
  fixed
  class={`library-downloads-table ${kept ? "kept" : ""} ${className}`}
  sort={{ key: sort, direction }}
  onsort={onsort ? key => key !== "actions" && onsort(key) : undefined}
>
  {@render children()}
</DataTable>

<style>
  :global(table.library-downloads-table) {
    --data-table-min: 800px;
  }
  :global(table.library-downloads-table.copies-table) {
    --data-table-min: 0;
    border: 1px solid var(--color-edge);
  }
  :global(.library-downloads-table .source-heading) {
    width: 130px;
  }
  :global(.library-downloads-table .quality-heading) {
    width: 150px;
  }
  :global(.library-downloads-table .lifecycle-heading) {
    width: 120px;
  }
  :global(.library-downloads-table.kept .lifecycle-heading) {
    width: 150px;
  }
  :global(.library-downloads-table .size-heading) {
    width: 90px;
  }
  :global(.library-downloads-table .actions-heading) {
    width: 168px;
  }
  /* The kept and cached lists stay as dense as before the shared table. */
  :global(.library-downloads-table .library-download-actions .overflow-trigger) {
    display: inline-grid;
    vertical-align: middle;
  }
  @media (min-width: 900px) {
    :global(.data-table.library-downloads-table :is(th, .library-download-row > td)) {
      padding: var(--space-2) var(--space-3);
    }
    :global(.data-table.library-downloads-table :is(.song-heading, .library-download-row > .song-cell)) {
      padding-left: var(--space-4);
    }
    @container downloads (max-width: 1000px) {
      :global(table.library-downloads-table) {
        --data-table-min: 0;
      }
      :global(.library-downloads-table :is(.source-heading, .quality-heading)) {
        width: 120px;
      }
      :global(.library-downloads-table .actions-heading) {
        width: 128px;
      }
      :global(.data-table.library-downloads-table :is(th, .library-download-row > td)) {
        padding-inline: var(--space-2);
      }
      :global(
        .data-table.library-downloads-table
          :is(
            .lifecycle-heading,
            .size-heading,
            .library-download-row > .lifecycle-cell,
            .library-download-row > .size-cell
          )
      ) {
        visibility: hidden;
        width: 0;
        padding-inline: 0;
      }
      :global(.library-downloads-table :is(.library-download-row > td, .song-title > strong)) {
        font-size: var(--text-xs);
      }
      :global(.library-downloads-table .song-copy) {
        gap: var(--space-2);
      }
      :global(.library-downloads-table .source-name) {
        flex-wrap: wrap;
        gap: var(--space-1);
        overflow-wrap: normal;
      }
      :global(.library-downloads-table .library-download-actions [data-slot="button"]) {
        padding-inline: var(--space-2);
        font-size: var(--text-xs);
      }
      :global(.library-downloads-table .library-download-actions [data-slot="button"] svg) {
        display: none;
      }
      :global(.library-downloads-table .library-download-actions .overflow-trigger) {
        width: 32px;
        min-width: 32px;
        height: 32px;
        min-height: 32px;
      }
    }
    @container downloads (max-width: 650px) {
      :global(.data-table.library-downloads-table :is(.source-heading, .library-download-row > .source-cell)) {
        visibility: hidden;
        width: 0;
        padding-inline: 0;
      }
    }
  }
  @media (max-width: 899px) {
    :global(table.library-downloads-table),
    :global(table.library-downloads-table > tbody) {
      display: block;
      width: 100%;
      --data-table-min: 0;
    }
    :global(table.library-downloads-table > :is(thead, colgroup)) {
      display: none;
    }
  }
</style>
