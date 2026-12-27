<!--
  ArtistGrid keeps one list of songs per artist, so a search finds a song only when it names the artist. Allstarr can
  keep its own copy of every list to find songs by title alone. Fetching all of them is a load on ArtistGrid and takes
  space here, so it happens only when an administrator asks: this card starts, refreshes and removes that copy.
-->
<script lang="ts">
  import { onMount } from "svelte";
  import { Button } from "$lib/components/ui/button";
  import ConfirmDialog from "$lib/components/ConfirmDialog.svelte";
  import Notice from "$lib/components/patterns/Notice.svelte";
  import { home } from "$lib/api";
  import { relativeTime } from "$lib/activity";
  import { countLabel } from "$lib/count-label";
  import { formatSize } from "$lib/format-size";
  import { artistGridIndex, buildPercent, type ArtistGridIndexStatus } from "$lib/artistgrid-index";

  // With ArtistGrid off there is nothing to build, but a copy or a build that is there can still be removed or stopped.
  let { sourceOff = false }: { sourceOff?: boolean } = $props();

  let status = $state<ArtistGridIndexStatus | null>(null);
  let csrf = $state("");
  let busy = $state(false);
  let failed = $state("");
  let removeOpen = $state(false);
  let timer: ReturnType<typeof setTimeout> | undefined;

  const building = $derived(status?.state === "building" ? status.build : null);
  const percent = $derived(buildPercent(building));
  const shown = $derived(!sourceOff || (!!status && (status.state !== "not_built" || status.storedLists > 0)));
  const lastFailure = $derived(status?.lastBuild?.state === "failed" ? status.lastBuild : null);

  function reason(error: unknown) {
    return error instanceof Error && error.message ? error.message : "Allstarr could not do that. Try again.";
  }

  async function load() {
    try {
      const answer = await artistGridIndex.status();
      status = answer.status;
      csrf = answer.csrfToken;
      failed = "";
    } catch (error) {
      if (!status) failed = reason(error);
    }
    schedule();
  }

  // Only a running build changes by itself.
  function schedule() {
    clearTimeout(timer);
    if (status?.state === "building") timer = setTimeout(() => void load(), 3000);
  }

  async function run(action: () => Promise<{ status: ArtistGridIndexStatus }>) {
    busy = true;
    failed = "";
    try {
      status = (await action()).status;
    } catch (error) {
      failed = reason(error);
    } finally {
      busy = false;
      schedule();
    }
  }

  async function cancel() {
    if (!building) return;
    busy = true;
    failed = "";
    try {
      await home.cancelJob(building.jobId);
    } catch (error) {
      failed = reason(error);
    } finally {
      busy = false;
      await load();
    }
  }

  onMount(() => {
    void load();
    return () => clearTimeout(timer);
  });
</script>

{#if shown}<section class="song-index" aria-labelledby="artistgrid-song-index-title">
    <div class="song-index-head">
      <strong id="artistgrid-song-index-title">Find songs by title</strong>
      <small>
        ArtistGrid lists songs by artist, so a search finds a song only when it names the artist. Allstarr can keep its
        own copy of every list and find songs by title alone.
      </small>
    </div>

    {#if !status && !failed}
      <p class="song-index-line" role="status">Checking…</p>
    {:else if building}
      <div class="song-index-progress" role="status">
        <span>
          {building.cancelling
            ? "Stopping…"
            : building.total
              ? `${building.refresh ? "Refreshing" : "Building"}: ${building.done ?? 0} of ${countLabel(building.total, "list")}`
              : "Starting…"}
        </span>
        {#if percent !== null}<div
            class="song-index-bar"
            role="progressbar"
            aria-label="Lists fetched"
            aria-valuemin={0}
            aria-valuemax={100}
            aria-valuenow={percent}
          >
            <i style:width={`${percent}%`}></i>
          </div>{/if}
      </div>
      <div class="song-index-actions">
        <Button variant="outline" disabled={busy || building.cancelling} onclick={() => void cancel()}>Stop</Button>
      </div>
    {:else if status?.index}
      <p class="song-index-line">
        {countLabel(status.index.lists, "list")}, {countLabel(status.index.songs, "song")}, {formatSize(status.bytes)} on
        this server. Built {relativeTime(status.index.builtAt)}.
      </p>
      {#if status.index.sizeLimitReached}<Notice tone="warn">
          The copy reached its size limit, so some lists were left out. Their songs are still found by artist.
        </Notice>{:else if status.index.unreadLists > 0}<Notice tone="info">
          ArtistGrid didn't send {countLabel(status.index.unreadLists, "list")}. An earlier copy stays in use where
          there is one. Refresh to try {status.index.unreadLists === 1 ? "it" : "them"} again.
        </Notice>{/if}
      <div class="song-index-actions">
        {#if !sourceOff}<Button
            variant="outline"
            disabled={busy}
            onclick={() => void run(() => artistGridIndex.refresh(csrf))}
          >
            Refresh
          </Button>{/if}
        <Button variant="text" disabled={busy} onclick={() => (removeOpen = true)}>Remove…</Button>
      </div>
    {:else if status}
      <p class="song-index-line">
        Building it asks ArtistGrid for each of its lists, one at a time, which takes about twenty minutes. The copy
        takes around 10 MB. Nothing is fetched until you start it.
      </p>
      <div class="song-index-actions">
        {#if !sourceOff}<Button
            variant="secondary"
            disabled={busy}
            onclick={() => void run(() => artistGridIndex.build(csrf))}
          >
            {status.storedLists > 0 ? "Continue building" : "Build the title index"}
          </Button>{/if}
        {#if status.storedLists > 0}<Button variant="text" disabled={busy} onclick={() => (removeOpen = true)}>
            Remove…
          </Button>{/if}
      </div>
    {/if}

    {#if lastFailure && !building}<Notice tone="warn" title="The last build stopped early">
        {lastFailure.message || "ArtistGrid stopped answering."} The lists fetched so far are kept.
      </Notice>{/if}
    {#if failed}<Notice tone="error" urgent>{failed}</Notice>{/if}
  </section>{/if}

<ConfirmDialog
  bind:open={removeOpen}
  title="Remove the copy of ArtistGrid's lists?"
  description="Allstarr deletes its copy. Searching by title alone stops finding ArtistGrid songs until you build it again."
  safe="Searching with the artist's name keeps working, and songs already in playlists or matches are not touched."
  confirmLabel="Remove"
  disabled={busy}
  onConfirm={() => run(() => artistGridIndex.remove(csrf))}
/>

<style>
  .song-index {
    display: grid;
    gap: var(--space-3);
  }
  .song-index-head strong,
  .song-index-head small {
    display: block;
    font-size: var(--text-sm);
  }
  .song-index-head small,
  .song-index-line {
    color: var(--color-ink-muted);
  }
  .song-index-line {
    margin: 0;
    font-size: var(--text-sm);
  }
  .song-index-progress {
    display: grid;
    gap: var(--space-2);
    font-size: var(--text-sm);
  }
  .song-index-bar {
    height: 8px;
    overflow: hidden;
    border-radius: 999px;
    background: var(--color-panel-raised);
  }
  .song-index-bar i {
    display: block;
    height: 100%;
    border-radius: inherit;
    background: var(--color-signal);
  }
  .song-index-actions {
    display: flex;
    flex-wrap: wrap;
    gap: var(--space-2);
  }
</style>
