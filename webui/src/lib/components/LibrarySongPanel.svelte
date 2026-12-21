<script lang="ts">
  import Fact from "$lib/components/patterns/Fact.svelte";
  import Facts from "$lib/components/patterns/Facts.svelte";
  import { countLabel } from "$lib/count-label";
  import { formatSize } from "$lib/format-size";
  import { adminUrl } from "$lib/admin-url";
  import type { ManagedDownload, ProviderDefinition } from "$lib/api";
  import { relativeTime } from "$lib/activity";
  import { formatLocalDateTime } from "$lib/dates";
  import { qualityDetails } from "$lib/downloads";
  import { formatDuration } from "$lib/playlists";
  import LibraryDownloadActions from "$lib/components/LibraryDownloadActions.svelte";
  import ProviderMark from "$lib/components/ProviderMark.svelte";
  import SidePanel from "$lib/components/patterns/SidePanel.svelte";
  import AdvancedFold from "$lib/components/patterns/AdvancedFold.svelte";
  import Notice from "$lib/components/patterns/Notice.svelte";
  import SongPlaylistMembership from "$lib/components/SongPlaylistMembership.svelte";

  let {
    open = $bindable(false),
    file,
    storage,
    provider,
    providerName,
    warning,
    lowerQuality = false,
    busy = false,
    moving = false,
    onPrevious,
    onNext,
    onkeep,
    onrelease,
    onremove,
    ondeletion,
  }: {
    open?: boolean;
    file: ManagedDownload;
    storage: "cache" | "kept";
    provider?: ProviderDefinition;
    providerName: string;
    warning?: { label: string; detail: string } | null;
    lowerQuality?: boolean;
    busy?: boolean;
    moving?: boolean;
    onPrevious?: () => void;
    onNext?: () => void;
    onkeep: () => void;
    onrelease: () => void;
    onremove: () => void;
    ondeletion: () => void;
  } = $props();

  const cached = $derived(storage === "cache");
</script>

<SidePanel
  bind:open
  title={file.title || file.fileName}
  description={`${file.artist || "Unknown artist"}${file.album ? ` · ${file.album}` : ""} · ${formatDuration(file.durationMilliseconds)}`}
  {onPrevious}
  {onNext}
>
  {#snippet artwork()}
    <span class="media-art song-art">
      <ProviderMark id={file.provider || "file"} definition={provider} label={providerName} />
      {#if file.artworkUrl}<img
          src={adminUrl(file.artworkUrl)}
          alt=""
          onerror={event => event.currentTarget.remove()}
        />{/if}
    </span>
  {/snippet}
  <div class="song-details">
    <Notice
      tone={cached && file.expiresAt ? "warn" : "info"}
      title={cached
        ? file.expiresAt
          ? `Leaves the cache ${relativeTime(file.expiresAt)}.`
          : "A temporary cached copy."
        : "Never removed by cache cleanup."}
    >
      <p>
        {cached
          ? "Keep this copy to save it permanently."
          : file.explicitlyKept
            ? "Your Keep protects this copy. Other household interests also stay protected when you stop keeping."
            : file.publicationState === "Imported"
              ? "This imported original is read-only."
              : file.referenceCount
                ? "Household interests protect this copy."
                : "This copy has no active household references."}
      </p>
    </Notice>
    {#if warning}<Notice tone="warn" title={warning.label}><p>{warning.detail}</p></Notice>{/if}
    {#if lowerQuality}<p class="lower-quality">This copy is below CD quality.</p>{/if}
    <Facts label="Song facts">
      <Fact label="Played from">
        <span class="source-name">
          <ProviderMark id={file.provider || "file"} definition={provider} label={providerName} />{providerName}
        </span>
      </Fact>
      <Fact label="Quality">{qualityDetails(file).join(" · ") || file.quality}</Fact>
      <Fact label="Size">{file.sizeFormatted}</Fact>
      <Fact label="Saved">
        <time datetime={file.lastModified} title={file.lastModified}>{relativeTime(file.lastModified)}</time>
      </Fact>
      {#if file.lastPlayedAt}<Fact label="Last played">
          <time datetime={file.lastPlayedAt}>{formatLocalDateTime(file.lastPlayedAt)}</time>
        </Fact>{/if}
    </Facts>
    <SongPlaylistMembership {file} {open} />
    <AdvancedFold placement="flush">
      <Facts class="fold-facts">
        <Fact label="Artist">{file.artist || "Unknown artist"}</Fact>
        <Fact label="Album">{file.album || "Unknown album"}</Fact>
        <Fact label="Duration">{formatDuration(file.durationMilliseconds)}</Fact>
        {#if file.externalId}<Fact label="Source ID" code>{file.externalId}</Fact>{/if}
        <Fact label="Status">
          {file.publicationState === "Imported" ? "Imported original · read-only" : file.publicationState}
        </Fact>
        <Fact label="Your Keep">{file.explicitlyKept ? "Active" : "None"}</Fact>
        <Fact label="Last accessed">
          <time datetime={file.lastAccessedAt} title={file.lastAccessedAt}>{relativeTime(file.lastAccessedAt)}</time>
        </Fact>
        {#if file.referenceCount != null}<Fact label="References">
            {countLabel(file.referenceCount, "household reference")}
          </Fact>{/if}
        <Fact label="File size">{formatSize(file.size)}</Fact>
        <Fact label="Filename" code>{file.fileName}</Fact>
        <Fact label="Path" code>{file.path}</Fact>
      </Facts>
    </AdvancedFold>
  </div>
  {#snippet footer()}
    <LibraryDownloadActions
      {file}
      {storage}
      {busy}
      {moving}
      placement="panel"
      {onkeep}
      {onrelease}
      {onremove}
      {ondeletion}
    />
  {/snippet}
</SidePanel>

<style>
  .song-art {
    position: relative;
    display: block;
    width: 100%;
    height: 100%;
    overflow: hidden;
  }
  .song-art > img {
    position: absolute;
    inset: 0;
    width: 100%;
    height: 100%;
    object-fit: cover;
  }
  .song-art :global(.provider-mark) {
    width: 100%;
    height: 100%;
  }
  .song-details {
    display: grid;
    gap: var(--space-5);
  }
  .lower-quality {
    margin: 0;
    color: var(--warning);
    font-size: var(--text-sm);
  }
  .source-name {
    display: inline-flex;
    align-items: center;
    gap: var(--space-2);
  }
  .source-name :global(.provider-mark) {
    width: var(--space-4);
    height: var(--space-4);
  }
  :global(.fold-facts) {
    margin-top: var(--space-3);
  }
</style>
