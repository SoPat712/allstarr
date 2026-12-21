<!--
  The one form field: label, the control, a help line and an error, wired together by id so a
  screen reader reads the help and the error with the control. The control comes from the
  children snippet, which receives the id and describedby to put on it.
-->
<script lang="ts">
  import type { Snippet } from "svelte";

  let {
    label,
    help,
    error,
    required = false,
    hideLabel = false,
    id: givenId,
    children,
    class: className = "",
  }: {
    label: string;
    help?: string;
    error?: string;
    required?: boolean;
    /** Keep the label for screen readers only, when the surrounding words already name the field. */
    hideLabel?: boolean;
    id?: string;
    children: Snippet<[{ id: string; describedby: string | undefined; invalid: boolean }]>;
    class?: string;
  } = $props();

  const generated = $props.id();
  const id = $derived(givenId ?? `field-${generated}`);
  const describedby = $derived(
    [help ? `${id}-help` : "", error ? `${id}-error` : ""].filter(Boolean).join(" ") || undefined,
  );
</script>

<div class={`ui-field ${className}`}>
  <label for={id} class:sr-only={hideLabel}>
    {label}{#if required}<span class="required" aria-hidden="true"> *</span>{/if}
  </label>
  {@render children({ id, describedby, invalid: Boolean(error) })}
  {#if help}<small id={`${id}-help`}>{help}</small>{/if}
  {#if error}<small id={`${id}-error`} class="error" role="alert">{error}</small>{/if}
</div>

<style>
  .ui-field {
    display: grid;
    gap: var(--space-2);
    min-width: 0;
  }
  label {
    color: var(--color-ink-muted);
    font-size: var(--text-sm);
    font-weight: 650;
  }
  .required {
    color: var(--color-danger);
  }
  small {
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
    line-height: 1.45;
  }
  small.error {
    color: var(--color-danger);
  }
</style>
