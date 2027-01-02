<script lang="ts">
  import { onMount, tick } from "svelte";
  import { ChevronRight, Download } from "@lucide/svelte";
  import SidePanel from "$lib/components/patterns/SidePanel.svelte";
  import RowsSkeleton from "$lib/components/patterns/RowsSkeleton.svelte";
  import ErrorState from "$lib/components/patterns/ErrorState.svelte";
  import RefreshButton from "$lib/components/RefreshButton.svelte";
  import Notice from "$lib/components/patterns/Notice.svelte";
  import PageHeader from "$lib/components/patterns/PageHeader.svelte";
  import { Button } from "$lib/components/ui/button";
  import {
    bundleSize,
    supportBundle,
    supportDate,
    supportError,
    type SupportBundlePart,
    type SupportBundlePreview,
  } from "$lib/support";

  let preview = $state<SupportBundlePreview | null>(null),
    error = $state(""),
    loading = $state(false),
    missing = $state(false);
  let open = $state(false),
    part = $state<SupportBundlePart | null>(null),
    text = $state(""),
    partError = $state(""),
    partLoading = $state(false);
  let request = 0,
    opener: HTMLElement | null = null;
  const index = $derived(preview && part ? preview.parts.findIndex(item => item.name === part!.name) : -1);

  async function load() {
    if (loading) return;
    loading = true;
    try {
      const value = await supportBundle.preview();
      // A server without the bundle answers with something else; the card then stays out of the way.
      if (!Array.isArray(value?.parts)) {
        missing = true;
        return;
      }
      preview = value;
      error = "";
    } catch (cause) {
      error = supportError(cause, "The support bundle could not be prepared. Try again.");
    } finally {
      loading = false;
    }
  }
  async function show(next: SupportBundlePart, from?: HTMLElement) {
    if (from) opener = from;
    const current = ++request;
    part = next;
    text = "";
    partError = "";
    partLoading = true;
    open = true;
    try {
      const value = await supportBundle.part(next.name);
      if (current === request) text = value;
    } catch (cause) {
      if (current === request) partError = supportError(cause, "This part could not be read. Try again.");
    } finally {
      if (current === request) partLoading = false;
    }
  }
  onMount(() => {
    void load();
  });
</script>

{#if !missing}<article class="settings-card support-bundle" role="region" aria-label="Support bundle">
    <PageHeader
      level={3}
      title="Support bundle"
      description="Version, settings, health, recent errors and log lines for a bug report. Secrets, addresses and ids are removed; read any part before you share it."
    >
      {#snippet actions()}<RefreshButton
          label="Refresh support bundle"
          disabled={loading}
          onrefresh={() => load()}
        />{/snippet}
    </PageHeader>
    {#if error}<ErrorState
        administrator
        title="The support bundle could not be prepared"
        detail={error}
        onretry={() => load()}
      />
    {:else if !preview}<RowsSkeleton count={3} />
    {:else}
      <ul class="bundle-parts" aria-label="Support bundle parts">
        {#each preview.parts as item (item.name)}
          <li>
            <button
              type="button"
              class="bundle-part"
              aria-label={`View ${item.name}`}
              onclick={event => show(item, event.currentTarget)}
            >
              <span><code>{item.name}</code><small>{item.description}</small></span><span class="bundle-size">
                {bundleSize(item.bytes)}
              </span><ChevronRight size={18} aria-hidden="true" />
            </button>
          </li>
        {/each}
      </ul>
      <footer class="bundle-footer">
        <small>Prepared {supportDate(preview.createdAt)} · {bundleSize(preview.totalBytes)} before compression</small>
        <Button href={supportBundle.downloadUrl()} download="">
          <Download size={16} aria-hidden="true" />Download zip
        </Button>
      </footer>
    {/if}
  </article>{/if}

<SidePanel
  bind:open
  title={part?.name ?? "Support bundle part"}
  description={part?.description}
  navigationLabel="part"
  width={560}
  minimumContentWidth={560}
  wrapTitle
  onPrevious={preview && index > 0 ? () => show(preview!.parts[index - 1]) : undefined}
  onNext={preview && index >= 0 && index < preview.parts.length - 1 ? () => show(preview!.parts[index + 1]) : undefined}
  onclose={() => {
    request++;
    void tick().then(() => {
      if (opener?.isConnected) opener.focus({ preventScroll: true });
    });
  }}
>
  {#if partLoading}<RowsSkeleton count={4} />
  {:else if partError}<Notice tone="error" urgent>{partError}</Notice>
  {:else}<pre class="bundle-text">{text || "This part is empty."}</pre>{/if}
</SidePanel>

<style>
  .bundle-parts {
    margin: 0;
    padding: 0;
    list-style: none;
  }
  .bundle-part {
    display: grid;
    grid-template-columns: minmax(0, 1fr) auto auto;
    align-items: center;
    gap: var(--space-3);
    width: 100%;
    min-height: 56px;
    border: 0;
    border-top: 1px solid var(--color-edge);
    padding: var(--space-3) var(--space-4);
    background: transparent;
    color: var(--color-ink);
    font: inherit;
    text-align: left;
    cursor: pointer;
  }
  .bundle-part:hover {
    background: var(--row-hover);
  }
  .bundle-part:focus-visible {
    outline: 2px solid var(--focus-ring);
    outline-offset: -2px;
  }
  .bundle-part > span:first-child {
    display: grid;
    gap: 2px;
    min-width: 0;
  }
  .bundle-part code {
    font: 400 var(--text-sm) / 1.5rem var(--font-mono, ui-monospace, monospace);
    overflow-wrap: anywhere;
  }
  .bundle-part small,
  .bundle-footer small {
    color: var(--color-ink-muted);
    font-size: var(--text-sm);
    line-height: 1.25rem;
  }
  .bundle-size {
    color: var(--color-ink-muted);
    font-size: var(--text-sm);
    font-variant-numeric: tabular-nums;
    white-space: nowrap;
  }
  .bundle-footer {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    justify-content: space-between;
    gap: var(--space-3);
    border-top: 1px solid var(--color-edge);
  }
  .bundle-text {
    margin: 0;
    max-width: 100%;
    border-radius: var(--radius-md);
    padding: var(--space-3);
    background: var(--color-panel-raised);
    color: var(--color-ink);
    font: var(--text-xs) / 1.5 var(--font-mono, ui-monospace, monospace);
    white-space: pre-wrap;
    overflow-wrap: anywhere;
  }
  @media (max-width: 650px) {
    .bundle-part {
      grid-template-columns: minmax(0, 1fr) auto;
    }
    .bundle-part > :global(svg) {
      display: none;
    }
  }
</style>
