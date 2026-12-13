<script lang="ts">
  import { onMount } from "svelte";
  import { Copy } from "@lucide/svelte";
  import { listeningApps, type ListeningApp, type ListeningAppCreated } from "$lib/api";
  import { formatLocalDateTime } from "$lib/dates";
  import { intakeAddress } from "$lib/history-plays";
  import { listenerSupport, supportError } from "$lib/support";
  import { toast } from "$lib/toasts";
  import { Button } from "$lib/components/ui/button";
  import { Switch } from "$lib/components/ui/switch";
  import ConfirmDialog from "$lib/components/ConfirmDialog.svelte";
  import ErrorState from "$lib/components/patterns/ErrorState.svelte";
  import RowsSkeleton from "$lib/components/patterns/RowsSkeleton.svelte";

  // Other players and scrobblers send plays to Allstarr as if it were ListenBrainz, each with a personal token.
  let { administrator = false }: { administrator?: boolean } = $props();
  let items = $state<ListeningApp[]>([]), loading = $state(true), error = $state("");
  let address = $state<string | null>(null);
  let relay = $state(false), creating = $state(false), created = $state<ListeningAppCreated | null>(null);
  let revoking = $state<ListeningApp | null>(null), revokeOpen = $state(false), revokeBusy = $state(false), revokeError = $state("");
  let addressField = $state<HTMLInputElement>(), tokenField = $state<HTMLInputElement>();
  let disposed = false;

  async function load() {
    error = "";
    try { items = (await listeningApps.list()).items; }
    catch (cause) { if (!disposed) error = supportError(cause, "Your listening apps couldn't be loaded. Try again."); }
    finally { if (!disposed) loading = false; }
  }
  async function loadAddress() {
    // Without the music-client address the card still works; it explains what to use instead.
    try { address = intakeAddress((await listenerSupport.context()).musicClientUrl); } catch { address = null; }
  }

  async function copy(value: string, input?: HTMLInputElement) {
    try {
      if (!navigator.clipboard?.writeText) throw new Error();
      await navigator.clipboard.writeText(value);
      toast.success("Copied.");
    } catch {
      input?.focus();
      input?.select();
      toast.info("Select and copy the highlighted text.");
    }
  }

  async function create() {
    if (creating) return;
    creating = true;
    error = "";
    try {
      created = await listeningApps.create(relay);
      items = [{ id: created.id, relayExternally: created.relayExternally, createdAt: created.createdAt }, ...items.filter(item => item.id !== created!.id)];
    } catch (cause) { error = supportError(cause, "The token couldn't be created. Try again."); }
    finally { creating = false; }
  }

  async function revoke() {
    if (!revoking || revokeBusy) return;
    revokeBusy = true;
    revokeError = "";
    const target = revoking;
    try {
      await listeningApps.revoke(target.id);
      items = items.filter(item => item.id !== target.id);
      if (created?.id === target.id) created = null;
      revokeOpen = false;
      toast.success("Token revoked.");
    } catch (cause) { revokeError = supportError(cause, "The token couldn't be revoked. Try again."); }
    finally { revokeBusy = false; }
  }

  onMount(() => {
    void load();
    void loadAddress();
    return () => { disposed = true; };
  });
</script>

