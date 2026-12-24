<!-- Settings, Health: the running and the newest version with their release notes, and the switch for the daily check. -->
<script lang="ts">
  import { onMount } from "svelte";
  import type { ConfigSection } from "$lib/api";
  import SettingsFields from "$lib/components/SettingsFields.svelte";
  import { Button } from "$lib/components/ui/button";
  import { newVersion, type NewVersion } from "$lib/new-version";

  let {
    section,
    config,
    scope,
    onChanged,
  }: {
    section: ConfigSection;
    config: Record<string, unknown>;
    scope: "everyone" | null;
    onChanged: () => void | Promise<void>;
  } = $props();

  let status = $state<NewVersion | null>(null);
  const newest = $derived(
    !status?.enabled
      ? "Not checked while this is off."
      : status.newest
        ? `${status.newest}${status.newer ? "" : " · nothing newer than yours"}`
        : "Not known yet. Allstarr asks once a day.",
  );

  async function load() {
    // The switch still works when the versions can't be read.
    status = await newVersion.get().catch(() => null);
  }
  onMount(() => {
    void load();
  });
</script>

{#snippet version(title: string, value: string, name: string | null, url: string | null)}
  <div class="settings-row">
    <div><strong>{title}</strong> <small>{value}</small></div>
    {#if name && url}<Button
        variant="text"
        href={url}
        target="_blank"
        rel="noreferrer"
        aria-label={`Release notes for ${name}`}
      >
        Release notes
      </Button>{/if}
  </div>
{/snippet}

<SettingsFields
  {section}
  {config}
  {scope}
  onChanged={async () => {
    await onChanged();
    await load();
  }}
>
  {#snippet footer()}
    {#if status}
      {@render version("Running version", status.running, status.running, status.runningUrl)}
      {@render version("Newest version", newest, status.newest, status.newestUrl)}
    {/if}
  {/snippet}
</SettingsFields>
