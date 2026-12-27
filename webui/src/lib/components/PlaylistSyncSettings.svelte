<script lang="ts">
  import { playlistLinks, type PlaylistLink, type PlaylistSchedule } from "$lib/api";
  import { LockKeyhole } from "@lucide/svelte";
  import { toast } from "$lib/toasts";
  import { Switch } from "$lib/components/ui/switch";
  import SelectField from "$lib/components/SelectField.svelte";
  import Field from "$lib/components/patterns/Field.svelte";
  import Notice from "$lib/components/patterns/Notice.svelte";
  import { Input } from "$lib/components/ui/input";
  import { scheduleCadence } from "$lib/playlists";

  let {
    playlist,
    schedule,
    sourceName,
    targetName,
    administrator = false,
    onPlaylist,
    onSchedule,
  }: {
    playlist: PlaylistLink;
    schedule: PlaylistSchedule | null;
    sourceName: string;
    targetName: string;
    administrator?: boolean;
    onPlaylist: (value: PlaylistLink) => void;
    onSchedule: (value: PlaylistSchedule, playlistId: string) => void;
  } = $props();
  let saving = $state(false);
  let error = $state("");
  let customChosen = $state(false);
  const times = ["0 4 * * *", "0 3 * * *", "0 * * * *", "0 3 * * 1"];
  const syncing = $derived(schedule?.enabled ?? false);
  const cron = $derived(schedule?.cronExpression ?? "0 4 * * *");
  // A raw schedule is an administrator's tool: they set one through "Custom time…"; listeners only see that one is set.
  const custom = $derived(!times.includes(cron));
  const customOpen = $derived(administrator && (customChosen || custom));
  const cadence = $derived(
    custom && !administrator && scheduleCadence(cron).startsWith("Custom") ? "A custom time" : scheduleCadence(cron),
  );
  const removalForced = $derived(playlist.mirrorStaleEntries !== false);
  // Only a playlist stored in Jellyfin has a picture of its own to set.
  const coverOffered = $derived(playlist.mode !== "virtual" && playlist.targetProtocol === "jellyfin");

  function chooseTime(value: string) {
    customChosen = value === "custom";
    if (!customChosen && value !== cron) void changeSchedule({ cronExpression: value });
  }

  async function changeSchedule(
    changes: { enabled?: boolean; cronExpression?: string; timeZoneId?: string },
    undo = false,
  ) {
    if (saving) return;
    const previous = schedule;
    const next = {
      cronExpression: previous?.cronExpression ?? "0 4 * * *",
      timeZoneId: previous?.timeZoneId ?? Intl.DateTimeFormat().resolvedOptions().timeZone,
      enabled: previous?.enabled ?? true,
      ...changes,
    };
    saving = true;
    error = "";
    try {
      const saved = previous
        ? await playlistLinks.updateSchedule(previous, next)
        : await playlistLinks.createSchedule(playlist.id, { ...next, overlapPolicy: "skip", misfirePolicy: "runOnce" });
      onSchedule(saved, playlist.id);
      if (!previous) {
        try {
          const links = await playlistLinks.list();
          const current = links.playlistLinks.find(item => item.id === playlist.id);
          if (current) onPlaylist(current);
        } catch {
          error = "Sync settings saved. Refresh before changing other playlist settings.";
        }
      }
      toast.saved(
        `playlist-sync:${playlist.id}`,
        undo ? "Sync settings restored." : "Sync settings saved.",
        undo
          ? undefined
          : {
              label: "Undo",
              run: () =>
                changeSchedule(
                  previous
                    ? {
                        enabled: previous.enabled,
                        cronExpression: previous.cronExpression,
                        timeZoneId: previous.timeZoneId,
                      }
                    : { enabled: false },
                  true,
                ),
            },
      );
    } catch (cause) {
      error = cause instanceof Error ? cause.message : "Sync settings could not be saved. Try again.";
    } finally {
      saving = false;
    }
  }

  const kindNote = $derived(
    `${playlist.playlistKind === "feed" ? `Made for you by ${sourceName}` : playlist.playlistKind === "followed" ? "Made by someone else" : "Your playlist"}; ${
      (playlist.countsTowardLibrary ?? true)
        ? "its songs appear in Albums, Songs and Artists"
        : "it stays a playlist only"
    }`,
  );

  async function changeLibrary(countsTowardLibrary: boolean, undo = false) {
    if (saving) return;
    const previous = playlist;
    saving = true;
    error = "";
    try {
      const saved = await playlistLinks.setCountsTowardLibrary(previous.id, previous.revision, countsTowardLibrary);
      onPlaylist({ ...previous, ...saved });
      toast.saved(
        `playlist-library:${previous.id}`,
        undo
          ? "Library setting restored."
          : countsTowardLibrary
            ? "Songs from this playlist now show in your library."
            : "Songs from this playlist no longer fill your library.",
        undo ? undefined : { label: "Undo", run: () => changeLibrary(!countsTowardLibrary, true) },
      );
    } catch (cause) {
      error = cause instanceof Error ? cause.message : "The library setting could not be saved. Try again.";
    } finally {
      saving = false;
    }
  }

  async function changePlaylist(
    changes: Partial<Pick<PlaylistLink, "mirrorStaleEntries" | "trackRetention" | "syncArtwork">>,
    undo = false,
  ) {
    if (saving) return;
    const previous = playlist;
    saving = true;
    error = "";
    try {
      const saved = await playlistLinks.update(previous.id, {
        expectedRevision: previous.revision,
        mode: previous.mode,
        projectionMode: previous.projectionMode,
        materializationMode: previous.materializationMode,
        importMode: previous.importMode,
        trackRetention: previous.trackRetention,
        scheduleId: schedule?.id ?? previous.scheduleId,
        targetPlaylistId: previous.targetPlaylistId,
        targetCredentialReferenceId: previous.targetCredentialReferenceId,
        mirrorStaleEntries: previous.mirrorStaleEntries,
        preserveManualEntries: previous.preserveManualEntries,
        syncName: previous.syncName,
        syncDescription: previous.syncDescription,
        syncArtwork: previous.syncArtwork,
        ruleVersion: previous.ruleVersion,
        policyVersion: previous.policyVersion,
        ...changes,
      });
      onPlaylist({ ...previous, ...saved });
      toast.saved(
        `playlist-settings:${previous.id}`,
        undo ? "Playlist settings restored." : "Playlist settings saved.",
        undo
          ? undefined
          : {
              label: "Undo",
              run: () =>
                changePlaylist(
                  Object.fromEntries(Object.keys(changes).map(key => [key, previous[key as keyof typeof changes]])),
                  true,
                ),
            },
      );
    } catch (cause) {
      error = cause instanceof Error ? cause.message : "Playlist settings could not be saved. Try again.";
    } finally {
      saving = false;
    }
  }
