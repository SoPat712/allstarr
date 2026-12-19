<script lang="ts">
  import { countLabel } from "$lib/count-label";
  import { type PlaylistRematchPreview, type TrackRematchAllPreview, playlistLinks } from "$lib/api";
  import { bulkTrackRematch } from "$lib/matching-api";
  import { Button, buttonVariants } from "$lib/components/ui/button";
  import { Dialog } from "$lib/components/ui/dialog";
  import { X } from "@lucide/svelte";

  type RematchKind = "playlist" | "automatic";
  type Preview = PlaylistRematchPreview | TrackRematchAllPreview;
  type Count = { label: string; value: number };

  let {
    kind,
    open = $bindable(false),
    onQueued,
  }: {
    kind: RematchKind;
    open: boolean;
    onQueued: (jobId: string, message: string) => void | Promise<void>;
  } = $props();

  let prepared = $state(false);
  let loading = $state(false);
  let applying = $state(false);
  let error = $state("");
  let preview = $state<Preview | null>(null);
  let copy = $derived(presentation(preview));

  $effect(() => {
    if (!open) {
      prepared = false;
      loading = false;
      applying = false;
      error = "";
      preview = null;
      return;
    }
    if (prepared) return;
    prepared = true;
    void loadPreview();
  });

  function songs(count: number) {
    return countLabel(count, "song");
  }

  function presentation(value: Preview | null) {
    const background = "It runs in the background; you can keep using Allstarr.";
    if (kind === "playlist") {
      const item = value as PlaylistRematchPreview | null;
      const canApply = item?.canApply ?? false;
      const count = item?.uniqueTracksToRematch ?? 0;
      return {
        title: "Rematch playlist songs",
        closeLabel: "Close rematch",
        loading: "Counting the songs in your playlists…",
        errorTitle: "Allstarr couldn't count the songs to rematch",
        summary: canApply
          ? `Allstarr will look again at the ${songs(count)} in your playlists that have no match or an out-of-date one. Songs you chose yourself stay as they are.`
          : "Every song in your playlists is already matched. Songs you chose yourself stay as they are.",
        note: canApply ? background : "",
        counts: item
          ? ([
              { label: "Will be rematched", value: count },
              { label: "You chose", value: item.confirmedManualRows },
              { label: "Not matched yet", value: item.unresolvedRows },
            ] satisfies Count[])
          : [],
        applyingLabel: "Starting…",
        actionLabel: `Rematch ${songs(count)}`,
        canApply,
      };
    }

    const item = value as TrackRematchAllPreview | null;
    const canApply = item?.canApply ?? false;
    const count = item?.tracksToRematch ?? 0;
    return {
      title: "Rematch songs",
      closeLabel: "Close rematch",
      loading: "Counting the songs Allstarr matched…",
      errorTitle: "Allstarr couldn't count the songs to rematch",
      summary: canApply
        ? `Allstarr will look again at the ${songs(count)} it matched by itself. Songs you chose yourself stay as they are.`
        : "There's nothing to rematch: you chose every match yourself, and those stay as they are.",
      note: canApply ? background : "",
      counts: item
        ? ([
            { label: "Will be rematched", value: count },
            { label: "You chose", value: item.protectedManualTracks },
            { label: "Not matched yet", value: item.unresolvedTracks },
          ] satisfies Count[])
        : [],
      applyingLabel: "Starting…",
      actionLabel: `Rematch ${songs(count)}`,
      canApply,
    };
  }

  async function loadPreview() {
    loading = true;
    error = "";
    preview = null;
    try {
      preview = kind === "playlist" ? await playlistLinks.previewRematch() : await bulkTrackRematch.preview();
    } catch (cause) {
      error = cause instanceof Error ? cause.message : "Check your connection and try again.";
    } finally {
      loading = false;
    }
  }

  async function applyRematch() {
    if (!preview?.canApply || applying) return;
    applying = true;
    error = "";
    try {
      if (kind === "playlist") {
        const result = await playlistLinks.applyRematch(preview.confirmationId);
        open = false;
        await onQueued(
          result.jobId,
          result.created ? "Rematching your playlist songs." : "Allstarr is already rematching these songs.",
        );
      } else {
        const result = await bulkTrackRematch.apply(preview.confirmationId);
        open = false;
        await onQueued(
          result.jobId,
          result.created ? `Rematching ${songs(result.trackCount)}.` : "Allstarr is already rematching these songs.",
        );
      }
    } catch (cause) {
      error = cause instanceof Error ? cause.message : "Some songs changed since Allstarr counted them. Try again.";
    } finally {
      applying = false;
    }
  }
</script>

<Dialog.Root bind:open>
  <Dialog.Portal>
    <Dialog.Overlay class="dialog-overlay match-dialog-overlay" />
    <Dialog.Content class="source-dialog match-dialog bulk-rematch-dialog">
      <header>
        <div>
          <Dialog.Title>{copy.title}</Dialog.Title>
        </div>
        <Dialog.Close class="icon-button" aria-label={copy.closeLabel}>
          <X size={18} aria-hidden="true" />
        </Dialog.Close>
      </header>

      <div class="bulk-rematch-body" aria-busy={loading}>
        {#if loading}
          <div class="detail-loading">{copy.loading}</div>
        {:else if error}
          <div class="compact-empty" role="alert">
            <strong>{copy.errorTitle}</strong>
            <p>{error}</p>
            <Button variant="secondary" onclick={() => void loadPreview()}>Try again</Button>
          </div>
        {:else if preview}
          <Dialog.Description class="bulk-rematch-summary">
            {copy.summary}{#if copy.note}<span>{copy.note}</span>{/if}
          </Dialog.Description>

          <dl class="bulk-rematch-counts" aria-label="Songs to rematch">
            {#each copy.counts as count}
              <div>
                <dt>{count.label}</dt>
                <dd>{count.value.toLocaleString()}</dd>
              </div>
            {/each}
          </dl>
        {/if}
      </div>

      <footer class="dialog-actions dialog-actions--stacked">
        <Dialog.Close class={buttonVariants({ variant: "text" })}>{copy.canApply ? "Cancel" : "Close"}</Dialog.Close>
        {#if copy.canApply}
          <Button disabled={applying} onclick={() => void applyRematch()}>
            {applying ? copy.applyingLabel : copy.actionLabel}
          </Button>
        {/if}
      </footer>
    </Dialog.Content>
  </Dialog.Portal>
</Dialog.Root>

<style>
  :global(.bulk-rematch-dialog) {
    --dialog-width: 45rem;
    --dialog-max-height: 53.75rem;
  }

  .bulk-rematch-body {
    display: grid;
    min-height: 10rem;
    gap: var(--space-5);
    overflow: auto;
    padding: var(--surface-gutter);
  }

  :global(.bulk-rematch-summary) {
    display: grid;
    gap: var(--space-2);
    margin: 0;
    color: var(--color-ink);
    line-height: 1.55;
  }

  :global(.bulk-rematch-summary) span {
    color: var(--color-ink-muted);
  }

  .bulk-rematch-counts {
    display: grid;
    grid-template-columns: repeat(3, minmax(0, 1fr));
    margin: 0;
  }

  .bulk-rematch-counts div {
    display: grid;
    min-width: 0;
    gap: var(--space-1);
    border-block-start: 1px solid var(--color-edge);
    padding: 0.875rem var(--space-3);
  }

  .bulk-rematch-counts dt {
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
    line-height: 1.3;
  }

  .bulk-rematch-counts dd {
    margin: 0;
    font-size: 1.15rem;
    font-weight: 700;
  }
</style>
