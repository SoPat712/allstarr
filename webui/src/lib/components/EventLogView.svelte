<script lang="ts">
  import { Portal } from "bits-ui";
  import { onMount, tick } from "svelte";
  import { readActivityScope, rememberActivityScope, type ActivityScope } from "$lib/activity-scope";
  import { Button } from "$lib/components/ui/button";
  import SegmentedNav from "$lib/components/SegmentedNav.svelte";
  import EventHistoryFeed from "$lib/components/EventHistoryFeed.svelte";
  import RowsSkeleton from "$lib/components/patterns/RowsSkeleton.svelte";
  import ErrorState from "$lib/components/patterns/ErrorState.svelte";
  import { liveUpdates } from "$lib/live-updates.svelte";

  let {
    administrator = false,
    currentUserId = "",
    initialView = "history",
    initialReportId = "",
    initialJobId = "",
  }: {
    administrator?: boolean;
    currentUserId?: string;
    initialView?: string;
    initialReportId?: string;
    initialJobId?: string;
  } = $props();
  // Follows the requested view; choosing another tab overrides it until the request changes.
  let view = $derived(
    ["history", "plays", ...(administrator ? ["jobs", "tasks", "reports"] : [])].includes(initialView)
      ? initialView
      : "history",
  );
  let scope = $state<ActivityScope>("mine");
  let ready = $state(false);
  let attention = $state(false);
  let mineButton = $state<HTMLButtonElement>();
  let everyoneButton = $state<HTMLButtonElement>();
  let scopeFocus = $state<ActivityScope | null>(null);
  onMount(() => {
    scope = readActivityScope(administrator);
    ready = true;
    const unsubscribe = liveUpdates.subscribe(update => {
      if (administrator && scope === "mine" && update.requiresAdministrator) attention = true;
    });
    return unsubscribe;
  });
  async function chooseScope(next: ActivityScope) {
    scopeFocus = next;
    scope = next;
    attention = false;
    rememberActivityScope(next);
    liveUpdates.setScope(next);
    await tick();
    const button = next === "mine" ? mineButton : everyoneButton;
    if (button?.isConnected) {
      button.focus();
      scopeFocus = null;
    }
  }
  function restoreScopeFocus(button: HTMLButtonElement, id: ActivityScope) {
    void tick().then(() => {
      if (scopeFocus === id && button.isConnected) {
        button.focus();
        scopeFocus = null;
      }
    });
  }
</script>

