<script lang="ts">
  import AppDialog from "$lib/components/patterns/AppDialog.svelte";
  import Notice from "$lib/components/patterns/Notice.svelte";
  import { Button } from "$lib/components/ui/button";
  import { sources, type ProviderAccount } from "$lib/api";
  import { audienceLabel, supportedAudiences, sharingDescription } from "$lib/sources";
  import ConfirmDialog from "$lib/components/ConfirmDialog.svelte";
  import SelectField from "$lib/components/SelectField.svelte";
  import ScopeChoice from "$lib/components/patterns/ScopeChoice.svelte";
  import { scopeLabel, type ScopeKind } from "$lib/components/patterns/helpers";

  let {
    open = $bindable(false),
    account,
    users,
    currentUserId = "",
    onSaved,
  }: {
    open: boolean;
    account: ProviderAccount | null;
    users: { id: string; displayName: string }[];
    currentUserId?: string;
    onSaved: (message: string) => void | Promise<void>;
  } = $props();

  let preparedRevision = $state("");
  let scope = $state<"Personal" | "Shared">("Personal");
  let ownerUserId = $state("");
  let confirmOpen = $state(false);
  let saving = $state(false);
  let error = $state("");
  const uid = $props.id();
  const formId = `access-form-${uid}`;
  const expansion = $derived(account && scope === "Shared" && account.scope !== "Shared");
  const audienceScopes = $derived(
    account
      ? supportedAudiences(account).map((audience): ScopeKind => (audience === "Shared" ? "household" : "personal"))
      : [],
  );
  // The personal answer names the chosen owner ("Only Alex"), or "Only you" for the person reading.
  const ownerName = $derived(
    ownerUserId && ownerUserId !== currentUserId ? users.find(user => user.id === ownerUserId)?.displayName : undefined,
  );

  $effect(() => {
    if (!open) {
      preparedRevision = "";
      confirmOpen = false;
      return;
    }
    const revision = account ? `${account.id}:${account.revision}` : "";
    if (!open || !account || preparedRevision === revision) return;
    preparedRevision = revision;
    scope = supportedAudiences(account).includes(account.scope)
      ? account.scope
      : (supportedAudiences(account)[0] ?? account.scope);
    ownerUserId = account.ownerUserId ?? users[0]?.id ?? "";
    error = "";
  });

  function submit() {
    if (!account || saving || !supportedAudiences(account).includes(scope)) return;
    if (expansion) {
      confirmOpen = true;
      return;
    }
    void save();
  }

  async function save() {
    if (!account || saving || !supportedAudiences(account).includes(scope)) return;
    saving = true;
    error = "";
    try {
      await sources.setAudience(account, scope, scope === "Personal" ? ownerUserId : null);
      confirmOpen = false;
      open = false;
      await onSaved(
        `Access changed: ${scope === "Shared" ? scopeLabel("household") : scopeLabel("personal", ownerName)}.`,
      );
    } catch (cause) {
      error = cause instanceof Error ? cause.message : "Access could not be updated.";
    } finally {
      saving = false;
    }
  }
</script>

<AppDialog
  bind:open
  title={account ? account.sourceDisplayName || account.displayName : "Manage access"}
  eyebrow={account ? "Manage access" : undefined}
  description={account ? `Current audience: ${audienceLabel(account)}` : undefined}
  closeLabel="Close access editor"
  class="access-dialog"
  busy={saving}
>
  {#if account}
    <form
      id={formId}
      class="access-form"
      onsubmit={event => {
        event.preventDefault();
        submit();
      }}
    >
      <ScopeChoice
        label="Who can use this source connection?"
        bind:value={scope}
        personal="Personal"
        household="Shared"
        scopes={audienceScopes}
        person={ownerName}
        layout="stack"
        descriptions={{
          personal: "Only the selected Allstarr user can use this account.",
          household: sharingDescription(account),
        }}
      />
      {#if scope === "Personal"}
        <label class="field">
          <span>Allstarr user</span><SelectField
            bind:value={ownerUserId}
            label="Allstarr user"
            options={users.map(user => ({ value: user.id, label: user.displayName }))}
            required
          />
        </label>
      {/if}
      <p class="credential-safety">
        Credentials stay encrypted and hidden. Household use may consume provider limits and use this account’s
        supported capabilities.
      </p>
      {#if error}<Notice tone="error" urgent>{error}</Notice>{/if}
    </form>
  {/if}
  {#snippet footer()}
    <Button variant="text" onclick={() => (open = false)}>Cancel</Button>
    <Button type="submit" form={formId} disabled={saving || !account}>{saving ? "Saving…" : "Save access"}</Button>
  {/snippet}
</AppDialog>

<ConfirmDialog
  bind:open={confirmOpen}
  title="Share this connection with household users?"
  description="Household users will be allowed to use this account for its supported Source capabilities. Credentials remain hidden."
  confirmLabel="Share with household"
  cancelLabel="Keep current access"
  disabled={saving}
  onConfirm={save}
/>

<style>
  .access-form {
    display: grid;
    gap: var(--space-3);
  }
</style>
