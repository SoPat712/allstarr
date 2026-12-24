<script lang="ts">
  import { onMount, untrack } from "svelte";
  import { SvelteMap, SvelteSet } from "svelte/reactivity";
  import { activityWork } from "$lib/api";
  import { ApiError } from "$lib/api-client";
  import { adminUrl } from "$lib/admin-url";
  import { countLabel } from "$lib/count-label";
  import { formatCount } from "$lib/intelligence";
  import { checkOutcome } from "$lib/library-damaged-files-presentation";
  import {
    lyricsAndCovers,
    PAGE_SIZE,
    type AlbumsWithoutCover,
    type AlbumWithoutCover,
    type CoverSuggestion,
    type LyricsSuggestion,
    type SongsWithoutLyrics,
    type SongWithoutLyrics,
  } from "$lib/library-lyrics-and-covers";
  import {
    canApprove,
    coverSize,
    coverState,
    lyricsState,
    needsLookup,
    readableLyrics,
    savedMessage,
    saveOutcome,
    songSubtitle,
    timingLabel,
    type MissingFilter,
    type RowState,
    type RowWork,
    type SaveOutcome,
  } from "$lib/library-lyrics-and-covers-presentation";
  import { toast } from "$lib/toasts";
  import CopyButton from "./patterns/CopyButton.svelte";
  import DataTable, { type DataColumn } from "./patterns/DataTable.svelte";
  import EmptyState from "./patterns/EmptyState.svelte";
  import ErrorState from "./patterns/ErrorState.svelte";
  import Facts from "./patterns/Facts.svelte";
  import FilterSegments from "./patterns/FilterSegments.svelte";
  import InlineLoading from "./patterns/InlineLoading.svelte";
  import Notice from "./patterns/Notice.svelte";
  import PageHeader from "./patterns/PageHeader.svelte";
  import RowsSkeleton from "./patterns/RowsSkeleton.svelte";
  import SidePanel from "./patterns/SidePanel.svelte";
  import StatePill from "./patterns/StatePill.svelte";
  import RefreshButton from "./RefreshButton.svelte";
  import SearchField from "./SearchField.svelte";
  import { Button } from "./ui/button";
  import { Checkbox } from "./ui/checkbox";
  import { Textarea } from "./ui/input";

  type Row = SongWithoutLyrics | AlbumWithoutCover;
  const isSong = (row: Row): row is SongWithoutLyrics => "durationMs" in row;

  const songColumns: DataColumn[] = [
    { key: "choose", label: "", srLabel: "Choose", width: "3.5rem" },
    { key: "song", label: "Song" },
    { key: "suggestion", label: "Suggestion", wide: true, width: "13rem" },
  ];
  const albumColumns: DataColumn[] = [
    { key: "album", label: "Album" },
    { key: "folder", label: "Folder", wide: true, width: "42%" },
    { key: "suggestion", label: "Suggestion", wide: true, width: "13rem" },
  ];
  // A few suggestions at a time: listeners' own lyrics and searches go through the same sources.
  const LOOKUPS_AT_ONCE = 2;
  // Saving waits for its turn behind other work, so it is followed for a few minutes and then left to finish by itself.
  const CHECK_EVERY = 3_000,
    CHECK_FOR = 5 * 60_000;

  let filter = $state<MissingFilter>("lyrics");
  let songs = $state<SongsWithoutLyrics | null>(null),
    albums = $state<AlbumsWithoutCover | null>(null);
  let error = $state("");
  let searchInput = $state(""),
    search = $state(""),
    page = $state(1);
  let finding = $state<{ done: number; total: number } | null>(null);
  let open = $state(false),
    selectedId = $state<string | null>(null),
    panelError = $state("");
  const work = new SvelteMap<string, RowWork>();
  const chosen = new SvelteSet<string>();
  // Texts already read on this visit: the list itself comes without them.
  const texts = new Map<string, LyricsSuggestion>();
  let csrf = "",
    revision = 0,
    round = 0;
  const leaving = new AbortController();

  const lyricsShown = $derived(filter === "lyrics");
  const rows = $derived<Row[]>((lyricsShown ? songs?.songs : albums?.albums) ?? []);
  const loaded = $derived(lyricsShown ? songs !== null : albums !== null);
  const total = $derived((lyricsShown ? songs?.total : albums?.total) ?? 0);
  const pages = $derived(Math.max(1, Math.ceil(total / PAGE_SIZE)));
  const selected = $derived(rows.find(row => row.id === selectedId) ?? null);
  const selectedIndex = $derived(rows.findIndex(row => row.id === selectedId));
  const approvable = $derived(
    (songs?.songs ?? []).filter(song => canApprove(song.suggestion, work.get(song.id))).map(song => song.id),
  );
  const chosenCount = $derived(approvable.filter(id => chosen.has(id)).length);
  const unasked = $derived(rows.filter(row => needsLookup(row.suggestion)).length);

  const messageOf = (cause: unknown, fallback: string) => (cause instanceof Error ? cause.message : fallback);
  const codeOf = (cause: unknown) =>
    cause instanceof ApiError ? (cause.details as { code?: string } | null)?.code : undefined;
  const stateOf = (row: Row): RowState | null =>
    isSong(row) ? lyricsState(row.suggestion, work.get(row.id)) : coverState(row.suggestion, work.get(row.id));

  async function load(refresh = false) {
    const current = ++revision;
    try {
      if (filter === "lyrics") {
        const result = await lyricsAndCovers.songs(search, page);
        if (current !== revision) return;
        csrf = result.csrfToken;
        songs = {
          ...result,
          songs: result.songs.map(song => {
            const known = texts.get(song.id);
            // The list has no text, but it knows whether the file can be written now.
            return known && song.suggestion && known.revision === song.suggestion.revision
              ? { ...song, suggestion: { ...song.suggestion, lyrics: known.lyrics } }
              : song;
          }),
        };
      } else {
        const result = await lyricsAndCovers.albums(search, page, refresh);
        if (current !== revision) return;
        albums = result;
      }
      error = "";
      // Asked to look afresh, the list doesn't go on about how an earlier save ended.
      if (refresh) for (const [id, state] of work) if (state !== "looking" && state !== "saving") work.delete(id);
      // The last rows of the last page may have been dealt with.
      if (!rows.length && page > 1 && page > pages) page = pages;
    } catch (cause) {
      if (current === revision) error = messageOf(cause, "The list could not be loaded.");
    }
  }

  function setSuggestion(id: string, suggestion: LyricsSuggestion | CoverSuggestion) {
    const update = <T extends Row>(row: T) => (row.id === id ? { ...row, suggestion } : row);
    if ("canSave" in suggestion) {
      texts.set(id, suggestion);
      if (songs) songs = { ...songs, songs: songs.songs.map(update) as SongWithoutLyrics[] };
    } else if (albums) albums = { ...albums, albums: albums.albums.map(update) as AlbumWithoutCover[] };
  }

  function removeSong(id: string) {
    chosen.delete(id);
    work.delete(id);
    texts.delete(id);
    if (songs?.songs.some(song => song.id === id))
      songs = { ...songs, songs: songs.songs.filter(song => song.id !== id), total: Math.max(0, songs.total - 1) };
    if (selectedId === id) open = false;
  }

  // One suggestion. Whoever asked says what to do about a failure, and about lyrics the song got by itself.
  async function look(row: Row, quiet = false) {
    if (work.get(row.id) === "looking" || work.get(row.id) === "saving") return;
    work.set(row.id, "looking");
    try {
      const suggestion = isSong(row)
        ? await lyricsAndCovers.suggestLyrics(row.id, leaving.signal)
        : await lyricsAndCovers.suggestCover(row.id, leaving.signal);
      if (suggestion.state === "has-lyrics") {
        removeSong(row.id);
        if (!quiet) toast.info(`“${row.title}” has lyrics by now.`);
      } else setSuggestion(row.id, suggestion);
    } finally {
      if (work.get(row.id) === "looking") work.delete(row.id);
    }
  }

  async function findSuggestions() {
    const current = ++round,
      kind = filter,
      waiting = rows.filter(row => needsLookup(row.suggestion) && !work.has(row.id)),
      ids = new Set(waiting.map(row => row.id));
    finding = { done: 0, total: waiting.length };
    const next = async () => {
      while (waiting.length && current === round) {
        await look(waiting.shift()!);
        if (current === round && finding) finding = { ...finding, done: finding.done + 1 };
      }
    };
    try {
      await Promise.all(Array.from({ length: LOOKUPS_AT_ONCE }, next));
      if (current !== round) return;
      const found = rows.filter(row => ids.has(row.id) && row.suggestion?.state === "found").length;
      toast.info(
        kind === "lyrics"
          ? `Found lyrics for ${formatCount(found)} of ${countLabel(ids.size, "song")}.`
          : `Found a cover for ${formatCount(found)} of ${countLabel(ids.size, "album")}.`,
      );
    } catch (cause) {
      if (current !== round || leaving.signal.aborted) return;
      toast.error(messageOf(cause, "The suggestions could not be loaded. Try again."));
    } finally {
      if (current === round) stopFinding();
    }
  }

  function stopFinding() {
    ++round;
    finding = null;
  }

  function openRow(row: Row) {
    selectedId = row.id;
    open = true;
    panelError = "";
    if (needsLookup(row.suggestion) || (isSong(row) && row.suggestion?.state === "found" && !row.suggestion.lyrics))
      void lookInPanel(row);
  }

  async function lookInPanel(row: Row) {
    panelError = "";
    try {
      await look(row);
    } catch (cause) {
      if (selectedId === row.id && !leaving.signal.aborted)
        panelError = messageOf(cause, "The suggestion could not be loaded. Try again.");
    }
  }

  function toggle(id: string) {
    if (!chosen.delete(id)) chosen.add(id);
  }

  function toggleAll() {
    const every = chosenCount === approvable.length;
    for (const id of approvable) every ? chosen.delete(id) : chosen.add(id);
  }

  const wait = (milliseconds: number) =>
    new Promise<void>(resolve => {
      const timer = setTimeout(resolve, milliseconds);
      leaving.signal.addEventListener("abort", () => (clearTimeout(timer), resolve()), { once: true });
    });

  async function approve(targets: SongWithoutLyrics[]) {
    const queued: { song: SongWithoutLyrics; jobId: string }[] = [],
      refusals = new Set<string>();
    for (const song of targets) {
      work.set(song.id, "saving");
      chosen.delete(song.id);
    }
    for (const [index, song] of targets.entries()) {
      try {
        const { jobId } = await lyricsAndCovers.approveLyrics(song.id, song.suggestion!.revision!, csrf);
        queued.push({ song, jobId });
      } catch (cause) {
        if (leaving.signal.aborted) return;
        work.delete(song.id);
        const code = codeOf(cause);
        if (code === "lyrics_covers_csrf_required") {
          // Nothing after this one would be taken either.
          for (const rest of targets.slice(index)) work.delete(rest.id);
          refusals.add("This page was open too long to save safely. It has been refreshed; approve the lyrics again.");
          await load();
          break;
        }
        refusals.add(messageOf(cause, `The lyrics for “${song.title}” could not be saved. Try again.`));
        if (code === "has-lyrics" || (cause instanceof ApiError && cause.status === 404)) removeSong(song.id);
        else if (code === "unreachable" || code === "read-only") await look(song, true).catch(() => undefined);
        else if (code === "changed") {
          texts.delete(song.id);
          if (songs)
            songs = {
              ...songs,
              songs: songs.songs.map(item => (item.id === song.id ? { ...item, suggestion: null } : item)),
            };
        }
      }
    }
    for (const message of refusals) toast.error(message);
    if (queued.length) await follow(queued);
  }

  // The work runs in the order it was approved, so only the first song still open is asked about.
  async function follow(queued: { song: SongWithoutLyrics; jobId: string }[]) {
    const ended: { song: SongWithoutLyrics; outcome: SaveOutcome }[] = [],
      until = Date.now() + CHECK_FOR;
    try {
      for (let pause = 1_000; queued.length && Date.now() < until; pause = CHECK_EVERY) {
        await wait(pause);
        while (queued.length) {
          if (leaving.signal.aborted) return;
          const { song, jobId } = queued[0];
          const { job } = await activityWork.detail(jobId, "", "", leaving.signal),
            state = checkOutcome(job.state);
          if (state === "waiting") break;
          queued.shift();
          const outcome = saveOutcome(state === "finished", job.lastErrorCode);
          ended.push({ song, outcome });
          if (outcome === "saved") removeSong(song.id);
          else if (outcome === "own") work.delete(song.id);
          else work.set(song.id, outcome);
        }
      }
    } catch {
      // The songs whose outcome couldn't be read are still being saved, as the message says.
      if (leaving.signal.aborted) return;
    }
    for (const { song } of queued) work.delete(song.id);
    const { kind, message } = savedMessage([
      ...ended.map(({ song, outcome }) => ({ title: song.title, outcome })),
      ...queued.map(({ song }) => ({ title: song.title, outcome: "waiting" as const })),
    ]);
    toast[kind](message);
    // What was suggested may not fit any more: the song's file holds lyrics now, or can't be written to.
    for (const { song, outcome } of ended) {
      if (outcome !== "own" && outcome !== "file-only" && outcome !== "read-only") continue;
      await look(song, true).catch(() => undefined);
      if (outcome !== "own" && !work.has(song.id)) work.set(song.id, outcome);
    }
    // The next songs move up into the places that came free.
    if (
      !leaving.signal.aborted &&
      filter === "lyrics" &&
      ended.some(({ outcome }) => outcome === "saved" || outcome === "own")
    )
      await load();
  }

  function approveSelected() {
    if (!selected || !isSong(selected)) return;
    void approve([selected]);
    open = false;
  }
  const approveChosen = () =>
    void approve((songs?.songs ?? []).filter(song => chosen.has(song.id) && approvable.includes(song.id)));

  // Searching updates as you type, once typing pauses.
  $effect(() => {
    const value = searchInput.trim();
    if (value === untrack(() => search)) return;
    const timer = setTimeout(() => {
      search = value;
      page = 1;
    }, 350);
    return () => clearTimeout(timer);
  });
  $effect(() => {
    filter;
    search;
    page;
    untrack(() => {
      stopFinding();
      chosen.clear();
      open = false;
      error = "";
      if (filter === "lyrics") songs = null;
      else albums = null;
      void load();
    });
  });
  onMount(() => () => {
    ++revision;
    ++round;
    leaving.abort();
  });
