<!--
  The one inline notice: a coloured box with an icon, optional title, text and an action.
  info and ok are announced politely; warn and error interrupt (role="alert") only when `urgent`.
-->
<script lang="ts">
  import type { Snippet } from "svelte";
  import { CircleAlert, CircleCheck, Info, TriangleAlert } from "@lucide/svelte";

  let {
    tone = "info",
    title,
    urgent = false,
    children,
    action,
    class: className = "",
  }: {
    tone?: "info" | "ok" | "warn" | "error";
    title?: string;
    /** Announce immediately: use for a failure that just happened because of what the person did. */
    urgent?: boolean;
    children?: Snippet;
    action?: Snippet;
    class?: string;
  } = $props();

  const Icon = $derived({ info: Info, ok: CircleCheck, warn: TriangleAlert, error: CircleAlert }[tone]);
</script>

<div class={`notice ${className}`} data-tone={tone} role={urgent ? "alert" : "status"}>
  <Icon class="notice-icon" size={18} aria-hidden="true" />
  <div class="notice-text">
    {#if title}<strong>{title}</strong>{/if}
    {#if children}<div>{@render children()}</div>{/if}
  </div>
  {#if action}<div class="notice-action">{@render action()}</div>{/if}
</div>

<style>
  .notice {
    display: grid;
    grid-template-columns: auto minmax(0, 1fr) auto;
    align-items: start;
    gap: var(--space-3);
    border-radius: var(--radius-md);
    padding: var(--space-3);
    font-size: var(--text-sm);
    line-height: 1.45;
  }
  .notice[data-tone="info"] {
    background: var(--color-panel-raised);
    color: var(--color-ink);
  }
  .notice[data-tone="ok"] {
    background: var(--success-container);
    color: var(--on-success-container);
  }
  .notice[data-tone="warn"] {
    background: color-mix(in srgb, var(--color-warning) 12%, var(--color-panel));
    color: var(--color-ink);
  }
  .notice[data-tone="warn"] :global(.notice-icon) {
    color: var(--color-warning);
  }
  .notice[data-tone="error"] {
    background: var(--md-sys-color-error-container);
    color: var(--md-sys-color-on-error-container);
  }
  .notice :global(.notice-icon) {
    margin-top: 1px;
  }
  .notice-text {
    display: grid;
    /* One column no wider than the text area, so a line that doesn't wrap is cut off instead of running under the action. */
    grid-template-columns: minmax(0, 1fr);
    gap: var(--space-1);
    min-width: 0;
    overflow-wrap: anywhere;
  }
  .notice-text :global(p) {
    margin: 0;
  }
  .notice-action {
    align-self: center;
  }
  @media (max-width: 650px) {
    .notice {
      grid-template-columns: auto minmax(0, 1fr);
    }
    .notice-action {
      grid-column: 2;
    }
  }
</style>
