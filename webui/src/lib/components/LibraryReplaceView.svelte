<script lang="ts">
  import { onMount } from "svelte";
  import { ApiError } from "$lib/api-client";
  import { home, type MatchTarget, type ProviderDefinition } from "$lib/api";
  import { formatLocalDateTime } from "$lib/dates";
  import { findProviderDefinition, providerDisplayName } from "$lib/sources";
  import { songReplacements, type ReplacementReason, type SongReplacement } from "$lib/song-replacements";
  import { ratingLabel, reasonOptions, replacementChip } from "$lib/song-replacements-presentation";
  import { toast } from "$lib/toasts";
  import ConfirmDialog from "./ConfirmDialog.svelte";
  import ProviderMark from "./ProviderMark.svelte";
  import RefreshButton from "./RefreshButton.svelte";
  import SongReplacementCompare from "./SongReplacementCompare.svelte";
  import SongReplacementStart from "./SongReplacementStart.svelte";
  import DataTable, { type DataColumn } from "./patterns/DataTable.svelte";
  import EmptyState from "./patterns/EmptyState.svelte";
  import ErrorState from "./patterns/ErrorState.svelte";
  import InlineLoading from "./patterns/InlineLoading.svelte";
  import Notice from "./patterns/Notice.svelte";
  import PageHeader from "./patterns/PageHeader.svelte";
  import RowsSkeleton from "./patterns/RowsSkeleton.svelte";
  import SidePanel from "./patterns/SidePanel.svelte";
  import StatePill from "./patterns/StatePill.svelte";
  import { Button } from "./ui/button";

  type Column = "song" | "new" | "state" | "open";
  const columns: DataColumn<Column>[] = [
    { key: "song", label: "Song" },
    { key: "new", label: "New version", wide: true, width: "9rem" },
    { key: "state", label: "Status", wide: true, width: "11.5rem" },
    { key: "open", label: "", srLabel: "Open", align: "end", width: "7.5rem" },
  ];
  // While a file is fetched or moved, the list is read again until it says that this is done.
  const EVERY = 1_500;

  let items = $state<SongReplacement[] | null>(null),
    supported = $state(true),
    providers = $state<ProviderDefinition[]>([]),
    error = $state("");
  let selectedId = $state<string | null>(null),
    starting = $state(false),
    open = $state(false);
  let find = $state(""),
    trackId = $state(""),
    reason = $state<ReplacementReason>("clean"),
    song = $state<MatchTarget | null>(null),
    version = $state<MatchTarget | null>(null);
  let busy = $state(false),
    actionError = $state(""),
    deleting = $state(false);
  let csrf = "",
    revision = 0;

  const selected = $derived(items?.find(item => item.id === selectedId) ?? null);
  const working = $derived(items?.some(item => item.working) ?? false);
  const sourceName = (id: string) => providerDisplayName(providers, id);
  const messageOf = (cause: unknown, fallback: string) => (cause instanceof Error ? cause.message : fallback);

  async function load() {
    const current = ++revision;
    try {
      const result = await songReplacements.list();
      if (current !== revision) return;
      [items, supported, csrf, error] = [result.replacements, result.supported, result.csrfToken, ""];
      if (!supported) open = false;
    } catch (cause) {
      if (current === revision) error = messageOf(cause, "Your replacements could not be loaded.");
    }
  }

  $effect(() => {
    if (!working) return;
    // `items` is read so that each new answer, also one that says the same, sets the next look.
    void items;
    const timer = setTimeout(() => void load(), EVERY);
    return () => clearTimeout(timer);
  });

  function openItem(item: SongReplacement) {
    [selectedId, starting, open, actionError] = [item.id, false, true, ""];
  }

  function openStart(from: { find?: string; trackId?: string; reason?: ReplacementReason; song?: MatchTarget } = {}) {
    [find, trackId, reason, song, version] = [
      from.find ?? "",
      from.trackId ?? "",
      from.reason ?? "clean",
      from.song ?? null,
      null,
    ];
    [selectedId, starting, open, actionError] = [null, true, true, ""];
  }

  const keep = (item: SongReplacement) => {
    items = items?.some(known => known.id === item.id)
      ? items.map(known => (known.id === item.id ? item : known))
      : [item, ...(items ?? [])];
  };

  /** Runs one change and shows what it answers; false when it failed, with the reason in the panel. */
  async function change(act: () => Promise<SongReplacement | void>, fallback: string) {
    if (busy) return false;
    [busy, actionError] = [true, ""];
    // An answer still on its way from before this change would put the old state back.
    ++revision;
    try {
      const item = await act();
      if (item) keep(item);
      return true;
    } catch (cause) {
      const stale =
        cause instanceof ApiError && (cause.details as { code?: string } | null)?.code === "replacements_csrf_required";
      actionError = stale
        ? "This page was open for a long time. It is up to date again now, so try once more."
        : messageOf(cause, fallback);
      if (stale || (cause instanceof ApiError && [404, 409].includes(cause.status))) await load();
      return false;
    } finally {
      busy = false;
    }
  }

  async function start() {
    if (!song || !version?.externalProvider || !version.externalId) return;
    const request = {
      libraryTrackId: song.id,
      providerId: version.externalProvider,
      externalId: version.externalId,
      reason,
    };
    let started: SongReplacement | undefined;
    if (
      await change(
        async () => (started = await songReplacements.start(request, csrf)),
        "That version could not be fetched. Try again.",
      )
    )
      if (started) openItem(started);
  }

  async function discard(item: SongReplacement, another = false) {
    const done = await change(
      async () => void (await songReplacements.discard(item.id, csrf)),
      "It could not be dropped. Try again.",
    );
    if (!done) return;
    items = items?.filter(known => known.id !== item.id) ?? null;
    if (another)
      openStart({
        reason: item.reason,
        song: {
          id: item.libraryTrackId,
          title: item.title,
          artist: item.artist,
          album: item.album,
          isrc: item.old?.isrc,
          durationMilliseconds: item.old?.durationSeconds ? item.old.durationSeconds * 1000 : null,
        },
      });
    else {
      open = false;
      toast.success(`“${item.title}” stays as it was. The new version is gone.`);
    }
  }

  onMount(() => {
    void load();
    void home
      .schema()
      .then(schema => (providers = schema.providers))
      .catch(() => {});
    const query = new URLSearchParams(window.location.hash.split("?", 2)[1] ?? "");
    const asked = query.get("reason");
    if (query.has("find") || query.has("track"))
      openStart({
        find: query.get("find") ?? "",
        trackId: query.get("track") ?? "",
        reason: reasonOptions.find(option => option.value === asked)?.value ?? "clean",
      });
    return () => void ++revision;
  });
