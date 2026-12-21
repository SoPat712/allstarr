<script lang="ts">
  import { onMount, tick } from "svelte";
  import { ApiError } from "$lib/api-client";
  import { toast } from "$lib/toasts";
  import { libraryDuplicates, type DuplicateGroup, type QuarantineEntry } from "$lib/library-duplicates";
  import {
    copyAction,
    copyFacts,
    copySummary,
    duplicateEvidence,
    fileName,
    filterCounts,
    filterGroups,
    filterLabels,
    heldEntries,
    groupChip,
    groupPlan,
    groupSubtitle,
    heldState,
    heldSubtitle,
    heldWhen,
    quarantineOutcome,
    quarantinePlan,
    statusItems,
    type DuplicateFilter,
  } from "$lib/library-duplicates-presentation";
  import PageStatus from "./patterns/PageStatus.svelte";
  import FilterSegments from "./patterns/FilterSegments.svelte";
  import ItemRow from "./patterns/ItemRow.svelte";
  import StatePill from "./patterns/StatePill.svelte";
  import RowsSkeleton from "./patterns/RowsSkeleton.svelte";
  import ErrorState from "./patterns/ErrorState.svelte";
  import EmptyState from "./patterns/EmptyState.svelte";
  import SidePanel from "./patterns/SidePanel.svelte";
  import RefreshButton from "./RefreshButton.svelte";
  import { Button } from "./ui/button";

  const id = $props.id();
  let groups = $state<DuplicateGroup[] | null>(null),
    held = $state<QuarantineEntry[] | null>(null);
  let counts = $state({ canQuarantine: 0, leftForYou: 0 });
  let loading = $state(true),
    error = $state(""),
    heldError = $state("");
  let filter = $state<DuplicateFilter>("all");
  let selectedKey = $state<string | null>(null),
    open = $state(false);
  // The group as it was checked just before the confirmation; the confirmation describes exactly this.
  let confirming = $state<DuplicateGroup | null>(null),
    checking = $state(false),
    moving = $state(false),
    actionError = $state("");
  let restoring = $state(new Set<string>());
  let confirmBox = $state<HTMLElement | null>(null);
  let csrf = "";
  let revision = 0;

  const visible = $derived(filterGroups(groups ?? [], filter));
  const heldShown = $derived(heldEntries(held ?? [], filter));
  const selected = $derived(groups?.find(group => group.key === selectedKey) ?? null);
  const selectedIndex = $derived(visible.findIndex(group => group.key === selectedKey));
  const tabCounts = $derived(filterCounts(groups ?? [], held ?? []));
  const plan = $derived(confirming ? quarantinePlan(confirming) : null);
  const status = $derived(statusItems({ groups: groups?.length ?? 0, ...counts }));
  // Totals and filters wait for the duplicate list itself: until then "0 songs" would be a guess, not a count.
  const showTotals = $derived(!(loading && !groups) && Boolean(groups?.length || held?.length));

  async function loadGroups() {
    const current = ++revision;
    try {
      const result = await libraryDuplicates.list();
      if (current !== revision) return;
      groups = result.groups;
      counts = { canQuarantine: result.canQuarantine, leftForYou: result.leftForYou };
      if (result.csrfToken) csrf = result.csrfToken;
      error = "";
      if (selectedKey && !result.groups.some(group => group.key === selectedKey)) {
        open = false;
        confirming = null;
      }
    } catch (cause) {
      if (current === revision)
        error = cause instanceof Error ? cause.message : "The duplicate list could not be loaded.";
    } finally {
      if (current === revision) loading = false;
    }
  }

  async function loadHeld() {
    try {
      const result = await libraryDuplicates.held();
      held = result.entries;
      heldError = "";
      if (result.csrfToken) csrf = result.csrfToken;
    } catch (cause) {
      heldError = cause instanceof Error ? cause.message : "The holding folder list could not be loaded.";
    }
  }

  const refresh = () => Promise.all([loadGroups(), loadHeld()]);

  function openGroup(group: DuplicateGroup) {
    selectedKey = group.key;
    open = true;
    confirming = null;
    actionError = "";
  }

  function closeConfirm() {
    confirming = null;
    actionError = "";
  }

  // Checks the group again first, so the confirmation lists the copies as they are now.
  async function startConfirm() {
    if (!selected || checking) return;
    checking = true;
    actionError = "";
    const key = selected.key;
    try {
      const fresh = await libraryDuplicates.preview(key);
      if (groups) groups = groups.map(group => (group.key === key ? fresh : group));
      if (!groupPlan(fresh).movable) {
        actionError = "Nothing in this group can be moved aside any more. Check again to see the latest list.";
        return;
      }
      confirming = fresh;
      await tick();
      confirmBox?.scrollIntoView({ block: "nearest" });
      confirmBox?.focus();
    } catch (cause) {
      actionError = cause instanceof Error ? cause.message : "This song could not be checked. Try again.";
      if (cause instanceof ApiError && cause.status === 404) void loadGroups();
    } finally {
      checking = false;
    }
  }

  async function quarantine() {
    if (!confirming || !plan || moving) return;
    moving = true;
    actionError = "";
    const group = confirming,
      planned = plan.moves.length;
    try {
      const result = await libraryDuplicates.quarantine(group.key, csrf);
      const outcome = quarantineOutcome(group.title, planned, result.quarantined.length);
      if (outcome.ok) {
        toast.success(outcome.message);
        open = false;
        confirming = null;
      } else {
        actionError = outcome.message;
        confirming = null;
      }
      await refresh();
    } catch (cause) {
      const csrfExpired =
        cause instanceof ApiError && (cause.details as { code?: string } | null)?.code === "duplicates_csrf_required";
      actionError = csrfExpired
        ? "This page was open too long to move files safely. It has been refreshed; check the plan and try again."
        : cause instanceof Error
          ? cause.message
          : "The copies could not be moved. Nothing was changed; try again.";
      if (cause instanceof ApiError && (cause.status === 404 || csrfExpired)) {
        confirming = null;
        await refresh();
      }
    } finally {
      moving = false;
    }
  }

  async function restore(entry: QuarantineEntry) {
    if (restoring.has(entry.id)) return;
    restoring = new Set([...restoring, entry.id]);
    try {
      await libraryDuplicates.restore(entry.id, csrf);
      toast.success(
        `Restored ${entry.title} to ${entry.originalPath}. The media server lists it again after its next library scan.`,
      );
      await refresh();
      // The restored copy leaves Held copies, so focus moves to the next copy to restore, or back to the filters.
      await tick();
      document
        .querySelector<HTMLElement>(
          '[aria-label="Held copies"] [aria-label^="Restore "], [aria-label="Duplicate filters"] [aria-checked="true"]',
        )
        ?.focus();
    } catch (cause) {
      const csrfExpired =
        cause instanceof ApiError && (cause.details as { code?: string } | null)?.code === "duplicates_csrf_required";
      toast.error(
        csrfExpired
          ? "This page was open too long to move files safely. It has been refreshed; choose Restore again."
          : cause instanceof Error
            ? cause.message
            : `${entry.title} could not be restored. Try again.`,
      );
      if (cause instanceof ApiError && (cause.status === 404 || csrfExpired)) await loadHeld();
    } finally {
      const next = new Set(restoring);
      next.delete(entry.id);
      restoring = next;
    }
  }

  onMount(() => {
    void refresh();
    return () => {
      ++revision;
    };
  });
