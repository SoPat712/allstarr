<script lang="ts">
  import { onMount } from "svelte";
  import { setupAccess } from "$lib/api";
  import type { BackendCandidate } from "$lib/access-api";
  import { waitForRestart } from "$lib/restart";
  import { Button } from "$lib/components/ui/button";
  import { Checkbox } from "$lib/components/ui/checkbox";
  import { Input } from "$lib/components/ui/input";
  import Field from "$lib/components/patterns/Field.svelte";
  import InlineLoading from "$lib/components/patterns/InlineLoading.svelte";
  import Notice from "$lib/components/patterns/Notice.svelte";
  import SelectField from "$lib/components/SelectField.svelte";
  import AppMark from "$lib/components/patterns/AppMark.svelte";
  let { onReady }: { onReady: () => Promise<void> } = $props();
  let status = $state<Awaited<ReturnType<typeof setupAccess.initial>> | null>(null);
  let backend = $state("Jellyfin"),
    url = $state(""),
    username = $state(""),
    password = $state("");
  // On by default: without it, Jellyfin only finds songs Allstarr adds at its own next scan.
  let scans = $state(true),
    busy = $state(false),
    saved = $state(false),
    // Setup signs in the administrator it just verified, so the dashboard opens straight after the restart.
    signedIn = $state(false),
    error = $state(""),
    loadError = $state("");
  // Media servers answering at the usual Docker addresses; offered as choices, never chosen for the person.
  let found = $state<BackendCandidate[]>([]),
    looking = $state(true);
  const abort = new AbortController();
  async function load() {
    loadError = "";
    try {
      status = await setupAccess.initial();
    } catch (cause) {
      loadError = cause instanceof Error ? cause.message : "Setup is unavailable. Check the data folder and try again.";
    }
  }
  async function discover() {
    try {
      found = (await setupAccess.discover(abort.signal)).candidates ?? [];
    } catch {
      found = [];
    } finally {
      looking = false;
    }
  }
  function choose(candidate: BackendCandidate) {
    backend = candidate.backend;
    url = candidate.url;
  }
  // A server left with its default name inside a container reports the container's random id (12 or 64 hex digits);
  // the product says more than that.
  const generatedName = (name: string) => /^[0-9a-f]{12}([0-9a-f]{52})?$/i.test(name.trim());
  const candidateName = (candidate: BackendCandidate) =>
    (candidate.serverName && !generatedName(candidate.serverName) ? candidate.serverName : "") ||
    candidate.product ||
    candidate.backend;
  const candidateDetail = (candidate: BackendCandidate) =>
    [[candidate.product || candidate.backend, candidate.version].filter(Boolean).join(" "), candidate.url].join(" · ");
  async function finishRestart() {
    await waitForRestart(abort.signal);
    await onReady();
  }
  async function save() {
    busy = true;
    error = "";
    try {
      if (!saved) {
        const result = await setupAccess.connect(
          { backend, url, username, password, useForLibraryScans: scans },
          status?.csrfToken ?? "",
        );
        saved = true;
        signedIn = result?.signedIn === true;
        try {
          sessionStorage.setItem("allstarr.setup.username", username);
          // Subsonic access was just allowed with this account, so sign-in needn't offer it again.
          if (backend === "Subsonic" && scans) sessionStorage.setItem("allstarr.setup.subsonicAccess", "1");
        } catch {
          /* sign-in just asks for it again */
        }
      }
      password = "";
      await finishRestart();
    } catch (cause) {
      error =
        cause instanceof Error
          ? cause.message
          : "The media server could not be saved. Check its address and try again.";
    } finally {
      password = "";
      busy = false;
    }
  }
  onMount(() => {
    void load();
    void discover();
    return () => abort.abort();
  });
</script>

