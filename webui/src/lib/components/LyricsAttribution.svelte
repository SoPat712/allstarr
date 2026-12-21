<script lang="ts">
  import { Button } from "$lib/components/ui/button";
  import { lyricsAttribution } from "$lib/lyrics-attribution";
  import type { LyricsAttribution } from "$lib/api";

  let { sourceId, attribution }: { sourceId: string | null; attribution?: LyricsAttribution | null } = $props();
  const credits = $derived(lyricsAttribution(sourceId, attribution));
</script>

{#if credits}
  <section class="settings-impact break-words" aria-label="Lyrics credits">
    <p>
      Provided by <a href="https://spicylyrics.org/" target="_blank" rel="noopener noreferrer">SpicyLyrics</a>. Lyrics
      source: {credits.catalog}.
    </p>
    {#if credits.contributors.length}
      <div class="contributors">
        {#each credits.contributors as contributor}
          {#if contributor.url}
            <Button variant="link" href={contributor.url} target="_blank" rel="noopener noreferrer">
              {contributor.role}
              {contributor.name}
            </Button>
          {:else}
            <span>{contributor.role} {contributor.name}</span>
          {/if}
        {/each}
      </div>
    {/if}
  </section>
{/if}

<style>
  .contributors {
    display: flex;
    flex-direction: column;
    align-items: start;
    gap: var(--space-3);
  }
  .contributors > :global(*) {
    max-width: 100%;
    overflow-wrap: anywhere;
  }
  .contributors :global([data-slot="button"]) {
    height: auto;
    min-height: var(--control-md);
    padding-inline: var(--space-4);
    justify-content: start;
    white-space: normal;
    text-align: start;
  }
</style>
