<script lang="ts">
  import { onMount } from "svelte";
  import { Button } from "$lib/components/ui/button";
  import CopyButton from "$lib/components/patterns/CopyButton.svelte";
  import ErrorState from "$lib/components/patterns/ErrorState.svelte";
  import Notice from "$lib/components/patterns/Notice.svelte";
  import { settings } from "$lib/api";
  import { listenerSupport, musicClientUrl, suggestedMusicClientUrl, type ListenerContext } from "$lib/support";

  // What a music app asks for when it is added: the server address and the listener's username. An administrator
  // sees it beside the household's address setting, so theirs follows that setting; `revision` changes when it is saved,
  // and `onsaved` reloads that setting after the suggested address is taken from here.
  let {
    administrator = false,
    revision = undefined,
    onsaved = undefined,
  }: { administrator?: boolean; revision?: unknown; onsaved?: () => unknown } = $props();
  let context = $state<ListenerContext | null>(null);
  let failed = $state(false);
  let address = $state("");
  let addressField = $state<HTMLInputElement>();
  let usernameField = $state<HTMLInputElement>();
  const usableAddress = $derived(musicClientUrl(address));
  const kind = $derived(context?.backend === "Subsonic" ? "Subsonic" : "Jellyfin");
  const unset = $derived(context?.addressSource === "unconfigured");
  const suggested = $derived(administrator && onsaved ? suggestedMusicClientUrl(window.location) : null);
  let saving = $state(false);
  let saveError = $state("");

  async function load() {
    try {
      const next = await listenerSupport.context();
      // An address a listener typed for themselves stays while the household has none.
      if (!context || next.musicClientUrl || administrator) address = next.musicClientUrl ?? "";
      context = next;
      failed = false;
    } catch {
      context = null;
      failed = true;
    }
  }
  async function useSuggested() {
    if (saving || !suggested) return;
    saving = true;
    saveError = "";
    try {
      await settings.save({ PUBLIC_LISTENER_URL: suggested });
      await onsaved?.();
      await load();
    } catch (cause) {
      saveError = cause instanceof Error ? cause.message : "The address could not be saved.";
    } finally {
      saving = false;
    }
  }
  onMount(() => void load());
  let loaded = false;
  $effect(() => {
    void revision;
    if (loaded) void load();
    loaded = true;
  });
</script>

{#if failed && !context}
  <ErrorState title="Couldn't load the app connection details." label="Connect a music app" onretry={load} />
{:else if context}
  <section class="settings-card connect-card" aria-labelledby="connect-card-title">
    <header>
      <div>
        <h3 id="connect-card-title">Connect a music app</h3>
        <small>
          Add a {kind} server in your music app with this address, your username and your usual media-server password.
        </small>
      </div>
    </header>
    {#if unset}
      <div class="card-notice">
        {#if suggested}
          <Notice>
            Music apps on your network can probably use <strong>{suggested}</strong>. If you have an HTTPS address,
            enter it above instead.{#if saveError}
              {saveError}{/if}
            {#snippet action()}<Button size="sm" disabled={saving} onclick={useSuggested}>
                Use this address
              </Button>{/snippet}
          </Notice>
        {:else}
          <Notice>
            {administrator
              ? "Set the music-client address above, for example http://192.0.2.10:5274: this server's address and port 5274, or your HTTPS address. Everyone copies it from their own settings."
              : "No address has been set for music apps. Enter the one your administrator gave you; it only changes what you copy."}
          </Notice>
        {/if}
      </div>
    {/if}
    <div class="settings-row">
      <div><label for="connect-address"><strong>Server address</strong></label></div>
      <span class="connect-value">
        <input
          id="connect-address"
          bind:this={addressField}
          type="url"
          spellcheck="false"
          autocomplete="off"
          bind:value={address}
          readonly={!unset || administrator}
          placeholder={administrator ? "" : "https://music.example.com"}
        />
        <CopyButton label="Copy server address" value={usableAddress} select={addressField} />
      </span>
    </div>
    {#if address && !usableAddress}<div class="card-notice">
        <Notice tone="warn">Use an HTTP or HTTPS address without sign-in details, a query or a fragment.</Notice>
      </div>{/if}
    <div class="settings-row">
      <div><label for="connect-username"><strong>Username</strong></label></div>
      <span class="connect-value">
        <input id="connect-username" bind:this={usernameField} value={context.username} readonly />
        <CopyButton label="Copy username" value={context.username} select={usernameField} />
      </span>
    </div>
    {#if kind === "Jellyfin"}
      <footer>
        <Button
          variant="outline"
          href={usableAddress ? `${usableAddress}/web/` : undefined}
          disabled={!usableAddress}
          target="_blank"
          rel="noopener noreferrer"
        >
          Open web player
        </Button>
      </footer>
    {/if}
  </section>
{/if}

<style>
  /* A whole address should be readable beside its Copy button once the card has room for both; a narrower card keeps
     the shared row columns, so the label isn't squeezed under the field. */
  @container (min-width: 40rem) {
    :global(.settings-surface) .connect-card .settings-row {
      grid-template-columns: minmax(0, 1fr) minmax(10rem, 24rem);
    }
  }
  .connect-value {
    display: flex;
    min-width: 0;
    align-items: center;
    gap: var(--space-2);
  }
  .connect-value input {
    flex: 1;
    min-width: 0;
    min-height: var(--control-md);
    padding-inline: var(--space-3);
    border: 1px solid var(--color-edge);
    border-radius: var(--radius-md);
    background: var(--color-panel-raised);
    color: var(--color-ink);
  }
  .connect-card footer {
    display: flex;
    justify-content: flex-end;
  }
</style>
