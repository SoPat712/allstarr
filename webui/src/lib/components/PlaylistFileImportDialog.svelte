<script lang="ts">
  import { untrack } from "svelte";
  import { X } from "@lucide/svelte";
  import { playlistFiles, type PlaylistFileMapping, type PlaylistFilePreview } from "$lib/api";
  import { countLabel } from "$lib/count-label";
  import { playlistFileColumns, playlistFileFormatName, playlistFileMapping } from "$lib/playlist-files";
  import { Dialog } from "$lib/components/ui/dialog";
  import { Button, buttonVariants } from "$lib/components/ui/button";
  import FilePicker from "$lib/components/FilePicker.svelte";
  import SelectField from "$lib/components/SelectField.svelte";

  // Brings a playlist in from a file: the server reads it, the listener checks what it found, then imports it.
  let { open = $bindable(false), onSaved }: { open?: boolean; onSaved: (message: string) => void | Promise<void> } =
    $props();
  let preview = $state<PlaylistFilePreview | null>(null),
    name = $state(""),
    busy = $state(false),
    error = $state("");
  let pickerRevision = $state(0),
    request = 0;
  const facts = $derived(preview ? playlistFileColumns(preview) : []);

  // Each opening starts clean. Only opening is tracked: the reset reads values it also writes, which would loop.
  $effect(() => {
    if (!open) return;
    untrack(() => {
      preview = null;
      name = "";
      error = "";
      busy = false;
      pickerRevision++;
      request++;
    });
  });

  async function read(action: () => Promise<PlaylistFilePreview>, rename: boolean) {
    const current = ++request;
    busy = true;
    error = "";
    try {
      const result = await action();
      if (current !== request) return;
      preview = result;
      if (rename) name = result.name;
    } catch (cause) {
      if (current === request) error = cause instanceof Error ? cause.message : "The file could not be read.";
    } finally {
      if (current === request) busy = false;
    }
  }

  function choose(files: File[]) {
    const file = files[0];
    if (!file) return;
    preview = null;
    void read(() => playlistFiles.preview(file), true);
  }

  function remap(fact: keyof PlaylistFileMapping, value: string) {
    if (!preview) return;
    const uploadId = preview.uploadId,
      mapping = playlistFileMapping(preview.mapping, fact, value);
    void read(() => playlistFiles.map(uploadId, mapping), false);
  }

  async function importFile() {
    if (!preview || busy || !preview.songCount) return;
    const current = ++request,
      target = preview,
      title = name.trim() || target.name;
    busy = true;
    error = "";
    try {
      await playlistFiles.import(target.uploadId, title);
      open = false;
      await onSaved(`${title} is being imported. Its songs fill in as they are matched.`);
    } catch (cause) {
      if (current === request) error = cause instanceof Error ? cause.message : "The playlist could not be imported.";
    } finally {
      if (current === request) busy = false;
    }
  }
</script>

