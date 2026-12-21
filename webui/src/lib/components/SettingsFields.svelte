<script lang="ts">
  import { Lock } from "@lucide/svelte";
  import type { Snippet } from "svelte";
  import { settings, type ConfigField, type ConfigSection, type PlaybackStart } from "$lib/api";
  import {
    settingHelp,
    settingNames,
    settingRestartNote,
    settingValue,
    splitLibraryIds,
    joinLibraryIds,
  } from "$lib/settings-fields";
  import { fieldValue, playbackStartOptions } from "$lib/settings";
  import { rememberRestartUndo } from "$lib/settings-restart";
  import { toast } from "$lib/toasts";
  import { waitForRestart, savedBeforeRestart } from "$lib/restart";
  import { onDestroy, onMount, tick } from "svelte";
  import { Checkbox } from "$lib/components/ui/checkbox";
  import { Switch } from "$lib/components/ui/switch";
  import { Button } from "$lib/components/ui/button";
  import ConfirmDialog from "$lib/components/ConfirmDialog.svelte";
  import FilterSegments from "$lib/components/patterns/FilterSegments.svelte";
  import SelectField from "$lib/components/SelectField.svelte";
  import ThreeDetentSwitch from "$lib/components/ThreeDetentSwitch.svelte";
  import AudioQualityField from "$lib/components/AudioQualityField.svelte";
  import AdvancedFold from "$lib/components/patterns/AdvancedFold.svelte";
  import SavedMark from "$lib/components/patterns/SavedMark.svelte";
  import InlineLoading from "$lib/components/patterns/InlineLoading.svelte";
  import Notice from "$lib/components/patterns/Notice.svelte";
  import PageHeader from "$lib/components/patterns/PageHeader.svelte";
  import { Input } from "$lib/components/ui/input";

  // sourceQuality replaces the per-service quality fold, for pages that show it another way.
  let {
    section,
    config,
    footer,
    sourceQuality,
    embedded = false,
    scope = "everyone",
    onChanged = () => {},
  }: {
    section: ConfigSection;
    config: Record<string, unknown>;
    footer?: Snippet;
    sourceQuality?: Snippet<[readonly string[]]>;
    embedded?: boolean;
    // Server-only pages carry their scope in the page heading, so their cards have no tag of their own.
    scope?: "everyone" | null;
    onChanged?: () => void | Promise<void>;
  } = $props();
  let edits = $state<Record<string, { value: string; base: string }>>({});
  let solverTesting = $state(false);
  let libraries = $state<{ id: string; name: string }[] | null>(null);
  let libraryError = $state("");
  let librariesLoading = $state(false);
  let drafts = $state<Record<string, string>>({}),
    saved = $state<Record<string, boolean>>({});
  let busy = $state(false),
    error = $state(""),
    restartOpen = $state(false);
  // API keys stay behind a button until someone means to change one.
  let keyOpen = $state<Record<string, boolean>>({});
  let requestedQualities = $state<readonly string[]>([]);
  let pending = $state<{ field: ConfigField; value: string; previous: string; removing?: boolean } | null>(null);
  // A checklist that restarts Allstarr collects its changes first, then applies them with one restart.
  let staged = $state<Record<string, string>>({});
  const abort = new AbortController();
  const id = $props.id();
  let qualityTimer: ReturnType<typeof setTimeout>;
  async function qualityChanged(field: ConfigField) {
    await tick();
    clearTimeout(qualityTimer);
    qualityTimer = setTimeout(() => {
      const next = document
        .getElementById(`${id}-${field.key}-quality`)
        ?.querySelector<HTMLInputElement>('input[type="hidden"]')?.value;
      if (next) change(field, next);
    }, 350);
  }
  const names = settingNames;
  const sectionDescriptions: Record<string, string> = {
    "song-links": "Find links to the same song across your enabled services.",
    cloudflare: "Only for sources that sit behind Cloudflare checks.",
    "playback-defaults": "Listeners can choose their own, within these limits.",
    libraries: "Each listener still sees only the libraries your media server allows them.",
    more: "Settings that don't have their own page yet.",
  };
  const label = (field: ConfigField) => names[field.key] ?? field.label;
  const locked = (field: ConfigField) => field.readOnly || field.ownership === "deployment";
  const toggle = (field: ConfigField) => ["toggle", "boolean"].includes(field.type);
  // How wide the row's control is; the shared settings-row rule in app.css lays the row out from it.
  const controlSize = (field: ConfigField): "compact" | "wide" | "block" =>
    field.type === "audio-quality" || (field.key === "BACKEND_MUSIC_LIBRARY_IDS" && libraries !== null)
      ? "block"
      : field.key === "PLAYBACK_START_PREFERENCE" || field.key === "DOWNLOAD_MODE"
        ? "wide"
        : "compact";
  const original = (field: ConfigField) => settingValue(config, field);
  const value = (field: ConfigField) => drafts[field.key] ?? original(field);
  const help = settingHelp;
  const displayValue = (field: ConfigField) => edits[field.key]?.value ?? value(field);
  const externallyChanged = $derived(
    section.fields.some(field => edits[field.key] && edits[field.key].base !== original(field)),
  );
  function edit(field: ConfigField, next: string) {
    edits[field.key] = { value: next, base: edits[field.key]?.base ?? original(field) };
    saved[field.key] = false;
  }
  const options: Record<string, Record<string, string>> = {
    DOWNLOAD_MODE: { Track: "Just the song", Album: "Whole album" },
    EXPLICIT_FILTER: { All: "Show everything", ExplicitOnly: "Hide clean/edited versions", CleanOnly: "Clean only" },
    STORAGE_MODE: { Cache: "Cache played songs", Permanent: "Do not cache playback" },
  };
  const optionLabel = (field: ConfigField, next: string) => options[field.key]?.[next] ?? next;

  $effect(() => {
    if (!restartOpen && pending && !busy) {
      delete drafts[pending.field.key];
      pending = null;
    }
  });

  function change(field: ConfigField, next: string, force = false) {
    if (busy || locked(field)) return;
    if (externallyChanged) {
      toast.info("This setting changed elsewhere. Reload the saved values before changing it.");
      return;
    }
    delete edits[field.key];
    if (!force && next === value(field)) return;
    const previous = value(field);
    drafts[field.key] = next;
    saved[field.key] = false;
    if (field.requiresRestart || (field.sensitive && force)) {
      pending = { field, value: next, previous, removing: field.sensitive && force };
      restartOpen = true;
    } else void persist(field, next, previous);
  }

  // The mark shows for a moment after each save, then fades away.
  const savedTimers = new Map<string, ReturnType<typeof setTimeout>>();
  function markSaved(key: string) {
    saved[key] = true;
    clearTimeout(savedTimers.get(key));
    savedTimers.set(
      key,
      setTimeout(() => {
        saved[key] = false;
        savedTimers.delete(key);
      }, 2400),
    );
  }
  onDestroy(() => savedTimers.forEach(timer => clearTimeout(timer)));

  async function persist(field: ConfigField, next: string, previous: string) {
    if (busy) return;
    busy = true;
    error = "";
    try {
      delete staged[field.key];
      let restarting = false;
      try {
        restarting = (await settings.save({ [field.key]: next })).requiresRestart === true;
      } catch (cause) {
        if (field.requiresRestart && savedBeforeRestart(cause)) restarting = true;
        else throw cause;
      }
      pending = null;
      restartOpen = false;
      markSaved(field.key);
      if (restarting) {
        if (!field.sensitive)
          rememberRestartUndo({ kind: "config", key: field.key, value: previous, label: label(field) });
        toast.info("Saved. Allstarr is restarting…");
        await waitForRestart(abort.signal);
        window.location.reload();
        return;
      }
      toast.saved(
        `settings:${section.id}`,
        `Saved · ${label(field)}`,
        field.sensitive ? undefined : { label: "Undo", run: () => change(field, previous) },
      );
      await onChanged();
      delete drafts[field.key];
    } catch (cause) {
      if (!saved[field.key]) drafts[field.key] = previous;
      error = cause instanceof Error ? cause.message : "This setting could not be saved. Try again.";
      toast.error(error);
    } finally {
      busy = false;
    }
  }

  async function testSolver() {
    const field = section.fields.find(item => item.key === "CHALLENGE_SOLVER_URL");
    if (!field || solverTesting) return;
    solverTesting = true;
    try {
      const result = await settings.testChallengeSolver(displayValue(field));
      (result.ok ? toast.success : toast.error)(result.message);
    } catch (cause) {
      toast.error(cause instanceof Error ? cause.message : "The solver could not be reached.");
    } finally {
      solverTesting = false;
    }
  }
  onMount(() => {
    if (!section.fields.some(field => field.key === "BACKEND_MUSIC_LIBRARY_IDS" && !locked(field))) return;
    librariesLoading = true;
    void settings
      .musicLibraries()
      .then(items => {
        libraries = items;
      })
      .catch(cause => {
        libraryError = cause instanceof Error ? cause.message : "Music libraries could not be loaded.";
      })
      .finally(() => {
        librariesLoading = false;
      });
  });
  // What the checklist shows: the choices waiting to be applied, or the saved ones.
  const chosen = (field: ConfigField) => staged[field.key] ?? value(field);
  const sameChoices = (left: string, right: string) =>
    splitLibraryIds(left).sort().join(",") === splitLibraryIds(right).sort().join(",");
  const stagedChange = (field: ConfigField) =>
    staged[field.key] !== undefined && !sameChoices(staged[field.key], value(field));
  function choose(field: ConfigField, next: string) {
    if (busy || locked(field)) return;
    if (!field.requiresRestart) return change(field, next);
    if (externallyChanged) {
      toast.info("This setting changed elsewhere. Reload the saved values before changing it.");
      return;
    }
    staged[field.key] = next;
  }
  function selectLibrary(field: ConfigField, libraryId: string, checked: boolean) {
    const selected = splitLibraryIds(chosen(field));
    choose(field, joinLibraryIds(checked ? [...selected, libraryId] : selected.filter(item => item !== libraryId)));
  }
  function applyStaged(field: ConfigField) {
    const next = staged[field.key];
    if (next === undefined || busy) return;
    if (!stagedChange(field)) {
      delete staged[field.key];
      return;
    }
    const previous = value(field);
    drafts[field.key] = next;
    void persist(field, next, previous).then(() => {
      if (error) staged[field.key] = next;
    });
  }
  onDestroy(() => {
    abort.abort();
    clearTimeout(qualityTimer);
  });
