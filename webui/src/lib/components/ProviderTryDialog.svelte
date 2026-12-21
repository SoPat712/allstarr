<script lang="ts">
  import { countLabel } from "$lib/count-label";
  import { formatSize } from "$lib/format-size";
  import { tick, untrack } from "svelte";
  import { Button, buttonVariants } from "$lib/components/ui/button";
  import { Input } from "$lib/components/ui/input";
  import { ChevronDown, CircleCheck, Download, Music2, Play, ScrollText } from "@lucide/svelte";
  import AppDialog from "$lib/components/patterns/AppDialog.svelte";
  import Field from "$lib/components/patterns/Field.svelte";
  import InlineLoading from "$lib/components/patterns/InlineLoading.svelte";
  import Notice from "$lib/components/patterns/Notice.svelte";
  import SelectField from "$lib/components/SelectField.svelte";
  import { adminUrl } from "$lib/admin-url";
  import {
    ApiError,
    sources,
    type ProviderAccount,
    type ProviderDefinition,
    type ProviderTryCapability,
    type ProviderTryCatalog,
    type ProviderTryRequest,
    type ProviderTryResult,
    type ProviderTrySearchKind,
    type ProviderTryTrack,
  } from "$lib/api";
  import { diagnosticFailureMessage } from "$lib/diagnostics";
  import { humanize } from "$lib/activity";
  import { splitLyricSong } from "$lib/try-lyrics";
  import { lyricsSourceDisplayName } from "$lib/sources";
  import MediaArtwork from "$lib/components/MediaArtwork.svelte";
  import ProviderMark from "$lib/components/ProviderMark.svelte";
  import ThreeDetentSwitch from "$lib/components/ThreeDetentSwitch.svelte";
  import SegmentedNav from "$lib/components/SegmentedNav.svelte";
  import LyricsAttribution from "$lib/components/LyricsAttribution.svelte";

  let {
    open = $bindable(false),
    provider,
    account = null,
    capability = "metadata",
    searchSources = [],
    providerDefinitions = [],
  }: {
    open?: boolean;
    provider: ProviderDefinition;
    account?: ProviderAccount | null;
    capability?: string;
    searchSources?: { provider: ProviderDefinition; account: ProviderAccount | null }[];
    providerDefinitions?: ProviderDefinition[];
  } = $props();

  type Tab = ProviderTryCapability;
  const order: Tab[] = ["metadata", "lyrics", "playlist", "streaming", "download", "scrobbling"];
  const tabLabels: Record<Tab, string> = {
    metadata: "Search",
    lyrics: "Lyrics",
    playlist: "Playlists",
    streaming: "Playback",
    download: "Download",
    scrobbling: "Scrobbling",
  };
  const kindLabels: Record<ProviderTrySearchKind, string> = { tracks: "Songs", albums: "Albums", artists: "Artists" };

  let catalog = $state<ProviderTryCatalog | null>(null);
  let catalogError = $state("");
  let tab = $state<Tab>("metadata");
  let running = $state<Tab | "">("");
  let results = $state<Partial<Record<Tab, ProviderTryResult>>>({});
  let errors = $state<Partial<Record<Tab, string>>>({});
  let request: AbortController | undefined;

  // Form state, kept per tab so switching tabs never loses what was typed.
  let lookup = $state<"search" | "track" | "isrc">("search");
  let query = $state("");
  let kind = $state<ProviderTrySearchKind>("tracks");
  let lyricTitle = $state("");
  let lyricArtist = $state("");
  let lyricAlbum = $state("");
  let lyricDuration = $state("");
  let lyricIsrc = $state("");
  let lyricTrackId = $state("");
  let lyricDetailsOpen = $state(false);
  let lyricSearchProviderId = $state("");
  let playlistUrl = $state("");
  let pickQuery = $state<Partial<Record<Tab, string>>>({});
  let picks = $state<Partial<Record<Tab, ProviderTryTrack[]>>>({});
  let picking = $state<Tab | "">("");
  let quality = $state<NonNullable<ProviderTryRequest["quality"]>>("lossless");

  const capabilities = $derived(
    catalog?.capabilities.toSorted((a, b) => order.indexOf(a.capability) - order.indexOf(b.capability)) ?? [],
  );
  const tabs = $derived(capabilities.map(item => ({ id: item.capability, label: tabLabels[item.capability] })));
  const current = $derived(capabilities.find(item => item.capability === tab));
  const operation = (capability: Tab, id: string) =>
    capabilities.find(item => item.capability === capability)?.operations.find(item => item.id === id);
  const search = $derived(operation("metadata", "search"));
  const canSearchSongs = $derived(Boolean(search?.kinds?.includes("tracks") ?? search));
  const spicyLyrics = $derived(provider.id === "spicylyrics");
  const canFindLyrics = $derived(!spicyLyrics && (canSearchSongs || searchSources.length > 0));
  const lyricNeedsArtist = $derived(results.lyrics?.reasonCode === "needs_artist");
  const suggestions = [
    { title: "Get Lucky", artist: "Daft Punk" },
    { title: "Espresso", artist: "Sabrina Carpenter" },
    { title: "Bohemian Rhapsody", artist: "Queen" },
  ];
  const name = $derived(provider.name ?? provider.id);
  const result = $derived(results[tab]);
  const accountLine = $derived(
    account
      ? `Uses ${account.displayName}. Runs on ${name} only and saves nothing to your library.`
      : `Runs on ${name} only and saves nothing to your library.`,
  );

  $effect(() => {
    if (!open) return;
    const providerId = provider.id;
    const accountId = account?.id ?? null;
    const requested = capability.toLowerCase() as Tab;
    const cancellation = new AbortController();
    catalog = null;
    catalogError = "";
    results = {};
    errors = {};
    picks = {};
    untrack(() => {
      try {
        lyricDetailsOpen = sessionStorage.getItem("allstarr.tryLyricsDetails") === "open";
      } catch {
        /* Storage may be unavailable. */
      }
    });
    sources
      .tryOperations(providerId, accountId, cancellation.signal)
      .then(value => {
        if (cancellation.signal.aborted) return;
        catalog = value;
        const available = value.capabilities.map(item => item.capability);
        tab = available.includes(requested)
          ? requested
          : (available.toSorted((a, b) => order.indexOf(a) - order.indexOf(b))[0] ?? "metadata");
      })
      .catch(cause => {
        if (!cancellation.signal.aborted)
          catalogError = message(cause, "This source's features could not be loaded. Close and try again.");
      });
    return () => {
      cancellation.abort();
      request?.abort();
    };
  });

  function message(cause: unknown, fallback: string) {
    if (cause instanceof ApiError) {
      const details = cause.details as { reasonCode?: string; retryAfterSeconds?: number } | null;
      if (cause.status === 409 && details?.reasonCode === "sign_in_needed")
        return `${name} needs a sign-in first. Sign in on this page, then try again.`;
      if (cause.status === 429)
        return `Another test on ${name} is still running. Wait ${countLabel(details?.retryAfterSeconds ?? 5, "second")}, then try again.`;
      return cause.message;
    }
    return cause instanceof Error && cause.name !== "AbortError" ? cause.message : fallback;
  }

  async function run(
    target: Tab,
    body: Omit<ProviderTryRequest, "capability" | "accountId">,
    into: "result" | "pick" = "result",
  ) {
    if (running) return;
    request?.abort();
    request = new AbortController();
    running = target;
    if (into === "pick") picking = target;
    errors = { ...errors, [target]: "" };
    if (target === "lyrics" && into === "result") results = { ...results, lyrics: undefined };
    try {
      const capability = into === "pick" ? "metadata" : target;
      // Features that never use an account (Deezer search, public lyrics) refuse one.
      const usesAccount = capabilities.find(item => item.capability === capability)?.accountRequirement !== "none";
      const value = await sources.try(
        provider.id,
        { capability, accountId: usesAccount ? (account?.id ?? null) : null, ...body },
        request.signal,
      );
      if (into === "pick") picks = { ...picks, [target]: value.tracks ?? [] };
      if (into === "pick" && !value.succeeded) errors = { ...errors, [target]: failure(value) };
      if (into === "result") results = { ...results, [target]: value };
      if (target !== "lyrics" || value.reasonCode !== "needs_artist") void reveal(target);
    } catch (cause) {
      if (!request.signal.aborted)
        errors = { ...errors, [target]: message(cause, "The request did not finish. Try again.") };
    } finally {
      running = "";
      picking = "";
    }
  }

  // On small screens the answer lands below the form; bring it into view.
  async function reveal(target: Tab) {
    await tick();
    const answer =
      (target === "lyrics" ? document.querySelector<HTMLElement>(".try-body .try-lyrics") : null) ??
      document.querySelector<HTMLElement>(".try-body > [role=status], .try-body > [role=alert]");
    answer?.scrollIntoView({
      block: window.matchMedia("(max-width: 760px)").matches ? "start" : "nearest",
      behavior: window.matchMedia("(prefers-reduced-motion: reduce)").matches ? "auto" : "smooth",
    });
  }

  function failure(value: ProviderTryResult) {
    if (value.reasonCode === "needs_artist") return "This source needs the artist too";
    if (value.reasonCode === "not_found") return `${name} found nothing for this.`;
    return value.message || diagnosticFailureMessage({ reasonCode: value.reasonCode, capability: value.capability });
  }

  const hints: Partial<Record<Tab, string>> = {
    metadata: "Try fewer words, or search by artist and title.",
    lyrics: "Check the title and artist spelling, or add the album and length.",
    playlist: "Check that the link is public and belongs to this service.",
  };

  const finds = $derived([
    ...(search
      ? (search.kinds?.length ? search.kinds : ["tracks" as ProviderTrySearchKind]).map(item => ({
          id: item as string,
          label: kindLabels[item],
        }))
      : []),
    ...(operation("metadata", "track") ? [{ id: "track", label: "Song ID" }] : []),
    ...(operation("metadata", "isrc") ? [{ id: "isrc", label: "ISRC" }] : []),
  ]);
  const find = $derived(lookup === "search" ? kind : lookup);
  $effect(() => {
    if (finds.length && !finds.some(item => item.id === find)) choose(finds[0].id);
  });
  function choose(id: string) {
    if (id === "track" || id === "isrc") lookup = id;
    else {
      lookup = "search";
      kind = id as ProviderTrySearchKind;
    }
  }

  function submitMetadata(event: SubmitEvent) {
    event.preventDefault();
    const text = query.trim();
    if (!text) return;
    if (lookup === "track") void run("metadata", { operation: "track", id: text });
    else if (lookup === "isrc") void run("metadata", { operation: "isrc", isrc: text.toUpperCase() });
    else void run("metadata", { operation: "search", query: text, kind });
  }

  function seconds(value: string) {
    const parts = value.trim().split(":").map(Number);
    if (!value.trim() || parts.some(part => !Number.isFinite(part) || part < 0)) return undefined;
    return parts.reduce((total, part) => total * 60 + part, 0) || undefined;
  }

  function directLyrics() {
    if (spicyLyrics) {
      if (lyricTrackId.trim()) void run("lyrics", { operation: "lyrics", trackId: lyricTrackId.trim() });
      return;
    }
    const song = splitLyricSong(lyricTitle);
    if (!song.title && !lyricIsrc.trim()) return;
    void run("lyrics", {
      operation: "lyrics",
      title: song.title || undefined,
      artist: lyricArtist.trim() || song.artist,
      album: lyricAlbum.trim() || undefined,
      durationSeconds: seconds(lyricDuration),
      isrc: lyricIsrc.trim() || undefined,
      trackId: lyricTrackId || undefined,
    });
  }

  function toggleLyricDetails() {
    lyricDetailsOpen = !lyricDetailsOpen;
    try {
      sessionStorage.setItem("allstarr.tryLyricsDetails", lyricDetailsOpen ? "open" : "closed");
    } catch {
      /* Storage may be unavailable. */
    }
  }

  async function findLyrics(event: SubmitEvent) {
    event.preventDefault();
    const text = lyricTitle.trim();
    if (!canFindLyrics || !text) {
      directLyrics();
      return;
    }
    if (running) return;
    request?.abort();
    const cancellation = new AbortController();
    request = cancellation;
    running = "lyrics";
    picking = "lyrics";
    errors = { ...errors, lyrics: "" };
    results = { ...results, lyrics: undefined };
    picks = { ...picks, lyrics: undefined };
    try {
      let target = canSearchSongs ? { provider, account } : undefined;
      let requirement = capabilities.find(item => item.capability === "metadata")?.accountRequirement;
      for (const candidate of target ? [] : searchSources) {
        let available: ProviderTryCatalog;
        try {
          available = await sources.tryOperations(candidate.provider.id, candidate.account?.id, cancellation.signal);
        } catch (cause) {
          if (cancellation.signal.aborted) throw cause;
          else continue;
        }
        const metadata = available.capabilities.find(item => item.capability === "metadata");
        if (!metadata?.operations.some(item => item.id === "search" && (!item.kinds || item.kinds.includes("tracks"))))
          continue;
        if (metadata.accountRequirement === "required" && !candidate.account) continue;
        target = candidate;
        requirement = metadata.accountRequirement;
        break;
      }
      if (!target) {
        picks = { ...picks, lyrics: [] };
        return;
      }
      lyricSearchProviderId = target.provider.id;
      const value = await sources.try(
        target.provider.id,
        {
          capability: "metadata",
          operation: "search",
          query: text,
          kind: "tracks",
          accountId: requirement === "none" ? null : (target.account?.id ?? null),
        },
        cancellation.signal,
      );
      picks = { ...picks, lyrics: (value.tracks ?? []).slice(0, 5) };
      if (!value.succeeded && value.reasonCode !== "not_found")
        errors = {
          ...errors,
          lyrics: value.message || "Song search could not finish. Use what you typed, or try again.",
        };
    } catch (cause) {
      if (!cancellation.signal.aborted)
        errors = {
          ...errors,
          lyrics: message(cause, "Song search could not finish. Use what you typed, or try again."),
        };
    } finally {
      running = "";
      picking = "";
    }
  }

  function submitPick(event: SubmitEvent, target: Tab) {
    event.preventDefault();
    const text = pickQuery[target]?.trim();
    if (text) void run(target, { operation: "search", query: text, kind: "tracks" }, "pick");
  }

  function use(track: ProviderTryTrack, target: Tab) {
    const trackId = tab === "lyrics" && lyricSearchProviderId !== provider.id ? undefined : track.id;
    tab = target;
    if (target === "lyrics") {
      lyricTitle = track.title;
      lyricArtist = track.artists.join(", ");
      lyricAlbum = track.album ?? "";
      lyricDuration = track.durationSeconds ? clock(track.durationSeconds) : "";
      lyricIsrc = track.isrc ?? "";
      lyricTrackId = trackId ?? "";
      void run("lyrics", {
        operation: "lyrics",
        title: track.title,
        artist: lyricArtist,
        album: track.album ?? undefined,
        durationSeconds: track.durationSeconds ?? undefined,
        isrc: track.isrc ?? undefined,
        trackId,
      });
    } else {
      picks = { ...picks, [target]: [track] };
      void run(target, { operation: target === "streaming" ? "stream" : "download", trackId: track.id, quality });
    }
  }

  function clock(total: number) {
    const value = Math.max(0, Math.round(total));
    const hours = Math.floor(value / 3600);
    const rest =
      `${Math.floor((value % 3600) / 60)}`.padStart(hours ? 2 : 1, "0") + ":" + `${value % 60}`.padStart(2, "0");
    return hours ? `${hours}:${rest}` : rest;
  }

  function stamp(ms: number | null) {
    if (ms == null) return "";
    return `${Math.floor(ms / 60000)}:${`${Math.floor(ms / 1000) % 60}`.padStart(2, "0")}.${`${Math.floor((ms % 1000) / 10)}`.padStart(2, "0")}`;
  }

  function elapsed(ms: number) {
    return ms >= 1000 ? `${(ms / 1000).toFixed(1)} s` : `${Math.round(ms)} ms`;
  }

  function audioFacts(media: NonNullable<ProviderTryResult["media"]>) {
    const check = (media as typeof media & { qualityCheck?: { verdict: string; likelySourceRate?: number | null } })
      .qualityCheck;
    const qualityCheck =
      check?.verdict === "true-hi-res"
        ? "True hi-res"
        : check?.verdict === "upsampled"
          ? `Upsampled from ${check.likelySourceRate === 48000 ? "48" : "44.1"} kHz`
          : check?.verdict === "padded-bit-depth"
            ? "16-bit padded to 24-bit"
            : check?.verdict === "lossy-transcode-suspected"
              ? "Lossy source suspected"
              : check?.verdict === "standard"
                ? "CD quality"
                : "Not checked";
    const format = [
      media.codec?.toUpperCase(),
      media.bitDepth && media.sampleRateHz
        ? `${media.bitDepth}-bit / ${(media.sampleRateHz / 1000).toLocaleString(undefined, { maximumFractionDigits: 1 })} kHz`
        : null,
      !media.bitDepth && media.bitrateKbps ? `${media.bitrateKbps} kbps` : null,
    ]
      .filter(Boolean)
      .join(" ");
    return [
      media.startMs != null ? ["Started in", elapsed(media.startMs)] : null,
      media.seekMode ? ["Seeking", humanize(media.seekMode)] : null,
      format ? ["Format", format] : null,
      media.kind === "download" ? ["Quality check", qualityCheck] : null,
      media.sizeBytes != null ? ["Size", formatSize(media.sizeBytes)] : null,
      media.durationSeconds ? ["Length", clock(media.durationSeconds)] : null,
    ].filter((item): item is [string, string] => Boolean(item?.[1]));
  }

  const resultCountLabel = (value: ProviderTryResult) => {
    const count = value.tracks?.length ?? value.albums?.length ?? value.artists?.length ?? value.playlists?.length ?? 0;
    const noun = value.albums ? "album" : value.artists ? "artist" : value.playlists ? "playlist" : "song";
    return countLabel(count, noun);
  };
