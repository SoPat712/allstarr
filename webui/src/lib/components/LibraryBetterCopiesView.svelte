<script lang="ts">
  import { onMount, tick } from "svelte";
  import { ApiError } from "$lib/api-client";
  import { toast } from "$lib/toasts";
  import { libraryBetterCopies, type BetterCopy, type BetterCopyList } from "$lib/library-better-copies";
  import {
    approvalPlan,
    comparison,
    evidence,
    filterCopies,
    filterCounts,
    filterLabels,
    firstFilter,
    qualityChange,
    scanLine,
    stateChip,
    statusItems,
    subtitle,
    type BetterCopyFilter,
  } from "$lib/library-better-copies-presentation";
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

  // Better copies are only proposals: a library file changes only after the person it belongs to approves it here.
  const id = $props.id();
  let list = $state<BetterCopyList | null>(null),
    loading = $state(true),
    error = $state("");
  let filter = $state<BetterCopyFilter>("review"),
    chosenFilter = false;
  let selectedId = $state<string | null>(null),
    open = $state(false);
  let confirming = $state(false),
    working = $state(false),
    scanning = $state(false),
    actionError = $state("");
  let confirmBox = $state<HTMLElement | null>(null);
  let revision = 0;

  const copies = $derived(list?.proposals ?? []);
  const visible = $derived(filterCopies(copies, filter));
  const counts = $derived(filterCounts(copies));
  const selected = $derived(copies.find(copy => copy.id === selectedId) ?? null);
  const selectedIndex = $derived(visible.findIndex(copy => copy.id === selectedId));
  const plan = $derived(selected ? approvalPlan(selected) : null);

  async function load() {
    const current = ++revision;
    try {
      const result = await libraryBetterCopies.list();
      if (current !== revision) return;
      list = result;
      error = "";
      if (!chosenFilter) filter = firstFilter(result.proposals);
      if (selectedId && !result.proposals.some(copy => copy.id === selectedId)) {
        open = false;
        confirming = false;
      }
    } catch (cause) {
      if (current === revision)
        error = cause instanceof Error ? cause.message : "The better copies could not be loaded.";
    } finally {
      if (current === revision) loading = false;
    }
  }

  function openCopy(copy: BetterCopy) {
    selectedId = copy.id;
    open = true;
    confirming = false;
    actionError = "";
  }

  const csrfExpired = (cause: unknown) =>
    cause instanceof ApiError && (cause.details as { code?: string } | null)?.code === "better_copies_csrf_required";

  function failure(cause: unknown, fallback: string) {
    if (csrfExpired(cause))
      return "This page was open too long to change files safely. It has been refreshed; try again.";
    return cause instanceof Error ? cause.message : fallback;
  }

  async function startConfirm() {
    confirming = true;
    actionError = "";
    await tick();
    confirmBox?.scrollIntoView({ block: "nearest" });
    confirmBox?.focus();
  }

  async function decide(action: "approve" | "dismiss" | "restore") {
    if (!selected || !list || working) return;
    working = true;
    actionError = "";
    const copy = selected;
    try {
      await libraryBetterCopies[action](copy.id, list.csrfToken);
      toast.success(
        action === "approve"
          ? `${copy.title} is being replaced. Its new copy is checked before anything moves.`
          : action === "dismiss"
            ? `${copy.title} keeps its current file. It comes back only if a higher quality turns up.`
            : `${copy.title} is back to its original file.`,
      );
      confirming = false;
      if (action !== "restore") open = false;
      await load();
    } catch (cause) {
      actionError = failure(cause, "Nothing was changed. Try again.");
      if (cause instanceof ApiError && (cause.status === 404 || cause.status === 409 || csrfExpired(cause))) {
        confirming = false;
        await load();
      }
    } finally {
      working = false;
    }
  }

  async function scan() {
    if (!list || scanning) return;
    scanning = true;
    try {
      await libraryBetterCopies.scan(list.csrfToken);
      toast.success("Checking your library for better copies. New ones appear here when the check finishes.");
      await load();
    } catch (cause) {
      toast.error(failure(cause, "The check could not start. Try again."));
      if (csrfExpired(cause)) await load();
    } finally {
      scanning = false;
    }
  }

  onMount(() => {
    void load();
    return () => {
      ++revision;
    };
  });
