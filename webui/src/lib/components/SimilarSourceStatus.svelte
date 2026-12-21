<script lang="ts">
  import { untrack } from "svelte";
  import StatePill from "$lib/components/patterns/StatePill.svelte";
  import InlineLoading from "$lib/components/patterns/InlineLoading.svelte";
  import Notice from "$lib/components/patterns/Notice.svelte";
  import PageHeader from "$lib/components/patterns/PageHeader.svelte";
  import RefreshButton from "$lib/components/RefreshButton.svelte";
  import { similarSources, type SimilarSourceState } from "$lib/api";
  import { similarSourceStatus } from "$lib/similar-sources";

  // `revision` changes after a settings save, so a source just turned on or off shows its new state.
  let { revision }: { revision: unknown } = $props();
  let sources = $state<SimilarSourceState[] | null>(null),
    error = $state(""),
    loading = $state(false),
    missing = $state(false);

  async function load() {
    if (loading) return;
    loading = true;
    try {
      const value = await similarSources();
      // A server that does not report sources answers with something else; the list then stays hidden.
      if (!Array.isArray(value)) {
        missing = true;
        return;
      }
      sources = value;
      error = "";
    } catch {
      error = "The last answers could not be loaded.";
    } finally {
      loading = false;
    }
  }
  $effect(() => {
    void revision;
    untrack(() => void load());
  });
</script>

{#if !missing}<section class="similar-status" aria-label="Similar-song sources">
    <PageHeader
      level={3}
      title="How each source answered last"
      description="Asked in this order when a service has no similar songs. Resets when Allstarr restarts."
    >
      {#snippet actions()}<RefreshButton
          label="Refresh similar-song sources"
          disabled={loading}
          onrefresh={() => load()}
        />{/snippet}
    </PageHeader>
    {#if error}<Notice tone="warn">{error}</Notice>
    {:else if !sources}<InlineLoading label="Loading the last answers" />
    {:else}
      <ul>
        {#each sources as source (source.id)}
          {@const status = similarSourceStatus(source)}
          <li>
            <div>
              <strong>{source.name}</strong><small>{status.line}</small>{#if status.needsAccount}<a
                  href="#/integrations/accounts"
                >
                  Connect a {source.name} account
                </a>{/if}
            </div>
            <StatePill tone={status.tone} text={status.text} />
          </li>
        {/each}
      </ul>
    {/if}
  </section>{/if}

<style>
  .similar-status {
    display: grid;
    gap: var(--space-2);
    border-top: 1px solid var(--color-edge);
    padding: var(--space-4);
  }
  li > div {
    display: grid;
    gap: 2px;
    min-width: 0;
  }
  li strong {
    color: var(--color-ink);
    font-size: var(--text-sm);
    font-weight: 500;
  }
  small {
    color: var(--color-ink-muted);
    font-size: 0.8125rem;
    line-height: 1.125rem;
    overflow-wrap: anywhere;
  }
  ul {
    margin: 0;
    padding: 0;
    list-style: none;
  }
  li {
    display: grid;
    grid-template-columns: minmax(0, 1fr) auto;
    align-items: center;
    gap: var(--space-3);
    min-height: 56px;
    padding: var(--space-2) 0;
    border-top: 1px solid var(--color-edge);
  }
  li :global(.state-pill) {
    white-space: normal;
    text-align: right;
  }
  a {
    justify-self: start;
    display: inline-flex;
    align-items: center;
    min-height: 32px;
    color: var(--color-signal-text);
    font-size: var(--text-sm);
    font-weight: 500;
  }
  @media (max-width: 650px) {
    li {
      grid-template-columns: minmax(0, 1fr);
      gap: var(--space-2);
    }
    li :global(.state-pill) {
      text-align: left;
    }
  }
</style>
