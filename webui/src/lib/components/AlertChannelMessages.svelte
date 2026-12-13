<script lang="ts">
  import SidePanel from "$lib/components/patterns/SidePanel.svelte";
  import { Checkbox } from "$lib/components/ui/checkbox";
  import { Switch } from "$lib/components/ui/switch";
  import { Button } from "$lib/components/ui/button";
  import SelectField from "$lib/components/SelectField.svelte";
  import type { AlertChannel, AlertQuietHours, NotificationEventInfo } from "$lib/api";
  import { channelKindLabel, defaultQuietHours, eventGroups, quietHoursProblem } from "$lib/alerts";

  let { open = $bindable(false), channel, events, busy, onsave, ontest }: {
    open?: boolean;
    channel: AlertChannel | null;
    events: NotificationEventInfo[];
    busy: boolean;
    onsave: (channel: AlertChannel, changes: { events?: Record<string, boolean>; quietHours?: AlertQuietHours }) => Promise<void>;
    ontest: (channel: AlertChannel, kind: string) => Promise<void>;
  } = $props();

  const groups = $derived(eventGroups(events));
  let quiet = $state<AlertQuietHours>(defaultQuietHours()), quietFor = "", example = $state("");
  // The draft follows the saved quiet hours whenever another channel opens or a save comes back.
  $effect(() => {
    const key = channel ? `${channel.id}:${channel.revision}` : "";
    if (key === quietFor) return;
    quietFor = key;
    quiet = channel?.quietHours ? { ...channel.quietHours } : defaultQuietHours();
  });
  $effect(() => { if (!groups.goodNews.some(item => item.kind === example)) example = groups.goodNews[0]?.kind ?? ""; });
  const problem = $derived(quietHoursProblem(quiet));
  const zones = (() => { try { return Intl.supportedValuesOf("timeZone"); } catch { return []; } })();

  function saveQuiet(enabled = quiet.enabled) {
    if (!channel || busy) return;
    const next = { ...quiet, enabled, timeZoneId: quiet.timeZoneId.trim() };
    if (quietHoursProblem(next)) { quiet = next; return; }
    const saved = channel.quietHours;
    if (saved && saved.enabled === next.enabled && saved.start === next.start && saved.end === next.end && saved.timeZoneId === next.timeZoneId) return;
    if (!saved && !next.enabled) return;
    quiet = next;
    void onsave(channel, { quietHours: next });
  }
</script>

<SidePanel bind:open title={channel?.displayName ?? "Channel"} description={channel ? `${channelKindLabel(channel.kind)} · what this channel sends` : undefined} width={420} minimumContentWidth={560} wrapTitle browsable={false}>
  {#if channel}
    <div class="channel-messages">
      {#each [{ title: "Problems", detail: "Sent at once, also during quiet hours, with a message when each one clears.", items: groups.problems }, { title: "Good news", detail: "Held during quiet hours and gathered into one message when several arrive together.", items: groups.goodNews }] as group (group.title)}
        <fieldset class="event-group" disabled={busy}>
          <legend>{group.title}</legend>
          <p>{group.detail}</p>
          {#each group.items as item (item.kind)}
            <label class="event-row"><Checkbox aria-label={item.heading} checked={Boolean(channel.events?.[item.kind])} disabled={busy} onCheckedChange={on => onsave(channel, { events: { [item.kind]: on } })} /><span>{item.heading}</span></label>
          {/each}
        </fieldset>
      {/each}

      <section class="quiet" aria-label="Quiet hours">
        <label class="quiet-switch"><span><strong>Quiet hours</strong><small>Good news waits until they end. Problems still arrive at once.</small></span><Switch aria-label="Quiet hours" checked={quiet.enabled} disabled={busy || Boolean(quiet.enabled ? false : problem)} onchange={event => saveQuiet(event.currentTarget.checked)} /></label>
        <form class="quiet-fields" aria-label="Quiet hours times" onsubmit={event => event.preventDefault()} onchange={() => saveQuiet()}>
          <label><span>From</span><input type="time" aria-label="Quiet from" required bind:value={quiet.start} disabled={busy} /></label>
          <label><span>Until</span><input type="time" aria-label="Quiet until" required bind:value={quiet.end} disabled={busy} /></label>
          <label class="zone"><span>Time zone</span><input aria-label="Time zone" list="alert-time-zones" required maxlength="100" spellcheck="false" autocomplete="off" bind:value={quiet.timeZoneId} disabled={busy} /></label>
          <datalist id="alert-time-zones">{#each zones as zone (zone)}<option value={zone}></option>{/each}</datalist>
        </form>
        {#if problem}<p class="notice-error" role="alert">{problem}</p>{/if}
      </section>

      {#if groups.goodNews.length}
        <section class="example" aria-label="Send an example">
          <strong>Send an example</strong>
          <small>Sends one piece of good news with made-up details, worded as it is now.</small>
          <div class="example-row">
            <SelectField label="Example message" value={example} options={groups.goodNews.map(item => ({ value: item.kind, label: item.heading }))} onchange={value => example = value} disabled={busy || !channel.enabled} />
            <Button variant="outline" disabled={busy || !channel.enabled || !example} onclick={() => ontest(channel, example)}>Send example</Button>
          </div>
          {#if !channel.enabled}<small>Turn the channel on to send an example.</small>{/if}
        </section>
      {/if}
    </div>
  {/if}
</SidePanel>

<style>
  .channel-messages { display: grid; gap: var(--space-5); }
  .event-group { display: grid; gap: 0; min-width: 0; margin: 0; padding: 0; border: 0; }
  .event-group legend { padding: 0; color: var(--color-ink); font-size: var(--text-sm); font-weight: 600; }
  .event-group p, .quiet small, .example small { margin: var(--space-1) 0 var(--space-2); color: var(--color-ink-muted); font-size: var(--text-xs); line-height: 1.45; }
  .event-row { display: flex; align-items: center; gap: var(--space-3); min-height: 44px; border-top: 1px solid var(--color-edge); font-size: var(--text-sm); cursor: pointer; }
  .quiet, .example { display: grid; gap: var(--space-2); border-top: 1px solid var(--color-edge); padding-top: var(--space-4); }
  .quiet-switch { display: flex; align-items: center; justify-content: space-between; gap: var(--space-3); }
  .quiet-switch > span { display: grid; min-width: 0; }
  .quiet-switch strong, .example strong { font-size: var(--text-sm); font-weight: 600; }
  .quiet-fields { display: grid; grid-template-columns: repeat(2, minmax(0, 1fr)); gap: var(--space-3); }
  .quiet-fields label { display: grid; gap: var(--space-1); min-width: 0; color: var(--color-ink-muted); font-size: var(--text-xs); font-weight: 500; }
  .quiet-fields .zone { grid-column: 1 / -1; }
  .quiet-fields input { width: 100%; min-width: 0; min-height: var(--control-md); border: 1px solid var(--color-edge); border-radius: var(--radius-md); padding: 0 var(--space-3); background: var(--color-panel-raised); color: var(--color-ink); font-size: var(--text-sm); }
  .quiet-fields input:focus-visible { border-color: var(--color-signal); outline: 1px solid var(--color-signal); }
  .example-row { display: grid; grid-template-columns: minmax(0, 1fr) auto; gap: var(--space-2); align-items: center; }
  .notice-error { margin: 0; }
  @media (max-width: 420px) { .example-row { grid-template-columns: minmax(0, 1fr); } }
</style>
