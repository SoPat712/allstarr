<script lang="ts">
  import { formatLocalDateTime } from "$lib/dates";
  import { countLabel } from "$lib/count-label";
  import { onMount, tick } from "svelte";
  import { CalendarClock } from "@lucide/svelte";
  import {
    activityWork,
    playlistLinks,
    home,
    type PlaylistLink,
    type ProviderDefinition,
    type ActivityTask,
  } from "$lib/api";
  import { createActivityRefreshScheduler } from "$lib/activity-requests";
  import { toast } from "$lib/toasts";
  import { Button } from "$lib/components/ui/button";
  import RefreshButton from "$lib/components/RefreshButton.svelte";
  import PageStatus from "$lib/components/patterns/PageStatus.svelte";
  import FilterSegments from "$lib/components/patterns/FilterSegments.svelte";
  import RowsSkeleton from "$lib/components/patterns/RowsSkeleton.svelte";
  import EmptyState from "$lib/components/patterns/EmptyState.svelte";
  import ErrorState from "$lib/components/patterns/ErrorState.svelte";
  import Notice from "$lib/components/patterns/Notice.svelte";
  import DataTable, { type DataColumn } from "$lib/components/patterns/DataTable.svelte";
  import MediaArtwork from "./MediaArtwork.svelte";
  import { providerDisplayName } from "$lib/sources";
  import { taskCadence, taskLastResult } from "$lib/activity";
  import { plainTaskName } from "./activity-rows";

  let { administrator = false, scope = "mine" }: { administrator?: boolean; scope?: "mine" | "everyone" } = $props();
  let items = $state<ActivityTask[]>([]);
  let links = $state<PlaylistLink[]>([]);
  let providers = $state<ProviderDefinition[]>([]);
  let loading = $state(true);
  let busy = $state(false);
  let error = $state("");
  let running = $state("");
  let queued = $state(new Set<string>());
  const queuedJobs = new Map<string, string>();
  let opener: HTMLElement | null = null;
  let disposed = false;
  let hasMore = $state(false);
  let filter = $state("all");
  let showAll = $state(false);
  let selected = $state<ActivityTask | null>(null);
  let panelModule = $state<typeof import("./ActivityTaskPanel.svelte")>();
  const isPlaylist = (task: ActivityTask) => Boolean(task.runPlaylistLinkId);
  // On phones the task, its next run and its action stay; the schedule and last run open with the task.
  const taskColumns: DataColumn[] = [
    { key: "task", label: "Task" },
    { key: "when", label: "When", wide: true, class: "cadence" },
    { key: "last", label: "Last run", wide: true },
    { key: "next", label: "Next" },
    { key: "actions", label: "", srLabel: "Actions", align: "end" },
  ];
  const filtered = $derived(
    items.filter(task => filter === "all" || (filter === "paused" ? !task.enabled : task.enabled)),
  );
  const playlists = $derived(filtered.filter(isPlaylist));
  const upkeep = $derived(filtered.filter(task => !isPlaylist(task)));
  const zones = $derived([...new Set(items.map(task => task.cadence.split(" · ")[1]).filter(Boolean))]);
  const next = $derived(
    items
      .filter(task => task.enabled && task.nextRunAt)
      .toSorted((a, b) => a.nextRunAt!.localeCompare(b.nextRunAt!))[0],
  );

  function time(value?: string | null) {
    return formatLocalDateTime(value, "Not recorded", { timeZone: zones.length === 1 ? zones[0] : undefined });
  }
  let loadPromise: Promise<void> = Promise.resolve();
  function load(): Promise<void> {
    if (disposed) return Promise.resolve();
    if (busy) return loadPromise;
    return (loadPromise = loadPage());
  }
  async function loadPage() {
    busy = true;
    error = "";
    try {
      const next = await activityWork.tasks(scope);
      const completed = await Promise.all(
        [...queuedJobs].map(async ([taskId, jobId]) => {
          try {
            const detail = await activityWork.detail(jobId);
            return ["Succeeded", "Failed", "Cancelled"].includes(detail.job?.state) ? taskId : null;
          } catch {
            return null;
          }
        }),
      );
      if (disposed) return;
      for (const item of next.items)
        if (items.find(old => old.id === item.id)?.lastRunAt !== item.lastRunAt) {
          queued.delete(item.id);
          queuedJobs.delete(item.id);
        }
      for (const id of completed)
        if (id) {
          queued.delete(id);
          queuedJobs.delete(id);
        }
      queued = new Set(queued);
      items = next.items;
      hasMore = next.hasMore ?? false;
      if (selected) selected = items.find(item => item.id === selected?.id) ?? selected;
    } catch {
      if (!disposed) error = "Scheduled tasks could not be loaded.";
    } finally {
      if (!disposed) {
        loading = false;
        busy = false;
      }
    }
  }
  async function open(task: ActivityTask) {
    opener = document.activeElement instanceof HTMLElement ? document.activeElement : null;
    selected = task;
    try {
      panelModule ??= await import("./ActivityTaskPanel.svelte");
    } catch {
      toast.error("Task details could not be opened. Try again.");
    }
  }
  async function run(task: ActivityTask) {
    if ((!task.runPlaylistLinkId && !task.runEndpoint) || running || queued.has(task.id)) return;
    running = task.id;
    try {
      const result = task.runPlaylistLinkId
        ? await playlistLinks.run(task.runPlaylistLinkId)
        : await activityWork.run(task.runEndpoint!);
      if (disposed) return;
      queuedJobs.set(task.id, result.jobId);
      queued = new Set([...queued, task.id]);
      toast.success(
        result.created === false
          ? "Task is already queued. Follow its progress in Jobs."
          : "Task queued. Follow its progress in Jobs.",
      );
      await load();
    } catch {
      if (!disposed) toast.error("Task could not be queued. Refresh Tasks and try again.");
    } finally {
      if (!disposed) running = "";
    }
  }
  const scheduler = createActivityRefreshScheduler(load);
  onMount(() => {
    void load();
    void playlistLinks
      .list()
      .then(result => {
        if (!disposed) links = result.playlistLinks ?? [];
      })
      .catch(() => {});
    void home
      .schema()
      .then(result => {
        if (!disposed) providers = result.providers ?? [];
      })
      .catch(() => {});
    const unsubscribe = scheduler.subscribe();
    return () => {
      disposed = true;
      unsubscribe();
      scheduler.cancel();
    };
  });
