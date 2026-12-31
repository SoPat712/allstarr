<script lang="ts">
  import { onDestroy } from "svelte";
  import { goto } from "$app/navigation";
  import { failureReason, mixes, type MixPreview, type MixSeed } from "$lib/api";
  import { toast } from "$lib/toasts";
  import { Button } from "$lib/components/ui/button";
  import { Input } from "$lib/components/ui/input";
  import { Switch } from "$lib/components/ui/switch";
  import RowsSkeleton from "$lib/components/patterns/RowsSkeleton.svelte";
  import ErrorState from "$lib/components/patterns/ErrorState.svelte";
  import AppDialog from "$lib/components/patterns/AppDialog.svelte";
  import Field from "$lib/components/patterns/Field.svelte";
  import InlineLoading from "$lib/components/patterns/InlineLoading.svelte";
  import ItemRow from "$lib/components/patterns/ItemRow.svelte";
  import Notice from "$lib/components/patterns/Notice.svelte";
  import PageHeader from "$lib/components/patterns/PageHeader.svelte";
  import StatePill from "$lib/components/patterns/StatePill.svelte";
  import SearchField from "$lib/components/SearchField.svelte";
  import SelectField from "$lib/components/SelectField.svelte";
  import MediaArtwork from "$lib/components/MediaArtwork.svelte";
  import MixSongs from "$lib/components/MixSongs.svelte";
  let {
    onsaved,
    onclose,
    initialQuery = "",
    appsAllowed = false,
    administrator = false,
  }: {
    onsaved: () => Promise<void>;
    onclose: () => void;
    initialQuery?: string;
    appsAllowed?: boolean;
    administrator?: boolean;
  } = $props();
  let query = $state(""),
    results = $state<MixSeed[]>([]),
    searching = $state(false),
    searchError = $state(""),
    servicesPending = $state(false);
  let seed = $state<MixSeed | null>(null),
    preview = $state<MixPreview | null>(null),
    open = $state(true),
    busy = $state(false),
    saving = $state(false),
    error = $state("");
  let addToApps = $state(true);
  let length = $state("25"),
    name = $state(""),
    request = 0,
    previewRequest = 0,
    disposed = false;
  // A song or artist handed over from Recap starts the search.
  $effect(() => {
    if (initialQuery) query = initialQuery;
  });
  $effect(() => {
    const value = query.trim(),
      version = ++request;
    results = [];
    searchError = "";
    searching = value.length >= 2;
    servicesPending = false;
    if (value.length < 2) return;
    const current = () => !disposed && version === request;
    const timer = setTimeout(async () => {
      try {
        // Library songs show as soon as they arrive; service songs are added below them later.
        const next = await mixes.seeds(value, rows => {
          if (current() && rows.length) {
            results = rows;
            searching = false;
            servicesPending = true;
          }
        });
        if (current()) {
          results = next;
          if (!next.length) searchError = "No songs found. Try another search.";
        }
      } catch {
        if (current()) searchError = "Search is unavailable. Try again.";
      } finally {
        if (current()) {
          searching = false;
          servicesPending = false;
        }
      }
    }, 300);
    return () => clearTimeout(timer);
  });
  async function loadPreview() {
    if (!seed) return;
    const version = ++previewRequest;
    busy = true;
    error = "";
    preview = null;
    try {
      const next = await mixes.start(seed, Number(length));
      if (!disposed && version === previewRequest) preview = next;
    } catch (cause) {
      if (!disposed && version === previewRequest)
        error = failureReason(cause, "The preview is unavailable. Try again.");
    } finally {
      if (!disposed && version === previewRequest) busy = false;
    }
  }
  // A song can be picked before services answer, so their late rows are dropped instead of reopening the list.
  function choose(value: MixSeed) {
    request++;
    seed = value;
    name = `${value.title} Mix`.slice(0, 200);
    open = true;
    results = [];
    servicesPending = false;
    void loadPreview();
  }
  async function save() {
    if (busy || saving || !preview?.readiness.ready || !name.trim()) return;
    busy = true;
    saving = true;
    error = "";
    try {
      const saved = await mixes.save(preview.previewId, name.trim());
      if (disposed) return;
      if (addToApps && appsAllowed) {
        try {
          await mixes.add(saved.id);
        } catch {
          toast.error("Your mix was saved, but could not be added to your apps. Open it to try again.");
        }
      }
      open = false;
      query = "";
      toast.success("Saved — it's in Your mixes", {
        label: "Open",
        run: () => {
          void goto(`#/for-you?mix=${encodeURIComponent(saved.id)}`, { keepFocus: true, noScroll: true });
        },
      });
      await onsaved();
      onclose();
    } catch (cause) {
      if (!disposed) error = failureReason(cause, "The mix could not be saved. Preview it again and retry.");
    } finally {
      if (!disposed) {
        busy = false;
        saving = false;
      }
    }
  }
  onDestroy(() => {
    disposed = true;
    request++;
    previewRequest++;
  });
