<script lang="ts">
  import { onMount } from "svelte";
  import { mixes, playlistLinks, taste, type TargetPlaylist, type TasteProfile, type TogetherListener } from "$lib/api";
  import { countLabel } from "$lib/count-label";
  import {
    filterPlaylistRows,
    foldedPlaylistRows,
    seasonalSummary,
    tastePlaylistRows,
    togetherStatus,
  } from "$lib/mix-rules";
  import { toast } from "$lib/toasts";
  import { Button } from "$lib/components/ui/button";
  import { Switch } from "$lib/components/ui/switch";
  import SearchField from "$lib/components/SearchField.svelte";
  import RowsSkeleton from "$lib/components/patterns/RowsSkeleton.svelte";
  import Notice from "$lib/components/patterns/Notice.svelte";
  import PageHeader from "$lib/components/patterns/PageHeader.svelte";

  let {
    profile,
    busy = false,
    onupdate,
  }: {
    profile: TasteProfile;
    busy?: boolean;
    onupdate: (operation: () => Promise<TasteProfile>) => Promise<void>;
  } = $props();
  let playlists = $state<TargetPlaylist[]>([]),
    playlistsLoading = $state(true),
    playlistsError = $state("");
  let listeners = $state<TogetherListener[]>([]),
    togetherLoading = $state(true),
    togetherError = $state(""),
    togetherBusy = $state("");
  let query = $state(""),
    showAll = $state(false),
    revision = $state(0),
    changed = $state(new Set<string>());
  let disposed = false;
  const rows = $derived(tastePlaylistRows(profile.uncountedPlaylists ?? [], playlists));
  const filtered = $derived(filterPlaylistRows(rows, query));
  const visible = $derived(showAll || query.trim() ? filtered : foldedPlaylistRows(filtered, changed));
  const leftOut = $derived((profile.uncountedPlaylists ?? []).length);
  const seasonal = $derived(seasonalSummary(profile.seasonalMarks));

  // The listener's own playlists on the media server; the ones left out still show when they can't be read.
  async function loadPlaylists() {
    playlistsLoading = true;
    playlistsError = "";
    try {
      const target = (await playlistLinks.targets()).targets?.[0];
      const page = target ? await playlistLinks.targetPlaylists(target.id) : { items: [] };
      if (!disposed) playlists = page.items ?? [];
    } catch {
      if (!disposed) playlistsError = "Your playlists couldn't be read from the media server.";
    } finally {
      if (!disposed) playlistsLoading = false;
    }
  }
  async function loadTogether() {
    togetherLoading = true;
    togetherError = "";
    try {
      const result = await mixes.together();
      if (!disposed) listeners = result.listeners ?? [];
    } catch {
      if (!disposed) togetherError = "Listeners couldn't be loaded. Try again.";
    } finally {
      if (!disposed) togetherLoading = false;
    }
  }
  async function setCounted(id: string, name: string, counted: boolean) {
    changed = new Set([...changed, id]);
    await onupdate(() => taste.playlistCounted(id, counted));
    // A refused change puts the switch back.
    if ((profile.uncountedPlaylists ?? []).some(item => item.id === id) === counted) revision++;
    else
      toast.success(counted ? `${name} counts toward your taste again` : `${name} no longer counts toward your taste`);
  }
  async function setTogether(listener: TogetherListener, enabled: boolean) {
    if (togetherBusy) return;
    togetherBusy = listener.id;
    try {
      const result = await mixes.setTogether(listener.id, enabled);
      if (disposed) return;
      listeners = result.listeners ?? listeners;
      const now = listeners.find(item => item.id === listener.id);
      toast.success(
        !enabled
          ? `Stopped sharing a mix with ${listener.name}`
          : now?.theyShare
            ? `Your mix with ${listener.name} is on its way`
            : `Shared with ${listener.name}. The mix starts when they agree.`,
      );
    } catch {
      if (!disposed) {
        revision++;
        toast.error(`Sharing with ${listener.name} couldn't be changed. Try again.`);
      }
    } finally {
      if (!disposed) togetherBusy = "";
    }
  }
  onMount(() => {
    void loadPlaylists();
    void loadTogether();
    return () => {
      disposed = true;
    };
  });
</script>

