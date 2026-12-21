<script lang="ts">
  import { Copy, PackagePlus } from "@lucide/svelte";
  import { toast } from "$lib/toasts";
  import { extensions, type ExtensionPackage } from "$lib/api";
  import { Badge } from "$lib/components/ui/badge";
  import { Button } from "$lib/components/ui/button";
  import ItemRow from "$lib/components/patterns/ItemRow.svelte";
  import StatePill from "$lib/components/patterns/StatePill.svelte";
  import ProviderArtwork from "$lib/components/ProviderArtwork.svelte";
  import { addedExtensions, extensionAddsSentence, spotiflacCatalog } from "$lib/extensions";

  // Asked of every installation: these extensions are what plays music nobody here owns without an account. The
  // catalog is only offered. Adding it, and installing anything from it, stays the administrator's choice.
  let adding = $state(false);
  let catalogAdded = $state(false);
  let saving = $state(false);
  let field: HTMLInputElement | undefined = $state();
  // What turning extensions on added, so the step says which sources are new and what comes next.
  let packages = $state<ExtensionPackage[]>([]);
  const added = $derived(addedExtensions(packages));

  // "Yes" adds the catalog at once (Allstarr checks the address first), then opens its list to choose services from.
  async function addCatalog() {
    if (adding || saving) return;
    if (catalogAdded) {
      adding = true;
      return;
    }
    saving = true;
    try {
      await extensions.addRegistry(spotiflacCatalog.name, spotiflacCatalog.url);
      catalogAdded = true;
      adding = true;
    } catch (cause) {
      toast.error(
        cause instanceof Error && cause.message
          ? cause.message
          : "The catalog could not be added. Check the server's internet connection and try again.",
      );
    } finally {
      saving = false;
    }
  }

  async function check() {
    const [registries, installed] = await Promise.allSettled([extensions.registries(), extensions.packages()]);
    catalogAdded =
      registries.status === "fulfilled" &&
      Array.isArray(registries.value) &&
      registries.value.some(item => item.registryUrl === spotiflacCatalog.url);
    packages = installed.status === "fulfilled" && Array.isArray(installed.value) ? installed.value : [];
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
  $effect(() => {
    if (!adding) void check();
  });
</script>

<section class="settings-card catalog-offer" aria-labelledby="catalog-offer-title">
  <header>
    <div><h3 id="catalog-offer-title">Use the SpotiFLAC extensions?</h3></div>
    {#if catalogAdded}<Badge state="healthy">Added</Badge>{/if}
  </header>
  <p>
    The SpotiFLAC extensions, now published as Mornye, let Allstarr search and play music that nobody here owns, without
    an account of your own, from services such as Deezer, Tidal, Qobuz, YouTube Music and SoundCloud. Other people make
    them, not Allstarr. You choose which ones to install and see what each one may do before it is turned on.
  </p>
  <p>
    Some of them, such as Deezer and Tidal, sign in through a check page. Allstarr's sign-in helper does that by itself;
    only if it can't, their page under Sources shows how to finish it by hand.
  </p>
  <div class="catalog-address">
    <label for="catalog-offer-address">Catalog address</label>
    <span class="catalog-value">
      <input
        id="catalog-offer-address"
        bind:this={field}
        type="url"
        readonly
        spellcheck="false"
        value={spotiflacCatalog.url}
      />
      <Button variant="secondary" aria-label="Copy catalog address" onclick={() => void copy()}>
        <Copy size={16} aria-hidden="true" />Copy
      </Button>
    </span>
  </div>
  <footer>
    <Button disabled={saving} onclick={() => void addCatalog()}>
      <PackagePlus size={16} aria-hidden="true" />{saving
        ? "Adding…"
        : catalogAdded
          ? "Choose services"
          : "Yes, add this catalog"}
    </Button>
    <Button variant="text" href={spotiflacCatalog.page} target="_blank" rel="noopener noreferrer">
      About these extensions
    </Button>
  </footer>
  {#if added.on.length || added.waiting.length}<section class="catalog-added" aria-labelledby="catalog-added-title">
      <h4 id="catalog-added-title">Added to your sources</h4>
      <div role="list" aria-labelledby="catalog-added-title">
        {#each added.on as item (item.id)}<div role="listitem">
            <ItemRow
              title={item.displayName}
              subtitle={extensionAddsSentence(item.capabilities)}
              href={`#/sources/services/${encodeURIComponent(item.extensionId)}`}
              actionLabel={`Open ${item.displayName} in Sources`}
            >
              {#snippet leading()}<ProviderArtwork
                  id={item.extensionId}
                  definition={{
                    id: item.extensionId,
                    name: item.displayName,
                    logoUrl: item.iconUrl,
                    categories: item.capabilities,
                  }}
                  decorative
                />{/snippet}
              {#snippet pill()}<StatePill tone="ok" text="On" />{/snippet}
            </ItemRow>
          </div>{/each}
        {#each added.waiting as item (item.id)}<div role="listitem">
            <ItemRow
              title={item.displayName}
              subtitle="Downloaded. Review what it may do under Sources to turn it on."
              href="#/sources/services"
              actionLabel={`Review ${item.displayName} in Sources`}
            >
              {#snippet leading()}<ProviderArtwork
                  id={item.extensionId}
                  definition={{
                    id: item.extensionId,
                    name: item.displayName,
                    logoUrl: item.iconUrl,
                    categories: item.capabilities,
                  }}
                  decorative
                />{/snippet}
              {#snippet pill()}<StatePill tone="warn" text="Not on yet" />{/snippet}
            </ItemRow>
          </div>{/each}
      </div>
      {#if added.on.length}<p class="catalog-next">
          Allstarr checks new sources by itself; open one to see how it's doing. In the next step, choose which source
          Allstarr asks first.
        </p>{/if}
    </section>{/if}
</section>
{#if adding}{#await import("./ExtensionsView.svelte") then { default: ExtensionsView }}<ExtensionsView
      view="catalog"
      bind:open={adding}
      suggestedCatalog={spotiflacCatalog}
    />{/await}{/if}

<style>
  .catalog-offer header {
    align-items: center;
  }
  .catalog-offer p {
    margin: 0;
    padding: var(--space-3) var(--space-4) 0;
    font-size: var(--text-sm);
    line-height: 1.5;
  }
  .catalog-address {
    display: grid;
    gap: var(--space-2);
    padding: var(--space-3) var(--space-4);
  }
  .catalog-address label {
    color: var(--color-ink);
    font-size: var(--text-sm);
    font-weight: 600;
  }
  .catalog-value {
    display: flex;
    min-width: 0;
    gap: var(--space-2);
    align-items: center;
  }
  .catalog-value input {
    flex: 1;
    min-width: 0;
    min-height: var(--control-md);
    border: 1px solid var(--color-edge);
    border-radius: var(--radius-md);
    background: var(--color-panel-raised);
    color: var(--color-ink);
    padding: 0 0.875rem;
    font-size: var(--text-sm);
  }
  .catalog-value input:focus-visible {
    border-color: var(--color-signal);
    outline: 1px solid var(--color-signal);
  }
  .catalog-added {
    display: grid;
    /* A row's one-line subtitle must not widen the section past its card. */
    grid-template-columns: minmax(0, 1fr);
    gap: var(--space-2);
    border-top: 1px solid var(--color-edge);
    padding: var(--space-3) var(--space-4) var(--space-4);
  }
  .catalog-added h4 {
    margin: 0;
    font-size: var(--text-sm);
    font-weight: 600;
  }
  .catalog-added p.catalog-next {
    padding: 0;
    color: var(--color-ink-muted);
  }
  .catalog-offer footer {
    flex-wrap: wrap;
    justify-content: flex-start;
    gap: var(--space-2);
  }
</style>
