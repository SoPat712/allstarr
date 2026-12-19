<script lang="ts">
  import MappingView from "./MappingView.svelte";

  // Artist links are an administrator's tool; listeners only review their songs, so the artist view loads only when opened.
  let {
    view = "",
    administrator = false,
    initialSearch = "",
    initialReview = "",
    initialArtist = "",
  }: {
    view?: string;
    administrator?: boolean;
    initialSearch?: string;
    initialReview?: string;
    initialArtist?: string;
  } = $props();
</script>

{#if administrator && view === "artists"}{#await import("./ArtistLinksView.svelte") then { default: ArtistLinksView }}<ArtistLinksView
      {initialSearch}
      {initialArtist}
    />{/await}
{:else}<MappingView {initialSearch} {initialReview} {administrator} />{/if}
