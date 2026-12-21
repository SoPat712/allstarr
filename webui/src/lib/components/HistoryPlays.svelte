<script lang="ts">
  import { onMount, tick } from "svelte";
  import { historyPlays, type HistoryPlay } from "$lib/api";
  import { formatLocalDateTime } from "$lib/dates";
  import {
    groupPlaysByDay,
    placePlay,
    playDraft,
    playEdit,
    playSourceLabel,
    playTime,
    type PlayDraft,
  } from "$lib/history-plays";
  import { supportError } from "$lib/support";
  import { toast } from "$lib/toasts";
  import { Button } from "$lib/components/ui/button";
  import { Input } from "$lib/components/ui/input";
  import Field from "$lib/components/patterns/Field.svelte";
  import InlineLoading from "$lib/components/patterns/InlineLoading.svelte";
  import Notice from "$lib/components/patterns/Notice.svelte";
  import PageHeader from "$lib/components/patterns/PageHeader.svelte";
  import ConfirmDialog from "$lib/components/ConfirmDialog.svelte";
  import RefreshButton from "$lib/components/RefreshButton.svelte";
  import EmptyState from "$lib/components/patterns/EmptyState.svelte";
  import ErrorState from "$lib/components/patterns/ErrorState.svelte";
  import ItemRow from "$lib/components/patterns/ItemRow.svelte";
  import RowsSkeleton from "$lib/components/patterns/RowsSkeleton.svelte";
  import SidePanel from "$lib/components/patterns/SidePanel.svelte";
  import StatePill from "$lib/components/patterns/StatePill.svelte";

  let { administrator = false }: { administrator?: boolean } = $props();

  // Every play in the listener's history, newest first: correct the song or time of one, or remove it.
  let plays = $state<HistoryPlay[]>([]),
    next = $state<string | null>(null);
  let loading = $state(true),
    error = $state(""),
    olderBusy = $state(false),
    olderError = $state("");
  let selectedId = $state(""),
    panelOpen = $state(false),
    draft = $state<PlayDraft>({ title: "", artist: "", album: "", playedAt: "" });
  let saving = $state(false),
    saveError = $state("");
  let removeOpen = $state(false),
    removing = $state(false),
    removeError = $state("");
  let request = 0,
    disposed = false;
  const days = $derived(groupPlaysByDay(plays));
  const selected = $derived(plays.find(item => item.id === selectedId) ?? null);
  const position = $derived(plays.findIndex(item => item.id === selectedId));
  const pending = $derived(selected ? playEdit(selected, draft) : {});
  const changed = $derived(Boolean(pending.edit));
  // The time leads so it stays visible when a narrow row cuts the line short.
  const subtitle = (play: HistoryPlay) =>
    [playTime(play.playedAt), play.artist ?? "Unknown artist", play.album].filter(Boolean).join(" · ");

  async function load() {
    const version = ++request;
    error = "";
    try {
      const page = await historyPlays.list();
      if (disposed || version !== request) return;
      plays = page.plays;
      next = page.next;
      olderError = "";
    } catch (cause) {
      if (!disposed && version === request) error = supportError(cause, "Your plays couldn't be loaded. Try again.");
    } finally {
      if (!disposed && version === request) loading = false;
    }
  }

  async function older() {
    if (!next || olderBusy) return;
    olderBusy = true;
    olderError = "";
    const version = request;
    try {
      const page = await historyPlays.list(next);
      if (disposed || version !== request) return;
      const known = new Set(plays.map(item => item.id));
      plays = [...plays, ...page.plays.filter(item => !known.has(item.id))];
      next = page.next;
    } catch (cause) {
      if (!disposed) olderError = supportError(cause, "Older plays couldn't be loaded. Try again.");
    } finally {
      if (!disposed) olderBusy = false;
    }
  }

  function open(play: HistoryPlay) {
    selectedId = play.id;
    draft = playDraft(play);
    saveError = "";
    panelOpen = true;
  }

  async function save() {
    if (!selected || saving) return;
    const result = playEdit(selected, draft);
    if (result.error) {
      saveError = result.error;
      return;
    }
    if (!result.edit) return;
    saving = true;
    saveError = "";
    const songChanged =
      result.edit.title !== undefined || result.edit.artist !== undefined || result.edit.album !== undefined;
    try {
      const edited = await historyPlays.edit(selected.id, result.edit);
      plays = placePlay(plays, edited, next);
      if (plays.some(item => item.id === edited.id)) draft = playDraft(edited);
      else panelOpen = false;
      toast.success(songChanged ? "Play updated. It will be matched to the corrected song." : "Play updated.");
    } catch (cause) {
      saveError = supportError(cause, "This play couldn't be saved. Try again.");
    } finally {
      saving = false;
    }
  }

  async function remove() {
    if (!selected || removing) return;
    removing = true;
    removeError = "";
    const target = selected;
    try {
      await historyPlays.remove(target.id);
      const index = plays.findIndex(item => item.id === target.id);
      plays = plays.filter(item => item.id !== target.id);
      removeOpen = false;
      panelOpen = false;
      toast.success("Play removed.");
      await tick();
      // Keyboard focus continues at the play that took its place.
      const rows = document.querySelectorAll<HTMLElement>(".history-plays .row-action");
      rows[Math.min(index, rows.length - 1)]?.focus();
    } catch (cause) {
      removeError = supportError(cause, "This play couldn't be removed. Try again.");
    } finally {
      removing = false;
    }
  }

  onMount(() => {
    void load();
    return () => {
      disposed = true;
    };
  });
