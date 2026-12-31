<script lang="ts">
  import { tick } from "svelte";
  import AdvancedFold from "$lib/components/patterns/AdvancedFold.svelte";
  import AppDialog from "$lib/components/patterns/AppDialog.svelte";
  import EmptyState from "$lib/components/patterns/EmptyState.svelte";
  import Field from "$lib/components/patterns/Field.svelte";
  import Notice from "$lib/components/patterns/Notice.svelte";
  import ScopeChoice from "$lib/components/patterns/ScopeChoice.svelte";
  import type { ScopeKind } from "$lib/components/patterns/helpers";
  import { Button, buttonVariants } from "$lib/components/ui/button";
  import { Checkbox } from "$lib/components/ui/checkbox";
  import { Input, Textarea } from "$lib/components/ui/input";
  import { sources, type ProviderAccount, type ProviderDefinition } from "$lib/api";
  import ProviderMark from "$lib/components/ProviderMark.svelte";
  import SelectField from "$lib/components/SelectField.svelte";
  import {
    supportedAudiences,
    sharingDescription,
    accountSubtitle,
    accountSettings,
    secretFromForm,
    settingDefault,
    sourceOriginLabel,
  } from "$lib/sources";

  let {
    open = $bindable(false),
    providers,
    administrator,
    currentUserId = "",
    testConnection = false,
    account = null,
    signInNeeded = [],
    users = [],
    initialProviderId = "",
    onSaved,
  }: {
    open: boolean;
    providers: ProviderDefinition[];
    administrator: boolean;
    currentUserId?: string;
    testConnection?: boolean;
    account?: ProviderAccount | null;
    /** Accounts whose sign-in stopped working: connecting their service signs that one in again. */
    signInNeeded?: ProviderAccount[];
    users?: { id: string; displayName: string }[];
    initialProviderId?: string;
    onSaved: (message: string) => void | Promise<void>;
  } = $props();

  let providerId = $state("");
  let step = $state(1);
  let scope = $state<"Personal" | "Shared">("Personal");
  let ownerUserId = $state("");
  let saving = $state(false);
  let error = $state("");
  let initialized = $state(false);
  const uid = $props.id();
  const formId = `connect-form-${uid}`;

  let choices = $state<ProviderDefinition[]>([]);
  // Read once when the dialog opens, so a check finishing in the background can't change the form under somebody's hands.
  let renewable = $state.raw<ProviderAccount[]>([]);
  let addAnother = $state(false);
  // One plain line per service, in the order listeners care about; internal categories such as health are left out.
  const categoryWords: [string, string][] = [
    ["streaming", "playback"],
    ["download", "downloads"],
    ["lyrics", "lyrics"],
    ["playlists", "playlists"],
    ["playlist", "playlists"],
    ["scrobbling", "listens"],
    ["metadata", "song details"],
  ];
  function whatItDoes(categories: string[]) {
    const words = [
      ...new Set(categoryWords.filter(([category]) => categories.includes(category)).map(([, word]) => word)),
    ];
    const text = words.join(", ");
    return text ? text[0].toUpperCase() + text.slice(1) : "Your account and library";
  }

  function tileKey(event: KeyboardEvent, index: number) {
    const grid = (event.currentTarget as HTMLElement).parentElement;
    const columns = grid ? getComputedStyle(grid).gridTemplateColumns.split(" ").length : 1;
    const next =
      event.key === "ArrowRight"
        ? index + 1
        : event.key === "ArrowLeft"
          ? index - 1
          : event.key === "ArrowDown"
            ? index + columns
            : event.key === "ArrowUp"
              ? index - columns
              : event.key === "Home"
                ? 0
                : event.key === "End"
                  ? choices.length - 1
                  : null;
    if (next === null) return;
    event.preventDefault();
    const position = Math.max(0, Math.min(choices.length - 1, next));
    providerId = choices[position].id;
    (event.currentTarget as HTMLElement).parentElement
      ?.querySelectorAll<HTMLButtonElement>("button")
      [position]?.focus();
  }
  const selected = $derived(
    choices.find(provider => provider.id === (account?.providerId ?? providerId)) ?? choices[0],
  );

  const needsSignIn = (id?: string) => renewable.find(item => item.providerId === id);
  // Connecting a service whose sign-in stopped working renews that one; a second one beside it would leave the dead one.
  const renewing = $derived(account || addAnother ? undefined : needsSignIn(selected?.id));
  const target = $derived(account ?? renewing ?? null);

  async function addAnotherInstead() {
    addAnother = true;
    await tick();
    document.getElementById(formId)?.querySelector<HTMLElement>("input, textarea, button")?.focus();
  }

  const currentSetting = (key: string, fallback: unknown) => target?.configuration?.[key] ?? fallback;

  $effect(() => {
    if (!open) {
      choices = providers.filter(provider => accountSettings(provider).length);
      initialized = false;
      error = "";
      scope = "Personal";
      ownerUserId = "";
      addAnother = false;
      step = 1;
    } else if (!initialized) {
      choices = providers.filter(provider => accountSettings(provider).length);
      if (choices[0]) {
        initialized = true;
        renewable = signInNeeded;
        providerId = account?.providerId || initialProviderId || choices[0].id;
        step = account || initialProviderId ? 2 : 1;
        ownerUserId = currentUserId;
      }
    }
  });

  $effect(() => {
    if (!open || account || !selected) return;
    const allowed = supportedAudiences(selected).filter(value => administrator || value === "Personal");
    if (!allowed.includes(scope) && allowed[0]) scope = allowed[0];
  });

  async function create(event: SubmitEvent) {
    event.preventDefault();
    if (!selected || saving) return;
    saving = true;
    error = "";
    const form = event.currentTarget as HTMLFormElement;
    const data = new FormData(form);
    const secret = Object.fromEntries(
      Object.entries(secretFromForm(selected, data)).filter(
        ([key, value]) =>
          value !== "" || !accountSettings(selected).some(field => field.key === key && field.sensitive),
      ),
    );
    try {
      if (!target && scope === "Shared" && !data.has("confirmShare"))
        throw new Error("Confirm that household users may use this connection.");
      let saved: ProviderAccount;
      if (target) {
        const replacement = await sources.replaceSecret(target, secret);
        saved = target.enabled
          ? { ...target, revision: replacement.revision }
          : await sources.setEnabled({ ...target, revision: replacement.revision }, true);
      } else {
        saved = await sources.create({
          providerId: selected.id,
          displayName: String(data.get("displayName") || "").trim(),
          scope,
          ...(administrator && scope === "Personal" && ownerUserId ? { ownerUserId } : {}),
          enabled: true,
          secret,
        });
      }
      if (selected.id === "lastfm")
        await sources.authenticateLastFm(
          saved.id,
          String(data.get("username") || ""),
          String(data.get("password") || ""),
        );
      const savedState =
        !target || renewing ? "connected" : target.enabled ? "configuration saved" : "connection enabled";
      if (!testConnection) {
        await onSaved(`${selected.name} ${savedState}.`);
      } else
        try {
          await sources.test(saved);
          await onSaved(`${selected.name} ${savedState} and tested.`);
        } catch {
          await onSaved(`${selected.name} ${savedState}. Its connection test needs attention.`);
        }
      form.reset();
      open = false;
    } catch (cause) {
      error = cause instanceof Error ? cause.message : "The Source could not be connected.";
    } finally {
      saving = false;
    }
  }
