<script lang="ts">
  import StatePill from "$lib/components/patterns/StatePill.svelte";
  import { Button } from "$lib/components/ui/button";
  import DataTable, { type DataColumn } from "$lib/components/patterns/DataTable.svelte";
  import PageHeader from "$lib/components/patterns/PageHeader.svelte";
  import { countLabel } from "$lib/count-label";
  import type { AlertChannel, AlertDelivery, NotificationEventInfo } from "$lib/api";
  import { alertDate, deliveryStatus, deliverySubject, deliveryTone } from "$lib/alerts";

  let {
    deliveries,
    channels,
    events,
    busy,
    onresend,
  }: {
    deliveries: AlertDelivery[];
    channels: AlertChannel[];
    events: NotificationEventInfo[];
    busy: boolean;
    onresend: (delivery: AlertDelivery) => void | Promise<void>;
  } = $props();

  const columns: DataColumn[] = [
    { key: "message", label: "Message" },
    { key: "channel", label: "Channel", wide: true },
    { key: "status", label: "Status" },
    { key: "actions", label: "", srLabel: "Actions", align: "end", width: "1%" },
  ];
  let shown = $state(8);
  const sorted = $derived(
    [...deliveries].sort((left, right) => Date.parse(right.createdAt) - Date.parse(left.createdAt)),
  );
  const failed = $derived(deliveries.filter(item => item.status === "failed").length);
  const channelName = (id: string) => channels.find(item => item.id === id)?.displayName ?? "Removed channel";
</script>

<article class="settings-card deliveries" role="region" aria-label="Recent deliveries">
  <PageHeader
    level={3}
    title="Recent deliveries"
    description={deliveries.length
      ? `${countLabel(deliveries.length, "message")}${failed ? `, ${failed} could not be delivered` : ""}`
      : "Messages sent to your channels show here."}
  />
  {#if sorted.length}
    <DataTable label="Recent deliveries" {columns}>
      <tbody>
        {#each sorted.slice(0, shown) as delivery (delivery.id)}
          <tr>
            <td>
              <span class="subject">{deliverySubject(delivery, events)}</span><small>
                {alertDate(delivery.createdAt)}{#if (delivery.items ?? 0) > 1}
                  · {countLabel(delivery.items ?? 0, "piece")} of news{/if}<span class="phone-channel">
                  · {channelName(delivery.channelId)}
                </span>
              </small>
            </td>
            <td class="wide">{channelName(delivery.channelId)}</td>
            <td class="status">
              <StatePill
                tone={deliveryTone(delivery.status)}
                text={deliveryStatus(delivery)}
              />{#if delivery.status === "failed" && delivery.safeError}<small>{delivery.safeError}</small>{/if}
            </td>
            <td class="end">
              {#if delivery.canResend}<Button
                  variant="outline"
                  size="sm"
                  disabled={busy}
                  aria-label={`Send again: ${deliverySubject(delivery, events)} to ${channelName(delivery.channelId)}`}
                  onclick={() => onresend(delivery)}
                >
                  Send again
                </Button>{/if}
            </td>
          </tr>
        {/each}
      </tbody>
    </DataTable>
    {#if sorted.length > shown}<footer>
        <Button variant="text" onclick={() => (shown += 20)}>Show {Math.min(20, sorted.length - shown)} more</Button>
      </footer>{/if}
  {/if}
</article>

<style>
  .subject {
    display: block;
    font-weight: 500;
    overflow-wrap: anywhere;
  }
  .deliveries td small {
    white-space: normal;
  }
  .deliveries td :global(.state-pill) {
    white-space: normal;
  }
  .phone-channel {
    display: none;
  }
  @media (max-width: 650px) {
    .phone-channel {
      display: inline;
    }
  }
</style>
