<script lang="ts">
  import { formatLocalDateTime } from "$lib/dates";
  import { countLabel } from "$lib/count-label";
  import { toast } from "$lib/toasts";
  import { onMount } from "svelte";
  import { KeyRound, X } from "@lucide/svelte";
  import { auth, type PlaylistConsentStatus } from "$lib/api";
  import ConfirmDialog from "$lib/components/ConfirmDialog.svelte";
  import RowsSkeleton from "$lib/components/patterns/RowsSkeleton.svelte";
  import ErrorState from "$lib/components/patterns/ErrorState.svelte";
  import StatePill from "$lib/components/patterns/StatePill.svelte";
  import { Dialog } from "$lib/components/ui/dialog";
  import { Button, buttonVariants } from "$lib/components/ui/button";

  let {
    backend = "",
    focus = false,
    administrator = false,
  }: { backend?: string; focus?: boolean; administrator?: boolean } = $props();
  const jellyfin = $derived(backend.toLowerCase() === "jellyfin");
  let status = $state<PlaylistConsentStatus | null>(null);
  let password = $state("");
  let loading = $state(true);
  let loadFailed = $state(false);
  let pending = $state(false);
  let error = $state("");
  let panel = $state<HTMLElement>();
  let dialogOpen = $state(false),
    removeOpen = $state(false);
  let passwordInput = $state<HTMLInputElement>();
  let focusConsumed = false;

  $effect(() => {
    if (!focus) {
      focusConsumed = false;
      return;
    }
    if (loading || !status?.supported || focusConsumed) return;
    focusConsumed = true;
    panel?.scrollIntoView({ block: "start", behavior: "instant" });
    if (!status.granted || status.needsSignIn) dialogOpen = true;
  });

  function dateLabel(value: string | null) {
    return formatLocalDateTime(value, "");
  }

  async function load() {
    loading = true;
    loadFailed = false;
    error = "";
    try {
      status = await auth.playlistConsent();
    } catch (cause) {
      loadFailed = true;
      error = cause instanceof Error ? cause.message : "Playlist access status could not be loaded.";
    } finally {
      loading = false;
    }
  }

  async function grant() {
    if (!password || pending) return;
    pending = true;
    error = "";
    try {
      status = await auth.grantPlaylistConsent(password);
      password = "";
      dialogOpen = false;
      toast.success(
        jellyfin
          ? (status.queuedSyncs ?? 0) > 0
            ? `Playlist editing allowed. Fixing the order of ${countLabel(status.queuedSyncs ?? 0, "playlist")} now.`
            : "Playlist editing allowed."
          : "Subsonic access allowed.",
      );
    } catch (cause) {
      error = cause instanceof Error ? cause.message : "Playlist access could not be allowed.";
    } finally {
      password = "";
      pending = false;
    }
  }

  async function revoke() {
    if (pending) return;
    pending = true;
    error = "";
    try {
      status = await auth.revokePlaylistConsent();
      removeOpen = false;
      toast.success(jellyfin ? "Saved Jellyfin sign-in removed." : "Subsonic access revoked.");
    } catch (cause) {
      error = cause instanceof Error ? cause.message : "Playlist access could not be revoked.";
    } finally {
      password = "";
      pending = false;
    }
  }

  onMount(() => void load());
</script>