</script>

{#snippet suggestionCell(row: Row)}{@const state = stateOf(row)}
  {#if state}<StatePill compact tone={state.tone} text={state.label} />{#if state.detail}<small>
        {state.detail}
      </small>{/if}{:else}<span class="unasked">Not looked for yet</span>{/if}
{/snippet}

<section class="missing-page" class:panel-open={open} aria-label="Lyrics and covers">
  <PageHeader
    title="Lyrics and covers"
    description="Library songs without lyrics and albums without a cover. Allstarr looks for a suggestion only when you ask for one, and changes nothing until you approve it."
  >
    {#snippet actions()}<RefreshButton label="Refresh" onrefresh={() => load(true)} />{/snippet}
  </PageHeader>
  <FilterSegments
    value={filter}
    onchange={value => {
      filter = value as MissingFilter;
      page = 1;
    }}
    label="What is missing"
    options={[
      { id: "lyrics", label: "No lyrics", count: songs?.supported ? songs.total : undefined },
      { id: "covers", label: "No cover", count: albums?.total },
    ]}
  />
  {#if error}<ErrorState administrator title="The list is unavailable" detail={error} onretry={() => load()} />{/if}
  {#if lyricsShown && songs && !songs.supported}
    <EmptyState
      title="Your media server doesn't say which songs have lyrics"
      description="Subsonic servers have no way to tell Allstarr, so only albums without a cover can be listed here."
    />
  {:else}
    {#if lyricsShown && songs?.notRead}<Notice>
        {countLabel(songs.notRead, "song")}
        {songs.notRead === 1 ? "hasn't" : "haven't"} been checked for lyrics yet. The next library scan does that.
      </Notice>{/if}
    {#if !lyricsShown && albums?.server === "subsonic"}<Notice>
        Some Subsonic servers, such as Navidrome, name a picture for every album, so their albums never show up here.
      </Notice>{/if}
    {#if rows.length || search || searchInput}<div class="missing-tools">
        <SearchField
          class="missing-search"
          bind:value={searchInput}
          label={lyricsShown ? "Search songs" : "Search albums"}
          placeholder={lyricsShown ? "Search songs" : "Search albums"}
          hiddenLabel
        />
        {#if finding}<span role="status">
            Looking for suggestions, {formatCount(finding.done)} of {formatCount(finding.total)}
          </span>
          <Button variant="outline" onclick={stopFinding}>Stop</Button>
        {:else if unasked}<Button variant="outline" onclick={() => void findSuggestions()}>Find suggestions</Button>
        {/if}
        {#if lyricsShown && approvable.length}<Button disabled={!chosenCount} onclick={approveChosen}>
            {chosenCount ? `Approve ${formatCount(chosenCount)} selected` : "Approve selected"}
          </Button>{/if}
      </div>{/if}
    {#if !loaded && !error}<RowsSkeleton
        count={6}
        artwork={false}
        label={lyricsShown ? "Loading songs without lyrics" : "Loading albums without a cover"}
      />
    {:else if rows.length}
      <div class="missing-results">
        {#if lyricsShown && approvable.length}<label class="choose-all">
            <Checkbox
              checked={chosenCount === approvable.length}
              indeterminate={chosenCount > 0 && chosenCount < approvable.length}
              onCheckedChange={toggleAll}
            /> Select every song with a suggestion
          </label>{/if}
        <div class="missing-list">
          <DataTable
            label={lyricsShown ? "Songs without lyrics" : "Albums without a cover"}
            columns={lyricsShown ? songColumns : albumColumns}
            fixed
          >
            <tbody>
              {#each rows as row (row.id)}
                <tr aria-label={row.title} class:selected={open && row.id === selectedId}>
                  {#if isSong(row)}<td>
                      <span class="table-control">
                        <Checkbox
                          checked={chosen.has(row.id)}
                          disabled={!approvable.includes(row.id)}
                          onCheckedChange={() => toggle(row.id)}
                          aria-label={`Select ${row.title}`}
                        />
                      </span>
                    </td>{/if}
                  <td>
                    <button
                      type="button"
                      class="row-button"
                      aria-label={`Open ${row.title}`}
                      onclick={() => openRow(row)}
                    >
                      {row.title}<small>{isSong(row) ? songSubtitle(row) : row.artist || "Unknown artist"}</small>
                    </button>
                    <!-- Phones have no room for the column. -->
                    <span class="phone-suggestion">{@render suggestionCell(row)}</span>
                  </td>
                  {#if !isSong(row)}<td class="wide"><small>{row.folder ?? ""}</small></td>{/if}
                  <td class="wide">{@render suggestionCell(row)}</td>
                </tr>
              {/each}
            </tbody>
          </DataTable>
        </div>
      </div>
      {#if pages > 1}<nav class="missing-pages" aria-label="Pages">
          <span>{countLabel(total, lyricsShown ? "song" : "album")}</span>
          <div>
            <Button variant="text" disabled={page <= 1} onclick={() => (page -= 1)}>Previous</Button><span>
              Page {formatCount(page)} of {formatCount(pages)}
            </span><Button variant="text" disabled={page >= pages} onclick={() => (page += 1)}>Next</Button>
          </div>
        </nav>{/if}
    {:else if !error}
      {#if search}<EmptyState
          title={lyricsShown ? "No songs match this search" : "No albums match this search"}
          description="Try another title or artist."
        />
      {:else if !lyricsShown}<EmptyState
          title="Every album has a cover"
          description="Your media server has a picture for all of them."
        />
      {:else}<EmptyState
          title={songs?.notRead ? "No songs without lyrics so far" : "Every song has lyrics"}
          description="Allstarr goes by your media server's last library scan."
        />{/if}
    {/if}
  {/if}
</section>

<SidePanel
  bind:open
  title={selected?.title ?? "Suggestion"}
  description={selected ? (isSong(selected) ? songSubtitle(selected) : selected.artist || "Unknown artist") : ""}
  navigationLabel={lyricsShown ? "song" : "album"}
  persistenceKey="lyrics-and-covers"
  wrapTitle
  onPrevious={selectedIndex > 0 ? () => openRow(rows[selectedIndex - 1]) : undefined}
  onNext={selectedIndex >= 0 && selectedIndex < rows.length - 1 ? () => openRow(rows[selectedIndex + 1]) : undefined}
  footer={selected?.suggestion?.state !== "found" ? undefined : isSong(selected) ? songFooter : coverFooter}
>
  {#if selected}{@const row = selected}
    <div class="missing-details">
      {#if panelError}<ErrorState
          administrator
          title="No suggestion yet"
          detail={panelError}
          onretry={() => lookInPanel(row)}
        />
      {:else if work.get(row.id) === "looking"}<InlineLoading
          label={isSong(row) ? "Looking for lyrics" : "Looking for a cover"}
        />
      {:else if isSong(row) && row.suggestion?.state === "found"}{@render lyricsFound(row.suggestion)}
      {:else if !isSong(row) && row.suggestion?.state === "found"}{@render coverFound(row, row.suggestion)}
      {:else}
        <EmptyState
          title={row.suggestion?.state === "pending" ? "Not every service has answered" : "Nothing found"}
          description={row.suggestion?.state === "pending"
            ? "Look again in a moment."
            : isSong(row)
              ? "None of your lyrics sources has this song. It may be an instrumental."
              : "None of your services has a cover for this album."}
        >
          {#snippet action()}<Button variant="outline" onclick={() => void lookInPanel(row)}>
              Look again
            </Button>{/snippet}
        </EmptyState>
      {/if}
    </div>
  {/if}
</SidePanel>

{#snippet lyricsFound(suggestion: LyricsSuggestion)}
  {#if suggestion.saveProblem === "read-only"}<Notice tone="warn" title="Allstarr can't write in this song's folder">
      It is mounted read-only or belongs to another user. Give Allstarr write access, then refresh this list.
    </Notice>
  {:else if !suggestion.canSave}<Notice tone="warn" title="Allstarr can't reach this song's file">
      Add its music folder under Settings → Library, then refresh this list.
    </Notice>{/if}
  <Facts
    items={[
      { label: "Source", value: suggestion.source },
      { label: "Timing", value: timingLabel(suggestion.timing) },
    ]}
  />
  <Textarea
    aria-label="Suggested lyrics"
    class="missing-lyrics"
    readonly
    rows={Math.min(18, Math.max(6, (suggestion.lyrics ?? "").split("\n").length + 1))}
    value={readableLyrics(suggestion.lyrics ?? "")}
  />
  <p class="missing-note">
    {suggestion.sourceId === "file"
      ? "Your media server doesn't show these lyrics yet. Approving hands them to it; the file stays as it is."
      : "Approving saves these lyrics in the song's own file and hands them to your media server."}
  </p>
{/snippet}

{#snippet songFooter()}
  {#if selected && isSong(selected)}
    <Button disabled={!canApprove(selected.suggestion, work.get(selected.id))} onclick={approveSelected}>
      {work.get(selected.id) === "saving" ? "Saving…" : "Approve these lyrics"}
    </Button>
  {/if}
{/snippet}

{#snippet coverFooter()}
  {#if selected && !isSong(selected) && selected.suggestion}{@const cover = selected.suggestion}
    <div class="missing-actions">
      {#if selected.folder}<CopyButton
          value={selected.folder}
          label="Copy the album's folder"
          text="Copy folder"
        />{/if}
      <Button href={adminUrl(lyricsAndCovers.coverUrl(selected.id, cover.revision, true))} download={cover.fileName}>
        Save picture
      </Button>
    </div>
  {/if}
{/snippet}

{#snippet coverFound(album: AlbumWithoutCover, cover: CoverSuggestion)}
  <img
    class="missing-cover"
    src={adminUrl(lyricsAndCovers.coverUrl(album.id, cover.revision))}
    alt={`Suggested cover for ${album.title}`}
    width={cover.width}
    height={cover.height}
  />
  <Facts
    items={[
      { label: "Source", value: cover.source },
      { label: "Found as", value: [cover.title, cover.artist].filter(Boolean).join(" by ") },
      { label: "Size", value: coverSize(cover) },
      { label: "Album folder", value: album.folder, code: true },
    ]}
  />
  <section aria-label="Add this cover">
    <p>Allstarr doesn't change the covers of albums you already have, so this part is up to you:</p>
    <ol>
      <li>Save the picture.</li>
      <li>Put it in the album's folder as <code>{cover.fileName}</code>.</li>
      <li>Scan your library again.</li>
    </ol>
    {#if albums?.server === "jellyfin"}<p>
        Or upload it in Jellyfin: open the album, then choose Edit images from its menu.
      </p>{/if}
  </section>
{/snippet}

<style>
  .missing-page {
    display: grid;
    min-width: 0;
    align-content: start;
    gap: var(--section-gap);
  }
  .missing-tools {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: var(--space-3);
    font-size: var(--text-sm);
  }
  .missing-tools :global(.missing-search) {
    flex: 1 1 240px;
    max-width: 420px;
  }
  .choose-all {
    display: inline-flex;
    width: fit-content;
    min-height: 44px;
    align-items: center;
    gap: var(--space-3);
    padding-inline-start: var(--space-4);
    cursor: pointer;
    font-size: var(--text-sm);
  }
  .missing-results {
    display: grid;
    min-width: 0;
    gap: var(--space-1);
  }
  .missing-list {
    min-width: 0;
    overflow: hidden;
    border: 1px solid var(--color-edge);
    border-radius: var(--radius-list);
  }
  .phone-suggestion {
    display: none;
  }
  .missing-list :is(button, small) {
    overflow-wrap: anywhere;
  }
  .missing-list button small {
    font-weight: 400;
  }
  .missing-list .selected {
    background: var(--color-panel-raised);
  }
  .unasked {
    color: var(--color-ink-muted);
  }
  .missing-pages {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    justify-content: space-between;
    gap: var(--space-2);
    color: var(--color-ink-muted);
    font-size: var(--text-sm);
  }
  .missing-details {
    display: grid;
    min-width: 0;
    gap: var(--space-4);
  }
  .missing-details :is(p, ol) {
    margin: 0;
    font-size: var(--text-sm);
  }
  .missing-details ol {
    margin-block: var(--space-2);
    padding-inline-start: var(--space-5);
    list-style: decimal;
  }
  /* Lyrics read as lines of a song: a little more leading, long lines wrap. */
  .missing-details :global(.missing-lyrics) {
    white-space: pre-wrap;
    overflow-wrap: anywhere;
    line-height: 1.65;
  }
  .missing-details .missing-note {
    color: var(--color-ink-muted);
  }
  .missing-cover {
    width: 100%;
    max-width: 320px;
    height: auto;
    border-radius: var(--radius-list);
  }
  .missing-actions {
    display: flex;
    flex-wrap: wrap;
    justify-content: flex-end;
    gap: var(--space-2);
  }
  @media (max-width: 650px) {
    .phone-suggestion {
      display: block;
      padding-block: var(--space-1);
    }
  }
</style>
