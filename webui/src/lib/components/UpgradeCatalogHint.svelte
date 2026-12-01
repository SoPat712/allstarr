<script lang="ts">
  import { Copy, PackagePlus } from "@lucide/svelte";
  import { toast } from "$lib/toasts";
  import { Button } from "$lib/components/ui/button";
  import { upgradeCatalog } from "$lib/extensions";

  // Shown to someone who came from version 2: its built-in source has shut down, and nothing replaces it by itself.
  // The catalog is only suggested. Adding it, and installing anything from it, stays the administrator's choice.
  let adding = $state(false);
  let field: HTMLInputElement | undefined = $state();

  async function copy() {
    try {
      if (!navigator.clipboard?.writeText) throw new Error();
      await navigator.clipboard.writeText(upgradeCatalog.url);
      toast.success("Copied.");
    } catch {
      field?.focus();
      field?.select();
      toast.info("Select and copy the highlighted text.");
    }
  }
</script>

<section class="settings-card catalog-hint" aria-labelledby="catalog-hint-title">
  <header><div><h3 id="catalog-hint-title">Play music you do not own, without an account</h3></div></header>
  <p>Version 2 streamed through SquidWTF, which has shut down. The SpotiFLAC extensions, now published as Mornye, add services that take its place. Other people make them, not Allstarr, and you see what each one may do before it is installed.</p>
  <div class="catalog-address">
    <label for="catalog-hint-address">Catalog address</label>
    <span class="catalog-value">
      <input id="catalog-hint-address" bind:this={field} type="url" readonly spellcheck="false" value={upgradeCatalog.url} />
      <Button variant="secondary" aria-label="Copy catalog address" onclick={() => void copy()}><Copy size={16} aria-hidden="true" />Copy</Button>
    </span>
  </div>
  <footer>
    <Button onclick={() => adding = true}><PackagePlus size={16} aria-hidden="true" />Add this catalog</Button>
    <Button variant="text" href={upgradeCatalog.page} target="_blank" rel="noopener noreferrer">About these extensions</Button>
  </footer>
</section>
{#if adding}{#await import("./ExtensionsView.svelte") then { default: ExtensionsView }}<ExtensionsView view="catalog" bind:open={adding} suggestedCatalog={upgradeCatalog} />{/await}{/if}

<style>
  .catalog-hint p { margin: 0; padding: var(--space-3) var(--space-4) 0; font-size: var(--text-sm); line-height: 1.5; }
  .catalog-address { display: grid; gap: var(--space-2); padding: var(--space-3) var(--space-4); }
  .catalog-address label { color: var(--color-ink); font-size: var(--text-sm); font-weight: 600; }
  .catalog-value { display: flex; min-width: 0; gap: var(--space-2); align-items: center; }
  .catalog-value input { flex: 1; min-width: 0; min-height: var(--control-md); border: 1px solid var(--color-edge); border-radius: var(--radius-md); background: var(--color-panel-raised); color: var(--color-ink); padding: 0 0.875rem; font-size: var(--text-sm); }
  .catalog-value input:focus-visible { border-color: var(--color-signal); outline: 1px solid var(--color-signal); }
  .catalog-hint footer { flex-wrap: wrap; justify-content: flex-start; gap: var(--space-2); }
</style>
