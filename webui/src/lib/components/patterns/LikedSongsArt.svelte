<script lang="ts">
  import { Heart } from "@lucide/svelte";

  // A service's saved-songs collection has no cover of its own; this is the one everywhere shows for it.
  let { class: className = "" }: { class?: string } = $props();
</script>

<span class={`media-art liked-songs-art ${className}`} aria-hidden="true">
  <Heart fill="currentColor" strokeWidth={0} />
</span>

<style>
  .liked-songs-art {
    display: grid;
    place-items: center;
    overflow: hidden;
    border-radius: var(--radius-sm);
    background: linear-gradient(135deg, #4b1fe0 0%, #7a5cf0 45%, #b9e4d6 100%);
    color: #fff;
  }

  .liked-songs-art :global(svg) {
    width: 45%;
    height: 45%;
  }
</style>
