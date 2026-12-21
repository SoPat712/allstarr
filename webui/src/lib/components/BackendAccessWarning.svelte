<script lang="ts">
  import { Button } from "$lib/components/ui/button";
  import Notice from "$lib/components/patterns/Notice.svelte";
  import { onMount } from "svelte";
  import { setupAccess } from "$lib/access-api";
  // "new": access was never given (a fresh install, or one set up without scan access); "broken": saved access stopped
  // working, or version 2's access waits to be restored from the import.
  let missing = $state<"" | "new" | "broken">("");
  onMount(() => {
    let active = true;
    void (async () => {
      const { settings } = await setupAccess.backend();
      if (!settings.supported || (settings.configured && !settings.needsReview)) return;
      // Only an upgrade's import can hold access to restore, so the import is asked only when nothing is saved.
      const restorable =
        settings.connectionSaved &&
        !settings.configured &&
        (await import("$lib/api").then(({ settings: config }) => config.migrationStatus()).catch(() => null))
          ?.serviceAccessAvailable === true;
      if (active) missing = settings.connectionSaved && (settings.configured || restorable) ? "broken" : "new";
    })().catch(() => {});
    return () => {
      active = false;
    };
  });
</script>

{#if missing}
  <Notice
    tone="warn"
    class="backend-access-warning"
    title={missing === "new"
      ? "Allstarr can't scan your library or sync playlists yet."
      : "Media-server access needs attention."}
  >
    {missing === "new"
      ? "Finish setup to give it access to your media server. Music apps already work."
      : "Restore access to resume playlist sync and library scans."}
    {#snippet action()}{#if missing === "new"}<Button variant="secondary" href="#/settings/setup">
          Open setup
        </Button>{:else}<Button variant="secondary" href="#/settings/people">
          Open media-server access
        </Button>{/if}{/snippet}
  </Notice>
{/if}

<style>
  /* It sits above the page, so it keeps the gap the page content would leave. */
  :global(.notice.backend-access-warning) {
    margin-bottom: var(--space-4);
  }
</style>
