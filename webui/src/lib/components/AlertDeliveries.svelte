<script lang="ts">
  import StatePill from "$lib/components/patterns/StatePill.svelte";
  import { Button } from "$lib/components/ui/button";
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

  let shown = $state(8);
  const sorted = $derived(
    [...deliveries].sort((left, right) => Date.parse(right.createdAt) - Date.parse(left.createdAt)),
  );
  const failed = $derived(deliveries.filter(item => item.status === "failed").length);
  const channelName = (id: string) => channels.find(item => item.id === id)?.displayName ?? "Removed channel";
</script>

<article class="settings-card deliveries" role="region" aria-label="Recent deliveries">
  <header>
    <div>
      <h3>Recent deliveries</h3>
      <small>
        {deliveries.length
          ? `${countLabel(deliveries.length, "message")}${failed ? `, ${failed} could not be delivered` : ""}`
          : "Messages sent to your channels show here."}
      </small>
    </div>
  </header>
  {#if sorted.length}
    <table class="settings-table">
      <thead>
        <tr>
          <th>Message</th><th class="desktop-column">Channel</th><th>Status</th><th>
            <span class="sr-only">Actions</span>
          </th>
        </tr>
      </thead>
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
            <td class="desktop-column">{channelName(delivery.channelId)}</td>
            <td class="status">
              <StatePill
                tone={deliveryTone(delivery.status)}
                text={deliveryStatus(delivery)}
              />{#if delivery.status === "failed" && delivery.safeError}<small>{delivery.safeError}</small>{/if}
            </td>
            <td class="action">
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
    </table>
    {#if sorted.length > shown}<footer>
        <Button variant="text" onclick={() => (shown += 20)}>Show {Math.min(20, sorted.length - shown)} more</Button>
      </footer>{/if}
  {/if}
</article>

<style>
  .deliveries table {
    table-layout: auto;
  }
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
  .action {
    width: 1%;
    text-align: right;
    white-space: nowrap;
  }
  .phone-channel {
    display: none;
  }
  /* On a phone each delivery is a small card: what and when on top, status and Resend below. */
  @media (max-width: 650px) {
    .phone-channel {
      display: inline;
    }
    .deliveries thead {
      display: none;
    }
    .deliveries tr {
      display: grid;
      grid-template-columns: minmax(0, 1fr) auto;
      align-items: center;
      gap: var(--space-1) var(--space-3);
      padding: var(--space-3) var(--space-4);
      border-bottom: 1px solid var(--color-edge);
    }
    .deliveries tbody tr:last-child {
      border-bottom: 0;
    }
    .deliveries td {
      padding: 0;
      border: 0;
    }
    .deliveries td:first-child {
      grid-column: 1 / -1;
    }
    .deliveries .status {
      display: grid;
      gap: var(--space-1);
      justify-items: start;
    }
  }
</style>
