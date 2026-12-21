<script lang="ts">
  import { tick } from "svelte";
  import type { Component } from "svelte";
  import { slideIndicator } from "$lib/slide-indicator";
  import { scrollEdges, unfadedBounds } from "$lib/scroll-edges";

  type Item = { id: string; label: string; href?: string; count?: number; icon?: Component<any> };

  let {
    items,
    active,
    label,
    variant = "tabs",
    class: className = "",
    onchange,
  }: {
    items: readonly Item[];
    active: string;
    label: string;
    variant?: "tabs" | "segments";
    class?: string;
    onchange?: (id: string) => void;
  } = $props();
  let tablist = $state<HTMLElement>();
  const focusId = $derived(items.some(item => item.id === active) ? active : items[0]?.id);

  $effect(() => {
    if (variant !== "tabs" || !tablist) return;
    return slideIndicator(tablist, '[aria-selected="true"]').destroy;
  });

  // Keeps the selected tab fully in view inside a scrolling tab bar, clear of its faded edges.
  function revealSelected() {
    const selected = tablist?.querySelector<HTMLElement>('[aria-selected="true"]');
    if (!tablist || !selected) return;
    const bounds = unfadedBounds(tablist);
    const selectedBounds = selected.getBoundingClientRect();
    const next = selected.nextElementSibling?.matches('[role="tab"]')
      ? (selected.nextElementSibling as HTMLElement)
      : null;
    const nextBounds = next?.getBoundingClientRect();
    const end =
      nextBounds && nextBounds.right - selectedBounds.left <= bounds.width ? nextBounds.right : selectedBounds.right;
    if (selectedBounds.left < bounds.left)
      tablist.scrollTo({ left: tablist.scrollLeft - (bounds.left - selectedBounds.left) });
    else if (end > bounds.right) tablist.scrollTo({ left: tablist.scrollLeft + end - bounds.right });
  }

  $effect(() => {
    const selectedId = active;
    // Tabs that appear later (administrator sections) move the selected tab, so it is brought into view again.
    void items.map(item => item.id).join("\u0000");
    if (typeof document === "undefined") return;

    let cancelled = false;
    let frame = 0;
    void tick().then(() => {
      if (cancelled || active !== selectedId) return;
      frame = requestAnimationFrame(revealSelected);
    });

    return () => {
      cancelled = true;
      if (frame) cancelAnimationFrame(frame);
    };
  });

  // A narrower window, a rotated phone or a tab that grows can push the selected tab out of view as well.
  $effect(() => {
    if (!tablist || typeof ResizeObserver === "undefined") return;
    let frame = 0;
    const observer = new ResizeObserver(() => {
      if (frame) cancelAnimationFrame(frame);
      frame = requestAnimationFrame(revealSelected);
    });
    observer.observe(tablist);
    // A tab that widens later (a late font, a longer label) moves the selected tab without resizing the bar.
    void items.length;
    for (const tab of tablist.querySelectorAll<HTMLElement>('[role="tab"]')) observer.observe(tab);
    return () => {
      observer.disconnect();
      if (frame) cancelAnimationFrame(frame);
    };
  });

  function navigate(event: KeyboardEvent) {
    if (!["ArrowLeft", "ArrowRight", "Home", "End"].includes(event.key)) return;
    const tabs = [...(event.currentTarget as HTMLElement).querySelectorAll<HTMLElement>('[role="tab"]')];
    const current = tabs.indexOf(document.activeElement as HTMLElement);
    if (current < 0) return;
    event.preventDefault();
    const next =
      event.key === "Home"
        ? 0
        : event.key === "End"
          ? tabs.length - 1
          : (current + (event.key === "ArrowRight" ? 1 : -1) + tabs.length) % tabs.length;
    tabs[next].click();
    tabs[next].focus();
  }
</script>

{#snippet tabContent(item: Item)}
  {@const Icon = item.icon}
  {#if Icon}<Icon class="segmented-tab-icon" size={16} aria-hidden="true" />{/if}
  <span class="segmented-tab-label">{item.label}</span>
  {#if item.count !== undefined}<span class="segmented-tab-count">{item.count}</span>{/if}
{/snippet}

<nav class="segmented-nav" aria-label={label}>
  <div
    bind:this={tablist}
    class={`${variant === "tabs" ? "tabs" : "seg"} segmented-tabs ${className}`}
    role="tablist"
    tabindex="-1"
    style={`--tab-count:${items.length}`}
    onkeydown={navigate}
    use:scrollEdges
  >
    <!-- Keyed, so a tab that keeps focus stays the same element when administrator sections arrive later. -->
    {#each items as item (item.id)}
      {#if item.href}
        <!-- SvelteKit moves focus to the page after a link navigates; a tab keeps it, as a button tab does. -->
        <a
          href={item.href}
          role="tab"
          aria-selected={active === item.id}
          tabindex={focusId === item.id ? 0 : -1}
          data-sveltekit-keepfocus
        >
          {@render tabContent(item)}
        </a>
      {:else}
        <button
          type="button"
          role="tab"
          aria-selected={active === item.id}
          tabindex={focusId === item.id ? 0 : -1}
          onclick={() => onchange?.(item.id)}
        >
          {@render tabContent(item)}
        </button>
      {/if}
    {/each}
  </div>
</nav>

<style>
  @media (max-width: 899px) {
    .segmented-tabs[role="tablist"] > [role="tab"] {
      min-width: 44px;
      min-height: 44px;
    }
  }
</style>