<section class="settings-card listening-apps" aria-labelledby="listening-apps-heading">
  <header><div><h3 id="listening-apps-heading">Listening apps</h3><small>Other players and scrobblers can add their plays to your history. In the app, choose ListenBrainz, enter this address as its server and a token below as its ListenBrainz token. A song Allstarr already heard within ten minutes counts once.</small></div></header>
  <div class="settings-row">
    <div><label for="listening-apps-address"><strong>Address for apps</strong></label>
      <small>{address ? "Apps send plays to /1/submit-listens under this address." : administrator ? "Set the music-client address in Settings → Apps, then copy it from here." : "No music-client address is set. Use the address your music apps connect to, followed by /allstarr/listenbrainz."}</small></div>
    <span class="copy-value">
      <input id="listening-apps-address" bind:this={addressField} readonly value={address ?? "https://<music address>/allstarr/listenbrainz"} spellcheck="false" />
      <Button variant="secondary" disabled={!address} aria-label="Copy address for apps" onclick={() => void copy(address!, addressField)}><Copy size={16} aria-hidden="true" />Copy</Button>
    </span>
  </div>
  {#if administrator && !address}<div class="settings-row"><div><small>The address music apps use is set for everyone.</small></div><Button variant="text" href="#/settings/apps">Open Settings → Apps</Button></div>{/if}
  {#if created}
    <div class="new-token" role="status" aria-live="polite">
      <strong>Copy this token now</strong>
      <small>It won't be shown again. Revoke it below and create another if you lose it.</small>
      <span class="copy-value">
        <input bind:this={tokenField} readonly value={created.token} aria-label="New listening app token" spellcheck="false" />
        <Button variant="secondary" aria-label="Copy token" onclick={() => void copy(created!.token, tokenField)}><Copy size={16} aria-hidden="true" />Copy</Button>
      </span>
      <Button variant="text" onclick={() => created = null}>Done</Button>
    </div>
  {/if}
  <div class="settings-row create-row">
    <label class="relay-line"><Switch bind:checked={relay} aria-describedby="listening-apps-relay-help" disabled={creating} /><span><strong>Send to connected services</strong>
      <small id="listening-apps-relay-help">{relay ? "Plays from this app are also scrobbled to your Last.fm or ListenBrainz." : "Plays from this app stay in your history here."}</small></span></label>
    <Button disabled={creating} onclick={() => void create()}>{creating ? "Creating…" : "Create token"}</Button>
  </div>
  {#if error}<p class="notice-error card-notice" role="alert">{error}</p>{/if}
  {#if loading}<RowsSkeleton count={2} />
  {:else if error && !items.length}<div class="card-notice"><ErrorState title="Listening apps are unavailable" detail={error} onretry={load} /></div>
  {:else}
    <ul class="token-list" aria-label="Listening app tokens">
      {#each items as item (item.id)}
        <li class="settings-row">
          <div><strong>Token created {formatLocalDateTime(item.createdAt, "earlier")}</strong>
            <small>{item.relayExternally ? "Also sends plays to your connected services." : "Keeps plays here only."}</small></div>
          <Button variant="destructive-text" aria-label={`Revoke token created ${formatLocalDateTime(item.createdAt, "earlier")}`} onclick={() => { revoking = item; revokeError = ""; revokeOpen = true; }}>Revoke</Button>
        </li>
      {:else}
        <li class="settings-row"><div><small>No tokens yet. Create one for each app you want to send plays.</small></div></li>
      {/each}
    </ul>
  {/if}
</section>

<ConfirmDialog bind:open={revokeOpen} title="Revoke this token?" description="Apps using it can no longer send plays." safe="Plays it already sent stay in your history." confirmLabel="Revoke" disabled={revokeBusy} closeOnConfirm={false} error={revokeError} onConfirm={revoke} />

<style>
  .listening-apps :global(.settings-row) { grid-template-columns: minmax(0, 1fr) minmax(12rem, 26rem); }
  .listening-apps .token-list :global(.settings-row), .listening-apps .create-row { grid-template-columns: minmax(0, 1fr) auto; }
  .listening-apps label strong { color: var(--color-ink); }
  .copy-value { display: flex; min-width: 0; align-items: center; gap: var(--space-2); }
  .copy-value input { flex: 1; min-width: 0; min-height: var(--control-md); padding-inline: var(--space-3); border: 1px solid var(--color-edge); border-radius: var(--radius-md); background: var(--color-panel-raised); color: var(--color-ink); font-family: ui-monospace, SFMono-Regular, Menlo, monospace; font-size: var(--text-sm); }
  .new-token { display: grid; gap: var(--space-2); margin: var(--space-2) var(--space-6) var(--space-3); border: 1px solid var(--color-signal); border-radius: var(--radius-md); padding: var(--space-3) var(--space-4); background: color-mix(in srgb, var(--color-signal) 6%, var(--color-panel)); }
  .new-token strong { color: var(--color-ink); font-size: var(--text-sm); }
  .new-token small { color: var(--color-ink-muted); font-size: .8125rem; }
  .new-token > :global([data-slot="button"]) { justify-self: end; }
  .relay-line { display: flex; min-width: 0; align-items: flex-start; gap: var(--space-3); cursor: pointer; }
  .relay-line :global(.ui-switch) { flex: 0 0 auto; margin-top: 2px; }
  .relay-line span { display: grid; gap: .125rem; min-width: 0; }
  .relay-line strong { font-size: var(--text-sm); font-weight: 500; }
  .relay-line small { color: var(--color-ink-muted); font-size: .8125rem; line-height: 1.125rem; }
  .token-list { margin: 0; padding: 0; border-top: 1px solid var(--color-edge); list-style: none; }
  .token-list li + li { border-top: 1px solid var(--color-edge); }
  .card-notice { margin: 0 var(--space-6) var(--space-4); }
  @media (max-width: 650px) {
    .listening-apps :global(.settings-row), .listening-apps .token-list :global(.settings-row), .listening-apps .create-row { grid-template-columns: minmax(0, 1fr); }
    .new-token, .card-notice { margin-inline: var(--space-4); }
    .copy-value input { font-size: var(--text-xs); }
  }
</style>
