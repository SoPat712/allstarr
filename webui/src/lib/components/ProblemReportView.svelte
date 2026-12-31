<script lang="ts">
  import RefreshButton from "$lib/components/RefreshButton.svelte";
  import { onMount } from "svelte";
  import { ApiError, home, type ProviderDefinition } from "$lib/api";
  import { Button } from "$lib/components/ui/button";
  import PageStatus from "$lib/components/patterns/PageStatus.svelte";
  import RowsSkeleton from "$lib/components/patterns/RowsSkeleton.svelte";
  import ErrorState from "$lib/components/patterns/ErrorState.svelte";
  import ThreeDetentSwitch from "$lib/components/ThreeDetentSwitch.svelte";
  import SelectField from "$lib/components/SelectField.svelte";
  import ProblemContextCard from "$lib/components/ProblemContextCard.svelte";
  import { Checkbox } from "$lib/components/ui/checkbox";
  import { Textarea } from "$lib/components/ui/input";
  import PageHeader from "$lib/components/patterns/PageHeader.svelte";
  import Notice from "$lib/components/patterns/Notice.svelte";
  import Field from "$lib/components/patterns/Field.svelte";
  import {
    listenerSupport,
    reportKinds,
    reportReturnHref,
    reportSelection,
    supportError,
    type ProblemContext,
    type ReportKind,
    type ReportReceipt,
    type ReportSelector,
  } from "$lib/support";
  import { newUuid } from "$lib/uuid";

  const reasonLabels: Record<ReportKind, string> = {
    playback: "Won't play",
    seek: "Can't seek",
    "wrong-match": "Wrong song",
    "wrong-lyrics": "Wrong lyrics",
    metadata: "Wrong details",
    other: "Something else",
  };
  let { query, administrator = false }: { query: URLSearchParams; administrator?: boolean } = $props();
  let selector = $state<ReportSelector>();
  let selectionError = $state("");
  let context = $state<ProblemContext | null>(null);
  let providers = $state<ProviderDefinition[]>([]);
  let loading = $state(true);
  let busy = $state(false);
  let error = $state("");
  let contextError = $state("");
  let kind = $state<ReportKind>("other");
  let attachedSelector = $state<ReportSelector>();
  let note = $state("");
  let receipt = $state<ReportReceipt | null>(null);
  let routeKey: string | null = null;
  let requestId = "";
  let submittedKey = "";
  let generation = 0;
  const back = $derived(reportReturnHref(query.get("from") ?? "/"));
  const blocked = $derived(loading || busy || Boolean(selectionError || contextError) || Boolean(selector && !context));

  $effect(() => {
    const key = query.toString();
    if (key === routeKey) return;
    routeKey = key;
    const selected = reportSelection(query);
    selector = selected.selector;
    attachedSelector = selected.selector;
    selectionError = selected.error ?? "";
    context = null;
    receipt = null;
    kind = "other";
    note = "";
    error = "";
    requestId = "";
    submittedKey = "";
    void preview();
  });
  async function preview() {
    const current = ++generation;
    contextError = "";
    if (selectionError || !selector) {
      context = null;
      loading = false;
      return;
    }
    loading = true;
    try {
      const result = await listenerSupport.preview(selector);
      if (current === generation) context = result;
    } catch (cause) {
      if (current === generation) contextError = supportError(cause, "Report details could not be loaded. Try again.");
    } finally {
      if (current === generation) loading = false;
    }
  }
  async function general() {
    selector = undefined;
    attachedSelector = undefined;
    selectionError = "";
    error = "";
    context = null;
    await preview();
  }
  async function includePlaying(include: boolean) {
    if (!attachedSelector) return;
    const { playback, ...song } = attachedSelector;
    selector = include ? attachedSelector : Object.keys(song).length ? song : undefined;
    await preview();
  }
  async function withoutPlayback() {
    if (!selector?.itemId) return;
    selector = { itemId: selector.itemId };
    error = "";
    context = null;
    await preview();
  }
  async function submit(event: SubmitEvent) {
    event.preventDefault();
    if (blocked || receipt || !note.trim()) return;
    busy = true;
    error = "";
    const normalized = { kind, note: note.trim(), ...(selector ? { selector } : {}) };
    const key = JSON.stringify(normalized);
    if (!requestId || key !== submittedKey) {
      requestId = newUuid();
      submittedKey = key;
    }
    try {
      receipt = await listenerSupport.create({ requestId, ...normalized });
    } catch (cause) {
      error = supportError(cause, "The report could not be saved. Try again.");
      if (cause instanceof ApiError && cause.status === 404)
        contextError =
          "The song or playback details are no longer available. Refresh them or continue with fewer details.";
    } finally {
      busy = false;
    }
  }
  onMount(() => {
    void home
      .schema()
      .then(schema => {
        providers = schema.providers ?? [];
      })
      .catch(() => {});
    return () => {
      generation++;
    };
  });
</script>