{#snippet scopeControls()}
  <div class="seg activity-audience" role="group" aria-label="Activity scope">
    <button
      bind:this={mineButton}
      use:restoreScopeFocus={"mine"}
      type="button"
      aria-pressed={scope === "mine"}
      onclick={() => void chooseScope("mine")}
    >
      Mine
    </button>
    <button
      bind:this={everyoneButton}
      use:restoreScopeFocus={"everyone"}
      type="button"
      aria-pressed={scope === "everyone"}
      onclick={() => void chooseScope("everyone")}
    >
      Everyone
    </button>
  </div>
{/snippet}

<div class="activity-content">
  <SegmentedNav
    variant="tabs"
    label="Activity views"
    items={[
      { id: "history", label: "History" },
      { id: "plays", label: "Plays" },
      ...(administrator
        ? [
            { id: "jobs", label: "Jobs" },
            { id: "tasks", label: "Tasks" },
            { id: "reports", label: "Reports" },
          ]
        : []),
    ]}
    active={view}
    onchange={next => {
      scopeFocus = null;
      view = next;
    }}
  />
  {#if administrator && ready}
    <Portal to=".workspace-header > .flex">
      <div class="activity-header-controls">{@render scopeControls()}</div>
    </Portal>
  {/if}
  {#if view !== "reports" && administrator && scope === "mine" && attention}
    <div class="attention-banner" role="status">
      <p><strong>Household work needs attention.</strong> Open Everyone to review failed background work.</p>
      <Button variant="outline" size="sm" onclick={() => void chooseScope("everyone")}>Review household work</Button>
    </div>
  {/if}
  {#if ready}
    {#key `${view}:${scope}:${view === "reports" ? initialReportId : view === "jobs" ? initialJobId : ""}`}
      {#if view === "reports" && administrator}
        {#await import("./ProblemReportsInbox.svelte")}<RowsSkeleton
            label="Loading reports"
          />{:then module}{@const View = module.default}<View {administrator} {initialReportId} />{:catch}<ErrorState
            title="Reports could not be opened."
            onretry={() => window.location.reload()}
          />{/await}
      {:else if view === "tasks"}
        {#await import("./ActivityTasks.svelte")}<RowsSkeleton label="Loading tasks" />{:then module}{@const View =
            module.default}<View {administrator} {scope} />{:catch}<ErrorState
            title="Tasks could not be opened."
            onretry={() => window.location.reload()}
          />{/await}
      {:else if view === "plays"}
        {#await import("./ActivityPlays.svelte")}<RowsSkeleton label="Loading plays" />{:then module}{@const View =
            module.default}<View {administrator} {scope} {currentUserId} />{:catch}<ErrorState
            title="Plays could not be opened."
            onretry={() => window.location.reload()}
          />{/await}
      {:else}
        {#if view === "jobs"}{#await import("./ActivityJobs.svelte")}<RowsSkeleton
              label="Loading jobs"
            />{:then module}{@const View = module.default}<View
              {administrator}
              {scope}
              {initialJobId}
            />{:catch}<ErrorState
              title="Jobs could not be opened."
              onretry={() => window.location.reload()}
            />{/await}{:else}<EventHistoryFeed {administrator} {scope} />{/if}
      {/if}
    {/key}
  {/if}
</div>

<style>
  .activity-content {
    min-width: 0;
  }
  /* Segmented filters and the attention banner keep the control heights they have on every other page. */
  .activity-content :global(:is(button, [data-slot="button"]):not(.seg > *, .attention-banner > *)),
  :global(body:has(.activity-content) [data-side-panel] :is(button, [data-slot="button"])) {
    min-width: 44px;
    min-height: 44px;
  }
  .activity-content :global(.event-summary-copy > :is(strong, small)) {
    white-space: normal;
    overflow-wrap: anywhere;
  }
  .activity-content :global(:is(.event-kind-icon[data-tone], .activity-outcome)) {
    color: var(--activity-ink, var(--md-sys-color-on-surface-variant));
    background: var(--activity-container, var(--md-sys-color-surface-container-highest));
  }
  .activity-content :global(.activity-outcome) {
    max-width: 100%;
    gap: 0.35rem;
    border-color: transparent;
    padding-block: 0.25rem;
    line-height: 1.25;
    white-space: normal;
  }
  .activity-content :global(.activity-outcome svg) {
    flex: none;
  }
  .activity-content :global(:is([data-tone="success"], .badge-success)) {
    --activity-ink: var(--on-success-container);
    --activity-container: var(--success-container);
  }
  .activity-content :global(:is([data-tone="accent"], .badge-accent)) {
    --activity-ink: var(--md-sys-color-on-primary-container);
    --activity-container: var(--md-sys-color-primary-container);
  }
  .activity-content :global(:is([data-tone="warning"], .badge-warning)) {
    --activity-ink: var(--on-warning-container);
    --activity-container: var(--warning-container);
  }
  .activity-content :global(:is([data-tone="danger"], .badge-danger)) {
    --activity-ink: var(--md-sys-color-on-error-container);
    --activity-container: var(--md-sys-color-error-container);
  }

  :global(body:has([data-side-panel])) .activity-content {
    margin-right: var(--side-panel-offset, 0px);
  }
  .activity-header-controls {
    order: -1;
    min-width: 0;
  }
  :global(.workspace-header:has(.activity-header-controls)) {
    flex-wrap: wrap;
  }
  :global(.workspace-header:has(.activity-header-controls) > .flex) {
    min-width: 0;
    flex-wrap: wrap;
  }
  .activity-header-controls :global(button) {
    min-height: 44px;
  }
  .activity-content > :global(.segmented-nav) {
    margin-bottom: var(--space-4);
  }
  /* Matches the attention banner on Home. */
  .attention-banner {
    display: flex;
    align-items: center;
    gap: 12px;
    margin-bottom: var(--space-4);
    padding: 10px 14px;
    border-radius: var(--radius-md);
    background: var(--warning-container);
    color: var(--color-ink);
  }
  .attention-banner p {
    min-width: 0;
    flex: 1;
    margin: 0;
    font-size: var(--text-xs);
  }
  .attention-banner strong {
    color: var(--warning);
  }
  .attention-banner > :global([data-slot="button"]) {
    flex: none;
  }

  @media (max-width: 650px) {
    .attention-banner {
      display: grid;
      gap: 8px;
    }
    .attention-banner > :global([data-slot="button"]) {
      justify-self: start;
    }
  }
  @media (max-width: 760px) {
    :global(.workspace-header:has(.activity-header-controls)) {
      grid-template-columns: minmax(0, 1fr);
      row-gap: var(--space-2);
    }
    :global(.workspace-header:has(.activity-header-controls) > .flex) {
      grid-column: 1;
      grid-row: 2;
      justify-content: space-between;
      width: 100%;
    }
  }
</style>