</script>

<AppDialog
  bind:open
  class="connect-source-dialog"
  title={account
    ? `Configure ${selected?.name ?? "service"}`
    : step === 1
      ? "Connect an account"
      : renewing
        ? `Sign in to ${selected?.name ?? "the service"} again`
        : `Connect ${selected?.name ?? "an account"}`}
  description={account
    ? "Update the saved sign-in. Leave stored secrets blank to keep them."
    : step === 1
      ? "Pick the service. You’ll sign in on the next step."
      : "Your sign-in is encrypted and never shown again after you save it."}
  closeLabel="Close source connection dialog"
  busy={saving}
>
  {#if !account}<ol class="connection-steps" aria-label="Connection steps">
      <li aria-current={step === 1 ? "step" : undefined}><span>{step > 1 ? "✓" : "1"}</span>Service</li>
      <li aria-current={step === 2 ? "step" : undefined}><span>2</span>Sign in</li>
    </ol>{/if}
  {#if !account && step === 1}
    <div class="connection-tiles" role="radiogroup" aria-label="Service">
      {#each choices as choice, index}
        <button
          class="connection-tile"
          type="button"
          role="radio"
          aria-checked={providerId === choice.id}
          tabindex={providerId === choice.id ? 0 : -1}
          onkeydown={event => tileKey(event, index)}
          onclick={() => (providerId = choice.id)}
        >
          <ProviderMark id={choice.id} definition={choice} decorative /><strong>{choice.name}</strong>
          <small>{sourceOriginLabel(choice)}</small><small>{whatItDoes(choice.categories ?? [])}</small>
          {#if needsSignIn(choice.id)}<small class="tile-state">Sign in needed</small>{/if}
        </button>
      {/each}
    </div>
  {:else if selected}
    <form id={formId} class="connect-form" onsubmit={create}>
      {#if target}
        <div class="provider-select source-dialog-provider">
          <ProviderMark id={selected.id} definition={selected} decorative />
          <span><strong>{selected.name}</strong> <small>{accountSubtitle(target, currentUserId)}</small></span>
        </div>
      {:else}
        <div class="provider-select source-dialog-provider">
          <ProviderMark id={selected.id} definition={selected} decorative /><strong>{selected.name}</strong>
        </div>
      {/if}

      {#if renewing}<Notice tone="warn" title="This replaces the sign-in that stopped working">
          The same people can use it as before.
          {#snippet action()}<Button variant="outline" size="sm" disabled={saving} onclick={addAnotherInstead}>
              Add another account instead
            </Button>{/snippet}
        </Notice>{/if}

      <div class="source-setting-grid">
        {#each accountSettings(selected) as field}
          {@const wide = accountSettings(selected).length === 1}
          {#if field.type === "select" || field.type === "toggle"}
            <label class="field" class:wide>
              <span>{field.label}</span>
              {#if field.type === "select"}
                <SelectField
                  name={field.key}
                  label={field.label}
                  value={String(currentSetting(field.key, settingDefault(field)))}
                  options={field.options ?? []}
                  required={field.required}
                />
              {:else}
                <Checkbox name={field.key} checked={currentSetting(field.key, settingDefault(field)) === true} />
              {/if}
              {#if field.helpText}<small>{field.helpText}</small>{/if}
            </label>
          {:else}
            <Field label={field.label} help={field.helpText || undefined} class={wide ? "wide" : ""}>
              {#snippet children({ id, describedby, invalid })}
                {#if field.sensitive && "multiline" in field && field.multiline === true}
                  <Textarea
                    {id}
                    aria-describedby={describedby}
                    {invalid}
                    class="account-secret"
                    name={field.key}
                    rows={6}
                    required={field.required && (Boolean(renewing) || !target?.configuredFields?.includes(field.key))}
                    autocomplete="off"
                    autocapitalize="off"
                    spellcheck="false"
                    wrap="off"
                    placeholder={"placeholder" in field && typeof field.placeholder === "string"
                      ? field.placeholder
                      : "Paste the Debug Info here"}
                  />
                {:else}
                  <Input
                    {id}
                    aria-describedby={describedby}
                    {invalid}
                    name={field.key}
                    type={field.sensitive
                      ? "password"
                      : field.type === "number"
                        ? "number"
                        : field.type === "url"
                          ? "url"
                          : "text"}
                    value={field.sensitive ? "" : String(currentSetting(field.key, settingDefault(field)))}
                    required={field.required &&
                      (!field.sensitive || Boolean(renewing) || !target?.configuredFields?.includes(field.key))}
                    autocomplete={field.key === "username"
                      ? "username"
                      : field.key === "password"
                        ? "current-password"
                        : "off"}
                  />
                {/if}
                {#if field.sensitive && account?.configuredFields?.includes(field.key)}<small class="field-note">
                    Configured · replace
                  </small>{/if}
                {#if selected.id === "tidal" && field.key === "refreshToken"}<a
                    class={buttonVariants({ variant: "outline", size: "sm" }) + " sign-in-link rounded-full"}
                    href="/api/admin/provider-accounts/tidal/sign-in"
                    target="_blank"
                    rel="noopener"
                  >
                    Sign in with Tidal
                  </a>{/if}
              {/snippet}
            </Field>
          {/if}
        {/each}
      </div>
      {#if !target}
        <ScopeChoice
          label="Who can use it?"
          bind:value={scope}
          personal="Personal"
          household="Shared"
          scopes={supportedAudiences(selected)
            .filter(value => administrator || value === "Personal")
            .map((value): ScopeKind => (value === "Shared" ? "household" : "personal"))}
          person={administrator && ownerUserId && ownerUserId !== currentUserId
            ? users.find(user => user.id === ownerUserId)?.displayName
            : undefined}
          descriptions={{
            personal: administrator
              ? "Only the selected owner can use this provider connection."
              : "Only you can use this provider connection.",
            household: sharingDescription(selected),
          }}
        />
        {#if administrator && scope === "Personal" && users.length > 0}
          <label class="field">
            <span>Account owner</span><SelectField
              bind:value={ownerUserId}
              label="Account owner"
              options={users.map(user => ({
                value: user.id,
                label: user.displayName + (user.id === currentUserId ? " (you)" : ""),
              }))}
            />
          </label>
          {#if ownerUserId && ownerUserId !== currentUserId}<p class="credential-safety">
              Only that user's listening will use this account.
            </p>{/if}
        {/if}
        <AdvancedFold label="Give this account a name" placement="flush">
          <Field label="Connection name" class="connection-name">
            {#snippet children({ id, describedby, invalid })}<Input
                {id}
                aria-describedby={describedby}
                {invalid}
                name="displayName"
                placeholder={selected.name}
              />{/snippet}
          </Field>
        </AdvancedFold>
        {#if scope === "Shared"}
          <label class="toggle-line">
            <Checkbox name="confirmShare" required /><span>
              I agree to share provider access with household users.<small>
                Other users may consume this account’s provider limits. Credentials stay hidden. Supported capabilities
                may include playlists and scrobbling.
              </small>
            </span>
          </label>
        {/if}
      {/if}
      <p class="connection-check-note">
        {testConnection
          ? "The saved connection is checked after you connect."
          : "Allstarr checks the sign-in by itself after you save it."}{#if selected.id === "lastfm"}
          Your Last.fm password is used once to get a sign-in token.{/if}
      </p>
      {#if error}<Notice tone="error" urgent>{error}</Notice>{/if}
    </form>
  {:else}
    <EmptyState
      title="No account-based Sources available"
      description="Install or enable a provider that declares account settings."
    />
  {/if}
  {#snippet footer()}
    {#if !account && step === 1}
      <Button variant="text" onclick={() => (open = false)}>Cancel</Button><Button
        disabled={!selected}
        onclick={() => (step = 2)}
      >
        Next
      </Button>
    {:else if selected}
      {#if !account}<Button variant="text" disabled={saving} onclick={() => (step = 1)}>Back</Button>{/if}
      <Button variant="text" onclick={() => (open = false)}>Cancel</Button>
      <Button type="submit" form={formId} disabled={saving}>
        {saving ? "Saving…" : account ? "Save changes" : renewing ? "Save sign-in" : "Connect"}
      </Button>
    {:else}
      <Button variant="text" onclick={() => (open = false)}>Cancel</Button>
    {/if}
  {/snippet}
</AppDialog>

<style>
  .connection-steps {
    display: flex;
    gap: var(--space-5);
    margin: 0;
    padding: 0;
    list-style: none;
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
  }
  .connection-steps li {
    display: flex;
    align-items: center;
    gap: var(--space-2);
  }
  .connection-steps li > span {
    display: grid;
    place-items: center;
    width: 22px;
    height: 22px;
    border-radius: 50%;
    background: var(--color-panel-raised);
  }
  .connection-steps [aria-current="step"] > span {
    background: var(--md-sys-color-primary);
    color: var(--md-sys-color-on-primary);
  }
  .connection-steps [aria-current="step"] {
    color: var(--color-signal-text);
    font-weight: 600;
  }
  .connection-tiles {
    display: grid;
    grid-template-columns: repeat(4, minmax(0, 1fr));
    gap: var(--space-3);
  }
  .connection-tile {
    display: grid;
    min-height: 112px;
    min-width: 0;
    gap: var(--space-2);
    align-content: start;
    border: 1px solid var(--color-edge);
    border-radius: var(--radius-md);
    padding: var(--space-3);
    background: var(--color-panel);
    color: var(--color-ink);
    text-align: left;
    overflow-wrap: anywhere;
    cursor: pointer;
  }
  .connection-tile[aria-checked="true"] {
    outline: 1px solid var(--color-signal);
    border-color: var(--color-signal);
  }
  .connect-form {
    display: grid;
    gap: var(--space-3);
  }
  .connection-tile small,
  .connection-check-note,
  .field-note {
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
    font-weight: 400;
  }
  .connection-tile .tile-state {
    color: var(--color-warning);
    font-weight: 600;
  }
  .connection-tile strong {
    font-size: var(--text-sm);
  }
  .connection-check-note {
    margin: 0;
  }
  .connect-form :global(.connection-name) {
    padding-block: var(--space-3);
  }
  .connect-form :global(.account-secret) {
    min-height: 9rem;
    max-height: 18rem;
    font-family: ui-monospace, SFMono-Regular, Menlo, monospace;
    line-height: 1.4;
  }
  .connect-form :global(.sign-in-link) {
    justify-self: start;
    width: fit-content;
    margin-top: var(--space-1);
  }
  @media (max-width: 599px) {
    .connection-tiles {
      grid-template-columns: repeat(2, minmax(0, 1fr));
    }
  }
</style>
