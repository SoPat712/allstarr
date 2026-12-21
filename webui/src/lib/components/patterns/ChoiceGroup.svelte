<!--
  @component
  One labelled set of answers where exactly one applies: every radio group in the dashboard. Each answer is a card
  with a radio mark, its label and an optional description; arrow keys move between answers and pick them.
  `media` puts artwork or a service mark before the text, `body` replaces the text when an answer needs more than a
  label and a description (the label still names it for screen readers). `labelledby` reuses a heading the page
  already shows instead of a second label.
-->
<script lang="ts" generics="T extends ChoiceOption">
  import type { Snippet } from "svelte";
  import { RadioGroup } from "$lib/components/ui/radio-group";
  import type { ChoiceOption } from "./helpers";

  let {
    label,
    labelledby,
    hideLabel = false,
    options,
    value = $bindable("" as T["value"]),
    name,
    layout = "stack",
    help,
    disabled = false,
    class: className = "",
    onchange,
    media,
    body,
  }: {
    label?: string;
    labelledby?: string;
    hideLabel?: boolean;
    options: readonly T[];
    value?: T["value"];
    name?: string;
    layout?: "stack" | "inline";
    help?: string;
    disabled?: boolean;
    class?: string;
    onchange?: (value: T["value"]) => void;
    media?: Snippet<[T]>;
    body?: Snippet<[T, boolean]>;
  } = $props();

  const uid = $props.id();
  const labelId = `choice-${uid}`;
  const helpId = `choice-${uid}-help`;
  // A value that matches no answer leaves every answer unchecked, so tabbing in doesn't pick the first one.
  const current = $derived(options.some(option => option.value === value) ? value : "");

  function pick(next: string) {
    if (next === value) return;
    value = next as T["value"];
    onchange?.(next as T["value"]);
  }

  // Enter on a radio submits its form, as it does on a native radio button.
  function submitOnEnter(event: KeyboardEvent) {
    const form = (event.target as HTMLElement).closest("form");
    if (event.key !== "Enter" || !form || !(event.target as HTMLElement).matches('[role="radio"]')) return;
    event.preventDefault();
    form.requestSubmit();
  }
</script>

<div class={["choice-group", className]} data-layout={layout}>
  {#if label && !labelledby}<span id={labelId} class={["choice-label", hideLabel && "sr-only"]}>{label}</span>{/if}
  {#if help}<p id={helpId} class="choice-help">{help}</p>{/if}
  <RadioGroup.Root
    class="choice-options"
    value={current}
    onValueChange={pick}
    {name}
    {disabled}
    orientation={layout === "inline" ? "horizontal" : "vertical"}
    aria-labelledby={labelledby ?? (label ? labelId : undefined)}
    aria-describedby={help ? helpId : undefined}
    onkeydown={submitOnEnter}
  >
    {#each options as option, index (option.value)}
      <RadioGroup.Item
        class="choice-option"
        value={option.value}
        disabled={option.disabled}
        aria-label={body ? option.label : undefined}
        aria-labelledby={body ? undefined : `${labelId}-${index}`}
        aria-describedby={!body && option.description ? `${labelId}-${index}-description` : undefined}
      >
        {#snippet children({ checked })}
          <span class="choice-mark" aria-hidden="true"></span>
          {#if media}<span class="choice-media">{@render media(option)}</span>{/if}
          {#if body}{@render body(option, checked)}{:else}<span class="choice-text">
              <strong id={`${labelId}-${index}`}>{option.label}</strong>
              {#if option.description}<small id={`${labelId}-${index}-description`}>{option.description}</small>{/if}
            </span>{/if}
        {/snippet}
      </RadioGroup.Item>
    {/each}
  </RadioGroup.Root>
</div>

<style>
  .choice-group {
    display: grid;
    gap: var(--space-2);
    min-width: 0;
  }
  .choice-label {
    color: var(--color-ink);
    font-size: var(--text-sm);
    line-height: 1.25rem;
    font-weight: 600;
  }
  .choice-help {
    margin: 0;
    color: var(--color-ink-muted);
    font-size: var(--text-sm);
    line-height: 1.25rem;
  }
  .choice-group :global(.choice-options) {
    display: grid;
    gap: var(--space-2);
    min-width: 0;
  }
  /* Side by side while each answer keeps a readable width; one column in a narrow panel or on a phone. */
  .choice-group[data-layout="inline"] :global(.choice-options) {
    grid-template-columns: repeat(auto-fit, minmax(min(100%, var(--choice-min-width, 14rem)), 1fr));
  }
  .choice-group :global(.choice-option) {
    display: grid;
    grid-template-columns: 1.25rem minmax(0, 1fr);
    align-items: start;
    column-gap: var(--space-3);
    width: 100%;
    min-width: 0;
    min-height: 2.75rem;
    margin: 0;
    border: 1px solid var(--color-edge);
    border-radius: var(--radius-md);
    padding: 0.875rem var(--space-4);
    background: transparent;
    color: inherit;
    text-align: start;
    cursor: pointer;
    transition:
      border-color var(--motion-standard),
      background-color var(--motion-standard);
  }
  .choice-group :global(.choice-option:has(.choice-media)) {
    grid-template-columns: 1.25rem 2.5rem minmax(0, 1fr);
    align-items: center;
  }
  .choice-group :global(.choice-option:hover:not(:disabled)) {
    border-color: var(--color-edge-strong);
  }
  .choice-group :global(.choice-option[data-state="checked"]) {
    border-color: var(--color-signal);
    background: color-mix(in srgb, var(--color-signal) 8%, transparent);
  }
  .choice-group :global(.choice-option:disabled) {
    cursor: default;
  }
  .choice-group :global(.choice-option:focus-visible) {
    outline: 2px solid var(--focus-ring);
    outline-offset: 2px;
  }
  .choice-mark {
    display: grid;
    width: 1.25rem;
    height: 1.25rem;
    place-items: center;
    border: 2px solid var(--color-edge-strong);
    border-radius: 50%;
  }
  :global(.choice-option[data-state="checked"]) .choice-mark {
    border-color: var(--color-signal);
  }
  :global(.choice-option[data-state="checked"]) .choice-mark::before {
    width: 0.625rem;
    height: 0.625rem;
    border-radius: 50%;
    background: var(--color-signal);
    content: "";
  }
  .choice-media {
    display: flex;
    width: 2.5rem;
    height: 2.5rem;
  }
  .choice-media :global(:is(.provider-mark, .media-art)) {
    width: 2.5rem;
    height: 2.5rem;
    flex: none;
  }
  .choice-text {
    display: grid;
    min-width: 0;
    gap: 0.125rem;
  }
  .choice-text strong {
    color: var(--color-ink);
    font-size: var(--text-sm);
    line-height: 1.25rem;
    font-weight: 500;
    overflow-wrap: anywhere;
  }
  .choice-text small {
    color: var(--color-ink-muted);
    font-size: 0.8125rem;
    line-height: 1.125rem;
  }
</style>