</script>

<section class="replace-page" class:panel-open={open} aria-label="Replace songs">
  <PageHeader
    title="Replace songs"
    description="Swap a library song for another version from your sources: the explicit one instead of the clean one, a recording you like better, or a good file for a damaged one. You hear both before anything changes, and your old file is kept until you delete it."
  >
    {#snippet actions()}<RefreshButton label="Refresh" onrefresh={load} />{#if supported}<Button
          onclick={() => openStart()}
        >
          Replace a song
        </Button>{/if}{/snippet}
  </PageHeader>
  {#if error}<ErrorState administrator title="Your replacements are unavailable" detail={error} onretry={load} />{/if}
  {#if !items && !error}<RowsSkeleton count={3} artwork={false} label="Loading your replacements" />
  {:else if items?.length}
    <div class="replace-list">
      <DataTable label="Replaced songs" {columns} minWidth="36rem" fixed>
        <tbody>
          {#each items as item (item.id)}{@const chip = replacementChip(item)}
            <tr aria-label={item.title} aria-current={item.id === selectedId && open ? "true" : undefined}>
              <td>
                <strong>{item.title}</strong><small>{[item.artist, item.album].filter(Boolean).join(" · ")}</small>
                <span class="on-phone"><StatePill compact tone={chip.tone} text={chip.label} /></span>
              </td>
              <td class="wide">
                <span class="service">
                  <ProviderMark
                    id={item.providerId}
                    definition={findProviderDefinition(providers, item.providerId)}
                    decorative
                  />{sourceName(item.providerId)}
                </span>
                {#if item.song.rating}<small>{ratingLabel(item.song.rating)}</small>{/if}
              </td>
              <td class="wide"><StatePill compact tone={chip.tone} text={chip.label} /></td>
              <td class="end">
                <Button
                  size="sm"
                  variant="outline"
                  aria-label={`${item.canReplace ? "Compare" : "Open"} ${item.title}`}
                  onclick={() => openItem(item)}
                >
                  {item.canReplace ? "Compare" : "Open"}
                </Button>
              </td>
            </tr>
          {/each}
        </tbody>
      </DataTable>
    </div>
  {:else if items && !error && !supported}
    <EmptyState
      title="Works with Jellyfin only"
      description="Allstarr can't replace files behind a Subsonic server such as Navidrome."
    />
  {:else if items && !error}
    <EmptyState
      title="Nothing replaced yet"
      description="Found a clean version, a bad recording or a damaged file? Choose Replace a song, then pick the version you want instead."
    />
  {/if}
</section>

<SidePanel
  bind:open
  title={starting ? "Replace a song" : (selected?.title ?? "")}
  description={starting ? undefined : [selected?.artist, selected?.album].filter(Boolean).join(" · ")}
  persistenceKey="replace-songs"
  width={560}
  wrapTitle
  browsable={false}
  onclose={() => {
    [selectedId, starting, actionError] = [null, false, ""];
  }}
>
  <div class="replace-details">
    {#if actionError}<Notice tone="error" urgent>{actionError}</Notice>{/if}
    {#if starting}
      <SongReplacementStart {providers} {find} {trackId} bind:reason bind:song bind:version />
    {:else if selected}
      {#if selected.working}<InlineLoading label={(selected.message ?? "Working on it").replace(/\.$/, "")} />
      {:else if selected.canRetry}<Notice tone="warn">{selected.message}</Notice>
      {:else if selected.state === "ready"}<Notice>
          Listen to both. If you replace your file, the new one gets its place, tags and cover, and yours goes to a
          holding folder where you can get it back.
        </Notice>
      {:else if selected.state === "replaced"}<Notice tone="ok">
          Replaced{selected.replacedAt ? ` on ${formatLocalDateTime(selected.replacedAt)}` : ""}.
          {selected.canUndo ? "Your old file is still in the holding folder." : "Your old file is deleted."}
        </Notice>{/if}
      {#if selected.old && selected.new && !selected.working && !selected.canRetry}
        {#key `${selected.id} ${selected.state} ${selected.oldDeletedAt}`}
          <SongReplacementCompare item={selected} sourceName={sourceName(selected.providerId)} />
        {/key}
      {/if}
    {/if}
  </div>
  {#snippet footer()}
    <div class="replace-footer">
      {#if starting}
        <Button disabled={busy || !song || !version} onclick={() => void start()}>
          {busy ? "Getting it…" : "Get this version"}
        </Button>
      {:else if selected}{@const item = selected}
        {#if item.canReplace}<Button
            disabled={busy}
            onclick={() =>
              void change(() => songReplacements.replace(item.id, csrf), "Your file could not be replaced. Try again.")}
          >
            Replace my file
          </Button>{/if}
        {#if item.canRetry}<Button
            disabled={busy}
            onclick={() => void change(() => songReplacements.retry(item.id, csrf), "It could not be started again.")}
          >
            Try again
          </Button>{/if}
        {#if item.canDiscard && !item.working}<Button
            variant="outline"
            disabled={busy}
            onclick={() => void discard(item, true)}
          >
            Pick another version
          </Button>{/if}
        {#if item.canDiscard}<Button variant="text" disabled={busy} onclick={() => void discard(item)}>
            {item.working ? "Stop" : "Keep my file"}
          </Button>{/if}
        {#if item.canUndo}<Button
            variant="outline"
            disabled={busy}
            onclick={() =>
              void change(() => songReplacements.undo(item.id, csrf), "The old file could not be put back. Try again.")}
          >
            Put my old file back
          </Button>{/if}
        {#if item.canDeleteOld}<Button variant="destructive" disabled={busy} onclick={() => (deleting = true)}>
            Delete the old file
          </Button>{/if}
      {/if}
    </div>
  {/snippet}
</SidePanel>

<ConfirmDialog
  bind:open={deleting}
  title="Delete the old file?"
  description={selected
    ? `The old file of “${selected.title}” is deleted from the holding folder for good. You can't put it back after this.`
    : ""}
  confirmLabel="Delete the old file"
  disabled={busy}
  onConfirm={() => {
    const item = selected;
    if (item)
      void change(() => songReplacements.deleteOld(item.id, csrf), "The old file could not be deleted. Try again.");
  }}
/>

<style>
  .replace-page {
    display: grid;
    min-width: 0;
    align-content: start;
    gap: var(--section-gap);
  }
  .replace-list {
    min-width: 0;
    overflow: hidden;
    border: 1px solid var(--color-edge);
    border-radius: var(--radius-list);
  }
  .replace-list strong {
    font-weight: 600;
  }
  .replace-list :is(strong, small) {
    overflow-wrap: anywhere;
  }
  /* The status has no column of its own there. */
  .on-phone {
    display: none;
    margin-top: var(--space-1);
  }
  @media (max-width: 650px) {
    .on-phone {
      display: block;
    }
  }
  .service {
    display: inline-flex;
    min-width: 0;
    align-items: center;
    gap: var(--space-2);
  }
  .service :global(.provider-mark) {
    width: 1.25rem;
    height: 1.25rem;
    flex: none;
  }
  .replace-details {
    display: grid;
    min-width: 0;
    gap: var(--space-5);
  }
  .replace-footer {
    display: flex;
    min-width: 0;
    flex-wrap: wrap;
    gap: var(--space-2);
  }
</style>
