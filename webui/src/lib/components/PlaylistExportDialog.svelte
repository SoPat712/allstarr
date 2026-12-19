<script lang="ts">
  import { X } from "@lucide/svelte";
  import { playlistLinks } from "$lib/api";
  import {
    playlistExportError,
    playlistExportFileName,
    playlistExportFormats,
    saveBlob,
    type PlaylistExportFormat,
  } from "$lib/playlist-export";
  import { toast } from "$lib/toasts";
  import { Dialog } from "$lib/components/ui/dialog";
  import { Button, buttonVariants } from "$lib/components/ui/button";

  // Saves a synced playlist's songs, in order, as a file another player or spreadsheet can read.
  let { open = $bindable(false), playlist }: { open?: boolean; playlist: { id: string; name: string } | null } =
    $props();
  let format = $state<PlaylistExportFormat>("m3u8"),
    busy = $state(false),
    error = $state("");

  $effect(() => {
    if (open) error = "";
  });

  async function download() {
    if (!playlist || busy) return;
    const target = playlist,
      chosen = format;
    busy = true;
    error = "";
    try {
      const blob = await playlistLinks.exportPlaylist(target.id, chosen);
      saveBlob(blob, playlistExportFileName(target.name, chosen));
      open = false;
      toast.success(`${target.name} exported.`);
    } catch (cause) {
      error = playlistExportError(cause);
    } finally {
      busy = false;
    }
  }
</script>

<Dialog.Root bind:open>
  <Dialog.Portal>
    <Dialog.Overlay class="dialog-overlay playlist-export-overlay" /><Dialog.Content
      class="source-dialog playlist-export-dialog"
    >
      <header>
        <div>
          <Dialog.Title>Export playlist</Dialog.Title><Dialog.Description>
            {playlist
              ? `Download the songs in ${playlist.name}, in playlist order.`
              : "Download the songs in this playlist."}
          </Dialog.Description>
        </div>
        <Dialog.Close class="icon-button" aria-label="Close export"><X size={18} aria-hidden="true" /></Dialog.Close>
      </header>
      <form
        class="export-body"
        onsubmit={event => {
          event.preventDefault();
          void download();
        }}
      >
        <fieldset class="pl-options" disabled={busy}>
          <legend>File format</legend>
          {#each playlistExportFormats as option (option.value)}
            <label class="pl-option" class:active={format === option.value}>
              <input type="radio" name="playlist-export-format" value={option.value} bind:group={format} />
              <span class="pl-option-text"><strong>{option.label}</strong> <small>{option.description}</small></span>
            </label>
          {/each}
        </fieldset>
        {#if error}<p class="notice-error" role="alert">{error}</p>{/if}
        <footer class="dialog-actions">
          <Dialog.Close type="button" class={buttonVariants({ variant: "text" })} disabled={busy}>
            Cancel
          </Dialog.Close><Button type="submit" disabled={busy || !playlist}>{busy ? "Preparing…" : "Download"}</Button>
        </footer>
      </form>
    </Dialog.Content>
  </Dialog.Portal>
</Dialog.Root>

<style>
  /* It opens from the playlist's side panel, so it sits above it like other nested dialogs. */
  :global(.playlist-export-overlay) {
    z-index: var(--layer-nested-overlay);
  }
  :global(.playlist-export-dialog) {
    --dialog-width: 30rem;
    z-index: var(--layer-nested-dialog);
  }
  .export-body {
    display: grid;
    gap: var(--space-4);
  }
  .export-body fieldset {
    min-width: 0;
    margin: 0;
    border: 0;
    padding: var(--space-4) var(--space-4) 0;
  }
  .export-body legend {
    margin-bottom: var(--space-2);
    padding: 0;
    color: var(--color-ink-muted);
    font-size: var(--text-sm);
    font-weight: 600;
  }
  .export-body .notice-error {
    margin: 0 var(--space-4);
  }
</style>