</script>

<section class="dupe-page" class:panel-open={open} aria-label="Duplicate songs">
  <div class="dupe-heading">
    <div>
      <h2>Duplicate songs</h2>
      <p>
        Songs your library holds more than once. One copy of each is kept. Allstarr can move aside only copies it added
        itself, into a holding folder you can restore from; for the rest it tells you what to do. Nothing is deleted.
      </p>
    </div>
    <RefreshButton label="Check again" onrefresh={refresh} />
  </div>
  {#if showTotals}<PageStatus label="Duplicate totals" items={status} />{/if}
  {#if showTotals}<FilterSegments
      bind:value={filter}
      label="Duplicate filters"
      options={filterLabels.map(item => ({ id: item.id, label: item.label, count: tabCounts[item.id] }))}
    />{/if}
  {#snippet heldList(entries: QuarantineEntry[], label: string)}
    <div class="dupe-list" role="list" aria-label={label}>
      {#each entries as entry (entry.id)}{@const state = heldState(entry)}
        <div role="listitem">
          <ItemRow title={entry.title} subtitle={heldSubtitle(entry)}>
            {#snippet chips()}<span class="dupe-meta">{entry.originalPath}</span><span class="dupe-meta">
                {heldWhen(entry)}
              </span>{/snippet}
            {#snippet pill()}<StatePill filled compact tone={state.tone} text={state.label} />{/snippet}
            {#snippet trailing()}{#if !entry.restoredAt}<Button
                  size="sm"
                  variant="outline"
                  class="rounded-full"
                  disabled={restoring.has(entry.id)}
                  aria-label={`Restore ${entry.title}`}
                  onclick={() => void restore(entry)}
                >
                  {restoring.has(entry.id) ? "Restoring…" : "Restore"}
                </Button>{/if}{/snippet}
          </ItemRow>
        </div>
      {/each}
    </div>
  {/snippet}
  {#if filter === "held"}
    {#if heldError}<ErrorState
        administrator
        title="The holding folder list is unavailable"
        detail={heldError}
        onretry={loadHeld}
      />{/if}
    {#if heldShown.length}
      {@render heldList(heldShown, "Held copies")}
      <p class="dupe-note">
        Restoring puts the file back where it was. Playlists, plays and hearts stay with the copy that was kept. Delete
        a held copy yourself from the holding folder once you're sure you don't want it.
      </p>
    {:else if held && !heldError}
      <EmptyState
        title="Nothing in the holding folder"
        description="Copies you move aside wait here, in a hidden folder inside your library folder, until you restore them or delete them yourself. Restored copies are listed under All."
      />
    {/if}
  {:else}
    {#if error}<ErrorState
        administrator
        title="The duplicate list is unavailable"
        detail={error}
        onretry={loadGroups}
      />{/if}
    {#if loading && !groups}<RowsSkeleton count={5} artwork={false} label="Loading duplicate songs" />
    {:else if visible.length}
      <div class="dupe-list" role="list" aria-label="Songs with more than one copy">
        {#each visible as group (group.key)}{@const chip = groupChip(group)}
          <div role="listitem">
            <ItemRow
              title={group.title}
              subtitle={groupSubtitle(group)}
              selected={open && selectedKey === group.key}
              onclick={() => openGroup(group)}
              actionLabel={`Open ${group.title} by ${group.artist || "Unknown artist"}`}
            >
              {#snippet chips()}{#each duplicateEvidence(group) as item (item.id)}<StatePill
                    compact
                    filled={false}
                    text={item.label}
                  />{/each}{/snippet}
              {#snippet pill()}<StatePill filled compact tone={chip.tone} text={chip.label} />{/snippet}
            </ItemRow>
          </div>
        {/each}
      </div>
    {:else if groups && !error}
      {#if groups.length}<EmptyState
          title="No songs here"
          description="Choose All to see every song with more than one copy."
        />
      {:else}<EmptyState
          title="No duplicate songs"
          description="Your library holds each song once. Allstarr compares recording codes (ISRC), MusicBrainz recordings, the audio itself, and title, artist and length. Live takes, remixes, other parts and other discs never count as duplicates."
        />{/if}
    {/if}
    {#if heldShown.length}<section class="dupe-restored" aria-labelledby={`${id}-restored`}>
        <h3 class="sec-label" id={`${id}-restored`}>Restored copies ({heldShown.length.toLocaleString()})</h3>
        {@render heldList(heldShown, "Restored copies")}
      </section>{/if}
  {/if}
</section>

<SidePanel
  bind:open
  title={selected?.title ?? "Duplicate song"}
  description={selected ? groupSubtitle(selected) : ""}
  navigationLabel="song"
  persistenceKey="duplicates"
  wrapTitle
  onPrevious={selectedIndex > 0 ? () => openGroup(visible[selectedIndex - 1]) : undefined}
  onNext={selectedIndex >= 0 && selectedIndex < visible.length - 1
    ? () => openGroup(visible[selectedIndex + 1])
    : undefined}
  onclose={() => {
    selectedKey = null;
    confirming = null;
    actionError = "";
  }}
>
  {#if selected}{@const planned = groupPlan(selected)}
    <div class="dupe-details">
      {#if confirming && plan}
        <section class="dupe-confirm" aria-labelledby={`${id}-confirm`} tabindex="-1" bind:this={confirmBox}>
          <h3 id={`${id}-confirm`}>{plan.title}</h3>
          <ul class="dupe-moves" aria-label="Files that move">
            {#each plan.moves as move (move.id)}
              <li><span>From</span><code>{move.from}</code><span>To</span><code>{move.to}</code></li>
            {/each}
          </ul>
          <p>{plan.where}</p>
          <p>{plan.follows}</p>
          {#if plan.untouched}<p>{plan.untouched}</p>{/if}
          <p class="notice-error notice-safe">✓ {plan.safe}</p>
        </section>
      {/if}
      {#if actionError}<p class="notice-error" role="alert">{actionError}</p>{/if}
      <section aria-labelledby={`${id}-evidence`}>
        <h3 class="sec-label" id={`${id}-evidence`}>Why these are the same song</h3>
        <ul class="dupe-evidence">
          {#each duplicateEvidence(selected) as item (item.id)}<li>
              <StatePill compact filled={false} text={item.label} /><span>{item.detail}</span>
            </li>{/each}
        </ul>
      </section>
      <p class="dupe-plan">
        {planned.movable
          ? `Allstarr can move ${planned.movable === 1 ? "1 copy" : `${planned.movable} copies`} aside.`
          : "Allstarr can't move any of these copies."}{planned.manual
          ? ` ${planned.manual === 1 ? "1 copy is" : `${planned.manual} copies are`} kept for you to decide on.`
          : ""}
      </p>
      <section aria-labelledby={`${id}-copies`}>
        <h3 class="sec-label" id={`${id}-copies`}>Copies, the kept one first</h3>
        <ol class="dupe-copies">
          {#each selected.copies as copy (copy.libraryTrackId)}{@const action = copyAction(copy.action)}
            <li class="dupe-copy" data-action={copy.action}>
              <div class="dupe-copy-head">
                <div>
                  <h4>{fileName(copy.filePath)}</h4>
                  <p>{copySummary(copy)}</p>
                </div>
                <StatePill filled compact tone={action.tone} text={action.label} />
              </div>
              <p class="dupe-reason">{copy.reason}</p>
              <dl class="dupe-facts">
                {#each copyFacts(copy) as fact (fact.label)}<dt>{fact.label}</dt>
                  <dd>{fact.value}</dd>{/each}
              </dl>
            </li>
          {/each}
        </ol>
      </section>
    </div>
  {/if}
  {#snippet footer()}
    {#if selected}
      <div class="dupe-footer">
        {#if confirming && plan}
          <Button size="sm" variant="text" class="rounded-full" disabled={moving} onclick={closeConfirm}>Cancel</Button>
          <Button size="sm" class="rounded-full" disabled={moving} onclick={() => void quarantine()}>
            {moving ? "Moving…" : plan.confirmLabel}
          </Button>
        {:else if groupPlan(selected).movable}
          <Button size="sm" class="rounded-full" disabled={checking} onclick={() => void startConfirm()}>
            {checking
              ? "Checking…"
              : `Move ${groupPlan(selected).movable === 1 ? "1 copy" : `${groupPlan(selected).movable} copies`} aside…`}
          </Button>
        {:else}
          <p class="dupe-footer-note">
            These copies belong to your library, so Allstarr leaves them alone. Each copy above says what to do.
          </p>
        {/if}
      </div>
    {/if}
  {/snippet}
</SidePanel>

<style>
  .dupe-page {
    display: grid;
    min-width: 0;
    align-content: start;
    justify-items: start;
    gap: 18px;
  }
  .dupe-page > :global(*) {
    max-width: 100%;
  }
  .dupe-heading {
    display: flex;
    width: 100%;
    min-width: 0;
    align-items: start;
    justify-content: space-between;
    gap: var(--space-3);
  }
  .dupe-heading > div {
    display: grid;
    min-width: 0;
    flex: 1 1 auto;
    gap: var(--space-1);
  }
  h2 {
    margin: 0;
    font-size: 1.35rem;
    font-weight: 600;
  }
  .dupe-heading p {
    max-width: 44rem;
    margin: 0;
    color: var(--color-ink-muted);
    font-size: var(--text-sm);
    line-height: 1.5;
  }
  .dupe-list {
    width: 100%;
    min-width: 0;
    overflow: hidden;
    border: 1px solid var(--color-edge);
    border-radius: var(--radius-list);
  }
  .dupe-list > [role="listitem"] {
    border-bottom: 1px solid var(--color-edge);
  }
  .dupe-list > [role="listitem"]:last-child {
    border-bottom: 0;
  }
  .dupe-list :global(.item-row) {
    border-bottom: 0;
  }
  .dupe-meta {
    min-width: 0;
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
    line-height: 1.4;
    overflow-wrap: anywhere;
  }
  @media (min-width: 651px) {
    .dupe-meta + .dupe-meta::before {
      content: "· ";
    }
  }
  .dupe-restored {
    display: grid;
    min-width: 0;
    gap: var(--space-2);
  }
  .dupe-note {
    max-width: 44rem;
    margin: 0;
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
    line-height: 1.5;
  }
  .dupe-details {
    display: grid;
    min-width: 0;
    gap: var(--space-4);
  }
  .dupe-details p {
    margin: 0;
  }
  .dupe-confirm {
    display: grid;
    gap: var(--space-3);
    border: 1px solid var(--color-signal);
    border-radius: var(--radius-md);
    padding: var(--space-3) var(--space-4);
    background: color-mix(in srgb, var(--color-signal) 6%, var(--color-panel));
    outline: none;
    font-size: var(--text-sm);
    line-height: 1.5;
  }
  .dupe-confirm:focus-visible {
    box-shadow: 0 0 0 2px var(--focus-ring);
  }
  .dupe-confirm h3 {
    margin: 0;
    color: var(--color-ink);
    font-size: var(--text-md);
    font-weight: 600;
  }
  .dupe-moves {
    display: grid;
    gap: var(--space-2);
    margin: 0;
    padding: 0;
    list-style: none;
  }
  .dupe-moves li {
    display: grid;
    grid-template-columns: 3rem minmax(0, 1fr);
    gap: var(--space-1) var(--space-2);
  }
  .dupe-moves span {
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
    line-height: 1.6;
  }
  code {
    min-width: 0;
    font-size: var(--text-xs);
    line-height: 1.6;
    overflow-wrap: anywhere;
  }
  .dupe-evidence {
    display: grid;
    gap: var(--space-2);
    margin: 0;
    padding: 0;
    list-style: none;
  }
  .dupe-evidence li {
    display: flex;
    min-width: 0;
    flex-wrap: wrap;
    align-items: baseline;
    gap: var(--space-1) var(--space-2);
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
    line-height: 1.5;
  }
  .dupe-plan {
    border-radius: var(--radius-md);
    padding: var(--space-3) var(--space-4);
    background: var(--color-panel-raised);
    font-size: var(--text-sm);
    line-height: 1.5;
  }
  .dupe-copies {
    display: grid;
    gap: var(--space-3);
    margin: 0;
    padding: 0;
    list-style: none;
  }
  .dupe-copy {
    display: grid;
    min-width: 0;
    gap: var(--space-2);
    border: 1px solid var(--color-edge);
    border-radius: var(--radius-md);
    padding: var(--space-3);
  }
  .dupe-copy[data-action="keep"] {
    border-color: color-mix(in srgb, var(--success) 45%, var(--color-edge));
  }
  .dupe-copy-head {
    display: flex;
    min-width: 0;
    align-items: start;
    justify-content: space-between;
    gap: var(--space-2);
  }
  .dupe-copy-head > div {
    min-width: 0;
  }
  .dupe-copy h4 {
    margin: 0;
    color: var(--color-ink);
    font-size: var(--text-sm);
    font-weight: 600;
    line-height: 1.4;
    overflow-wrap: anywhere;
  }
  .dupe-copy-head p {
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
    line-height: 1.4;
  }
  .dupe-reason {
    color: var(--color-ink);
    font-size: var(--text-sm);
    line-height: 1.5;
    overflow-wrap: anywhere;
  }
  .dupe-facts {
    display: grid;
    grid-template-columns: 5.5rem minmax(0, 1fr);
    gap: 6px 12px;
    margin: 0;
    font-size: var(--text-xs);
    line-height: 1.5;
  }
  .dupe-facts dt {
    color: var(--color-ink-muted);
  }
  .dupe-facts dd {
    min-width: 0;
    margin: 0;
    overflow-wrap: anywhere;
  }
  .dupe-footer {
    display: flex;
    width: 100%;
    min-width: 0;
    flex-wrap: wrap;
    align-items: center;
    justify-content: flex-end;
    gap: var(--space-2);
  }
  .dupe-footer-note {
    margin: 0;
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
    line-height: 1.5;
  }
  @media (max-width: 650px) {
    /* On a phone the song gets the whole first line; its chips and state share the next ones. */
    .dupe-list :global(.item-row) {
      padding-right: 36px;
    }
    .dupe-list :global(.row-copy) {
      flex-basis: 100%;
    }
    .dupe-list :global(.row-pill) {
      max-width: none;
    }
    .dupe-list :global(.row-controls) {
      margin-left: auto;
    }
    .dupe-list :global(.item-row .row-chevron) {
      position: absolute;
      top: 50%;
      right: 12px;
      transform: translateY(-50%);
    }
    .dupe-list :global(.row-copy p) {
      white-space: normal;
    }
    .dupe-facts {
      grid-template-columns: minmax(0, 1fr);
      gap: 2px;
    }
    .dupe-facts dd + dt {
      margin-top: 6px;
    }
  }
</style>
