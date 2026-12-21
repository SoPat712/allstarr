<script lang="ts">
  import { Skeleton } from "$lib/components/ui/skeleton";

  let {
    count = 6,
    label = "Loading items",
    artwork = true,
  }: { count?: number; label?: string; artwork?: boolean } = $props();
  const rows = $derived(Array.from({ length: Number.isFinite(count) ? Math.max(0, Math.floor(count)) : 6 }));
</script>

<!-- Fills the width it is given, like the list it stands in for, even inside a parent that sizes children to content. -->
<div class="rows-skeleton" role="status" aria-busy="true" aria-label={label}>
  <span class="sr-only">{label}…</span>
  {#each rows as _}
    <div class="skeleton-row" aria-hidden="true">
      {#if artwork}<Skeleton class="row-square" />{/if}
      <div class="skeleton-copy">
        <Skeleton class="row-title" />
        <Skeleton class="row-subtitle" />
      </div>
      <Skeleton class="row-pill" />
    </div>
  {/each}
</div>

<style>
  .rows-skeleton {
    width: 100%;
    min-width: 0;
    box-sizing: border-box;
    overflow: hidden;
    border: 1px solid var(--color-edge);
    border-radius: var(--radius-list);
    background: var(--color-panel);
  }
  .skeleton-row {
    position: relative;
    display: flex;
    min-height: var(--data-row-height);
    align-items: center;
    gap: var(--space-3);
    overflow: hidden;
    border-bottom: 1px solid var(--color-edge);
    padding: var(--space-2) var(--space-4);
  }
  .skeleton-row:last-child {
    border-bottom: 0;
  }
  .skeleton-row::after {
    position: absolute;
    inset: 0;
    transform: translateX(-100%);
    background: linear-gradient(90deg, transparent, color-mix(in srgb, var(--color-ink) 4%, transparent), transparent);
    content: "";
    animation: row-shimmer 1.6s ease-in-out infinite;
  }
  .skeleton-copy {
    display: grid;
    min-width: 0;
    flex: 1 1 auto;
    gap: var(--space-2);
  }
  .rows-skeleton :global([data-slot="skeleton"]) {
    animation: none;
  }
  .rows-skeleton :global(.row-square) {
    width: var(--data-artwork-size);
    height: var(--data-artwork-size);
    flex: 0 0 auto;
    border-radius: var(--radius-sm);
  }
  .rows-skeleton :global(.row-title) {
    width: 58%;
    max-width: 28rem;
    height: var(--space-3);
  }
  /* Titles of different lengths, so the placeholder reads as a list of rows rather than one repeated block. */
  .skeleton-row:nth-of-type(3n + 2) :global(.row-title) {
    width: 44%;
  }
  .skeleton-row:nth-of-type(3n) :global(.row-title) {
    width: 66%;
  }
  .rows-skeleton :global(.row-subtitle) {
    width: 32%;
    max-width: 16rem;
    height: var(--space-2);
  }
  .rows-skeleton :global(.row-pill) {
    width: 5.5rem;
    height: 1.25rem;
    flex: 0 0 auto;
    border-radius: 999px;
  }
  @media (max-width: 899px) {
    .skeleton-row {
      padding-inline: var(--space-3);
    }
    .rows-skeleton :global(.row-pill) {
      width: 3.5rem;
    }
  }
  @keyframes row-shimmer {
    to {
      transform: translateX(100%);
    }
  }
  @media (prefers-reduced-motion: reduce) {
    .skeleton-row::after {
      animation: none;
      display: none;
    }
  }
</style>
