<!--
  One label and value inside Facts. The value is `value`, or the children when it needs markup; `term` replaces the
  label text when the label needs markup too (a key cap). In a comparison grid, `values` gives one value per column.
-->
<script lang="ts" module>
  export const factColumnsKey = Symbol("fact-columns");
</script>

<script lang="ts">
  import { getContext, type Snippet } from "svelte";

  let {
    label = "",
    term,
    value,
    values,
    code = false,
    class: className = "",
    children,
  }: {
    label?: string;
    term?: Snippet;
    value?: string | number | null;
    values?: (string | number | null | undefined)[];
    /** Identifiers, paths and raw values: small monospace text that may break anywhere. */
    code?: boolean;
    class?: string;
    children?: Snippet;
  } = $props();

  const columns = getContext<(() => string[] | undefined) | undefined>(factColumnsKey);
</script>

<div class={["fact", className]}>
  <dt>
    {#if term}{@render term()}{:else}{label}{/if}
  </dt>
  {#if values}{#each values as item, index}<dd data-code={code ? "" : undefined}>
        {#if columns?.()?.[index]}<span class="sr-only">{columns?.()?.[index]}:</span>{/if}
        {item ?? ""}
      </dd>{/each}
  {:else}<dd data-code={code ? "" : undefined}>
      {#if children}{@render children()}{:else}{value ?? ""}{/if}
    </dd>{/if}
</div>