</script>

<section class="better-page" class:panel-open={open} aria-label="Better copies">
  <div class="better-heading">
    <div>
      <h2>Better copies</h2>
      <p>
        Songs in your library a service has in better quality: lossless instead of lossy, or higher resolution. Nothing
        changes until you approve it; the current file then goes to a holding folder you can restore from.
      </p>
      {#if list}<p class="better-scan" role="status">{scanLine(list.scan)}</p>{/if}
    </div>
    <div class="better-actions">
      {#if list?.canScan}<Button
          size="sm"
          variant="outline"
          class="rounded-full"
          disabled={scanning || list.scan.running}
          onclick={() => void scan()}
        >
          {scanning || list.scan.running ? "Checking…" : "Check now"}
        </Button>{/if}
      <RefreshButton label="Refresh" onrefresh={load} />
    </div>
  </div>
  {#if copies.length}<PageStatus label="Better copy totals" items={statusItems(counts)} />{/if}
  {#if copies.length}<FilterSegments
      bind:value={
        () => filter,
        value => {
          filter = value;
          chosenFilter = true;
        }
      }
      label="Better copy filters"
      options={filterLabels.map(item => ({ id: item.id, label: item.label, count: counts[item.id] }))}
    />{/if}
  {#if error}<ErrorState title="Better copies are unavailable" detail={error} onretry={load} />{/if}
  {#if loading && !list}<RowsSkeleton count={5} label="Loading better copies" />
  {:else if visible.length}
    <div class="better-list" role="list" aria-label="Songs with a better copy">
      {#each visible as copy (copy.id)}{@const chip = stateChip(copy)}
        <div role="listitem">
          <ItemRow
            title={copy.title}
            subtitle={subtitle(copy)}
            selected={open && selectedId === copy.id}
            onclick={() => openCopy(copy)}
            actionLabel={`Open ${copy.title} by ${copy.artist || "Unknown artist"}`}
          >
            {#snippet chips()}<StatePill compact filled={false} text={qualityChange(copy)} />{/snippet}
            {#snippet pill()}<StatePill filled compact tone={chip.tone} text={chip.label} />{/snippet}
          </ItemRow>
        </div>
      {/each}
    </div>
  {:else if list && !error}
    {#if copies.length}<EmptyState title="Nothing here" description="Choose another tab to see the rest." />
    {:else}<EmptyState
        title="No better copies found"
        description="Allstarr checks your library once a week for songs a service you use has in better quality: lossless instead of MP3 or AAC, or a higher resolution of the same recording. Live takes, remixes and edits are never offered for a studio song."
      />{/if}
  {/if}
</section>

<SidePanel
  bind:open
  title={selected?.title ?? "Better copy"}
  description={selected ? subtitle(selected) : ""}
  navigationLabel="song"
  persistenceKey="better-copies"
  wrapTitle
  onPrevious={selectedIndex > 0 ? () => openCopy(visible[selectedIndex - 1]) : undefined}
  onNext={selectedIndex >= 0 && selectedIndex < visible.length - 1
    ? () => openCopy(visible[selectedIndex + 1])
    : undefined}
  onclose={() => {
    selectedId = null;
    confirming = false;
    actionError = "";
  }}
>
  {#if selected}{@const chip = stateChip(selected)}
    <div class="better-details">
      {#if confirming && plan}
        <section class="better-confirm" aria-labelledby={`${id}-confirm`} tabindex="-1" bind:this={confirmBox}>
          <h3 id={`${id}-confirm`}>{plan.title}</h3>
          <ol>
            {#each plan.steps as step (step)}<li>{step}</li>{/each}
          </ol>
        </section>
      {/if}
      {#if actionError}<p class="notice-error" role="alert">{actionError}</p>{/if}
      <div class="better-state">
        <StatePill filled compact tone={chip.tone} text={chip.label} />{#if selected.outcome}<span>
            {selected.outcome}
          </span>{/if}
      </div>
      <section aria-labelledby={`${id}-compare`}>
        <h3 class="sec-label" id={`${id}-compare`}>Now and after</h3>
        <dl class="better-compare">
          <dt></dt>
          <dd class="better-col">Now</dd>
          <dd class="better-col">Better copy</dd>
          {#each comparison(selected) as row (row.label)}<dt>{row.label}</dt>
            <dd>{row.now}</dd>
            <dd>{row.after}</dd>{/each}
        </dl>
        <p class="better-reason">{selected.reasonText}</p>
      </section>
      <section aria-labelledby={`${id}-evidence`}>
        <h3 class="sec-label" id={`${id}-evidence`}>Why it's the same song</h3>
        <ul class="better-evidence">
          {#each evidence(selected) as item (item.id)}<li>
              <StatePill compact filled={false} text={item.label} /><span>{item.detail}</span>
            </li>{/each}
        </ul>
      </section>
      <section aria-labelledby={`${id}-file`}>
        <h3 class="sec-label" id={`${id}-file`}>File</h3>
        <p class="better-path"><code>{selected.newFilePath ?? selected.filePath}</code></p>
        {#if selected.state === "proposed" && !selected.replaceable && selected.notReplaceableText}<p
            class="better-note"
          >
            {selected.notReplaceableText}
          </p>{/if}
        {#if selected.state === "proposed" && selected.replaceable && !selected.canApprove}<p class="better-note">
            {selected.approvalFrom === "listener"
              ? `Only ${selected.ownerName ?? "the person who added this song"} can approve it.`
              : "Only an administrator can approve this one."}
          </p>{/if}
      </section>
    </div>
  {/if}
  {#snippet footer()}
    {#if selected}
      <div class="better-footer">
        {#if confirming && plan}
          <Button
            size="sm"
            variant="text"
            class="rounded-full"
            disabled={working}
            onclick={() => {
              confirming = false;
            }}
          >
            Cancel
          </Button>
          <Button size="sm" class="rounded-full" disabled={working} onclick={() => void decide("approve")}>
            {working ? "Approving…" : plan.confirmLabel}
          </Button>
        {:else}
          {#if selected.canDismiss}<Button
              size="sm"
              variant="text"
              class="rounded-full"
              disabled={working}
              onclick={() => void decide("dismiss")}
            >
              Keep current file
            </Button>{/if}
          {#if selected.canRestore}<Button
              size="sm"
              variant="outline"
              class="rounded-full"
              disabled={working}
              onclick={() => void decide("restore")}
            >
              {working ? "Restoring…" : "Restore original"}
            </Button>{/if}
          {#if selected.canApprove}<Button
              size="sm"
              class="rounded-full"
              disabled={working}
              onclick={() => void startConfirm()}
            >
              Replace with better copy…
            </Button>{/if}
        {/if}
      </div>
    {/if}
  {/snippet}
</SidePanel>

<style>
  .better-page {
    display: grid;
    min-width: 0;
    align-content: start;
    justify-items: start;
    gap: 18px;
  }
  .better-page > :global(*) {
    max-width: 100%;
  }
  .better-heading {
    display: flex;
    width: 100%;
    min-width: 0;
    align-items: start;
    justify-content: space-between;
    gap: var(--space-3);
  }
  .better-heading > div:first-child {
    display: grid;
    min-width: 0;
    flex: 1 1 auto;
    gap: var(--space-1);
  }
  .better-actions {
    display: flex;
    flex: 0 0 auto;
    align-items: center;
    gap: var(--space-2);
  }
  h2 {
    margin: 0;
    font-size: 1.35rem;
    font-weight: 600;
  }
  .better-heading p {
    max-width: 44rem;
    margin: 0;
    color: var(--color-ink-muted);
    font-size: var(--text-sm);
    line-height: 1.5;
  }
  .better-heading .better-scan {
    font-size: var(--text-xs);
  }
  .better-list {
    width: 100%;
    min-width: 0;
    overflow: hidden;
    border: 1px solid var(--color-edge);
    border-radius: var(--radius-list);
  }
  .better-list > [role="listitem"] {
    border-bottom: 1px solid var(--color-edge);
  }
  .better-list > [role="listitem"]:last-child {
    border-bottom: 0;
  }
  .better-list :global(.item-row) {
    border-bottom: 0;
  }
  .better-details {
    display: grid;
    min-width: 0;
    gap: var(--space-4);
  }
  .better-details p {
    margin: 0;
  }
  .better-confirm {
    display: grid;
    gap: var(--space-2);
    border: 1px solid var(--color-signal);
    border-radius: var(--radius-md);
    padding: var(--space-3) var(--space-4);
    background: color-mix(in srgb, var(--color-signal) 6%, var(--color-panel));
    outline: none;
    font-size: var(--text-sm);
    line-height: 1.5;
  }
  .better-confirm:focus-visible {
    box-shadow: 0 0 0 2px var(--focus-ring);
  }
  .better-confirm h3 {
    margin: 0;
    color: var(--color-ink);
    font-size: var(--text-md);
    font-weight: 600;
  }
  .better-confirm ol {
    display: grid;
    gap: var(--space-1);
    margin: 0;
    padding-left: 1.2rem;
    list-style: decimal;
  }
  .better-state {
    display: flex;
    min-width: 0;
    flex-wrap: wrap;
    align-items: center;
    gap: var(--space-2);
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
    line-height: 1.5;
  }
  .better-compare {
    display: grid;
    grid-template-columns: 5rem minmax(0, 1fr) minmax(0, 1fr);
    gap: 6px 12px;
    margin: 0 0 var(--space-2);
    font-size: var(--text-sm);
    line-height: 1.5;
  }
  .better-compare dt {
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
  }
  .better-compare dd {
    min-width: 0;
    margin: 0;
    overflow-wrap: anywhere;
  }
  .better-compare .better-col {
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
    font-weight: 600;
  }
  .better-reason,
  .better-note {
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
    line-height: 1.5;
  }
  .better-evidence {
    display: grid;
    gap: var(--space-2);
    margin: 0;
    padding: 0;
    list-style: none;
  }
  .better-evidence li {
    display: flex;
    min-width: 0;
    flex-wrap: wrap;
    align-items: baseline;
    gap: var(--space-1) var(--space-2);
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
    line-height: 1.5;
  }
  .better-path {
    margin-bottom: var(--space-1) !important;
  }
  code {
    min-width: 0;
    font-size: var(--text-xs);
    line-height: 1.6;
    overflow-wrap: anywhere;
  }
  .better-footer {
    display: flex;
    width: 100%;
    min-width: 0;
    flex-wrap: wrap;
    align-items: center;
    justify-content: flex-end;
    gap: var(--space-2);
  }
  @media (max-width: 650px) {
    .better-heading {
      flex-wrap: wrap;
    }
    .better-list :global(.item-row) {
      padding-right: 36px;
    }
    .better-list :global(.row-copy) {
      flex-basis: 100%;
    }
    .better-list :global(.row-pill) {
      max-width: none;
    }
    .better-list :global(.row-controls) {
      margin-left: auto;
    }
    .better-list :global(.item-row .row-chevron) {
      position: absolute;
      top: 50%;
      right: 12px;
      transform: translateY(-50%);
    }
    .better-list :global(.row-copy p) {
      white-space: normal;
    }
    .better-compare {
      grid-template-columns: 4.5rem minmax(0, 1fr) minmax(0, 1fr);
    }
  }
</style>
