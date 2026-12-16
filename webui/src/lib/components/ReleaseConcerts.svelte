<script lang="ts">
  import { onMount } from "svelte";
  import { ExternalLink } from "@lucide/svelte";
  import { concerts, concertWhen, concertWhere, parsePlace, placeLabel, saleState, statusMessage, type ConcertList, type ConcertPlaces } from "$lib/concerts";
  import { countLabel } from "$lib/count-label";
  import { toast } from "$lib/toasts";
  import { Button } from "$lib/components/ui/button";
  import StatePill from "$lib/components/patterns/StatePill.svelte";
  import AdvancedFold from "$lib/components/patterns/AdvancedFold.svelte";

  // Upcoming shows of followed artists. Ticketmaster is asked only while this section is open, ten artists at a time.
  let { administrator = false }: { administrator?: boolean } = $props();
  const id = $props.id();
  let list = $state<ConcertList | null>(null), error = $state(""), loading = $state(true), rounds = 0;
  let placeOpen = $state(false), places = $state<ConcertPlaces | null>(null), placeError = $state(""), placeSaving = $state(false);
  let country = $state(""), city = $state(""), radius = $state<string | number | null>("100");
  let alive = true;

  const nearby = $derived((list?.artists ?? []).filter(item => item.nearby.length));
  const elsewhere = $derived((list?.artists ?? []).filter(item => !item.nearby.length));

  async function load(fresh = false) {
    if (fresh) rounds = 0;
    try {
      const next = await concerts.list(10);
      if (!alive) return;
      list = next; error = "";
      // More artists are still to be looked up: ask again, a few rounds at most while the page is open.
      if (next.status === "ready" && next.pending > 0 && ++rounds < 6) setTimeout(() => { if (alive) void load(); }, 400);
    } catch (cause) {
      if (alive) error = cause instanceof Error ? cause.message : "Concerts could not be loaded.";
    } finally { if (alive) loading = false; }
  }

  // The form opens only once the saved place is read, so nothing typed into it is overwritten by that read.
  async function openPlace() {
    placeError = "";
    if (placeOpen) { placeOpen = false; return; }
    if (!places) {
      try { places = await concerts.places(); }
      catch { toast.error("Your place could not be loaded. Try again."); return; }
    }
    const own = places.personal ?? places.household;
    country = own?.countryCode ?? ""; city = own?.city ?? ""; radius = String(own?.radiusKm ?? 100);
    placeOpen = true;
  }

  async function savePlace() {
    const parsed = parsePlace(country, city, radius);
    if (parsed.error || !parsed.place) { placeError = parsed.error ?? ""; return; }
    placeSaving = true; placeError = "";
    try { places = await concerts.setPlace(parsed.place); placeOpen = false; toast.success("Concerts now use your place."); await load(true); }
    catch (cause) { placeError = cause instanceof Error ? cause.message : "Your place could not be saved."; }
    finally { placeSaving = false; }
  }

  async function clearPlace() {
    placeSaving = true; placeError = "";
    try { places = await concerts.clearPlace(); placeOpen = false; toast.success("Concerts use the household's place again."); await load(true); }
    catch { placeError = "Your place could not be cleared."; }
    finally { placeSaving = false; }
  }

  onMount(() => { void load(); return () => { alive = false; }; });
</script>