</script>

<section class="sync-settings" aria-label="Sync settings" aria-busy={saving}>
  <h3 class="sec-label">Sync</h3>
  {#if playlist.importMode === "linked"}
    <div class="setting">
      <div><strong>Keep in sync</strong> <small>Follows changes in {sourceName}</small></div>
      <Switch
        aria-label="Keep in sync"
        bind:checked={() => schedule?.enabled ?? false, enabled => void changeSchedule({ enabled })}
        disabled={saving}
      />
    </div>
    <div class="setting">
      <div>
        <strong>When</strong>
        <small>{syncing ? cadence : "Turned off"}</small>
      </div>
      {#if syncing}<SelectField
          value={customOpen ? "custom" : cron}
          label="Sync time"
          disabled={saving}
          onchange={chooseTime}
          options={[
            { value: "0 4 * * *", label: "Daily at 4:00 AM" },
            { value: "0 3 * * *", label: "Daily at 3:00 AM" },
            { value: "0 * * * *", label: "Every hour" },
            { value: "0 3 * * 1", label: "Mondays at 3:00 AM" },
            ...(administrator
              ? [{ value: "custom", label: "Custom time…" }]
              : custom
                ? [{ value: cron, label: cadence }]
                : []),
          ]}
        />{/if}
    </div>
    {#if syncing && customOpen}<form
        class="sync-custom"
        aria-label="Custom time"
        onsubmit={event => {
          event.preventDefault();
          const fields = new FormData(event.currentTarget);
          void changeSchedule({ cronExpression: String(fields.get("cron")), timeZoneId: String(fields.get("zone")) });
        }}
      >
        <Field label="Cron schedule">
          {#snippet children({ id, describedby, invalid })}<Input
              {id}
              aria-describedby={describedby}
              {invalid}
              name="cron"
              value={cron}
              required
              spellcheck="false"
              onchange={event => void changeSchedule({ cronExpression: event.currentTarget.value })}
            />{/snippet}
        </Field>
        <Field label="Time zone">
          {#snippet children({ id, describedby, invalid })}<Input
              {id}
              aria-describedby={describedby}
              {invalid}
              name="zone"
              value={schedule?.timeZoneId ?? Intl.DateTimeFormat().resolvedOptions().timeZone}
              required
              spellcheck="false"
              onchange={event => void changeSchedule({ timeZoneId: event.currentTarget.value })}
            />{/snippet}
        </Field>
      </form>{/if}
    <div class="setting">
      <div><strong>Songs removed in {sourceName}</strong> <small>Also leave the {targetName} copy</small></div>
      {#if removalForced}<span
          class="locked"
          title={`A playlist kept in sync matches ${sourceName}, so songs removed there always leave the ${targetName} copy.`}
        >
          <LockKeyhole size={14} aria-hidden="true" />Always
        </span>{:else}<span class="locked" title={`Songs removed in ${sourceName} stay in the ${targetName} copy.`}>
          Never
        </span>{/if}
    </div>
  {:else}<p>Imported once. Later changes in {sourceName} are ignored.</p>{/if}
  <div class="setting">
    <div><strong>Show songs in my library</strong> <small>{kindNote}</small></div>
    <Switch
      aria-label="Show songs in my library"
      bind:checked={() => playlist.countsTowardLibrary ?? true, checked => void changeLibrary(checked)}
      disabled={saving}
    />
  </div>
  <div class="setting">
    <div>
      <strong>Keep downloaded copies</strong> <small>Save permanent copies of songs available to download</small>
    </div>
    <Switch
      aria-label="Keep downloaded copies"
      bind:checked={
        () => playlist.trackRetention === "keepAll",
        checked => void changePlaylist({ trackRetention: checked ? "keepAll" : "onDemand" })
      }
      disabled={saving}
    />
  </div>
  {#if coverOffered}<div class="setting">
      <div>
        <strong>Set the playlist's cover</strong>
        <small>
          {playlist.sourcePlaylistId === "liked-songs"
            ? `Puts the Liked Songs cover on the ${targetName} playlist at its next update`
            : `Puts ${sourceName}'s cover on the ${targetName} playlist at its next update`}
        </small>
      </div>
      <Switch
        aria-label="Set the playlist's cover"
        bind:checked={() => playlist.syncArtwork === true, checked => void changePlaylist({ syncArtwork: checked })}
        disabled={saving}
      />
    </div>{/if}
  {#if error}<Notice tone="error" urgent class="sync-error">{error}</Notice>{/if}
</section>

<style>
  .locked {
    display: inline-flex;
    align-items: center;
    gap: var(--space-2);
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
  }
  .sync-settings {
    display: grid;
    min-width: 0;
  }
  .setting {
    display: flex;
    align-items: center;
    justify-content: space-between;
    gap: var(--space-3);
    min-height: 64px;
    padding-block: var(--space-3);
    border-bottom: 1px solid var(--color-edge);
  }
  .setting > div {
    min-width: 0;
  }
  .setting strong {
    font-size: var(--text-sm);
  }
  .setting small {
    display: block;
    margin-top: var(--space-1);
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
  }
  .setting :global(.select-root) {
    max-width: 55%;
  }
  .setting :global(.select-trigger) {
    font-size: var(--text-xs);
    padding-inline: var(--space-2);
  }
  .sync-settings :global(.sync-error) {
    margin-top: var(--space-3);
  }
  .sync-custom {
    display: grid;
    gap: var(--space-3);
    padding-block: var(--space-3);
    border-bottom: 1px solid var(--color-edge);
  }
  p {
    font-size: var(--text-sm);
    color: var(--color-ink-muted);
  }
</style>
