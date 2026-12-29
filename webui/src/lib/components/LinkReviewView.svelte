<script lang="ts" generics="R extends LinkRow<S>, S extends LinkService">
  import { onMount, untrack } from "svelte";
  import { home, type ProviderDefinition } from "$lib/api";
  import { countLabel } from "$lib/count-label";
  import { formatCount } from "$lib/intelligence";
  import type { LinkFilter, LinkPage, LinkReview, LinkRow, LinkScope, LinkService } from "$lib/link-review";
  import { createRefreshScheduler, liveUpdates } from "$lib/live-updates.svelte";
  import { findProviderDefinition } from "$lib/sources";
  import { toast } from "$lib/toasts";
  import MatchKindSwitch from "./MatchKindSwitch.svelte";
  import LinkReviewPanel from "./LinkReviewPanel.svelte";
  import MediaArtwork from "./MediaArtwork.svelte";
  import ProviderMark from "./ProviderMark.svelte";
  import SearchField from "./SearchField.svelte";
  import PageStatus from "./patterns/PageStatus.svelte";
  import FilterSegments from "./patterns/FilterSegments.svelte";
  import ItemRow from "./patterns/ItemRow.svelte";
  import StatePill from "./patterns/StatePill.svelte";
  import RowsSkeleton from "./patterns/RowsSkeleton.svelte";
  import EmptyState from "./patterns/EmptyState.svelte";
  import ErrorState from "./patterns/ErrorState.svelte";
  import { Button } from "./ui/button";

  let {
    review,
    albums = false,
    initialSearch = "",
    initialId = "",
  }: { review: LinkReview<R, S>; albums?: boolean; initialSearch?: string; initialId?: string } = $props();
  const { kind, client, words } = untrack(() => review);
  const Many = words.many[0].toUpperCase() + words.many.slice(1);
  let data = $state<LinkPage<R> | null>(null),
    loading = $state(true),
    error = $state("");
  let filter = $state<string>("needs-look"),
    searchInput = $state(untrack(() => initialSearch)),
    search = $state(untrack(() => initialSearch));
  let providers = $state<ProviderDefinition[]>([]);
  let open = $state(false),
    selected = $state<R | null>(null),
    panelLoading = $state(false),
    panelError = $state("");
  let busy = $state(""),
    checking = $state(false),
    loadingMore = $state(false);
  let listRevision = 0,
    panelRevision = 0,
    panelController: AbortController | undefined;
  const rows = $derived(data?.rows ?? []);
  const selectedIndex = $derived(rows.findIndex(row => row.id === selected?.id));
  const counts = $derived(data?.counts);
  const unchecked = $derived(counts?.unchecked ?? 0);

  async function refresh() {
    const revision = ++listRevision;
    try {
      // A refresh keeps the rows already shown, so Load more isn't undone by a live change.
      const page = await client.list(filter as LinkFilter, search, null, Math.min(100, Math.max(50, rows.length)));
      if (revision !== listRevision) return;
      data = page;
      error = "";
      lookAtNew(page);
    } catch (cause) {
      if (revision === listRevision) error = cause instanceof Error ? cause.message : `${Many} could not load.`;
    } finally {
      if (revision === listRevision) loading = false;
    }
  }
  async function more() {
    if (!data?.nextCursor || loadingMore) return;
    const revision = listRevision;
    loadingMore = true;
    try {
      const page = await client.list(filter as LinkFilter, search, data.nextCursor);
      if (revision !== listRevision || !data) return;
      data = {
        ...page,
        rows: [...data.rows, ...page.rows.filter(row => !data!.rows.some(old => old.id === row.id))],
      };
    } catch (cause) {
      toast.error(cause instanceof Error ? cause.message : `More ${words.many} could not load.`);
    } finally {
      loadingMore = false;
    }
  }
  // Albums no check has reached yet are looked at on their own; the button is for looking at all of them again.
  let lookedAtNew = $state(false);
  const looking = $derived(Boolean(data?.checking) || lookedAtNew);
  function lookAtNew(page: LinkPage<R>) {
    if (lookedAtNew || !page.counts.unchecked || page.checking) return;
    lookedAtNew = true;
    void client.review(true).catch(() => (lookedAtNew = false));
  }
  async function openRow(id: string, initial?: R) {
    panelController?.abort();
    const controller = new AbortController(),
      revision = ++panelRevision;
    panelController = controller;
    selected = initial ?? null;
    open = true;
    panelError = "";
    panelLoading = true;
    try {
      const detail = await client.get(id, controller.signal);
      if (revision === panelRevision) selected = detail;
    } catch (cause) {
      if (!controller.signal.aborted && revision === panelRevision)
        panelError = cause instanceof Error ? cause.message : `This ${words.one} could not load.`;
    } finally {
      if (revision === panelRevision) panelLoading = false;
    }
  }
  async function change(service: S, work: () => Promise<R>, message: string) {
    if (!selected || busy) return;
    busy = `${service.providerId}:${review.key(service)}`;
    try {
      selected = await work();
      toast.success(message);
      await refresh();
    } catch (cause) {
      toast.error(cause instanceof Error ? cause.message : "That change could not be saved. Try again.");
    } finally {
      busy = "";
    }
  }
  const answer = (service: S, same: boolean, scope: LinkScope) =>
    change(
      service,
      () => client.set(selected!.id, service, same, scope),
      same
        ? words.nowSame(service.providerName, review.serviceName(service), review.name(selected!))
        : `${service.providerName}'s ${review.serviceName(service)} is kept apart.`,
    );
  const undo = (service: S) =>
    change(service, () => client.undo(selected!.id, service, service.scope ?? "household"), words.undone);
  async function checkAll() {
    if (checking) return;
    checking = true;
    try {
      const result = await client.review();
      toast.success(result.queued ? words.checking : `Allstarr is already checking your ${words.many}.`);
    } catch (cause) {
      toast.error(cause instanceof Error ? cause.message : "The check could not start. Try again.");
    } finally {
      checking = false;
    }
  }

  // Searching updates as you type, once typing pauses.
  $effect(() => {
    const value = searchInput.trim();
    if (value === untrack(() => search)) return;
    const timer = setTimeout(() => {
      search = value;
    }, 350);
    return () => clearTimeout(timer);
  });
  $effect(() => {
    filter;
    search;
    untrack(() => {
      data = null;
      loading = true;
      void refresh();
    });
  });
  const scheduler = createRefreshScheduler(refresh, 250, 5000);
  onMount(() => {
    void home
      .schema()
      .then(schema => (providers = schema.providers))
      .catch(() => {});
    if (initialId) void openRow(initialId);
    const unsubscribe = liveUpdates.subscribe(() => {
      if (document.visibilityState !== "hidden") scheduler.schedule();
    }, 10000);
    return () => {
      ++listRevision;
      ++panelRevision;
      panelController?.abort();
      unsubscribe();
      scheduler.cancel();
    };
  });
