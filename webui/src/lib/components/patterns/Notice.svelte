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
  <div class="notice-body">
    <div class="notice-text">
      {#if title}<strong>{title}</strong>{/if}
      {#if children}<div>{@render children()}</div>{/if}
    </div>
    {#if action}<div class="notice-action">{@render action()}</div>{/if}
  </div>
</div>

<style>
  .notice {
    display: grid;
    grid-template-columns: auto minmax(0, 1fr);
    align-items: first baseline;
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
  /* The icon follows the first line of text, which moves down when a taller action sits beside it. It is taller than the
     line, so it reaches below it instead of pushing it down. */
  .notice :global(.notice-icon) {
    position: relative;
    top: 4px;
    margin-top: -4px;
  }
  /* The action sits beside the text while the text keeps at least 16rem, and moves under it in a narrower notice (a
     phone, or a box beside a side panel), so a long action label never squeezes the text to a sliver. */
  .notice-body {
    display: flex;
    min-width: 0;
    flex-wrap: wrap;
    align-items: center;
    gap: var(--space-2) var(--space-3);
  }
  .notice-text {
    display: grid;
    flex: 1 1 16rem;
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
    display: flex;
    min-width: 0;
    max-width: 100%;
    flex-wrap: wrap;
    gap: var(--space-2);
  }
  /* A label longer than the notice wraps inside its button instead of running out of it. */
  .notice-action > :global([data-slot="button"]) {
    max-width: 100%;
    height: auto;
    min-height: var(--control-md);
    white-space: normal;
    overflow-wrap: anywhere;
  }
  /* Small buttons keep their own height on desktop; touch screens keep every button at the 44px target. */
  @media (min-width: 761px) {
    .notice-action > :global([data-slot="button"]:is([data-size="sm"], [data-size="xs"])) {
      min-height: var(--control-sm);
    }
  }
</style>
