<script lang="ts">
  import { onMount } from "svelte";
  import { home, settings, type ConfigSection } from "$lib/api";
  import ConnectCard from "$lib/components/ConnectCard.svelte";
  import SettingsFields from "$lib/components/SettingsFields.svelte";
  import ErrorState from "$lib/components/patterns/ErrorState.svelte";
  import RowsSkeleton from "$lib/components/patterns/RowsSkeleton.svelte";
  import SongbirdCard from "$lib/components/SongbirdCard.svelte";

  // The same settings and card as Settings, Apps: the address music apps use, whether apps built for Allstarr may
  // connect (they need Jellyfin), and what to type into an app.
  let section = $state<ConfigSection | null>(null);
  let config = $state<Record<string, unknown> | null>(null);
  let error = $state("");

  async function load() {
    error = "";
    try {
      const [schema, values] = await Promise.all([home.schema(), settings.config()]);
      const fields = (schema.configSections ?? [])
        .flatMap(item => item.fields)
        .filter(
          item =>
            item.key === "PUBLIC_LISTENER_URL" ||
            (item.key === "CLIENT_API_ENABLED" && schema.activeBackend === "Jellyfin"),
        )
        .toSorted((a, b) => b.key.localeCompare(a.key));
      section = { id: "connecting", label: "Connecting", fields };
      config = values;
    } catch (cause) {
      error = cause instanceof Error ? cause.message : "The address for music apps could not be loaded.";
    }
  }
  onMount(() => void load());
</script>

<div class="settings-stack">
  {#if error}<ErrorState
      administrator
      title="The address for music apps needs attention"
      detail={error}
      onretry={load}
    />{:else if !section || !config}<RowsSkeleton count={2} />
  {:else}
    {#if section.fields.length}<SettingsFields {section} {config} onChanged={load} />{/if}
    {#if section.fields.some(item => item.key === "CLIENT_API_ENABLED")}<SongbirdCard />{/if}
    <ConnectCard administrator revision={config} onsaved={load} />
  {/if}
</div>
