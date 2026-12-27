<!--
  Picks what to replace and with what: a library song, what is wrong with it, and a version from the services. It stays
  on the page while versions are compared, so another one is a click away. Nothing in the library changes here; picking
  a version only gets it, to be heard next to the file somebody has.
-->
<script lang="ts">
  import { onDestroy, onMount, untrack } from "svelte";
  import { Search } from "@lucide/svelte";
  import { matchReview, sources, type MatchTarget, type ProviderDefinition, type ProviderQuality } from "$lib/api";
  import {
    songReplacements,
    type ReplacementFile,
    type ReplacementReason,
    type VersionSound,
  } from "$lib/song-replacements";
  import {
    expectedSize,
    fileNotes,
    mayBeExplicit,
    orderVersions,
    reasonOptions,
    soundLabel,
    sourcesWithoutDownloads,
    versionKey,
    versionNotes,
  } from "$lib/song-replacements-presentation";
  import { canonicalProviderId, findProviderDefinition, providerDisplayName } from "$lib/sources";
  import MediaArtwork from "./MediaArtwork.svelte";
  import ProviderMark from "./ProviderMark.svelte";
  import ChoiceGroup from "./patterns/ChoiceGroup.svelte";
  import Field from "./patterns/Field.svelte";
  import InlineLoading from "./patterns/InlineLoading.svelte";
  import Notice from "./patterns/Notice.svelte";
  import StatePill from "./patterns/StatePill.svelte";
  import { Button } from "./ui/button";
  import { Input } from "./ui/input";

  let {
    providers,
    find = "",
    trackId = "",
    reason = $bindable("clean"),
    song = $bindable(null),
    version = null,
    fetched = null,
    locked = false,
    onpick,
  }: {
    providers: ProviderDefinition[];
    /** Words to look the song up with, and its row when it is known. */
    find?: string;
    trackId?: string;
    reason?: ReplacementReason;
    song?: MatchTarget | null;
    /** The version that is picked, and its file once it is here. */
    version?: MatchTarget | null;
    fetched?: ReplacementFile | null;
    /** Set while a version waits for this song: another song then needs that one dropped first. */
    locked?: boolean;
    onpick: (version: MatchTarget) => void;
  } = $props();

  // Also how many services are asked what they would send, so it stays small.
  const SHOWN = 4,
    AT_ONCE = 3;
  const uid = $props.id();
  let songQuery = $state(""),
    songs = $state<MatchTarget[] | null>(null),
    songsLoading = $state(false),
    songsError = $state("");
  let versionQuery = $state(""),
    found = $state<MatchTarget[] | null>(null),
    versionsLoading = $state(false),
    versionsError = $state(""),
    showAll = $state(false);
  let mine = $state<ReplacementFile | null>(null),
    sounds = $state<Record<string, VersionSound | null>>({}),
    usual = $state<Record<string, ProviderQuality>>({}),
    away = $state<ReadonlySet<string>>(new Set());
  let songSearch = 0,
    versionSearch = 0;
  const asking = new Set<string>(),
    leaving = new AbortController();

  // The file itself knows its length and code better than the library's entry for it.
  const known = $derived(
    song && {
      ...song,
      isrc: song.isrc || mine?.isrc,
      durationMilliseconds: mine?.durationSeconds ? mine.durationSeconds * 1000 : song.durationMilliseconds,
    },
  );
  const lossless = $derived(new Set(Object.keys(usual).filter(id => usual[id].lossless)));
  const versions = $derived(known && found ? orderVersions(known, found, reason, { away, lossless }) : []);
  // The one that is picked stays in sight, wherever the order puts it.
  const listed = $derived(
    showAll
      ? versions
      : versions.filter((item, index) => index < SHOWN || (version && versionKey(item) === versionKey(version))),
  );
  // Once a version is here, the comparison says it about that one.
  const already = $derived(reason === "clean" && known != null && !fetched && mayBeExplicit(known, versions));
  const messageOf = (cause: unknown, fallback: string) => (cause instanceof Error ? cause.message : fallback);
  const subtitle = (item: MatchTarget) => [item.artist || "Unknown artist", item.album].filter(Boolean).join(" · ");

  async function findSongs(known = "") {
    const query = songQuery.trim(),
      current = ++songSearch;
    if (query.length < 2) return;
    songsLoading = true;
    songsError = "";
    try {
      const { tracks } = await matchReview.searchLocal(query, "");
      if (current !== songSearch) return;
      songs = tracks;
      const same = known ? tracks.find(item => item.id === known) : undefined;
      if (same) choose(same);
    } catch (cause) {
      if (current === songSearch) songsError = messageOf(cause, "Your library could not be searched.");
    } finally {
      if (current === songSearch) songsLoading = false;
    }
  }

  function choose(item: MatchTarget) {
    song = item;
    mine = null;
    songReplacements
      .file(item.id, leaving.signal)
      .then(file => {
        if (song?.id === item.id) mine = file;
      })
      // The versions are worth showing without it; picking one says what is wrong with the file.
      .catch(() => {});
    versionQuery = [item.title, item.artist].filter(Boolean).join(" ");
    void findVersions();
  }

  async function findVersions() {
    const query = versionQuery.trim(),
      current = ++versionSearch;
    if (query.length < 2) return;
    [versionsLoading, versionsError, found, showAll] = [true, "", null, false];
    try {
      const { tracks } = await matchReview.searchProviders(query, "");
      if (current === versionSearch) found = tracks;
    } catch (cause) {
      if (current === versionSearch) versionsError = messageOf(cause, "Your sources could not be searched.");
    } finally {
      if (current === versionSearch) versionsLoading = false;
    }
  }

  // Asks what each version in sight really is, a few services at a time and never one service twice at once.
  $effect(() => {
    const busy = new Set([...asking].map(key => key.split(" ", 1)[0]));
    for (const item of listed) {
      const key = versionKey(item),
        provider = item.externalProvider!;
      if (asking.size >= AT_ONCE) return;
      if (key in sounds || asking.has(key) || busy.has(provider)) continue;
      asking.add(key);
      busy.add(provider);
      void songReplacements
        .sound(provider, item.externalId!, leaving.signal)
        .catch(() => null)
        .then(sound => {
          asking.delete(key);
          if (!leaving.signal.aborted) sounds = { ...sounds, [key]: sound };
        });
    }
  });
  onDestroy(() => leaving.abort());

  // A version that was fetched keeps what its file turned out to be, also after another one is picked.
  $effect(() => {
    if (version && fetched) sounds = { ...untrack(() => sounds), [versionKey(version)]: fetched };
  });

  /** What a version is: known from its service or its file, otherwise what that source usually sends. */
  function facts(item: MatchTarget) {
    const sound = sounds[versionKey(item)],
      source = canonicalProviderId(item.externalProvider ?? ""),
      quality = usual[source];
    if (sound) return { sound: soundLabel(sound), notes: versionNotes(known!, item, sound.size) };
    if (away.has(source)) return { sound: "Can't download right now", notes: versionNotes(known!, item) };
    const size = expectedSize(mine, quality, item.durationMilliseconds);
    return { sound: quality ? `Usually ${quality.typical}` : "", notes: versionNotes(known!, item, size, true) };
  }

  onMount(() => {
    void sources
      .scores()
      .then(({ providers: scored }) => {
        usual = Object.fromEntries(
          scored.flatMap(score => (score.quality ? [[canonicalProviderId(score.providerId), score.quality]] : [])),
        );
      })
      // Without it the rows only lack what a source usually sends.
      .catch(() => {});
    void sources
      .health()
      .then(health => (away = sourcesWithoutDownloads(health)))
      .catch(() => {});
    if (song) {
      choose(song);
    } else if (find) {
      songQuery = find;
      void findSongs(trackId);
    }
  });
