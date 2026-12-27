<script lang="ts">
  import MappingView from "./MappingView.svelte";

  // Artist and album links are an administrator's tool; listeners only review their songs, so those views load only
  // when opened.
  let {
    view = "",
    administrator = false,
    backend = "",
    initialSearch = "",
    initialReview = "",
    initialArtist = "",
    initialAlbum = "",
  }: {
    view?: string;
    administrator?: boolean;
    backend?: string;
    initialSearch?: string;
    initialReview?: string;
    initialArtist?: string;
    initialAlbum?: string;
  } = $props();
  const albums = $derived(administrator && backend === "Jellyfin");
  const loadArtists = () => Promise.all([import("./LinkReviewView.svelte"), import("$lib/artist-links")]);
  const loadAlbums = () => Promise.all([import("./LinkReviewView.svelte"), import("$lib/album-links")]);
</script>

{#if administrator && view === "artists"}{#await loadArtists() then [{ default: LinkReviewView }, { artistReview }]}<LinkReviewView
      review={artistReview}
      {albums}
      {initialSearch}
      initialId={initialArtist}
    />{/await}
{:else if albums && view === "albums"}{#await loadAlbums() then [{ default: LinkReviewView }, { albumReview }]}<LinkReviewView
      review={albumReview}
      {albums}
      {initialSearch}
      initialId={initialAlbum}
    />{/await}
{:else}<MappingView {initialSearch} {initialReview} {administrator} {albums} />{/if}
