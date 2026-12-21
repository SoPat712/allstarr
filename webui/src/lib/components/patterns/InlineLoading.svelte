<!--
  A short "working on it" line for a part of a page: a small spinner and words saying what is
  loading. Whole lists use RowsSkeleton instead.
-->
<script lang="ts">
  import { LoaderCircle } from "@lucide/svelte";

  let { label }: { /** What is loading, e.g. "Loading jobs". The ellipsis is added. */ label: string } = $props();
</script>

<p class="inline-loading" role="status" aria-live="polite">
  <LoaderCircle class="inline-loading-spinner" size={16} aria-hidden="true" /><span>{label}…</span>
</p>

<style>
  .inline-loading {
    display: inline-flex;
    align-items: center;
    gap: var(--space-2);
    margin: 0;
    color: var(--color-ink-muted);
    font-size: var(--text-sm);
  }
  .inline-loading :global(.inline-loading-spinner) {
    animation: inline-loading-spin 0.9s linear infinite;
  }
  @keyframes inline-loading-spin {
    to {
      transform: rotate(360deg);
    }
  }
  @media (prefers-reduced-motion: reduce) {
    .inline-loading :global(.inline-loading-spinner) {
      animation: none;
    }
  }
</style>
