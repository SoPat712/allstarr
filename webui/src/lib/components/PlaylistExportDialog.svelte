<script lang="ts">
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
  import AppDialog from "$lib/components/patterns/AppDialog.svelte";
  import Notice from "$lib/components/patterns/Notice.svelte";

  // Saves a synced playlist's songs, in order, as a file another player or spreadsheet can read.
  let { open = $bindable(false), playlist }: { open?: boolean; playlist: { id: string; name: string } | null } =
    $props();
  let format = $state<PlaylistExportFormat>("m3u8"),
    busy = $state(false),
    error = $state("");
  const uid = $props.id();
  const formId = `playlist-export-${uid}`;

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

<AppDialog
  bind:open
  title="Export playlist"
  description={playlist
    ? `Download the songs in ${playlist.name}, in playlist order.`
    : "Download the songs in this playlist."}
  size="sm"
  nested
  closeLabel="Close export"
  {busy}
>
  <form
    id={formId}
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
    {#if error}<Notice tone="error" urgent>{error}</Notice>{/if}
  </form>
  {#snippet footer()}
    <Dialog.Close type="button" class={buttonVariants({ variant: "text" })} disabled={busy}>Cancel</Dialog.Close>
    <Button type="submit" form={formId} disabled={busy || !playlist}>{busy ? "Preparing…" : "Download"}</Button>
  {/snippet}
</AppDialog>

<style>
  .export-body {
    display: grid;
    gap: var(--space-4);
  }
  .export-body fieldset {
    min-width: 0;
    margin: 0;
    border: 0;
    padding: 0;
  }
  .export-body legend {
    margin-bottom: var(--space-2);
    padding: 0;
    color: var(--color-ink-muted);
    font-size: var(--text-sm);
    font-weight: 600;
  }
</style>