<main class="grid min-h-svh place-items-center p-4">
  <section class="panel w-full max-w-lg p-6 sm:p-8" aria-labelledby="connect-title">
    <AppMark class="mb-6" />
    <h1 id="connect-title" class="text-2xl font-semibold">Connect your media server</h1>
    <p class="mt-3 text-ink">
      Allstarr sits in front of your media server: your music apps keep using your library as before, and gain search,
      playlists and playback from the music services you connect.
    </p>
    <p class="mt-2 text-ink-muted">
      Choose Jellyfin or Subsonic / OpenSubsonic. Allstarr verifies an administrator before saving this household's
      connection.
    </p>
    {#if saved}<p class="mt-4" role="status">
        {signedIn
          ? "Your connection is saved and you're signed in. Waiting for Allstarr to restart…"
          : "Your connection is saved. Waiting for Allstarr to restart…"}
      </p>{/if}
    {#if status && !status.storageReady}<Notice tone="error" class="mt-4">
        The data folder is not ready. Check its persistent mount and permissions, then restart Allstarr.
      </Notice>{/if}
    {#if loadError}<Notice tone="error" class="mt-4">{loadError}</Notice>{/if}
    {#if error}<Notice tone="error" urgent class="mt-4">{error}</Notice>{/if}
    {#if !saved}
      {#if looking}<div class="mt-6"><InlineLoading label="Looking for media servers" /></div>
      {:else if found.length}
        <section class="mt-6 grid gap-2" aria-labelledby="found-title">
          <h2 id="found-title" class="text-sm font-semibold text-ink">
            {found.length === 1 ? "Found a media server" : "Found media servers"}
          </h2>
          <p class="text-sm text-ink-muted">Choose one to fill in its address, or type another below.</p>
          <div class="pl-options" role="radiogroup" aria-labelledby="found-title">
            {#each found as candidate (candidate.url)}
              <label class="pl-option" class:active={backend === candidate.backend && url === candidate.url}>
                <input
                  type="radio"
                  name="found-media-server"
                  value={candidate.url}
                  checked={backend === candidate.backend && url === candidate.url}
                  disabled={busy}
                  onchange={() => choose(candidate)}
                />
                <span class="pl-option-text">
                  <strong>{candidateName(candidate)}</strong> <small>{candidateDetail(candidate)}</small>
                </span>
              </label>
            {/each}
          </div>
        </section>
      {/if}
      <form
        class="mt-6 space-y-4"
        onsubmit={event => {
          event.preventDefault();
          void save();
        }}
      >
        <Field label="Media server type">
          {#snippet children({ id })}<SelectField
              {id}
              label="Media server type"
              bind:value={backend}
              options={["Jellyfin", "Subsonic"]}
              disabled={busy}
            />{/snippet}
        </Field>
        <Field label="Media server address">
          {#snippet children({ id, describedby, invalid })}<Input
              {id}
              aria-describedby={describedby}
              {invalid}
              type="url"
              placeholder="http://media-server:8096"
              required
              bind:value={url}
              disabled={busy}
            />{/snippet}
        </Field>
        <Field label="Administrator username">
          {#snippet children({ id, describedby, invalid })}<Input
              {id}
              aria-describedby={describedby}
              {invalid}
              autocomplete="username"
              required
              bind:value={username}
              disabled={busy}
            />{/snippet}
        </Field>
        <Field label="Administrator password">
          {#snippet children({ id, describedby, invalid })}<Input
              {id}
              aria-describedby={describedby}
              {invalid}
              type="password"
              autocomplete="current-password"
              required
              bind:value={password}
              disabled={busy}
            />{/snippet}
        </Field>
        {#if backend === "Jellyfin"}<label class="flex items-start gap-3">
            <Checkbox bind:checked={scans} disabled={busy} /><span class="grid gap-1">
              <span>Let Allstarr tell Jellyfin when it adds songs</span><small class="text-sm text-ink-muted">
                Jellyfin then looks for them straight away instead of at its next scan. Allstarr keeps only an encrypted
                access token from this sign-in; your password is not stored.
              </small>
            </span>
          </label>{/if}
        <!-- Subsonic has no sign-in tokens: reading the library in the background needs this account's password, kept
             encrypted, so it is asked for here, once, instead of in a separate step after setup. -->
        {#if backend === "Subsonic"}<label class="flex items-start gap-3">
            <Checkbox bind:checked={scans} disabled={busy} /><span class="grid gap-1">
              <span>Allow Subsonic access</span><small class="text-sm text-ink-muted">
                Allstarr keeps this account's password encrypted on this server so it can read your library in the
                background and update the playlists it syncs. You can revoke it under Sources › Accounts.
              </small>
            </span>
          </label>{/if}
        <Button type="submit" disabled={busy || !status?.storageReady} class="w-full">
          {busy ? "Verifying…" : "Verify and save"}
        </Button>
      </form>
    {/if}
    {#if !busy && saved}<Button variant="secondary" class="mt-4 w-full" onclick={() => void save()}>
        Check restart again
      </Button>
    {:else if !busy && (loadError || (status && !status.storageReady))}<Button
        variant="secondary"
        class="mt-4 w-full"
        onclick={() => void load()}
      >
        {loadError ? "Try loading setup again" : "Check the data folder again"}
      </Button>{/if}
  </section>
</main>