</script>

<svelte:element
  this={embedded ? "div" : "form"}
  role={embedded ? "group" : undefined}
  class="settings-card settings-disclosure"
  aria-label={`${section.label} settings`}
  onsubmit={(event: SubmitEvent) => event.preventDefault()}
>
  <PageHeader level={3} title={section.label} description={sectionDescriptions[section.id]}>
    {#snippet status()}{#if !embedded && scope}<span class="scope-tag" data-scope="everyone">
          Everyone
        </span>{/if}{/snippet}
  </PageHeader>
  {#if externallyChanged}<div class="card-notice">
      <Notice tone="warn" title="Someone else changed these settings.">
        Your unsaved edits are kept.
        {#snippet action()}<Button
            variant="outline"
            type="button"
            onclick={() => {
              edits = {};
              drafts = {};
              staged = {};
              error = "";
            }}
          >
            Reload server values
          </Button>{/snippet}
      </Notice>
    </div>{/if}
  <div class="settings-fields">
    {#each section.fields as field (field.key)}
      {@const hint =
        help[field.key] ||
        (field.helpText && !field.helpText.startsWith("Saved in the data folder") ? field.helpText : "")}
      <div class="setting-field settings-row" data-setting={field.key} data-control={controlSize(field)}>
        <div class:sr-only={field.type === "audio-quality"}>
          <label for={`${id}-${field.key}`}><strong>{label(field)}</strong></label>
          {#if !locked(field) && (hint || field.requiresRestart)}<small>
              {hint}{#if field.requiresRestart}<span class="restart-note">{settingRestartNote(hint)}</span>{/if}
            </small>{/if}
          <SavedMark show={saved[field.key] === true} />
        </div>
        {#if locked(field)}
          <div class="locked-setting">
            <output>
              {toggle(field)
                ? value(field) === "true"
                  ? "On"
                  : "Off"
                : field.sensitive
                  ? fieldValue(config, field)
                    ? "Key saved"
                    : "Not set"
                  : optionLabel(field, value(field)) || "Not set"}
            </output><small><Lock size={12} aria-hidden="true" />Set in your deployment</small>
          </div>
        {:else if ["ODESLI_API_KEY", "MUSICLINK_API_KEY", "SONGPORT_API_KEY"].includes(field.key) && !keyOpen[field.key]}
          <Button variant="outline" disabled={busy} onclick={() => (keyOpen[field.key] = true)}>
            {fieldValue(config, field) ? "Change key…" : "Add key…"}
          </Button>
        {:else if field.key === "BACKEND_MUSIC_LIBRARY_IDS" && libraries !== null}
          <fieldset
            id={`${id}-${field.key}`}
            class="library-choices quality-control"
            aria-label={label(field)}
            disabled={busy}
          >
            <label>
              <Checkbox
                aria-label="All libraries"
                checked={!splitLibraryIds(chosen(field)).length}
                onCheckedChange={checked =>
                  choose(field, checked ? "" : joinLibraryIds(libraries?.map(item => item.id) ?? []))}
              /><span>All libraries</span>
            </label>
            {#each libraries as library (library.id)}
              <label>
                <Checkbox
                  aria-label={library.name}
                  checked={splitLibraryIds(chosen(field)).includes(library.id)}
                  onCheckedChange={checked => selectLibrary(field, library.id, checked)}
                /><span>{library.name}</span>
              </label>
            {/each}
            {#each splitLibraryIds(chosen(field)).filter(selected => !libraries?.some(item => item.id === selected)) as missingId (missingId)}
              <label>
                <Checkbox
                  aria-label={`Unavailable library (${missingId})`}
                  checked
                  onCheckedChange={checked => selectLibrary(field, missingId, checked)}
                /><span>Unavailable library ({missingId})</span>
              </label>
            {/each}
            {#if !libraries.length}<small>No music libraries are available to this account.</small>{/if}
            {#if stagedChange(field)}<div class="staged-actions" role="status">
                <small>Not applied yet. Music that is playing pauses briefly while Allstarr restarts.</small>
                <div>
                  <Button variant="text" type="button" disabled={busy} onclick={() => delete staged[field.key]}>
                    Cancel
                  </Button><Button type="button" disabled={busy} onclick={() => applyStaged(field)}>
                    {busy ? "Applying…" : "Apply and restart"}
                  </Button>
                </div>
              </div>{/if}
          </fieldset>
        {:else if field.key === "BACKEND_MUSIC_LIBRARY_IDS" && librariesLoading}
          <InlineLoading label="Loading music libraries" />
        {:else if field.type === "audio-quality"}
          <fieldset disabled={busy} id={`${id}-${field.key}-quality`} class="quality-control">
            <AudioQualityField
              name={field.key}
              value={value(field)}
              showDetails={false}
              bind:requestedQualities
              onchange={() => void qualityChanged(field)}
            />
          </fieldset>
        {:else if field.key === "MATCHING_LOCAL_PREFERENCE_PERCENT"}
          <span class="settings-toggle">
            <Switch
              aria-label={label(field)}
              checked={Number(value(field)) > 0}
              disabled={busy}
              onchange={event => change(field, event.currentTarget.checked ? "7" : "0")}
            />
          </span>
        {:else if field.key === "PLAYBACK_START_PREFERENCE"}
          <ThreeDetentSwitch
            name={field.key}
            label={label(field)}
            value={(value(field) || "Balanced") as PlaybackStart}
            options={playbackStartOptions}
            disabled={busy}
            onchange={next => change(field, next)}
          />
        {:else if field.key === "STORAGE_MODE"}
          <span class="settings-toggle">
            <Switch
              aria-label={label(field)}
              checked={value(field) === "Cache"}
              disabled={busy}
              onchange={event => change(field, event.currentTarget.checked ? "Cache" : "Permanent")}
            />
          </span>
        {:else if toggle(field)}
          <span class="settings-toggle">
            <Switch
              id={`${id}-${field.key}`}
              aria-label={label(field)}
              checked={value(field) === "true"}
              disabled={busy}
              onchange={event => change(field, String(event.currentTarget.checked))}
            />
          </span>
        {:else if field.key === "DOWNLOAD_MODE"}
          <fieldset class="quality-control" disabled={busy}>
            <FilterSegments
              label={label(field)}
              value={value(field)}
              options={(field.options ?? []).map(next => ({ id: next, label: optionLabel(field, next) }))}
              onchange={next => change(field, next)}
            />
          </fieldset>
        {:else if field.type === "select"}
          <SelectField
            name={field.key}
            label={label(field)}
            value={value(field)}
            options={(field.options ?? []).map(next => ({ value: next, label: optionLabel(field, next) }))}
            disabled={busy}
            onchange={next => change(field, next)}
          />
        {:else}
          <div class:library-fallback={field.key === "BACKEND_MUSIC_LIBRARY_IDS"}>
            {#if field.key === "BACKEND_MUSIC_LIBRARY_IDS" && libraryError}<small role="status">
                {libraryError}
              </small><small>Enter library IDs separated by commas. Leave empty for all libraries.</small>{/if}
            <div class="setting-input">
              <Input
                id={`${id}-${field.key}`}
                name={field.key}
                aria-label={label(field)}
                type={field.sensitive ? "password" : field.type === "number" ? "number" : "text"}
                value={displayValue(field)}
                min={field.min ?? undefined}
                max={field.max ?? undefined}
                required={field.required}
                placeholder={field.sensitive
                  ? "Leave unchanged to keep the saved key"
                  : (field.placeholder ?? undefined)}
                autocomplete={field.sensitive ? "new-password" : undefined}
                disabled={busy}
                oninput={event => edit(field, event.currentTarget.value)}
                onchange={event => {
                  if (event.currentTarget.reportValidity()) change(field, event.currentTarget.value);
                }}
              />
              {#if field.sensitive && fieldValue(config, field)}<Button
                  variant="text"
                  class="settings-danger"
                  type="button"
                  disabled={busy}
                  onclick={() => change(field, "", true)}
                >
                  Remove key…
                </Button>{/if}
              {#if field.key === "CHALLENGE_SOLVER_URL"}<Button
                  variant="outline"
                  type="button"
                  disabled={solverTesting}
                  onclick={testSolver}
                >
                  {solverTesting ? "Testing…" : "Test"}
                </Button>{/if}
            </div>
          </div>
        {/if}
      </div>
      {#if field.key === "MATCHING_LOCAL_PREFERENCE_PERCENT" && !locked(field) && Number(value(field)) > 0}<label
          class="setting-field settings-row"
          data-setting={`${field.key}-points`}
        >
          <div><strong>Points</strong> <small>From 1 to {field.max ?? 20}.</small></div>
          <Input
            type="number"
            aria-label="Points"
            value={value(field)}
            min="1"
            max={field.max ?? 20}
            disabled={busy}
            onchange={event => {
              if (event.currentTarget.reportValidity()) change(field, event.currentTarget.value);
            }}
          />
        </label>{/if}
    {/each}
  </div>
  {#if section.fields.some(field => field.type === "audio-quality") && sourceQuality}{@render sourceQuality(
      requestedQualities,
    )}
  {:else if section.fields.some(field => field.type === "audio-quality")}<AdvancedFold
      label="Exact quality asked from each service"
    >
      <ul class="requested-qualities">
        {#each requestedQualities as quality}<li>{quality}</li>{/each}
      </ul>
    </AdvancedFold>{/if}
  {#if error}<div class="card-notice"><Notice tone="error" urgent>{error}</Notice></div>{/if}
  {@render footer?.()}
</svelte:element>

<ConfirmDialog
  bind:open={restartOpen}
  title={pending?.removing
    ? pending.field.requiresRestart
      ? "Remove the key and restart Allstarr?"
      : "Remove the saved key?"
    : "Restart Allstarr to apply?"}
  description={pending?.removing && !pending.field.requiresRestart
    ? "The saved key is removed. You will need to enter it again to use it."
    : `Changing ${pending ? label(pending.field).toLowerCase() : "this setting"} needs a restart. Music that is playing will pause briefly. This page reconnects when Allstarr is ready.`}
  confirmLabel={busy
    ? "Applying…"
    : pending?.removing
      ? pending.field.requiresRestart
        ? "Remove key and restart"
        : "Remove key"
      : "Restart and apply"}
  confirmVariant={pending?.removing ? "destructive" : "default"}
  disabled={busy}
  closeOnConfirm={false}
  {error}
  onConfirm={() => (pending ? persist(pending.field, pending.value, pending.previous) : undefined)}
/>

<style>
  .requested-qualities {
    margin: 0;
    padding: var(--space-3) var(--space-6);
    color: var(--color-ink-muted);
    font-size: var(--text-sm);
  }

  .restart-note {
    color: var(--warning);
  }
  .library-choices,
  .library-fallback {
    display: grid;
    gap: var(--space-2);
    min-width: 0;
  }
  .library-choices label {
    display: flex;
    align-items: center;
    gap: var(--space-2);
    min-height: 26px;
  }
  @media (max-width: 899px), (pointer: coarse) {
    .library-choices label {
      min-height: 44px;
    }
  }
  .library-choices span {
    overflow-wrap: anywhere;
  }
  .staged-actions {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    justify-content: space-between;
    gap: var(--space-2) var(--space-3);
    margin-top: var(--space-2);
    padding-top: var(--space-3);
    border-top: 1px solid var(--color-edge);
  }
  .staged-actions small {
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
  }
  .staged-actions > div {
    display: flex;
    gap: var(--space-2);
    margin-left: auto;
  }
  .quality-control {
    min-width: 0;
    margin: 0;
    padding: 0;
    border: 0;
  }
  .setting-input {
    display: flex;
    min-width: 0;
    gap: var(--space-2);
    align-items: center;
  }
  .setting-input :global(.ui-input) {
    min-width: 0;
    flex: 1;
  }
  .locked-setting {
    display: grid;
    justify-items: end;
    gap: var(--space-1);
    text-align: right;
  }
  .locked-setting small {
    display: flex;
    align-items: center;
    gap: var(--space-1);
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
  }
  @container (max-width: 36rem) {
    .locked-setting {
      justify-items: start;
      text-align: left;
    }
  }
</style>