{#if loading}
  <RowsSkeleton count={1} />
{:else if status?.supported}
  <section
    bind:this={panel}
    id="playlist-consent"
    class="consent-row"
    aria-label={jellyfin ? "Playlist editing in Jellyfin" : "Subsonic access"}
    aria-busy={pending}
  >
    <span class="consent-icon" aria-hidden="true"><KeyRound size={20} /></span>
    <div class="consent-copy">
      <h2>{jellyfin ? "Playlist editing in Jellyfin" : "Subsonic access"}</h2>
      <p>
        {status.needsSignIn
          ? "Jellyfin no longer accepts the saved sign-in. Sign in again to keep playlists in order."
          : status.granted
            ? `${dateLabel(status.updatedAt) ? `Allowed since ${dateLabel(status.updatedAt)} · ` : ""}${jellyfin ? "Allstarr keeps a sign-in for you, never your password." : "Allstarr keeps your Subsonic password encrypted for this."}`
            : jellyfin
              ? "Keep your synced playlists in the same order as their source."
              : "Lets Allstarr read your Subsonic library in the background and change your playlists. Signing in works without it."}
      </p>
    </div>
    <StatePill
      tone={status.granted && !status.needsSignIn ? "ok" : "neutral"}
      text={status.granted && !status.needsSignIn ? "Allowed" : status.needsSignIn ? "Sign in again" : "Not yet"}
    />
    {#if status.granted || status.needsSignIn}<Button
        variant="text"
        class="consent-remove"
        disabled={pending}
        onclick={() => (removeOpen = true)}
      >
        {jellyfin ? "Remove" : "Revoke access"}
      </Button>{/if}
    {#if !status.granted || status.needsSignIn}<Button variant="outline" onclick={() => (dialogOpen = true)}>
        {jellyfin ? "Allow editing" : "Allow Subsonic access"}
      </Button>{/if}
    {#if error && !dialogOpen}<p class="notice-error" role="alert">{error}</p>{/if}
  </section>
{:else if loadFailed}<ErrorState
    {administrator}
    title={jellyfin ? "Playlist editing unavailable" : "Subsonic access unavailable"}
    detail={error}
    onretry={load}
  />{/if}

<Dialog.Root
  bind:open={dialogOpen}
  onOpenChange={open => {
    if (!open) password = "";
  }}
>
  <Dialog.Portal>
    <Dialog.Overlay class="dialog-overlay" /><Dialog.Content
      class="source-dialog playlist-consent-dialog"
      onOpenAutoFocus={event => {
        event.preventDefault();
        passwordInput?.focus();
      }}
    >
      <header>
        <div>
          <Dialog.Title>
            {jellyfin ? "Allow playlist editing?" : "Allow Subsonic access?"}
          </Dialog.Title><Dialog.Description>
            {jellyfin
              ? "Jellyfin needs a sign-in from you before Allstarr can reorder or remove songs in your playlists."
              : "Lets Allstarr read your Subsonic library in the background and keep your playlists in order."}
          </Dialog.Description>
        </div>
        <Dialog.Close class="icon-button" aria-label="Close"><X size={18} /></Dialog.Close>
      </header>
      <form
        onsubmit={event => {
          event.preventDefault();
          void grant();
        }}
      >
        <!-- Jellyfin hands out a sign-in token; Subsonic has none, so its password itself is what Allstarr has to keep. -->
        <p class="consent-explanation">
          <KeyRound size={18} aria-hidden="true" />{#if jellyfin}<span>
              <strong>Allstarr keeps a sign-in token, never your password.</strong> You enter your password once to get that
              token. Your password is discarded after sign-in.
            </span>{:else}<span>
              <strong>Allstarr keeps your Subsonic password, encrypted on this server.</strong> Subsonic has no sign-in tokens,
              so this is how Allstarr reads your library in the background and updates your playlists. Revoke it any time.
            </span>{/if}
        </p>
        <label class="field">
          <span>{jellyfin ? "Jellyfin password" : "Subsonic password"}</span><input
            bind:this={passwordInput}
            bind:value={password}
            type="password"
            autocomplete="current-password"
            required
            maxlength="2000"
            disabled={pending}
          />
        </label>
        <ul class="consent-limits">
          <li>
            {jellyfin
              ? "Only for playlists Allstarr syncs for you."
              : "Only to read your library and update the playlists Allstarr syncs for you."}
          </li>
          <li>Remove it any time in Sources › Accounts.</li>
        </ul>
        {#if error}<p class="notice-error" role="alert">{error}</p>{/if}
        <footer class="dialog-actions">
          <Dialog.Close class={buttonVariants({ variant: "text" })}>Not now</Dialog.Close><Button
            type="submit"
            disabled={pending || !password}
          >
            {pending ? "Allowing…" : jellyfin ? "Allow editing" : "Allow Subsonic access"}
          </Button>
        </footer>
      </form>
    </Dialog.Content>
  </Dialog.Portal>
</Dialog.Root>

<ConfirmDialog
  bind:open={removeOpen}
  title="Remove playlist editing access?"
  description="Allstarr removes your saved sign-in. Your playlists and music stay. Synced playlists may need editing access again to keep their order."
  confirmLabel="Remove sign-in"
  {error}
  disabled={pending}
  closeOnConfirm={false}
  onConfirm={revoke}
/>

<style>
  .consent-row {
    display: flex;
    min-width: 0;
    flex-wrap: wrap;
    align-items: center;
    gap: var(--space-3);
    border: 1px solid var(--color-edge);
    border-radius: var(--radius-lg);
    padding: var(--space-3) var(--space-4);
    background: var(--color-panel);
  }
  .consent-icon {
    display: grid;
    width: 36px;
    height: 36px;
    place-items: center;
    border-radius: var(--radius-sm);
    background: var(--color-panel-raised);
    color: var(--color-ink-muted);
  }
  .consent-copy {
    flex: 1;
    min-width: 10rem;
  }
  .consent-copy h2 {
    margin: 0;
    font-size: var(--text-sm);
    font-weight: 600;
  }
  .consent-copy p {
    margin: var(--space-1) 0 0;
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
  }
  :global(.consent-remove) {
    color: var(--danger);
  }
  .consent-explanation {
    display: flex;
    gap: var(--space-3);
    align-items: flex-start;
    margin: 0;
    border-radius: var(--radius-md);
    padding: var(--space-3);
    background: var(--color-signal-muted);
    color: var(--color-signal-text);
    font-size: var(--text-sm);
  }
  .consent-explanation :global(svg) {
    flex-shrink: 0;
  }
  .consent-explanation strong {
    display: block;
  }
  .consent-limits {
    margin: 0;
    padding-left: var(--space-5);
    color: var(--color-ink-muted);
    font-size: var(--text-sm);
  }
  :global(.playlist-consent-dialog) {
    --dialog-width: 32rem;
  }
  @media (max-width: 599px) {
    .consent-copy {
      flex-basis: calc(100% - 52px);
    }
    .consent-row {
      padding: var(--space-3);
    }
  }
</style>
