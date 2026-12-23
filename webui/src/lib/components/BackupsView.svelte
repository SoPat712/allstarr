<script lang="ts">
  import AdvancedFold from "$lib/components/patterns/AdvancedFold.svelte";
  import RefreshButton from "$lib/components/RefreshButton.svelte";
  import { formatLocalDateTime } from "$lib/dates";
  import { formatSize } from "$lib/format-size";
  import { onMount } from "svelte";
  import {
    ApiError,
    settings,
    type BackupPolicy,
    type BackupPolicyInput,
    type StorageOverview,
    type StorageBackup,
  } from "$lib/api";
  import { savedBeforeRestart, waitForRestart } from "$lib/restart";
  import { toast } from "$lib/toasts";
  import { localTimeToUtc, utcTimeToLocal } from "$lib/settings";
  import { createRefreshScheduler, liveUpdates } from "$lib/live-updates.svelte";
  import FilePicker from "$lib/components/FilePicker.svelte";
  import ConfirmDialog from "$lib/components/ConfirmDialog.svelte";
  import { Button } from "$lib/components/ui/button";
  import { Switch } from "$lib/components/ui/switch";
  import { Checkbox } from "$lib/components/ui/checkbox";
  import { Input } from "$lib/components/ui/input";
  import { Archive } from "@lucide/svelte";
  import AppDialog from "$lib/components/patterns/AppDialog.svelte";
  import DataTable, { type DataColumn } from "$lib/components/patterns/DataTable.svelte";
  import Field from "$lib/components/patterns/Field.svelte";
  import Notice from "$lib/components/patterns/Notice.svelte";
  import OverflowMenu from "$lib/components/patterns/OverflowMenu.svelte";
  import PageHeader from "$lib/components/patterns/PageHeader.svelte";
  import PageStatus from "$lib/components/patterns/PageStatus.svelte";
  import StatePill from "$lib/components/patterns/StatePill.svelte";
  import EmptyState from "$lib/components/patterns/EmptyState.svelte";
  import ErrorState from "$lib/components/patterns/ErrorState.svelte";
  import RowsSkeleton from "$lib/components/patterns/RowsSkeleton.svelte";
  const backupColumns: DataColumn[] = [
    { key: "select", label: "", srLabel: "Select", width: "3.5rem" },
    { key: "made", label: "Made" },
    { key: "size", label: "Size", wide: true },
    { key: "state", label: "State" },
    { key: "actions", label: "", srLabel: "Actions", align: "end" },
  ];
  const uid = $props.id();
  const restoreFormId = `restore-${uid}`;
  let pickerRevision = $state(0);
  let selectedBackup = $state<StorageBackup | null>(null),
    restoreText = $state(""),
    backupFirst = $state(true);
  let form = $state<HTMLFormElement>();
  let saveTimer: ReturnType<typeof setTimeout>;
  function scheduleSave() {
    clearTimeout(saveTimer);
    saveTimer = setTimeout(() => {
      if (form?.checkValidity()) void save();
    }, 150);
  }
  let removing = $state<StorageBackup[]>([]),
    removeError = $state(""),
    picked = $state<string[]>([]);
  function pick(id: string, on: boolean) {
    picked = on ? [...picked.filter(item => item !== id), id] : picked.filter(item => item !== id);
  }
  async function remove() {
    const backups = removing;
    if (!backups.length || action) return;
    action = "remove";
    removeError = "";
    const gone: string[] = [];
    let failure: unknown;
    for (const backup of backups) {
      try {
        await settings.removeBackup(backup.id);
        gone.push(backup.id);
      } catch (cause) {
        // Already removed, here or in another tab: that is what was asked for.
        if (cause instanceof ApiError && cause.status === 404) gone.push(backup.id);
        else {
          failure = cause;
          break;
        }
      }
    }
    // The list drops what is gone at once; the next read confirms it.
    if (data && gone.length) data = { ...data, backups: data.backups.filter(backup => !gone.includes(backup.id)) };
    picked = picked.filter(id => !gone.includes(id));
    removing = failure ? backups.filter(backup => !gone.includes(backup.id)) : [];
    if (failure)
      removeError = message(
        failure,
        gone.length ? `${gone.length} removed; the next one could not be removed.` : "The backup could not be removed.",
      );
    else toast.success(gone.length === 1 ? "Backup removed." : `${gone.length} backups removed.`);
    action = "";
    await refresh();
  }
  function openRestore(backup: StorageBackup | null = null) {
    selectedBackup = backup;
    restoreText = "";
    backupFirst = true;
    restoreError = "";
    restoreOpen = true;
  }

  let { administrator }: { administrator: boolean } = $props();
  let data = $state<StorageOverview | null>(null);
  const pickedBackups = $derived((data?.backups ?? []).filter(backup => picked.includes(backup.id)));
  let saved = $state<BackupPolicy | null>(null);
  let draft = $state<BackupPolicyInput | null>(null);
  let refreshing = $state(false);
  let action = $state("");
  let error = $state("");
  let changed = $state(false);
  let restoreOpen = $state(false);
  let restoreFile = $state<File | null>(null);
  let restoreError = $state("");
  let disposed = false;
  let polls = $state(0);
  let timer: ReturnType<typeof setTimeout> | undefined;
  const ready = $derived(data?.storage.readiness?.toLowerCase() === "ready");
  const pending = $derived(data?.restorePending === true);
  let restartOpen = $state(false);
  let restartError = $state("");
  const restartWait = new AbortController();
  const status = $derived(data?.backupStatus);
  const active = $derived(Boolean(status?.activeJobId) || status?.state === "queued" || status?.state === "running");
  const directoryUnavailable = $derived(
    status?.directoryState === "unavailable" || status?.directoryState === "changed",
  );
  const failed = $derived(
    Boolean(
      status?.lastFailure &&
      (!Number.isFinite(Date.parse(status.lastSuccessAt ?? "")) ||
        !Number.isFinite(Date.parse(status.lastFailure.at)) ||
        Date.parse(status.lastFailure.at) > Date.parse(status.lastSuccessAt!)),
    ),
  );
  const dirty = $derived(
    Boolean(
      draft &&
      saved &&
      Object.entries(input(saved)).some(([key, value]) => draft?.[key as keyof BackupPolicyInput] !== value),
    ),
  );
  const stateLabel = $derived(
    pending
      ? "Restore pending"
      : !ready
        ? "Unavailable"
        : status?.state === "queued"
          ? "Queued"
          : status?.state === "running"
            ? "Backing up"
            : status?.state === "unavailable" || directoryUnavailable
              ? "Unavailable"
              : failed
                ? "Last backup failed"
                : "Ready",
  );

  // The time is entered in the browser's own time and stored in UTC; the next run's day keeps both in step.
  const timeDay = $derived(status?.nextRunAt ?? null);
  const localTime = $derived(draft ? utcTimeToLocal(draft.timeUtc, timeDay) : "");
  function input(policy: BackupPolicy): BackupPolicyInput {
    return {
      enabled: policy.enabled,
      timeUtc: policy.timeUtc,
      directory: policy.directory,
      dailyRetentionCount: policy.dailyRetentionCount,
      weeklyRetentionCount: policy.weeklyRetentionCount,
      manualRetentionCount: policy.manualRetentionCount,
    };
  }
  function date(value?: string | null) {
    return formatLocalDateTime(value, "Not available");
  }
  function size(value?: number | null) {
    return typeof value === "number" && Number.isFinite(value) && value > 0 ? formatSize(value) : "Size unavailable";
  }
  function message(cause: unknown, fallback: string) {
    if (cause instanceof ApiError) {
      const details = cause.details as { message?: string; error?: string } | null;
      return details?.message ?? (details?.error && /\s/.test(details.error) ? details.error : fallback);
    }
    return cause instanceof Error ? cause.message : fallback;
  }
  function poll() {
    clearTimeout(timer);
    if (active && polls < 60 && !disposed)
      timer = setTimeout(() => {
        polls++;
        void refresh();
      }, 2000);
    else if (!active) polls = 0;
  }
  async function refresh(reload = false) {
    if (refreshing || !administrator || disposed) return;
    refreshing = true;
    try {
      const incoming = await settings.storage();
      if (disposed) return;
      const preserve = dirty && !reload;
      const completed =
        active &&
        !incoming.backupStatus?.activeJobId &&
        incoming.backupStatus?.lastSuccessAt &&
        incoming.backupStatus.lastSuccessAt !== status?.lastSuccessAt;
      data = incoming;
      if (incoming.backupPolicy) {
        if (!preserve) {
          saved = incoming.backupPolicy;
          draft = input(saved);
          changed = false;
        } else if (saved?.revision !== incoming.backupPolicy.revision) changed = true;
      }
      error = "";
      if (completed) toast.success("Backup completed.");
    } catch (cause) {
      error = message(cause, "Backup status could not be loaded.");
    } finally {
      refreshing = false;
      poll();
    }
  }
  const scheduler = createRefreshScheduler(refresh);

  async function save(undo = true) {
    if (!draft || !saved || action || pending || !ready) return;
    if (!dirty || changed) return;
    const previous = input(saved);
    action = "save";
    try {
      const result = await settings.saveBackupPolicy({ ...draft, expectedRevision: saved.revision });
      saved = result.backupPolicy;
      draft = input(saved);
      if (data) data = { ...data, ...result };
      changed = false;
      toast.saved(
        "backups",
        "Backup schedule saved.",
        undo
          ? {
              label: "Undo",
              run: async () => {
                draft = previous;
                await save(false);
              },
            }
          : undefined,
      );
      await refresh();
    } catch (cause) {
      if (
        cause instanceof ApiError &&
        cause.status === 409 &&
        (cause.details as { error?: string })?.error === "backup_configuration_changed"
      )
        changed = true;
      toast.error(message(cause, "Backup settings could not be saved."));
    } finally {
      action = "";
    }
  }
  async function start() {
    if (action || active || pending || !ready || directoryUnavailable) return;
    action = "backup";
    try {
      const result = await settings.backup();
      if (data && result.jobId)
        data = {
          ...data,
          backupStatus: {
            state: "queued",
            directoryState: status?.directoryState ?? "unchecked",
            activeJobId: result.jobId,
            lastSuccessAt: status?.lastSuccessAt ?? null,
            nextRunAt: status?.nextRunAt ?? null,
            lastBytes: status?.lastBytes ?? null,
            lastFailure: status?.lastFailure ?? null,
          },
        };
      polls = 0;
      toast.info(result.message ?? "Backup queued.");
      await refresh();
    } catch (cause) {
      if (
        cause instanceof ApiError &&
        cause.status === 409 &&
        (cause.details as { error?: string })?.error === "backup_running"
      )
        toast.info("A backup is already queued or running.");
      else toast.error(message(cause, "The backup could not be queued."));
      await refresh();
    } finally {
      action = "";
      poll();
    }
  }
  async function restore() {
    if ((!restoreFile && !selectedBackup) || action || pending || restoreText !== "RESTORE") return;
    action = "restore";
    restoreError = "";
    try {
      if (backupFirst) {
        const before = status?.lastSuccessAt;
        await settings.backup();
        let verified = false;
        // A large database takes several minutes to back up.
        for (let attempt = 0; attempt < 900 && !disposed; attempt++) {
          const next = await settings.storage();
          data = next;
          if (
            next.backupStatus?.lastSuccessAt &&
            next.backupStatus.lastSuccessAt !== before &&
            !next.backupStatus.activeJobId
          ) {
            verified = true;
            break;
          }
          if (next.backupStatus?.lastFailure && !next.backupStatus.activeJobId)
            throw new Error(next.backupStatus.lastFailure.message);
          await new Promise(resolve => setTimeout(resolve, 2000));
        }
        if (!verified)
          throw new Error("The safety backup has not finished. Nothing was restored. Check its status and try again.");
      }
      if (!selectedBackup && (!restoreFile || restoreFile.size > 16 * 1024 ** 3))
        throw new Error("Choose a backup ZIP smaller than 16 GB.");
      const result = selectedBackup
        ? await settings.restoreBackup(selectedBackup.id)
        : await settings.restore(restoreFile as File);
      toast.success(result.message);
      restoreOpen = false;
      restoreFile = null;
      selectedBackup = null;
      await refresh();
    } catch (cause) {
      restoreError = message(cause, "Backup restore could not be staged.");
    } finally {
      action = "";
    }
  }
  async function restart() {
    if (action) return;
    action = "restart";
    restartError = "";
    try {
      try {
        await settings.restartForRestore();
      } catch (cause) {
        if (!savedBeforeRestart(cause)) throw cause;
      }
      // The start checks and copies the whole database before it answers.
      await waitForRestart(restartWait.signal, 15);
      window.location.reload();
    } catch (cause) {
      restartError = message(cause, "Allstarr could not be restarted from here. Restart its container instead.");
      action = "";
    }
  }
  onMount(() => {
    void refresh();
    const unsubscribe = liveUpdates.subscribe(scheduler.schedule);
    return () => {
      disposed = true;
      restartWait.abort();
      clearTimeout(timer);
      clearTimeout(saveTimer);
      scheduler.cancel();
      unsubscribe();
    };
  });