</script>

<section class="link-review-page" class:panel-open={open} aria-busy={loading}>
  <header class="link-heading">
    <div class="link-title">
      <h2>Matches</h2>
      <MatchKindSwitch active={kind} {albums} /><Button
        variant="outline"
        size="sm"
        disabled={checking}
        onclick={() => void checkAll()}
      >
        Check all {words.many} again
      </Button>
    </div>
    {#if counts}<PageStatus
        label={kind === "artists" ? "Artist links" : "Album links"}
        items={[
          { label: countLabel(counts.all, `library ${words.one}`), emphasis: true },
          { label: `${formatCount(counts.linked)} linked by ${words.linkedByAny ?? words.linkedBy}` },
          {
            label: `${formatCount(counts.needsLook)} ${counts.needsLook === 1 ? "needs" : "need"} a look`,
            tone: counts.needsLook ? "warn" : "neutral",
          },
          ...(unchecked ? [{ label: `${formatCount(unchecked)} still to check` }] : []),
          { label: `${formatCount(counts.decided)} decided by you`, hideOnPhone: true },
        ]}
      />{/if}
  </header>
  <div class="link-controls">
    <FilterSegments
      bind:value={filter}
      storageKey={`matches.${kind}.filter`}
      label={kind === "artists" ? "Artist filters" : "Album filters"}
      options={[
        { id: "needs-look", label: "Needs a look", count: counts?.needsLook },
        { id: "linked", label: "Linked", count: counts?.linked },
        { id: "decided", label: "By you", count: counts?.decided },
        { id: "apart", label: "Kept apart", count: counts?.apart },
        { id: "all", label: "All", count: counts?.all },
      ]}
    />
    <SearchField
      class="link-search"
      bind:value={searchInput}
      label={`Search ${words.many}`}
      placeholder={`Search ${words.many}`}
      hiddenLabel
    />
  </div>
  {#if error}<ErrorState administrator title={`${Many} could not load`} detail={error} onretry={() => refresh()} />{/if}
  {#if data?.problem && unchecked && !data.checking}<ErrorState
      title="The last check stopped"
      detail={data.problem}
      onretry={checkAll}
    />{/if}
  {#if loading && !data}<RowsSkeleton count={6} />
  {:else if rows.length}
    <div class="link-list" class:round={kind === "artists"}>
      {#each rows as row (row.id)}{@const state = review.pill(row.status)}
        <ItemRow
          title={review.name(row)}
          subtitle={review.summary(row)}
          attention={row.status === "needs-look"}
          selected={open && selected?.id === row.id}
          actionLabel={`Open ${review.name(row)}`}
          onclick={() => openRow(row.id, row)}
        >
          {#snippet leading()}<MediaArtwork
              url={row.imageUrl}
              fallback={review.name(row).trim()[0]?.toUpperCase() ?? "?"}
            />{/snippet}
          {#snippet chips()}{#if row.services.length}<span
                class="services"
                aria-label={`On ${row.services.map(service => service.providerName).join(", ")}`}
              >
                {#each row.services as service (`${service.providerId}:${review.key(service)}`)}<span
                    class:dim={service.state === "candidate" || service.state === "not-same"}
                  >
                    <ProviderMark
                      decorative
                      id={service.providerId}
                      definition={findProviderDefinition(providers, service.providerId)}
                      label={service.providerName}
                    />
                  </span>{/each}
              </span>{/if}{/snippet}
          {#snippet pill()}<StatePill compact tone={state.tone} text={state.text} />{/snippet}
        </ItemRow>
      {/each}
    </div>
    {#if data?.nextCursor}<Button variant="text" disabled={loadingMore} onclick={() => void more()}>
        Load more
      </Button>{/if}
  {:else if !error && data}
    <EmptyState
      title={search
        ? `No ${words.many} match this search`
        : filter === "needs-look"
          ? unchecked
            ? "Nothing needs you so far"
            : "Nothing needs you right now"
          : `No ${words.many} in this filter`}
      description={filter === "needs-look" && !search
        ? unchecked && looking
          ? words.first
          : words.quiet
        : "Try another filter or search."}
    />
  {/if}
</section>
<LinkReviewPanel
  bind:open
  {review}
  row={selected}
  {providers}
  loading={panelLoading}
  error={panelError}
  {busy}
  onanswer={answer}
  onundo={undo}
  onretry={() => selected && openRow(selected.id, selected)}
  onPrevious={selectedIndex > 0 ? () => openRow(rows[selectedIndex - 1].id, rows[selectedIndex - 1]) : undefined}
  onNext={selectedIndex >= 0 && selectedIndex < rows.length - 1
    ? () => openRow(rows[selectedIndex + 1].id, rows[selectedIndex + 1])
    : undefined}
/>

<style>
  .link-review-page {
    display: grid;
    min-width: 0;
    align-content: start;
    gap: var(--space-4);
  }
  .link-heading {
    display: grid;
    gap: var(--space-3);
  }
  .link-title {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: var(--space-3);
  }
  .link-title h2 {
    margin: 0;
    font-size: var(--text-section);
  }
  .link-title > :global(:last-child) {
    margin-left: auto;
  }
  .link-controls {
    display: grid;
    gap: var(--space-3);
    min-width: 0;
  }
  .link-controls :global(.link-search) {
    max-width: 420px;
  }
  .link-list {
    min-width: 0;
    overflow: hidden;
    border: 1px solid var(--color-edge);
    border-radius: var(--radius-list);
  }
  .link-list.round :global(.media-art) {
    border-radius: 50%;
  }
  .services {
    display: inline-flex;
    gap: var(--space-1);
    align-items: center;
  }
  .services :global(.provider-mark) {
    width: 18px;
    height: 18px;
  }
  .services .dim {
    opacity: 0.35;
  }
  @media (max-width: 599px) {
    .link-title:has(:global(.match-kind)) h2 {
      position: absolute;
      width: 1px;
      height: 1px;
      overflow: hidden;
      clip-path: inset(50%);
      white-space: nowrap;
    }
  }
</style>
