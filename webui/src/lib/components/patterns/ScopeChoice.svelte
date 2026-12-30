<!--
  @component
  Who a choice applies to: the listener or the household. `personal` and `household` are the values saved for each answer,
  `scopes` limits which appear, and `person` names the owner when it isn't the person reading.
-->
<script lang="ts" generics="V extends string">
  import ChoiceGroup from "./ChoiceGroup.svelte";
  import { scopeLabel, type ScopeKind } from "./helpers";

  let {
    value = $bindable("" as V),
    label,
    personal = "personal" as V,
    household = "household" as V,
    scopes = ["personal", "household"],
    disabledScopes = [],
    descriptions = {},
    person,
    layout = "inline",
    disabled = false,
    class: className = "",
    onchange,
  }: {
    value?: V;
    label?: string;
    personal?: V;
    household?: V;
    scopes?: readonly ScopeKind[];
    disabledScopes?: readonly ScopeKind[];
    descriptions?: Partial<Record<ScopeKind, string>>;
    person?: string | null;
    layout?: "stack" | "inline";
    disabled?: boolean;
    class?: string;
    onchange?: (value: V) => void;
  } = $props();

  const options = $derived(
    scopes.map(kind => ({
      value: kind === "personal" ? personal : household,
      label: scopeLabel(kind, kind === "personal" ? person : undefined),
      description: descriptions[kind],
      disabled: disabledScopes.includes(kind),
    })),
  );
</script>

<ChoiceGroup
  bind:value
  {label}
  {options}
  {layout}
  {disabled}
  {onchange}
  class={["scope-choice", className].filter(Boolean).join(" ")}
/>