<section class="concerts" aria-labelledby={`${id}-title`}>
  <div class="concerts-heading">
    <div>
      <h3 id={`${id}-title`}>Concerts near you</h3>
      {#if list?.status === "ready"}<p>{list.place ? `Shows ${placeLabel(list.place)}${list.placeIsPersonal ? " (your place)" : ""}.` : "No place is set, so every upcoming show is listed."}</p>{/if}
    </div>
    {#if list && list.status !== "notSetUp"}<Button variant="outline" size="sm" class="rounded-full" aria-expanded={placeOpen} onclick={() => void openPlace()}>Change place</Button>{/if}
  </div>
  {#if placeOpen}
    <form class="concert-place-form" aria-label="Your concert place" onsubmit={event => { event.preventDefault(); void savePlace(); }}>
      <label>Country <input maxlength="2" autocomplete="country" bind:value={country} disabled={placeSaving} placeholder="US" /></label>
      <label>City <input autocomplete="address-level2" bind:value={city} disabled={placeSaving} placeholder="Any" /></label>
      <label>Within (km) <input type="number" min="1" max="500" bind:value={radius} disabled={placeSaving} /></label>
      <div class="concert-place-actions">
        {#if places?.personal}<Button variant="text" size="sm" type="button" disabled={placeSaving} onclick={() => void clearPlace()}>Use the household's place</Button>{/if}
        <Button size="sm" type="submit" disabled={placeSaving}>{placeSaving ? "Saving…" : "Save my place"}</Button>
      </div>
      {#if placeError}<p class="notice-error" role="alert">{placeError}</p>{/if}
    </form>
  {/if}
  {#if error}<p class="notice-error" role="alert">{error} <Button variant="text" size="sm" onclick={() => void load(true)}>Try again</Button></p>
  {:else if loading && !list}<p class="concerts-muted" role="status">Looking up concerts…</p>
  {:else if list}
    {@const problem = statusMessage(list, administrator)}
    {#if problem}<p class="concerts-muted" role="status">{problem}</p>
    {:else}
      {#if nearby.length}
        <ul class="concert-artists" aria-label="Artists playing near you">
          {#each nearby as entry (entry.artist.id)}
            <li>
              <h4>{entry.artist.name}</h4>
              <ul class="concert-dates">
                {#each entry.nearby as concert (concert.id)}{@const sale = saleState(concert.status)}
                  <li>
                    <div><strong>{concertWhen(concert)}</strong><span>{concertWhere(concert)}</span></div>
                    <div class="concert-trailing">{#if sale}<StatePill compact filled tone={sale.tone} text={sale.label} />{/if}
                      <a class="concert-link" href={concert.url} target="_blank" rel="noopener noreferrer" aria-label={`Tickets for ${entry.artist.name} on ${concertWhen(concert)} (Ticketmaster)`}>Tickets <ExternalLink size={14} aria-hidden="true" /></a></div>
                  </li>
                {/each}
              </ul>
              {#if entry.otherCount}<p class="concerts-muted">{countLabel(entry.otherCount, "more date")} elsewhere{#if entry.url}{" · "}<a href={entry.url} target="_blank" rel="noopener noreferrer">All dates on Ticketmaster</a>{/if}</p>{/if}
            </li>
          {/each}
        </ul>
      {:else if !list.pending}
        <p class="concerts-muted">None of the {countLabel(list.followed, "artist")} you follow has a show near you yet.</p>
      {/if}
      {#if elsewhere.length}<AdvancedFold label={`Playing elsewhere: ${countLabel(elsewhere.length, "artist")}`}>
        <ul class="concert-elsewhere">{#each elsewhere as entry (entry.artist.id)}<li>{entry.artist.name} · {countLabel(entry.otherCount, "date")}{#if entry.url}{" · "}<a href={entry.url} target="_blank" rel="noopener noreferrer">Ticketmaster</a>{/if}</li>{/each}</ul>
      </AdvancedFold>{/if}
      {#if list.pending}<p class="concerts-muted" role="status">Checking {countLabel(list.pending, "more artist")}…</p>{/if}
      <p class="concerts-source">Concerts from Ticketmaster.</p>
    {/if}
  {/if}
</section>

<style>
  .concerts { display: grid; gap: var(--space-3); min-width: 0; }
  .concerts-heading { display: flex; min-width: 0; align-items: start; justify-content: space-between; gap: var(--space-3); flex-wrap: wrap; }
  .concerts-heading h3 { margin: 0; font-size: var(--text-md); font-weight: 600; }
  .concerts-heading p, .concerts-muted, .concerts-source { margin: 0; color: var(--color-ink-muted); font-size: var(--text-sm); line-height: 1.5; }
  .concerts-source { font-size: var(--text-xs); }
  .concert-place-form { display: grid; grid-template-columns: repeat(auto-fit, minmax(min(100%, 9rem), 1fr)); gap: var(--space-2) var(--space-3); align-items: end; border: 1px solid var(--color-edge); border-radius: var(--radius-md); padding: var(--space-3); }
  .concert-place-form label { display: grid; gap: var(--space-1); font-size: var(--text-xs); color: var(--color-ink-muted); }
  .concert-place-form input { min-width: 0; }
  .concert-place-actions { display: flex; flex-wrap: wrap; justify-content: flex-end; gap: var(--space-2); grid-column: 1 / -1; }
  .concert-artists { display: grid; gap: var(--space-3); margin: 0; padding: 0; list-style: none; }
  .concert-artists > li { display: grid; gap: var(--space-2); min-width: 0; border: 1px solid var(--color-edge); border-radius: var(--radius-list); padding: var(--space-3) var(--space-4); }
  .concert-artists h4 { margin: 0; font-size: var(--text-sm); font-weight: 600; }
  .concert-dates { display: grid; gap: var(--space-2); margin: 0; padding: 0; list-style: none; }
  .concert-dates > li { display: flex; min-width: 0; flex-wrap: wrap; align-items: center; justify-content: space-between; gap: var(--space-2); }
  .concert-dates > li > div:first-child { display: grid; min-width: 0; gap: 2px; font-size: var(--text-sm); }
  .concert-dates span { color: var(--color-ink-muted); font-size: var(--text-xs); overflow-wrap: anywhere; }
  .concert-trailing { display: flex; align-items: center; gap: var(--space-2); }
  .concert-link { display: inline-flex; min-height: 44px; align-items: center; gap: 4px; color: var(--color-signal); font-size: var(--text-sm); font-weight: 600; text-decoration: none; }
  .concert-link:hover { text-decoration: underline; }
  .concert-elsewhere { display: grid; gap: var(--space-1); margin: 0; padding-left: 1.1rem; font-size: var(--text-sm); }
</style>
