<!--
  Lies on a song's cover and plays half a minute of the library's own file. Put it beside the cover in an element with
  `relative inline-grid flex-none`. Hearing a clip isn't a play: it is not recorded or scrobbled.
-->
<script lang="ts">
  import { onDestroy } from "svelte";
  import { LoaderCircle, Play, Square } from "@lucide/svelte";
  import { toast } from "$lib/toasts";
  import { songClip } from "$lib/song-clip.svelte";

  /** `itemId` is the song's id in the media server's library. */
  let { itemId, title }: { itemId: string; title: string } = $props();

  const status = $derived(songClip.stateOf(itemId));

  async function toggle() {
    if (!(await songClip.toggle(itemId))) toast.error(`${title} couldn't be played. Try again in a moment.`);
  }

  onDestroy(() => {
    if (songClip.itemId === itemId) songClip.stop();
  });
</script>

<button
  type="button"
  class="song-clip"
  data-state={status}
  aria-label={status === "idle" ? `Play a clip of ${title}` : `Stop ${title}`}
  title={status === "idle" ? "Play 30 seconds" : "Stop"}
  onclick={event => {
    event.stopPropagation();
    void toggle();
  }}
>
  <span class="song-clip-icon">
    {#if status === "loading"}<LoaderCircle class="refresh-spinning" aria-hidden="true" />
    {:else if status === "playing"}<Square fill="currentColor" aria-hidden="true" />
    {:else}<Play fill="currentColor" aria-hidden="true" />{/if}
  </span>
  {#if status === "playing"}<span class="song-clip-progress" style:width={`${songClip.progress * 100}%`}></span>{/if}
</button>

<style>
  .song-clip {
    position: absolute;
    inset: 0;
    display: grid;
    overflow: hidden;
    padding: 0;
    border: 0;
    border-radius: var(--radius-sm);
    background: transparent;
    cursor: pointer;
    place-items: center;
  }

  /* On a touch screen the cover is smaller than a finger; the button reaches past it. */
  .song-clip::before {
    position: absolute;
    inset: 50% auto auto 50%;
    width: max(100%, 2.75rem);
    height: max(100%, 2.75rem);
    content: "";
    transform: translate(-50%, -50%);
  }

  /* In a corner, so the cover stays visible; in the middle and larger once it is pointed at or plays. */
  .song-clip-icon {
    display: grid;
    width: 1.25rem;
    height: 1.25rem;
    border-radius: 999px;
    margin: 0 0.125rem 0.125rem 0;
    background: rgb(0 0 0 / 0.72);
    color: #fff;
    place-items: center;
    place-self: end;
  }

  .song-clip-icon > :global(svg) {
    width: 0.6875rem;
    height: 0.6875rem;
  }

  .song-clip:is(:hover, :focus-visible) .song-clip-icon,
  .song-clip:not([data-state="idle"]) .song-clip-icon {
    width: 1.625rem;
    height: 1.625rem;
    margin: 0;
    background: var(--color-signal);
    color: var(--color-on-signal);
    place-self: center;
  }

  .song-clip:is(:hover, :focus-visible) .song-clip-icon > :global(svg),
  .song-clip:not([data-state="idle"]) .song-clip-icon > :global(svg) {
    width: 0.875rem;
    height: 0.875rem;
  }

  .song-clip-progress {
    position: absolute;
    inset: auto auto 0 0;
    height: 3px;
    background: var(--color-signal);
  }
</style>
