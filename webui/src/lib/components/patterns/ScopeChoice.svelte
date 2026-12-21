<!--
  @component
  Who a choice applies to: only the listener, or everyone in the household. Every page asks this with the same two
  answers, worded as Sources → Accounts words an account's audience ("Only you", "Only Alex", "Everyone in the
  household"). `personal` and `household` are the values the caller saves for each answer; `scopes` limits which
  answers appear; `person` names the owner when it isn't the person reading.
-->
<script lang="ts" generics="V extends string">
  import ChoiceGroup from "./ChoiceGroup.svelte";
  import { scopeLabel, type ScopeKind } from "./helpers";

  let {
    value = $bindable("" as V),
    label,
    labelledby,
    hideLabel = false,
    personal = "personal" as V,
    household = "household" as V,
    scopes = ["personal", "household"],
    disabledScopes = [],
    descriptions = {},
    person,
    layout = "inline",
    help,
    name,
    disabled = false,
    class: className = "",
    onchange,
  }: {
    value?: V;
    label?: string;
    labelledby?: string;
    hideLabel?: boolean;
    personal?: V;
    household?: V;
    scopes?: readonly ScopeKind[];
    disabledScopes?: readonly ScopeKind[];
    descriptions?: Partial<Record<ScopeKind, string>>;
    person?: string | null;
    layout?: "stack" | "inline";
    help?: string;
    name?: string;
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
  {labelledby}
  {hideLabel}
  {options}
  {layout}
  {help}
  {name}
  {disabled}
  {onchange}
  class={["scope-choice", className].filter(Boolean).join(" ")}
/>
