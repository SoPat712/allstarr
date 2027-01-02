<script lang="ts">
  import AdvancedFold from "$lib/components/patterns/AdvancedFold.svelte";
  import { countLabel } from "$lib/count-label";
  import { onMount } from "svelte";
  import { Bell, CircleCheck } from "@lucide/svelte";
  import { Switch } from "$lib/components/ui/switch";
  import { Input, Textarea } from "$lib/components/ui/input";
  import AppDialog from "$lib/components/patterns/AppDialog.svelte";
  import Field from "$lib/components/patterns/Field.svelte";
  import Notice from "$lib/components/patterns/Notice.svelte";
  import OverflowMenu from "$lib/components/patterns/OverflowMenu.svelte";
  import PageHeader from "$lib/components/patterns/PageHeader.svelte";
  import PageStatus from "$lib/components/patterns/PageStatus.svelte";
  import GroupedRow from "$lib/components/patterns/GroupedRow.svelte";
  import ItemRow from "$lib/components/patterns/ItemRow.svelte";
  import EmptyState from "$lib/components/patterns/EmptyState.svelte";
  import ErrorState from "$lib/components/patterns/ErrorState.svelte";
  import RowsSkeleton from "$lib/components/patterns/RowsSkeleton.svelte";
  import AlertChannelMessages from "$lib/components/AlertChannelMessages.svelte";
  import AlertDeliveries from "$lib/components/AlertDeliveries.svelte";
  import {
    problemAlerts,
    type AlertSettings,
    type AlertChannel,
    type AlertChannelKind,
    type AlertDelivery,
    type AlertIncident,
    type NotificationSettings,
  } from "$lib/api";
  import {
    alertDate,
    alertDeliveryLabel,
    addressLabel,
    channelKindLabel,
    channelKinds,
    destinationHost,
    destinationInput,
    eventSummary,
    hasCredentials,
    parsePermittedHosts,
    thresholdDraft,
    thresholdsFromDraft,
    type AlertThresholdDraft,
  } from "$lib/alerts";
  import { createRefreshScheduler, liveUpdates } from "$lib/live-updates.svelte";
  import { toast } from "$lib/toasts";
  import { Button } from "$lib/components/ui/button";
  import RefreshButton from "$lib/components/RefreshButton.svelte";
  import SelectField from "$lib/components/SelectField.svelte";

  let { administrator }: { administrator: boolean } = $props();
  const uid = $props.id();
  const editorFormId = `alert-channel-${uid}`;
  let data = $state<AlertSettings | null>(null),
    incidents = $state<AlertIncident[]>([]),
    notifications = $state<NotificationSettings | null>(null);
  let error = $state(""),
    action = $state(""),
    changed = $state(false),
    revision = $state(0);
  let draft = $state<AlertThresholdDraft>({
    warningGiB: 5,
    warningPercent: 5,
    criticalGiB: 1,
    criticalPercent: 1,
    hysteresisGiB: 1,
    hysteresisPercent: 1,
    cooldownMinutes: 30,
  });
  let thresholdSaved = $state(""),
    hosts = $state(""),
    hostsSaved = $state("");
  let open = $state(false),
    editing = $state<AlertChannel | null>(null),
    household = $state(false);
  let name = $state(""),
    kind = $state<AlertChannelKind>("ntfy"),
    enabled = $state(true),
    destination = $state(""),
    token = $state(""),
    chatId = $state(""),
    editorError = $state("");
  let messagesOpen = $state(false),
    messagesId = $state("");
  let hostHints = $state<Record<string, { host: string; revision: number }>>({});
  let loading: Promise<void> | null = null;
  let disposed = false;
  const thresholdFields: { key: keyof AlertThresholdDraft; label: string; max: number; step: string }[] = [
    { key: "warningGiB", label: "Warning free space (GB)", max: 1048576, step: "any" },
    { key: "warningPercent", label: "Warning free space (%)", max: 99, step: "any" },
    { key: "criticalGiB", label: "Critical free space (GB)", max: 1048576, step: "any" },
    { key: "criticalPercent", label: "Critical free space (%)", max: 99, step: "any" },
    { key: "hysteresisGiB", label: "Recovery margin (GB)", max: 1048576, step: "any" },
    { key: "hysteresisPercent", label: "Recovery margin (%)", max: 50, step: "any" },
    { key: "cooldownMinutes", label: "Repeat alert interval (minutes)", max: 1440, step: "1" },
  ];
  const thresholdDirty = $derived(Boolean(thresholdSaved && JSON.stringify(draft) !== thresholdSaved));
  const hostsDirty = $derived(hosts !== hostsSaved);
  const thresholds = $derived(thresholdsFromDraft(draft));
  const permittedHosts = $derived(parsePermittedHosts(hosts));
  const openIncidents = $derived(incidents.filter(incident => incident.state === "open"));
  const aboutSource = (kind: string) => kind.includes("source") || kind === "provider-login";
  const incidentGroups = $derived.by(() => {
    const groups = new Map<string, AlertIncident[]>();
    for (const incident of openIncidents) {
      const key = `${incident.kind}:${incident.message}`;
      groups.set(key, [...(groups.get(key) ?? []), incident]);
    }
    return [...groups.values()];
  });
  const events = $derived(notifications?.events ?? []);
  const destinationResult = $derived(destinationInput(kind, { destination, token, chatId }, editing));
  const entered = $derived(Boolean(destination.trim() || token.trim() || chatId.trim()));
  const keepsSaved = $derived(
    Boolean(
      editing?.hasDestination && (editing.kind === kind || (!hasCredentials(editing.kind) && !hasCredentials(kind))),
    ),
  );
  const validName = $derived(Boolean(name.trim() && name.trim().length <= 80 && !/[\x00-\x1f\x7f]/.test(name)));
  const validChannel = $derived(validName && Boolean(destinationResult.input));
  const messagesChannel = $derived(data?.channels.find(channel => channel.id === messagesId) ?? null);
  const message = (cause: unknown, fallback: string) => (cause instanceof Error ? cause.message : fallback);
  const savedHost = (channel: AlertChannel) =>
    hostHints[channel.id]?.revision === channel.revision ? hostHints[channel.id].host : "";
  const lastDelivery = (id: string) =>
    data?.deliveries
      .filter(delivery => delivery.channelId === id)
      .sort((left, right) => Date.parse(right.createdAt) - Date.parse(left.createdAt))[0];
  const channelSummary = (channel: AlertChannel) => (channel.events ? eventSummary(channel.events, events) : "");
  const base = (channel: AlertChannel) => ({
    displayName: channel.displayName,
    kind: channel.kind,
    enabled: channel.enabled,
    household: channel.household,
    expectedRevision: channel.revision,
  });

  function apply(next: AlertSettings, reset = "", ownWrite = false) {
    const keepThresholds = thresholdDirty,
      keepHosts = hostsDirty;
    if (next.thresholds && (!keepThresholds || reset === "all" || reset === "thresholds")) {
      draft = thresholdDraft(next.thresholds);
      thresholdSaved = JSON.stringify(draft);
    }
    if (!keepHosts || reset === "all" || reset === "hosts") {
      hosts = (next.permittedDestinations ?? []).join("\n");
      hostsSaved = hosts;
    }
    if (ownWrite || reset === "all" || (!keepThresholds && !keepHosts)) {
      revision = next.revision;
      changed = false;
    } else if (next.revision !== revision) changed = true;
    data = next;
  }
  async function load(reset = false) {
    if (loading) return loading;
    loading = (async () => {
      try {
        // The event list is an extra: without it the channels still work.
        const [settings, current, listed] = await Promise.all([
          problemAlerts.read(),
          problemAlerts.incidents(),
          problemAlerts.notifications().catch(() => null),
        ]);
        if (disposed) return;
        apply(settings, reset ? "all" : "");
        incidents = current;
        error = "";
        if (listed?.events) notifications = listed;
      } catch (cause) {
        if (!disposed) error = message(cause, "Alerts could not be loaded. Refresh to retry.");
      } finally {
        loading = null;
      }
    })();
    return loading;
  }
  const scheduler = createRefreshScheduler(async () => {
    if (!action) await load();
  });
  function clearSecrets() {
    destination = "";
    token = "";
    chatId = "";
  }
  function edit(channel: AlertChannel | null, forHousehold: boolean) {
    editing = channel;
    household = forHousehold;
    name = channel?.displayName ?? "";
    kind = channel?.kind ?? "ntfy";
    enabled = channel?.enabled ?? true;
    clearSecrets();
    editorError = "";
    open = true;
  }
  function remember(channel: AlertChannel, host: string) {
    if (host) hostHints = { ...hostHints, [channel.id]: { host, revision: channel.revision } };
  }
  async function saveChannel() {
    if (action || !validChannel || !destinationResult.input) return;
    const previous = editing,
      reversible = Boolean(editing && !entered && kind === editing.kind);
    const replacement = destinationResult.input;
    action = "channel";
    editorError = "";
    try {
      await loading;
      const host = replacement.destination
        ? destinationHost(replacement.destination)
        : kind === "telegram" && replacement.token
          ? "api.telegram.org"
          : editing && !entered
            ? savedHost(editing)
            : "";
      const channel = await problemAlerts.saveChannel(editing?.id ?? null, {
        displayName: name.trim(),
        kind,
        enabled,
        household,
        expectedRevision: editing?.revision ?? 0,
        ...replacement,
      });
      remember(channel, host);
      clearSecrets();
      open = false;
      toast.saved(
        `alerts:${channel.id}`,
        "Alert channel saved.",
        reversible && previous
          ? {
              label: "Undo",
              run: async () => {
                if (action) return;
                const current = data?.channels.find(item => item.id === channel.id);
                if (!current) return;
                action = current.id;
                try {
                  await problemAlerts.saveChannel(current.id, {
                    displayName: previous.displayName,
                    kind: previous.kind,
                    enabled: previous.enabled,
                    household: previous.household,
                    expectedRevision: current.revision,
                  });
                  await load();
                } catch (cause) {
                  toast.error(message(cause, "The channel change could not be undone. Try again."));
                } finally {
                  action = "";
                }
              },
            }
          : undefined,
      );
      await load();
    } catch (cause) {
      editorError = message(cause, "The channel could not be saved. Reload alerts and retry.");
    } finally {
      action = "";
    }
  }
  function replaceChannel(saved: AlertChannel, previous: AlertChannel) {
    remember(saved, savedHost(previous));
    if (data) data = { ...data, channels: data.channels.map(item => (item.id === saved.id ? saved : item)) };
  }
  async function toggle(channel: AlertChannel, value: boolean, undo = true) {
    if (action || value === channel.enabled) return;
    action = channel.id;
    try {
      await loading;
      const saved = await problemAlerts.saveChannel(channel.id, { ...base(channel), enabled: value });
      replaceChannel(saved, channel);
      toast.saved(
        `alerts:${saved.id}`,
        `Alert channel turned ${saved.enabled ? "on" : "off"}.`,
        undo
          ? {
              label: "Undo",
              run: async () => {
                const current = data?.channels.find(item => item.id === saved.id);
                if (current) await toggle(current, channel.enabled, false);
              },
            }
          : undefined,
      );
    } catch (cause) {
      if (data)
        data = { ...data, channels: data.channels.map(item => (item.id === channel.id ? { ...channel } : item)) };
      toast.error(message(cause, "The channel could not be changed. Refresh alerts and retry."));
    } finally {
      action = "";
    }
  }
  // Event choices save as they change; Undo puts back exactly what changed.
  async function saveMessages(channel: AlertChannel, changes: { events: Record<string, boolean> }, undo = true) {
    if (action) return;
    action = channel.id;
    try {
      await loading;
      const saved = await problemAlerts.saveChannel(channel.id, { ...base(channel), ...changes });
      replaceChannel(saved, channel);
      const changedEvent = Object.keys(changes.events)[0] ?? "";
      const heading = events.find(item => item.kind === changedEvent)?.heading ?? "";
      const text = `${channel.displayName} ${changes.events[changedEvent] ? "now sends" : "no longer sends"} “${heading}”.`;
      const restore = {
        events: Object.fromEntries(Object.keys(changes.events).map(key => [key, Boolean(channel.events?.[key])])),
      };
      toast.saved(
        `alerts:${saved.id}`,
        text,
        undo
          ? {
              label: "Undo",
              run: async () => {
                const current = data?.channels.find(item => item.id === saved.id);
                if (current) await saveMessages(current, restore, false);
              },
            }
          : undefined,
      );
    } catch (cause) {
      toast.error(message(cause, "The channel could not be changed. Refresh alerts and retry."));
    } finally {
      action = "";
    }
  }
  async function testChannel(channel: AlertChannel, example?: string) {
    if (action || !channel.enabled) return;
    action = channel.id;
    try {
      await loading;
      await problemAlerts.test(channel.id, example);
      toast.info(
        example
          ? "Example queued. Check Recent deliveries for the result."
          : "Test notification queued. Check Recent deliveries for the result.",
      );
      await load();
    } catch (cause) {
      toast.error(message(cause, "The test could not be queued. Try again."));
    } finally {
      action = "";
    }
  }
  async function resend(delivery: AlertDelivery) {
    if (action) return;
    action = delivery.id;
    try {
      await loading;
      apply(await problemAlerts.resend(delivery.id));
      toast.info("Sending again. Recent deliveries shows the result.");
    } catch (cause) {
      toast.error(message(cause, "The message could not be sent again. Refresh alerts and retry."));
    } finally {
      action = "";
    }
  }
  async function saveConfiguration(section: "thresholds" | "hosts", undo = true) {
    if (action || changed || !administrator || (section === "thresholds" ? !thresholds : !permittedHosts)) return;
    const previous = section === "thresholds" ? thresholdSaved : hostsSaved;
    action = section;
    error = "";
    try {
      await loading;
      const next =
        section === "thresholds"
          ? await problemAlerts.thresholds(thresholds!, revision)
          : await problemAlerts.destinations(permittedHosts!, revision);
      apply(next, section, true);
      toast.saved(
        `alerts:${section}`,
        section === "thresholds" ? "Disk alert thresholds saved." : "Allowed destination hosts saved.",
        undo
          ? {
              label: "Undo",
              run: async () => {
                if (section === "thresholds") draft = JSON.parse(previous);
                else hosts = previous;
                await saveConfiguration(section, false);
              },
            }
          : undefined,
      );
    } catch (cause) {
      error = message(cause, "Alert settings could not be saved. Reload alerts and retry.");
    } finally {
      action = "";
    }
  }
  onMount(() => {
    void load();
    const unsubscribe = liveUpdates.subscribe(scheduler.schedule);
    return () => {
      disposed = true;
      unsubscribe();
      scheduler.cancel();
      clearSecrets();
    };
  });
