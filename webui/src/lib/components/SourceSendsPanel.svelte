<script lang="ts">
  import type { ProviderDefinition, ProviderScore } from "$lib/api";
  import ProviderArtwork from "$lib/components/ProviderArtwork.svelte";
  import SidePanel from "$lib/components/patterns/SidePanel.svelte";
  import { humanize, sourceOriginLabel } from "$lib/sources";

  let {
    open = $bindable(false),
    requested,
    providers,
    scores,
  }: {
    open?: boolean;
    // "Service name: what Allstarr asks it for" at the chosen quality.
    requested: readonly string[];
    providers: ProviderDefinition[];
    scores: ProviderScore[];
  } = $props();

  // "What each source sends": what Allstarr asks each service for at this setting, beside what real plays delivered.
  // A service Allstarr names by hand is the built-in one; an extension with the same name keeps its own row.
  function sendsRows(requested: readonly string[]) {
    const quality = (id: string) =>
      scores.find(item => item.providerId.toLowerCase() === id.toLowerCase())?.quality?.typical ?? null;
    const asked = requested.map(line => {
      const at = line.indexOf(": ");
      const name = line.slice(0, at);
      const definition =
        providers.find(item => item.name === name && item.implementationOrigin !== "extension") ??
        providers.find(item => item.name === name);
      return { id: definition?.id ?? name, name, definition, asked: line.slice(at + 2) };
    });
    const known = new Set(asked.map(item => item.id.toLowerCase()));
    const measured = scores
      .filter(item => item.quality && !known.has(item.providerId.toLowerCase()))
      .map(item => {
        const definition = providers.find(entry => entry.id.toLowerCase() === item.providerId.toLowerCase());
        return {
          id: item.providerId,
          name: definition?.name ?? humanize(item.providerId),
          definition,
          asked: "its best, up to your limit",
        };
      });
    return [...asked, ...measured].map(row => ({
      ...row,
      origin: row.definition ? sourceOriginLabel(row.definition) : null,
      got: quality(row.id),
    }));
  }
</script>

<SidePanel
  bind:open
  title="What each source sends"
  description="Asked for at this setting, and measured from real plays over the last 30 days."
  width={420}
  minimumContentWidth={560}
  wrapTitle
  browsable={false}
>
  <div class="source-sends-columns" aria-hidden="true"><span></span><span>Source</span><span>Sends</span></div>
  <ul class="source-sends">
    {#each sendsRows(requested) as row (row.id)}<li>
        <ProviderArtwork id={row.id} definition={row.definition} label={row.name} decorative />
        <strong>{row.name}</strong>
        <span class="source-sends-got" class:unmeasured={!row.got}>
          <span class="sr-only">Sends:</span>
          {row.got ?? "Not measured yet"}
        </span>
        <small>{row.origin ? `${row.origin} · ` : ""}Asks for {row.asked}</small>
      </li>{/each}
  </ul>
  <p class="settings-muted source-sends-note">
    Your library always plays as it is. A listener's own limit lowers what they get.
  </p>
</SidePanel>

<style>
  /* The same row as a source order list: mark, name, where it comes from, and its value at the right edge. */
  .source-sends-columns,
  .source-sends li {
    display: grid;
    grid-template-columns: 2.5rem minmax(0, 1fr) auto;
    column-gap: var(--space-3);
  }
  .source-sends-columns {
    padding-bottom: var(--space-2);
    border-bottom: 1px solid var(--color-edge);
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
    font-weight: 500;
  }
  .source-sends {
    display: grid;
    margin: 0;
    padding: 0;
    list-style: none;
  }
  .source-sends li {
    align-items: center;
    min-height: 4rem;
    padding-block: var(--space-2);
    border-bottom: 1px solid var(--color-edge);
  }
  .source-sends li > :global(.provider-art) {
    grid-row: 1 / span 2;
    width: 2.5rem;
    height: 2.5rem;
    border-radius: var(--radius-md);
    background: var(--color-surface-raised);
  }
  .source-sends strong {
    align-self: end;
    overflow: hidden;
    font-weight: 500;
    text-overflow: ellipsis;
    white-space: nowrap;
  }
  .source-sends-got {
    align-self: end;
    color: var(--color-ink);
    font-size: var(--text-sm);
    font-weight: 500;
    text-align: right;
    white-space: nowrap;
  }
  .source-sends-got.unmeasured {
    color: var(--color-ink-muted);
    font-weight: 400;
  }
  /* Where it comes from and what it is asked for run under the name, as wide as the row. */
  .source-sends small {
    grid-column: 2 / -1;
    align-self: start;
    color: var(--color-ink-muted);
    font-size: var(--text-sm);
  }
  .source-sends-note {
    margin: var(--space-3) 0 0;
    font-size: var(--text-sm);
  }
</style>
