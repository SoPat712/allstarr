<!-- Home tells administrators when an app built for Allstarr was turned away because the setting for them is off. -->
<script lang="ts">
  import { settings } from "$lib/api";
  import { recall, remember } from "$lib/browser-storage";
  import Notice from "$lib/components/patterns/Notice.svelte";
  import { Button } from "$lib/components/ui/button";
  import { toast } from "$lib/toasts";

  const hiddenKey = "allstarr.apps-turned-away-hidden";
  let hidden = $state(recall(hiddenKey) === "true");
  let busy = $state(false);

  async function allow() {
    if (busy) return;
    busy = true;
    try {
      await settings.save({ CLIENT_API_ENABLED: "true" });
      hidden = true;
      toast.success("Apps built for Allstarr can connect now.");
    } catch (cause) {
      toast.error(cause instanceof Error ? cause.message : "The setting could not be saved. Try again.");
    } finally {
      busy = false;
    }
  }
  function hide() {
    remember(hiddenKey, "true");
    hidden = true;
  }
</script>

{#if !hidden}
  <section aria-label="Apps built for Allstarr">
    <Notice title="An app built for Allstarr couldn't connect">
      Apps like Songbird need a setting that's off. Turn it on, then open the app again.
      {#snippet action()}<Button variant="outline" size="sm" disabled={busy} onclick={allow}>Turn it on</Button><Button
          variant="text"
          size="sm"
          disabled={busy}
          onclick={hide}
        >
          Not now
        </Button>{/snippet}
    </Notice>
  </section>
{/if}
