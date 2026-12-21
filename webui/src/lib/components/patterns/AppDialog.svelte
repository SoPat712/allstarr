<!--
  The one dialog. Title, optional description, a close button, a scrolling body and an optional
  footer of actions. Sizes are fixed so dialogs line up across pages; `nested` lifts a dialog
  opened from inside a side panel or another dialog. Confirmations use ConfirmDialog instead.
-->
<script lang="ts">
  import type { Snippet } from "svelte";
  import { X } from "@lucide/svelte";
  import { Dialog } from "$lib/components/ui/dialog";

  let {
    open = $bindable(false),
    title,
    description,
    size = "md",
    nested = false,
    closeLabel,
    eyebrow,
    preventScroll = true,
    busy = false,
    dismissible = true,
    onclose,
    onOpenAutoFocus,
    onCloseAutoFocus,
    children,
    footer,
    media,
    class: className = "",
  }: {
    open: boolean;
    title: string;
    description?: string;
    /** sm 28rem (a question or one field), md 38rem (a form), lg 52rem (a comparison or a list). */
    size?: "sm" | "md" | "lg";
    nested?: boolean;
    /** Screen-reader name of the close button; defaults to "Close {title}". */
    closeLabel?: string;
    /** A small line above the title, such as the source or step. */
    eyebrow?: string;
    preventScroll?: boolean;
    busy?: boolean;
    /** False while work that must finish is running: Escape, a click outside and the close button do nothing. */
    dismissible?: boolean;
    /**
     * Called when the person closes the dialog (close button, Escape, a click outside). Not called when the page
     * itself sets `open` to false, so a page that closes the dialog after its own action does its follow-up there.
     */
    onclose?: () => void;
    /** Where focus goes on opening and closing, when it isn't the first control and the opener. */
    onOpenAutoFocus?: (event: Event) => void;
    onCloseAutoFocus?: (event: Event) => void;
    children: Snippet;
    footer?: Snippet;
    /** Artwork or a mark shown before the title, such as the song a match dialog is about. */
    media?: Snippet;
    class?: string;
  } = $props();

  const widths = { sm: "28rem", md: "38rem", lg: "52rem" } as const;
</script>

<Dialog.Root
  bind:open
  onOpenChange={next => {
    if (!next) onclose?.();
  }}
>
  <Dialog.Portal>
    <Dialog.Overlay class={`dialog-overlay ${nested ? "match-dialog-overlay" : ""}`} />
    <Dialog.Content
      class={`source-dialog app-dialog ${nested ? "match-dialog" : ""} ${className}`}
      style={`--dialog-width:${widths[size]}`}
      {preventScroll}
      {onOpenAutoFocus}
      {onCloseAutoFocus}
      aria-busy={busy}
      onEscapeKeydown={event => {
        if (!dismissible) event.preventDefault();
      }}
      onInteractOutside={event => {
        if (!dismissible) event.preventDefault();
      }}
    >
      <header>
        {#snippet heading()}
          {#if eyebrow}<span class="eyebrow">{eyebrow}</span>{/if}
          <Dialog.Title>{title}</Dialog.Title>
          {#if description}<Dialog.Description>{description}</Dialog.Description>{/if}
        {/snippet}
        <div class:app-dialog-with-media={Boolean(media)}>
          {#if media}<span class="app-dialog-media">{@render media()}</span>
            <div>{@render heading()}</div>{:else}{@render heading()}{/if}
        </div>
        <Dialog.Close class="icon-button" aria-label={closeLabel ?? `Close ${title}`} disabled={!dismissible}>
          <X size={18} aria-hidden="true" />
        </Dialog.Close>
      </header>
      <div class="app-dialog-body">{@render children()}</div>
      {#if footer}<footer class="dialog-actions">{@render footer()}</footer>{/if}
    </Dialog.Content>
  </Dialog.Portal>
</Dialog.Root>

<style>
  :global(.app-dialog) {
    display: grid;
    grid-template-rows: auto minmax(0, 1fr) auto;
    overflow: hidden;
  }
  .app-dialog-body {
    display: grid;
    align-content: start;
    gap: var(--space-4);
    min-height: 0;
    overflow: auto;
    padding: var(--space-4);
  }
  .app-dialog-with-media {
    display: grid;
    grid-template-columns: auto minmax(0, 1fr);
    align-items: center;
    gap: var(--space-4);
  }
  .app-dialog-media {
    display: flex;
  }
  /* The eyebrow can name a source or a playlist; a long one wraps instead of running under the close button. */
  .eyebrow {
    overflow-wrap: anywhere;
  }
</style>
