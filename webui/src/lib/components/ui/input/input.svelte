<!--
  The one text box. Same height, radius, border and focus ring as the dropdowns beside it.
  Use inside Field so the label, help and error are wired up.
-->
<script lang="ts">
  import type { HTMLInputAttributes } from "svelte/elements";

  let {
    value = $bindable(),
    ref = $bindable(null),
    invalid = false,
    class: className = "",
    ...rest
  }: Omit<HTMLInputAttributes, "value"> & {
    value?: string | number | null;
    ref?: HTMLInputElement | null;
    invalid?: boolean;
  } = $props();
</script>

<input bind:this={ref} bind:value class={`ui-input ${className}`} aria-invalid={invalid || undefined} {...rest} />
