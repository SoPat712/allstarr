<script lang="ts">
  import { onMount, untrack } from "svelte";
  import { X } from "@lucide/svelte";
  import { releaseInbox, type FollowedReleaseArtist, type ReleaseFollowRule, type ReleaseRulePreview } from "$lib/api";
  import { releaseDate } from "$lib/intelligence";
  import { countLabel } from "$lib/count-label";
  import {
    previewGroups,
    releaseKinds,
    releaseSwitches,
    ruleSummary,
    sameRule,
    skipReason,
  } from "$lib/release-follows";
  import { Button, buttonVariants } from "$lib/components/ui/button";
  import { Dialog } from "$lib/components/ui/dialog";
  import { Checkbox } from "$lib/components/ui/checkbox";
  import { Switch } from "$lib/components/ui/switch";
  import SegmentedNav from "$lib/components/SegmentedNav.svelte";
  import RowsSkeleton from "$lib/components/patterns/RowsSkeleton.svelte";

  let {
    open = $bindable(false),
    artist,
    household,
    onsaved,
  }: {
    open: boolean;
    artist: FollowedReleaseArtist;
    household: ReleaseFollowRule | null;
    onsaved: (artist: FollowedReleaseArtist) => void;
  } = $props();
  const fallback: ReleaseFollowRule = {
    action: "notify",
    types: ["album", "ep", "single"],
    includeLive: false,
    includeRemixes: false,
    includeCompilations: false,
  };
  const start = () => structuredClone($state.snapshot(artist.rule ?? household ?? fallback)) as ReleaseFollowRule;
  let useDefault = $state(untrack(() => !artist.rule)),
    draft = $state<ReleaseFollowRule>(start());
  let preview = $state<ReleaseRulePreview | null>(null),
    previewing = $state(true),
    previewError = $state("");
  let saving = $state(false),
    saveError = $state("");
  let disposed = false,
    request = 0;
  const shown = $derived(useDefault ? (household ?? fallback) : draft);
  const noKinds = $derived(!useDefault && draft.action === "addToLibrary" && !draft.types.length);
  const unchanged = $derived(useDefault ? !artist.rule : sameRule(artist.rule, draft));
  const groups = $derived(preview && preview.status === "known" ? previewGroups(preview) : null);

  function toggleKind(id: (typeof releaseKinds)[number]["id"], on: boolean) {
    draft.types = on
      ? releaseKinds.map(kind => kind.id).filter(kind => kind === id || draft.types.includes(kind))
      : draft.types.filter(kind => kind !== id);
  }
  // The preview follows the choices, a moment after the last change.
  $effect(() => {
    const rule = useDefault ? null : ($state.snapshot(draft) as ReleaseFollowRule);
    if (rule && rule.action === "addToLibrary" && !rule.types.length) {
      previewing = false;
      return;
    }
    const current = ++request;
    previewing = true;
    previewError = "";
    const timer = setTimeout(async () => {
      try {
        const next = await releaseInbox.previewRule(artist, rule);
        if (!disposed && current === request) preview = next;
      } catch {
        if (!disposed && current === request)
          previewError = "The preview could not be loaded. Change a choice to try again.";
      } finally {
        if (!disposed && current === request) previewing = false;
      }
    }, 350);
    return () => clearTimeout(timer);
  });
  async function save() {
    if (saving || noKinds) return;
    saving = true;
    saveError = "";
    try {
      const saved = await releaseInbox.setRule(
        artist,
        useDefault ? null : ($state.snapshot(draft) as ReleaseFollowRule),
      );
      if (disposed) return;
      onsaved(saved);
      open = false;
    } catch {
      if (!disposed) saveError = "The rule could not be saved. Try again.";
    } finally {
      if (!disposed) saving = false;
    }
  }
  onMount(() => () => {
    disposed = true;
  });
</script>

