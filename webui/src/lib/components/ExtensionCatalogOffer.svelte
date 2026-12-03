<script lang="ts">
  import { Copy, PackagePlus } from "@lucide/svelte";
  import { toast } from "$lib/toasts";
  import { extensions } from "$lib/api";
  import { Badge } from "$lib/components/ui/badge";
  import { Button } from "$lib/components/ui/button";
  import { spotiflacCatalog } from "$lib/extensions";

  // Asked of every installation: these extensions are what plays music nobody here owns without an account. The
  // catalog is only offered. Adding it, and installing anything from it, stays the administrator's choice.
  let { fromVersion2 = false }: { fromVersion2?: boolean } = $props();
  let adding = $state(false);
  let added = $state(false);
  let field: HTMLInputElement | undefined = $state();

  async function check() {
    try { added = (await extensions.registries()).some((item) => item.registryUrl === spotiflacCatalog.url); }
    catch { added = false; }
  }

  async function copy() {
    try {
      if (!navigator.clipboard?.writeText) throw new Error();
      await navigator.clipboard.writeText(spotiflacCatalog.url);
      toast.success("Copied.");
    } catch {
      field?.focus();
      field?.select();
      toast.info("Select and copy the highlighted text.");
    }
  }

  // Checked when the guide opens and again whenever the catalog dialog closes.
  $effect(() => { if (!adding) void check(); });
</script>

<section class="settings-card catalog-offer" aria-labelledby="catalog-offer-title">
  <header><div><h3 id="catalog-offer-title">Use the SpotiFLAC extensions?</h3></div>{#if added}<Badge state="healthy">Added</Badge>{/if}</header>
  <p>{fromVersion2 ? "Version 2 streamed through SquidWTF, which has shut down. " : ""}The SpotiFLAC extensions, now published as Mornye, let Allstarr search and play music that nobody here owns, without an account of your own, from services such as Deezer, Tidal, Qobuz, YouTube Music and SoundCloud. Other people make them, not Allstarr. You choose which ones to install and see what each one may do before it is turned on.</p>
  <p>Some of them, such as Deezer and Tidal, sign in through a check page. Allstarr's sign-in helper does that by itself; only if it can't, their page under Sources shows how to finish it by hand.</p>
  <div class="catalog-address">
    <label for="catalog-offer-address">Catalog address</label>
    <span class="catalog-value">
      <input id="catalog-offer-address" bind:this={field} type="url" readonly spellcheck="false" value={spotiflacCatalog.url} />
      <Button variant="secondary" aria-label="Copy catalog address" onclick={() => void copy()}><Copy size={16} aria-hidden="true" />Copy</Button>
    </span>
  </div>
  <footer>
    <Button onclick={() => adding = true}><PackagePlus size={16} aria-hidden="true" />{added ? "Choose services" : "Yes, add this catalog"}</Button>
    <Button variant="text" href={spotiflacCatalog.page} target="_blank" rel="noopener noreferrer">About these extensions</Button>
  </footer>
</section>
{#if adding}{#await import("./ExtensionsView.svelte") then { default: ExtensionsView }}<ExtensionsView view="catalog" bind:open={adding} suggestedCatalog={spotiflacCatalog} />{/await}{/if}

<style>
  .catalog-offer header { align-items: center; }
  .catalog-offer p { margin: 0; padding: var(--space-3) var(--space-4) 0; font-size: var(--text-sm); line-height: 1.5; }
  .catalog-address { display: grid; gap: var(--space-2); padding: var(--space-3) var(--space-4); }
  .catalog-address label { color: var(--color-ink); font-size: var(--text-sm); font-weight: 600; }
  .catalog-value { display: flex; min-width: 0; gap: var(--space-2); align-items: center; }
  .catalog-value input { flex: 1; min-width: 0; min-height: var(--control-md); border: 1px solid var(--color-edge); border-radius: var(--radius-md); background: var(--color-panel-raised); color: var(--color-ink); padding: 0 0.875rem; font-size: var(--text-sm); }
  .catalog-value input:focus-visible { border-color: var(--color-signal); outline: 1px solid var(--color-signal); }
  .catalog-offer footer { flex-wrap: wrap; justify-content: flex-start; gap: var(--space-2); }
</style>
