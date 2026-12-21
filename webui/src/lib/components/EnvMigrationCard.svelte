<script lang="ts">
  import { countLabel } from "$lib/count-label";
  import ServiceAccessRestore from "$lib/components/ServiceAccessRestore.svelte";
  import { waitForRestart } from "$lib/restart";
  import { humanize } from "$lib/sources";
  import { toast } from "$lib/toasts";
  import { onMount } from "svelte";
  import { settings, type EnvMigrationPreview, type EnvMigrationResult } from "$lib/api";
  import { importAccounts, importGroups, playlistGroups } from "$lib/env-migration";
  import { Badge } from "$lib/components/ui/badge";
  import { Button } from "$lib/components/ui/button";
  import FilePicker from "$lib/components/FilePicker.svelte";
  import AdvancedFold from "$lib/components/patterns/AdvancedFold.svelte";
  import Notice from "$lib/components/patterns/Notice.svelte";
  import PageHeader from "$lib/components/patterns/PageHeader.svelte";

  let status = $state<Awaited<ReturnType<typeof settings.migrationStatus>> | null>(null);
  let preview = $state<EnvMigrationPreview | null>(null);
  let file = $state<File | null>(null);
  let action = $state("");
  let feedback = $state("");
  let failed = $state(false);
  let result = $state<EnvMigrationResult | null>(null);

  const groups = $derived(preview ? importGroups(preview.items, preview.playlistHandoffs ?? []) : null);
  // The connection is something the import brings in only when it saves it or stores its key; already saved, it stays.
  const connectionImported = $derived(
    Boolean(preview?.backend?.savesConnection || preview?.backend?.serviceAccessAction === "verify_then_encrypt"),
  );
  const playlists = $derived(preview ? playlistGroups(preview.playlistHandoffs ?? []) : null);
  const accounts = $derived(preview ? importAccounts(preview) : []);
  const needsCount = $derived((groups?.needs.length ?? 0) + (playlists?.needs.length ?? 0));
  // Playlists that will sync: the server's own per-playlist results when it sends them, else the plain count.
  // After the restart, or on a later visit, the last import's result comes back with the status.
  const earlier = $derived(!result && !preview && status?.completed ? (status.lastResult ?? null) : null);
  const shown = $derived(result ?? earlier);
  const syncing = $derived(
    shown?.playlistResults
      ? shown.playlistResults.filter(item => item.enabled && item.outcome === "linked").length
      : (shown?.playlistLinksCreated ?? 0),
  );
  const importedOn = $derived(earlier ? dayLabel(earlier.appliedAt) : "");
  // A later import (an administrator's, on Subsonic) shows in full; each account keeps its latest result from any import,
  // and the imports before it stay listed in counts, so what the first start brought over is not lost from view.
  const shownChecks = $derived(
    earlier ? (status?.accountChecks ?? earlier.accountChecks ?? []) : (shown?.accountChecks ?? []),
  );
  const earlierImports = $derived(earlier ? (status?.earlierImports ?? []) : []);

  function dayLabel(value: string) {
    return new Date(value).toLocaleDateString(undefined, { day: "numeric", month: "long" });
  }

  function earlierImportLabel(item: {
    settingsImported: number;
    providerAccountsCreated: number;
    playlistLinksCreated: number;
  }) {
    const parts = [
      item.settingsImported ? countLabel(item.settingsImported, "setting") : "",
      item.providerAccountsCreated ? countLabel(item.providerAccountsCreated, "account") : "",
      item.playlistLinksCreated ? countLabel(item.playlistLinksCreated, "playlist") : "",
    ].filter(Boolean);
    return parts.length ? parts.join(", ") : "Nothing new";
  }

  // What an automatic Subsonic upgrade held back for an administrator, in words.
  function waitingLabel(part: { part: string; count: number }) {
    if (part.part === "personal_accounts") return countLabel(part.count, "personal account");
    if (part.part === "playlists") return countLabel(part.count, "playlist");
    if (part.part === "kept_files") return countLabel(part.count, "kept or downloaded song");
    return countLabel(part.count, "item");
  }

  async function loadStatus() {
    try {
      status = await settings.migrationStatus();
    } catch (cause) {
      failed = true;
      feedback =
        cause instanceof Error
          ? cause.message
          : "Allstarr could not check for old settings. Reload the page and try again.";
    }
  }

  async function inspect(mounted = false) {
    if ((!mounted && !file) || action) return;
    action = mounted ? "preview-mounted" : "preview";
    feedback = "";
    failed = false;
    result = null;
    try {
      preview = mounted ? await settings.previewMountedMigration() : await settings.previewMigration(file!);
    } catch (cause) {
      failed = true;
      feedback =
        cause instanceof Error ? cause.message : "The old settings could not be read. Check the file and try again.";
    } finally {
      action = "";
    }
  }

  async function apply() {
    if (!preview || !preview.canApply || action) return;
    action = "apply";
    feedback = "";
    failed = false;
    try {
      const applied = await settings.applyMigration(preview);
      result = applied;
      toast.success(
        applied.alreadyApplied
          ? "These settings were already imported. Nothing changed."
          : "Your old settings are imported.",
      );
      preview = null;
      file = null;
      if (applied.requiresRestart) {
        feedback = "Allstarr is restarting to use the imported media-server connection. This page reloads by itself.";
        await waitForRestart();
        window.location.reload();
        return;
      }
      await loadStatus();
    } catch (cause) {
      failed = true;
      feedback =
        cause instanceof Error
          ? cause.message
          : "The import did not finish, and nothing was saved. Show the preview again and retry.";
    } finally {
      action = "";
    }
  }

  async function reset() {
    if (!preview || action) return;
    action = "reset";
    failed = false;
    try {
      await settings.resetMigration(preview.previewToken);
      preview = null;
      file = null;
      toast.info("Nothing was imported.");
    } catch (cause) {
      failed = true;
      feedback = cause instanceof Error ? cause.message : "The preview could not be closed. Reload the page.";
    } finally {
      action = "";
    }
  }
  onMount(() => void loadStatus());