<section class="settings-content report-view" aria-label="Report a problem">
  <PageHeader
    title={receipt ? "Report saved" : "Tell us what went wrong"}
    description={administrator
      ? "Reports appear in Activity → Reports."
      : "Reports stay inside Allstarr for your administrator to review."}
  >
    {#snippet actions()}<Button variant="text" href={back}>{receipt ? "Back to music" : "Cancel"}</Button>{/snippet}
  </PageHeader>
  <PageStatus
    label="Report status"
    items={[
      {
        label: receipt
          ? administrator
            ? "Report saved"
            : "Saved for your administrator"
          : selector
            ? "Song report"
            : "General report",
      },
      {
        label: receipt
          ? administrator
            ? "Available in Activity → Reports"
            : "Your administrator will see it"
          : selector
            ? loading
              ? "Loading song details…"
              : contextError
                ? "Song details need attention"
                : "Song details are included"
            : "Add a note about what happened",
      },
    ]}
  />
  {#if receipt}
    <article class="settings-card report-receipt">
      <Notice tone="ok" title="Your report was saved.">
        {administrator ? "It's waiting in Activity → Reports." : "Your administrator can review it."}
      </Notice>
      <footer>
        {#if administrator}<Button variant="text" href="#/activity?view=reports">Open Reports</Button>{/if}<Button
          href="#/"
        >
          Back to Home
        </Button>
      </footer>
    </article>
  {:else}
    {#if selectionError || contextError}
      <Notice tone="warn" urgent>
        {selectionError || contextError}
        {#snippet action()}<div class="report-recovery">
            {#if !selectionError}<RefreshButton
                disabled={loading || busy}
                onrefresh={() => preview()}
                label="Refresh details"
              />{/if}
            {#if selector?.playback}<Button
                variant="secondary"
                disabled={loading || busy}
                onclick={() => void withoutPlayback()}
              >
                Continue without playback details
              </Button>{/if}
            <Button variant="secondary" disabled={loading || busy} onclick={() => void general()}>
              Continue without song details
            </Button>
          </div>{/snippet}
      </Notice>
    {/if}
    {#if loading}<RowsSkeleton count={2} />
    {:else if context && !selectionError && !contextError}<ProblemContextCard {context} {providers} />{/if}
    <form class="settings-card" aria-label="Problem report" onsubmit={event => void submit(event)}>
      <fieldset class="settings-fields" disabled={busy}>
        {#if selector}
          <fieldset class="report-reasons" disabled={busy}>
            <legend>Problem</legend>
            <p>Choose the closest description.</p>
            <div class="reason-scroll">
              <ThreeDetentSwitch
                label="Problem"
                options={reportKinds.map(reason => ({ value: reason.value, label: reasonLabels[reason.value] }))}
                value={kind}
                disabled={busy}
                onchange={value => (kind = value)}
              />
            </div>
          </fieldset>
        {:else}
          <div class="setting-field settings-row">
            <div><strong>Problem</strong> <small>Choose the closest description.</small></div>
            <SelectField
              label="Problem"
              value={kind}
              options={reportKinds}
              onchange={value => (kind = value as ReportKind)}
            />
          </div>
        {/if}
        <Field
          class="report-note-field"
          label="What's wrong?"
          help="Include the app and what you tried. Leave out passwords, tokens and private links."
        >
          {#snippet children({ id, describedby })}<Textarea
              {id}
              aria-describedby={describedby}
              required
              maxlength={2000}
              rows={5}
              bind:value={note}
            /><small class="report-note-count" aria-hidden="true">{note.length}/2000</small>{/snippet}
        </Field>
        <!-- Only offered when there's playback to attach; the tip below covers how to attach a song. -->
        {#if attachedSelector?.playback}<label class="report-include">
            <Checkbox
              aria-label="Include what was playing"
              checked={Boolean(selector?.playback)}
              disabled={busy}
              onCheckedChange={value => void includePlaying(value === true)}
            /><span>Include what was playing</span>
          </label>{/if}
        {#if error}<ErrorState {administrator} title="The report could not be saved." detail={error} />{/if}
        <footer>
          <span class="report-note-hint">
            {#if !selector}Reporting one song? Use its report action to include the song details.{/if}
          </span><Button type="submit" disabled={blocked || !note.trim()}>{busy ? "Saving…" : "Send report"}</Button>
        </footer>
      </fieldset>
    </form>
  {/if}
</section>

<style>
  .report-view {
    min-width: 0;
  }
  .report-view form {
    min-width: 0;
  }
  .report-receipt > :global(.notice) {
    margin: var(--space-4) var(--space-6) 0;
  }
  .report-recovery {
    display: flex;
    flex-wrap: wrap;
    gap: var(--space-2);
  }
  /* Each row starts where the settings rows above it do. */
  .report-view :global(.report-note-field) {
    padding: var(--space-4) var(--space-6);
  }
  .report-note-count {
    justify-self: end;
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
    font-variant-numeric: tabular-nums;
  }
  .report-include {
    display: flex;
    align-items: center;
    gap: var(--space-2);
    padding-inline: var(--space-6);
    font-size: var(--text-sm);
  }
  .reason-scroll {
    min-width: 0;
    overflow-x: auto;
  }
  .reason-scroll :global(.seg) {
    width: max-content;
    flex-wrap: nowrap;
  }
  .report-reasons {
    display: grid;
    gap: var(--space-2);
    margin: 0;
    border: 0;
    padding: var(--surface-gutter);
    border-bottom: 1px solid var(--color-edge);
  }
  .report-reasons legend {
    float: left;
    width: 100%;
    padding: 0;
    font-size: var(--text-sm);
    font-weight: 600;
  }
  .report-reasons p {
    margin: 0;
    color: var(--color-ink-muted);
    font-size: var(--text-sm);
  }
  .report-note-hint {
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
    line-height: 1.5;
  }
  /* The send button closes the form; space, not a rule, sets it apart. */
  .settings-fields > footer {
    gap: var(--space-3);
    border-top: 0;
    padding-top: var(--space-5);
  }
  @media (max-width: 599px) {
    .settings-fields > footer {
      align-items: stretch;
      flex-direction: column;
    }
  }
</style>