</script>

<div class="alerts-settings">
  <PageStatus
    items={[
      { label: countLabel(openIncidents.length, "open problem"), tone: openIncidents.length ? "warn" : "good" },
      { label: data?.channels.length ? countLabel(data.channels.length, "alert channel") : "No alert channels yet" },
    ]}
  />
  {#if error}<ErrorState
      title="Alerts could not be loaded"
      detail={error}
      {administrator}
      onretry={() => load()}
    />{/if}
  {#if !data && !error}<RowsSkeleton count={3} />{/if}
  <section class="settings-stack" aria-label="Open problems">
    <PageHeader level={3} title="Open problems">
      {#snippet actions()}<RefreshButton
          label="Refresh alerts"
          disabled={Boolean(action)}
          onrefresh={() => load()}
        />{/snippet}
    </PageHeader>
    {#if data && !openIncidents.length}<section class="settings-card">
        <EmptyState
          title="No open problems"
          description="Allstarr will show problems here when something needs attention."
        >
          {#snippet icon()}<CircleCheck size={24} />{/snippet}
        </EmptyState>
      </section>{/if}
    {#each incidentGroups as group (group[0].id)}
      <GroupedRow
        count={group.length}
        summary={aboutSource(group[0].kind)
          ? group.length === 1
            ? "source needs a look"
            : "sources need a look"
          : group.length === 1
            ? "open problem"
            : "open problems"}
        reason={group[0].message}
      >
        {#snippet action()}<Button
            variant="outline"
            size="sm"
            href={aboutSource(group[0].kind)
              ? "#/sources"
              : group[0].kind === "disk-space"
                ? "#/settings/storage"
                : "#/settings/health"}
          >
            {aboutSource(group[0].kind)
              ? "Review sources"
              : group[0].kind === "disk-space"
                ? "Review storage"
                : "Review health"}
          </Button>{/snippet}
        {#snippet members()}{#each group as incident (incident.id)}<ItemRow
              title={incident.resource || incident.message}
              subtitle={`${incident.action} · Started ${alertDate(incident.openedAt)}`}
            />{/each}{/snippet}
      </GroupedRow>
    {/each}
  </section>
  {#if data}
    <div class="channel-grid">
      {#each administrator ? [false, true] : [false] as forHousehold}
        {@const channels = data.channels.filter(channel => channel.household === forHousehold)}
        <article
          class="settings-card"
          class:channel-empty={!channels.length}
          role="region"
          aria-label={forHousehold ? "Household alerts" : "Your alert channels"}
        >
          {#if channels.length}
            <PageHeader level={3} title={forHousehold ? "Household alerts" : "Your alert channels"}>
              {#snippet actions()}<Button
                  variant="text"
                  disabled={Boolean(action)}
                  onclick={() => edit(null, forHousehold)}
                >
                  {forHousehold ? "Add household channel" : "Add personal channel"}
                </Button>{/snippet}
            </PageHeader>
            {#each channels as channel (channel.id)}
              {@const delivery = lastDelivery(channel.id)}
              {@const summary = channelSummary(channel)}
              <div class="channel-row">
                <div>
                  <strong>{channel.displayName}</strong>
                  <small>
                    {channelKindLabel(channel.kind)} · {channel.hasDestination
                      ? `Saved${savedHost(channel) ? ` · ${savedHost(channel)}` : ""}`
                      : "No destination saved"}
                  </small>{#if summary}<small>{summary}</small>{/if}<small>
                    Last delivery: {alertDeliveryLabel(delivery)}{delivery ? ` · ${alertDate(delivery.createdAt)}` : ""}
                  </small>{#if delivery?.safeError}<small>
                      {delivery.safeError}
                    </small>{/if}{#if delivery?.status === "retrying" && delivery.nextAttemptAt}<small>
                      Next attempt: {alertDate(delivery.nextAttemptAt)}
                    </small>{/if}
                </div>
                <div class="channel-actions">
                  <Switch
                    aria-label={`Enable ${channel.displayName}`}
                    checked={channel.enabled}
                    disabled={Boolean(action)}
                    onchange={event => toggle(channel, event.currentTarget.checked)}
                  />{#if events.length}<Button
                      variant="outline"
                      size="sm"
                      disabled={Boolean(action)}
                      aria-label={`Events for ${channel.displayName}`}
                      onclick={() => {
                        messagesId = channel.id;
                        messagesOpen = true;
                      }}
                    >
                      Events
                    </Button>{/if}<Button
                    variant="outline"
                    size="sm"
                    disabled={Boolean(action)}
                    aria-label={`Edit ${channel.displayName}`}
                    onclick={() => edit(channel, forHousehold)}
                  >
                    Edit
                  </Button>
                  <OverflowMenu
                    name={channel.displayName}
                    items={[
                      {
                        label: `Send test to ${channel.displayName}`,
                        disabled: Boolean(action) || !channel.enabled,
                        onSelect: () => testChannel(channel),
                      },
                    ]}
                  />
                </div>
              </div>
            {/each}
          {:else}
            <EmptyState
              title={forHousehold ? "Household alerts" : "Your alert channels"}
              description={forHousehold
                ? "Disk space, health checks and household news. Nothing set up yet."
                : "When your own source connections need attention, and news about your music. Nothing set up yet."}
            >
              {#snippet icon()}<Bell size={24} />{/snippet}
              {#snippet action()}<Button
                  variant={forHousehold ? "outline" : "default"}
                  disabled={Boolean(action)}
                  onclick={() => edit(null, forHousehold)}
                >
                  {forHousehold ? "Add household channel" : "Add personal channel"}
                </Button>{/snippet}
            </EmptyState>
          {/if}
        </article>
      {/each}
    </div>
    {#if data.deliveries.length}<AlertDeliveries
        deliveries={data.deliveries}
        channels={data.channels}
        {events}
        busy={Boolean(action)}
        onresend={resend}
      />{/if}
    {#if administrator && data.thresholds}
      {#if changed}<ErrorState
          {administrator}
          title="Alert settings changed elsewhere"
          detail="Your edits are kept. Reload the saved values before changing them."
          onretry={() => load(true)}
        />{/if}
      <article class="settings-card" role="region" aria-label="Disk alert thresholds">
        <PageHeader level={3} title="Low disk space" />
        <form
          aria-label="Disk alert thresholds"
          onsubmit={event => event.preventDefault()}
          onchange={event => {
            if (event.currentTarget.checkValidity() && thresholdDirty) void saveConfiguration("thresholds");
          }}
        >
          <fieldset class="settings-fields" disabled={Boolean(action)}>
            {#each thresholdFields.filter(field => field.key === "warningGiB" || field.key === "criticalGiB") as field}<label
                class="setting-field settings-row"
              >
                <div>
                  <strong>{field.label}</strong>
                  <small>
                    {field.key === "warningGiB"
                      ? "Warn below this much free space."
                      : "Must be no higher than the warning."}
                  </small>
                </div>
                <Input
                  type="number"
                  aria-label={field.label}
                  required
                  min="0"
                  max={field.max}
                  step={field.step}
                  bind:value={draft[field.key]}
                />
              </label>{/each}
            <AdvancedFold description="percentages, recovery margin and repeat alerts">
              {#each thresholdFields.filter(field => field.key !== "warningGiB" && field.key !== "criticalGiB") as field}<label
                  class="setting-field settings-row"
                >
                  <div><strong>{field.label}</strong></div>
                  <Input
                    type="number"
                    aria-label={field.label}
                    required
                    min={field.key === "cooldownMinutes" ? 1 : 0}
                    max={field.max}
                    step={field.step}
                    bind:value={draft[field.key]}
                  />
                </label>{/each}
            </AdvancedFold>
            {#if !thresholds}<div class="card-notice">
                <Notice tone="error" urgent>
                  Check the limits and recovery margins. Warning limits must be at least the critical limits.
                </Notice>
              </div>{/if}
          </fieldset>
        </form>
        <AdvancedFold description="hosts listeners may send alerts and plays to">
          <form
            class="settings-card"
            aria-label="Allowed destination hosts"
            onsubmit={event => event.preventDefault()}
            onchange={() => {
              if (hostsDirty) void saveConfiguration("hosts");
            }}
          >
            <label class="settings-row">
              <div>
                <strong>Allowed hosts</strong>
                <small>
                  One host per line, with an optional port. Listeners can only send alerts to these, and plays to a
                  scrobbling server on your home network. Administrators can use any host.
                </small>
              </div>
              <Textarea
                aria-label="Allowed hosts"
                rows={4}
                bind:value={hosts}
                spellcheck="false"
                disabled={Boolean(action)}
              />
            </label>{#if !permittedHosts}<div class="card-notice">
                <Notice tone="error" urgent>
                  Enter host names with optional ports, without a scheme, path or username.
                </Notice>
              </div>{/if}
          </form>
        </AdvancedFold>
      </article>
    {/if}
  {/if}
</div>

<AlertChannelMessages
  bind:open={messagesOpen}
  channel={messagesChannel}
  {events}
  busy={Boolean(action)}
  onsave={(channel, changes) => saveMessages(channel, changes)}
  ontest={(channel, example) => testChannel(channel, example)}
/>

<AppDialog
  bind:open
  title={editing ? "Edit alert channel" : "Add an alert channel"}
  description="Get a message when something needs attention or good news arrives."
  closeLabel="Close channel editor"
  class="settings-flow-dialog"
  busy={action === "channel"}
  onclose={() => {
    clearSecrets();
    editorError = "";
  }}
>
  <form
    id={editorFormId}
    class="channel-form"
    onsubmit={event => {
      event.preventDefault();
      void saveChannel();
    }}
  >
    <Field label="Channel type">
      {#snippet children({ id })}<SelectField
          {id}
          label="Channel type"
          value={kind}
          options={channelKinds}
          onchange={value => (kind = value as AlertChannelKind)}
          disabled={Boolean(action)}
        />{/snippet}
    </Field>
    <Field label="Channel name">
      {#snippet children({ id, describedby, invalid })}<Input
          {id}
          aria-describedby={describedby}
          {invalid}
          required
          maxlength={80}
          bind:value={name}
          disabled={Boolean(action)}
        />{/snippet}
    </Field>
    {#if kind === "telegram"}
      <Field
        label="Bot token"
        help={`From BotFather. ${keepsSaved ? "Saved. Leave the bot token and chat blank to keep them." : "Kept private and never shown after saving."}`}
      >
        {#snippet children({ id, describedby, invalid })}<Input
            {id}
            aria-describedby={describedby}
            {invalid}
            type="password"
            autocomplete="new-password"
            spellcheck="false"
            maxlength={130}
            bind:value={token}
            disabled={Boolean(action)}
          />{/snippet}
      </Field>
      <Field label="Chat id" help="A number such as -1001234567890, or a public channel name starting with @.">
        {#snippet children({ id, describedby, invalid })}<Input
            {id}
            aria-describedby={describedby}
            {invalid}
            autocomplete="off"
            spellcheck="false"
            maxlength={70}
            bind:value={chatId}
            disabled={Boolean(action)}
          />{/snippet}
      </Field>
      <Field label="Bot API server (optional)" help="Only for a self-hosted Bot API server.">
        {#snippet children({ id, describedby, invalid })}<Input
            {id}
            aria-describedby={describedby}
            {invalid}
            aria-label="Bot API server"
            type="url"
            inputmode="url"
            placeholder="https://api.telegram.org"
            autocomplete="off"
            maxlength={2048}
            bind:value={destination}
            disabled={Boolean(action)}
          />{/snippet}
      </Field>
    {:else if kind === "gotify"}
      <Field label="Gotify server">
        {#snippet children({ id, describedby, invalid })}<Input
            {id}
            aria-describedby={describedby}
            {invalid}
            type="url"
            inputmode="url"
            placeholder="https://gotify.example.com"
            autocomplete="off"
            maxlength={2048}
            bind:value={destination}
            disabled={Boolean(action)}
          />{/snippet}
      </Field>
      <Field
        label="Application token"
        help={keepsSaved
          ? "Saved. Leave the server and token blank to keep them."
          : "Create an application in Gotify and paste its token. Kept private and never shown after saving."}
      >
        {#snippet children({ id, describedby, invalid })}<Input
            {id}
            aria-describedby={describedby}
            {invalid}
            type="password"
            autocomplete="new-password"
            spellcheck="false"
            maxlength={128}
            bind:value={token}
            disabled={Boolean(action)}
          />{/snippet}
      </Field>
    {:else}
      <Field
        label={addressLabel(kind)}
        help={keepsSaved
          ? "Saved. Leave blank to keep this destination."
          : kind === "apprise"
            ? "The notify address with your configuration's key, like http://apprise:8000/notify/allstarr. It's never shown after saving."
            : "Kept private. The destination is never shown after saving."}
      >
        {#snippet children({ id, describedby, invalid })}<Input
            {id}
            aria-describedby={describedby}
            {invalid}
            aria-label="Destination URL"
            type="password"
            inputmode="url"
            autocomplete="new-password"
            required={!keepsSaved}
            maxlength={2048}
            bind:value={destination}
            disabled={Boolean(action)}
          />{/snippet}
      </Field>
    {/if}
    {#if editing?.hasDestination && !keepsSaved}<p class="settings-muted channel-note">
        {channelKindLabel(kind)} needs its own details, so enter them again to change the type.
      </p>{/if}
    {#if administrator}<Field label="Alerts for">
        {#snippet children({ id })}<SelectField
            {id}
            label="Alerts for"
            value={household ? "household" : "personal"}
            options={[
              { value: "personal", label: "Your source connections" },
              { value: "household", label: "Household: disk space and health" },
            ]}
            onchange={value => (household = value === "household")}
            disabled={Boolean(action)}
          />{/snippet}
      </Field>{/if}
    <label class="channel-enabled">
      <Switch aria-label="Channel enabled" bind:checked={enabled} disabled={Boolean(action)} /><span>
        Channel enabled
      </span>
    </label>
    <Notice title="What you'll receive">
      <p>
        {household
          ? "Warnings about low disk space and health checks, followed by recovery messages, and household news such as additions that need a look."
          : "Warnings when your source connections need attention, followed by recovery messages, and news about your requests, playlists and new releases."}
      </p>
      <small class="channel-preview-hint">
        {editing
          ? "Choose its events with Events, or send a test from the channel's menu."
          : "Save the channel to choose events and send a test."}
      </small>
    </Notice>
    {#if !administrator && data?.permittedDestinations?.length}<p class="settings-muted">
        Allowed hosts: {data.permittedDestinations.join(", ")}
      </p>{/if}
    {#if entered && destinationResult.problem}<Notice tone="error" urgent>{destinationResult.problem}</Notice>{/if}
    {#if editorError}<Notice tone="error" urgent>{editorError}</Notice>{/if}
  </form>
  {#snippet footer()}<Button variant="text" disabled={Boolean(action)} onclick={() => (open = false)}>
      Cancel
    </Button><Button type="submit" form={editorFormId} disabled={Boolean(action) || !validChannel}>
      {action === "channel" ? "Saving…" : "Save channel"}
    </Button>{/snippet}
</AppDialog>

<style>
  .channel-empty {
    border-style: dashed;
  }
  .channel-empty :global(.empty-state) {
    align-items: flex-start;
    min-height: 0;
    padding: var(--space-4);
    text-align: left;
  }
  .channel-empty :global(.empty-icon) {
    display: none;
  }
  .alerts-settings {
    display: grid;
    gap: var(--space-4);
    min-width: 0;
  }
  .channel-grid {
    display: grid;
    grid-template-columns: repeat(2, minmax(0, 1fr));
    gap: var(--space-4);
  }
  .channel-row {
    display: grid;
    gap: var(--space-3);
    padding: var(--space-3) var(--space-4);
    border-top: 1px solid var(--color-edge);
  }
  .channel-row > div:first-child {
    display: grid;
    min-width: 0;
    gap: var(--space-1);
    overflow-wrap: anywhere;
  }
  .channel-row strong {
    font-size: var(--text-sm);
  }
  .channel-row small,
  .channel-preview-hint {
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
  }
  .channel-form {
    display: grid;
    gap: var(--space-4);
  }
  .channel-actions {
    display: flex;
    align-items: center;
    flex-wrap: wrap;
    gap: var(--space-2);
  }
  .channel-actions :global(.ui-switch) {
    margin-right: auto;
  }
  .channel-enabled {
    display: flex;
    align-items: center;
    gap: var(--space-3);
    min-height: 44px;
    font-size: var(--text-sm);
  }
  .channel-note {
    margin: 0;
    font-size: var(--text-sm);
  }
  @media (max-width: 760px) {
    .channel-grid {
      grid-template-columns: minmax(0, 1fr);
    }
  }
</style>
