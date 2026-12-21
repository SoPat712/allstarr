<!--
  The one "⋯" menu. Every row or card with extra actions uses it, so the trigger, its name
  ("Actions for …"), the menu placement and the destructive style are the same everywhere.
-->
<script lang="ts" module>
  export type MenuAction = {
    label: string;
    onSelect: () => void;
    disabled?: boolean;
    /** Removes or stops something: shown in the danger colour, last in the menu. */
    destructive?: boolean;
    /** A short line under the label, e.g. why the action is unavailable. */
    hint?: string;
    href?: string;
  };
</script>

<script lang="ts">
  import { MoreHorizontal } from "@lucide/svelte";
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

<DropdownMenu.Root bind:open>
  <DropdownMenu.Trigger class="icon-button overflow-trigger" aria-label={`Actions for ${name}`} {disabled}>
    <MoreHorizontal size={18} aria-hidden="true" />
  </DropdownMenu.Trigger>
  <DropdownMenu.Portal>
    <DropdownMenu.Content preventScroll={false} align="end" class="bits-menu">
      {#each ordered as item, index (item.label)}
        {#if item.destructive && index > 0 && !ordered[index - 1].destructive}<DropdownMenu.Separator
            class="bits-menu-separator"
          />{/if}
        <DropdownMenu.Item
          class={`bits-menu-item ${item.destructive ? "danger-item" : ""}`}
          disabled={item.disabled}
          onSelect={() => (item.href ? window.location.assign(item.href) : item.onSelect())}
        >
          <span class="overflow-item">
            <span>{item.label}</span>
            {#if item.hint}<small>{item.hint}</small>{/if}
          </span>
        </DropdownMenu.Item>
      {/each}
    </DropdownMenu.Content>
  </DropdownMenu.Portal>
</DropdownMenu.Root>

<style>
  .overflow-item {
    display: grid;
    gap: 2px;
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
