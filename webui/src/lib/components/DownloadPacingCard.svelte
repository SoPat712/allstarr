<script lang="ts">
  import { onMount } from "svelte";
  import { sources, type ProviderAccount } from "$lib/api";
  import { ApiError } from "$lib/api-client";
  import {
    getDownloadPacing,
    resumeDownloadAccount,
    saveDownloadPacing,
    type DownloadPacing,
    type DownloadPacingService,
    type StoppedDownloadAccount,
  } from "$lib/download-pacing";
  import {
    pacingAccountLine,
    pacingAccountName,
    pacingLimits,
    pacingRows,
    parsePacing,
    serviceName,
    serviceSummary,
    stoppedLine,
  } from "$lib/download-pacing-view";
  import { createRefreshScheduler, liveUpdates } from "$lib/live-updates.svelte";
  import { toast } from "$lib/toasts";
  import RowsSkeleton from "./patterns/RowsSkeleton.svelte";
  import ErrorState from "./patterns/ErrorState.svelte";
  import EmptyState from "./patterns/EmptyState.svelte";
  import StatePill from "./patterns/StatePill.svelte";
  import { Button } from "./ui/button";
  import { Input } from "./ui/input";
  import Field from "./patterns/Field.svelte";
  import Notice from "./patterns/Notice.svelte";
  import PageHeader from "./patterns/PageHeader.svelte";

  let pacing = $state<DownloadPacing | null>(null),
    accounts = $state<ProviderAccount[]>([]);
  let loading = $state(true),
    error = $state("");
  let drafts = $state<Record<string, { gap: string; daily: string }>>({}),
    errors = $state<Record<string, string>>({});
  let busy = $state(new Set<string>());
  let now = $state(Date.now());
  const rows = $derived(pacing ? pacingRows(pacing) : []);

  async function load() {
    try {
      pacing = await getDownloadPacing();
      error = "";
      now = Date.now();
    } catch (cause) {
      error = cause instanceof Error ? cause.message : "Download pacing could not be loaded.";
    } finally {
      loading = false;
    }
  }
  function mark(key: string, on: boolean) {
    const next = new Set(busy);
    if (on) next.add(key);
    else next.delete(key);
    busy = next;
  }
  const draft = (service: DownloadPacingService) =>
    drafts[service.providerId] ?? { gap: String(service.gapSeconds), daily: String(service.dailyLimit) };
  function edit(service: DownloadPacingService, field: "gap" | "daily", value: string) {
    drafts = { ...drafts, [service.providerId]: { ...draft(service), [field]: value } };
    if (errors[service.providerId]) errors = { ...errors, [service.providerId]: "" };
  }
  function forget(providerId: string) {
    const { [providerId]: _, ...rest } = drafts;
    drafts = rest;
    errors = { ...errors, [providerId]: "" };
  }

  async function save(
    service: DownloadPacingService,
    rule: { gapSeconds: number; dailyLimit: number } | null,
    undo = true,
  ) {
    const id = service.providerId;
    const previous = service.isDefault ? null : { gapSeconds: service.gapSeconds, dailyLimit: service.dailyLimit };
    mark(id, true);
    try {
      pacing = await saveDownloadPacing(id, rule);
      forget(id);
      toast.saved(
        `download-pacing:${id}`,
        rule ? `${service.name} pacing saved.` : `${service.name} uses its default pacing again.`,
        undo
          ? {
              label: "Undo",
              run: async () => {
                const current = pacing?.services.find(item => item.providerId === id);
                if (current) await save(current, previous, false);
              },
            }
          : undefined,
      );
    } catch (cause) {
      errors = {
        ...errors,
        [id]: cause instanceof Error ? cause.message : "This pacing could not be saved. Try again.",
      };
    } finally {
      mark(id, false);
    }
  }
  // Enter and leaving the field both send change, which is the one place a value is saved.
  function commit(service: DownloadPacingService) {
    if (busy.has(service.providerId)) return;
    const values = draft(service);
    const parsed = parsePacing(values.gap, values.daily);
    if ("error" in parsed) {
      errors = { ...errors, [service.providerId]: parsed.error };
      return;
    }
    if (parsed.rule.gapSeconds === service.gapSeconds && parsed.rule.dailyLimit === service.dailyLimit) {
      forget(service.providerId);
      return;
    }
    void save(service, parsed.rule);
  }
  async function resume(stopped: StoppedDownloadAccount) {
    const key = `stopped:${stopped.providerId}:${stopped.providerAccountId ?? ""}`;
    mark(key, true);
    try {
      pacing = await resumeDownloadAccount(stopped.providerId, stopped.providerAccountId);
      toast.success(
        `Downloads from ${pacingAccountName(stopped.providerAccountId, accounts)} on ${serviceName(stopped.providerId, pacing)} start again.`,
      );
    } catch (cause) {
      toast.error(cause instanceof Error ? cause.message : "Downloads could not be resumed. Try again.");
      if (cause instanceof ApiError && cause.status === 404) await load();
    } finally {
      mark(key, false);
    }
  }

  const scheduler = createRefreshScheduler(load, 500, 2000);
  onMount(() => {
    void load();
    void sources
      .accounts()
      .then(result => {
        accounts = result.accounts ?? [];
      })
      .catch(() => {});
    const unsubscribe = liveUpdates.subscribe(() => {
      if (document.visibilityState !== "hidden") scheduler.schedule();
    }, 15000);
    const clock = setInterval(() => {
      now = Date.now();
    }, 30_000);
    return () => {
      unsubscribe();
      scheduler.cancel();
      clearInterval(clock);
    };
  });
