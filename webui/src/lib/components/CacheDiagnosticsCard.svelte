<script lang="ts">
  import { formatLocalDateTime } from "$lib/dates";
  import { countLabel } from "$lib/count-label";
  import { formatSize } from "$lib/format-size";
  import type { CacheDiagnostics, CacheMaintenancePreview, CacheTierUsage } from "$lib/api";
  import { humanize } from "$lib/sources";
  import { Button } from "$lib/components/ui/button";
  import AdvancedFold from "$lib/components/patterns/AdvancedFold.svelte";
  import Notice from "$lib/components/patterns/Notice.svelte";
  import PageHeader from "$lib/components/patterns/PageHeader.svelte";

  let {
    snapshot,
    preview,
    busy,
    onClean,
    onPurge,
  }: {
    snapshot: CacheDiagnostics | null;
    preview: CacheMaintenancePreview | null;
    busy: boolean;
    onClean: () => void;
    onPurge: (target: string) => void;
  } = $props();

  const totalBytes = $derived((snapshot?.memory.payloadBytes ?? 0) + (snapshot?.media.payloadBytes ?? 0));
  const reclaimableBytes = $derived(
    (preview?.metadata.reclaimableBytes ?? 0) +
      (preview?.media.reclaimableBytes ?? 0) +
      (preview?.unreferencedArtworkBytes ?? 0),
  );
  const misses = $derived((snapshot?.memory.misses ?? 0) + (snapshot?.media.misses ?? 0));
  const coalescingRatio = $derived(misses ? (snapshot?.activity.coalescedRequests ?? 0) / misses : 0);

  function bytes(value?: number | null) {
    return formatSize(value ?? 0);
  }

  function duration(seconds: number) {
    if (seconds >= 86_400) return `${Math.round(seconds / 86_400)}d`;
    if (seconds >= 3_600) return `${Math.round(seconds / 3_600)}h`;
    if (seconds >= 60) return `${Math.round(seconds / 60)}m`;
    return `${seconds}s`;
  }

  function share(used?: number | null, maximum?: number | null) {
    return maximum ? Math.min(100, ((used ?? 0) / maximum) * 100) : 0;
  }

  function hitMiss(tier?: CacheTierUsage) {
    const requests = (tier?.hits ?? 0) + (tier?.misses ?? 0);
    const hits = requests ? (tier?.hits ?? 0) / requests : 0;
    const misses = requests ? 1 - hits : 0;
    return `${(hits * 100).toFixed(0)}% / ${(misses * 100).toFixed(0)}%`;
  }
</script>