<section class="panel mix-rules" aria-labelledby="mix-rules-heading">
  <PageHeader level={3} id="mix-rules-heading" title="Mix rules" />
  <div class="rule-section" role="group" aria-labelledby="counting-heading">
    <PageHeader
      level={3}
      id="counting-heading"
      title="Playlists that count"
      description="Songs in a playlist that doesn't count stay in your history but don't shape your mixes, taste or Recap. Use it for sleep, children's or party music."
    >
      {#snippet status()}<small class="rule-summary">
          {leftOut ? `${countLabel(leftOut, "playlist")} left out` : "Every playlist counts"}
        </small>{/snippet}
    </PageHeader>
    {#if rows.length > 6}<SearchField
        bind:value={query}
        label="Find a playlist"
        placeholder="Find a playlist"
        hiddenLabel
      />{/if}
    {#if playlistsLoading && !rows.length}<RowsSkeleton count={3} label="Loading your playlists" />
    {:else}
      {#key revision}
        <ul class="rule-list">
          {#each visible as row (row.id)}
            <li>
              <span class="rule-copy">
                <strong>{row.name}</strong><small>
                  {row.songs == null
                    ? row.counted
                      ? "Counts"
                      : "Left out"
                    : `${countLabel(row.songs, "song")} · ${row.counted ? "counts" : "left out"}`}
                </small>
              </span>
              <Switch
                checked={row.counted}
                disabled={busy}
                aria-label={`${row.name} counts toward your taste`}
                onchange={event => void setCounted(row.id, row.name, event.currentTarget.checked)}
              />
            </li>
          {:else}<li>
              <span class="rule-copy">
                <small>
                  {query.trim() ? "No playlists match." : playlistsError ? "" : "You don't have any playlists yet."}
                </small>
              </span>
            </li>{/each}
        </ul>
      {/key}
      {#if playlistsError}<Notice tone="error" urgent>
          {playlistsError}
          {#snippet action()}<Button variant="text" size="sm" onclick={() => void loadPlaylists()}>
              Try again
            </Button>{/snippet}
        </Notice>{/if}
      {#if !query.trim() && (showAll ? filtered.length > 6 : visible.length < filtered.length)}<Button
          variant="text"
          size="sm"
          onclick={() => (showAll = !showAll)}
        >
          {showAll ? "Show fewer" : `Show all ${filtered.length}`}
        </Button>{/if}
    {/if}
  </div>
  <div class="rule-section" role="group" aria-labelledby="seasonal-heading">
    <PageHeader
      level={3}
      id="seasonal-heading"
      title="Seasonal songs"
      description="Holiday songs stay out of your mixes until their season. If one slips through, choose “Only in season” from its menu in a mix."
    >
      {#snippet status()}{#if seasonal}<small class="rule-summary">{seasonal}</small>{/if}{/snippet}
    </PageHeader>
  </div>
  <div class="rule-section" role="group" aria-labelledby="together-heading">
    <PageHeader
      level={3}
      id="together-heading"
      title="Mixes together"
      description="A mix made from what you and another listener both like. It's made once you've both agreed, and either of you can stop it."
    />
    {#if togetherLoading}<RowsSkeleton count={2} label="Loading listeners" />
    {:else if togetherError}<Notice tone="error" urgent>
        {togetherError}
        {#snippet action()}<Button variant="text" size="sm" onclick={() => void loadTogether()}>
            Try again
          </Button>{/snippet}
      </Notice>
    {:else if !listeners.length}<p class="muted">No one else listens on this server yet.</p>
    {:else}
      {#key revision}
        <ul class="rule-list">
          {#each listeners as listener (listener.id)}
            <li>
              <span class="rule-copy"><strong>{listener.name}</strong><small>{togetherStatus(listener)}</small></span>
              <Switch
                checked={listener.youShare}
                disabled={Boolean(togetherBusy)}
                aria-label={`Share a mix with ${listener.name}`}
                onchange={event => void setTogether(listener, event.currentTarget.checked)}
              />
            </li>
          {/each}
        </ul>
      {/key}
    {/if}
  </div>
</section>

<style>
  .mix-rules {
    display: grid;
    gap: var(--space-4);
    padding: var(--surface-gutter);
    min-width: 0;
  }
  .rule-section {
    display: grid;
    gap: var(--space-2);
    min-width: 0;
  }
  /* Each rule is a part of the Mix rules card, so its title sits a step below the card's. */
  .rule-section > :global(.page-header h3) {
    font-size: var(--text-sm);
  }
  .rule-section + .rule-section {
    padding-top: var(--space-4);
    border-top: 1px solid var(--color-edge);
  }
  .rule-summary,
  .rule-copy small,
  .muted {
    color: var(--color-ink-muted);
    font-size: var(--text-sm);
    line-height: 1.5;
  }
  .rule-copy small {
    font-size: var(--text-xs);
  }
  .rule-list {
    display: grid;
    list-style: none;
    margin: 0;
    padding: 0;
  }
  .rule-list li {
    display: flex;
    align-items: center;
    justify-content: space-between;
    gap: var(--space-3);
    min-height: 56px;
    padding-block: var(--space-2);
  }
  .rule-list li + li {
    border-top: 1px solid var(--color-edge);
  }
  .rule-copy {
    display: grid;
    gap: 2px;
    min-width: 0;
    overflow-wrap: anywhere;
  }
  .rule-copy strong {
    font-size: var(--text-sm);
    font-weight: 500;
  }
  .rule-section :global(.search-field) {
    max-width: 24rem;
  }
  .rule-section > :global(button) {
    justify-self: start;
  }
</style>