</script>

<div class="start">
  <section aria-labelledby={`${uid}-song`}>
    <h3 class="sec-label" id={`${uid}-song`}>Your song</h3>
    {#if song}
      <div class="chosen">
        <MediaArtwork url={song.artworkUrl} />
        <span class="text">
          <strong>{song.title}</strong><small>{subtitle(song)}</small>
          {#if mine}<small class="facts">{fileNotes(mine)}</small>{/if}
        </span>
        {#if !locked}<Button
            size="sm"
            variant="outline"
            aria-label="Choose another song"
            onclick={() => {
              ++versionSearch;
              [song, found, versionsLoading] = [null, null, false];
            }}
          >
            Change
          </Button>{/if}
      </div>
    {:else}
      <form
        class="find"
        onsubmit={event => {
          event.preventDefault();
          void findSongs();
        }}
      >
        <Field label="Search your library" hideLabel class="grow">
          {#snippet children({ id, describedby })}<Input
              {id}
              aria-describedby={describedby}
              bind:value={songQuery}
              required
              minlength={2}
              placeholder="Title and artist"
            />{/snippet}
        </Field>
        <Button type="submit" variant="outline" disabled={songsLoading}><Search aria-hidden="true" />Search</Button>
      </form>
      {#if songsError}<Notice tone="error" urgent>{songsError}</Notice>{/if}
      {#if songsLoading}<InlineLoading label="Searching your library" />
      {:else if songs?.length}
        <ChoiceGroup
          label="Songs in your library"
          hideLabel
          options={songs.map(item => ({ value: item.id, label: item.title, item }))}
          value=""
          onchange={id => {
            const picked = songs?.find(item => item.id === id);
            if (picked) choose(picked);
          }}
        >
          {#snippet media({ item })}<MediaArtwork url={item.artworkUrl} />{/snippet}
          {#snippet body({ item })}<span class="text">
              <strong>{item.title}</strong><small>{subtitle(item)}</small>
            </span>{/snippet}
        </ChoiceGroup>
      {:else if songs}<p class="hint">No song in your library matches that.</p>{/if}
    {/if}
  </section>

  {#if song}
    <section aria-labelledby={`${uid}-reason`}>
      <h3 class="sec-label" id={`${uid}-reason`}>What's wrong with it?</h3>
      <ChoiceGroup
        class="reasons"
        labelledby={`${uid}-reason`}
        layout="inline"
        options={reasonOptions}
        bind:value={reason}
      />
      <p class="hint">{reasonOptions.find(option => option.value === reason)?.first}</p>
    </section>

    <section aria-labelledby={`${uid}-version`}>
      <h3 class="sec-label" id={`${uid}-version`}>The version you want</h3>
      <form
        class="find"
        onsubmit={event => {
          event.preventDefault();
          void findVersions();
        }}
      >
        <Field label="Search your sources" hideLabel class="grow">
          {#snippet children({ id, describedby })}<Input
              {id}
              aria-describedby={describedby}
              bind:value={versionQuery}
              required
              minlength={2}
              placeholder="Title and artist"
            />{/snippet}
        </Field>
        <Button type="submit" variant="outline" disabled={versionsLoading}><Search aria-hidden="true" />Search</Button>
      </form>
      {#if versionsError}<Notice tone="error" urgent>{versionsError}</Notice>{/if}
      {#if versionsLoading}<InlineLoading label="Searching your sources" />
      {:else if listed.length}
        {#if already}<Notice tone="warn">
            Your file has the recording code of an explicit version, so it may be explicit already. Listen to both
            before you replace it.
          </Notice>{/if}
        <ChoiceGroup
          labelledby={`${uid}-version`}
          options={listed.map(item => ({
            value: versionKey(item),
            label: `${item.title}, ${subtitle(item)}, ${providerDisplayName(providers, item.externalProvider)}`,
            item,
          }))}
          value={version ? versionKey(version) : ""}
          onchange={key => {
            const picked = versions.find(item => versionKey(item) === key);
            if (picked) onpick(picked);
          }}
        >
          {#snippet media({ item })}<MediaArtwork url={item.artworkUrl} />{/snippet}
          {#snippet body({ item })}
            {@const about = facts(item)}
            <span class="text">
              <span class="from">
                <strong>{item.title}</strong>
                {#if item.isExplicit}<StatePill compact tone="info" text="Explicit" />{/if}
              </span>
              <small>{subtitle(item)}</small>
              <span class="from">
                <span class="service">
                  <ProviderMark
                    id={item.externalProvider ?? ""}
                    definition={findProviderDefinition(providers, item.externalProvider)}
                    decorative
                  />{providerDisplayName(providers, item.externalProvider)}
                </span>
                {#if about.sound}<small class="facts">{about.sound}</small>{/if}
              </span>
              {#if about.notes}<small>{about.notes}</small>{/if}
            </span>
          {/snippet}
        </ChoiceGroup>
        {#if versions.length > listed.length}<Button
            size="sm"
            variant="text"
            class="more"
            onclick={() => (showAll = true)}
          >
            Show {versions.length - listed.length} more
          </Button>{/if}
      {:else if found}<p class="hint">None of your sources has a song like that. Try fewer words.</p>{/if}
    </section>
  {/if}
</div>

<style>
  .start,
  .start > section {
    display: grid;
    min-width: 0;
    gap: var(--space-3);
  }
  .start {
    gap: var(--space-5);
  }
  .start :is(h3.sec-label, p) {
    margin: 0;
  }
  .start {
    container-type: inline-size;
  }
  .start :global(.reasons) {
    --choice-min-width: 8rem;
  }
  /* Where three don't fit beside each other, two and one looks like a mistake. */
  @container (max-width: 25rem) {
    .start :global(.reasons) {
      --choice-min-width: 100%;
    }
  }
  .find {
    display: flex;
    min-width: 0;
    align-items: end;
    gap: var(--space-2);
  }
  .find :global(.grow) {
    min-width: 0;
    flex: 1 1 auto;
  }
  .chosen {
    display: grid;
    grid-template-columns: 2.75rem minmax(0, 1fr) auto;
    align-items: center;
    gap: var(--space-3);
  }
  .chosen :global(.media-art) {
    width: 2.75rem;
    height: 2.75rem;
  }
  .text {
    display: grid;
    min-width: 0;
    gap: 0.125rem;
  }
  .text strong {
    color: var(--color-ink);
    font-size: var(--text-sm);
    font-weight: 500;
    line-height: 1.25rem;
    overflow-wrap: anywhere;
  }
  .text small {
    color: var(--color-ink-muted);
    font-size: 0.8125rem;
    line-height: 1.125rem;
    overflow-wrap: anywhere;
  }
  .text small.facts {
    color: var(--color-ink);
  }
  .from {
    display: flex;
    min-width: 0;
    flex-wrap: wrap;
    align-items: center;
    gap: 0.25rem var(--space-2);
    margin-top: 0.125rem;
  }
  .service {
    display: inline-flex;
    min-width: 0;
    align-items: center;
    gap: 0.375rem;
    color: var(--color-ink);
    font-size: 0.8125rem;
  }
  .service :global(.provider-mark) {
    width: 1rem;
    height: 1rem;
    flex: none;
  }
  .hint {
    color: var(--color-ink-muted);
    font-size: var(--text-sm);
  }
  .start :global(.more) {
    justify-self: start;
  }
</style>
