<script lang="ts">
  import { auth, playlistLinks, type MediaTarget } from "$lib/api";
  import { Button } from "$lib/components/ui/button";
  import { Input } from "$lib/components/ui/input";
  import AppDialog from "$lib/components/patterns/AppDialog.svelte";
  import Field from "$lib/components/patterns/Field.svelte";
  import Notice from "$lib/components/patterns/Notice.svelte";

  let {
    open = $bindable(false),
    target,
    onConnected,
  }: {
    open: boolean;
    target: MediaTarget | null;
    onConnected: (message: string, targetId: string) => void | Promise<void>;
  } = $props();

  const uid = $props.id();
  const formId = `library-access-${uid}`;
  let password = $state("");
  let saving = $state(false);
  let prepared = $state(false);
  let error = $state("");

  $effect(() => {
    if (!open) {
      prepared = false;
      password = "";
      return;
    }
    if (prepared) return;
    prepared = true;
    error = "";
  });

  async function save() {
    if (!target || saving || !password) return;
    saving = true;
    error = "";
    try {
      await auth.grantPlaylistConsent(password);
      password = "";
      const refreshed = await playlistLinks.targets();
      const currentTarget =
        refreshed.targets.find(item => item.id === target.id) ??
        refreshed.targets.find(
          item => item.protocol === "subsonic" && item.backendInstanceId === target.backendInstanceId,
        );
      let queued = true;
      try {
        if (!currentTarget?.credentialReferenceId) throw new Error("Playlist access is not ready yet.");
        await playlistLinks.enqueueLibraryIndex(currentTarget.credentialReferenceId);
      } catch {
        queued = false;
      }
      open = false;
      await onConnected(
        queued
          ? "Library access connected. Indexing started."
          : "Library access connected. Automatic indexing will start shortly.",
        target.id,
      );
    } catch (cause) {
      error = cause instanceof Error ? cause.message : "Library access could not be connected.";
    } finally {
      saving = false;
    }
  }
</script>

<AppDialog
  bind:open
  title="Allow Subsonic access?"
  description="Lets Allstarr read your Subsonic library in the background and keep your playlists in order."
  closeLabel="Close library access"
  busy={saving}
>
  <form
    id={formId}
    class="library-access-form"
    onsubmit={event => {
      event.preventDefault();
      void save();
    }}
  >
    <Notice title="Only your Allstarr account can use this credential.">
      It is encrypted, bound to this exact Subsonic identity, and never included in job payloads or logs.
    </Notice>
    <p class="identity-summary">
      <span>Signed-in listener</span><strong>{target?.displayName ?? "Current listener"}</strong>
    </p>
    <Field label="Subsonic password">
      {#snippet children({ id, describedby, invalid })}<Input
          {id}
          aria-describedby={describedby}
          {invalid}
          bind:value={password}
          type="password"
          autocomplete="current-password"
          required
          maxlength={2000}
        />{/snippet}
    </Field>
    {#if error}<Notice tone="error" urgent>{error}</Notice>{/if}
  </form>
  {#snippet footer()}<Button variant="text" onclick={() => (open = false)}>Cancel</Button><Button
      type="submit"
      form={formId}
      disabled={saving || !password}
    >
      {saving ? "Connecting…" : target?.credentialReferenceId ? "Update access" : "Allow and index"}
    </Button>{/snippet}
</AppDialog>

<style>
  .library-access-form {
    display: grid;
    gap: var(--space-4);
  }
  .identity-summary {
    display: grid;
    gap: 0.2rem;
    margin: 0;
  }
  .identity-summary span {
    color: var(--color-ink-muted);
    font-size: 0.82rem;
  }
</style>
