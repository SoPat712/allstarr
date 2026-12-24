<!-- The quiet line on Home that says a newer Allstarr is out. Administrators only; "Not now" hides that version for good. -->
<script lang="ts">
  import Notice from "$lib/components/patterns/Notice.svelte";
  import { Button } from "$lib/components/ui/button";
  import { newVersion, type NewVersion } from "$lib/new-version";
  import { toast } from "$lib/toasts";

  // Comes with Home's overview, and is missing when the version can't be read; Settings, Health shows the same facts.
  let { status }: { status?: NewVersion | null } = $props();
  let busy = $state(false),
    // An overview asked for just before "Not now" may still arrive with the notice on.
    hidden = $state("");

  async function hide() {
    if (busy || !status?.newest) return;
    busy = true;
    try {
      const version = status.newest;
      await newVersion.hide(version);
      hidden = version;
    } catch (cause) {
      toast.error(cause instanceof Error ? cause.message : "The notice could not be hidden. Try again.");
    } finally {
      busy = false;
    }
  }
</script>

{#if status?.notice && status.newest !== hidden}
  <section aria-label="New version">
    <Notice title={`Allstarr ${status.newest} is out`}>
      This server runs {status.running}. Update it whenever it suits you.
      {#snippet action()}<Button
          variant="outline"
          size="sm"
          href={status?.newestUrl ?? undefined}
          target="_blank"
          rel="noreferrer"
        >
          Release notes
        </Button><Button variant="text" size="sm" disabled={busy} onclick={hide}>Not now</Button>{/snippet}
    </Notice>
  </section>
{/if}
