<script lang="ts">
  import { formatLocalDateTime } from "$lib/dates";
  import { formatSize } from "$lib/format-size";
  import { countLabel, countNoun } from "$lib/count-label";
  import { formatCount } from "$lib/intelligence";
  import PageHeader from "$lib/components/patterns/PageHeader.svelte";
  import type { ActivityTask, MatchReviewResponse, StorageOverview } from "$lib/api";
  import type { HomeSnapshot } from "$lib/home";
  import { homeSourceHealth, nextScheduledWork, summarizeHome } from "$lib/home";
  import { sourceCountParts, type sourceSummary } from "$lib/source-summary";
  import { Button } from "$lib/components/ui/button";
  import StatePill from "$lib/components/patterns/StatePill.svelte";
  import { Skeleton } from "$lib/components/ui/skeleton";
  import StatusGauge from "$lib/components/patterns/StatusGauge.svelte";
  import type { StatusSegment } from "$lib/components/patterns/helpers";
  let {
    snapshot,
    audio,
    matchStats,
    storage,
    indexedSongs,
    listeners,
    tasks,
    sources = null,
    loaded,
  }: {
    snapshot: HomeSnapshot;
    audio: { bytes: number; maximum: number | null; keptBytes: number | null } | null;
    matchStats: MatchReviewResponse["stats"] | null;
    storage: StorageOverview | null;
    indexedSongs: number | null;
    listeners: number | null;
    tasks: ActivityTask[];
    sources?: ReturnType<typeof sourceSummary> | null;
    loaded: {
      audio: boolean;
      matchStats: boolean;
      storage: boolean;
      indexedSongs: boolean;
      tasks: boolean;
      sources?: boolean;
    };
  } = $props();
  const summary = $derived(summarizeHome(snapshot));
  const health = $derived(homeSourceHealth(snapshot));
  const backup = $derived(storage?.backups?.slice().sort((a, b) => b.createdAt.localeCompare(a.createdAt))[0]);
  const cacheShare = $derived(audio?.maximum ? Math.min(1, audio.bytes / audio.maximum) : null);
  // The badge, the detail, the link and the Matches page all read the server's filter counts, so they never disagree.
  const matchCounts = $derived(matchStats?.filters ?? null);
  const needsReview = $derived(matchCounts?.needs ?? 0);
  const total = $derived(summary.playable + summary.unresolved);
  const next = $derived(nextScheduledWork(tasks));
  const stats = $derived(snapshot.stats);
  const bytes = formatSize;
  const segment = (label: string, value: number, tone: StatusSegment["tone"]): StatusSegment => ({
    label,
    value,
    tone,
  });
  const tiles = $derived([
    {
      title: "Library",
      pending: !loaded.indexedSongs,
      state: !stats
        ? "Not available"
        : total
          ? summary.unresolved
            ? "Some need matches"
            : "All playable"
          : !summary.managed
            ? "No playlists yet"
            : summary.paused === summary.managed
              ? "Paused"
              : "Waiting for first sync",
      tone: !stats || !total ? "neutral" : summary.unresolved ? "warn" : "ok",
      number: stats ? formatCount(summary.playable) : null,
      label: stats ? `${countNoun(summary.playable, "song")} in ${countLabel(summary.managed, "playlist")}` : null,
      detail:
        [
          summary.paused ? `${countLabel(summary.paused, "playlist")} paused` : "",
          indexedSongs !== null && snapshot.status?.backendType
            ? `${countLabel(indexedSongs, "song")} indexed in ${snapshot.status.backendType}`
            : "",
        ]
          .filter(Boolean)
          .join(" · ") || null,
      empty: false,
      href: "#/library/playlists",
      link: summary.paused ? "Review playlists" : "Open playlists",
      gauge: stats
        ? [segment("Playable", summary.playable, "good"), segment("Needs a match", summary.unresolved, "warn")]
        : [],
    },
    {
      title: "Matches",
      pending: !loaded.matchStats,
      state: !matchStats ? "Not checked" : needsReview ? "Needs a look" : "Up to date",
      tone: !matchStats ? "neutral" : needsReview ? "warn" : "ok",
      number: matchCounts ? formatCount(matchCounts.automatic + matchCounts.manual) : null,
      label: matchCounts ? "matched" : null,
      detail: matchCounts
        ? `${formatCount(matchCounts.automatic)} by Allstarr · ${formatCount(matchCounts.manual)} by you · ${formatCount(matchCounts.needs)} ${countNoun(matchCounts.needs, "needs", "need")} a look`
        : null,
      empty: false,
      href: "#/library/matches",
      link: needsReview ? `Review ${countLabel(needsReview, "song")}` : "Open matches",
      gauge: matchCounts
        ? [
            segment("By Allstarr", matchCounts.automatic, "info"),
            segment("By you", matchCounts.manual, "accent"),
            segment("Needs a look", matchCounts.needs, "warn"),
          ]
        : [],
    },
    // The same counts as the Services page; only if its accounts or checks could not be read, the sources Allstarr checked.
    // Song details and lyrics services work without any account; only a streaming source plays music nobody here owns,
    // so a household without one is told it plays its own library only, not that every source works.
    sources
      ? {
          title: "Sources",
          pending: !loaded.sources,
          state: !sources.inUse.length
            ? "None in use"
            : sources.attention.length
              ? `${countLabel(sources.attention.length, "needs", "need")} a look`
              : sources.playing.length
                ? "Working"
                : "Library only",
          tone: sources.attention.length ? "warn" : sources.inUse.length && sources.playing.length ? "ok" : "neutral",
          number: formatCount(sources.working),
          // As the Services page says it: what works, then what is in use with nothing wrong but no check yet.
          label: sources.inUse.length ? ["working", ...sourceCountParts(sources).slice(1)].join(" · ") : "in use",
          detail: sources.playing.length
            ? null
            : "Song details and lyrics work. Add an account or extension to play music you don't own.",
          empty: false,
          href: "#/sources/services",
          link: sources.attention.length ? "Review sources" : "Open sources",
          gauge: [],
        }
      : {
          title: "Sources",
          pending: !loaded.sources,
          state: health.checked.length
            ? health.failing.length
              ? `${countLabel(health.failing.length, "needs", "need")} a look`
              : "Working"
            : "Not checked",
          tone: health.checked.length ? (health.failing.length ? "warn" : "ok") : "neutral",
          number: snapshot.providers ? formatCount(health.checked.length - health.failing.length) : null,
          label: snapshot.providers ? `of ${health.checked.length} working` : null,
          detail: null,
          empty: false,
          href: "#/sources/services",
          link: health.failing.length ? "Review sources" : "Open sources",
          gauge: [],
        },
    {
      title: "Storage",
      pending: !loaded.audio,
      state: cacheShare == null ? "Cache" : `${Math.round(cacheShare * 100)}% of cache`,
      tone: cacheShare != null && cacheShare >= 0.95 ? "warn" : "neutral",
      number: audio ? bytes(audio.bytes) : null,
      label: audio ? `cached${audio.maximum ? ` of ${bytes(audio.maximum)}` : ""}` : null,
      detail:
        stats?.cacheTracks != null && stats.keptTracks != null
          ? `${formatCount(stats.cacheTracks)} cached · ${formatCount(stats.keptTracks)} kept${audio?.keptBytes != null ? ` (${bytes(audio.keptBytes)})` : ""} · oldest leave first`
          : null,
      empty: false,
      href: "#/library/cached",
      link: "Open storage",
      gauge: audio?.maximum
        ? [segment("Cached", audio.bytes, "info"), segment("Free", Math.max(0, audio.maximum - audio.bytes), "empty")]
        : [],
    },
    {
      title: "Background work",
      pending: !loaded.tasks,
      state: !stats
        ? "Not available"
        : stats.waitingJobs
          ? `${formatCount(stats.waitingJobs)} queued`
          : summary.activeJobs
            ? `${summary.activeJobs} active`
            : "Idle",
      tone: summary.activeJobs ? "info" : "neutral",
      number: stats?.completedJobsToday != null ? formatCount(stats.completedJobsToday) : null,
      label: stats?.completedJobsToday != null ? `${countNoun(stats.completedJobsToday, "job")} done today` : null,
      detail:
        [
          next
            ? `Next: ${next.name} at ${new Date(next.at).toLocaleTimeString(undefined, { hour: "numeric", minute: "2-digit" })}`
            : "",
          stats?.failedJobsToday != null
            ? stats.failedJobsToday
              ? `${stats.failedJobsToday} failed`
              : "nothing failed"
            : "",
        ]
          .filter(Boolean)
          .join(" · ") || null,
      // Nothing queued, running, finished or failed today: on a phone the card shrinks to one line.
      empty:
        !!stats && !stats.waitingJobs && !summary.activeJobs && !stats.completedJobsToday && !stats.failedJobsToday,
      href: "#/activity?view=jobs",
      link: "Open jobs",
      gauge:
        stats?.completedJobsToday != null && stats.failedJobsToday != null
          ? [
              segment("Finished today", stats.completedJobsToday, "good"),
              segment("Failed today", stats.failedJobsToday, "stop"),
            ]
          : [],
    },
    {
      title: "Backups",
      pending: !loaded.storage,
      state: backup
        ? backup.status === "verified"
          ? "Verified"
          : "Needs a look"
        : storage
          ? "No backup yet"
          : "Not available",
      tone: backup ? (backup.status === "verified" ? "ok" : "warn") : "neutral",
      number: backup
        ? new Date(backup.createdAt).toLocaleDateString(undefined, { month: "short", day: "numeric" })
        : null,
      label: backup
        ? `${new Date(backup.createdAt).toLocaleTimeString(undefined, { hour: "numeric", minute: "2-digit" })} · ${bytes(backup.bytes)}`
        : null,
      detail:
        [
          storage?.backupStatus?.nextRunAt ? `Next ${formatLocalDateTime(storage.backupStatus.nextRunAt)}` : "",
          storage?.backupPolicy?.dailyRetentionCount != null && storage.backupPolicy.weeklyRetentionCount != null
            ? `${storage.backupPolicy.dailyRetentionCount} daily, ${storage.backupPolicy.weeklyRetentionCount} weekly kept`
            : "",
        ]
          .filter(Boolean)
          .join(" · ") || null,
      empty: !backup,
      href: "#/settings/backups",
      link: "Open backups",
      gauge: storage?.backups?.length
        ? [
            segment("Verified backups", storage.backups.filter(item => item.status === "verified").length, "good"),
            segment("Other backups", storage.backups.filter(item => item.status !== "verified").length, "warn"),
          ]
        : [],
    },
  ]);
