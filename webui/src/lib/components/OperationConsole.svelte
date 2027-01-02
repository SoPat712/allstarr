<script lang="ts">
  import { onMount } from "svelte";
  import { home, type JobResponse } from "$lib/api";
  import { clockTime, jobState, humanize } from "$lib/activity";
  import { formatDecimal } from "$lib/intelligence";
  import { compactProgress, progressDetails } from "$lib/jobs";
  import { createRefreshScheduler, liveUpdates } from "$lib/live-updates.svelte";
  import ConfirmDialog from "$lib/components/ConfirmDialog.svelte";
  import { Popover } from "$lib/components/ui/popover";
  import { Progress } from "$lib/components/ui/progress";
  import { Badge } from "$lib/components/ui/badge";
  import { Button } from "$lib/components/ui/button";
  import Notice from "$lib/components/patterns/Notice.svelte";

  let {
    playlistName,
    requestedJobId = "",
    onTerminal,
  }: {
    playlistName: string;
    requestedJobId?: string;
    onTerminal: () => void | Promise<void>;
  } = $props();

  let data = $state<JobResponse | null>(null);
  let open = $state(false);
  let cancelOpen = $state(false);
  let cancelling = $state(false);
  let cancelError = $state("");
  let observedJobId = "";
  let observedState = "";

  function selectJob(next: JobResponse | null) {
    return (
      next?.jobs?.find(item => item.id === requestedJobId) ??
      next?.jobs?.find(
        item =>
          item.type === "playlist.materialize" &&
          next.progress.some(
            progress => progress.jobId === item.id && progressDetails(progress).playlist === playlistName,
          ),
      )
    );
  }

  const job = $derived(selectJob(data));
  const entries = $derived(compactProgress(data?.progress.filter(item => item.jobId === job?.id) ?? []));
  const latest = $derived(entries[0] ? progressDetails(entries[0]) : {});
  const active = $derived(job && ["Pending", "Running", "RetryScheduled", "Deferred"].includes(job.state));
  const percent = $derived(
    latest.total ? Math.min(100, Math.round(((latest.completed ?? 0) / latest.total) * 100)) : null,
  );

  async function load() {
    try {
      data = await home.jobs();
      const next = selectJob(data);
      const reachedTerminal =
        observedJobId === next?.id &&
        observedState &&
        ["Pending", "Running", "RetryScheduled", "Deferred"].includes(observedState) &&
        !["Pending", "Running", "RetryScheduled", "Deferred"].includes(next?.state ?? "");
      if (next) {
        observedJobId = next.id;
        observedState = next.state;
      }
      if (reachedTerminal) await onTerminal();
    } catch {
      // The parent route retains its authoritative playlist state when job diagnostics fail.
    }
  }

  const refreshScheduler = createRefreshScheduler(load);
  const scheduleRefresh = refreshScheduler.schedule;

  async function cancel() {
    if (!job || cancelling) return;
    cancelling = true;
    cancelError = "";
    try {
      await home.cancelJob(job.id);
      cancelOpen = false;
      await load();
    } catch (cause) {
      cancelError = cause instanceof Error ? cause.message : "The operation could not be cancelled.";
    } finally {
      cancelling = false;
    }
  }

  onMount(() => {
    void load();
    const unsubscribe = liveUpdates.subscribe(scheduleRefresh);
    return () => {
      unsubscribe();
      refreshScheduler.cancel();
    };
  });
</script>

{#if job}
  <Popover.Root bind:open>
    <Popover.Trigger
      class="operation-trigger"
      aria-label={`Operation details: ${humanize(latest.stage || job.type)}, ${jobState(job.state)}`}
    >
      <span aria-live="polite">{humanize(latest.stage || job.type)}</span>
      <Badge state={job.state}>{jobState(job.state)}</Badge>
    </Popover.Trigger>
    <Popover.Portal>
      <Popover.Content class="bits-menu operation-popover" sideOffset={6} align="end">
        <header>
          <span>
            <strong>{humanize(latest.stage || job.type)}</strong> <small>{latest.message || jobState(job.state)}</small>
          </span>
          <Badge state={job.state}>{jobState(job.state)}</Badge>
        </header>
        <div class="operation-console-body">
          {#if percent !== null}
            <Progress value={percent} aria-label={`${percent}% complete`} />
          {/if}
          <div class="operation-facts">
            {#if latest.playlist}<span><small>Playlist</small><strong>{latest.playlist}</strong></span>{/if}
            {#if latest.track}<span><small>Track</small><strong>{latest.track}</strong></span>{/if}
            {#if latest.provider}<span><small>Provider</small><strong>{latest.provider}</strong></span>{/if}
            {#if latest.total != null}<span>
                <small>Progress</small><strong>{latest.completed ?? 0}/{latest.total}</strong>
              </span>{/if}
            {#if latest.throughputPerSecond != null}<span>
                <small>Throughput</small><strong>{formatDecimal(latest.throughputPerSecond)}/s</strong>
              </span>{/if}
            {#if (job.attemptCount ?? 0) > 1}<span>
                <small>Retries</small><strong>{(job.attemptCount ?? 1) - 1}</strong>
              </span>{/if}
            {#if job.failureCount}<span><small>Failures</small><strong>{job.failureCount}</strong></span>{/if}
            {#if job.deferralCount}<span><small>Deferrals</small><strong>{job.deferralCount}</strong></span>{/if}
            {#if job.state === "Deferred" && job.availableAt}<span>
                <small>Wait until</small><strong>
                  <time datetime={job.availableAt}>
                    {clockTime(job.availableAt)}
                  </time>
                </strong>
              </span>{/if}
          </div>
          {#if job.lastErrorMessage}<Notice tone="error">{job.lastErrorMessage}</Notice>{/if}
          <ol>
            {#each entries as entry}
              {@const details = progressDetails(entry)}
              <li>
                <span>{details.message || entry.action.replaceAll(".", " ")}</span><small>
                  {details.track || details.deferralReason || jobState(entry.outcome)}
                </small>
              </li>
            {/each}
          </ol>
          {#if active && !job.cancellationRequestedAt}
            <Button
              variant="secondary"
              onclick={() => {
                open = false;
                cancelError = "";
                cancelOpen = true;
              }}
            >
              Cancel operation
            </Button>
          {/if}
        </div>
      </Popover.Content>
    </Popover.Portal>
  </Popover.Root>

  <ConfirmDialog
    bind:open={cancelOpen}
    title="Cancel this operation?"
    description="Completed durable work remains recorded. The worker will stop at its next safe cancellation point."
    confirmLabel="Cancel operation"
    cancelLabel="Keep running"
    disabled={cancelling}
    closeOnConfirm={false}
    error={cancelError}
    onConfirm={cancel}
  />
{/if}
