<script lang="ts">
  import { onMount, untrack } from "svelte";
  import { home, sources } from "$lib/api";
  import { ApiError } from "$lib/api-client";
  import { formatLocalDateTime } from "$lib/dates";
  import { createRefreshScheduler, liveUpdates } from "$lib/live-updates.svelte";
  import { toast } from "$lib/toasts";
  import { wantedSongs, type WantedSong } from "$lib/wanted-api";
  import {
    filterWanted,
    groupWanted,
    wantedAttempts,
    wantedCause,
    wantedFilterCounts,
    wantedFilterLabels,
    wantedNextTryShort,
    wantedSourceLink,
    wantedSubtitle,
    wantedSummary,
    wantedWaitingOn,
    type WantedFilter,
  } from "$lib/wanted";
  import PageStatus from "./patterns/PageStatus.svelte";
  import FilterSegments from "./patterns/FilterSegments.svelte";
  import GroupedRow from "./patterns/GroupedRow.svelte";
  import ItemRow from "./patterns/ItemRow.svelte";
  import StatePill from "./patterns/StatePill.svelte";
  import RowsSkeleton from "./patterns/RowsSkeleton.svelte";
  import ErrorState from "./patterns/ErrorState.svelte";
  import EmptyState from "./patterns/EmptyState.svelte";
  import SidePanel from "./patterns/SidePanel.svelte";
  import SelectField from "./SelectField.svelte";
  import { Button } from "./ui/button";

  let { administrator = false, currentUserId = "" }: { administrator?: boolean; currentUserId?: string } = $props();
  let songs = $state<WantedSong[] | null>(null),
    loading = $state(true),
    error = $state("");
  let filter = $state<WantedFilter>("all"),
    listener = $state("");
  let listeners = $state<{ id: string; displayName: string }[]>([]);
  let names = $state(new Map<string, string>());
  let retrying = $state(new Set<string>());
  let selectedId = $state<string | null>(null),
    open = $state(false);
  let now = $state(Date.now());
  let revision = 0;

  const visible = $derived(filterWanted(songs ?? [], filter));
  const groups = $derived(groupWanted(visible));
  const ordered = $derived(groups.flatMap(group => group.songs));
  const counts = $derived(wantedFilterCounts(songs ?? []));
  const selected = $derived(songs?.find(song => song.id === selectedId) ?? null);
  const selectedIndex = $derived(ordered.findIndex(song => song.id === selectedId));
  const listenerName = $derived(
    listener ? (listeners.find(item => item.id === listener)?.displayName ?? "this listener") : "",
  );
  const waitingCount = $derived((songs ?? []).filter(song => song.waitingOn).length);
  const playlistCount = $derived((songs ?? []).filter(song => song.kind === "playlist").length);
  const listenerOptions = $derived([
    { value: "", label: "You" },
    ...listeners.filter(item => item.id !== currentUserId).map(item => ({ value: item.id, label: item.displayName })),
  ]);
  const statusItems = $derived(
    songs
      ? [
          { label: `${songs.length.toLocaleString()} ${songs.length === 1 ? "song" : "songs"} wanted`, emphasis: true },
          { label: `${playlistCount.toLocaleString()} from playlists`, hideOnPhone: true },
          { label: `${(songs.length - playlistCount).toLocaleString()} from library additions`, hideOnPhone: true },
          ...(counts["needs-look"]
            ? [{ label: `${counts["needs-look"].toLocaleString()} need a look`, tone: "warn" as const }]
            : []),
          ...(waitingCount
            ? [{ label: `${waitingCount.toLocaleString()} waiting for a service`, tone: "warn" as const }]
            : []),
        ]
      : [],
  );

  async function refresh() {
    const current = ++revision,
      owner = listener;
    try {
      const result = await wantedSongs.list(owner || undefined);
      if (current !== revision) return;
      songs = result.songs;
      error = "";
      now = Date.now();
    } catch (cause) {
      if (current === revision) error = cause instanceof Error ? cause.message : "The wanted list could not be loaded.";
    } finally {
      if (current === revision) loading = false;
    }
  }

  async function retry(song: WantedSong) {
    if (retrying.has(song.id)) return;
    retrying = new Set([...retrying, song.id]);
    const owner = listener;
    try {
      const updated = await wantedSongs.retry(song.id, owner || undefined);
      if (owner === listener && songs) songs = songs.map(item => (item.id === updated.id ? updated : item));
      now = Date.now();
      toast.success(`Looking for ${song.title} again now. This list updates when the try finishes.`);
    } catch (cause) {
      if (cause instanceof ApiError && cause.status === 404) {
        if (songs) songs = songs.filter(item => item.id !== song.id);
        toast.success(`${song.title} is no longer wanted.`);
      } else toast.error(cause instanceof Error ? cause.message : `${song.title} could not be tried again. Try again.`);
    } finally {
      const next = new Set(retrying);
      next.delete(song.id);
      retrying = next;
    }
  }

  function openSong(song: WantedSong) {
    selectedId = song.id;
    open = true;
  }
  function chooseListener(value: string) {
    if (value === listener) return;
    listener = value;
    open = false;
    selectedId = null;
    untrack(() => {
      songs = null;
      loading = true;
      error = "";
      void refresh();
    });
  }

  const scheduler = createRefreshScheduler(refresh, 250, 1000);
  onMount(() => {
    void refresh();
    void home
      .schema()
      .then(schema => {
        names = new Map(schema.providers.map(item => [item.id, item.name]));
      })
      .catch(() => {});
    if (administrator)
      void sources
        .accounts()
        .then(result => {
          listeners = result.audienceUsers ?? [];
        })
        .catch(() => {});
    const unsubscribe = liveUpdates.subscribe(() => {
      if (document.visibilityState !== "hidden") scheduler.schedule();
    }, 10000);
    // Relative times ("next try in 3 hours") stay true while the page is open.
    const clock = setInterval(() => {
      now = Date.now();
    }, 30_000);
    return () => {
      ++revision;
      unsubscribe();
      scheduler.cancel();
      clearInterval(clock);
    };
  });
