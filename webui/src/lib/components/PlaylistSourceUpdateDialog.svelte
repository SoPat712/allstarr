<script lang="ts">
  import Fact from "$lib/components/patterns/Fact.svelte";
  import Facts from "$lib/components/patterns/Facts.svelte";
  import { countLabel } from "$lib/count-label";
  import { Dialog } from "$lib/components/ui/dialog";
  import { Button, buttonVariants } from "$lib/components/ui/button";
  import AppDialog from "$lib/components/patterns/AppDialog.svelte";
  import InlineLoading from "$lib/components/patterns/InlineLoading.svelte";
  import Notice from "$lib/components/patterns/Notice.svelte";
  import { playlistLinks, type PlaylistLink, type PlaylistSourceUpdatePreview } from "$lib/api";

  let {
    open = $bindable(false),
    playlist,
    providerName,
    targetName,
    onQueued,
  }: {
    open: boolean;
    playlist: PlaylistLink | null;
    providerName: string;
    targetName: string;
    onQueued: (jobId: string, message: string) => void | Promise<void>;
  } = $props();

  let prepared = $state(false);
  let loading = $state(false);
  let applying = $state(false);
  let error = $state("");
  let preview = $state<PlaylistSourceUpdatePreview | null>(null);

  $effect(() => {
    if (!open) {
      prepared = false;
      loading = false;
      applying = false;
      error = "";
      preview = null;
      return;
    }
    if (prepared || !playlist) return;
    prepared = true;
    void loadPreview();
  });

  async function loadPreview() {
    if (!playlist) return;
    loading = true;
    error = "";
    preview = null;
    try {
      preview = await playlistLinks.previewSourceUpdate(playlist.id);
    } catch (cause) {
      error =
        cause instanceof Error
          ? cause.message
          : `Allstarr could not compare the playlists in ${providerName} and ${targetName}.`;
    } finally {
      loading = false;
    }
  }

  async function applyUpdate() {
    if (!playlist || !preview?.canApply || applying) return;
    applying = true;
    error = "";
    try {
      const result = await playlistLinks.applySourceUpdate(
        playlist.id,
        preview.expectedRevision,
        preview.confirmationId,
      );
      const message = result.created
        ? `${preview.providerName} update queued.`
        : `${preview.providerName} update is already queued.`;
      open = false;
      await onQueued(result.jobId, message);
    } catch (cause) {
      error = cause instanceof Error ? cause.message : "One of the playlists changed. Review the comparison again.";
    } finally {
      applying = false;
    }
  }

  function changeLabel(change: PlaylistSourceUpdatePreview["changes"][number]) {
    if (change.kind === "add") return `Add at ${change.toPosition}`;
    if (change.kind === "remove") return `Remove from ${change.fromPosition}`;
    return `Move ${change.fromPosition} → ${change.toPosition}`;
  }

  function songs(count: number) {
    return `${count} ${count === 1 ? "song" : "songs"}`;
  }
</script>

<AppDialog
  bind:open
  title={`Update ${providerName}?`}
  description={`Review exactly what Allstarr will change before anything is sent to ${providerName}.`}
  size="lg"
  nested
  closeLabel={`Close ${providerName} update preview`}
  busy={loading}
>
  {#if loading}
    <InlineLoading label={`Comparing the playlists in ${providerName} and ${targetName}`} />
  {:else if error}
    <Notice tone="error" urgent title="The playlists could not be compared">
      <p>{error}</p>
      {#snippet action()}<Button variant="secondary" onclick={() => void loadPreview()}>Try again</Button>{/snippet}
    </Notice>
  {:else if preview}
    <section class="playlist-source-update-summary">
      {#if preview.canApply}
        <p class="playlist-source-update-consequence">
          Allstarr will update <strong>“{preview.sourcePlaylistName}” in {preview.providerName}</strong>
          to match <strong>“{preview.backendPlaylistName}” in {targetName}</strong>. Allstarr will not change “{preview.backendPlaylistName}”
          in {targetName}.
        </p>
      {:else}
        <p class="playlist-source-update-consequence">{preview.message}</p>
        <p>Allstarr will not change “{preview.backendPlaylistName}” in {targetName}.</p>
      {/if}
      <p class="playlist-source-update-check">
        Allstarr checked both playlists just now. If either changes before this runs, nothing will be updated.
      </p>
    </section>

    <Facts layout="tiles" tile="7rem" class="playlist-source-update-counts" label="Planned playlist changes">
      <Fact label="Add">{preview.addedCount}</Fact>
      <Fact label="Remove">{preview.removedCount}</Fact>
      <Fact label="Move">{preview.movedCount}</Fact>
      <Fact label="Skip">{preview.skippedCount}</Fact>
    </Facts>

    <p class="playlist-source-update-total">
      {preview.providerName} currently has {songs(preview.currentCount)}. The confirmed result has {songs(
        preview.includedCount,
      )}.
      {#if preview.duplicateCount}
        Repeated songs stay repeated ({preview.duplicateCount}).
      {/if}
    </p>

    {#if preview.changes.length}
      <section class="playlist-source-update-list">
        <h3>Changes in {preview.providerName}</h3>
        <ol>
          {#each preview.changes as change}
            <li>
              <span>{changeLabel(change)}</span>
              <strong>{change.title}</strong>
              <small>{change.artist}</small>
            </li>
          {/each}
        </ol>
        {#if preview.unshownChangeCount}
          <p>
            {countLabel(preview.unshownChangeCount, "more change is included", "more changes are included")} in the checked
            totals.
          </p>
        {/if}
      </section>
    {/if}

    {#if preview.skipped.length}
      <section class="playlist-source-update-list playlist-source-update-skips">
        <h3>Not sent to {preview.providerName}</h3>
        <ol>
          {#each preview.skipped as skipped}
            <li>
              <span>#{skipped.position}</span>
              <strong>{skipped.title}</strong>
              <small>{skipped.artist} · {skipped.reason}</small>
            </li>
          {/each}
        </ol>
        {#if preview.unshownSkippedCount}
          <p>{preview.unshownSkippedCount} more skipped songs are included in the checked total.</p>
        {/if}
      </section>
    {/if}
  {/if}
  {#snippet footer()}
    <Dialog.Close class={buttonVariants({ variant: "secondary" })}>
      {preview?.canApply ? "Cancel" : "Close"}
    </Dialog.Close>
    {#if preview?.canApply}
      <Button disabled={applying} onclick={() => void applyUpdate()}>
        {applying ? `Queueing ${preview.providerName} update…` : `Update ${preview.providerName}`}
      </Button>
    {/if}
  {/snippet}
</AppDialog>