</script>

<div class="history-page" class:panel-open={panelOpen}>
  <section class="settings-card history-plays" aria-labelledby="history-plays-heading">
    <PageHeader level={3} id="history-plays-heading" title="Your plays">
      {#snippet description()}Songs played through Allstarr and imported history, newest first. Open a play to correct
        its song or time, or remove it. Recap, taste and mixes follow. <a href="#/activity?view=plays">
          All plays in Activity
        </a>{/snippet}
      {#snippet actions()}<RefreshButton label="Refresh plays" onrefresh={load} />{/snippet}
    </PageHeader>
    {#if loading}<div class="plays-body"><RowsSkeleton count={6} /></div>
    {:else if error}<div class="plays-body">
        <ErrorState {administrator} title="Your plays are unavailable" detail={error} onretry={load} />
      </div>
    {:else if !plays.length}
      <div class="plays-body">
        <EmptyState
          title="No plays yet"
          description="Play something through Allstarr or bring in your history under Recap."
        />
      </div>
    {:else}
      {#each days as day (day.label)}
        <h4 class="plays-day">{day.label}</h4>
        <div
          class="plays-list"
          role="list"
          aria-label={`Plays ${day.label === "Today" || day.label === "Yesterday" ? day.label.toLowerCase() : `on ${day.label}`}`}
        >
          {#each day.plays as play (play.id)}
            <div role="listitem">
              <ItemRow
                title={play.title ?? "Unknown song"}
                subtitle={subtitle(play)}
                selected={panelOpen && selectedId === play.id}
                onclick={() => open(play)}
                actionLabel={`Edit ${play.title ?? "unknown song"} by ${play.artist ?? "unknown artist"}, played ${formatLocalDateTime(play.playedAt)}`}
              >
                {#snippet pill()}<span class="play-pills">
                    {#if !play.matched}<StatePill tone="warn" text="Not matched" />{/if}<StatePill
                      text={playSourceLabel(play.source)}
                      filled={false}
                    />
                  </span>{/snippet}
              </ItemRow>
            </div>
          {/each}
        </div>
      {/each}
      {#if olderError}<div class="plays-notice"><Notice tone="error" urgent>{olderError}</Notice></div>{/if}
      {#if next}<footer>
          <Button variant="secondary" disabled={olderBusy} onclick={() => void older()}>Show more</Button>
          {#if olderBusy}<InlineLoading label="Loading older plays" />{/if}
        </footer>{/if}
    {/if}
  </section>
</div>

<SidePanel
  bind:open={panelOpen}
  title={selected?.title ?? "Unknown song"}
  description={selected ? `${selected.artist ?? "Unknown artist"} · ${formatLocalDateTime(selected.playedAt)}` : ""}
  navigationLabel="play"
  persistenceKey="for-you.history"
  onPrevious={position > 0 && !saving ? () => open(plays[position - 1]) : undefined}
  onNext={position >= 0 && position < plays.length - 1 && !saving ? () => open(plays[position + 1]) : undefined}
>
  {#if selected}
    <form
      id="play-edit-form"
      class="play-form"
      onsubmit={event => {
        event.preventDefault();
        void save();
      }}
    >
      <p class="play-facts">
        <StatePill
          tone={selected.matched ? "ok" : "warn"}
          text={selected.matched ? "Matched to a song" : "Not matched"}
        /><StatePill text={playSourceLabel(selected.source)} filled={false} />
      </p>
      <Field label="Title">
        {#snippet children({ id, describedby })}<Input
            {id}
            aria-describedby={describedby}
            bind:value={draft.title}
            required
            maxlength={500}
            autocomplete="off"
            disabled={saving}
          />{/snippet}
      </Field>
      <Field label="Artist">
        {#snippet children({ id, describedby })}<Input
            {id}
            aria-describedby={describedby}
            bind:value={draft.artist}
            required
            maxlength={500}
            autocomplete="off"
            disabled={saving}
          />{/snippet}
      </Field>
      <Field label="Album" help="Optional. Leave empty when you don't know it.">
        {#snippet children({ id, describedby })}<Input
            {id}
            aria-describedby={describedby}
            bind:value={draft.album}
            maxlength={500}
            autocomplete="off"
            disabled={saving}
          />{/snippet}
      </Field>
      <Field label="Played at" help="In your time zone.">
        {#snippet children({ id, describedby })}<Input
            {id}
            aria-describedby={describedby}
            type="datetime-local"
            bind:value={draft.playedAt}
            required
            disabled={saving}
          />{/snippet}
      </Field>
      <p class="settings-muted play-help">
        A corrected song is matched again, so Recap, taste and mixes count the right one.
      </p>
      {#if saveError || pending.error}<Notice tone="error" urgent>{saveError || pending.error}</Notice>{/if}
    </form>
  {/if}
  {#snippet footer()}{#if selected}<div class="play-footer">
        <Button
          variant="destructive-text"
          disabled={saving || removing}
          onclick={() => {
            removeError = "";
            removeOpen = true;
          }}
        >
          Remove play
        </Button>
        <Button type="submit" form="play-edit-form" disabled={saving || !changed}>{saving ? "Saving…" : "Save"}</Button>
      </div>{/if}{/snippet}
</SidePanel>

<ConfirmDialog
  bind:open={removeOpen}
  title="Remove this play?"
  description={`${selected?.title ?? "This play"} leaves your history, Recap, taste and mixes.`}
  safe="Scrobbles already sent to Last.fm or ListenBrainz stay there."
  confirmLabel="Remove"
  disabled={removing}
  closeOnConfirm={false}
  error={removeError}
  onConfirm={remove}
/>

<style>
  .history-page {
    display: grid;
    min-width: 0;
    gap: var(--section-gap);
  }
  .plays-body {
    padding: var(--space-2) var(--space-6) var(--space-5);
  }
  .plays-day {
    margin: 0;
    border-top: 1px solid var(--color-edge);
    padding: var(--space-3) var(--space-6) var(--space-2);
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
    font-weight: 600;
  }
  .plays-list {
    min-width: 0;
  }
  .plays-list :global(.item-row) {
    padding-inline: var(--space-6);
  }
  .plays-list > div:last-child :global(.item-row) {
    border-bottom: 0;
  }
  .play-pills {
    display: inline-flex;
    flex-wrap: wrap;
    justify-content: flex-end;
    gap: var(--space-1);
  }
  .history-plays footer {
    justify-content: center;
    border-top: 1px solid var(--color-edge);
  }
  .plays-notice {
    padding: var(--space-2) var(--space-6);
  }
  .play-form {
    display: grid;
    gap: var(--space-4);
  }
  .play-facts {
    display: flex;
    flex-wrap: wrap;
    gap: var(--space-2);
    margin: 0;
  }
  .play-help {
    margin: 0;
    font-size: var(--text-sm);
  }
  .play-footer {
    display: flex;
    width: 100%;
    align-items: center;
    justify-content: space-between;
    gap: var(--space-2);
  }
  @media (max-width: 650px) {
    .plays-body {
      padding-inline: var(--space-4);
    }
    .plays-day {
      padding-inline: var(--space-4);
    }
    .plays-list :global(.item-row) {
      padding-inline: var(--space-4);
    }
    .play-pills {
      justify-content: flex-start;
    }
    .plays-notice {
      padding-inline: var(--space-4);
    }
  }
</style>
