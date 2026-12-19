<script lang="ts">
  import { Button } from "$lib/components/ui/button";
  import { onMount } from "svelte";
  import { setupAccess } from "$lib/access-api";
  // "new": access was never given (a fresh install, one set up without scan access, or an upgrade before its import);
  // "broken": saved access stopped working.
  let missing = $state<"" | "new" | "broken">("");
  onMount(() => {
    let active = true;
    void setupAccess
      .backend()
      .then(({ settings }) => {
        if (active)
          missing =
            !settings.supported || (settings.configured && !settings.needsReview)
              ? ""
              : settings.connectionSaved && settings.configured
                ? "broken"
                : "new";
      })
      .catch(() => {});
    return () => {
      active = false;
    };
  });
</script>

{#if missing}
  <div class="degraded-banner" role="status">
    <span aria-hidden="true">!</span>
    {#if missing === "new"}
      <p>
        <strong>Allstarr can't scan your library or sync playlists yet.</strong> Finish setup to give it access to your media
        server. Music apps already work.
      </p>
      <Button variant="secondary" href="#/settings/setup">Open setup</Button>
    {:else}
      <p>
        <strong>Media-server access needs attention.</strong> Restore access to resume playlist sync and library scans.
      </p>
      <Button variant="secondary" href="#/settings/people">Open media-server access</Button>
    {/if}
  </div>
{/if}