</script>

<ServiceAccessRestore />
<article class="settings-card maintenance-card env-migration-card">
  <PageHeader
    level={3}
    title={status?.completed || result ? "Your Allstarr 2 setup" : "Bring your Allstarr 2 setup over"}
    description={status?.completed || result
      ? "What came over from version 2 and what still needs you is listed below. Your old files were not changed."
      : "Allstarr reads your old settings and shows what it would do with them. Nothing changes until you press Import, and your old files are never changed."}
  >
    {#snippet actions()}<Badge state={status?.completed ? "healthy" : "suggested"}>
        {status?.completed ? "Imported" : "Optional"}
      </Badge>{/snippet}
  </PageHeader>

  {#if !preview && status?.waitingForAdministrator?.length}
    <!-- A Subsonic server can't say who its administrator is, so an automatic upgrade brings over only what is shared;
         what belongs to one person waits here for whoever signs in as administrator. -->
    <section class="migration-notes waiting-for-you" aria-labelledby="migration-waiting">
      <h4 id="migration-waiting">Waiting for you</h4>
      <p>
        These were left for an administrator, because a Subsonic server can't tell Allstarr who that is. Importing them
        makes them yours.
      </p>
      <ul class="migration-items">
        {#each status.waitingForAdministrator as part (part.part)}<li>
            <span>{waitingLabel(part)}</span>{#if part.items?.length}<small>
                {part.items.map(humanize).join(", ")}
              </small>{/if}
          </li>{/each}
      </ul>
      <footer>
        <Button disabled={Boolean(action)} onclick={() => void inspect(true)}>
          {action === "preview-mounted" ? "Reading…" : "Import them now"}
        </Button>
      </footer>
    </section>
  {/if}
  {#if preview && groups && playlists}
    <div class="migration-notes">
      <p class="migration-lead" role="status">
        {preview.nothingMissing
          ? "These settings were already imported, and nothing is missing."
          : needsCount
            ? `Ready to import. ${countLabel(needsCount, "thing needs", "things need")} you afterwards.`
            : "Ready to import. Nothing here needs you."} Nothing has been changed yet.
      </p>
      {#each preview.notices ?? [] as notice}<p class="credential-safety">{notice}</p>{/each}
      {#if preview.sourceNotice}<p class="credential-safety">{preview.sourceNotice}</p>{/if}
      {#each preview.conflicts as item}<Notice tone="error">{item}</Notice>{/each}

      <section aria-labelledby="migration-import">
        <h4 id="migration-import">Will be imported</h4>
        <ul class="migration-items">
          {#if preview.backend && connectionImported}<li>
              <span>Your {humanize(preview.backend.backend)} connection</span><small>
                {preview.backend.savesConnection
                  ? "Saved, so Allstarr keeps using the same media server."
                  : "Already saved. It stays as it is."}{preview.backend.serviceAccessAction === "verify_then_encrypt"
                  ? " The media-server key from your old settings is checked and then stored encrypted."
                  : ""}
              </small>
            </li>{/if}
          {#each accounts as account}<li>
              <span>{humanize(account)} account</span><small>
                The saved sign-in is tested. The account is switched on only if it still works.
              </small>
            </li>{/each}
          {#if playlists.ready.length}<li>
              <span>{countLabel(playlists.ready.length, "playlist")}</span><small>
                {playlists.ready.map(item => item.name).join(", ")}. Each one syncs into the playlist you already have.
                The first sync starts about 15 minutes after the import.
              </small>
            </li>{/if}
          {#if groups.imported.length}<li>
              <span>{countLabel(groups.imported.length, "setting")}</span><small>
                Quality, filters, cache times and similar choices.
              </small>
              <AdvancedFold placement="flush" label="Show the settings">
                <ul class="migration-keys">
                  {#each groups.imported as item}<li>
                      <code>{item.key}</code>{item.valuePreview ? ` · ${item.valuePreview}` : ""}
                    </li>{/each}
                </ul>
              </AdvancedFold>
            </li>{/if}
          {#if preview.media}<li>
              <span>
                {preview.media.files
                  ? `${preview.media.moreThanOnePass ? "More than " : ""}${countLabel(preview.media.files, "kept or downloaded song")}`
                  : "No kept or downloaded songs found"}
              </span><small>
                {[
                  preview.media.files
                    ? "They stay where they are. Allstarr records them so they keep playing."
                    : "Nothing to bring over from the old kept and downloads folders.",
                  ...preview.media.notices,
                ].join(" ")}
              </small>
              {#if preview.media.problems?.length}<AdvancedFold
                  placement="flush"
                  label={`${countLabel(
                    preview.media.problemCount ?? preview.media.problems.length,
                    "file or folder",
                    "files or folders",
                  )} could not be read`}
                >
                  <ul class="migration-keys">
                    {#each preview.media.problems as problem}<li>
                        <code>{problem.mount}/{problem.path}</code> · {problem.reason}
                      </li>{/each}
                  </ul>
                </AdvancedFold>{/if}
            </li>{/if}
        </ul>
      </section>

      {#if needsCount}
        <section aria-labelledby="migration-needs">
          <h4 id="migration-needs">Needs you after the import</h4>
          <ul class="migration-items">
            {#each playlists.needs as item}<li>
                <span>Playlist “{item.name}”</span><small>{item.reason}</small>
              </li>{/each}
            {#each groups.needs as item}<li>
                <span>{item.reason}</span><small>
                  <code>{item.key}</code>{!item.sensitive && item.valuePreview ? ` · ${item.valuePreview}` : ""}
                </small>
              </li>{/each}
          </ul>
        </section>
      {/if}

      {#if groups.kept.length || groups.unused.length || groups.empty || playlists?.linked.length || (preview.backend && !connectionImported)}
        <section aria-labelledby="migration-rest">
          <h4 id="migration-rest">Not imported</h4>
          <ul class="migration-items">
            {#if preview.backend && !connectionImported}<li>
                <span>Your {humanize(preview.backend.backend)} connection</span><small>
                  Already saved. It stays as it is.
                </small>
              </li>{/if}
            {#if groups.kept.length}<li>
                <span>
                  {countLabel(groups.kept.length, "setting stays where it is", "settings stay where they are")}
                </span><small>
                  Network and folder settings stay in your compose file, and values already saved in Allstarr are kept.
                </small>
                <AdvancedFold placement="flush" label="Show them">
                  <ul class="migration-keys">
                    {#each groups.kept as item}<li>
                        <code>{item.key}</code>{!item.sensitive && item.valuePreview ? ` · ${item.valuePreview}` : ""}
                      </li>{/each}
                  </ul>
                </AdvancedFold>
              </li>{/if}
            {#if groups.unused.length}<li>
                <span>{countLabel(groups.unused.length, "setting is", "settings are")} no longer used</span><small>
                  Version 3 does not need them. You can leave them in the old file.
                </small>
                <AdvancedFold placement="flush" label="Show them">
                  <ul class="migration-keys">
                    {#each groups.unused as item}<li><code>{item.key}</code></li>{/each}
                  </ul>
                </AdvancedFold>
              </li>{/if}
            {#if groups.empty}<li>
                <span>{countLabel(groups.empty, "setting was", "settings were")} empty</span><small>
                  Nothing to bring over.
                </small>
              </li>{/if}
            {#if playlists?.linked.length}<li>
                <span>{countLabel(playlists.linked.length, "playlist is", "playlists are")} already linked</span><small>
                  {playlists.linked.map(item => item.name).join(", ")}. Nothing changes for {playlists.linked.length ===
                  1
                    ? "it"
                    : "them"}.
                </small>
              </li>{/if}
          </ul>
        </section>
      {/if}

      {#if preview.warnings.length}
        <AdvancedFold placement="flush" label={`${countLabel(preview.warnings.length, "note")} about your file`}>
          <ul class="migration-keys">
            {#each preview.warnings as item}<li><span>{item}</span></li>{/each}
          </ul>
        </AdvancedFold>
      {/if}
      {#if !preview.canApply}<Notice tone="error">
          This file cannot be imported as it is. Fix the problem shown above, then show the preview again.
        </Notice>{/if}
    </div>
    <footer>
      <Button variant="secondary" disabled={Boolean(action)} onclick={() => void reset()}>
        {action === "reset" ? "Closing…" : "Cancel"}
      </Button>
      <Button disabled={!preview.canApply || Boolean(action)} onclick={() => void apply()}>
        {action === "apply" ? "Importing…" : "Import"}
      </Button>
    </footer>
  {:else}
    {#if shown}
      <section class="migration-notes" aria-labelledby="migration-result">
        <h4 id="migration-result">What was imported{importedOn ? ` on ${importedOn}` : ""}</h4>
        <ul class="migration-items">
          {#if earlier && earlier.settingsImported}<li>
              <span>{countLabel(earlier.settingsImported, "setting")}</span><small>
                Change them in Settings from now on.
              </small>
            </li>{/if}
          {#each shownChecks as check}<li>
              <span>{humanize(check.providerId)}: {check.enabled ? "switched on" : "left off"}</span><small>
                {check.reason}
              </small>
            </li>{/each}
          {#if syncing}<li>
              <span>{countLabel(syncing, "playlist")}</span><small>
                {earlier
                  ? "Linked, each with its schedule. See them in Library → Playlists."
                  : "The first sync starts in about 15 minutes. Until then each playlist shows only the songs already in it."}
              </small>
            </li>{/if}
          {#each (shown.playlistResults ?? []).filter(item => !item.enabled && item.reason && item.outcome !== "conflict_existing") as item}<li>
              <span>Playlist “{item.name}”: {item.outcome === "linked_paused" ? "paused" : "not imported"}</span><small>
                {item.reason}
              </small>
            </li>{/each}
          {#if result && (result.mediaFilesQueued || result.mediaMoreThanOnePass || result.mediaResumed)}<li>
              <span>
                {result.mediaFilesQueued && !result.mediaMoreThanOnePass
                  ? countLabel(result.mediaFilesQueued, "kept or downloaded song")
                  : "Your kept and downloaded songs"}
              </span><small>Being recorded now. <a href="#/activity">Follow it in Activity</a>.</small>
            </li>{/if}
          {#each earlierImports as item}<li>
              <span>Earlier, on {dayLabel(item.appliedAt)}: {earlierImportLabel(item)}</span><small>
                {item.automatic ? "Imported by itself when version 3 first started." : "Imported from the dashboard."}
              </small>
            </li>{/each}
          {#if earlier && (earlier.mediaFilesQueued || earlier.mediaMoreThanOnePass)}<li>
              <span>
                {earlier.mediaFilesQueued && !earlier.mediaMoreThanOnePass
                  ? countLabel(earlier.mediaFilesQueued, "kept or downloaded song")
                  : "Your kept and downloaded songs"}
              </span><small>
                Recorded where {earlier.mediaFilesQueued === 1 && !earlier.mediaMoreThanOnePass ? "it is" : "they are"}. {(
                  earlier.mediaNotices ?? []
                ).join(" ")}
              </small>
            </li>{/if}
        </ul>
      </section>
    {/if}
    {#if status?.sourcePresent && !result}
      <div class="settings-row">
        <div>
          <strong>{status.completed ? "Your old settings were imported" : "Your old settings were found"}</strong>
          <small>
            {status.completed
              ? "You can look at them again. Importing again adds only what is still missing."
              : status.source === "environment"
                ? "No .env file is mounted, so they were read from the container's settings. See what Allstarr would bring over before anything is imported."
                : "See what Allstarr would bring over before anything is imported."}
          </small>
        </div>
        <Button
          variant={status.completed ? "secondary" : "default"}
          disabled={Boolean(action)}
          onclick={() => void inspect(true)}
        >
          {action === "preview-mounted"
            ? "Reading…"
            : status.completed
              ? "Look for anything missed"
              : "Show what will be imported"}
        </Button>
      </div>
    {/if}
    {#if !result}<form
        onsubmit={event => {
          event.preventDefault();
          void inspect();
        }}
      >
        <div class="settings-row">
          <div>
            <strong>{status?.sourcePresent ? "Or use another file" : "Choose your old .env file"}</strong>
            <small>The .env file from your Allstarr 2 folder. It is read once and not stored.</small>
          </div>
          <FilePicker
            label="Old .env file"
            onselect={files => {
              file = files[0] ?? null;
            }}
          />
        </div>
        {#if file}<footer>
            <Button variant="secondary" type="submit" disabled={Boolean(action)}>
              {action === "preview" ? "Reading…" : "Show what will be imported"}
            </Button>
          </footer>{/if}
      </form>{/if}
  {/if}

  {#if feedback && failed}<div class="migration-feedback"><Notice tone="error" urgent>{feedback}</Notice></div>
  {:else if feedback}<p class="migration-feedback" role="status">{feedback}</p>{/if}
</article>