</script>

<AppDialog
  bind:open={
    () => open,
    value => {
      if (!saving) {
        open = value;
        if (!value) onclose();
      }
    }
  }
  title="Start a mix"
  description="Search for a song or an artist, then pick a song to build around."
  busy={saving}
  dismissible={!saving}
>
  <section aria-label="Start a mix" inert={saving}>
    <SearchField
      bind:value={query}
      label="Start a mix from a song or artist"
      placeholder="Song or artist"
      hiddenLabel
    />
    {#if searching}<InlineLoading label="Searching" />{/if}{#if searchError}<Notice tone="warn">
        {searchError}
      </Notice>{/if}
    {#if results.length}<div class="seed-results">
        {#each results.slice(0, 8) as row, index (`${index}:${row.id}`)}<ItemRow
            title={row.title}
            subtitle={row.kind === "artist" ? "Artist" : row.artist}
            actionLabel={`${row.title} by ${row.artist}`}
            onclick={() => choose(row)}
          >
            {#snippet leading()}<MediaArtwork url={row.artworkUrl} />{/snippet}
          </ItemRow>{/each}
        {#if servicesPending && results.length < 8}<div class="seed-pending">
            <InlineLoading label="Still searching services" />
          </div>{/if}
      </div>{/if}
  </section>
  {#if seed}
    <div class="selected-seed">
      <ItemRow title={seed.title} subtitle={seed.artist} selected>
        {#snippet leading()}<MediaArtwork url={seed?.artworkUrl} />{/snippet}
        {#snippet pill()}<StatePill tone="info" text="Selected" filled={false} />{/snippet}
      </ItemRow>
    </div>
    <PageHeader level={3} title="First songs in the mix">
      {#snippet actions()}<SelectField
          bind:value={length}
          label="Mix length"
          disabled={saving}
          options={[
            { value: "25", label: "25 songs" },
            { value: "50", label: "50 songs" },
          ]}
          onchange={() => void loadPreview()}
        />{/snippet}
    </PageHeader>
    {#if busy && !preview}<RowsSkeleton count={3} />{:else if preview}<div class="preview-songs">
        <MixSongs songs={preview.songs.slice(0, 3)} preview />
      </div>
      {#if !preview.readiness.ready}<p class="muted">{preview.readiness.message}</p>{/if}{/if}
    {#if error}<ErrorState
        {administrator}
        title="The preview could not be loaded"
        detail={error}
        onretry={loadPreview}
      />{/if}
    <div class="mix-options">
      <Field label="Mix name">
        {#snippet children({ id, describedby })}<Input
            {id}
            aria-describedby={describedby}
            bind:value={name}
            disabled={saving}
            maxlength={200}
          />{/snippet}
      </Field>
      <label class="add-option">
        <Switch
          class="mix-apps-option"
          bind:checked={addToApps}
          disabled={saving || !appsAllowed}
          aria-label="Add to apps"
        /><span>Add to apps</span>
      </label>
    </div>
    {#if !appsAllowed}<p class="muted">Your admin hasn't allowed adding mixes.</p>{/if}
  {/if}
  {#snippet footer()}<Button
      variant="text"
      disabled={saving}
      onclick={() => {
        open = false;
        onclose();
      }}
    >
      Cancel
    </Button><Button disabled={busy || saving || !preview?.readiness.ready || !name.trim()} onclick={save}>
      {saving ? "Starting…" : "Start mix"}
    </Button>{/snippet}
</AppDialog>

<style>
  .seed-results,
  .selected-seed,
  .preview-songs {
    overflow: hidden;
    border: 1px solid var(--color-edge);
    border-radius: var(--radius-md);
  }
  .seed-results {
    margin-top: var(--space-3);
  }
  .seed-pending {
    padding: var(--space-3);
  }
  .selected-seed :global(.item-row) {
    background: var(--color-signal-muted);
  }
  .muted {
    color: var(--color-ink-muted);
    font-size: var(--text-sm);
  }
  .mix-options {
    display: grid;
    grid-template-columns: minmax(0, 1fr) auto;
    align-items: end;
    gap: var(--space-3);
  }
  .preview-songs {
    min-height: min-content;
  }
  .preview-songs :global(.item-row) {
    padding-inline: var(--space-3);
  }
  .add-option {
    display: flex;
    align-items: center;
    min-height: 44px;
    gap: var(--space-3);
    font-size: var(--text-sm);
    cursor: pointer;
  }
  @media (max-width: 599px) {
    .mix-options {
      grid-template-columns: minmax(0, 1fr);
    }
  }
</style>
