<script lang="ts">
  import { Select } from "$lib/components/ui/select";
  import { Check, ChevronDown } from "@lucide/svelte";

  type Option = string | { value: string; label: string; disabled?: boolean };

  let {
    value = $bindable(""),
    options,
    name,
    id,
    label,
    placeholder = "Select an option",
    required = false,
    disabled = false,
    onchange,
    describedby,
    class: className = "",
  }: {
    value: string;
    options: readonly Option[];
    name?: string;
    /** The trigger's id, so a Field's label can point at it. */
    id?: string;
    label: string;
    placeholder?: string;
    required?: boolean;
    disabled?: boolean;
    onchange?: (value: string) => void;
    /** The trigger's described-by, from a surrounding Field. */
    describedby?: string;
    class?: string;
  } = $props();

  const items = $derived(
    options.map(option => (typeof option === "string" ? { value: option, label: option } : option)),
  );
  const visiblePlaceholder = $derived(
    value === "" ? (items.find(item => item.value === "")?.label ?? placeholder) : placeholder,
  );
  // A dialog stays put while the page behind it scrolls, so a list opened from inside one is placed against the
  // window as well. Placed against the page, the list would jump away from its field whenever the page scrolls.
  let trigger = $state<HTMLElement | null>(null);
  const strategy = $derived(trigger?.closest('[role="dialog"], [role="alertdialog"]') ? "fixed" : "absolute");
</script>

<div class="select-root relative">
  <Select.Root type="single" bind:value {items} {name} {required} {disabled} onValueChange={next => onchange?.(next)}>
    <Select.Trigger
      bind:ref={trigger}
      class={`select-trigger touch-target ${className}`.trim()}
      aria-label={label}
      {id}
      aria-describedby={describedby}
    >
      <Select.Value placeholder={visiblePlaceholder} />
      <ChevronDown class="select-chevron" size={16} aria-hidden="true" />
    </Select.Trigger>
    <Select.Portal>
      <Select.Content preventScroll={false} class="select-content" sideOffset={6} {strategy}>
        <Select.Viewport>
          {#each items as item}
            <Select.Item class="select-item" value={item.value} label={item.label} disabled={item.disabled}>
              <span>{item.label}</span><Check class="select-check" size={16} aria-hidden="true" />
            </Select.Item>
          {/each}
        </Select.Viewport>
      </Select.Content>
    </Select.Portal>
  </Select.Root>
</div>
