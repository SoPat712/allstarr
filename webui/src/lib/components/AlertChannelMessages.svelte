<script lang="ts">
  import SidePanel from "$lib/components/patterns/SidePanel.svelte";
  import { Checkbox } from "$lib/components/ui/checkbox";
  import { Button } from "$lib/components/ui/button";
  import SelectField from "$lib/components/SelectField.svelte";
  import type { AlertChannel, NotificationEventInfo } from "$lib/api";
  import { channelKindLabel, eventGroups } from "$lib/alerts";

  let {
    open = $bindable(false),
    channel,
    events,
    busy,
    onsave,
    ontest,
  }: {
    open?: boolean;
    channel: AlertChannel | null;
    events: NotificationEventInfo[];
    busy: boolean;
    onsave: (channel: AlertChannel, changes: { events: Record<string, boolean> }) => Promise<void>;
    ontest: (channel: AlertChannel, kind: string) => Promise<void>;
  } = $props();

  const groups = $derived(eventGroups(events));
  let example = $state("");
  $effect(() => {
    if (!groups.goodNews.some(item => item.kind === example)) example = groups.goodNews[0]?.kind ?? "";
  });
</script>

<SidePanel
  bind:open
  title={channel?.displayName ?? "Channel"}
  description={channel ? `${channelKindLabel(channel.kind)} · what this channel sends` : undefined}
  width={420}
  minimumContentWidth={560}
  wrapTitle
  browsable={false}
>
  {#if channel}
    <div class="channel-messages">
      {#each [{ title: "Problems", detail: "Sent at once, with a message when each one clears.", items: groups.problems }, { title: "Good news", detail: "Gathered into one message when several arrive within a few minutes.", items: groups.goodNews }] as group (group.title)}
        <fieldset class="event-group" disabled={busy}>
          <legend>{group.title}</legend>
          <p>{group.detail}</p>
          {#each group.items as item (item.kind)}
            <label class="event-row">
              <Checkbox
                aria-label={item.heading}
                checked={Boolean(channel.events?.[item.kind])}
                disabled={busy}
                onCheckedChange={on => onsave(channel, { events: { [item.kind]: on } })}
              /><span>{item.heading}</span>
            </label>
          {/each}
        </fieldset>
      {/each}

      {#if groups.goodNews.length}
        <section class="example" aria-label="Send an example">
          <strong>Send an example</strong>
          <small>Sends one piece of good news with made-up details.</small>
          <div class="example-row">
            <SelectField
              label="Example message"
              value={example}
              options={groups.goodNews.map(item => ({ value: item.kind, label: item.heading }))}
              onchange={value => (example = value)}
              disabled={busy || !channel.enabled}
            />
            <Button
              variant="outline"
              disabled={busy || !channel.enabled || !example}
              onclick={() => ontest(channel, example)}
            >
              Send example
            </Button>
          </div>
          {#if !channel.enabled}<small>Turn the channel on to send an example.</small>{/if}
        </section>
      {/if}
    </div>
  {/if}
</SidePanel>

<style>
  .channel-messages {
    display: grid;
    gap: var(--space-5);
  }
  .event-group {
    display: grid;
    gap: 0;
    min-width: 0;
    margin: 0;
    padding: 0;
    border: 0;
  }
  .event-group legend {
    padding: 0;
    color: var(--color-ink);
    font-size: var(--text-sm);
    font-weight: 600;
  }
  .event-group p,
  .example small {
    margin: var(--space-1) 0 var(--space-2);
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
    line-height: 1.45;
  }
  .event-row {
    display: flex;
    align-items: center;
    gap: var(--space-3);
    min-height: 44px;
    border-top: 1px solid var(--color-edge);
    font-size: var(--text-sm);
    cursor: pointer;
  }
  .example {
    display: grid;
    gap: var(--space-2);
    border-top: 1px solid var(--color-edge);
    padding-top: var(--space-4);
  }
  .example strong {
    font-size: var(--text-sm);
    font-weight: 600;
  }
  .example-row {
    display: grid;
    grid-template-columns: minmax(0, 1fr) auto;
    gap: var(--space-2);
    align-items: center;
  }
  @media (max-width: 420px) {
    .example-row {
      grid-template-columns: minmax(0, 1fr);
    }
  }
</style>
