<script lang="ts">
  import SourcesView from "$lib/components/SourcesView.svelte";
  import "$lib/components/settings-surface.css";
  import SegmentedNav from "$lib/components/SegmentedNav.svelte";

  let {
    section = "services",
    administrator,
    backend = "",
    currentUserId = "",
    initialSource = "",
    initialSection = "data",
    initialConnect = false,
    serviceId = "",
    from = "",
    focusAccount = "",
  }: {
    section?: string;
    administrator: boolean;
    backend?: string;
    currentUserId?: string;
    initialSource?: string;
    initialSection?: string;
    initialConnect?: boolean;
    serviceId?: string;
    from?: string;
    focusAccount?: string;
  } = $props();
</script>

<section class="settings-workspace integrations-workspace settings-surface">
  <SegmentedNav
    variant="tabs"
    class="route-tabs"
    label="Source sections"
    active={section === "accounts" || from === "accounts" || initialSection === "playlist-editing"
      ? "accounts"
      : "services"}
    items={[
      { id: "services", label: administrator ? "Services" : "Available services", href: "#/sources/services" },
      { id: "accounts", label: administrator ? "Accounts" : "My accounts", href: "#/sources/accounts" },
    ]}
  />
  <SourcesView
    mode={section === "accounts" ? "accounts" : "services"}
    {administrator}
    {backend}
    {currentUserId}
    {initialSource}
    {initialSection}
    {initialConnect}
    {serviceId}
    {from}
    {focusAccount}
  />
  {#if administrator && section === "accounts" && !serviceId && !initialSource && !initialConnect}
    {#await import("$lib/components/SharedProviderHearts.svelte") then { default: SharedProviderHearts }}<SharedProviderHearts
        {administrator}
      />{/await}
  {/if}
</section>
