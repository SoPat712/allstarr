<script lang="ts">
  import { Download } from "@lucide/svelte";
  import { downloads, type ManagedDownload } from "$lib/api";
  import { Button } from "$lib/components/ui/button";
  import OverflowMenu from "$lib/components/patterns/OverflowMenu.svelte";

  let {
    file,
    storage,
    busy = false,
    moving = false,
    placement = "row",
    onkeep,
    onrelease,
    onremove,
    ondeletion,
    onadd,
    addUnavailable = "",
  }: {
    file: ManagedDownload;
    storage: "cache" | "kept";
    busy?: boolean;
    moving?: boolean;
    placement?: "row" | "panel" | "menu";
    onadd?: () => void;
    addUnavailable?: string;
    onkeep: () => void;
    onrelease: () => void;
    onremove: () => void;
    ondeletion: () => void;
  } = $props();

  const cached = $derived(storage === "cache");
  const canKeep = $derived(cached && file.removable && !file.explicitlyKept);
</script>

{#if placement === "panel"}
  <div class="song-panel-actions">
    <div class="destructive-actions">
      {#if file.removable}
        {#if file.explicitlyKept}<Button class="danger-text" variant="text" disabled={busy} onclick={onrelease}>
            Stop keeping
          </Button>
        {:else}<Button class="danger-text" variant="text" disabled={busy || moving} onclick={onremove}>
            Remove
          </Button>{/if}
      {/if}
      {#if !cached && file.canDeleteKeptCopy}<Button
          class="danger-text"
          variant="text"
          disabled={busy}
          onclick={ondeletion}
        >
          Delete kept copy…
        </Button>{/if}
    </div>
    <div class="primary-actions">
      <Button variant={canKeep || moving ? "outline" : "default"} href={downloads.fileUrl(file.path, storage)}>
        <Download size={16} data-icon="inline-start" aria-hidden="true" />Download
      </Button>
      {#if moving}<Button disabled>Moving to Kept…</Button>
      {:else if canKeep}<Button disabled={busy} onclick={onkeep}>Keep</Button>{/if}
    </div>
  </div>
{:else}
  {#if placement !== "menu"}
    {#if moving}<Button variant="outline" size="sm" disabled>Moving to Kept…</Button>
    {:else if canKeep}<Button
        variant="outline"
        size="sm"
        disabled={busy}
        title={`Keep this ${file.quality || file.codec} copy`}
        onclick={onkeep}
      >
        Keep
      </Button>
    {:else}<Button variant="outline" size="sm" href={downloads.fileUrl(file.path, storage)}>
        <Download size={16} data-icon="inline-start" aria-hidden="true" />Download
      </Button>{/if}
  {/if}
  <OverflowMenu
    name={file.title || file.fileName}
    items={[
      (cached || placement === "menu") && {
        label: "Download",
        href: downloads.fileUrl(file.path, storage),
        onSelect: () => {},
      },
      onadd && {
        label: "Add to library",
        hint: addUnavailable || undefined,
        disabled: busy || Boolean(addUnavailable),
        onSelect: onadd,
      },
      !cached &&
        !file.removable &&
        !file.canDeleteKeptCopy && { label: "Protected copy", disabled: true, onSelect: () => {} },
      file.removable &&
        (file.explicitlyKept
          ? { label: "Stop keeping", destructive: true, disabled: busy, onSelect: onrelease }
          : { label: "Remove", destructive: true, disabled: busy || moving, onSelect: onremove }),
      !cached &&
        file.canDeleteKeptCopy && {
          label: "Delete kept copy…",
          destructive: true,
          disabled: busy,
          onSelect: ondeletion,
        },
    ]}
  />
{/if}

<style>
  .song-panel-actions {
    display: flex;
    width: 100%;
    min-width: 0;
    align-items: center;
    justify-content: space-between;
    gap: var(--space-2);
  }
  .destructive-actions,
  .primary-actions {
    display: flex;
    align-items: center;
    gap: var(--space-2);
  }
  .primary-actions {
    margin-left: auto;
  }
  .song-panel-actions :global([data-slot="button"]) {
    padding-inline: var(--space-2);
    font-size: var(--text-xs);
  }
  :global(.song-panel-actions .danger-text) {
    color: var(--danger);
  }
  @media (max-width: 899px) {
    .destructive-actions,
    .primary-actions {
      min-width: 0;
    }
    .song-panel-actions :global([data-slot="button"]) {
      min-height: 44px;
    }
  }
  @media (max-width: 380px) {
    .destructive-actions {
      gap: var(--space-1);
    }
    .song-panel-actions :global([data-slot="button"]) {
      padding-inline: var(--space-1);
      font-size: 0.6875rem;
    }
    .primary-actions :global(svg) {
      display: none;
    }
  }
</style>