</script>

{#snippet trackRow(track: ProviderTryTrack, actions: Tab[], providerId = provider.id)}
  <li class="try-row">
    <MediaArtwork class="try-art" url={track.artworkUrl} fallback="♪" />
    <span class="try-row-copy">
      <strong>
        <span>
          {#if track.isBestVersion && providerId.toLowerCase() === "artistgrid"}<span
              role="img"
              aria-label="Best version on ArtistGrid"
              title="Best version on ArtistGrid"
            >
              ⭐
            </span>
          {/if}{track.title}
        </span>{#if track.explicit}<abbr class="try-explicit" title="Explicit">E</abbr>{/if}
      </strong>
      <small>
        {track.artists.join(", ") || "Unknown artist"}{track.album ? ` · ${track.album}` : ""}{track.year
          ? ` · ${track.year}`
          : ""}
      </small>
      <small class="try-ids">
        {#if track.isrc}<span>ISRC {track.isrc}</span>{/if}<span>ID {track.id}</span>
      </small>
    </span>
    <span class="try-row-end">
      {#if track.durationSeconds}<span class="try-duration">{clock(track.durationSeconds)}</span>{/if}
      {#if actions.length}
        <span class="try-row-actions">
          {#each actions as action}
            {#if action === "lyrics"}<Button
                variant="text"
                size="icon"
                aria-label={`Get lyrics for ${track.title}`}
                title="Get lyrics"
                disabled={Boolean(running)}
                onclick={() => use(track, "lyrics")}
              >
                <ScrollText />
              </Button>{/if}
            {#if action === "streaming"}<Button
                variant="text"
                size="icon"
                aria-label={`Play ${track.title}`}
                title="Play"
                disabled={Boolean(running)}
                onclick={() => use(track, "streaming")}
              >
                <Play />
              </Button>{/if}
            {#if action === "download"}<Button
                variant="text"
                size="icon"
                aria-label={`Download ${track.title}`}
                title="Download"
                disabled={Boolean(running)}
                onclick={() => use(track, "download")}
              >
                <Download />
              </Button>{/if}
          {/each}
        </span>
      {/if}
    </span>
  </li>
{/snippet}

{#snippet status(target: Tab, value: ProviderTryResult | undefined, success: string)}
  {#if running === target && picking !== target}
    <div class="try-busy">
      <InlineLoading
        label={target === "download"
          ? `Downloading from ${name}`
          : target === "streaming"
            ? `Starting playback on ${name}`
            : `Asking ${name}`}
      />{#if target === "download"}<small>This can take a minute.</small>{/if}
    </div>
  {:else if errors[target]}
    <Notice tone="error" urgent title={errors[target]} />
  {:else if value && !value.succeeded}
    {@const missing = value.reasonCode === "not_found"}
    <Notice tone={missing ? "info" : "error"} urgent={!missing} title={failure(value)}>
      {#if missing && hints[target]}<p>
          {target === "lyrics" && spicyLyrics
            ? "Check the Spotify track link or ID, or try another song."
            : hints[target]}
        </p>{/if}
      <p class="try-outcome-meta">
        {elapsed(value.elapsedMs)}{value.reasonCode ? ` · ${value.reasonCode}` : ""}
      </p>
    </Notice>
  {:else if value}
    <p class="try-summary" role="status">
      <CircleCheck size={18} aria-hidden="true" /><strong>{success}</strong> <span>in {elapsed(value.elapsedMs)}</span>
    </p>
  {/if}
{/snippet}

{#snippet picker(target: Tab)}
  {#if canSearchSongs}
    <form class="try-searchbar" onsubmit={event => submitPick(event, target)}>
      <Field label="Song" hideLabel id={`try-pick-${target}`}>
        {#snippet children({ id, describedby, invalid })}<Input
            {id}
            aria-describedby={describedby}
            {invalid}
            type="search"
            placeholder={`Search ${name} for a song`}
            value={pickQuery[target] ?? ""}
            oninput={event => (pickQuery = { ...pickQuery, [target]: event.currentTarget.value })}
            disabled={Boolean(running)}
          />{/snippet}
      </Field>
      <Button type="submit" variant="secondary" disabled={Boolean(running) || !pickQuery[target]?.trim()}>
        {picking === target ? "Searching…" : "Find"}
      </Button>
    </form>
    {#if picking === target}<InlineLoading label={`Searching ${name}`} />{/if}
    {#if picks[target]?.length}
      <ul class="try-list" aria-label="Songs to test">
        {#each picks[target]!.slice(0, 5) as track}{@render trackRow(track, [target])}{/each}
      </ul>
    {:else if picks[target] && !errors[target]}
      <Notice title={`${name} found no songs for that search.`} />
    {/if}
  {/if}
{/snippet}

<AppDialog
  bind:open
  size="lg"
  class="try-dialog"
  title={`Test ${name}`}
  description={accountLine}
  preventScroll={false}
>
  {#snippet media()}<span class="try-mark"><ProviderMark id={provider.id} definition={provider} /></span>{/snippet}
  {#if catalogError}
    <Notice tone="error" urgent title={catalogError} />
  {:else if !catalog}
    <InlineLoading label={`Loading what ${name} can do`} />
  {:else if !tabs.length}
    <Notice title={`${name} has nothing to try yet.`}>Turn on one of its features first.</Notice>
  {:else}
    {#if tabs.length > 1}<SegmentedNav
        variant="segments"
        items={tabs}
        active={tab}
        label={`${name} features`}
        class="route-tabs try-tabs"
        onchange={id => (tab = id as Tab)}
      />{/if}

    <div class="try-body" role="tabpanel" aria-label={tabLabels[tab]}>
      {#if tab === "metadata" && current}
        <form class="try-search" onsubmit={submitMetadata}>
          <div class="try-searchbar">
            <Field label={lookup === "track" ? `${name} song ID` : lookup === "isrc" ? "ISRC" : "Search"} hideLabel>
              {#snippet children({ id, describedby, invalid })}<Input
                  {id}
                  aria-describedby={describedby}
                  {invalid}
                  type="search"
                  bind:value={query}
                  disabled={Boolean(running)}
                  placeholder={lookup === "track"
                    ? `Paste a ${name} song ID`
                    : lookup === "isrc"
                      ? "ISRC, for example USQX91300108"
                      : `Search ${name}`}
                />{/snippet}
            </Field>
            <Button type="submit" disabled={Boolean(running) || !query.trim()}>
              {running === "metadata" ? "Searching…" : lookup === "search" ? "Search" : "Look up"}
            </Button>
          </div>
          {#if finds.length > 1}
            <ThreeDetentSwitch
              label="Find"
              options={finds.map(item => ({ value: item.id, label: item.label }))}
              value={find}
              disabled={Boolean(running)}
              onchange={choose}
            />
          {/if}
        </form>
        {@render status("metadata", result, result?.succeeded ? `${resultCountLabel(result)} found` : "")}
        {#if result?.succeeded}
          {#if result.tracks?.length}
            <ul class="try-list" aria-label="Results">
              {#each result.tracks as track}{@render trackRow(
                  track,
                  (["lyrics", "streaming", "download"] as Tab[]).filter(item =>
                    capabilities.some(entry => entry.capability === item),
                  ),
                )}{/each}
            </ul>
          {:else if result.albums?.length}
            <ul class="try-list" aria-label="Results">
              {#each result.albums as album}
                <li class="try-row">
                  <MediaArtwork class="try-art" url={album.artworkUrl} fallback="◎" /><span class="try-row-copy">
                    <strong><span>{album.title}</span></strong>
                    <small>
                      {album.artists.join(", ")}{album.year ? ` · ${album.year}` : ""}{album.trackCount
                        ? ` · ${countLabel(album.trackCount, "song")}`
                        : ""}
                    </small><small class="try-ids"><span>ID {album.id}</span></small>
                  </span>
                </li>
              {/each}
            </ul>
          {:else if result.artists?.length}
            <ul class="try-list" aria-label="Results">
              {#each result.artists as artist}
                <li class="try-row">
                  <MediaArtwork class="try-art try-art--round" url={artist.artworkUrl} fallback="♫" /><span
                    class="try-row-copy"
                  >
                    <strong><span>{artist.name}</span></strong>
                    <small class="try-ids"><span>ID {artist.id}</span></small>
                  </span>
                </li>
              {/each}
            </ul>
          {:else}
            <Notice title={`${name} returned no results.`}>{hints.metadata}</Notice>
          {/if}
        {/if}
      {:else if tab === "lyrics"}
        {#if spicyLyrics}
          <form
            class="try-searchbar"
            onsubmit={event => {
              event.preventDefault();
              directLyrics();
            }}
          >
            <Field label="Spotify track link or ID" hideLabel>
              {#snippet children({ id, describedby, invalid })}<Input
                  {id}
                  aria-describedby={describedby}
                  {invalid}
                  type="text"
                  bind:value={lyricTrackId}
                  placeholder="Spotify track link or ID"
                  maxlength={500}
                  autocomplete="off"
                  disabled={Boolean(running)}
                />{/snippet}
            </Field>
            <Button type="submit" variant="secondary" disabled={Boolean(running) || !lyricTrackId.trim()}>
              Get lyrics
            </Button>
          </form>
          <p class="try-facts">Paste a Spotify track link, URI or ID. A Spotify account is not needed.</p>
        {:else}
          <div class="try-lyric-query">
            <form class="try-searchbar" onsubmit={findLyrics}>
              <Field
                label="Song"
                hideLabel
                id="try-lyric-song"
                error={lyricNeedsArtist ? "This source needs the artist too" : undefined}
              >
                {#snippet children({ id, describedby, invalid })}<Input
                    {id}
                    aria-describedby={describedby}
                    {invalid}
                    type="search"
                    bind:value={lyricTitle}
                    oninput={() => (lyricTrackId = "")}
                    placeholder="Song title, or artist and title"
                    maxlength={500}
                    disabled={Boolean(running)}
                  />{/snippet}
              </Field>
              <Button
                type="submit"
                variant="secondary"
                disabled={Boolean(running) || (!lyricTitle.trim() && !lyricIsrc.trim())}
              >
                {picking === "lyrics" ? "Searching…" : canFindLyrics && lyricTitle.trim() ? "Find" : "Get lyrics"}
              </Button>
            </form>
            <div class="try-lyric-actions">
              <Button
                variant="text"
                size="sm"
                aria-expanded={lyricDetailsOpen}
                aria-controls="try-lyric-details"
                onclick={toggleLyricDetails}
              >
                <ChevronDown class={lyricDetailsOpen ? "try-chevron-open" : ""} aria-hidden="true" />More details
              </Button>
              <Button
                variant="link"
                disabled={Boolean(running) || (!lyricTitle.trim() && !lyricIsrc.trim())}
                onclick={directLyrics}
              >
                Use what I typed
              </Button>
            </div>
          </div>
          {#if lyricDetailsOpen}
            <div id="try-lyric-details" class="try-fields try-fields--two">
              <Field label="Artist">
                {#snippet children({ id, describedby, invalid })}<Input
                    {id}
                    aria-describedby={describedby}
                    {invalid}
                    bind:value={lyricArtist}
                    oninput={() => (lyricTrackId = "")}
                    maxlength={500}
                    disabled={Boolean(running)}
                    placeholder="Daft Punk"
                  />{/snippet}
              </Field>
              <Field label="Album">
                {#snippet children({ id, describedby, invalid })}<Input
                    {id}
                    aria-describedby={describedby}
                    {invalid}
                    bind:value={lyricAlbum}
                    maxlength={500}
                    disabled={Boolean(running)}
                    placeholder="Random Access Memories"
                  />{/snippet}
              </Field>
              <Field label="Length">
                {#snippet children({ id, describedby, invalid })}<Input
                    {id}
                    aria-describedby={describedby}
                    {invalid}
                    bind:value={lyricDuration}
                    inputmode="numeric"
                    maxlength={12}
                    disabled={Boolean(running)}
                    placeholder="6:09"
                  />{/snippet}
              </Field>
              <Field label="ISRC">
                {#snippet children({ id, describedby, invalid })}<Input
                    {id}
                    aria-describedby={describedby}
                    {invalid}
                    bind:value={lyricIsrc}
                    maxlength={20}
                    disabled={Boolean(running)}
                    placeholder="USQX91300108"
                  />{/snippet}
              </Field>
            </div>
          {/if}
          {#if !result && !picks.lyrics && !running && !errors.lyrics}
            <div class="try-search">
              <p class="try-facts">Try a song you know has lyrics</p>
              <div class="try-chips try-suggestions" aria-label="Songs to try">
                {#each suggestions as song}
                  <button
                    type="button"
                    class="try-chip"
                    onclick={() => {
                      lyricTitle = song.title;
                      lyricArtist = song.artist;
                      lyricAlbum = "";
                      lyricDuration = "";
                      lyricIsrc = "";
                      lyricTrackId = "";
                      void run("lyrics", { operation: "lyrics", ...song });
                    }}
                  >
                    {song.title} · {song.artist}
                  </button>
                {/each}
              </div>
            </div>
          {/if}
          {#if picking === "lyrics"}<InlineLoading label="Finding songs" />{/if}
          {#if picks.lyrics?.length}
            <ul class="try-list" aria-label="Songs to test">
              {#each picks.lyrics as track}{@render trackRow(track, ["lyrics"], lyricSearchProviderId)}{/each}
            </ul>
          {:else if picks.lyrics && !errors.lyrics}
            <Notice title="No matching songs found.">Use what you typed, or try another title.</Notice>
          {/if}
        {/if}
        {#if !lyricNeedsArtist && !result?.succeeded}{@render status("lyrics", result, "")}{/if}
        {#if result?.succeeded && result.lyrics}
          <section class="try-card try-lyrics" aria-label="Lyrics" style="min-height: min-content">
            <header class="try-summary" role="status">
              <CircleCheck size={18} aria-hidden="true" /><strong>
                {countLabel(result.lyrics.lineCount, "line")} found
              </strong> <span>in {elapsed(result.elapsedMs)}</span>
            </header>
            <div style="display: grid; gap: var(--space-3); min-width: 0">
              <p class="try-facts">
                <span class="try-pill">
                  {result.lyrics.format === "word"
                    ? "Word-timed"
                    : result.lyrics.format === "line"
                      ? "Line-timed"
                      : "Plain text"}
                </span>
                {#if result.lyrics.source}<span>
                    From {lyricsSourceDisplayName([...providerDefinitions, provider], result.lyrics.source)}
                  </span>{/if}
                {#if result.lyrics.language}<span>Language: {result.lyrics.language}</span>{/if}
              </p>
              <LyricsAttribution sourceId={result.lyrics.source} attribution={result.lyrics.attribution} />
            </div>
            <!-- svelte-ignore a11y_no_noninteractive_tabindex (The lyrics scroll region supports keyboard scrolling.) -->
            <div class="try-lyric-scroll" role="region" aria-label="Lyric lines" tabindex="0">
              <ol class="try-lyric-lines" class:untimed={result.lyrics.format === "plain"}>
                {#each result.lyrics.lines as line}
                  <li>
                    {#if result.lyrics.format !== "plain"}<time>{stamp(line.startMs)}</time>{/if}<span>
                      {line.text || " "}
                    </span>
                  </li>
                {/each}
              </ol>
            </div>
          </section>
        {/if}
      {:else if tab === "playlist"}
        <form
          class="try-searchbar"
          onsubmit={event => {
            event.preventDefault();
            if (playlistUrl.trim()) void run("playlist", { operation: "playlist", url: playlistUrl.trim() });
          }}
        >
          <Field label="Playlist link or ID" hideLabel>
            {#snippet children({ id, describedby, invalid })}<Input
                {id}
                aria-describedby={describedby}
                {invalid}
                inputmode="url"
                autocomplete="off"
                bind:value={playlistUrl}
                disabled={Boolean(running)}
                placeholder={`Paste a ${name} playlist link or ID`}
              />{/snippet}
          </Field>
          <Button type="submit" disabled={Boolean(running) || !playlistUrl.trim()}>
            {running === "playlist" ? "Opening…" : "Open"}
          </Button>
        </form>
        {#if operation("playlist", "mine")}<div class="try-actions">
            <Button
              variant="secondary"
              disabled={Boolean(running)}
              onclick={() => void run("playlist", { operation: "mine" })}
            >
              Show my playlists
            </Button>
          </div>{/if}
        {@render status(
          "playlist",
          result,
          result?.playlist
            ? `${countLabel(result.tracks?.length ?? 0, "song")} loaded`
            : result
              ? `${resultCountLabel(result)} found`
              : "",
        )}
        {#if result?.succeeded && result.playlist}
          <div class="try-playlist-head">
            <MediaArtwork class="try-art try-art--large" url={result.playlist.artworkUrl} fallback="♫" />
            <span>
              <strong>{result.playlist.title}</strong>
              <small>
                {result.playlist.owner ? `By ${result.playlist.owner} · ` : ""}{countLabel(
                  result.playlist.trackCount ?? result.tracks?.length ?? 0,
                  "song",
                )}{(result.playlist.trackCount ?? 0) > (result.tracks?.length ?? 0)
                  ? `, first ${result.tracks?.length ?? 0} shown`
                  : ""}
              </small>
            </span>
          </div>
          {#if result.tracks?.length}<ul class="try-list" aria-label="Playlist songs">
              {#each result.tracks as track}{@render trackRow(track, [])}{/each}
            </ul>{/if}
        {:else if result?.succeeded && result.playlists}
          {#if result.playlists.length}
            <ul class="try-list" aria-label="Your playlists">
              {#each result.playlists as playlist}
                <li class="try-row">
                  <MediaArtwork class="try-art" url={playlist.artworkUrl} fallback="♫" /><span class="try-row-copy">
                    <strong><span>{playlist.title}</span></strong>
                    <small>
                      {playlist.owner ? `${playlist.owner} · ` : ""}{playlist.trackCount == null
                        ? "? songs"
                        : countLabel(playlist.trackCount, "song")}
                    </small><small class="try-ids"><span>ID {playlist.id}</span></small>
                  </span>
                  <span class="try-row-end">
                    <Button
                      variant="secondary"
                      size="sm"
                      disabled={Boolean(running)}
                      onclick={() => {
                        playlistUrl = playlist.id;
                        void run("playlist", { operation: "playlist", url: playlist.id });
                      }}
                    >
                      Open
                    </Button>
                  </span>
                </li>
              {/each}
            </ul>
          {:else}<Notice title={`This account has no playlists on ${name}.`} />{/if}
        {/if}
      {:else if tab === "streaming" || tab === "download"}
        <div class="try-quality">
          <label class="field try-quality-field">
            <span>Quality</span>
            <SelectField
              bind:value={quality}
              label="Quality"
              disabled={Boolean(running)}
              options={[
                { value: "high-resolution", label: "Hi-res" },
                { value: "lossless", label: "Lossless" },
                { value: "lossy", label: "Lossy" },
                { value: "any", label: "Whatever is available" },
              ]}
            />
          </label>
          {#if tab === "streaming"}<Button
              variant="secondary"
              disabled={Boolean(running)}
              onclick={() => void run("streaming", { operation: "stream", quality })}
            >
              <Play aria-hidden="true" />Play a sample song
            </Button>{/if}
        </div>
        {@render picker(tab)}
        {#if !canSearchSongs && tab === "download"}
          <form
            class="try-searchbar"
            onsubmit={event => {
              event.preventDefault();
              const id = pickQuery.download?.trim();
              if (id) void run("download", { operation: "download", trackId: id, quality });
            }}
          >
            <Field label={`${name} song ID`} hideLabel>
              {#snippet children({ id, describedby, invalid })}<Input
                  {id}
                  aria-describedby={describedby}
                  {invalid}
                  placeholder={`Paste a ${name} song ID`}
                  value={pickQuery.download ?? ""}
                  oninput={event => (pickQuery = { ...pickQuery, download: event.currentTarget.value })}
                  disabled={Boolean(running)}
                />{/snippet}
            </Field>
            <Button type="submit" disabled={Boolean(running) || !pickQuery.download?.trim()}>Download</Button>
          </form>
        {/if}
        {@render status(tab, result, tab === "streaming" ? "Playback started" : "Downloaded")}
        {#if result?.succeeded && result.media}
          {@const media = result.media}
          <section class="try-card try-media" aria-label={media.kind === "download" ? "Downloaded file" : "Playback"}>
            <div class="try-media-title">
              <span class="try-media-icon" aria-hidden="true">
                {#if media.kind === "download"}<Download size={20} />{:else}<Music2 size={20} />{/if}
              </span>
              <strong>{media.fileName ?? picks[tab]?.[0]?.title ?? "Sample song"}</strong>
            </div>
            <audio controls preload="metadata" src={adminUrl(media.url)}></audio>
            <dl class="try-media-facts">
              {#each audioFacts(media) as [label, value]}<div>
                  <dt>{label}</dt>
                  <dd>{value}</dd>
                </div>{/each}
            </dl>
            {#if media.kind === "download"}
              <div class="try-media-actions">
                <small>The file is kept for 15 minutes, then deleted.</small>
                <a
                  class={buttonVariants({ variant: "default" })}
                  href={adminUrl(`${media.url}?download=1`)}
                  download={media.fileName ?? ""}
                >
                  <Download aria-hidden="true" />Save file
                </a>
              </div>
            {/if}
          </section>
        {/if}
      {:else if tab === "scrobbling"}
        <div class="try-card try-explain-card">
          <p>Checks that {account ? account.displayName : "this account"} is accepted. No listen is sent.</p>
          <Button disabled={Boolean(running)} onclick={() => void run("scrobbling", { operation: "check" })}>
            {running === "scrobbling" ? "Checking…" : "Check account"}
          </Button>
        </div>
        {@render status("scrobbling", result, "Account accepted")}
      {/if}
    </div>
  {/if}

  {#snippet footer()}<Button variant="secondary" onclick={() => (open = false)}>Done</Button>{/snippet}
</AppDialog>

<style>
  :global {
    @layer components {
      .try-mark {
        display: grid;
        flex-shrink: 0;
        width: 3rem;
        height: 3rem;
        place-items: center;
        overflow: hidden;
        border-radius: var(--radius-md);
        background: var(--color-surface-raised);
      }

      .try-mark .provider-mark,
      .try-mark .provider-mark > img {
        width: 2.25rem;
        height: 2.25rem;
        border-radius: var(--radius-sm);
        font-size: var(--text-md);
      }

      .try-body {
        display: grid;
        align-content: start;
        gap: var(--space-4);
        min-height: min(24rem, 45dvh);
        min-width: 0;
      }

      .try-lyric-query {
        position: sticky;
        top: 0;
        z-index: 1;
        display: grid;
        gap: var(--space-2);
        background: var(--color-panel);
        padding-block: var(--space-2);
      }

      .try-lyric-actions {
        display: flex;
        flex-wrap: wrap;
        justify-content: space-between;
        gap: var(--space-1);
      }

      .try-lyric-actions svg {
        transition: transform 120ms ease;
      }

      .try-chevron-open {
        transform: rotate(180deg);
      }

      .try-lyrics {
        min-width: 0;
        max-height: 22.5rem;
        grid-template-rows: auto auto minmax(6rem, 1fr);
        overflow: hidden;
      }

      .try-lyric-scroll {
        min-height: 0;
        overflow: auto;
        overscroll-behavior: contain;
      }

      .try-lyric-lines > li > span {
        overflow-wrap: anywhere;
      }

      /* A search or lookup row: the field and its action side by side. */
      .try-search {
        display: grid;
        gap: var(--space-3);
      }

      .try-searchbar {
        display: flex;
        min-width: 0;
        align-items: flex-start;
        gap: var(--space-2);
      }

      .try-searchbar > .ui-field {
        flex: 1 1 auto;
      }

      .try-searchbar > button {
        flex-shrink: 0;
        min-height: var(--control-md);
      }

      /* Filter chips (Material 3): outlined, filled with a check when selected. */
      .try-chips {
        display: flex;
        flex-wrap: wrap;
        align-items: center;
        gap: var(--space-2);
      }

      .try-chip {
        display: inline-flex;
        align-items: center;
        gap: var(--space-2);
        height: 2rem;
        border: 1px solid var(--color-edge-strong);
        border-radius: var(--radius-sm);
        background: transparent;
        padding: 0 var(--space-4);
        color: var(--color-ink-muted);
        font: inherit;
        font-size: var(--text-sm);
        font-weight: 500;
        cursor: pointer;
        transition:
          background-color 120ms ease,
          color 120ms ease;
      }

      .try-chip:hover:not(:disabled) {
        background: color-mix(in srgb, var(--color-ink) 8%, transparent);
        color: var(--color-ink);
      }

      .try-chip:focus-visible {
        outline: 2px solid var(--color-ring);
        outline-offset: 2px;
      }

      .try-fields {
        display: grid;
        gap: var(--space-4);
      }

      .try-fields--two {
        grid-template-columns: repeat(2, minmax(0, 1fr));
      }

      .try-actions {
        display: flex;
        flex-wrap: wrap;
        align-items: center;
        justify-content: flex-end;
        gap: var(--space-3);
      }

      .try-quality {
        display: flex;
        flex-wrap: wrap;
        align-items: flex-end;
        justify-content: space-between;
        gap: var(--space-3);
      }

      .try-quality > .try-quality-field {
        flex: 0 1 15rem;
        min-width: 0;
      }

      .try-quality > button {
        min-height: var(--control-md);
      }

      /* Outcomes: busy is one line, nothing found and errors are notices, success is one line. */
      .try-busy {
        display: grid;
        gap: var(--space-1);
      }

      .try-busy > small,
      .try-outcome-meta {
        color: inherit;
        font-size: var(--text-xs);
        font-variant-numeric: tabular-nums;
        opacity: 0.85;
      }

      .try-busy > small {
        color: var(--color-ink-muted);
        opacity: 1;
      }

      .try-summary {
        display: flex;
        flex-wrap: wrap;
        align-items: center;
        gap: var(--space-2);
        margin: 0;
        font-size: var(--text-sm);
      }

      .try-summary > svg {
        color: var(--color-success);
      }

      .try-summary > strong {
        color: var(--color-ink);
        font-weight: 600;
      }

      .try-summary > span {
        color: var(--color-ink-muted);
      }

      /* Lists. */
      .try-list {
        margin: 0;
        overflow: hidden;
        border-radius: var(--radius-lg);
        background: var(--color-panel-raised);
        padding: var(--space-1) 0;
        list-style: none;
      }

      .try-row {
        display: grid;
        grid-template-columns: 3.5rem minmax(0, 1fr) auto;
        align-items: center;
        gap: var(--space-4);
        padding: var(--space-3) var(--space-4);
      }

      .try-row + .try-row {
        border-top: 1px solid var(--color-edge);
      }

      .try-art {
        width: 3.5rem;
        height: 3.5rem;
        overflow: hidden;
        border-radius: var(--radius-sm);
        background: var(--color-surface-raised);
      }

      .try-art--round {
        border-radius: 50%;
      }

      .try-art--large {
        width: 5rem;
        height: 5rem;
        border-radius: var(--radius-md);
      }

      .try-row-copy {
        display: grid;
        min-width: 0;
        gap: 0.125rem;
      }

      .try-row-copy > strong {
        display: flex;
        align-items: center;
        gap: var(--space-2);
        min-width: 0;
        color: var(--color-ink);
        font-size: var(--text-md);
        font-weight: 500;
        line-height: 1.5rem;
      }

      .try-row-copy > strong > span,
      .try-row-copy > small {
        min-width: 0;
        overflow: hidden;
        text-overflow: ellipsis;
        white-space: nowrap;
      }

      .try-row-copy > small {
        color: var(--color-ink-muted);
        font-size: var(--text-sm);
        line-height: 1.25rem;
      }

      .try-row-copy > .try-ids {
        display: flex;
        gap: var(--space-3);
        font-size: 0.8125rem;
        font-variant-numeric: tabular-nums;
        opacity: 0.85;
      }

      .try-explicit {
        display: inline-grid;
        width: 1.125rem;
        height: 1.125rem;
        flex-shrink: 0;
        place-items: center;
        border-radius: 3px;
        background: var(--color-ink-muted);
        color: var(--color-panel);
        font-size: 0.6875rem;
        font-weight: 800;
        text-decoration: none;
      }

      .try-row-end {
        display: flex;
        align-items: center;
        gap: var(--space-2);
      }

      .try-duration {
        min-width: 2.5rem;
        color: var(--color-ink-muted);
        font-size: var(--text-sm);
        font-variant-numeric: tabular-nums;
        text-align: right;
      }

      .try-row-actions {
        display: flex;
        gap: 0;
      }

      .try-row-actions > button {
        border-radius: 50%;
        color: var(--color-ink-muted);
      }

      .try-row-actions > button:hover:not(:disabled) {
        color: var(--color-ink);
      }

      /* Cards for lyrics, media and explanations. */
      .try-card {
        display: grid;
        gap: var(--space-3);
        border-radius: var(--radius-lg);
        background: var(--color-panel-raised);
        padding: var(--space-4) var(--space-5);
      }

      .try-facts {
        display: flex;
        flex-wrap: wrap;
        align-items: center;
        gap: var(--space-2) var(--space-4);
        margin: 0;
        color: var(--color-ink-muted);
        font-size: var(--text-sm);
      }

      .try-pill {
        border-radius: var(--radius-sm);
        background: var(--md-sys-color-secondary-container);
        color: var(--md-sys-color-on-secondary-container);
        padding: 0.25rem 0.75rem;
        font-weight: 600;
      }

      .try-lyric-lines {
        display: grid;
        gap: var(--space-2);
        margin: 0;
        overflow: auto;
        padding: 0;
        list-style: none;
      }

      .try-lyric-lines > li {
        display: grid;
        grid-template-columns: 4.75rem minmax(0, 1fr);
        gap: var(--space-3);
        color: var(--color-ink);
        font-size: var(--text-md);
        line-height: 1.5rem;
      }

      .try-lyric-lines.untimed > li {
        grid-template-columns: minmax(0, 1fr);
      }

      .try-lyric-lines time {
        color: var(--color-ink-muted);
        font-size: var(--text-sm);
        font-variant-numeric: tabular-nums;
        line-height: 1.5rem;
      }

      .try-playlist-head {
        display: flex;
        align-items: center;
        gap: var(--space-4);
      }

      .try-playlist-head > span {
        display: grid;
        gap: var(--space-1);
        min-width: 0;
      }

      .try-playlist-head strong {
        font-family: var(--font-display);
        font-size: 1.25rem;
        font-weight: 500;
        overflow-wrap: anywhere;
      }

      .try-playlist-head small {
        color: var(--color-ink-muted);
        font-size: var(--text-sm);
      }

      .try-media-title {
        display: flex;
        align-items: center;
        gap: var(--space-3);
        min-width: 0;
      }

      .try-media-title > strong {
        overflow: hidden;
        font-size: var(--text-md);
        font-weight: 500;
        text-overflow: ellipsis;
        white-space: nowrap;
      }

      .try-media-icon {
        display: grid;
        width: 2.5rem;
        height: 2.5rem;
        flex-shrink: 0;
        place-items: center;
        border-radius: 50%;
        background: var(--md-sys-color-primary-container);
        color: var(--md-sys-color-on-primary-container);
      }

      .try-media audio {
        width: 100%;
      }

      .try-media-facts {
        display: grid;
        grid-template-columns: repeat(auto-fit, minmax(9.5rem, 1fr));
        gap: var(--space-3) var(--space-4);
        margin: 0;
      }

      .try-media-facts dt {
        color: var(--color-ink-muted);
        font-size: var(--text-sm);
      }

      .try-media-facts dd {
        margin: 0;
        color: var(--color-ink);
        font-size: var(--text-md);
        font-variant-numeric: tabular-nums;
        font-weight: 500;
      }

      .try-media-actions {
        display: flex;
        flex-wrap: wrap;
        align-items: center;
        justify-content: space-between;
        gap: var(--space-3);
        border-top: 1px solid var(--color-edge);
        padding-top: var(--space-3);
      }

      .try-media-actions > small {
        color: var(--color-ink-muted);
        font-size: var(--text-sm);
      }

      .try-explain-card {
        display: flex;
        flex-wrap: wrap;
        align-items: center;
        justify-content: space-between;
      }

      .try-explain-card > p {
        flex: 1 1 16rem;
        margin: 0;
        color: var(--color-ink);
        font-size: var(--text-sm);
      }
    }

    @media (max-width: 599px) {
      .try-fields--two {
        grid-template-columns: minmax(0, 1fr);
      }
      .try-lyrics {
        max-height: 50dvh;
      }
    }

    @media (max-width: 760px) {
      .try-chips {
        flex-wrap: nowrap;
        margin: 0 calc(var(--space-4) * -1);
        overflow-x: auto;
        padding: 0 var(--space-4) var(--space-1);
        scrollbar-width: none;
      }

      .try-chips.try-suggestions {
        flex-wrap: wrap;
        margin: 0;
        padding: 0;
      }

      .try-chips::-webkit-scrollbar {
        display: none;
      }

      .try-chip {
        flex-shrink: 0;
      }

      .try-row {
        grid-template-columns: 3rem minmax(0, 1fr) auto;
        row-gap: var(--space-1);
        gap: var(--space-3);
      }

      .try-row-end {
        flex-direction: column;
        align-items: flex-end;
        gap: 0;
      }

      .try-row:has(.try-row-actions > :nth-child(2)) {
        grid-template-columns: 3rem minmax(0, 1fr);
      }

      .try-row:has(.try-row-actions > :nth-child(2)) .try-row-end {
        grid-column: 2;
        flex-direction: row;
        align-items: center;
        justify-content: space-between;
        gap: var(--space-2);
      }

      .try-art {
        width: 3rem;
        height: 3rem;
      }

      .try-lyric-lines > li {
        grid-template-columns: 4rem minmax(0, 1fr);
        font-size: var(--text-sm);
      }

      .try-quality > .try-quality-field,
      .try-quality > button {
        flex: 1 1 100%;
      }
    }
  }
</style>