</script>

{#if administrator}
  <div class="settings-stack">
    <PageStatus
      label="Backup summary"
      items={[
        {
          label: status?.lastSuccessAt
            ? `Last backup verified ${date(status.lastSuccessAt)}`
            : "No verified backup yet",
        },
        ...(status?.lastBytes ? [{ label: size(status.lastBytes) }] : []),
        {
          label: !data?.backupPolicy?.enabled
            ? "Scheduling off"
            : status?.nextRunAt
              ? `Next ${date(status.nextRunAt)}`
              : "Next backup time not known yet",
        },
        ...(data?.databaseBytes == null ? [] : [{ label: `${formatSize(data.databaseBytes)} database` }]),
      ]}
    />
    {#if error}<ErrorState
        title="Backup status is unavailable"
        detail={error}
        {administrator}
        onretry={() => {
          polls = 0;
          return refresh();
        }}
      />{/if}
    {#if !data && !error}<RowsSkeleton count={4} />
    {:else if data}
      <div class="settings-toolbar">
        <output aria-label="Backup status" class:sr-only={stateLabel === "Ready"}>{stateLabel}</output>
        <div class="backup-actions">
          <RefreshButton
            disabled={Boolean(action)}
            onrefresh={() => {
              polls = 0;
              return refresh();
            }}
            label="Refresh status"
          /><Button
            disabled={Boolean(action) || !ready || pending || active || directoryUnavailable}
            onclick={() => start()}
          >
            {action === "backup" ? "Queuing…" : "Back up now"}
          </Button>
        </div>
      </div>
      {#if pending}<Notice>
          A restore is staged. Restart Allstarr to finish replacing saved state and credentials.
          {#snippet action()}<Button disabled={Boolean(action)} onclick={() => (restartOpen = true)}>
              Restart now
            </Button>{/snippet}
        </Notice>{/if}
      {#if failed && status?.lastFailure}<ErrorState
          title="Last backup failed"
          detail={`${status.lastFailure.message} · ${date(status.lastFailure.at)}`}
          {administrator}
        />{/if}
      {#if active && polls >= 60}<p role="status">
          The backup is still running. Refresh its status to check again.
        </p>{/if}
      {#if draft && saved}
        {#if changed}<Notice tone="warn" title="Backup settings changed.">
            Your unsaved edits are kept.
            {#snippet action()}<Button
                variant="outline"
                disabled={Boolean(action) || refreshing}
                onclick={() => refresh(true)}
              >
                Reload server values
              </Button>{/snippet}
          </Notice>{/if}
        <form
          bind:this={form}
          class="settings-card"
          aria-label="Backup schedule"
          onchange={scheduleSave}
          onsubmit={event => {
            event.preventDefault();
            scheduleSave();
          }}
        >
          <PageHeader level={3} title="Backup schedule" />
          <fieldset class="settings-fields" disabled={Boolean(action) || pending || !ready}>
            <label class="setting-field settings-row">
              <div><strong>Daily backups</strong> <small>Keep an automatic snapshot each day.</small></div>
              <span class="settings-toggle"><Switch aria-label="Daily backups" bind:checked={draft.enabled} /></span>
            </label>
            <label class="setting-field settings-row">
              <div>
                <strong>Backup time (your time)</strong>
                <small>Saved as {draft.timeUtc} UTC, so daylight saving can move it by an hour.</small>
              </div>
              <Input
                type="time"
                required
                aria-label="Backup time (your time)"
                value={localTime}
                onchange={event => {
                  if (draft && event.currentTarget.value)
                    draft.timeUtc = localTimeToUtc(event.currentTarget.value, timeDay);
                }}
              />
            </label>
            <label class="setting-field settings-row">
              <div><strong>Daily copies</strong></div>
              <Input
                type="number"
                aria-label="Daily copies"
                required
                min="1"
                max="90"
                bind:value={draft.dailyRetentionCount}
              />
            </label>
            <label class="setting-field settings-row">
              <div><strong>Weekly copies</strong> <small>One file can count as both daily and weekly.</small></div>
              <Input
                type="number"
                aria-label="Weekly copies"
                required
                min="0"
                max="52"
                bind:value={draft.weeklyRetentionCount}
              />
            </label>
            <AdvancedFold description="folder and manual copies">
              <label class="setting-field settings-row">
                <div>
                  <strong>Backup folder</strong>
                  <small>
                    Local path inside the container. Leave blank to use the data folder. Mount synchronized storage
                    before choosing it.
                  </small>
                </div>
                <Input
                  type="text"
                  aria-label="Backup folder"
                  maxlength={2000}
                  placeholder="Default backup folder"
                  bind:value={draft.directory}
                />
              </label>
              <label class="setting-field settings-row">
                <div>
                  <strong>Manual copies</strong>
                  <small>Newest snapshots created with Back up now. Backups from earlier versions are preserved.</small>
                </div>
                <Input
                  type="number"
                  aria-label="Manual copies"
                  required
                  min="1"
                  max="1000"
                  bind:value={draft.manualRetentionCount}
                />
              </label>
            </AdvancedFold>
          </fieldset>
        </form>
      {/if}
      <article class="settings-card" aria-label="Saved backups">
        <PageHeader level={3} title="Saved backups">
          {#snippet actions()}{#if ready && data!.backups.length > 1}
              {#if data!.backups.length > 3}<Button
                  variant="text"
                  size="sm"
                  disabled={Boolean(action)}
                  onclick={() => (picked = data!.backups.slice(3).map(backup => backup.id))}
                >
                  Select all but the newest 3
                </Button>{/if}
              {#if picked.length}<Button
                  variant="text"
                  size="sm"
                  disabled={Boolean(action)}
                  onclick={() => (picked = [])}
                >
                  Clear
                </Button><Button
                  variant="destructive"
                  size="sm"
                  disabled={Boolean(action) || active}
                  onclick={() => {
                    removeError = "";
                    removing = pickedBackups;
                  }}
                >
                  Remove {picked.length} selected…
                </Button>{/if}
            {/if}{/snippet}
        </PageHeader>
        {#if !ready}<p class="settings-impact" role="status">
            The backup list is unavailable until durable storage is ready.
          </p>
        {:else if data.backups.length}
          <DataTable label="Saved backups" columns={backupColumns}>
            {#snippet head()}<tr>
                <th scope="col">
                  <Checkbox
                    aria-label="Select every backup"
                    checked={picked.length === data!.backups.length}
                    indeterminate={picked.length > 0 && picked.length < data!.backups.length}
                    disabled={Boolean(action)}
                    onCheckedChange={on => (picked = on ? data!.backups.map(backup => backup.id) : [])}
                  />
                </th><th scope="col">Made</th><th scope="col" class="wide">Size</th><th scope="col">State</th><th
                  scope="col"
                  class="end"
                >
                  <span class="sr-only">Actions</span>
                </th>
              </tr>{/snippet}
            <tbody>
              {#each data.backups as backup (backup.id)}<tr title={backup.fileName}>
                  <td>
                    <Checkbox
                      aria-label={`Select the ${date(backup.createdAt)} backup`}
                      checked={picked.includes(backup.id)}
                      disabled={Boolean(action)}
                      onCheckedChange={on => pick(backup.id, on)}
                    />
                  </td><td>
                    {date(backup.createdAt)}<small>
                      {backup.origin === "scheduled"
                        ? "Scheduled"
                        : backup.origin === "manual"
                          ? "Manual"
                          : "Existing backup"}{backup.retentionBuckets?.length
                        ? ` · ${backup.retentionBuckets.join(", ")}`
                        : ""}{#if backup.bytes != null}<span class="phone-backup-size">{size(backup.bytes)}</span>{/if}
                    </small>
                  </td><td class="number wide">{size(backup.bytes)}</td><td>
                    <StatePill
                      tone={backup.status === "verified"
                        ? "ok"
                        : backup.status === "changed" || backup.status === "invalid"
                          ? "warn"
                          : "neutral"}
                      text={backup.status === "verified"
                        ? "Verified"
                        : backup.status === "changed"
                          ? "File changed"
                          : backup.status === "invalid"
                            ? "Verification failed"
                            : "Verify on download"}
                    />
                  </td><td class="end">
                    <div class="backup-actions">
                      <Button
                        variant="text"
                        size="sm"
                        disabled={backup.status === "changed" || backup.status === "invalid"}
                        href={settings.backupDownloadUrl(backup.id)}
                        download={backup.fileName}
                      >
                        Download
                      </Button><OverflowMenu
                        name={`the ${date(backup.createdAt)} backup`}
                        items={[
                          {
                            label: "Restore…",
                            disabled:
                              Boolean(action) ||
                              pending ||
                              active ||
                              backup.status === "changed" ||
                              backup.status === "invalid",
                            onSelect: () => openRestore(backup),
                          },
                          {
                            label: "Remove…",
                            destructive: true,
                            disabled: Boolean(action) || active,
                            onSelect: () => {
                              removeError = "";
                              removing = [backup];
                            },
                          },
                        ]}
                      />
                    </div>
                  </td>
                </tr>{/each}
            </tbody>
          </DataTable>
        {:else}<EmptyState
            title="No backups yet"
            description="Back up now to save your settings, accounts and history."
          >
            {#snippet icon()}<Archive size={24} />{/snippet}
          </EmptyState>{/if}
        <footer class="restore-upload" class:has-file={Boolean(restoreFile)}>
          <div class="settings-row">
            <div>
              <strong>Restore from a file</strong>
              <small>Choose a backup ZIP. Saved sign-ins are included; audio and caches need separate backups.</small>
            </div>
            {#key pickerRevision}<FilePicker
                label="Backup ZIP file"
                accept=".zip,application/zip"
                buttonLabel="Choose a backup ZIP"
                disabled={Boolean(action) || pending || active}
                onselect={files => {
                  restoreFile = files[0] ?? null;
                  if (restoreFile) openRestore();
                }}
              />{/key}
          </div>
        </footer>
      </article>
    {/if}
  </div>
  <AppDialog
    bind:open={restoreOpen}
    title={selectedBackup ? `Restore the ${date(selectedBackup.createdAt)} backup?` : "Restore a backup?"}
    description={`${selectedBackup ? `${size(selectedBackup.bytes)} · ${selectedBackup.status}.` : restoreFile ? `${restoreFile.name}.` : ""} Allstarr goes back to how it was when this backup was made.`}
    closeLabel="Close restore"
    class="settings-flow-dialog"
    busy={action === "restore"}
    dismissible={action !== "restore"}
    onclose={() => {
      if (action !== "restore") {
        restoreFile = null;
        selectedBackup = null;
        restoreText = "";
        pickerRevision++;
      }
    }}
  >
    <form
      id={restoreFormId}
      class="restore-form"
      onsubmit={event => {
        event.preventDefault();
        void restore();
      }}
    >
      <div class="restore-columns">
        <div>
          <h3>Replaced</h3>
          <ul>
            <li>Accounts and sign-ins</li>
            <li>Playlists, matches and your choices</li>
            <li>Listening history and mixes</li>
            <li>Settings</li>
          </ul>
        </div>
        <div>
          <h3>Kept as they are</h3>
          <ul>
            <li>Audio files and kept songs</li>
            <li>The track cache</li>
            <li>Installed extensions</li>
          </ul>
        </div>
      </div>
      <Notice>
        Changes since this backup are lost when the restore takes effect. The backup is staged for the next restart,
        which you can start here afterwards. Allstarr does not restart automatically.
      </Notice>
      <label class="backup-first">
        <Checkbox
          aria-label="Back up the current state first"
          bind:checked={backupFirst}
          disabled={action === "restore"}
        /><span>Back up the current state first</span>
      </label>
      <Field label="Type RESTORE to confirm">
        {#snippet children({ id, describedby, invalid })}<Input
            {id}
            aria-describedby={describedby}
            {invalid}
            bind:value={restoreText}
            autocomplete="off"
            spellcheck="false"
            disabled={action === "restore"}
          />{/snippet}
      </Field>
      {#if restoreError}<Notice tone="error" urgent>{restoreError}</Notice>{/if}
    </form>
    {#snippet footer()}<Button variant="text" disabled={action === "restore"} onclick={() => (restoreOpen = false)}>
        Cancel
      </Button><Button
        variant="destructive"
        type="submit"
        form={restoreFormId}
        disabled={restoreText !== "RESTORE" || Boolean(action) || (!restoreFile && !selectedBackup)}
      >
        {action === "restore" ? (backupFirst ? "Backing up and staging…" : "Staging…") : "Restore on restart"}
      </Button>{/snippet}
  </AppDialog>
  <ConfirmDialog
    bind:open={
      () => restartOpen,
      value => {
        if (action !== "restart") restartOpen = value;
      }
    }
    title="Restart Allstarr to finish the restore?"
    description="Music that is playing stops. Allstarr is usually back after a minute, later with a large database, and this page reconnects by itself. You may have to sign in again."
    confirmLabel={action === "restart" ? "Restoring…" : "Restart and restore"}
    closeOnConfirm={false}
    disabled={action === "restart"}
    error={restartError}
    onConfirm={restart}
  />
  <ConfirmDialog
    bind:open={
      () => removing.length > 0,
      value => {
        if (!value && action !== "remove") removing = [];
      }
    }
    title={removing.length === 1
      ? `Remove the ${date(removing[0].createdAt)} backup?`
      : `Remove ${removing.length} backups?`}
    description={`${removing.every(backup => backup.bytes != null) ? `${size(removing.reduce((sum, backup) => sum + (backup.bytes ?? 0), 0))}. ` : ""}${removing.length === 1 ? "Its file is" : "Their files are"} deleted from the backup folder and can't be brought back.`}
    safe={removing.length === 1
      ? "Your other backups and everything in Allstarr stay as they are."
      : "The backups you did not select and everything in Allstarr stay as they are."}
    confirmLabel={action === "remove"
      ? "Removing…"
      : removing.length === 1
        ? "Remove backup"
        : `Remove ${removing.length} backups`}
    disabled={action === "remove"}
    closeOnConfirm={false}
    error={removeError}
    onConfirm={remove}
  />
{/if}

<style>
  .phone-backup-size {
    display: none;
  }
  .restore-upload .settings-row {
    padding: 0;
    width: 100%;
  }
  .restore-upload:not(.has-file) :global(.file-picker-name) {
    display: none;
  }

  .backup-actions {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    justify-content: end;
    gap: var(--space-2);
  }
  .restore-upload {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: var(--space-3);
  }
  .restore-upload small {
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
  }
  .restore-form {
    display: grid;
    gap: var(--space-4);
  }
  .restore-columns {
    display: grid;
    grid-template-columns: repeat(2, minmax(0, 1fr));
    gap: var(--space-4);
  }
  .restore-columns h3 {
    margin: 0;
    font-size: var(--text-sm);
  }
  .restore-columns ul {
    margin: var(--space-2) 0 0;
    padding-left: var(--space-4);
    color: var(--color-ink-muted);
    font-size: var(--text-sm);
    line-height: 1.7;
  }
  .backup-first {
    display: flex;
    align-items: center;
    gap: var(--space-3);
    min-height: 44px;
    font-size: var(--text-sm);
  }
  @media (max-width: 650px) {
    .phone-backup-size {
      display: inline;
      margin-left: var(--space-2);
    }
    .restore-columns {
      grid-template-columns: minmax(0, 1fr);
    }
    .backup-actions {
      gap: var(--space-1);
    }
  }
</style>
