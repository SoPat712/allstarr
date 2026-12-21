<script lang="ts">
  import { X } from "@lucide/svelte";
  import { releaseInbox, type FollowedReleaseLabel, type FollowedReleaseLabelStatus } from "$lib/api";
  import { labelStatus } from "$lib/release-follows";
  import { toast } from "$lib/toasts";
  import { Button, buttonVariants } from "$lib/components/ui/button";
  import { Dialog } from "$lib/components/ui/dialog";
  import SearchField from "$lib/components/SearchField.svelte";
  import RowsSkeleton from "$lib/components/patterns/RowsSkeleton.svelte";
  import ErrorState from "$lib/components/patterns/ErrorState.svelte";

  let {
    open = $bindable(false),
    labels,
    loading = false,
    error = "",
    onretry,
    onchanged,
    administrator = false,
  }: {
    open: boolean;
    labels: FollowedReleaseLabelStatus[];
    administrator?: boolean;
    loading?: boolean;
    error?: string;
    onretry: () => Promise<void>;
    onchanged: () => Promise<void>;
  } = $props();
  let query = $state(""),
    found = $state<FollowedReleaseLabel[]>([]),
    searching = $state(false),
    searchError = $state("");
  let busy = $state("");
  let searchRequest = 0;
  const followed = (id: string) => labels.some(item => item.label.musicBrainzLabelId === id);
  const detail = (label: FollowedReleaseLabel) => [label.country, label.disambiguation].filter(Boolean).join(" · ");
  // Searches MusicBrainz once typing pauses; an older answer is dropped when the search has moved on.
  $effect(() => {
    const value = query.trim();
    if (value.length < 2) {
      found = [];
      searching = false;
      searchError = "";
      return;
    }
    searching = true;
    const request = ++searchRequest;
    const timer = setTimeout(async () => {
      try {
        const next = await releaseInbox.searchLabels(value);
        if (request === searchRequest) {
          found = next;
          searchError = "";
        }
      } catch {
        if (request === searchRequest) {
          found = [];
          searchError = "MusicBrainz didn't answer. Try again in a moment.";
        }
      } finally {
        if (request === searchRequest) searching = false;
      }
    }, 350);
    return () => clearTimeout(timer);
  });
  async function follow(label: FollowedReleaseLabel) {
    if (busy) return;
    busy = label.musicBrainzLabelId;
    try {
      await releaseInbox.followLabel(label);
      toast.success(`Following ${label.name}`);
      await onchanged();
    } catch {
      toast.error(`${label.name} could not be followed. Try again.`);
    } finally {
      busy = "";
    }
  }
  async function unfollow(label: FollowedReleaseLabel) {
    if (busy) return;
    busy = label.musicBrainzLabelId;
    try {
      await releaseInbox.unfollowLabel(label.musicBrainzLabelId);
      toast.success(`Unfollowed ${label.name}`);
      await onchanged();
    } catch {
      toast.error(`${label.name} could not be unfollowed. Try again.`);
    } finally {
      busy = "";
    }
  }
</script>

<Dialog.Root bind:open>
  <Dialog.Portal>
    <Dialog.Overlay class="dialog-overlay" />
    <Dialog.Content class="source-dialog release-labels-dialog">
      <header>
        <div>
          <Dialog.Title>Followed labels ({labels.length})</Dialog.Title><Dialog.Description>
            New releases on these record labels, found through MusicBrainz, join your inbox.
          </Dialog.Description>
        </div>
        <Dialog.Close class="icon-button" aria-label="Close followed labels">
          <X size={18} aria-hidden="true" />
        </Dialog.Close>
      </header>
      <div class="labels-body">
        <SearchField
          bind:value={query}
          label="Find a label to follow"
          placeholder="Find a label to follow"
          hiddenLabel
        />
        {#if query.trim().length >= 2}
          <ul class="label-list found-labels" aria-label="Labels found">
            {#each found as label (label.musicBrainzLabelId)}
              <li>
                <span class="label-copy">
                  <strong>{label.name}</strong>{#if detail(label)}<small>{detail(label)}</small>{/if}
                </span>
                <Button
                  variant="secondary"
                  disabled={followed(label.musicBrainzLabelId) || Boolean(busy)}
                  aria-label={followed(label.musicBrainzLabelId) ? `Following ${label.name}` : `Follow ${label.name}`}
                  onclick={() => void follow(label)}
                >
                  {followed(label.musicBrainzLabelId) ? "Following" : "Follow"}
                </Button>
              </li>
            {:else}
              <li>
                <span class="label-copy">
                  <small role="status">{searching ? "Searching…" : searchError || "No labels found."}</small>
                </span>
              </li>
            {/each}
          </ul>
        {/if}
        {#if loading}<RowsSkeleton count={2} label="Loading followed labels" />
        {:else if error}<ErrorState {administrator} title="Couldn't load your labels" detail={error} {onretry} />
        {:else if labels.length}
          <ul class="label-list" aria-label="Labels you follow">
            {#each labels as item (item.label.musicBrainzLabelId)}
              <li>
                <span class="label-copy"><strong>{item.label.name}</strong><small>{labelStatus(item)}</small></span>
                <Button
                  variant="text"
                  class="destructive"
                  disabled={Boolean(busy)}
                  aria-label={`Unfollow ${item.label.name}`}
                  onclick={() => void unfollow(item.label)}
                >
                  Unfollow
                </Button>
              </li>
            {/each}
          </ul>
        {:else}<p class="muted">
            You aren't following any labels yet. Labels are checked once a day for official releases from the last two
            months.
          </p>{/if}
      </div>
      <footer class="dialog-actions">
        <Dialog.Close class={buttonVariants({ variant: "secondary" })}>Done</Dialog.Close>
      </footer>
    </Dialog.Content>
  </Dialog.Portal>
</Dialog.Root>

<style>
  .labels-body {
    display: grid;
    gap: var(--space-4);
    overflow-y: auto;
    padding: var(--surface-gutter);
  }
  .label-list {
    display: grid;
    gap: var(--space-3);
    list-style: none;
    padding: 0;
    margin: 0;
  }
  .label-list li {
    display: flex;
    align-items: center;
    justify-content: space-between;
    gap: var(--space-3);
    min-height: 44px;
  }
  .label-copy {
    display: grid;
    gap: 2px;
    min-width: 0;
    overflow-wrap: anywhere;
  }
  .label-copy strong {
    font-size: var(--text-sm);
    font-weight: 600;
  }
  .label-copy small,
  .muted {
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
    line-height: 1.5;
  }
  .found-labels {
    padding-bottom: var(--space-4);
    border-bottom: 1px solid var(--color-edge);
  }
  .label-list :global(.destructive) {
    color: var(--danger);
  }
  .label-list :global(button) {
    flex: none;
    min-height: 44px;
  }
</style>
