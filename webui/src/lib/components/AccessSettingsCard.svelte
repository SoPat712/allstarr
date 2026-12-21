<script lang="ts">
  import ServiceAccessRestore from "$lib/components/ServiceAccessRestore.svelte";
  import { rememberRestartUndo } from "$lib/settings-restart";
  import { settingRestartNote } from "$lib/settings-fields";
  import { onMount } from "svelte";
  import ConfirmDialog from "$lib/components/ConfirmDialog.svelte";
  import ErrorState from "$lib/components/patterns/ErrorState.svelte";
  import RowsSkeleton from "$lib/components/patterns/RowsSkeleton.svelte";
  import Notice from "$lib/components/patterns/Notice.svelte";
  import PageHeader from "$lib/components/patterns/PageHeader.svelte";
  import { Input } from "$lib/components/ui/input";
  import { Switch } from "$lib/components/ui/switch";
  import { setupAccess, sources, type OidcAccess, type BackendAccess } from "$lib/api";
  import { consumeAccessRestored, markAccessRestored, savedBeforeRestart, waitForRestart } from "$lib/restart";
  import { Badge } from "$lib/components/ui/badge";
  import { Button } from "$lib/components/ui/button";
  import { Copy } from "@lucide/svelte";
  import { countLabel } from "$lib/count-label";
  import { toast } from "$lib/toasts";
  import { oidcDraftDirty, oidcRedirectUri, validateOidcDraft } from "$lib/oidc-settings";
  import { adminUrl } from "$lib/admin-url";
  let { kind }: { kind: "oidc" | "backend" } = $props();
  let snapshot = $state<OidcAccess | BackendAccess | null>(null),
    csrf = $state("");
  let enabled = $state(false),
    authority = $state(""),
    clientId = $state(""),
    publicUrl = $state(""),
    displayName = $state("Single sign-on");
  let secret = $state(""),
    removeSecret = $state(false),
    username = $state(""),
    password = $state("");
  let busy = $state(false),
    error = $state(""),
    saved = $state(false),
    editing = $state(false),
    restored = $state(false);
  let confirmOpen = $state(false),
    form = $state<HTMLFormElement>();
  let confirming = $state(false);
  let validationAttempted = $state(false);
  let playlistListeners = $state<{ playlistEditingAllowed?: boolean }[] | null>(null);
  const playlistEditingNote = $derived(
    `Listeners allow it for their own playlists in Sources › Accounts.${
      playlistListeners?.length
        ? ` Allowed by ${playlistListeners.filter(listener => listener.playlistEditingAllowed).length} of ${countLabel(playlistListeners.length, "listener")} so far.`
        : ""
    }`,
  );
  let redirectText = $state<HTMLSpanElement>();
  const oidc = $derived(kind === "oidc" ? (snapshot as OidcAccess | null) : null);
  const backend = $derived(kind === "backend" ? (snapshot as BackendAccess | null) : null);
  const redirectUri = $derived(oidcRedirectUri(publicUrl));
  const draft = $derived({
    enabled,
    authority,
    clientId,
    publicUrl,
    displayName,
    clientSecret: secret,
    removeClientSecret: removeSecret,
  });
  const dirty = $derived(!!oidc && oidcDraftDirty(draft, oidc));
  const fieldErrors = $derived(
    validationAttempted && oidc ? validateOidcDraft(draft, oidc, adminUrl("/").replace(/\/+$/, "")) : {},
  );
  const abort = new AbortController();
  async function copyRedirectUri() {
    if (!redirectUri) return;
    try {
      if (!navigator.clipboard?.writeText) throw new Error();
      await navigator.clipboard.writeText(redirectUri);
      toast.success("Copied.");
    } catch {
      if (redirectText) {
        const range = document.createRange();
        range.selectNodeContents(redirectText);
        const selection = window.getSelection();
        selection?.removeAllRanges();
        selection?.addRange(range);
      }
      toast.info("Select and copy the highlighted text.");
    }
  }
  function requestSave() {
    if (busy || !snapshot) return;
    if (oidc) {
      validationAttempted = true;
      if (!dirty || Object.keys(fieldErrors).length) return;
    } else if (!form?.checkValidity()) return;
    confirming = true;
    confirmOpen = true;
  }
  $effect(() => {
    if (confirming && !confirmOpen && !busy && !saved) {
      confirming = false;
      if (kind === "backend") {
        enabled = backend?.configured ?? false;
        secret = "";
        password = "";
        removeSecret = false;
      }
    }
  });
  const connected = $derived(!!backend?.configured && !backend.needsReview);
  function cancelOidcDraft() {
    if (!oidc) return;
    enabled = oidc.enabled;
    authority = oidc.authority;
    clientId = oidc.clientId;
    publicUrl = oidc.publicUrl;
    displayName = oidc.displayName || "Single sign-on";
    secret = "";
    removeSecret = false;
    validationAttempted = false;
    error = "";
  }
  async function load() {
    error = "";
    editing = false;
    try {
      const response = kind === "oidc" ? await setupAccess.oidc() : await setupAccess.backend();
      snapshot = response.settings;
      csrf = response.csrfToken;
      if (kind === "oidc") {
        const value = response.settings as OidcAccess;
        enabled = value.enabled;
        authority = value.authority;
        clientId = value.clientId;
        publicUrl = value.publicUrl;
        displayName = value.displayName || "Single sign-on";
      } else enabled = (response.settings as BackendAccess).configured;
      secret = "";
      password = "";
      removeSecret = false;
    } catch (cause) {
      error = cause instanceof Error ? cause.message : "Access settings are unavailable. Reload to retry.";
    }
  }
  async function save() {
    if (!snapshot || busy) return;
    busy = true;
    error = "";
    try {
      if (!saved) {
        const value =
          kind === "oidc"
            ? {
                enabled,
                authority,
                clientId,
                publicUrl,
                displayName,
                clientSecret: secret || null,
                removeClientSecret: removeSecret,
                expectedRevision: snapshot.revision,
              }
            : { enabled, username, password, expectedRevision: snapshot.revision };
        try {
          await setupAccess.save(kind, value, csrf);
        } catch (cause) {
          if (!savedBeforeRestart(cause)) throw cause;
        }
        if (oidc && authority === oidc.authority && clientId === oidc.clientId && !secret && !removeSecret)
          rememberRestartUndo({
            kind: "oidc",
            label: "Single sign-on",
            settings: {
              enabled: oidc.enabled,
              authority: oidc.authority,
              clientId: oidc.clientId,
              publicUrl: oidc.publicUrl,
              displayName: oidc.displayName,
            },
          });
        saved = true;
        confirmOpen = false;
        confirming = false;
      }
      secret = "";
      password = "";
      await waitForRestart(abort.signal);
      if (kind === "backend" && enabled) markAccessRestored();
      window.location.reload();
    } catch (cause) {
      error = cause instanceof Error ? cause.message : "Access could not be saved. Reload the settings and retry.";
    } finally {
      secret = "";
      password = "";
      busy = false;
    }
  }
  function cancelEdit() {
    editing = false;
    enabled = true;
    username = "";
    password = "";
    error = "";
  }
  onMount(() => {
    if (kind === "backend") {
      restored = consumeAccessRestored();
      void sources
        .accounts()
        .then(result => (playlistListeners = result.audienceUsers ?? []))
        .catch(() => {});
    }
    void load();
    return () => abort.abort();
  });
