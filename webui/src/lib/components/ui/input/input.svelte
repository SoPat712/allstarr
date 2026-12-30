<!-- The one text box. Use it inside Field, which wires up the label, help and error. -->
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