</script>

<section class="activity-tasks" aria-label="Background tasks" aria-busy={busy}>
  <PageStatus
    label="Tasks status"
    items={[
      { label: loading ? "Loading tasks…" : items.filter(task => task.enabled).length + " scheduled" },
      ...(zones.length ? [{ label: "Times in " + zones.join(", ") }] : []),
      {
        label: next
          ? "Next: " +
            plainTaskName(next.name, isPlaylist(next) ? "playlist" : next.kind) +
            " · " +
            time(next.nextRunAt)
          : "Work runs when needed",
      },
    ]}
  />
  <div class="tasks-heading">
    <FilterSegments
      label="Task filters"
      storageKey={"activity.tasks." + scope}
      bind:value={filter}
      options={[
        { id: "all", label: "All", count: items.length },
        { id: "scheduled", label: "Scheduled", count: items.filter(task => task.enabled).length },
        { id: "paused", label: "Paused", count: items.filter(task => !task.enabled).length },
      ]}
    />
    <RefreshButton onrefresh={load} label="Refresh tasks" />
  </div>
  {#if loading}<RowsSkeleton label="Loading tasks" />
  {:else if error && !items.length}<ErrorState title={error} label="Tasks unavailable" onretry={load} />
  {:else}
    {#if error}<ErrorState title={error} label="Tasks unavailable" onretry={load} />{/if}
    {#if filtered.length}
      <div class="tasks-table">
        <DataTable label="Scheduled tasks" columns={taskColumns}>
          <tbody>
            {#each [{ name: "Playlist syncs", tasks: playlists }, { name: "Upkeep", tasks: upkeep }] as group}
              {#if group.tasks.length}
                <tr class="kind-row"><th colspan="5" scope="rowgroup">{group.name} · {group.tasks.length}</th></tr>
                {#each group.name === "Playlist syncs" && !showAll ? group.tasks.slice(0, 4) : group.tasks as task (task.id)}
                  {@const playlist = links.find(link => link.id === task.runPlaylistLinkId)}
                  <tr class="activity-task" class:selected={selected?.id === task.id}>
                    <td>
                      <button class="row-button task-open" type="button" onclick={() => void open(task)}>
                        <MediaArtwork url={playlist?.artworkUrl} fallback="↻" /><span>
                          <strong>{plainTaskName(task.name, isPlaylist(task) ? "playlist" : task.kind)}</strong>
                          <small>
                            {[
                              playlist
                                ? providerDisplayName(providers, playlist.sourceProviderId, "Playlist sync")
                                : isPlaylist(task)
                                  ? "Playlist sync"
                                  : "Automatic upkeep",
                              administrator ? task.ownerName : "",
                            ]
                              .filter(Boolean)
                              .join(" · ")}
                          </small>
                        </span>
                      </button>
                    </td>
                    <td class="cadence wide">{taskCadence(task.cadence)}</td>
                    <td class="wide">
                      {#if task.lastRunAt}<span class="last-run number">{time(task.lastRunAt)}</span>{/if}<small
                        class="last-result"
                      >
                        {taskLastResult(task.state, task.lastRunAt)}
                      </small>
                    </td>
                    <td class="number">
                      {task.enabled
                        ? task.nextRunAt
                          ? time(task.nextRunAt)
                          : task.state === "Running"
                            ? "After this run"
                            : "When needed"
                        : "Paused"}
                    </td>
                    <td class="end task-action">
                      {#if task.runPlaylistLinkId || task.runEndpoint}<Button
                          variant="text"
                          size="sm"
                          class="table-control"
                          disabled={Boolean(running) || queued.has(task.id)}
                          onclick={() => void run(task)}
                        >
                          {queued.has(task.id) ? "Queued" : running === task.id ? "Queuing…" : "Run now"}
                        </Button>{:else}<Button
                          variant="text"
                          size="sm"
                          class="table-control"
                          onclick={() => void open(task)}
                        >
                          Details
                        </Button>{/if}
                    </td>
                  </tr>
                {/each}
                {#if group.name === "Playlist syncs" && group.tasks.length > 4}<tr>
                    <td colspan="5">
                      <Button variant="text" size="sm" onclick={() => (showAll = !showAll)}>
                        {showAll
                          ? "Show fewer playlist syncs"
                          : "Show " + countLabel(group.tasks.length - 4, "more playlist sync")}
                      </Button>
                    </td>
                  </tr>{/if}
              {/if}
            {/each}
          </tbody>
        </DataTable>
      </div>
    {:else}<EmptyState
        title={items.length ? "No tasks match this filter" : "No scheduled tasks"}
        description="Choose Keep in sync on a playlist and add a schedule to see its next update here."
      >
        {#snippet icon()}<CalendarClock size={24} />{/snippet}
      </EmptyState>{/if}
    {#if hasMore}<Notice>Showing the first 500 schedules. Open Library to manage additional playlists.</Notice>{/if}
  {/if}
</section>
{#if panelModule && selected}
  {@const Panel = panelModule.default}
  {#key selected.id}<Panel
      task={selected}
      name={plainTaskName(selected.name, isPlaylist(selected) ? "playlist" : selected.kind)}
      {providers}
      onclose={() => {
        selected = null;
        void tick().then(() => {
          if (opener?.isConnected) opener.focus({ preventScroll: true });
        });
      }}
      onchanged={load}
      onrun={() => run(selected!)}
      running={Boolean(running) || queued.has(selected.id)}
    />{/key}
{/if}

<style>
  .activity-tasks {
    display: grid;
    grid-template-columns: minmax(0, 1fr);
    gap: var(--space-4);
    min-width: 0;
  }
  .tasks-heading {
    display: flex;
    flex-wrap: wrap;
    justify-content: space-between;
    align-items: center;
    gap: var(--space-3);
  }
  .tasks-table {
    overflow: hidden;
    border: 1px solid var(--color-edge);
    border-radius: var(--radius-lg);
    container-type: inline-size;
  }
  /* Beside an open task panel the list is narrow; the schedule is in the panel, so its column steps aside. */
  @container (max-width: 44rem) {
    .tasks-table :global(.cadence) {
      display: none;
    }
  }
  .kind-row th {
    background: var(--color-panel-raised);
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
    font-weight: 600;
    text-align: left;
  }
  .task-open {
    display: flex;
    width: 100%;
    align-items: center;
    gap: var(--space-3);
  }
  .task-open :global(.media-art) {
    width: 32px;
    height: 32px;
    flex: none;
  }
  .task-open strong {
    font-weight: inherit;
  }
  .task-open small {
    font-weight: 400;
  }
  .task-open span {
    min-width: 0;
  }
  .last-run {
    display: block;
  }
  .task-action {
    white-space: nowrap;
  }
  tr.selected {
    background: var(--color-panel-raised);
  }
</style>
