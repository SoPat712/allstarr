<!--
  The one section header: title, optional description and status line on the left, actions on
  the right. Level 2 heads a page tab (Library → Duplicates); level 3 heads a card or panel part.
-->
<script lang="ts">
  import type { Snippet } from "svelte";

  let {
    title,
    description,
    level = 2,
    id,
    status,
    actions,
    inline = false,
    class: className = "",
  }: {
    title: string;
    /** Plain words, or a snippet when the description holds a link. */
    description?: string | Snippet;
    level?: 2 | 3;
    id?: string;
    /** A PageStatus or similar summary under the description. */
    status?: Snippet;
    actions?: Snippet;
    /** Keep a few short actions beside a title that has no description, even on a phone. */
    inline?: boolean;
    class?: string;
  } = $props();
</script>

<header class={`page-header ${className}`} class:inline data-level={level}>
  <div class="page-header-text">
    {#if level === 2}<h2 {id}>{title}</h2>{:else}<h3 {id}>{title}</h3>{/if}
    {#if description}<p>
        {#if typeof description === "string"}{description}{:else}{@render description()}{/if}
      </p>{/if}
    {@render status?.()}
  </div>
  {#if actions}<div class="page-header-actions">{@render actions()}</div>{/if}
</header>

<style>
  .page-header {
    display: flex;
    flex-wrap: wrap;
    align-items: flex-start;
    justify-content: space-between;
    gap: var(--space-3) var(--space-4);
  }
  .page-header-text {
    display: grid;
    /* One column no wider than the header, so a long name in the title wraps instead of widening the column. */
    grid-template-columns: minmax(0, 1fr);
    flex: 1 1 24rem;
    gap: var(--space-1);
    min-width: 0;
  }
  h2,
  h3 {
    margin: 0;
    overflow-wrap: anywhere;
    font-family: var(--font-display);
    font-weight: 750;
  }
  h2 {
    font-size: var(--text-section);
  }
  h3 {
    font-size: var(--text-md);
  }
  p {
    max-width: 44rem;
    margin: 0;
    overflow-wrap: anywhere;
    color: var(--color-ink-muted);
    font-size: var(--text-sm);
    line-height: 1.5;
  }
  .inline {
    flex-wrap: nowrap;
    align-items: center;
  }
  .inline .page-header-text {
    flex-basis: auto;
  }
  .inline .page-header-actions {
    flex: none;
  }
  .page-header-actions {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: var(--space-2);
  }
</style>
