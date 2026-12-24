<script lang="ts">
  import { onMount } from "svelte";
  import { X } from "@lucide/svelte";
  import { listeningPreferences, releaseInbox, type StartingArtists } from "$lib/api";
  import { toast } from "$lib/toasts";
  import { Button } from "$lib/components/ui/button";
  import SearchField from "$lib/components/SearchField.svelte";
  import InlineLoading from "$lib/components/patterns/InlineLoading.svelte";
  import PageHeader from "$lib/components/patterns/PageHeader.svelte";

  // The artists a listener picks so their mixes have somewhere to start before they have listening history.
  // Each change saves at once; the server keeps the order and drops repeats. `embedded` leaves out the title and the
  // explanation where the step around it already has them, and `onsaved` tells that step about a change.
  let {
    administrator = false,
    embedded = false,
    onsaved = undefined,
  }: { administrator?: boolean; embedded?: boolean; onsaved?: () => unknown } = $props();
  // Like the libraries card, it stays hidden when the server can't read the choice (or predates it).
  let picked = $state<StartingArtists | null>(null),
    saving = $state(false);
  let query = $state(""),
    found = $state<string[]>([]),
    searching = $state(false);
  let searchRequest = 0;
  const full = $derived(picked ? picked.names.length >= picked.maximum : true);
  const has = (name: string) =>
    picked?.names.some(item => item.localeCompare(name, undefined, { sensitivity: "accent" }) === 0) ?? false;
  const typed = $derived(query.trim());

  onMount(async () => {
    try {
      const read = await listeningPreferences.startingArtists();
      if (Array.isArray(read?.names)) picked = read;
    } catch {
      picked = null;
    }
  });

  // Suggests artists once typing pauses; an older answer is dropped when the search has moved on.
  $effect(() => {
    const value = query.trim();
    if (value.length < 2) {
      found = [];
      searching = false;
      return;
    }
    searching = true;
    const request = ++searchRequest;
    const timer = setTimeout(async () => {
      try {
        const artists = await releaseInbox.search(value);
        if (request === searchRequest)
          found = [...new Set(artists.map(artist => artist.displayName.trim()).filter(Boolean))].slice(0, 6);
      } catch {
        if (request === searchRequest) found = [];
      } finally {
        if (request === searchRequest) searching = false;
      }
    }, 350);
    return () => clearTimeout(timer);
  });

  async function save(names: string[], done: string) {
    if (!picked || saving) return;
    saving = true;
    try {
      picked = await listeningPreferences.saveStartingArtists(names);
      toast.success(done);
      void onsaved?.();
    } catch (cause) {
      toast.error(cause instanceof Error && cause.message ? cause.message : "Your starting artists were not changed.");
    } finally {
      saving = false;
    }
  }

  async function add(name: string) {
    if (!picked || full || has(name)) return;
    await save([...picked.names, name], `${name} added to your starting artists.`);
    query = "";
  }

  const remove = (name: string) =>
    picked &&
    save(
      picked.names.filter(item => item !== name),
      `${name} removed from your starting artists.`,
    );
</script>

{#if picked}
  <section class="settings-card preferences-panel starting-artists" aria-label="Starting artists" aria-busy={saving}>
    {#if !embedded}<PageHeader
        level={3}
        title="Starting artists"
        description={`Discover Weekly and your mood mixes grow from the artists you play most. Until you have played enough, they start from these, up to ${picked.maximum}. With none, they start from the charts.`}
      >
        {#snippet actions()}{#if administrator}<span class="scope-tag" data-scope="you">Just you</span>{/if}{/snippet}
      </PageHeader>{/if}
    <div class="starting-body" class:embedded>
      {#if picked.names.length}
        <ul class="picked" aria-label="Your starting artists">
          {#each picked.names as name (name)}
            <li>
              <span>{name}</span><button
                type="button"
                class="remove"
                disabled={saving}
                aria-label={`Remove ${name}`}
                onclick={() => void remove(name)}
              >
                <X size={14} aria-hidden="true" />
              </button>
            </li>
          {/each}
        </ul>
      {:else}
        <p class="muted">No starting artists yet.</p>
      {/if}
      {#if full}
        <p class="muted" role="status">That's {picked.maximum}, the most you can pick. Remove one to add another.</p>
      {:else}
        <SearchField bind:value={query} label="Add an artist" placeholder="Add an artist" hiddenLabel />
        {#if typed.length >= 2}
          <ul class="suggestions" aria-label="Artists to add">
            {#each found as name (name)}
              <li>
                <span>{name}</span><Button
                  variant="secondary"
                  disabled={saving || has(name)}
                  aria-label={has(name) ? `${name} is already picked` : `Add ${name}`}
                  onclick={() => void add(name)}
                >
                  {has(name) ? "Added" : "Add"}
                </Button>
              </li>
            {/each}
            {#if !found.some(name => name.localeCompare(typed, undefined, { sensitivity: "accent" }) === 0)}
              <li>
                {#if searching}<InlineLoading label="Searching" />{:else}<span class="muted">
                    {found.length ? "Not listed?" : "No artists found."}
                  </span>{/if}
                <Button
                  variant="text"
                  disabled={saving || has(typed)}
                  aria-label={`Add “${typed}” as written`}
                  onclick={() => void add(typed)}
                >
                  Add “{typed}”
                </Button>
              </li>
            {/if}
          </ul>
        {/if}
      {/if}
    </div>
  </section>
{/if}

<style>
  .preferences-panel {
    min-width: 0;
    overflow: hidden;
  }
  .starting-artists > :global(.page-header) {
    padding: var(--space-3) var(--space-4);
  }
  .starting-body {
    display: grid;
    gap: var(--space-3);
    padding: 0 var(--space-4) var(--space-4);
  }
  .starting-body.embedded {
    padding-top: var(--space-4);
  }
  .picked {
    display: flex;
    flex-wrap: wrap;
    gap: var(--space-2);
    list-style: none;
    margin: 0;
    padding: 0;
  }
  .picked li {
    display: inline-flex;
    align-items: center;
    gap: 0;
    min-height: 44px;
    max-width: 100%;
    padding: 0 var(--space-1) 0 var(--space-3);
    border: 1px solid var(--color-edge-strong);
    border-radius: var(--radius-sm);
    font-size: var(--text-sm);
  }
  .picked li span {
    min-width: 0;
    overflow: hidden;
    text-overflow: ellipsis;
    white-space: nowrap;
  }
  .remove {
    display: inline-grid;
    place-items: center;
    flex: none;
    width: 44px;
    height: 44px;
    border: 0;
    border-radius: var(--radius-sm);
    background: transparent;
    color: var(--color-ink-muted);
    cursor: pointer;
  }
  .remove:hover:not(:disabled) {
    background: var(--row-hover);
    color: var(--color-ink);
  }
  .remove:focus-visible {
    outline: 2px solid var(--focus-ring);
    outline-offset: 2px;
  }
  .suggestions {
    display: grid;
    gap: var(--space-2);
    list-style: none;
    margin: 0;
    padding: 0;
  }
  .suggestions li {
    display: flex;
    align-items: center;
    justify-content: space-between;
    gap: var(--space-3);
    min-height: 44px;
  }
  .suggestions li span {
    min-width: 0;
    overflow-wrap: anywhere;
    font-size: var(--text-sm);
  }
  .suggestions :global(button) {
    flex: none;
    min-height: 44px;
  }
  .muted {
    margin: 0;
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
    line-height: 1.5;
  }
</style>