</script>

<section class="wanted-page" class:panel-open={open} aria-label="Wanted">
  <div class="wanted-heading">
    <div>
      <h2>Still looking for</h2>
      <p>
        Songs that could not be played from a playlist or added to the library. Allstarr tries each one again by itself:
        at once, after 4 hours, a day, a week, then every week.
      </p>
    </div>
    {#if administrator}<div class="wanted-listener">
        <span aria-hidden="true">Listener</span><SelectField
          label="Listener"
          value={listener}
          options={listenerOptions}
          onchange={chooseListener}
        />
      </div>{/if}
  </div>
  {#if songs?.length}<PageStatus label="Wanted songs" items={statusItems} />{/if}
  {#if songs?.length}<FilterSegments
      bind:value={filter}
      label="Wanted song filters"
      options={wantedFilterLabels.map(item => ({ id: item.id, label: item.label, count: counts[item.id] }))}
    />{/if}
  {#if error}<ErrorState {administrator} title="The wanted list is unavailable" detail={error} onretry={refresh} />{/if}
  {#if loading && !songs}<RowsSkeleton count={5} label="Loading wanted songs" />
  {:else if groups.length}
    <div class="wanted-list">
      {#each groups as group (group.key)}
        <GroupedRow summary={group.label} count={group.songs.length} collapsible={false}>
          {#snippet members()}
            {#each group.songs as song (song.id)}{@const cause = wantedCause(song.cause)}
              <ItemRow
                title={song.title}
                subtitle={wantedSubtitle(song)}
                selected={open && selectedId === song.id}
                attention={cause.tone === "warn" || cause.tone === "stop"}
                onclick={() => openSong(song)}
                actionLabel={`Open ${song.title}`}
              >
                {#snippet chips()}<span class="wanted-meta">{wantedSummary(song, names, now)}</span>{/snippet}
                {#snippet pill()}<StatePill filled compact tone={cause.tone} text={cause.label} />{/snippet}
                {#snippet trailing()}<Button
                    size="sm"
                    variant="text"
                    class="rounded-full"
                    disabled={retrying.has(song.id)}
                    aria-label={`Try ${song.title} now`}
                    onclick={() => void retry(song)}
                  >
                    {retrying.has(song.id) ? "Trying…" : "Try now"}
                  </Button>{/snippet}
              </ItemRow>
            {/each}
          {/snippet}
        </GroupedRow>
      {/each}
    </div>
  {:else if songs && !error}
    {#if songs.length}<EmptyState title="No songs here" description="Choose All to see every wanted song." />
    {:else}<EmptyState
        title={listener ? `Nothing is missing for ${listenerName}` : "Nothing is missing"}
        description={listener
          ? "Every song in their playlists plays, and every addition to the library finished."
          : "Every song in your playlists plays, and every addition to the library finished. When a song can't be found or added, it shows here while Allstarr keeps looking."}
      >
        {#snippet action()}<Button variant="outline" href="#/library/playlists">Open playlists</Button>{/snippet}
      </EmptyState>{/if}
  {/if}
</section>

<SidePanel
  bind:open
  title={selected?.title ?? "Wanted song"}
  description={selected ? wantedSubtitle(selected) : ""}
  navigationLabel="song"
  persistenceKey="wanted"
  wrapTitle
  onPrevious={selectedIndex > 0 ? () => openSong(ordered[selectedIndex - 1]) : undefined}
  onNext={selectedIndex >= 0 && selectedIndex < ordered.length - 1
    ? () => openSong(ordered[selectedIndex + 1])
    : undefined}
  onclose={() => {
    selectedId = null;
  }}
>
  {#if selected}{@const cause = wantedCause(selected.cause)}{@const waiting = wantedWaitingOn(
      selected.waitingOn,
      names,
    )}
    <div class="wanted-details">
      <div class="wanted-reason">
        <StatePill filled compact tone={cause.tone} text={cause.label} />
        <p>{selected.reason}</p>
      </div>
      {#if waiting}<p class="wanted-waiting" role="status">
          {waiting}. Its turn was moved back an hour instead of counting as a try.
        </p>{/if}
      <dl class="wanted-facts">
        <dt>From</dt>
        <dd>{selected.kind === "playlist" ? selected.playlistName || "A playlist" : "A library addition"}</dd>
        {#if selected.album}<dt>Album</dt>
          <dd>{selected.album}</dd>{/if}
        <dt>Tries</dt>
        <dd>{wantedAttempts(selected.attempts)}</dd>
        <dt>First seen</dt>
        <dd><time datetime={selected.firstSeenAt}>{formatLocalDateTime(selected.firstSeenAt)}</time></dd>
        <dt>Last tried</dt>
        <dd>
          {#if selected.lastTriedAt}<time datetime={selected.lastTriedAt}>
              {formatLocalDateTime(selected.lastTriedAt)}
            </time>{:else}Not yet{/if}
        </dd>
        <dt>Next try</dt>
        <dd>
          <time datetime={selected.nextTryAt}>{formatLocalDateTime(selected.nextTryAt)}</time> · {wantedNextTryShort(
            selected,
            now,
          )}
        </dd>
      </dl>
    </div>
  {/if}
  {#snippet footer()}
    {#if selected}{@const link = wantedSourceLink(selected)}
      <div class="wanted-footer">
        {#if link}<Button size="sm" variant="text" class="rounded-full" href={link.href}>
            {link.label}
          </Button>{:else}<span></span>{/if}
        <Button
          size="sm"
          class="rounded-full"
          disabled={retrying.has(selected.id)}
          onclick={() => void retry(selected)}
        >
          {retrying.has(selected.id) ? "Trying…" : "Try now"}
        </Button>
      </div>
    {/if}
  {/snippet}
</SidePanel>

<style>
  .wanted-page {
    display: grid;
    min-width: 0;
    align-content: start;
    justify-items: start;
    gap: 18px;
  }
  .wanted-page > :global(*) {
    max-width: 100%;
  }
  .wanted-heading {
    display: flex;
    width: 100%;
    min-width: 0;
    flex-wrap: wrap;
    align-items: end;
    justify-content: space-between;
    gap: var(--space-3) var(--space-6);
  }
  .wanted-heading > div:first-child {
    display: grid;
    min-width: 0;
    flex: 1 1 24rem;
    gap: var(--space-1);
  }
  h2 {
    margin: 0;
    font-size: 1.35rem;
    font-weight: 600;
  }
  .wanted-heading p {
    max-width: 44rem;
    margin: 0;
    color: var(--color-ink-muted);
    font-size: var(--text-sm);
    line-height: 1.5;
  }
  .wanted-listener {
    display: grid;
    width: min(100%, 16rem);
    gap: var(--space-1);
  }
  .wanted-listener > span {
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
  }
  .wanted-list {
    width: 100%;
    min-width: 0;
    overflow: hidden;
    border: 1px solid var(--color-edge);
    border-radius: var(--radius-list);
  }
  .wanted-meta {
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
    line-height: 1.4;
    overflow-wrap: anywhere;
  }
  .wanted-details {
    display: grid;
    gap: 14px;
  }
  .wanted-reason {
    display: grid;
    justify-items: start;
    gap: 8px;
    border-radius: var(--radius-md);
    padding: 12px 14px;
    background: var(--color-panel-raised);
  }
  .wanted-reason p {
    margin: 0;
    color: var(--color-ink);
    font-size: var(--text-sm);
    line-height: 1.5;
  }
  .wanted-waiting {
    margin: 0;
    color: var(--warning);
    font-size: var(--text-sm);
    line-height: 1.5;
  }
  .wanted-facts {
    display: grid;
    grid-template-columns: 6.5rem minmax(0, 1fr);
    gap: 10px 12px;
    margin: 0;
    font-size: var(--text-sm);
  }
  .wanted-facts dt {
    color: var(--color-ink-muted);
  }
  .wanted-facts dd {
    margin: 0;
    min-width: 0;
    overflow-wrap: anywhere;
  }
  .wanted-footer {
    display: flex;
    width: 100%;
    min-width: 0;
    flex-wrap: wrap;
    align-items: center;
    justify-content: space-between;
    gap: 8px;
  }
  @media (max-width: 650px) {
    .wanted-listener {
      width: 100%;
    }
    /* On a phone the song gets the whole first line; its state and Try now share the second. */
    .wanted-list :global(.item-row) {
      padding-right: 36px;
    }
    .wanted-list :global(.row-copy) {
      flex-basis: 100%;
    }
    .wanted-list :global(.row-pill) {
      max-width: none;
    }
    .wanted-list :global(.row-controls) {
      margin-left: auto;
    }
    .wanted-list :global(.item-row .row-chevron) {
      position: absolute;
      top: 50%;
      right: 12px;
      transform: translateY(-50%);
    }
    .wanted-facts {
      grid-template-columns: minmax(0, 1fr);
      gap: 2px;
    }
    .wanted-facts dd + dt {
      margin-top: 8px;
    }
  }
</style>
