<script lang="ts">
  import { formatLocalDateTime } from "$lib/dates";
  import { countLabel } from "$lib/count-label";
  import { formatSize } from "$lib/format-size";
  import type { CacheDiagnostics, CacheMaintenancePreview, CacheTierUsage } from "$lib/api";
  import { humanize } from "$lib/sources";
  import { Button } from "$lib/components/ui/button";
  import AdvancedFold from "$lib/components/patterns/AdvancedFold.svelte";
  import Fact from "$lib/components/patterns/Fact.svelte";
  import Facts from "$lib/components/patterns/Facts.svelte";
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

  // At most three tiles a row, and two on a phone: a tile is at least 9rem and more than a quarter of the card.
  const tile = "max(9rem, 28%)";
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

  <Facts layout="tiles" dense {tile} class="cache-tier-grid">
    <Fact label="Memory">
      {bytes(snapshot?.memory.payloadBytes)} of {bytes(snapshot?.memory.maximumBytes)}
      <span class="cache-meter" aria-hidden="true">
        <span style={`width: ${share(snapshot?.memory.payloadBytes, snapshot?.memory.maximumBytes)}%`}></span>
      </span>
    </Fact>
    <Fact label="Disk">
      {bytes(snapshot?.media.payloadBytes)} of {bytes(snapshot?.media.maximumBytes)}
      <span class="cache-meter" aria-hidden="true">
        <span style={`width: ${share(snapshot?.media.payloadBytes, snapshot?.media.maximumBytes)}%`}></span>
      </span>
    </Fact>
    <Fact label="Can be cleaned now">{preview ? bytes(reclaimableBytes) : "Counting…"}</Fact>
  </Facts>

  <Facts layout="tiles" dense {tile} class="cache-activity" label="Cache activity">
    <Fact label="Memory hit / miss">{hitMiss(snapshot?.memory)}</Fact>
    <Fact label="Disk hit / miss">{hitMiss(snapshot?.media)}</Fact>
    <Fact label="Shared requests">{(coalescingRatio * 100).toFixed(0)}%</Fact>
    <Fact label="Stale serves">{snapshot?.activity.staleServes ?? 0}</Fact>
    <Fact label="Downloads avoided">{bytes(snapshot?.activity.upstreamBytesAvoided)}</Fact>
    <Fact label="Evictions">{(snapshot?.memory.evictions ?? 0) + (snapshot?.media.evictions ?? 0)}</Fact>
  </Facts>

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
    <Facts layout="tiles" dense {tile} class="cache-preview-grid">
      <Fact label="Artwork entry limit">{bytes(snapshot?.artworkLimits.maximumEntryBytes)}</Fact>
      <Fact label="Decoded artwork limit">
        {countLabel(snapshot?.artworkLimits.maximumDecodedPixels ?? 0, "pixel")}
      </Fact>
      {#if preview}
        <Fact label="Cleanup runs every">{duration(preview?.media.cleanupIntervalSeconds ?? 0)}</Fact>
        <Fact label="Expired">{(preview?.metadata.expiredEntries ?? 0) + (preview?.media.expiredEntries ?? 0)}</Fact>
        <Fact label="No expiry">
          {(preview?.metadata.noExpiryEntries ?? 0) + (preview?.media.noExpiryEntries ?? 0)}
        </Fact>
        <Fact label="Stale account scopes">{preview?.metadata.staleAuthorizationScopeEntries ?? 0}</Fact>
        <Fact label="Obsolete revisions">{preview?.metadata.supersededEntries ?? 0}</Fact>
        <Fact label="Orphaned or malformed">
          {(preview?.metadata.unknownOwnerEntries ?? 0) +
            (preview?.media.orphanedMetadataFiles ?? 0) +
            (preview?.media.orphanedPayloadFiles ?? 0) +
            (preview?.media.malformedMetadataFiles ?? 0) +
            (preview?.unreferencedArtworkPayloads ?? 0)}
        </Fact>
        <Fact label="Over quota">
          {(preview?.metadata.overQuotaEntries ?? 0) + (preview?.media.overQuotaEntries ?? 0)}
        </Fact>
      {/if}
      <Fact label="Extension storage">
        {bytes(snapshot?.extensionStorage.payloadBytes)} of {bytes(snapshot?.extensionStorage.maximumBytes)}
      </Fact>
      {#if preview}
        <Fact label="Last automatic cleanup">
          {preview?.media.lastCleanupAt
            ? `${formatLocalDateTime(preview.media.lastCleanupAt, "Invalid Date")} · ${preview.media.lastCleanupDeletedEntries} removed`
            : "Not yet run"}
        </Fact>
      {/if}
    </Facts>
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
    <Button variant="secondary" disabled={busy} onclick={() => onPurge("media")}>Clear artwork and lyrics</Button>
    <Button disabled={busy} onclick={onClean}>{busy ? "Working…" : "Free up unused space"}</Button>
  </footer>
</article>
