<script lang="ts">
  import type { HTMLTextareaAttributes } from "svelte/elements";

  let {
    value = $bindable(),
    ref = $bindable(null),
    invalid = false,
    class: className = "",
    ...rest
  }: Omit<HTMLTextareaAttributes, "value"> & {
    value?: string | null;
    ref?: HTMLTextAreaElement | null;
    invalid?: boolean;
  } = $props();
</script>

<textarea
  bind:this={ref}
  bind:value
  class={`ui-input ui-textarea ${className}`}
  aria-invalid={invalid || undefined}
  {...rest}
></textarea>