</script>

<section class="settings-card pacing-card" aria-labelledby="download-pacing-heading">
  <PageHeader
    level={3}
    id="download-pacing-heading"
    title="Download pacing"
    description="How often kept and added songs may start downloading on each account of a service, so a big keep does not get an account flagged. Playback is never paced. 0 switches a limit off."
  />
  {#if loading}<div class="pacing-body"><RowsSkeleton count={2} label="Loading download pacing" /></div>
  {:else if error && !pacing}<div class="pacing-body">
      <ErrorState administrator title="Download pacing is unavailable" detail={error} onretry={load} />
    </div>
  {:else if pacing}
    {#if pacing.stopped.length}
      <div class="pacing-stopped" role="group" aria-labelledby="pacing-stopped-heading">
        <p id="pacing-stopped-heading" class="pacing-stopped-heading">
          <StatePill filled compact tone="warn" text="Stopped" /> Downloads stopped on {pacing.stopped.length === 1
            ? "one account"
            : `${pacing.stopped.length} accounts`}
        </p>
        {#each pacing.stopped as stopped (`${stopped.providerId}:${stopped.providerAccountId ?? ""}`)}{@const key = `stopped:${stopped.providerId}:${stopped.providerAccountId ?? ""}`}{@const account =
            pacingAccountName(stopped.providerAccountId, accounts)}
          <div class="settings-row pacing-stopped-row">
            <div>
              <strong>{serviceName(stopped.providerId, pacing)} · {account}</strong>
              <small>
                {stoppedLine(stopped)} They start again by themselves after a new sign-in; resume when the subscription is
                back without one.
              </small>
            </div>
            <Button
              variant="outline"
              disabled={busy.has(key)}
              aria-label={`Resume downloads from ${account} on ${serviceName(stopped.providerId, pacing)}`}
              onclick={() => void resume(stopped)}
            >
              {busy.has(key) ? "Resuming…" : "Resume"}
            </Button>
          </div>
        {/each}
      </div>
    {/if}
    {#each rows as row (row.service.providerId)}{@const service = row.service}{@const values =
        draft(service)}{@const id = `pacing-${service.providerId}`}
      <div class="settings-row pacing-row" role="group" aria-labelledby={`${id}-name`}>
        <div>
          <strong id={`${id}-name`}>{service.name}</strong> <small>{serviceSummary(service)}</small>
          {#if row.accounts.length}<ul class="pacing-accounts" aria-label={`${service.name} accounts`}>
              {#each row.accounts as account (account.providerAccountId ?? "none")}<li>
                  <span>{pacingAccountName(account.providerAccountId, accounts)}</span>
                  <small>{pacingAccountLine(account, service, now)}</small>
                </li>{/each}
            </ul>{/if}
        </div>
        <div class="pacing-fields">
          <Field label="Seconds between starts">
            {#snippet children({ id: fieldId })}<Input
                id={fieldId}
                type="number"
                inputmode="numeric"
                min="0"
                max={pacingLimits.gapSeconds}
                step="1"
                aria-label={`Seconds between starts on ${service.name}`}
                aria-describedby={errors[service.providerId] ? `${id}-error` : undefined}
                invalid={Boolean(errors[service.providerId])}
                disabled={busy.has(service.providerId)}
                value={values.gap}
                oninput={event => edit(service, "gap", event.currentTarget.value)}
                onchange={() => commit(service)}
              />{/snippet}
          </Field>
          <Field label="Starts a day">
            {#snippet children({ id: fieldId })}<Input
                id={fieldId}
                type="number"
                inputmode="numeric"
                min="0"
                max={pacingLimits.dailyLimit}
                step="1"
                aria-label={`Starts a day on ${service.name}`}
                aria-describedby={errors[service.providerId] ? `${id}-error` : undefined}
                invalid={Boolean(errors[service.providerId])}
                disabled={busy.has(service.providerId)}
                value={values.daily}
                oninput={event => edit(service, "daily", event.currentTarget.value)}
                onchange={() => commit(service)}
              />{/snippet}
          </Field>
          {#if !service.isDefault}<Button
              variant="text"
              size="sm"
              class="pacing-default rounded-full"
              disabled={busy.has(service.providerId)}
              aria-label={`Use the default pacing for ${service.name}`}
              onclick={() => void save(service, null)}
            >
              Use default
            </Button>{/if}
        </div>
        {#if errors[service.providerId]}<div class="pacing-error" id={`${id}-error`}>
            <Notice tone="error" urgent>{errors[service.providerId]}</Notice>
          </div>{/if}
      </div>
    {:else}
      <div class="pacing-body">
        <EmptyState
          title="No download services yet"
          description="Services that can download songs show here once they are added in Sources."
        >
          {#snippet action()}<Button variant="outline" href="#/sources/services">Open Sources</Button>{/snippet}
        </EmptyState>
      </div>
    {/each}
  {/if}
</section>

<style>
  .pacing-body {
    padding: var(--space-4);
  }
  .pacing-row {
    align-items: start !important;
  }
  .pacing-row > div:first-child {
    min-width: 0;
  }
  .pacing-accounts {
    display: grid;
    gap: var(--space-1);
    margin: var(--space-2) 0 0;
    padding: 0;
    list-style: none;
  }
  .pacing-accounts li {
    display: grid;
    min-width: 0;
    gap: 0;
    font-size: var(--text-sm);
  }
  .pacing-accounts li > span {
    color: var(--color-ink);
    overflow-wrap: anywhere;
  }
  .pacing-accounts small {
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
  }
  .pacing-fields {
    display: grid;
    grid-template-columns: repeat(2, minmax(0, 1fr));
    align-items: end;
    gap: var(--space-2);
    min-width: 0;
  }
  .pacing-fields :global(.ui-input) {
    font-variant-numeric: tabular-nums;
  }
  .pacing-fields :global(.pacing-default) {
    grid-column: 1 / -1;
    justify-self: end;
  }
  .pacing-error {
    grid-column: 1 / -1;
  }
  .pacing-stopped {
    border-bottom: 1px solid var(--color-edge);
    background: color-mix(in srgb, var(--warning) 6%, transparent);
  }
  .pacing-stopped-heading {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: var(--space-2);
    margin: 0;
    padding: var(--space-3) var(--space-4) 0;
    color: var(--color-ink);
    font-size: var(--text-sm);
    font-weight: 500;
  }
  .pacing-stopped-row {
    border-top: 0 !important;
  }
  @media (max-width: 650px) {
    .pacing-fields :global(.pacing-default) {
      justify-self: start;
    }
  }
</style>
