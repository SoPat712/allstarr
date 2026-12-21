<script lang="ts">
  import { onMount } from "svelte";
  import { releaseInbox, type FollowedReleaseArtist, type ReleaseArtistCandidate } from "$lib/api";
  import { Button } from "$lib/components/ui/button";
  import AppDialog from "$lib/components/patterns/AppDialog.svelte";
  import Notice from "$lib/components/patterns/Notice.svelte";
  import ChoiceGroup from "$lib/components/patterns/ChoiceGroup.svelte";
  import MediaArtwork from "$lib/components/MediaArtwork.svelte";
  import UiIcon from "$lib/components/UiIcon.svelte";
  import ErrorState from "$lib/components/patterns/ErrorState.svelte";
  import RowsSkeleton from "$lib/components/patterns/RowsSkeleton.svelte";

  let {
    open = $bindable(false),
    artist,
    reason = "",
    onsave,
    administrator = false,
  }: {
    open: boolean;
    artist: FollowedReleaseArtist;
    reason?: string;
    administrator?: boolean;
    onsave: (providerId: string | null, artistId: string | null) => Promise<void>;
  } = $props();
  let current = $state<FollowedReleaseArtist | null>(null),
    candidates = $state<ReleaseArtistCandidate[]>([]);
  let currentChoice = $state<ReleaseArtistCandidate | null>(null);
  let loading = $state(true),
    saving = $state(false),
    loadError = $state(""),
    saveError = $state("");
  let selection = $state("");
  let disposed = false;
  const candidateKey = (candidate: { providerId: string; artistId: string }) =>
    JSON.stringify([candidate.providerId, candidate.artistId]);
  const currentKey = $derived(current?.providerId === "jellyfin" ? "none" : current ? candidateKey(current) : "");
  const currentCandidate = $derived(
    currentChoice ?? candidates.find(candidate => candidateKey(candidate) === currentKey),
  );
  const extraCurrent = $derived(
    currentChoice && !candidates.some(candidate => candidateKey(candidate) === currentKey) ? currentChoice : null,
  );
  const selected = $derived(
    candidates.find(candidate => candidateKey(candidate) === selection) ??
      (currentChoice && candidateKey(currentChoice) === selection ? currentChoice : undefined),
  );
  // The current choice comes first when the search didn't find it again; "None of these" is always last.
  const choices = $derived([
    ...[...(extraCurrent ? [extraCurrent] : []), ...candidates].map(candidate => ({
      value: candidateKey(candidate),
      label: `${candidate.displayName} on ${candidate.serviceName}`,
      candidate: candidate as ReleaseArtistCandidate | null,
      current: candidate === extraCurrent || currentKey === candidateKey(candidate),
    })),
    { value: "none", label: "None of these", candidate: null, current: currentKey === "none" },
  ]);
  const currentName = $derived(
    currentKey === "none"
      ? "None of these"
      : `${currentCandidate?.displayName ?? current?.displayName ?? artist.displayName}${currentCandidate ? ` · ${currentCandidate.serviceName}` : ""}`,
  );

  async function loadCandidates() {
    if (!artist.libraryArtistId) return;
    loading = true;
    loadError = "";
    try {
      const result = await releaseInbox.artistCandidates(artist.libraryArtistId);
      if (disposed) return;
      current = result.artist;
      candidates = result.candidates;
      currentChoice = result.currentChoice ?? null;
      selection = current.providerId === "jellyfin" ? "none" : candidateKey(current);
    } catch {
      if (!disposed) loadError = "Artists could not be loaded. Try again.";
    } finally {
      if (!disposed) loading = false;
    }
  }
  async function save() {
    if (saving || loading || (selection !== "none" && !selected)) return;
    saving = true;
    saveError = "";
    try {
      await onsave(selected?.providerId ?? null, selected?.artistId ?? null);
      if (!disposed) open = false;
    } catch {
      if (!disposed) saveError = "Your choice could not be saved. Try again.";
    } finally {
      if (!disposed) saving = false;
    }
  }
  onMount(() => {
    void loadCandidates();
    return () => {
      disposed = true;
    };
  });
</script>

<AppDialog
  bind:open
  nested
  title="Choose the right artist"
  description={`Find ${artist.displayName} on a music service to check their new releases.`}
  closeLabel="Close artist choices"
  busy={saving}
  dismissible={!saving}
>
  {#if reason}<p class="choice-reason">{reason}</p>{/if}
  {#if loading}<RowsSkeleton count={3} label="Loading artist choices" />
  {:else if loadError}<ErrorState
      {administrator}
      title="Couldn't load artists"
      detail={loadError}
      onretry={loadCandidates}
    />
  {:else}
    <p class="current-choice">Current choice: <strong>{currentName}</strong></p>
    {#if !candidates.length}<p class="choice-reason">
        No matching artists were found on your connected music services.
      </p>{/if}
    <ChoiceGroup
      class="artist-options"
      label="Artist choices"
      hideLabel
      options={choices}
      bind:value={selection}
      disabled={saving}
      onchange={() => (saveError = "")}
    >
      {#snippet media(option)}{#if option.candidate}<MediaArtwork
            url={option.candidate.imageUrl}
            class="candidate-art"
          />{/if}{/snippet}
      {#snippet body(option)}<span class="candidate-copy">
          {#if option.candidate}<strong>{option.candidate.displayName}</strong><span class="candidate-service">
              {option.candidate.serviceName}
            </span>
            {#if option.candidate.hints.length}<span class="candidate-hints">
                {option.candidate.hints.join(" · ")}
              </span>{/if}
          {:else}<strong>None of these</strong><span class="candidate-hints">
              Keep this artist library-only, without release checks.
            </span>{/if}
          {#if option.current}<span class="current-mark"><UiIcon name="check" size={16} />Current choice</span>{/if}
        </span>{/snippet}
    </ChoiceGroup>
    {#if saveError}<Notice tone="error" urgent>{saveError}</Notice>{/if}
  {/if}
  {#snippet footer()}<Button variant="text" disabled={saving} onclick={() => (open = false)}>Cancel</Button>
    <Button
      disabled={loading || Boolean(loadError) || saving || (selection !== "none" && !selected)}
      onclick={() => void save()}
    >
      {saving ? "Saving…" : "Save choice"}
    </Button>{/snippet}
</AppDialog>

<style>
  .choice-reason,
  .current-choice {
    margin: 0;
    color: var(--color-ink-muted);
    font-size: var(--text-sm);
    line-height: 1.5;
    overflow-wrap: anywhere;
  }
  .current-choice strong {
    color: var(--color-ink);
    font-weight: 600;
  }
  /* Artists are round, as everywhere else in the dashboard. */
  :global(.artist-options .candidate-art) {
    border-radius: 50%;
    overflow: hidden;
  }
  .candidate-copy {
    display: grid;
    gap: var(--space-1);
    min-width: 0;
    overflow-wrap: anywhere;
  }
  .candidate-copy strong {
    font-size: var(--text-sm);
    font-weight: 600;
  }
  .candidate-service,
  .candidate-hints {
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
    line-height: 1.5;
  }
  .current-mark {
    display: flex;
    align-items: center;
    gap: var(--space-1);
    color: var(--color-signal-text);
    font-size: var(--text-xs);
  }
</style>
