<script lang="ts">
  import AdvancedFold from "$lib/components/patterns/AdvancedFold.svelte";
  import RefreshButton from "$lib/components/RefreshButton.svelte";
  import { countLabel, countNoun } from "$lib/count-label";
  import { toast } from "$lib/toasts";
  import { formatLocalTime } from "$lib/dates";
  import { onMount } from "svelte";
  import { Checkbox } from "$lib/components/ui/checkbox";
  import { Popover } from "$lib/components/ui/popover";
  import PageStatus from "$lib/components/patterns/PageStatus.svelte";
  import Fact from "$lib/components/patterns/Fact.svelte";
  import Facts from "$lib/components/patterns/Facts.svelte";
  import FilterSegments from "$lib/components/patterns/FilterSegments.svelte";
  import ItemRow from "$lib/components/patterns/ItemRow.svelte";
  import SidePanel from "$lib/components/patterns/SidePanel.svelte";
  import StatePill from "$lib/components/patterns/StatePill.svelte";
  import RowsSkeleton from "$lib/components/patterns/RowsSkeleton.svelte";
  import EmptyState from "$lib/components/patterns/EmptyState.svelte";
  import ErrorState from "$lib/components/patterns/ErrorState.svelte";
  import { Button } from "$lib/components/ui/button";
  import { ChevronDown, MoreHorizontal, Server } from "@lucide/svelte";
  import DataTable, { type DataColumn } from "$lib/components/patterns/DataTable.svelte";
  import Field from "$lib/components/patterns/Field.svelte";
  import InlineLoading from "$lib/components/patterns/InlineLoading.svelte";
  import Notice from "$lib/components/patterns/Notice.svelte";
  import OverflowMenu from "$lib/components/patterns/OverflowMenu.svelte";
  import PageHeader from "$lib/components/patterns/PageHeader.svelte";
  import { Input } from "$lib/components/ui/input";
  import ConfirmDialog from "$lib/components/ConfirmDialog.svelte";

  import MediaArtwork from "$lib/components/MediaArtwork.svelte";
  import MixCover from "$lib/components/MixCover.svelte";
  import LikedSongsArt from "$lib/components/patterns/LikedSongsArt.svelte";
  import SearchField from "$lib/components/SearchField.svelte";
  import SelectField from "$lib/components/SelectField.svelte";
  import { reportHref } from "$lib/support";
  import {
    auth,
    home,
    type PlaylistConsentStatus,
    matchReview,
    mixes,
    playlistLinks,
    activityWork,
    type MatchReviewItem,
    type PlaylistCopy,
    type PlaylistDetails,
    type PlaylistLink,
    type PlaylistRemovalPreview,
    type PlaylistTrack,
    type ProviderDefinition,
  } from "$lib/api";
  import { relativeTime } from "$lib/activity";
  import {
    canFixOrderWithNewCopy,
    canRemovePlaylistFromApps,
    syncsToJellyfin,
    filterPlaylists,
    filterTracks,
    formatDuration,
    listeningTime,
    mediaServerName,
    firstSyncFailureReason,
    isReviewTrack,
    isServiceMix,
    isPlaylistMix,
    isPlaylistInApps,
    jellyfinPlaylistWarning,
    playlistOutcomeLabel,
    playlistRestoredMessage,
    runBounded,
    scheduleCadence,
    scheduleZoneLabel,
    type PlaylistMix,
    type PlaylistSort,
    type TrackRouteFilter,
    type TrackSort,
  } from "$lib/playlists";
  import { createRefreshScheduler, liveUpdates } from "$lib/live-updates.svelte";
  import { providerDisplayName } from "$lib/sources";

  let {
    initialId = "",
    currentUserId = "",
    administrator = false,
  }: { initialId?: string; currentUserId?: string; administrator?: boolean } = $props();

  let playlists = $state<PlaylistLink[]>([]);
  let consent = $state<PlaylistConsentStatus | null>(null);
  let removingMix = $state<{ id: string; name: string } | null>(null);
  // Stop syncing and keep the playlist as it is, and adding a playlist's streaming-only songs to the library.
  let unlinking = $state<{ id: string; name: string } | null>(null),
    unlinkError = $state(""),
    unlinkBusy = $state(false);
  let adding = $state<{
      id: string;
      name: string;
      count: number | null;
      songs: Array<{ title: string; artist: string }>;
    } | null>(null),
    addError = $state(""),
    addBusy = $state(false);
  async function unlink() {
    const target = unlinking;
    if (!target || unlinkBusy) return;
    unlinkBusy = true;
    unlinkError = "";
    try {
      const done = await playlistLinks.unlink(target.id);
      unlinking = null;
      if (selectedId === target.id) detailOpen = false;
      toast.success(
        `${done.playlistName} is no longer synced. Its ${countLabel(done.keptSongs, "song")} stay in your media server.`,
      );
      await refresh();
    } catch (cause) {
      unlinkError = cause instanceof Error ? cause.message : "Syncing could not be stopped.";
    } finally {
      unlinkBusy = false;
    }
  }
  async function previewAdditions(target: { id: string; name: string }) {
    adding = { ...target, count: null, songs: [] };
    addError = "";
    try {
      const found = await playlistLinks.libraryAdditions(target.id);
      if (adding?.id === target.id) adding = { ...target, count: found.count, songs: found.songs };
    } catch (cause) {
      if (adding?.id === target.id) {
        adding = { ...target, count: 0, songs: [] };
        addError = cause instanceof Error ? cause.message : "The songs could not be listed.";
      }
    }
  }
  async function addStreamingSongs() {
    const target = adding;
    if (!target || addBusy || !target.count) return;
    addBusy = true;
    addError = "";
    try {
      const done = await playlistLinks.addToLibrary(target.id);
      adding = null;
      toast.success(
        done.queued
          ? `Adding ${countLabel(done.queued, "song")} to your library, one at a time. Watch them in Activity.`
          : "Those songs are already being added.",
      );
    } catch (cause) {
      addError = cause instanceof Error ? cause.message : "The songs could not be added.";
    } finally {
      addBusy = false;
    }
  }
  let removingPlaylist = $state<PlaylistLink | null>(null);
  let removalPreview = $state<PlaylistRemovalPreview | null>(null);
  let removalPreviewLoading = $state(false),
    removalPreviewError = $state("");
  let removalPreviewRequest = 0;
  let removing = $state(false),
    removeError = $state("");
  let rebuildingPlaylist = $state<PlaylistLink | null>(null);
  let rebuilding = $state(false),
    rebuildError = $state("");
  let keptMixes = $state<PlaylistMix[]>([]);
  let copies = $state<PlaylistCopy[]>([]);
  let copiesError = $state("");
  let providers = $state<ProviderDefinition[]>([]);
  let details = $state<PlaylistDetails | null>(null);
  let detailOpen = $state(false);
  let selectedId = $state("");
  let query = $state("");
  let stateFilter = $state<"all" | "ready" | "attention" | "paused">("all");
  let sort = $state<PlaylistSort>("name");
  let trackQuery = $state("");
  let routeFilter = $state<TrackRouteFilter>("all");
  let trackSort = $state<TrackSort>("position");
  let trackReversed = $state(false);
  let loading = $state(true);
  let detailLoading = $state(false);
  let detailError = $state("");
  let exportError = $state("");
  let refreshing = $state(false);
  let passiveRefreshing = $state(false);
  let error = $state("");
  let degraded = $state("");
  let action = $state("");
  let refreshQueued = false;
  let detailRequest = 0;
  let detailWasOpen = false;
  let detailReturnFocus: HTMLElement | null = null;
  let matchWasOpen = false;
  let matchReturnFocus: HTMLElement | null = null;
  let refreshInFlight = false;
  let addOpen = $state(false);
  let LoadedAddDialog = $state<typeof import("$lib/components/AddPlaylistDialog.svelte").default | null>(null);
  let fileOpen = $state(false);
  let LoadedFileDialog = $state<typeof import("$lib/components/PlaylistFileImportDialog.svelte").default | null>(null);
  $effect(() => {
    if (fileOpen && !LoadedFileDialog)
      void import("$lib/components/PlaylistFileImportDialog.svelte")
        .then(module => (LoadedFileDialog = module.default))
        .catch(() => {
          fileOpen = false;
          toast.error("The file import dialog could not load. Try again.");
        });
  });
  let sourceFilter = $state("");
  let songsOpen = $state(true);
  $effect(() => {
    if (addOpen && !LoadedAddDialog)
      void import("$lib/components/AddPlaylistDialog.svelte")
        .then(module => (LoadedAddDialog = module.default))
        .catch(() => {
          addOpen = false;
          toast.error("The import dialog could not load. Try again.");
        });
  });
  let operationJobId = $state("");
  let matchOpen = $state(false);
  let LoadedMatchDialog = $state<typeof import("$lib/components/MatchDialog.svelte").default | null>(null);
  let selectedMatch = $state<MatchReviewItem | null>(null);
  let matchLoading = $state("");
  let trackMenuOpen = $state<number | null>(null);
  const trackColumnOptions = [
    { id: "position", label: "Playlist number" },
    { id: "artist", label: "Artist" },
    { id: "album", label: "Album" },
    { id: "route", label: "Plays from" },
    { id: "duration", label: "Duration" },
  ] as const;
  type TrackColumn = (typeof trackColumnOptions)[number]["id"];
  const defaultTrackColumns: Record<TrackColumn, boolean> = {
    position: true,
    artist: true,
    album: true,
    route: true,
    duration: true,
  };
  let trackColumns = $state<Record<TrackColumn, boolean>>({ ...defaultTrackColumns });
  let nextSyncAt = $state<string | null>(null);
  let scheduleEditorOpen = $state(false);
  let scheduleCron = $state("");
  let scheduleTimeZone = $state("");
  let scheduleEnabled = $state(true);
  let scheduleSaving = $state(false);
  let scheduleError = $state("");
  let settingsOpen = $state(false);
  let exporting = $state<{ id: string; name: string } | null>(null),
    exportOpen = $state(false);
  // The export and removal dialogs load the first time they open and stay mounted after, so they keep their close animation.
  let exportUsed = $state(false),
    removalUsed = $state(false);
  $effect(() => {
    if (exportOpen) exportUsed = true;
  });
  $effect(() => {
    if (removingPlaylist) removalUsed = true;
  });
  let sourceUpdateOpen = $state(false);
  let rematchOpen = $state(false);

  const playlistCount = $derived(playlists.length + keptMixes.length);
  const allPlaylists = $derived([...playlists, ...keptMixes]);
  const attentionCount = $derived(allPlaylists.filter(needsLook).length);
  const healthyCount = $derived(
    playlists.filter(item => item.enabled && !needsLook(item)).length +
      keptMixes.filter(item => item.publication?.status === "healthy").length,
  );
  const orderCount = $derived(playlists.filter(item => orderUpdating(item) && !needsLook(item)).length);
  const totalSongs = $derived(allPlaylists.reduce((sum, item) => sum + (item.trackCount ?? 0), 0));
  const visiblePlaylists = $derived(
    filterPlaylists<PlaylistLink | PlaylistMix>(allPlaylists, query, "all", sort).filter(
      item =>
        (!sourceFilter || (!isPlaylistMix(item) && item.sourceProviderId === sourceFilter)) &&
        (stateFilter === "all" ||
          (stateFilter === "attention"
            ? needsLook(item)
            : isPlaylistMix(item)
              ? stateFilter === "ready" && item.publication?.status === "healthy"
              : stateFilter === "paused"
                ? !item.enabled
                : item.enabled && !needsLook(item))),
    ),
  );

  // Only shown where a playlist differs from its group: a feed whose songs fill the library, or your own that doesn't.
  // Where each song plays from shows only in an opened playlist's song table, so it loads with the first one.
  let trackRoutesModule: Promise<typeof import("$lib/components/TrackRoutes.svelte").default> | undefined;
  const loadTrackRoutes = () =>
    (trackRoutesModule ??= import("$lib/components/TrackRoutes.svelte").then(module => module.default));
  const trackRoutes = $derived(details ? loadTrackRoutes() : undefined);
  let clipButtonModule: Promise<typeof import("$lib/components/SongClipButton.svelte").default> | undefined;
  const loadClipButton = () =>
    (clipButtonModule ??= import("$lib/components/SongClipButton.svelte").then(module => module.default));
  const clipButton = $derived(details ? loadClipButton() : undefined);

  // A service's saved songs (Spotify Liked Songs) have no cover of their own; they show the shared Liked Songs art.
  const savedSongs = (playlist: { sourcePlaylistId?: string | null }) => playlist.sourcePlaylistId === "liked-songs";

  function libraryNote(item: PlaylistLink) {
    const own = (item.playlistKind ?? "yours") === "yours";
    const counts = item.countsTowardLibrary ?? own;
    return own === counts ? "" : counts ? " · Songs in your library" : " · Playlist only";
  }
  // Allstarr may edit the Jellyfin copy and puts its order back at the next sync, so nothing needs you.
  function orderUpdating(item: PlaylistLink) {
    const codes = item.lastRunCode?.split(",").map(code => code.trim()) ?? [];
    return (
      syncsToJellyfin(item) &&
      codes.includes("order") &&
      !codes.includes("credential_expired") &&
      Boolean(consent?.granted && !consent.needsSignIn)
    );
  }
  function needsLook(item: PlaylistLink | PlaylistMix) {
    if (isPlaylistMix(item)) return !item.publication || item.publication.status === "needsLook";
    return (
      !item.enabled ||
      item.firstSync?.state === "failed" ||
      item.metrics.review > 0 ||
      item.unmatchedCount > 0 ||
      item.metrics.rejected > 0 ||
      (Boolean(jellyfinPlaylistWarning(item, providerName(item.sourceProviderId))) && !orderUpdating(item)) ||
      item.lastRunCode === "backend_access_missing"
    );
  }
  // What a playlist that has never finished a sync says where its song count would be.
  function firstSyncText(sync: NonNullable<PlaylistLink["firstSync"]>, paused = false) {
    // A paused playlist doesn't sync until it is resumed, so it isn't waiting for anything.
    if (paused && sync.state !== "running") return "Paused before its first sync";
    if (sync.state === "running") return "Syncing for the first time";
    if (sync.state === "failed") return "First sync failed";
    if (sync.state === "queued")
      return sync.scheduledAt ? `First sync at ${formatLocalTime(sync.scheduledAt)}` : "First sync is queued";
    return "Not synced yet";
  }
  function rowState(item: PlaylistLink | PlaylistMix) {
    if (isPlaylistMix(item))
      return item.publication?.status === "updating" ? "Updating" : needsLook(item) ? "Needs a look" : "Healthy";
    if (!item.enabled) return "Paused";
    if (item.firstSync) return item.firstSync.state === "failed" ? "First sync failed" : "First sync";
    if (item.lastRunCode === "backend_access_missing") return "Access needed";
    if (needsLook(item)) return "Needs a look";
    return orderUpdating(item) ? "Updating order" : "Healthy";
  }
  // Playlists you made first, then the ones a service makes for you, then ones followed from someone else.
  const playlistGroups = $derived(
    [
      {
        id: "yours",
        label: "Your playlists",
        note: "",
        items: visiblePlaylists.filter(item => !isPlaylistMix(item) && (item.playlistKind ?? "yours") === "yours"),
      },
      {
        id: "feed",
        label: "Feeds",
        note: "Made for you by a service",
        items: visiblePlaylists.filter(item => isPlaylistMix(item) || item.playlistKind === "feed"),
      },
      {
        id: "followed",
        label: "Followed",
        note: "Made by someone else",
        items: visiblePlaylists.filter(item => !isPlaylistMix(item) && item.playlistKind === "followed"),
      },
    ].filter(group => group.items.length),
  );
  const panelPlaylists = $derived(
    playlistGroups.flatMap(group => group.items).filter((item): item is PlaylistLink => !isPlaylistMix(item)),
  );
  const panelPosition = $derived(panelPlaylists.findIndex(item => item.id === selectedId));
  const refreshablePlaylists = $derived(playlists.filter(playlist => playlist.importMode === "linked"));
  const projectedTracks = $derived.by((): PlaylistTrack[] => {
    if (!details) return [];
    // Playlists written into the media server have no separate listener projection; show their source rows.
    if (!details.clientProjection)
      return details.tracks.map(track => ({
        ...track,
        routeKind: track.routeKind === "unresolved" ? "unmatched" : track.routeKind,
      }));
    const sourceTracks = new Map(details.tracks.map(track => [track.sourcePosition, track]));
    return details.clientProjection.tracks.map(track => {
      const source = sourceTracks.get(track.sourcePosition);
      return {
        sourcePosition: track.sourcePosition,
        position: track.position,
        externalSnapshotId: source?.externalSnapshotId ?? "",
        title: track.title,
        artists: track.artists,
        album: track.album,
        isrc: source?.isrc,
        durationMs: track.durationMs,
        // A song added on the media server has no source song to take a cover from; its file has one.
        artworkUrl:
          source || !track.itemId
            ? source?.artworkUrl
            : `/api/admin/downloads/artwork/${encodeURIComponent(track.itemId)}`,
        backendItemId: track.itemId,
        routeKind: track.routeKind === "unresolved" ? "unmatched" : track.routeKind,
        routeProviderId: track.routeProviderId,
        matchState: source?.matchState,
        targetEligible: source?.targetEligible,
        outcomeCode: source?.outcomeCode,
        targetStatus: source?.targetStatus,
        providerRoutes: source?.providerRoutes ?? [],
        // A row with no source song behind it is one the listener put into the playlist on the media server.
        addedInTarget: !source,
      };
    });
  });
  const targetName = $derived(details ? providerName(details.targetProtocol) : "");
  const sourceChanges = $derived.by(() => {
    const changes = details?.reconciliation;
    if (!changes) return "";
    return (
      [
        [changes.addedPositions.length, "added"],
        [changes.removedPositions.length, "removed"],
        [changes.movedPositions.length, "moved"],
        [changes.duplicatedPositions.length, "duplicated"],
        [changes.changedPositions.length, "changed"],
      ]
        .filter(([count]) => count)
        .map(([count, label]) => `${count} ${label}`)
        .join(", ") || "No changes"
    );
  });
  const visibleTracks = $derived.by(() => {
    const tracks = filterTracks(projectedTracks, trackQuery, routeFilter, trackSort);
    return trackReversed ? tracks.toReversed() : tracks;
  });
  // A long playlist draws its rows as they are scrolled to: a thousand rows at once take seconds to draw, and every
  // filter keystroke would draw them again. Filtering and sorting still go over every song.
  const trackPage = 100;
  const trackListKey = $derived(`${selectedId}|${trackQuery}|${routeFilter}|${trackSort}|${trackReversed}`);
  let trackWindow = $state({ key: "", count: trackPage });
  const tracksShown = $derived(trackWindow.key === trackListKey ? trackWindow.count : trackPage);
  const shownTracks = $derived(
    visibleTracks.length > tracksShown ? visibleTracks.slice(0, tracksShown) : visibleTracks,
  );
  // Another filter, order or playlist starts from the first rows again, also when the earlier one comes back. It starts
  // at the top too: a table left scrolled to its end stays pinned there as rows come back, and would draw them all.
  let trackTable = $state<HTMLElement>();
  $effect(() => {
    if (trackWindow.key && trackWindow.key !== trackListKey) trackWindow = { key: "", count: trackPage };
  });
  $effect(() => {
    void trackListKey;
    trackTable?.querySelector(".track-scroll")?.scrollTo({ top: 0 });
  });
  function drawMoreTracks(node: HTMLElement) {
    const observer = new IntersectionObserver(
      entries => {
        if (entries.some(entry => entry.isIntersecting))
          trackWindow = { key: trackListKey, count: tracksShown + trackPage };
      },
      { root: node.closest(".track-scroll"), rootMargin: "800px 0px" },
    );
    observer.observe(node);
    return { destroy: () => observer.disconnect() };
  }
  // The track table sorts from its headers: a second press reverses the order and a third goes back to the playlist's
  // own order, which has no header while "#" is hidden. Time runs longest first.
  const trackSortDirection = $derived((trackSort === "duration") !== trackReversed ? "descending" : "ascending");
  function sortTracks(key: string) {
    if (!["position", "title", "route", "duration"].includes(key)) return;
    if (trackSort !== key) {
      trackSort = key as TrackSort;
      trackReversed = false;
    } else if (trackReversed) resetTrackSort();
    else trackReversed = true;
  }
  function resetTrackSort() {
    trackSort = "position";
    trackReversed = false;
  }
  const selected = $derived(playlists.find(playlist => playlist.id === selectedId));
  const visibleTrackColumnCount = $derived(trackColumnOptions.filter(column => trackColumns[column.id]).length);
  const trackTableColumns = $derived.by(() => {
    const columns: (DataColumn | false)[] = [
      trackColumns.position && {
        key: "position",
        label: "#",
        width: "3.75rem",
        class: "track-index",
        sortable: true,
      },
      { key: "title", label: "Track", sortable: true },
      trackColumns.artist && { key: "artist", label: "Artist", width: "12rem" },
      trackColumns.album && { key: "album", label: "Album", width: "14rem" },
      trackColumns.route && { key: "route", label: "Plays from", width: "12rem", sortable: true },
      trackColumns.duration && {
        key: "duration",
        label: "Time",
        width: "5rem",
        sortable: true,
        align: "end",
        class: "track-duration",
      },
      { key: "details", label: "", srLabel: "Details", width: "3.25rem" },
    ];
    return columns.filter((column): column is DataColumn => Boolean(column));
  });
  const trackTableMinWidth = $derived(
    20 +
      (trackColumns.position ? 3.75 : 0) +
      (trackColumns.artist ? 12 : 0) +
      (trackColumns.album ? 14 : 0) +
      (trackColumns.route ? 12 : 0) +
      (trackColumns.duration ? 5 : 0),
  );

  $effect(() => {
    if (detailOpen) {
      detailWasOpen = true;
      return;
    }
    if (!detailWasOpen) return;
    detailWasOpen = false;
    selectedId = "";
    details = null;
    operationJobId = "";
    detailLoading = false;
    detailError = "";
    detailRequest++;
    const returnFocus = detailReturnFocus;
    detailReturnFocus = null;
    queueMicrotask(() => {
      if (returnFocus?.isConnected) returnFocus.focus();
    });
  });

  $effect(() => {
    if (matchOpen) {
      matchWasOpen = true;
      return;
    }
    if (!matchWasOpen) return;
    matchWasOpen = false;
    const returnFocus = matchReturnFocus;
    matchReturnFocus = null;
    queueMicrotask(() => {
      if (returnFocus?.isConnected) returnFocus.focus();
    });
  });

  function providerName(providerId?: string | null) {
    // A playlist imported from a file has no service behind it.
    if (providerId === "file") return "File";
    return mediaServerName(providerId) ?? providerDisplayName(providers, providerId, "Unresolved");
  }

  function editSchedule() {
    if (!details) return;
    scheduleCron = details.schedule?.cronExpression ?? "0 3 * * *";
    scheduleTimeZone = details.schedule?.timeZoneId || Intl.DateTimeFormat().resolvedOptions().timeZone || "UTC";
    scheduleEnabled = details.schedule?.enabled ?? true;
    scheduleError = "";
  }

  async function saveSchedule(event: SubmitEvent) {
    event.preventDefault();
    if (!details || scheduleSaving) return;
    scheduleSaving = true;
    scheduleError = "";
    try {
      const next = details.schedule
        ? await playlistLinks.updateSchedule(details.schedule, {
            cronExpression: scheduleCron,
            timeZoneId: scheduleTimeZone,
            enabled: scheduleEnabled,
          })
        : await playlistLinks.createSchedule(details.id, {
            cronExpression: scheduleCron,
            timeZoneId: scheduleTimeZone,
            overlapPolicy: "skip",
            misfirePolicy: "runOnce",
            enabled: scheduleEnabled,
          });
      details = { ...details, schedule: next };
      scheduleEditorOpen = false;
      toast.success("Automatic update schedule saved.");
      await refresh();
    } catch (cause) {
      scheduleError = cause instanceof Error ? cause.message : "The schedule could not be saved.";
    } finally {
      scheduleSaving = false;
    }
  }

  async function loadDetails(id: string, returnFocus?: HTMLElement) {
    const changingPlaylist = id !== selectedId;
    if (returnFocus) detailReturnFocus = returnFocus;
    selectedId = id;
    if (changingPlaylist) {
      details = null;
      songsOpen = true;
      operationJobId = "";
      exportError = "";
      trackQuery = "";
      routeFilter = "all";
      resetTrackSort();
    }
    detailOpen = true;
    detailLoading = changingPlaylist || !details;
    detailError = "";
    const request = ++detailRequest;
    try {
      const next = await playlistLinks.details(id, "resolved");
      if (request === detailRequest && selectedId === id) details = next;
    } catch (cause) {
      if (request === detailRequest)
        detailError = cause instanceof Error ? cause.message : "Playlist details are unavailable.";
    } finally {
      if (request === detailRequest) detailLoading = false;
    }
  }

  async function refresh(passive = false) {
    if (refreshInFlight) {
      if (!passive) refreshQueued = true;
      return;
    }
    refreshInFlight = true;
    if (passive) passiveRefreshing = true;
    else refreshing = true;
    error = "";
    degraded = "";
    try {
      const mixesRequest = Promise.allSettled([currentUserId ? mixes.list() : Promise.resolve([])]);
      const [linksResult, schemaResult, copiesResult] = await Promise.allSettled([
        playlistLinks.list(),
        home.schema(),
        currentUserId ? playlistLinks.copies(currentUserId) : Promise.resolve([]),
      ]);
      if (copiesResult.status === "fulfilled") {
        copies = copiesResult.value;
        copiesError = "";
      } else copiesError = "Your playlist copies could not be checked. Refresh to try again.";
      if (linksResult.status === "rejected") {
        error = linksResult.reason instanceof Error ? linksResult.reason.message : "Playlists are unavailable.";
      } else {
        playlists = linksResult.value.playlistLinks.filter(isPlaylistInApps);
        const scheduled = await activityWork.tasks().catch(() => null);
        nextSyncAt =
          (scheduled?.items ?? [])
            .filter(
              item =>
                item.enabled &&
                item.runPlaylistLinkId &&
                playlists.some(playlist => playlist.id === item.runPlaylistLinkId) &&
                item.nextRunAt,
            )
            .map(item => item.nextRunAt!)
            .toSorted()[0] ?? null;
        const nextId = playlists.some(playlist => playlist.id === selectedId) ? selectedId : "";
        if (nextId && (detailOpen || initialId === nextId)) await loadDetails(nextId);
        else {
          selectedId = "";
          details = null;
        }
      }
      if (schemaResult.status === "fulfilled") providers = schemaResult.value.providers;
      else degraded = "Provider names and artwork are temporarily unavailable.";
      if (playlists.length || error) loading = false;
      const [mixesResult] = await mixesRequest;
      if (mixesResult.status === "fulfilled") {
        const nextMixes: PlaylistMix[] = mixesResult.value
          .filter(mix => mix.inApps && mix.kind !== "external" && !playlists.some(playlist => playlist.id === mix.id))
          .map(mix => ({ ...mix, trackCount: null }));
        const results = await runBounded(nextMixes, 3, async mix => {
          mix.trackCount = (await mixes.get(mix.id)).songs.length;
        });
        keptMixes = nextMixes;
        if (results.some(result => result.status === "rejected"))
          degraded = [degraded, "Some mix song counts are temporarily unavailable."].filter(Boolean).join(" ");
      } else degraded = [degraded, "Your mixes are temporarily unavailable."].filter(Boolean).join(" ");
      loading = false;
    } finally {
      refreshInFlight = false;
      if (passive) passiveRefreshing = false;
      else refreshing = false;
      if (refreshQueued) {
        refreshQueued = false;
        void refresh();
      }
    }
  }

  const refreshScheduler = createRefreshScheduler(() => refresh(true));
  const scheduleRefresh = refreshScheduler.schedule;

  function hasCopy(playlist: PlaylistLink) {
    const same = (left?: string | null, right?: string | null) =>
      Boolean(left && right && left.replaceAll("-", "").toLowerCase() === right.replaceAll("-", "").toLowerCase());
    return copies.some(
      copy =>
        copy.backendInstanceId === playlist.targetBackendInstanceId &&
        (same(copy.originalPlaylistId, playlist.virtualPlaylistId) ||
          same(copy.id, playlist.virtualPlaylistId) ||
          same(copy.originalTargetPlaylistId, playlist.targetPlaylistId)),
    );
  }

  function confirmRebuild(playlist: PlaylistLink) {
    if (action || rebuilding || !canFixOrderWithNewCopy(playlist)) return;
    rebuildError = "";
    rebuildingPlaylist = playlist;
  }

  async function rebuildPlaylist() {
    if (!rebuildingPlaylist || rebuilding || action) return;
    rebuilding = true;
    action = "rebuild";
    rebuildError = "";
    try {
      await playlistLinks.rebuild(rebuildingPlaylist.id);
      rebuildingPlaylist = null;
      toast.success("Playlist order fixed in Jellyfin.");
      await refresh();
    } catch (cause) {
      rebuildError = cause instanceof Error ? cause.message : "The order could not be fixed.";
    } finally {
      rebuilding = false;
      action = "";
    }
  }

  async function run(name: "sync" | "toggle") {
    if (!selected || action) return;
    action = name;
    try {
      if (name === "sync") {
        if (!details) return;
        const result = await playlistLinks.run(selected.id, details.snapshotId);
        operationJobId = result.jobId;
        toast.success(result.created ? "Playlist update queued." : "A playlist update is already queued.");
      } else {
        await playlistLinks.setEnabled(selected.id, selected.revision, !selected.enabled);
        toast.success(selected.enabled ? "Playlist paused." : "Playlist resumed.");
      }
      await refresh();
    } catch (cause) {
      toast.error(cause instanceof Error ? cause.message : "The action failed.");
    } finally {
      action = "";
    }
  }

  async function exportMissingSongs(format: "csv" | "json") {
    if (!selectedId || action) return;
    const id = selectedId;
    action = "export";
    exportError = "";
    try {
      const blob = await playlistLinks.missingSongs(id, format);
      const url = URL.createObjectURL(blob);
      try {
        const link = document.createElement("a");
        link.href = url;
        link.download = `missing-songs.${format}`;
        document.body.appendChild(link);
        link.click();
        link.remove();
      } finally {
        URL.revokeObjectURL(url);
      }
    } catch (cause) {
      if (selectedId === id)
        exportError = cause instanceof Error ? cause.message : "Missing songs could not be exported.";
    } finally {
      action = "";
    }
  }

  async function refreshSources(ids = refreshablePlaylists.map(playlist => playlist.id)) {
    if (action || refreshing || !ids.length) return;
    action = "refresh-sources";
    const started = performance.now();
    const results = await runBounded(ids, 3, async id => {
      await playlistLinks.refresh(id);
    });
    const failed = results.filter(result => result.status === "rejected").length;
    const elapsed = ((performance.now() - started) / 1_000).toFixed(1);
    toast.show(
      failed
        ? `${countLabel(ids.length - failed, "playlist")} refreshed; ${failed} failed in ${elapsed}s.`
        : `${countLabel(ids.length, "playlist")} refreshed in ${elapsed}s.`,
      failed ? "error" : "success",
    );
    action = "";
    await refresh();
  }

  async function playlistAdded(message: string) {
    toast.success(message);
    await refresh();
  }

  async function sourceUpdateQueued(jobId: string, message: string) {
    operationJobId = jobId;
    toast.success(message);
    await refresh();
  }

  async function openTrackMatch(externalSnapshotId: string, returnFocus?: HTMLElement) {
    if (matchLoading) return;
    if (returnFocus) matchReturnFocus = returnFocus;
    matchLoading = externalSnapshotId;
    try {
      const [match, dialog] = await Promise.all([
        matchReview.get(externalSnapshotId),
        LoadedMatchDialog ?? import("$lib/components/MatchDialog.svelte").then(module => module.default),
      ]);
      if (!match) throw new Error("This track no longer has a current match snapshot.");
      selectedMatch = match;
      LoadedMatchDialog = dialog;
      matchOpen = true;
    } catch (cause) {
      toast.error(cause instanceof Error ? cause.message : "Track details are unavailable.");
    } finally {
      matchLoading = "";
    }
  }

  async function removeMix() {
    if (!removingMix || removing) return;
    const target = removingMix;
    removing = true;
    removeError = "";
    try {
      await mixes.remove(target.id);
      keptMixes = keptMixes.filter(mix => mix.id !== target.id);
      playlists = playlists.filter(playlist => playlist.id !== target.id);
      removingMix = null;
      detailOpen = false;
    } catch {
      removeError = "This mix could not be removed. Try again.";
    } finally {
      removing = false;
    }
  }

  function confirmRemoval(playlist: PlaylistLink) {
    removeError = "";
    if (isServiceMix(playlist)) removingMix = playlist;
    else if (canRemovePlaylistFromApps(playlist)) {
      removingPlaylist = playlist;
      void loadRemovalPreview();
    }
  }

  async function loadRemovalPreview() {
    if (!removingPlaylist || removing) return;
    const target = removingPlaylist;
    const request = ++removalPreviewRequest;
    removalPreview = null;
    removalPreviewLoading = true;
    removalPreviewError = "";
    try {
      const preview = await playlistLinks.removalPreview(target.id);
      if (request === removalPreviewRequest && removingPlaylist?.id === target.id) removalPreview = preview;
    } catch (cause) {
      if (request === removalPreviewRequest && removingPlaylist?.id === target.id)
        removalPreviewError =
          cause instanceof Error ? cause.message : "Songs added in Jellyfin could not load. Try again.";
    } finally {
      if (request === removalPreviewRequest) removalPreviewLoading = false;
    }
  }

  async function removePlaylist() {
    if (!removingPlaylist || removing || !removalPreview || removalPreviewLoading || removalPreviewError) return;
    const target = removingPlaylist;
    removing = true;
    removeError = "";
    try {
      const removed = await playlistLinks.removeFromApps(target.id, target.revision);
      if (selectedId === target.id) detailOpen = false;
      playlists = playlists.filter(playlist => playlist.id !== target.id);
      removingPlaylist = null;
      toast.success(`${target.name} removed from your apps`, {
        label: "Undo",
        run: async () => {
          try {
            const restored = await playlistLinks.addToApps(target.id, removed.revision);
            await refresh();
            toast.success(playlistRestoredMessage(target.name, restored.skippedItemCount));
          } catch (cause) {
            toast.error(cause instanceof Error ? cause.message : "The playlist could not be restored. Try again.");
          }
        },
      });
    } catch (cause) {
      removeError = cause instanceof Error ? cause.message : "The playlist could not be removed. Try again.";
    } finally {
      removing = false;
    }
  }

  async function matchSaved(message: string) {
    toast.success(message);
    await refresh();
  }

  function setTrackColumn(column: TrackColumn, visible: boolean) {
    trackColumns = { ...trackColumns, [column]: visible };
    if (!visible && trackSort === column) resetTrackSort();
    localStorage.setItem("allstarr.playlist-track-columns", JSON.stringify(trackColumns));
  }

  onMount(() => {
    try {
      const saved = JSON.parse(localStorage.getItem("allstarr.playlist-track-columns") ?? "{}") as Partial<
        Record<TrackColumn, boolean>
      >;
      trackColumns = Object.fromEntries(
        trackColumnOptions.map(column => [
          column.id,
          typeof saved[column.id] === "boolean" ? saved[column.id] : defaultTrackColumns[column.id],
        ]),
      ) as Record<TrackColumn, boolean>;
    } catch {
      trackColumns = { ...defaultTrackColumns };
    }
    void auth
      .playlistConsent()
      .then(status => {
        consent = status;
      })
      .catch(() => {});
    selectedId = initialId;
    void refresh();
    const unsubscribe = liveUpdates.subscribe(scheduleRefresh);
    return () => {
      unsubscribe();
      refreshScheduler.cancel();
    };
  });
