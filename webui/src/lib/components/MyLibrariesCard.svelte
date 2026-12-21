<script lang="ts">
  import { onMount } from "svelte";
  import { listeningPreferences, type MyLibraries } from "$lib/api";
  import { toast } from "$lib/toasts";
  import { Switch } from "$lib/components/ui/switch";
  import PageHeader from "$lib/components/patterns/PageHeader.svelte";

  let { administrator = false }: { administrator?: boolean } = $props();
  let libraries = $state<MyLibraries | null>(null);
  let saving = $state(false);
  const chosen = (id: string) => libraries?.selected == null || libraries.selected.includes(id);
  const onCount = $derived(libraries ? libraries.available.filter(library => chosen(library.id)).length : 0);

  onMount(async () => {
    try {
      const read = await listeningPreferences.libraries();
      libraries = Array.isArray(read?.available) ? read : null;
    } catch {
      libraries = null;
    }
  });

  async function toggle(id: string, on: boolean) {
    if (!libraries || saving) return;
    const next = libraries.available
      .map(library => library.id)
      .filter(library => (library === id ? on : chosen(library)));
    if (next.length === 0) return;
    saving = true;
    try {
      libraries = await listeningPreferences.saveLibraries(next.length === libraries.available.length ? null : next);
    } catch (cause) {
      toast.error(cause instanceof Error ? cause.message : "Your music libraries were not changed.");
    } finally {
      saving = false;
    }
  }
</script>

<!-- One library leaves nothing to choose, so the card only appears when there are several. -->
{#if libraries && libraries.available.length > 1}
  <section class="settings-card preferences-panel" aria-label="Your music libraries" aria-busy={saving}>
    <PageHeader
      level={3}
      title="Your music libraries"
      description="Mixes, Made for you and autoplay pick your songs from these. Everyone else keeps their own choice."
    >
      {#snippet status()}{#if administrator}<span class="scope-tag" data-scope="you">Just you</span>{/if}{/snippet}
    </PageHeader>
    {#each libraries.available as library (library.id)}
      <div class="settings-row">
        <div><strong>{library.name}</strong></div>
        <span class="settings-toggle">
          <Switch
            checked={chosen(library.id)}
            disabled={saving || (chosen(library.id) && onCount === 1)}
            aria-label={`Use ${library.name}`}
            onchange={event => void toggle(library.id, event.currentTarget.checked)}
          />
        </span>
      </div>
    {/each}
  </section>
{/if}

<style>
  .preferences-panel {
    min-width: 0;
    overflow: hidden;
  }
  .preferences-panel > :global(header) {
    padding: var(--space-3) var(--space-4);
  }
</style>