{#snippet rows(
  items: { title: string; type: string; releaseDate: string | null; reason?: string | null }[],
  withReason: boolean,
)}
  <ul class="preview-list">
    {#each items as item, index (`${index}:${item.title}`)}
      <li>
        <strong>{item.title}</strong><span>
          {[
            ({ album: "Album", ep: "EP", single: "Single" } as Record<string, string>)[item.type] ?? "Release",
            releaseDate(item.releaseDate),
            ...(withReason ? [skipReason(item.reason)] : []),
          ].join(" · ")}
        </span>
      </li>
    {/each}
  </ul>
{/snippet}

<Dialog.Root bind:open>
  <Dialog.Portal>
    <Dialog.Overlay class="dialog-overlay match-dialog-overlay" />
    <Dialog.Content class="match-dialog release-rule-dialog">
      <header>
        <div>
          <Dialog.Title>New releases from {artist.displayName}</Dialog.Title><Dialog.Description>
            Choose what happens when {artist.displayName} puts out something new.
          </Dialog.Description>
        </div>
        <Dialog.Close class="icon-button" aria-label="Close release rule" disabled={saving}>
          <X size={18} aria-hidden="true" />
        </Dialog.Close>
      </header>
      <div class="rule-body">
        <label class="rule-row">
          <span>
            <strong>Use the household default</strong><small>
              {ruleSummary(household ?? fallback)}{(household ?? fallback).action === "addToLibrary"
                ? ""
                : " in New releases"}.
            </small>
          </span>
          <Switch bind:checked={useDefault} disabled={saving} aria-label="Use the household default" />
        </label>
        <fieldset class="rule-choices" disabled={useDefault || saving}>
          <legend class="sr-only">Rule for {artist.displayName}</legend>
          <div class="rule-group">
            <strong id="rule-action-label">When something comes out</strong>
            <SegmentedNav
              variant="segments"
              label="When something comes out"
              items={[
                { id: "notify", label: "List it" },
                { id: "addToLibrary", label: "Add to my library" },
              ]}
              active={shown.action}
              onchange={value => {
                if (!useDefault) draft.action = value as ReleaseFollowRule["action"];
              }}
            />
            {#if shown.action === "addToLibrary"}<small>
                Adding starts now. Releases already out aren't added; additions follow your library's approval rules.
              </small>{/if}
          </div>
          {#if shown.action === "addToLibrary"}
            <div class="rule-group" role="group" aria-labelledby="rule-kinds-label">
              <strong id="rule-kinds-label">Add these kinds</strong>
              <div class="rule-kinds">
                {#each releaseKinds as kind (kind.id)}
                  <label class="rule-check">
                    <Checkbox
                      checked={shown.types.includes(kind.id)}
                      disabled={useDefault || saving}
                      aria-label={kind.label}
                      onCheckedChange={value => toggleKind(kind.id, value === true)}
                    /><span>{kind.label}</span>
                  </label>
                {/each}
              </div>
              {#if noKinds}<small class="rule-warning" role="alert">Choose at least one kind to add.</small>{/if}
            </div>
          {/if}
          <div class="rule-group" role="group" aria-labelledby="rule-include-label">
            <strong id="rule-include-label">Also include</strong>
            {#each releaseSwitches as item (item.id)}
              <label class="rule-row compact">
                <span>{item.label}</span><Switch
                  checked={shown[item.id]}
                  disabled={useDefault || saving}
                  aria-label={`Include ${item.label.toLowerCase()}`}
                  onchange={event => {
                    draft[item.id] = event.currentTarget.checked;
                  }}
                />
              </label>
            {/each}
          </div>
        </fieldset>
        <section class="rule-preview" aria-label="Preview" aria-busy={previewing}>
          <header>
            <h3>Preview</h3>
            <small>From {artist.displayName}'s releases in the last year.</small>
          </header>
          {#if noKinds}<p class="muted">Choose a kind to see a preview.</p>
          {:else if previewing && !preview}<RowsSkeleton count={3} label="Loading the preview" />
          {:else if previewError}<p class="notice-error" role="alert">{previewError}</p>
          {:else if preview?.status === "unavailable"}<p class="muted">
              No music service could list {artist.displayName}'s releases right now, so there's nothing to preview.
            </p>
          {:else if groups}
            <div class="preview-groups" class:stale={previewing}>
              <div>
                <h4>{groups.keptTitle} ({groups.kept.length})</h4>
                {#if groups.kept.length}{@render rows(groups.kept, false)}{:else}<p class="muted">
                    Nothing from the last year.
                  </p>{/if}
              </div>
              <div>
                <h4>{groups.leftTitle} ({groups.left.length})</h4>
                {#if groups.left.length}{@render rows(groups.left, true)}{:else}<p class="muted">
                    Nothing left out.
                  </p>{/if}
              </div>
            </div>
            <p class="sr-only" role="status">
              {previewing
                ? "Updating the preview"
                : `${countLabel(groups.kept.length, "release")} ${groups.keptTitle.toLowerCase()}, ${countLabel(groups.left.length, "release")} ${groups.leftTitle.toLowerCase()}.`}
            </p>
          {/if}
        </section>
        {#if saveError}<p class="notice-error" role="alert">{saveError}</p>{/if}
      </div>
      <footer class="dialog-actions">
        <Dialog.Close class={buttonVariants({ variant: "text" })} disabled={saving}>Cancel</Dialog.Close>
        <Button disabled={saving || noKinds || unchanged} onclick={() => void save()}>
          {saving ? "Saving…" : "Save rule"}
        </Button>
      </footer>
    </Dialog.Content>
  </Dialog.Portal>
</Dialog.Root>

<style>
  :global(.release-rule-dialog) {
    --dialog-width: 40rem;
    display: grid;
    grid-template-rows: auto minmax(0, 1fr) auto;
    overflow: hidden;
  }
  .rule-body {
    display: grid;
    gap: var(--space-4);
    min-width: 0;
    overflow-y: auto;
    padding: var(--surface-gutter);
  }
  .rule-choices {
    display: grid;
    gap: var(--space-4);
    min-width: 0;
    margin: 0;
    padding: 0;
    border: 0;
  }
  .rule-choices:disabled {
    opacity: 0.6;
  }
  .rule-group {
    display: grid;
    gap: var(--space-2);
    min-width: 0;
  }
  .rule-group > strong,
  .rule-row strong {
    font-size: var(--text-sm);
    font-weight: 600;
  }
  .rule-group small,
  .rule-row small,
  .muted,
  .rule-preview header small {
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
    line-height: 1.5;
  }
  .rule-row {
    display: flex;
    align-items: center;
    justify-content: space-between;
    gap: var(--space-3);
    min-height: 44px;
    cursor: pointer;
  }
  .rule-row > span {
    display: grid;
    gap: 2px;
    min-width: 0;
    overflow-wrap: anywhere;
  }
  .rule-row.compact {
    font-size: var(--text-sm);
  }
  .rule-row + .rule-choices {
    padding-top: var(--space-4);
    border-top: 1px solid var(--color-edge);
  }
  .rule-kinds {
    display: flex;
    flex-wrap: wrap;
    gap: var(--space-1) var(--space-4);
  }
  .rule-check {
    display: flex;
    align-items: center;
    gap: var(--space-2);
    min-height: 44px;
    padding-inline: 0 var(--space-1);
    font-size: var(--text-sm);
    cursor: pointer;
  }
  .rule-warning {
    color: var(--danger) !important;
  }
  .rule-preview {
    display: grid;
    gap: var(--space-3);
    min-width: 0;
    padding-top: var(--space-4);
    border-top: 1px solid var(--color-edge);
  }
  .rule-preview header {
    display: flex;
    flex-wrap: wrap;
    align-items: baseline;
    justify-content: space-between;
    gap: var(--space-1) var(--space-3);
  }
  .rule-preview h3 {
    font-size: var(--text-sm);
    font-weight: 600;
  }
  .preview-groups {
    display: grid;
    grid-template-columns: repeat(2, minmax(0, 1fr));
    gap: var(--space-4);
    transition: opacity 150ms;
  }
  .preview-groups.stale {
    opacity: 0.6;
  }
  .preview-groups h4 {
    margin-bottom: var(--space-2);
    font-size: var(--text-xs);
    font-weight: 600;
    color: var(--color-ink-muted);
  }
  .preview-list {
    display: grid;
    gap: var(--space-2);
    list-style: none;
    margin: 0;
    padding: 0;
  }
  .preview-list li {
    display: grid;
    gap: 2px;
    min-width: 0;
    overflow-wrap: anywhere;
  }
  .preview-list strong {
    font-size: var(--text-sm);
    font-weight: 500;
  }
  .preview-list span {
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
  }
  .notice-error {
    margin: 0;
  }
  @media (max-width: 599px) {
    .preview-groups {
      grid-template-columns: minmax(0, 1fr);
    }
  }
</style>
