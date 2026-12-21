<script lang="ts">
  import { AlertCircle, RotateCw } from "@lucide/svelte";
  import { Button } from "$lib/components/ui/button";
  import { isDeveloperError } from "./helpers";

  let {
    title,
    label,
    detail,
    onretry,
    administrator = false,
  }: {
    title: string;
    label?: string;
    detail?: string;
    onretry?: () => void | Promise<void>;
    // Administrators can open the raw error under Details; everyone else gets only the plain message.
    administrator?: boolean;
  } = $props();

  // A browser or request error ("Cannot read properties of undefined…") is replaced by a plain message and logged.
  const raw = $derived(isDeveloperError(detail));
  const shown = $derived(raw ? "Something went wrong. Try again in a moment." : detail);
  $effect(() => {
    if (raw) console.warn(`${title}: ${detail}`);
  });
  // A raw error with nowhere to retry still offers Try again, by reloading the page.
  const retryWith = $derived(onretry ?? (raw ? () => window.location.reload() : undefined));

  let retrying = $state(false);

  async function retry() {
    if (!retryWith || retrying) return;
    retrying = true;
    try {
      await retryWith();
    } finally {
      retrying = false;
    }
  }
</script>

<div class="error-state" role="alert" aria-label={label}>
  <AlertCircle class="error-icon" size={24} aria-hidden="true" />
  <div class="error-copy">
    <h3>{title}</h3>
    {#if shown}<p>{shown}</p>{/if}
    {#if raw && administrator}<details class="error-details">
        <summary>Details</summary>
        <code>{detail}</code>
      </details>{/if}
  </div>
  {#if retryWith}<Button variant="outline" disabled={retrying} onclick={() => void retry()}>
      <RotateCw size={16} aria-hidden="true" />{retrying ? "Trying again…" : "Try again"}
    </Button>{/if}
</div>

<style>
  /* Try again stays beside the message while the message keeps 12rem, and moves under it in a narrow box. */
  .error-state {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: var(--space-4);
    border: 1px solid color-mix(in srgb, var(--danger) 30%, var(--color-edge));
    border-radius: var(--radius-lg);
    padding: var(--space-5);
    background: color-mix(in srgb, var(--danger) 5%, var(--color-panel));
  }
  .error-state :global(.error-icon) {
    flex: 0 0 auto;
    color: var(--danger);
  }
  .error-copy {
    min-width: 0;
    flex: 1 1 12rem;
  }
  h3 {
    margin: 0;
    overflow-wrap: anywhere;
    color: var(--color-ink);
    font-size: var(--text-sm);
    font-weight: 600;
  }
  p {
    margin: var(--space-1) 0 0;
    color: var(--color-ink-muted);
    font-size: var(--text-sm);
    line-height: 1.5;
    overflow-wrap: anywhere;
  }
  .error-details {
    margin-top: var(--space-2);
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
  }
  .error-details summary {
    width: max-content;
    min-height: 24px;
    cursor: pointer;
  }
  .error-details code {
    display: block;
    margin-top: var(--space-1);
    overflow-wrap: anywhere;
    white-space: pre-wrap;
  }
  @media (max-width: 599px) {
    .error-state {
      flex-wrap: wrap;
    }
    .error-copy {
      flex-basis: calc(100% - var(--control-md));
    }
  }
</style>