<Dialog.Root bind:open>
  <Dialog.Portal>
    <Dialog.Overlay class="dialog-overlay" /><Dialog.Content class="source-dialog playlist-file-dialog">
      <header>
        <div>
          <Dialog.Title>Import from a file</Dialog.Title><Dialog.Description>
            Choose a playlist file: CSV or text, M3U or M3U8, or JSON, up to 2 MB. Nothing is imported until you
            confirm.
          </Dialog.Description>
        </div>
        <Dialog.Close class="icon-button" aria-label="Close file import">
          <X size={18} aria-hidden="true" />
        </Dialog.Close>
      </header>
      <form
        class="file-body"
        onsubmit={event => {
          event.preventDefault();
          void importFile();
        }}
      >
        <div class="file-scroll">
          {#key pickerRevision}<FilePicker
              label="Playlist file"
              accept=".csv,.tsv,.txt,.m3u,.m3u8,.json,text/csv,text/plain,application/json,audio/x-mpegurl"
              buttonLabel="Choose a playlist file"
              disabled={busy}
              onselect={choose}
            />{/key}
          {#if busy && !preview}<p class="muted" role="status">Reading the file…</p>{/if}
          {#if error}<p class="notice-error" role="alert">{error}</p>{/if}
          {#if preview}
            <label class="name-field">Playlist name<input bind:value={name} disabled={busy} maxlength="200" /></label>
            <p class="muted" role="status">
              {preview.songCount
                ? `${countLabel(preview.songCount, "song")} found in this ${playlistFileFormatName(preview.format)}.`
                : "No songs were found with these columns."}{preview.unreadable.length
                ? ` ${countLabel(Math.min(preview.unreadable.length, 20), "line")}${preview.unreadable.length > 20 ? " or more" : ""} named no song and will be left out.`
                : ""}
            </p>
            {#if preview.columns.length}
              <fieldset class="file-columns" disabled={busy}>
                <legend>Columns</legend>
                {#each facts as fact (fact.id)}
                  <label class="file-column">
                    <span>{fact.label}</span><SelectField
                      value={fact.value}
                      label={`${fact.label} column`}
                      options={fact.options}
                      onchange={value => remap(fact.id, value)}
                    />
                  </label>
                {/each}
              </fieldset>
            {/if}
            {#if preview.songs.length}
              <ol class="file-songs" aria-label="Songs found in the file">
                {#each preview.songs as song (song.position)}<li>
                    <strong>{song.title}</strong>
                    <small>
                      {[song.artists.join(", "), song.album].filter(Boolean).join(" · ") || "Unknown artist"}
                    </small>
                  </li>{/each}
              </ol>
              {#if preview.songCount > preview.songs.length}<p class="muted">
                  Showing the first {preview.songs.length} of {preview.songCount}.
                </p>{/if}
            {/if}
          {/if}
        </div>
        <footer class="dialog-actions">
          <Dialog.Close type="button" class={buttonVariants({ variant: "text" })} disabled={busy}>
            Cancel
          </Dialog.Close><Button type="submit" disabled={busy || !preview?.songCount}>
            {busy && preview ? "Working…" : "Import playlist"}
          </Button>
        </footer>
      </form>
    </Dialog.Content>
  </Dialog.Portal>
</Dialog.Root>

<style>
  :global(.playlist-file-dialog) {
    --dialog-width: 36rem;
    display: flex;
    flex-direction: column;
    overflow: hidden;
  }
  .file-body {
    display: flex;
    min-height: 0;
    flex-direction: column;
  }
  .file-scroll {
    display: grid;
    grid-auto-rows: max-content;
    min-height: 0;
    gap: var(--space-4);
    overflow-y: auto;
    padding: var(--space-4);
  }
  .muted {
    margin: 0;
    color: var(--color-ink-muted);
    font-size: var(--text-sm);
  }
  .notice-error {
    margin: 0;
  }
  .name-field {
    display: grid;
    gap: var(--space-2);
    font-size: var(--text-sm);
    font-weight: 600;
  }
  .name-field input {
    width: 100%;
    min-width: 0;
    height: var(--control-md);
    border: 1px solid var(--color-edge);
    border-radius: var(--radius-md);
    background: var(--color-panel);
    color: var(--color-ink);
    padding-inline: var(--space-4);
  }
  .file-columns {
    display: grid;
    grid-template-columns: repeat(auto-fill, minmax(min(100%, 14rem), 1fr));
    gap: var(--space-3);
    min-width: 0;
    margin: 0;
    border: 0;
    padding: 0;
  }
  .file-columns legend {
    margin-bottom: var(--space-2);
    padding: 0;
    color: var(--color-ink-muted);
    font-size: var(--text-sm);
    font-weight: 600;
  }
  .file-column {
    display: grid;
    gap: var(--space-1);
    min-width: 0;
    font-size: var(--text-sm);
  }
  .file-songs {
    max-height: 16rem;
    margin: 0;
    overflow-y: auto;
    border: 1px solid var(--color-edge);
    border-radius: var(--radius-md);
    padding: 0;
    list-style: none;
  }
  .file-songs li {
    padding: var(--space-2) var(--space-3);
  }
  .file-songs li + li {
    border-top: 1px solid var(--color-edge);
  }
  .file-songs strong,
  .file-songs small {
    display: block;
    overflow-wrap: anywhere;
  }
  .file-songs strong {
    font-size: var(--text-sm);
  }
  .file-songs small {
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
  }
</style>
