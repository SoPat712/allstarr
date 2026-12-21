<!--
  The songs of a mix, one row each: cover, title, artist and album, why it was picked, where it
  plays from and the song's actions. The mix panel and the Start a mix preview share it; the
  preview leaves out the actions and the source.
-->
<script lang="ts" module>
  export type MixFeedback = "moreLikeThis" | "notForMe" | "neverArtist" | "seasonal";
</script>

<script lang="ts">
  import { fade } from "svelte/transition";
  import type { MixSong } from "$lib/api";
  import { humanize } from "$lib/activity";
  import { artworkUrl } from "$lib/for-you";
  import MediaArtwork from "$lib/components/MediaArtwork.svelte";
  import ItemRow from "$lib/components/patterns/ItemRow.svelte";
  import OverflowMenu, { type MenuAction } from "$lib/components/patterns/OverflowMenu.svelte";

  let {
    songs,
    busy = false,
    preview = false,
    onfeedback,
  }: {
    songs: MixSong[];
    busy?: boolean;
    /** A short sample, as in Start a mix: no actions and no source. */
    preview?: boolean;
    onfeedback?: (row: MixSong, kind: MixFeedback, today?: boolean) => void;
  } = $props();

  const reduceMotion = () =>
    typeof window !== "undefined" && window.matchMedia("(prefers-reduced-motion: reduce)").matches;

  function playsFrom(source: string) {
    if (source === "library") return "Your library";
    if (source === "history") return "Your listening";
    if (source === "audiomuse") return "Similar sound";
    if (source === "services" || source === "service") return "Your services";
    return humanize(source);
  }

  function actions(row: MixSong): (MenuAction | null | undefined | false)[] {
    const recording = row.song.canonicalRecordingId;
    return [
      !!recording && {
        label: "Add to library…",
        onSelect: () => (window.location.hash = `#/library/to-library?recording=${encodeURIComponent(recording)}`),
      },
      onfeedback && {
        label: "More like this",
        submenu: [
          { label: "Today only", onSelect: () => onfeedback?.(row, "moreLikeThis", true) },
          { label: "Until I change it", onSelect: () => onfeedback?.(row, "moreLikeThis", false) },
        ],
      },
      onfeedback && { label: "Not for me", onSelect: () => onfeedback?.(row, "notForMe") },
      onfeedback && { label: "Don't play this artist", onSelect: () => onfeedback?.(row, "neverArtist") },
      onfeedback && { label: "Only in season", onSelect: () => onfeedback?.(row, "seasonal") },
    ];
  }
</script>

<ol class="mix-songs" aria-label="Songs">
  {#each songs as row, index (`${index}:${row.song.id}`)}
    <li out:fade={{ duration: reduceMotion() ? 0 : 160 }}>
      <ItemRow title={row.song.title} subtitle={`${row.song.artist}${row.song.album ? ` · ${row.song.album}` : ""}`}>
        {#snippet leading()}<MediaArtwork url={artworkUrl(row.song.id)} />{/snippet}
        {#snippet chips()}<small class="mix-reason">{row.reason}</small>{/snippet}
        {#snippet trailing()}{#if !preview}<span class="mix-source">{playsFrom(row.source)}</span>{/if}{/snippet}
        {#snippet menu()}{#if !preview && (onfeedback || row.song.canonicalRecordingId)}<OverflowMenu
              name={row.song.title}
              disabled={busy}
              items={actions(row)}
            />{/if}{/snippet}
      </ItemRow>
    </li>
  {/each}
</ol>

<style>
  .mix-songs {
    margin: 0;
    padding: 0;
    list-style: none;
  }
  /* The rows line up with the panel's other content. */
  .mix-songs :global(.item-row) {
    padding-inline: 0;
    background: transparent;
  }
  /* Each row sits alone in its list item, so the divider goes between the items. */
  .mix-songs li + li {
    border-top: 1px solid var(--color-edge);
  }
  .mix-source {
    max-width: 7rem;
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
    text-align: right;
    overflow-wrap: anywhere;
  }
  .mix-reason {
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
    overflow-wrap: anywhere;
  }
</style>
