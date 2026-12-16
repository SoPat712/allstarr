<script lang="ts">
  import { onMount } from "svelte";
  import { ApiError } from "$lib/api-client";
  import { concerts, parsePlace, placeLabel, statusMessage, type ConcertSettings } from "$lib/concerts";
  import { toast } from "$lib/toasts";
  import { Button } from "$lib/components/ui/button";

  // The household's Ticketmaster key and where "near" is. The key is write-only: the server never sends it back.
  const id = $props.id();
  let settings = $state<ConcertSettings | null>(null), error = $state(""), saving = $state(false), loadError = $state("");
  let apiKey = $state(""), country = $state(""), city = $state(""), radius = $state<string | number | null>("100");

  function fill(next: ConcertSettings) {
    settings = next; apiKey = "";
    country = next.place?.countryCode ?? ""; city = next.place?.city ?? ""; radius = String(next.place?.radiusKm ?? 100);
  }

  async function load() {
    try { fill(await concerts.settings()); loadError = ""; }
    catch (cause) { loadError = cause instanceof Error ? cause.message : "Concert settings could not be loaded."; }
  }

  async function save(removeKey = false) {
    if (!settings || saving) return;
    error = "";
    const place = country.trim() ? parsePlace(country, city, radius) : { place: null, error: null };
    if (place.error) { error = place.error; return; }
    saving = true;
    try {
      const body = { revision: settings.revision, apiKey: removeKey ? "" : apiKey.trim() || null,
        ...(place.place ?? { countryCode: "" }) };
      fill(await concerts.saveSettings(body));
      toast.success(removeKey ? "Ticketmaster key removed. Concerts are off." : "Concert settings saved.");
    } catch (cause) {
      error = cause instanceof ApiError && cause.status === 409 ? "Someone else changed these settings. They have been reloaded; check them and save again."
        : cause instanceof Error ? cause.message : "Concert settings could not be saved.";
      if (cause instanceof ApiError && cause.status === 409) await load();
    } finally { saving = false; }
  }

  onMount(() => { void load(); });
</script>

<form class="settings-card" aria-label="Concerts settings" onsubmit={event => { event.preventDefault(); void save(); }}>
  <header><div><div class="settings-card-title"><h3>Concerts</h3><span class="scope-tag" data-scope="everyone">Everyone</span></div>
    <p>Upcoming shows of artists people follow, from Ticketmaster. Get a free key at developer.ticketmaster.com (Consumer Key). Allstarr asks only when someone opens New releases, and keeps answers for 12 hours.</p></div></header>
  {#if loadError}<p class="notice-error" role="alert">{loadError}</p>
  {:else if settings}
    {@const problem = settings.keyConfigured ? statusMessage(settings, true) : null}
    {#if problem}<p class="notice-error" role="status">{problem}</p>{/if}
    <div class="settings-fields">
      <div class="setting-field settings-row">
        <div><label for={`${id}-key`}><strong>Ticketmaster key</strong></label> <small>{settings.keyConfigured ? "A key is saved. Enter a new one to replace it." : "Not set. Concerts stay off until a key is saved."}</small></div>
        <div class="setting-input">
          <input id={`${id}-key`} type="password" autocomplete="off" placeholder={settings.keyConfigured ? "Key saved" : "Consumer Key"} bind:value={apiKey} disabled={saving} />
          {#if settings.keyConfigured}<Button variant="text" class="settings-danger" type="button" disabled={saving} onclick={() => void save(true)}>Remove key…</Button>{/if}
        </div>
      </div>
      <div class="setting-field settings-row">
        <div><label for={`${id}-country`}><strong>Country</strong></label> <small>Two letters, such as US or GB. Listeners can choose their own place on New releases.</small></div>
        <div class="setting-input"><input id={`${id}-country`} maxlength="2" autocomplete="country" bind:value={country} disabled={saving} /></div>
      </div>
      <div class="setting-field settings-row">
        <div><label for={`${id}-city`}><strong>City</strong></label> <small>Leave empty to count the whole country as near.</small></div>
        <div class="setting-input"><input id={`${id}-city`} autocomplete="address-level2" bind:value={city} disabled={saving} /></div>
      </div>
      <div class="setting-field settings-row">
        <div><label for={`${id}-radius`}><strong>Distance (km)</strong></label> <small>How far from the city still counts as near, 1 to 500.</small></div>
        <div class="setting-input"><input id={`${id}-radius`} type="number" min="1" max="500" bind:value={radius} disabled={saving} /></div>
      </div>
    </div>
    {#if settings.place}<p class="concert-place">Now: {placeLabel(settings.place)}.</p>{/if}
    {#if error}<p class="notice-error settings-impact" role="alert">{error}</p>{/if}
    <footer class="concert-actions"><Button type="submit" disabled={saving}>{saving ? "Saving…" : "Save"}</Button></footer>
  {/if}
</form>

<style>
  header p { margin: var(--space-1) 0 0; color: var(--color-ink-muted); font-size: var(--text-sm); line-height: 1.5; }
  .concert-place { margin: 0; color: var(--color-ink-muted); font-size: var(--text-xs); }
  .concert-actions { display: flex; justify-content: flex-end; }
  .setting-input input { min-width: 0; }
</style>
