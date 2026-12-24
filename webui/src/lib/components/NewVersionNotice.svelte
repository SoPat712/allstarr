<!-- The quiet line on Home that says a newer Allstarr is out. Administrators only; "Not now" hides that version for good. -->
<script lang="ts">
  import { onMount } from "svelte";
  import Notice from "$lib/components/patterns/Notice.svelte";
  import { Button } from "$lib/components/ui/button";
  import { newVersion, type NewVersion } from "$lib/new-version";
  import { toast } from "$lib/toasts";

  let status = $state<NewVersion | null>(null),
    busy = $state(false);

  onMount(() => {
    // Home says nothing when the version can't be read; Settings, Health shows the same facts.
    void newVersion
      .get()
      .then(value => {
        status = value;
      })
      .catch(() => {});
  });

  async function hide() {
    if (busy || !status?.newest) return;
    busy = true;
    try {
      status = await newVersion.hide(status.newest);
    } catch (cause) {
      toast.error(cause instanceof Error ? cause.message : "The notice could not be hidden. Try again.");
    } finally {
      busy = false;
    }
  }
</script>

{#if status?.notice}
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