</script>

{#if kind === "backend" && !connected}<ServiceAccessRestore />{/if}
<article class="settings-card access-card" aria-label={kind === "oidc" ? "Single sign-on" : "Media-server access"}>
  <PageHeader level={3} title={kind === "oidc" ? "Single sign-on" : "Media server"} />
  {#if !snapshot && !error}<RowsSkeleton count={1} />
  {:else if backend && (!backend.supported || !backend.connectionSaved)}
    <p class="settings-impact">
      {!backend.supported
        ? "Subsonic access is granted separately by each listener."
        : "Review previous settings in the setup guide to save your media-server connection."}
    </p>
  {:else if backend && connected && !editing && !saved}
    <div class="settings-row">
      <div>
        <strong>Media-server access</strong>
        <small>Playlist sync and library scans. Each listener's own library permissions still apply.</small>
        {#if restored}<small role="status">Media-server access is restored.</small>{/if}
        {#if backend.credentialKind === "api-key"}<small>
            Administrator access enables playlist order and removal sync.
          </small>{/if}
      </div>
      <div class="connection-actions">
        <Badge tone="success">Connected</Badge><Button
          variant="outline"
          onclick={() => {
            editing = true;
            restored = false;
          }}
        >
          Change access
        </Button>
      </div>
    </div>
  {:else if snapshot && !saved}
    <form
      bind:this={form}
      class="access-form"
      novalidate={kind === "oidc"}
      onchange={() => {
        if (kind === "backend") requestSave();
      }}
      onsubmit={event => {
        event.preventDefault();
        requestSave();
      }}
    >
      <div class="settings-row">
        <div>
          <strong>
            {kind === "oidc" ? "Sign in with your identity provider" : "Allow playlist sync and library scans"}
          </strong>
          <small>
            {kind === "oidc"
              ? "OpenID Connect. Connection fields appear when switched on."
              : "Verify an administrator sign-in. The password is discarded after verification."}
          </small><small class="restart-note">{settingRestartNote("")}</small>
        </div>
        <span class="settings-toggle">
          <Switch
            aria-label={kind === "oidc" ? "Enable single sign-on" : "Allow playlist sync and library scans"}
            bind:checked={enabled}
            disabled={busy}
          />
        </span>
      </div>
      {#if kind === "oidc" && (enabled || Object.keys(fieldErrors).length)}
        {#if snapshot.needsReview}<div class="card-notice">
            <Notice tone="error">The saved connection needs attention. Enter fresh credentials or turn it off.</Notice>
          </div>{/if}
        <label class="settings-row">
          <div>
            <strong>Issuer address</strong>{#if fieldErrors.authority}<small
                class="field-error"
                id="oidc-authority-error"
                role="alert"
              >
                {fieldErrors.authority}
              </small>{/if}
          </div>
          <Input
            type="url"
            aria-label="Issuer address"
            invalid={!!fieldErrors.authority}
            aria-describedby={fieldErrors.authority ? "oidc-authority-error" : undefined}
            bind:value={authority}
            disabled={busy}
            required
          />
        </label>
        <label class="settings-row">
          <div>
            <strong>Client ID</strong>{#if fieldErrors.clientId}<small
                class="field-error"
                id="oidc-client-error"
                role="alert"
              >
                {fieldErrors.clientId}
              </small>{/if}
          </div>
          <Input
            aria-label="Client ID"
            invalid={!!fieldErrors.clientId}
            aria-describedby={fieldErrors.clientId ? "oidc-client-error" : undefined}
            bind:value={clientId}
            disabled={busy}
            required
          />
        </label>
        <label class="settings-row">
          <div>
            <strong>Public Allstarr address</strong>
            <small>
              HTTP is allowed for private or local addresses. Public addresses need HTTPS.
            </small>{#if fieldErrors.publicUrl}<small class="field-error" id="oidc-address-error" role="alert">
                {fieldErrors.publicUrl}
              </small>{/if}
          </div>
          <Input
            type="url"
            aria-label="Public Allstarr address"
            invalid={!!fieldErrors.publicUrl}
            aria-describedby={fieldErrors.publicUrl ? "oidc-address-error" : undefined}
            bind:value={publicUrl}
            disabled={busy}
            required
          />
        </label>
        <div class="settings-row">
          <div>
            <p class="redirect-uri" aria-label="Redirect URI">
              Redirect URI: <span bind:this={redirectText}>
                {redirectUri || "Enter the Public Allstarr address above."}
              </span>
            </p>
          </div>
          <Button
            variant="secondary"
            aria-label="Copy redirect URI"
            disabled={!redirectUri}
            onpointerdown={event => event.preventDefault()}
            onclick={() => void copyRedirectUri()}
          >
            <Copy size={16} aria-hidden="true" />Copy
          </Button>
        </div>
        <label class="settings-row">
          <div>
            <strong>Sign-in button name</strong>{#if fieldErrors.displayName}<small
                class="field-error"
                id="oidc-name-error"
                role="alert"
              >
                {fieldErrors.displayName}
              </small>{/if}
          </div>
          <Input
            aria-label="Sign-in button name"
            invalid={!!fieldErrors.displayName}
            aria-describedby={fieldErrors.displayName ? "oidc-name-error" : undefined}
            bind:value={displayName}
            disabled={busy}
          />
        </label>
        <label class="settings-row">
          <div>
            <strong>Client secret</strong>
            <small>
              {oidc?.hasClientSecret
                ? "Saved. Leave blank to keep it for the same issuer and client."
                : "No secret is saved."}
            </small>{#if fieldErrors.clientSecret}<small class="field-error" id="oidc-secret-error" role="alert">
                {fieldErrors.clientSecret}
              </small>{/if}
          </div>
          <Input
            type="password"
            aria-label="Client secret"
            invalid={!!fieldErrors.clientSecret}
            aria-describedby={fieldErrors.clientSecret ? "oidc-secret-error" : undefined}
            autocomplete="new-password"
            bind:value={secret}
            disabled={busy || removeSecret}
          />
        </label>
        {#if oidc?.hasClientSecret}<label class="settings-row">
            <div><strong>Remove saved client secret</strong></div>
            <span class="settings-toggle">
              <Switch aria-label="Remove saved client secret" bind:checked={removeSecret} disabled={busy} />
            </span>
          </label>{/if}
      {:else if kind === "backend" && enabled}
        <label class="settings-row">
          <div><strong>Jellyfin administrator username</strong></div>
          <Input
            aria-label="Jellyfin administrator username"
            autocomplete="username"
            bind:value={username}
            required
            disabled={busy}
          />
        </label>
        <label class="settings-row">
          <div><strong>Jellyfin administrator password</strong></div>
          <Input
            aria-label="Jellyfin administrator password"
            type="password"
            autocomplete="current-password"
            bind:value={password}
            required
            disabled={busy}
          />
        </label>
      {:else if kind === "backend" && connected}<div class="card-notice">
          <Notice tone="warn">Turning this off stops playlist sync and library scans until access is restored.</Notice>
        </div>{/if}
      {#if kind === "oidc" && dirty}<footer>
          <Button type="submit" disabled={busy}>Save and restart</Button><Button
            variant="text"
            type="button"
            disabled={busy}
            onclick={cancelOidcDraft}
          >
            Cancel
          </Button>
        </footer>{/if}
      {#if kind === "backend"}<footer>
          <Button variant="outline" type="submit" disabled={busy}>Verify access</Button>{#if editing}<Button
              variant="text"
              type="button"
              disabled={busy}
              onclick={cancelEdit}
            >
              Cancel
            </Button>{/if}
        </footer>{/if}
    </form>
  {/if}
  {#if saved}<p class="settings-impact" role="status">
      Access settings are saved. Waiting for Allstarr to restart…
    </p>{/if}
  {#if error}<ErrorState
      title="Access could not be saved"
      detail={error}
      administrator
      onretry={() => (saved ? save() : load())}
    />{/if}
</article>
{#if kind === "backend"}
  <section class="settings-card" aria-label="Playlist editing">
    <PageHeader
      level={3}
      title="Playlist editing"
      description="Allstarr keeps the playlists it adds to your media server in the same order as their source. To change someone’s playlists, it needs their permission or your media-server access."
    />
    <div class="settings-row">
      <div><strong>Each listener’s permission</strong> <small>{playlistEditingNote}</small></div>
      <Button variant="text" href="#/settings/people">See who</Button>
    </div>
    <div class="settings-row">
      <div>
        <strong>If a listener hasn’t allowed it</strong>
        <small>
          {#if !backend?.supported}Your media server doesn’t support this, so only listeners who allowed it get their
            playlists kept in order.{:else if !backend.connectionSaved}Save the media-server connection first.{:else if connected}Allstarr
            uses the media-server access above instead.{:else}Set up media-server access so Allstarr can keep their
            playlists in order too.{/if}
        </small>
      </div>
      {#if backend?.supported}<Button
          variant="outline"
          disabled={!backend.connectionSaved}
          onclick={() => {
            editing = true;
            enabled = true;
            restored = false;
          }}
        >
          {connected ? "Change…" : "Set up…"}
        </Button>{/if}
    </div>
  </section>
{/if}
<ConfirmDialog
  bind:open={confirmOpen}
  title={kind === "oidc" ? "Save single sign-on and restart Allstarr?" : "Restart Allstarr to apply?"}
  description={kind === "oidc"
    ? "Signed-in pages reconnect after about 20 seconds."
    : "Changing sign-in or media-server access needs a restart. Music that is playing pauses briefly. This page reconnects when Allstarr is ready."}
  confirmLabel={busy ? "Applying…" : kind === "oidc" ? "Save and restart" : "Restart and apply"}
  confirmVariant="default"
  disabled={busy}
  closeOnConfirm={false}
  {error}
  onConfirm={save}
/>

<style>
  .access-form {
    min-width: 0;
  }
  .access-form .field-error {
    color: var(--color-danger);
  }
  .restart-note {
    color: var(--on-warning-container);
  }
  .redirect-uri {
    margin: 0;
    color: var(--color-ink-muted);
    font-size: var(--text-sm);
    overflow-wrap: anywhere;
  }
  .connection-actions {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    justify-content: end;
    gap: var(--space-2);
  }
  @media (max-width: 650px) {
    .connection-actions {
      justify-content: start;
    }
  }
</style>