</script>

<section aria-label="Your setup" class="home-setup">
  <PageHeader title="Your setup" class="setup-header">
    {#snippet actions()}<span class="setup-context">
        {[snapshot.status?.backendType, listeners !== null ? countLabel(listeners, "listener") : null]
          .filter(Boolean)
          .join(" · ")}
      </span>{/snippet}
  </PageHeader>
  <div class="setup-grid">
    {#each tiles as tile (tile.title)}
      <article class="setup-tile" class:empty={tile.empty && !tile.pending}>
        <div class="tile-heading">
          <h3>{tile.title}</h3>
          {#if !tile.pending}<StatePill
              tone={tile.tone as "ok" | "warn" | "stop" | "neutral" | "info"}
              text={tile.state}
              filled
              compact
            />{/if}
        </div>
        {#if tile.pending}
          <div class="tile-loading" role="status" aria-label={`Loading ${tile.title}`} aria-busy="true">
            <Skeleton class="tile-placeholder" /><Skeleton class="tile-placeholder" />
          </div>
        {:else}
          <div class="tile-value">
            {#if tile.number !== null}<strong class="tile-number">{tile.number}</strong>
              <span class="tile-label">{tile.label}</span>{/if}
          </div>
          {#if tile.title === "Sources"}
            {#if sources}<div class="source-dots" aria-hidden="true">
                {#each [...sources.inUse.filter(source => !sources.attention.includes(source)), ...sources.attention] as source (source.id)}<i
                    class:failing={sources.attention.includes(source)}
                  ></i>{/each}
              </div>
            {:else}<div class="source-dots" aria-hidden="true">
                {#each [...health.checked.filter(source => !health.failing.includes(source)), ...health.down, ...health.slow] as source}<i
                    class:failing={health.down.includes(source)}
                    class:slow={health.slow.includes(source)}
                  ></i>{/each}
              </div>{/if}
          {:else if tile.gauge.length}
            <div class="tile-gauge" class:match-gauge={tile.title === "Matches"}>
              <StatusGauge segments={tile.gauge} compact />
            </div>
          {/if}
          {#if tile.detail}<p title={tile.detail}>{tile.detail}</p>{/if}<Button
            variant="text"
            size="sm"
            href={tile.href}
          >
            {tile.link}
          </Button>
        {/if}
      </article>
    {/each}
  </div>
</section>

<style>
  .tile-heading {
    display: flex;
    justify-content: space-between;
    align-items: center;
    gap: var(--space-2);
  }
  .home-setup > :global(.setup-header) {
    margin-bottom: var(--space-3);
    align-items: center;
  }
  /* The actions stay beside the title whenever both fit, and move under it only when they don't. */
  .home-setup > :global(.setup-header .page-header-text) {
    flex-basis: auto;
  }
  .setup-context {
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
    white-space: nowrap;
  }
  .setup-grid {
    display: grid;
    grid-template-columns: repeat(3, minmax(0, 1fr));
    grid-auto-rows: 1fr;
    gap: var(--space-3);
  }
  .setup-tile {
    display: flex;
    min-width: 0;
    flex-direction: column;
    gap: 7px;
    border: 1px solid var(--color-edge);
    border-radius: var(--radius-list);
    padding: 14px 16px;
    background: var(--color-panel);
  }
  h3 {
    color: var(--color-ink-muted);
    font-size: var(--text-sm);
    font-weight: 500;
  }
  .tile-loading {
    display: grid;
    gap: var(--space-2);
    padding-block: var(--space-2);
  }
  .tile-loading :global(.tile-placeholder) {
    height: var(--space-4);
    width: 75%;
  }
  .tile-value {
    min-height: 27px;
    line-height: 1.2;
  }
  .tile-number {
    font: 700 1.45rem/1.1 var(--font-display);
    font-variant-numeric: tabular-nums;
  }
  .tile-label {
    color: var(--color-ink-muted);
    font-size: 0.82rem;
  }
  .source-dots {
    display: flex;
    gap: 3px;
    min-height: 5px;
    overflow: hidden;
  }
  .source-dots i {
    min-width: 0;
    flex: 1;
    max-width: 7px;
    height: 8px;
    border-radius: 2px;
    background: var(--success);
  }
  .source-dots i.failing {
    background: var(--danger);
  }
  .source-dots i.slow {
    background: var(--warning);
  }
  p {
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
    overflow: hidden;
    white-space: nowrap;
    text-overflow: ellipsis;
  }
  /* The label lines up with the tile text; the button keeps its padding so its pressed background fits it. */
  .setup-tile :global([data-slot="button"]) {
    align-self: start;
    margin-top: auto;
    margin-inline-start: -0.625rem;
  }
  @media (max-width: 1050px) {
    .setup-grid {
      grid-template-columns: repeat(2, minmax(0, 1fr));
    }
  }
  @media (max-width: 540px) {
    .setup-grid {
      grid-template-columns: minmax(0, 1fr);
    }
    /* Cards stay one height unless one of them has nothing to show and shrinks to a line. */
    .setup-grid:has(.setup-tile.empty) {
      grid-auto-rows: auto;
    }
    /* A card with nothing to show is one line on a phone: its name, its state and its link. */
    .setup-tile.empty {
      flex-direction: row;
      align-items: center;
      padding-block: 6px;
    }
    .setup-tile.empty .tile-heading {
      flex: 1;
      justify-content: flex-start;
    }
    .setup-tile.empty .tile-value,
    .setup-tile.empty .tile-gauge,
    .setup-tile.empty p {
      display: none;
    }
    .setup-tile.empty :global([data-slot="button"]) {
      margin: 0 -0.625rem 0 auto;
    }
  }
</style>
