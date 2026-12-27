<script lang="ts" module>
  // Switching swaps the whole view, so the new switch takes focus back when the old one had it.
  let focusAfterSwitch = false;
</script>

<script lang="ts">
  import { onMount } from "svelte";
  import { goto } from "$app/navigation";
  import SegmentedNav from "./SegmentedNav.svelte";

  // Album links are Allstarr's own app API, which a Jellyfin server has and a Subsonic one doesn't.
  let { active, albums = false }: { active: "songs" | "artists" | "albums"; albums?: boolean } = $props();
  let root = $state<HTMLElement>();

  function change(id: string) {
    if (id === active) return;
    focusAfterSwitch = root?.contains(document.activeElement) ?? false;
    void goto(id === "songs" ? "#/library/matches" : `#/library/matches?view=${id}`, {
      keepFocus: true,
      noScroll: true,
    });
  }

  onMount(() => {
    if (!focusAfterSwitch) return;
    focusAfterSwitch = false;
    root?.querySelector<HTMLElement>('[aria-selected="true"]')?.focus();
  });
</script>

<span class="match-kind-switch" bind:this={root}>
  <SegmentedNav
    variant="segments"
    class="match-kind"
    label="What to match"
    {active}
    onchange={change}
    items={[
      { id: "songs", label: "Songs" },
      { id: "artists", label: "Artists" },
      ...(albums ? [{ id: "albums", label: "Albums" }] : []),
    ]}
  />
</span>

<style>
  .match-kind-switch {
    display: contents;
  }
</style>