<article class="settings-card maintenance-card cache-diagnostics-card">
  <PageHeader
    level={3}
    title="Cache usage"
    description="Temporary copies of metadata, artwork and lyrics. Safe to clear at any time."
  >
    {#snippet actions()}<span class="cache-total">{bytes(totalBytes)}</span>{/snippet}
  </PageHeader>

  <dl class="cache-tier-grid">
    <div>
      <dt>Memory</dt>
      <dd>{bytes(snapshot?.memory.payloadBytes)} of {bytes(snapshot?.memory.maximumBytes)}</dd>
      <span class="cache-meter" aria-hidden="true">
        <span style={`width: ${share(snapshot?.memory.payloadBytes, snapshot?.memory.maximumBytes)}%`}></span>
      </span>
    </div>
    <div>
      <dt>Disk</dt>
      <dd>{bytes(snapshot?.media.payloadBytes)} of {bytes(snapshot?.media.maximumBytes)}</dd>
      <span class="cache-meter" aria-hidden="true">
        <span style={`width: ${share(snapshot?.media.payloadBytes, snapshot?.media.maximumBytes)}%`}></span>
      </span>
    </div>
    <div>
      <dt>Can be cleaned now</dt>
      <dd>{preview ? bytes(reclaimableBytes) : "Counting…"}</dd>
    </div>
  </dl>

  <dl class="cache-activity" aria-label="Cache activity">
    <div>
      <dt>Memory hit / miss</dt>
      <dd>{hitMiss(snapshot?.memory)}</dd>
    </div>
    <div>
      <dt>Disk hit / miss</dt>
      <dd>{hitMiss(snapshot?.media)}</dd>
    </div>
    <div>
      <dt>Shared requests</dt>
      <dd>{(coalescingRatio * 100).toFixed(0)}%</dd>
    </div>
    <div>
      <dt>Stale serves</dt>
      <dd>{snapshot?.activity.staleServes ?? 0}</dd>
    </div>
    <div>
      <dt>Downloads avoided</dt>
      <dd>{bytes(snapshot?.activity.upstreamBytesAvoided)}</dd>
    </div>
    <div>
      <dt>Evictions</dt>
      <dd>{(snapshot?.memory.evictions ?? 0) + (snapshot?.media.evictions ?? 0)}</dd>
    </div>
  </dl>

  <AdvancedFold
    label="Category budgets"
    description={`${countLabel(snapshot?.categories.length ?? 0, "category", "categories")} with their own limits`}
  >
    <div class="cache-category-list">
      {#each snapshot?.categories ?? [] as category}
        <article>
          <span>
            <strong>{humanize(category.category)}</strong>
            <small>{category.owner} · {humanize(category.storageTier)}{category.enabled ? "" : " · Disabled"}</small>
          </span>
          <span>
            <strong>{bytes(category.payloadBytes)} of {bytes(category.maximumBytes)}</strong>
            <small>
              {category.entryCount} of {countLabel(category.maximumEntries, "entry", "entries")} · fresh for {duration(
                category.freshSeconds,
              )}
            </small>
          </span>
          <Button
            variant="secondary"
            size="sm"
            disabled={busy || category.entryCount === 0}
            onclick={() => onPurge(category.category)}
          >
            Clear
          </Button>
        </article>
      {/each}
    </div>
  </AdvancedFold>

  <AdvancedFold
    label="Limits and cleanup preview"
    description="what a cleanup would remove, before anything is deleted"
  >
    {#if !preview}<p class="mb-2 text-sm text-ink-muted">Counting what a cleanup would remove…</p>{/if}
    <dl class="cache-preview-grid">
      <div>
        <dt>Artwork entry limit</dt>
        <dd>{bytes(snapshot?.artworkLimits.maximumEntryBytes)}</dd>
      </div>
      <div>
        <dt>Decoded artwork limit</dt>
        <dd>{countLabel(snapshot?.artworkLimits.maximumDecodedPixels ?? 0, "pixel")}</dd>
      </div>
      {#if preview}
        <div>
          <dt>Cleanup runs every</dt>
          <dd>{duration(preview?.media.cleanupIntervalSeconds ?? 0)}</dd>
        </div>
        <div>
          <dt>Expired</dt>
          <dd>{(preview?.metadata.expiredEntries ?? 0) + (preview?.media.expiredEntries ?? 0)}</dd>
        </div>
        <div>
          <dt>No expiry</dt>
          <dd>{(preview?.metadata.noExpiryEntries ?? 0) + (preview?.media.noExpiryEntries ?? 0)}</dd>
        </div>
        <div>
          <dt>Stale account scopes</dt>
          <dd>{preview?.metadata.staleAuthorizationScopeEntries ?? 0}</dd>
        </div>
        <div>
          <dt>Obsolete revisions</dt>
          <dd>{preview?.metadata.supersededEntries ?? 0}</dd>
        </div>
        <div>
          <dt>Orphaned or malformed</dt>
          <dd>
            {(preview?.metadata.unknownOwnerEntries ?? 0) +
              (preview?.media.orphanedMetadataFiles ?? 0) +
              (preview?.media.orphanedPayloadFiles ?? 0) +
              (preview?.media.malformedMetadataFiles ?? 0) +
              (preview?.unreferencedArtworkPayloads ?? 0)}
          </dd>
        </div>
        <div>
          <dt>Over quota</dt>
          <dd>{(preview?.metadata.overQuotaEntries ?? 0) + (preview?.media.overQuotaEntries ?? 0)}</dd>
        </div>
      {/if}
      <div>
        <dt>Extension storage</dt>
        <dd>{bytes(snapshot?.extensionStorage.payloadBytes)} of {bytes(snapshot?.extensionStorage.maximumBytes)}</dd>
      </div>
      {#if preview}
        <div>
          <dt>Last automatic cleanup</dt>
          <dd>
            {preview?.media.lastCleanupAt
              ? `${formatLocalDateTime(preview.media.lastCleanupAt, "Invalid Date")} · ${preview.media.lastCleanupDeletedEntries} removed`
              : "Not yet run"}
          </dd>
        </div>
      {/if}
    </dl>
    {#if preview?.metadata.scanLimitReached || preview?.media.scanLimitReached || preview?.artworkReferenceScanLimitReached}
      <div class="cache-scan-warning">
        <Notice tone="warn">The preview stopped at its scan limit, so another cleanup may find more to remove.</Notice>
      </div>
    {/if}
  </AdvancedFold>

  <footer class="maintenance-actions cache-actions">
    <Button variant="destructive" disabled={busy} onclick={() => onPurge("all")}>Clear all cache</Button>
    <span class="cache-actions-spacer"></span>
    <Button variant="secondary" disabled={busy} onclick={() => onPurge("metadata")}>Clear saved song details</Button>
    <Button variant="secondary" disabled={busy} onclick={() => onPurge("media")}>Clear cached audio</Button>
    <Button disabled={busy} onclick={onClean}>{busy ? "Working…" : "Free up unused space"}</Button>
  </footer>
</article>