</script>

{#if loading}
  <section aria-label="Loading playlists" aria-busy="true"><RowsSkeleton count={8} /></section>
{:else if error && !playlistCount}
  <ErrorState {administrator} title="Playlists could not load" detail={error} onretry={() => void refresh()} />
{:else}
  <section class="library-playlists" class:panel-open={detailOpen} aria-busy={refreshing || passiveRefreshing}>
    <article class="library-list">
      <PageHeader title="Playlists" class="library-heading" inline>
        {#snippet actions()}
          <RefreshButton
            label="Refresh playlists"
            disabled={Boolean(action) || refreshing}
            onrefresh={() => refreshSources()}
          />
          <Button onclick={() => (addOpen = true)}>Import playlist</Button>
        {/snippet}
      </PageHeader>
      <PageStatus
        label="Playlist status"
        items={[
          { label: countLabel(playlistCount, "playlist"), emphasis: true },
          {
            label: `${countLabel(totalSongs, "song")}${totalSongs && playlists.every(item => item.playableCount === item.trackCount) ? ", all playable" : ""}`,
          },
          ...(orderCount
            ? [
                {
                  label: `Updating the order of ${countLabel(orderCount, "playlist")} at the next sync`,
                },
              ]
            : []),
          ...(nextSyncAt
            ? [
                {
                  label: `Next sync ${formatLocalTime(nextSyncAt)}`,
                },
              ]
            : []),
        ]}
      />
      {#if error || degraded || copiesError}<Notice tone="warn" class="playlists-degraded">
          {error || degraded || copiesError}
          {#snippet action()}<Button variant="text" onclick={() => void refresh()}>Try again</Button>{/snippet}
        </Notice>{/if}
      <div class="library-filters">
        <FilterSegments
          label="Playlist filters"
          value={stateFilter}
          storageKey="allstarr.library.playlists.filter"
          onchange={value => (stateFilter = value as typeof stateFilter)}
          options={[
            { id: "attention", label: "Needs a look", count: attentionCount },
            { id: "ready", label: "Healthy", count: healthyCount },
            { id: "all", label: "All", count: playlistCount },
            ...(playlists.some(item => !item.enabled)
              ? [{ id: "paused", label: "Paused", count: playlists.filter(item => !item.enabled).length }]
              : []),
          ]}
        />
        <div class="library-search">
          <SearchField bind:value={query} label="Filter playlists" placeholder="Search playlists" hiddenLabel />
          <SelectField
            bind:value={sourceFilter}
            label="Playlist source"
            options={[
              { value: "", label: "All sources" },
              ...[...new Set(playlists.map(item => item.sourceProviderId))].map(value => ({
                value,
                label: providerName(value),
              })),
            ]}
          />
          <SelectField
            bind:value={sort}
            label="Sort playlists"
            options={[
              { value: "name", label: "Name" },
              { value: "tracks", label: "Tracks" },
              { value: "coverage", label: "Coverage" },
              { value: "updated", label: "Updated" },
            ]}
          />
        </div>
      </div>
      <div class="library-rows" aria-label="Playlists">
        {#snippet playlistRow(playlist: PlaylistLink | PlaylistMix)}
          <div class="playlist-row">
            {#if isPlaylistMix(playlist)}
              <ItemRow
                title={playlist.name}
                subtitle={`Mix · in your apps · ${playlist.trackCount ?? "?"} ${playlist.trackCount === 1 ? "song" : "songs"}`}
                href={`#/for-you?mix=${encodeURIComponent(playlist.id)}`}
                actionLabel={`Open ${playlist.name} mix`}
                attention={needsLook(playlist)}
              >
                {#snippet leading()}<span class="playlist-art"><MixCover mix={playlist} /></span>{/snippet}
                {#snippet pill()}{#if rowState(playlist) !== "Healthy"}<StatePill
                      tone={needsLook(playlist) ? "warn" : playlist.publication?.status === "updating" ? "info" : "ok"}
                      text={rowState(playlist)}
                    />{/if}{/snippet}
                {#snippet menu()}<OverflowMenu
                    name={playlist.name}
                    items={[
                      {
                        label: "Remove from apps",
                        destructive: true,
                        onSelect: () => {
                          removeError = "";
                          removingMix = playlist;
                        },
                      },
                    ]}
                  />{/snippet}
              </ItemRow>
            {:else}
              <ItemRow
                title={playlist.name}
                subtitle={playlist.firstSync
                  ? `${providerName(playlist.sourceProviderId)} → ${providerName(playlist.targetProtocol)} · ${firstSyncText(playlist.firstSync, !playlist.enabled)}`
                  : `${providerName(playlist.sourceProviderId)} → ${providerName(playlist.targetProtocol)} · ${countLabel(playlist.trackCount, "song")}${playlist.routeCoverage.some(route => ["local", playlist.targetProtocol].includes(route.providerId)) ? ` · ${playlist.routeCoverage.filter(route => ["local", playlist.targetProtocol].includes(route.providerId)).reduce((sum, route) => sum + route.count, 0)} from your library` : ""}${hasCopy(playlist) ? " · Your copy" : ""}${libraryNote(playlist)}`}
                actionLabel={`Open ${playlist.name} playlist details`}
                selected={playlist.id === selectedId}
                attention={needsLook(playlist)}
                onclick={event => void loadDetails(playlist.id, event.currentTarget as HTMLElement)}
              >
                {#snippet leading()}{#if savedSongs(playlist)}<LikedSongsArt class="playlist-art" />{:else}<MediaArtwork
                      class="playlist-art"
                      url={playlist.artworkUrl}
                    />{/if}{/snippet}
                {#snippet pill()}{#if rowState(playlist) !== "Healthy"}<StatePill
                      tone={needsLook(playlist)
                        ? "warn"
                        : playlist.firstSync || orderUpdating(playlist)
                          ? "info"
                          : "ok"}
                      text={rowState(playlist)}
                    />{/if}{/snippet}
                {#snippet menu()}{#if isServiceMix(playlist) || canRemovePlaylistFromApps(playlist)}
                    <OverflowMenu
                      name={playlist.name}
                      items={[
                        { label: "Remove from apps", destructive: true, onSelect: () => confirmRemoval(playlist) },
                      ]}
                    />
                  {/if}{/snippet}
              </ItemRow>
            {/if}
          </div>
        {/snippet}
        {#each playlistGroups as group (group.id)}
          {#if playlistGroups.length > 1}<h3 class="playlist-group">
              {group.label}{#if group.note}<small>{group.note}</small>{/if}
            </h3>{/if}
          {#each group.items as playlist (playlist.id)}{@render playlistRow(playlist)}{/each}
        {:else}
          {#snippet clearFilters()}<Button
              variant="text"
              onclick={() => {
                query = "";
                sourceFilter = "";
                stateFilter = "all";
              }}
            >
              Clear filters
            </Button>{/snippet}
          <!-- Clear filters is offered only while a search or filter is set. -->
          <EmptyState
            title={playlistCount ? "No playlists match these filters" : "No imported playlists yet"}
            description={playlistCount
              ? "Try another filter or search."
              : "Import a playlist from a service or a file. Songs from your library play alongside songs from connected services. Playlists you made in your media server stay in your apps as they are."}
            action={query || sourceFilter || stateFilter !== "all" ? clearFilters : undefined}
          >
            {#snippet icon()}<Server size={24} />{/snippet}
          </EmptyState>{/each}
      </div>
    </article>
    <SidePanel
      bind:open={detailOpen}
      title={selected?.name ?? "Playlist details"}
      description={`${providerName(selected?.sourceProviderId)} playlist · in your apps`}
      onPrevious={panelPosition > 0 ? () => void loadDetails(panelPlaylists[panelPosition - 1].id) : undefined}
      onNext={panelPosition >= 0 && panelPosition < panelPlaylists.length - 1
        ? () => void loadDetails(panelPlaylists[panelPosition + 1].id)
        : undefined}
    >
      {#snippet menu()}{#if selected}
          <OverflowMenu
            name={selected.name}
            disabled={!details}
            items={[
              {
                label: "Rematch playlist songs",
                section: "songs",
                disabled: Boolean(action),
                onSelect: () => {
                  detailOpen = false;
                  rematchOpen = true;
                },
              },
              selected.importMode === "linked" &&
                selected.enabled && {
                  label: "Add streaming songs to library…",
                  section: "songs",
                  disabled: Boolean(action),
                  onSelect: () => void previewAdditions({ id: selected.id, name: selected.name }),
                },
              selected.importMode === "linked" && {
                label: "Refresh source",
                section: "source",
                disabled: Boolean(action),
                onSelect: () => void refreshSources([selected.id]),
              },
              Boolean(selected.sourceUpdateAvailable) && {
                label: `Preview changes to ${providerName(selected.sourceProviderId)}`,
                section: "source",
                disabled: Boolean(action),
                onSelect: () => (sourceUpdateOpen = true),
              },
              {
                label: "Export",
                section: "export",
                disabled: Boolean(action),
                submenu: [
                  {
                    label: "Playlist…",
                    onSelect: () => {
                      exporting = { id: selected.id, name: selected.name };
                      exportOpen = true;
                    },
                  },
                  {
                    label: "Missing songs as CSV",
                    disabled: !details?.unresolvedCount,
                    onSelect: () => void exportMissingSongs("csv"),
                  },
                  {
                    label: "Missing songs as JSON",
                    disabled: !details?.unresolvedCount,
                    onSelect: () => void exportMissingSongs("json"),
                  },
                ],
              },
              {
                label: "Edit settings",
                section: "link",
                disabled: Boolean(action),
                onSelect: () => (settingsOpen = true),
              },
              {
                label: selected.enabled ? "Pause" : "Resume",
                section: "link",
                disabled: Boolean(action),
                onSelect: () => void run("toggle"),
              },
              selected.importMode === "linked" &&
                Boolean(selected.targetPlaylistId) && {
                  label: "Stop syncing, keep playlist…",
                  section: "link",
                  disabled: Boolean(action),
                  onSelect: () => {
                    unlinkError = "";
                    unlinking = { id: selected.id, name: selected.name };
                  },
                },
            ]}
          />
        {/if}{/snippet}
      {#snippet artwork()}{#if selected && savedSongs(selected)}<LikedSongsArt class="hero-art" />{:else}<MediaArtwork
            class="hero-art"
            url={details?.artworkUrl}
            loading="eager"
          />{/if}{/snippet}
      {#snippet footer()}{#if selected}<div class="playlist-panel-footer">
            {#if isServiceMix(selected) || canRemovePlaylistFromApps(selected)}<Button
                variant="destructive-text"
                onclick={() => confirmRemoval(selected)}
              >
                Remove from apps
              </Button>{/if}
            <div>
              <Button disabled={Boolean(action) || !selected.enabled || !details} onclick={() => void run("sync")}>
                {selected.importMode === "oneTime" ? "Restore imported copy" : "Update now"}
              </Button>
            </div>
          </div>{/if}{/snippet}
      {#if detailLoading && !details}
        <RowsSkeleton count={5} />
      {:else if detailError && !details}
        <Notice tone="error" title="Playlist details are unavailable" urgent>
          <p>{detailError}</p>
          {#snippet action()}<Button variant="secondary" onclick={() => void loadDetails(selectedId)}>
              Try again
            </Button>{/snippet}
        </Notice>
      {:else if details?.firstSync && selected}
        <Notice
          tone={details.firstSync.state === "failed" ? "warn" : "info"}
          title={firstSyncText(details.firstSync, !selected.enabled)}
        >
          <p>
            {details.firstSync.state === "failed"
              ? `The first sync did not finish${details.firstSync.failureCode ? `: ${firstSyncFailureReason(details.firstSync.failureCode)}` : ""}. ${details.firstSync.scheduledAt ? "It is tried again on its own." : "Press Update now to try again."}`
              : !selected.enabled
                ? "Resume the playlist to sync it. Until then your apps show the songs already in the playlist."
                : "Songs and matches appear here when the first sync has finished. Until then your apps show the songs already in the playlist."}
          </p>
        </Notice>
      {:else if details && selected}
        <div class="playlist-panel-tools">
          {#if hasCopy(selected)}<p class="playlist-copy-note">
              Your copy · You edited this playlist, so you have your own copy. The original keeps syncing for everyone
              else.
            </p>{/if}
          <p class="hero-route">
            {providerName(details.sourceProviderId)} → {targetName} · {listeningTime(details.durationMs)}
          </p>
        </div>
        {#if details.lastRunCode === "backend_access_missing"}
          <Notice tone="warn">
            Restore media-server access to resume playlist sync and library scans.
            {#snippet action()}<Button variant="secondary" href="#/settings/people">
                Open media-server access
              </Button>{/snippet}
          </Notice>
        {/if}
        {@const editingWarning = jellyfinPlaylistWarning(selected, providerName(selected.sourceProviderId))}
        {#if editingWarning}<Notice
            tone={orderUpdating(selected) ? "info" : "warn"}
            title={`${consent?.needsSignIn ? "Saved Jellyfin sign-in expired" : editingWarning}.`}
            class="playlist-warning"
          >
            {#if consent?.granted && !consent.needsSignIn && selected.lastRunCode
                ?.split(",")
                .some(code => code.trim() === "order")}Nothing is missing; only the order is off. Updating the order at
              the next sync{#if details.schedule?.nextRunAt && Date.parse(details.schedule.nextRunAt) > Date.now()}{` · ${relativeTime(
                  details.schedule.nextRunAt,
                )}`}{/if}.{/if}
            {#snippet action()}{#if consent?.granted && !consent.needsSignIn && selected.lastRunCode
                  ?.split(",")
                  .some(code => code.trim() === "order")}<Button
                  variant="text"
                  size="sm"
                  disabled={Boolean(action) || !selected.enabled}
                  onclick={() => void run("sync")}
                >
                  Fix now
                </Button>{:else}<Button variant="text" href="#/sources/services?section=playlist-editing">
                  Allow editing
                </Button>{#if canFixOrderWithNewCopy(selected) && selected.lastRunCode
                    ?.split(",")
                    .some(code => code.trim() === "order")}<Button
                    variant="text"
                    size="sm"
                    disabled={Boolean(action) || rebuilding}
                    onclick={() => confirmRebuild(selected)}
                  >
                    Fix with a new copy…
                  </Button>{/if}{/if}{/snippet}
          </Notice>{/if}
        <div class="playlist-kpis">
          <div><strong>{details.trackCount}</strong> <small>{countNoun(details.trackCount, "song")}</small></div>
          <div><strong>{details.playableCount}</strong> <small>playable</small></div>
          <div><strong>{details.localCount ?? "—"}</strong> <small>from your library</small></div>
        </div>
        <div class="playlist-match-summary">
          <strong>
            {details.reviewCount + details.unresolvedCount
              ? countLabel(details.reviewCount + details.unresolvedCount, "song needs a look", "songs need a look")
              : `All ${countLabel(details.trackCount, "match is settled", "matches are settled")}`}
          </strong><span>
            {details.reviewCount + details.unresolvedCount
              ? "Review these songs in Matches."
              : "None of this playlist’s songs need a look."}
            <Button variant="text" size="sm" href="#/library/matches">Open in Matches</Button>
          </span>
        </div>
        {#key selected.id}{#await import("$lib/components/PlaylistSyncSettings.svelte") then { default: PlaylistSyncSettings }}<PlaylistSyncSettings
              playlist={selected}
              {administrator}
              schedule={details.schedule ?? null}
              sourceName={providerName(selected.sourceProviderId)}
              {targetName}
              onPlaylist={value => (playlists = playlists.map(item => (item.id === value.id ? value : item)))}
              onSchedule={(value, id) => {
                if (details?.id === id) details = { ...details, schedule: value };
              }}
            />{/await}{/key}
        <Facts
          dense
          class="playlist-panel-facts"
          items={[
            { label: "Last synced", value: relativeTime(selected.lastRunAt, "Not yet") },
            { label: "Source", value: providerName(selected.sourceProviderId) },
          ]}
        />
        <AdvancedFold
          placement="flush"
          class="playlist-more"
          label={`Songs and activity · ${countLabel(details.trackCount, "song")}`}
          bind:open={songsOpen}
        >
          {#if exportError}<Notice tone="error" urgent>{exportError}</Notice>{/if}

          <section class="playlist-overview" aria-label="Playlist summary">
            {#if details.reviewCount > 0}
              <div>
                <button
                  type="button"
                  class="review-filter-button"
                  class:active={routeFilter === "review"}
                  aria-label={`Show ${countLabel(details.reviewCount, "song that needs", "songs that need")} a look`}
                  onclick={() => (routeFilter = "review")}
                >
                  {details.reviewCount}
                  {details.reviewCount === 1 ? "needs" : "need"} a look
                </button>
              </div>
            {/if}

            <Facts class="playlist-facts">
              <Fact label="Updates">
                {#if selected.importMode === "oneTime"}
                  <strong>Imported once</strong>
                  <span class="fact-detail">Later changes to the original are ignored</span>
                {:else if details.schedule?.enabled}
                  <strong>
                    {scheduleCadence(details.schedule.cronExpression)}{scheduleZoneLabel(details.schedule.timeZoneId)
                      ? ` ${scheduleZoneLabel(details.schedule.timeZoneId)}`
                      : ""}
                  </strong>
                  <span class="fact-detail">
                    Next {relativeTime(details.schedule.nextRunAt, "not scheduled yet")}
                  </span>
                {:else if details.schedule}
                  <strong>Automatic updates paused</strong>
                  <span class="fact-detail">{scheduleCadence(details.schedule.cronExpression)} when resumed</span>
                {:else}
                  <strong>No automatic updates</strong>
                {/if}
                {#if selected.importMode === "linked" && administrator}<Popover.Root bind:open={scheduleEditorOpen}>
                    <Popover.Trigger class="schedule-edit-button" onclick={editSchedule}>
                      {details.schedule ? "Edit schedule" : "Set schedule"}
                    </Popover.Trigger>
                    <Popover.Portal>
                      <Popover.Content class="bits-menu schedule-editor" sideOffset={6} align="end">
                        <form onsubmit={saveSchedule}>
                          <Field label="Cron schedule">
                            {#snippet children({ id, describedby, invalid })}<Input
                                {id}
                                aria-describedby={describedby}
                                {invalid}
                                bind:value={scheduleCron}
                                required
                                spellcheck="false"
                              />{/snippet}
                          </Field>
                          <Field label="Time zone">
                            {#snippet children({ id, describedby, invalid })}<Input
                                {id}
                                aria-describedby={describedby}
                                {invalid}
                                bind:value={scheduleTimeZone}
                                required
                                spellcheck="false"
                              />{/snippet}
                          </Field>
                          <label class="schedule-enabled">
                            <Checkbox bind:checked={scheduleEnabled} />
                            Automatic updates enabled
                          </label>
                          {#if scheduleError}<Notice tone="error" urgent>{scheduleError}</Notice>{/if}
                          <Button type="submit" disabled={scheduleSaving}>
                            {scheduleSaving ? "Saving…" : "Save schedule"}
                          </Button>
                        </form>
                      </Popover.Content>
                    </Popover.Portal>
                  </Popover.Root>{/if}
              </Fact>
              <Fact label="Original checked">
                <strong>{relativeTime(details.retrievedAt, "Not yet")}</strong>
                {#if sourceChanges}<span class="fact-detail">{sourceChanges}</span>{/if}
              </Fact>
              <Fact label="Songs rematched"><strong>{relativeTime(details.lastRematchedAt, "Not yet")}</strong></Fact>
              <Fact label="Latest run" class="playlist-fact-run">
                {#if details}{#await import("$lib/components/OperationConsole.svelte") then module}<module.default
                      playlistName={details.name}
                      requestedJobId={operationJobId}
                      onTerminal={refresh}
                    />{/await}{/if}
              </Fact>
            </Facts>
          </section>

          {#if detailError}
            <Notice tone="error" title="Songs could not be loaded" urgent>
              <p>{detailError}</p>
              {#snippet action()}<Button variant="secondary" onclick={() => void loadDetails(selectedId)}>
                  Try again
                </Button>{/snippet}
            </Notice>
          {:else if projectedTracks.length || details.clientProjection}
            <div class="track-toolbar">
              <SearchField bind:value={trackQuery} label="Filter tracks" placeholder="Filter tracks" hiddenLabel />
              <SelectField
                bind:value={routeFilter}
                label="Plays from"
                options={[
                  { value: "all", label: "Plays from anywhere" },
                  { value: "local", label: providerName(details.targetProtocol) },
                  { value: "external", label: "External" },
                  { value: "unmatched", label: "No match" },
                  { value: "review", label: `Needs a look (${details.reviewCount})` },
                ]}
              />
              <Popover.Root>
                <Popover.Trigger
                  class="select-trigger track-column-trigger"
                  aria-label={`Choose track columns, ${visibleTrackColumnCount} optional columns shown`}
                >
                  Columns <ChevronDown size={16} aria-hidden="true" />
                </Popover.Trigger>
                <Popover.Portal>
                  <Popover.Content class="bits-menu track-column-picker" sideOffset={6} align="end">
                    <strong>Show columns</strong>
                    {#each trackColumnOptions as column}
                      <label>
                        <Checkbox
                          checked={trackColumns[column.id]}
                          onCheckedChange={checked => setTrackColumn(column.id, checked)}
                        />
                        {column.label}
                      </label>
                    {/each}
                  </Popover.Content>
                </Popover.Portal>
              </Popover.Root>
            </div>

            <div
              class="track-table"
              bind:this={trackTable}
              aria-busy={detailLoading}
              style={`--track-table-min:${trackTableMinWidth}rem`}
            >
              <DataTable
                label={`${details.name} tracks`}
                columns={trackTableColumns}
                sort={{ key: trackSort, direction: trackSortDirection }}
                onsort={sortTracks}
                fixed
                class="track-data-table"
                frameClass="track-scroll"
              >
                <tbody>
                  {#each shownTracks as track}
                    <tr>
                      {#if trackColumns.position}
                        <td class="track-index">{track.position}</td>
                      {/if}
                      <th scope="row" class="track-identity-cell">
                        <span class="track-identity">
                          <span class="relative inline-grid flex-none">
                            <MediaArtwork class="track-art" url={track.artworkUrl} />
                            {#if track.routeKind === "local" && track.backendItemId}{#await clipButton then Clip}<Clip
                                  itemId={track.backendItemId}
                                  title={track.title}
                                />{/await}{/if}
                          </span>
                          {#if track.externalSnapshotId}
                            <button
                              type="button"
                              class="track-title-button"
                              aria-label={matchLoading === track.externalSnapshotId
                                ? `Loading mapping details for ${track.title}`
                                : `Open mapping details for ${track.title}`}
                              disabled={Boolean(matchLoading)}
                              onclick={event => void openTrackMatch(track.externalSnapshotId, event.currentTarget)}
                            >
                              {matchLoading === track.externalSnapshotId ? `Loading ${track.title}…` : track.title}
                            </button>
                          {:else}
                            <strong class="track-title-static">{track.title}</strong>
                          {/if}
                          {#if isReviewTrack(track)}
                            <small class="track-review-badge">Needs a look</small>
                          {/if}
                          {#if track.addedInTarget}
                            <small class="track-added-badge">Added in {targetName}</small>
                          {/if}
                        </span>
                      </th>
                      {#if trackColumns.artist}
                        <td class="track-text-cell">{track.artists.join(", ") || "Unknown artist"}</td>
                      {/if}
                      {#if trackColumns.album}
                        <td class="track-text-cell">{track.album || "—"}</td>
                      {/if}
                      {#if trackColumns.route}
                        <td>
                          {#await trackRoutes then TrackRoutes}<TrackRoutes
                              {track}
                              {providers}
                              backend={details.targetProtocol}
                            />{/await}
                        </td>
                      {/if}
                      {#if trackColumns.duration}
                        <td class="track-duration">{formatDuration(track.durationMs)}</td>
                      {/if}
                      <td class="track-menu">
                        <Popover.Root
                          open={trackMenuOpen === track.sourcePosition}
                          onOpenChange={open => (trackMenuOpen = open ? track.sourcePosition : null)}
                        >
                          <Popover.Trigger
                            id={`track-details-${track.sourcePosition}`}
                            class="track-menu-trigger"
                            aria-label={`Technical details for ${track.title}`}
                          >
                            <MoreHorizontal size={18} aria-hidden="true" />
                          </Popover.Trigger>
                          <Popover.Portal>
                            <Popover.Content class="bits-menu track-details-menu" sideOffset={4} align="end">
                              <div class="track-technical">
                                <strong>
                                  {track.addedInTarget
                                    ? `Added in ${targetName}, not from ${providerName(details.sourceProviderId)}`
                                    : (track.matchState ?? "unmatched")}
                                </strong>
                                {#if track.isrc}<small>ISRC {track.isrc}</small>{/if}
                                {#if track.backendItemId}<small>Media server ID {track.backendItemId}</small>{/if}
                                {#each track.providerRoutes as route}
                                  <small>
                                    {providerName(route.providerId)} · {route.externalId}{route.pinned
                                      ? " · pinned"
                                      : ""}
                                  </small>
                                {/each}
                                {#if track.outcomeCode}<small>
                                    {playlistOutcomeLabel(
                                      track.outcomeCode,
                                      `${providerName(details.targetProtocol)} playlist`,
                                    )}
                                  </small>{/if}
                                {#if track.externalSnapshotId}
                                  <Button
                                    variant="secondary"
                                    size="sm"
                                    disabled={Boolean(matchLoading)}
                                    onclick={() => {
                                      trackMenuOpen = null;
                                      void openTrackMatch(
                                        track.externalSnapshotId,
                                        document.getElementById(`track-details-${track.sourcePosition}`) ?? undefined,
                                      );
                                    }}
                                  >
                                    {matchLoading === track.externalSnapshotId ? "Loading match…" : "Review match"}
                                  </Button>
                                {/if}
                                {#if track.externalSnapshotId || track.backendItemId}
                                  <Button
                                    variant="secondary"
                                    size="sm"
                                    href={reportHref(
                                      track.externalSnapshotId
                                        ? { externalSnapshotId: track.externalSnapshotId }
                                        : { itemId: track.backendItemId! },
                                      "/library/playlists",
                                    )}
                                    onclick={() => (trackMenuOpen = null)}
                                  >
                                    Report a problem
                                  </Button>
                                {/if}
                              </div>
                            </Popover.Content>
                          </Popover.Portal>
                        </Popover.Root>
                      </td>
                    </tr>
                  {:else}
                    <tr>
                      <td class="track-empty" colspan={2 + visibleTrackColumnCount}>
                        <strong>No tracks match these filters</strong>
                      </td>
                    </tr>
                  {/each}
                  {#if visibleTracks.length > shownTracks.length}
                    {#key shownTracks.length}
                      <tr class="track-more" use:drawMoreTracks>
                        <td class="track-empty track-more-cell" colspan={2 + visibleTrackColumnCount}>
                          Showing the first {shownTracks.length.toLocaleString()} of {visibleTracks.length.toLocaleString()}
                          songs
                        </td>
                      </tr>
                    {/key}
                  {/if}
                </tbody>
              </DataTable>
            </div>
          {:else}
            {#if detailLoading}<InlineLoading label="Loading songs" />{:else}<EmptyState
                title="No songs yet"
                description={`Update the playlist to fetch its songs from ${providerName(details.sourceProviderId)}.`}
              />{/if}
          {/if}
        </AdvancedFold>
      {:else}<EmptyState title="Select a playlist" />{/if}
    </SidePanel>
  </section>
{/if}

{#if settingsOpen}{#await import("$lib/components/PlaylistSettingsDialog.svelte") then module}<module.default
      bind:open={settingsOpen}
      playlist={selected ?? null}
      {details}
      sourceName={providerName(selected?.sourceProviderId)}
      targetName={providerName(selected?.targetProtocol)}
      onSaved={playlistAdded}
      onEditSchedule={() => {
        editSchedule();
        scheduleEditorOpen = true;
      }}
    />{/await}{/if}

{#if sourceUpdateOpen}{#await import("$lib/components/PlaylistSourceUpdateDialog.svelte") then module}<module.default
      bind:open={sourceUpdateOpen}
      playlist={selected ?? null}
      providerName={providerName(selected?.sourceProviderId)}
      targetName={providerName(selected?.targetProtocol)}
      onQueued={sourceUpdateQueued}
    />{/await}{/if}
{#if rematchOpen}{#await import("$lib/components/BulkRematchDialog.svelte") then module}<module.default
      kind="playlist"
      bind:open={rematchOpen}
      onQueued={sourceUpdateQueued}
    />{/await}{/if}

{#if LoadedAddDialog}<LoadedAddDialog
    bind:open={addOpen}
    {providers}
    existingPlaylists={playlists}
    onSaved={playlistAdded}
    onFile={() => (fileOpen = true)}
  />{/if}
{#if LoadedFileDialog}<LoadedFileDialog bind:open={fileOpen} onSaved={playlistAdded} />{/if}
{#if LoadedMatchDialog}
  <LoadedMatchDialog
    bind:open={matchOpen}
    match={selectedMatch}
    {providers}
    backend={details?.targetProtocol ?? "Local library"}
    autoSearch
    showReject={false}
    onSaved={matchSaved}
  />
{/if}

<ConfirmDialog
  bind:open={
    () => Boolean(unlinking),
    value => {
      if (!value && !unlinkBusy) unlinking = null;
    }
  }
  title={`Stop syncing ${unlinking?.name ?? "this playlist"}?`}
  description="Allstarr stops following the source. The playlist stays in your media server exactly as it is now and becomes an ordinary playlist you add to yourself. Streaming-only songs, which were never stored in it, no longer show in it."
  safe="Nothing is removed from your media server, and your matches are kept. You can link the source to this playlist again later."
  confirmLabel={unlinkBusy ? "Stopping…" : "Stop syncing"}
  confirmVariant="default"
  disabled={unlinkBusy}
  closeOnConfirm={false}
  error={unlinkError}
  onConfirm={unlink}
/>
<ConfirmDialog
  bind:open={
    () => Boolean(adding),
    value => {
      if (!value && !addBusy) adding = null;
    }
  }
  title={adding?.count == null
    ? "Looking for streaming-only songs…"
    : adding.count
      ? `Add ${countLabel(adding.count, "song")} to your library?`
      : "Nothing to add"}
  description={adding?.count == null
    ? `Checking ${adding?.name ?? "this playlist"}.`
    : adding.count
      ? `These songs in ${adding.name} play from a streaming service and have no copy in your library. Each is downloaded, tagged and placed like a song you add yourself, one at a time.`
      : `Every song in ${adding?.name ?? "this playlist"} that can be added is already in your library.`}
  safe={adding?.count
    ? "Check the list first: a song listed here that you already own was matched wrongly, and belongs in Matches instead."
    : ""}
  confirmLabel={addBusy ? "Starting…" : adding?.count ? `Add ${countLabel(adding.count, "song")}` : "Close"}
  confirmVariant="default"
  disabled={addBusy}
  confirmDisabled={adding?.count == null}
  closeOnConfirm={false}
  error={addError}
  onConfirm={() => {
    if (adding?.count) return addStreamingSongs();
    adding = null;
  }}
>
  {#if adding?.songs.length}<ul class="addition-preview">
      {#each adding.songs.slice(0, 60) as song}<li>
          <strong>{song.title}</strong> <small>{song.artist}</small>
        </li>{/each}{#if adding.songs.length > 60}<li><small>and {adding.songs.length - 60} more</small></li>{/if}
    </ul>{/if}
</ConfirmDialog>
<ConfirmDialog
  bind:open={
    () => Boolean(removingMix),
    value => {
      if (!value) removingMix = null;
    }
  }
  title={`Remove ${removingMix?.name ?? "this playlist"} from your apps?`}
  description={`${removingMix?.name ?? "This playlist"} leaves your apps for you. Its source is unchanged. Saved matches stay, so adding it back is quick.`}
  confirmLabel="Remove from apps"
  disabled={removing}
  closeOnConfirm={false}
  error={removeError}
  onConfirm={removeMix}
/>
{#if exportUsed}{#await import("$lib/components/PlaylistExportDialog.svelte") then module}<module.default
      bind:open={exportOpen}
      playlist={exporting}
    />{/await}{/if}

{#if removalUsed}{#await import("$lib/components/PlaylistRemovalDialog.svelte") then module}<module.default
      bind:open={
        () => Boolean(removingPlaylist),
        value => {
          if (!value) {
            removingPlaylist = null;
            removalPreview = null;
            removalPreviewError = "";
            removalPreviewRequest++;
            removalPreviewLoading = false;
          }
        }
      }
      name={removingPlaylist?.name ?? "this playlist"}
      preview={removalPreview}
      loading={removalPreviewLoading}
      previewError={removalPreviewError}
      disabled={removing}
      error={removeError}
      onRetry={loadRemovalPreview}
      onConfirm={removePlaylist}
    />{/await}{/if}
<ConfirmDialog
  bind:open={
    () => Boolean(rebuildingPlaylist),
    value => {
      if (!value && !rebuilding) rebuildingPlaylist = null;
    }
  }
  title="Fix the order with a new copy?"
  description="Allstarr makes this playlist again in Jellyfin in the right order and removes the old one. Apps see a new playlist, so pins, favourites and shortcuts to the old one stop working. Allowing playlist editing fixes the order without this."
  confirmLabel={rebuilding ? "Making a new copy…" : "Make a new copy"}
  confirmVariant="default"
  disabled={rebuilding}
  closeOnConfirm={false}
  error={rebuildError}
  onConfirm={rebuildPlaylist}
/>

<style>
  .library-playlists {
    min-width: 0;
  }
  .library-list {
    min-width: 0;
  }
  .library-search {
    display: flex;
    align-items: center;
    gap: var(--space-2);
    flex-wrap: wrap;
  }
  .playlist-group {
    display: flex;
    align-items: baseline;
    flex-wrap: wrap;
    gap: var(--space-2);
    margin: 0;
    padding: var(--space-4) var(--space-4) var(--space-1);
    font-size: var(--text-sm);
    font-weight: 600;
  }
  .playlist-group:not(:first-child) {
    border-top: 1px solid var(--color-edge);
  }
  .playlist-group small {
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
    font-weight: 400;
  }
  .library-list :global(.library-heading) {
    margin-bottom: var(--space-3);
  }
  .library-list :global(.playlists-degraded) {
    margin-block: var(--space-3);
  }
  .library-filters {
    display: flex;
    align-items: center;
    flex-wrap: wrap;
    gap: var(--space-3);
    margin-block: var(--space-4);
  }
  .library-search {
    flex: 1 1 360px;
    min-width: 0;
    flex-wrap: nowrap;
  }
  .library-search > :global(:first-child) {
    min-width: 0;
    flex: 1 1 0;
  }
  .library-search :global(.select-root) {
    flex: 0 0 auto;
  }
  .library-search :global(.select-trigger) {
    width: auto;
    gap: var(--space-2);
    padding-inline: var(--space-2);
    font-size: 0.8125rem;
    white-space: nowrap;
  }
  .playlist-row {
    display: block;
    min-height: 0;
    min-width: 0;
    padding: 0;
    border: 0;
  }
  .playlist-panel-tools {
    display: flex;
    align-items: center;
    justify-content: space-between;
    flex-wrap: wrap;
    gap: var(--space-2);
  }
  .hero-route,
  .playlist-copy-note {
    margin: 0;
    font-size: var(--text-xs);
    color: var(--color-ink-muted);
  }
  /* Allstarr is already fixing the order, so that case is a note rather than a warning. */
  :global(.playlist-warning) {
    margin-block: var(--space-3);
  }
  .playlist-kpis {
    display: grid;
    grid-template-columns: repeat(3, minmax(0, 1fr));
    gap: var(--space-2);
    margin-block: var(--space-4);
  }
  .playlist-kpis > div {
    background: var(--color-panel-raised);
    border-radius: var(--radius-md);
    padding: var(--space-3);
  }
  .playlist-kpis strong {
    display: block;
    font-size: 1.35rem;
  }
  .playlist-kpis small {
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
  }
  .playlist-match-summary {
    display: grid;
    justify-items: start;
    border: 1px solid var(--color-edge);
    border-radius: var(--radius-md);
    padding: var(--space-3);
    margin-bottom: var(--space-5);
    font-size: var(--text-sm);
  }
  :global(.playlist-panel-facts) {
    margin-block: var(--space-5);
  }
  :global(.playlist-more) {
    --detail-gutter: 0px;
    min-width: 0;
    max-width: 100%;
  }
  :global(.playlist-more) .track-toolbar {
    display: flex;
    min-width: 0;
    align-items: center;
    flex-wrap: wrap;
  }
  .track-toolbar :global(.search-field) {
    flex: 1 1 200px;
  }
  .track-toolbar :global(.select-root) {
    flex: none;
  }
  .track-toolbar :global(.select-trigger) {
    width: auto;
    flex: none;
    white-space: nowrap;
  }
  .track-table {
    --data-table-min: max(100%, var(--track-table-min));
    width: 100%;
    min-width: 0;
    max-width: 100%;
  }
  .track-table :global(.track-scroll) {
    max-height: min(60dvh, 32rem);
    overflow: auto;
    scrollbar-gutter: stable;
  }
  /* The header row stays in view while the songs scroll under it. */
  .track-table :global(.track-data-table thead th) {
    position: sticky;
    z-index: 2;
    top: 0;
    background: var(--color-panel);
  }
  /* A wide panel fits the table without sideways scrolling, but never by squeezing the song's name away: the other
     columns have fixed widths, so the name column is what a narrower panel takes from. */
  @container (min-width: 800px) {
    .track-table {
      --data-table-min: max(100%, calc(var(--track-table-min) - 6rem));
    }
  }
  .playlist-panel-footer {
    display: flex;
    justify-content: space-between;
    align-items: center;
    gap: var(--space-2);
    width: 100%;
    min-width: 0;
  }
  .playlist-panel-footer > div {
    display: flex;
    align-items: center;
    gap: var(--space-2);
    margin-left: auto;
  }
  .playlist-panel-footer :global([data-slot="button"]) {
    padding-inline: var(--space-2);
    font-size: var(--text-xs);
  }
  @media (max-width: 899px) {
    .playlist-group {
      padding-inline: var(--space-3);
    }
    .library-search {
      flex-wrap: wrap;
    }
    .library-search > :global(:first-child) {
      flex-basis: 100%;
    }
    :global(.playlist-more) :global(.review-filter-button),
    :global(.playlist-more) :global(.schedule-edit-button),
    :global(.playlist-more) :global(.track-menu-trigger) {
      min-width: 44px;
      min-height: 44px;
    }
  }
  @media (max-width: 380px) {
    .playlist-panel-footer :global([data-slot="button"]) {
      padding-inline: var(--space-1);
      font-size: 0.6875rem;
    }
  }

  .addition-preview {
    max-height: 14rem;
    margin: 0 var(--space-4);
    padding: 0;
    overflow: auto;
    list-style: none;
    font-size: var(--text-sm);
  }
  .addition-preview li {
    padding: var(--space-1) 0;
    border-bottom: 1px solid var(--color-edge);
  }
  .addition-preview small {
    color: var(--color-ink-muted);
  }
</style>
