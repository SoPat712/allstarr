<!--
  The one "⋯" menu. Every row or card with extra actions uses it, so the trigger, its name
  ("Actions for …"), the menu placement and the destructive style are the same everywhere.
-->
<script lang="ts" module>
  export type MenuAction = {
    label: string;
    /** Not needed for an item that opens a submenu. */
    onSelect?: () => void;
    disabled?: boolean;
    /** Removes or stops something: shown in the danger colour, last in the menu. */
    destructive?: boolean;
    /** A short line under the label, e.g. why the action is unavailable. */
    hint?: string;
    href?: string;
    /** Opens a submenu of these choices instead of acting, e.g. "More like this" → "Today only". */
    submenu?: MenuAction[];
    /** Groups a long menu: a line is drawn where one section ends and the next begins. Never shown as text. */
    section?: string;
  };
</script>

<script lang="ts">
  import { ChevronRight, MoreHorizontal } from "@lucide/svelte";
  import { DropdownMenu } from "$lib/components/ui/dropdown-menu";

  let {
    name,
    items,
    disabled = false,
    open = $bindable(false),
  }: {
    /** What the actions are for; the button is read as "Actions for {name}". */
    name: string;
    items: (MenuAction | false | null | undefined)[];
    disabled?: boolean;
    open?: boolean;
  } = $props();

  const visible = $derived(items.filter((item): item is MenuAction => Boolean(item)));
  const ordered = $derived([...visible.filter(item => !item.destructive), ...visible.filter(item => item.destructive)]);
</script>

{#snippet label(item: MenuAction)}<span class="overflow-item">
    <span>{item.label}</span>
    {#if item.hint}<small>{item.hint}</small>{/if}
  </span>{/snippet}

{#snippet entry(item: MenuAction)}<DropdownMenu.Item
    class={`bits-menu-item ${item.destructive ? "danger-item" : ""}`}
    disabled={item.disabled}
    onSelect={() => (item.href ? window.location.assign(item.href) : item.onSelect?.())}
  >
    {@render label(item)}
  </DropdownMenu.Item>{/snippet}

<DropdownMenu.Root bind:open>
  <DropdownMenu.Trigger class="icon-button overflow-trigger" aria-label={`Actions for ${name}`} {disabled}>
    <MoreHorizontal size={18} aria-hidden="true" />
  </DropdownMenu.Trigger>
  <DropdownMenu.Portal>
    <DropdownMenu.Content preventScroll={false} align="end" class="bits-menu overflow-menu">
      {#each ordered as item, index (item.label)}
        {#if index > 0 && (item.section !== ordered[index - 1].section || (item.destructive && !ordered[index - 1].destructive))}<DropdownMenu.Separator
            class="bits-menu-separator"
          />{/if}
        {#if item.submenu?.length}<DropdownMenu.Sub>
            <DropdownMenu.SubTrigger class="bits-menu-item overflow-more" disabled={item.disabled}>
              {@render label(item)}
              <ChevronRight size={16} aria-hidden="true" />
            </DropdownMenu.SubTrigger>
            <DropdownMenu.Portal>
              <DropdownMenu.SubContent class="bits-menu overflow-menu">
                {#each item.submenu as choice (choice.label)}{@render entry(choice)}{/each}
              </DropdownMenu.SubContent>
            </DropdownMenu.Portal>
          </DropdownMenu.Sub>{:else}{@render entry(item)}{/if}
      {/each}
    </DropdownMenu.Content>
  </DropdownMenu.Portal>
</DropdownMenu.Root>

<style>
  /* A long label or hint wraps inside a menu no wider than the window allows. */
  :global(.bits-menu.overflow-menu) {
    max-width: min(24rem, calc(100vw - 2rem));
  }
  .overflow-item {
    display: grid;
    min-width: 0;
    gap: 2px;
    overflow-wrap: anywhere;
  }
  /* An entry that opens more choices says so with an arrow at its far edge. */
  :global(.bits-menu-item.overflow-more) {
    justify-content: space-between;
    gap: var(--space-3);
  }
  :global(.bits-menu-item.overflow-more > svg) {
    flex: none;
    color: var(--color-ink-muted);
  }
  :global(.bits-menu-separator) {
    height: 1px;
    margin: var(--space-1) 0;
    background: var(--color-edge);
  }
  .overflow-item small {
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
  }
</style>
