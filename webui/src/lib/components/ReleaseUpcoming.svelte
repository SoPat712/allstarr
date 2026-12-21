<script lang="ts">
  import { Copy } from "@lucide/svelte";
  import { releaseInbox, type ReleaseCalendarAddress, type UpcomingRelease } from "$lib/api";
  import { countLabel } from "$lib/count-label";
  import { upcomingType, upcomingWhen } from "$lib/release-follows";
  import { toast } from "$lib/toasts";
  import { Button } from "$lib/components/ui/button";
  import { Switch } from "$lib/components/ui/switch";
  import { Input } from "$lib/components/ui/input";
  import AdvancedFold from "$lib/components/patterns/AdvancedFold.svelte";
  import Field from "$lib/components/patterns/Field.svelte";
  import InlineLoading from "$lib/components/patterns/InlineLoading.svelte";
  import Notice from "$lib/components/patterns/Notice.svelte";
  import PageHeader from "$lib/components/patterns/PageHeader.svelte";
  import ConfirmDialog from "$lib/components/ConfirmDialog.svelte";

  let { upcoming, onchange }: { upcoming: UpcomingRelease[]; onchange: (release: UpcomingRelease) => void } = $props();
  let showAll = $state(false),
    busy = $state(""),
    revision = $state(0);
  let calendarOpen = $state(false),
    calendar = $state<ReleaseCalendarAddress | null>(null),
    calendarError = $state(""),
    calendarLoading = $state(false);
  let resetOpen = $state(false),
    resetting = $state(false),
    resetError = $state("");
  let addressField = $state<HTMLInputElement | null>(null);
  const visible = $derived(showAll ? upcoming : upcoming.slice(0, 6));
  const preAdded = $derived(upcoming.filter(item => item.preAdded).length);
  const address = $derived(calendar ? calendar.url || calendar.path : "");

  async function setPreAdd(release: UpcomingRelease, add: boolean) {
    if (busy) return;
    busy = release.id;
    try {
      const saved = add ? await releaseInbox.preAdd(release.id) : await releaseInbox.cancelPreAdd(release.id);
      onchange({ ...release, ...saved, preAdded: saved.preAdded ?? add });
      toast.success(add ? `${release.title} will be added when it's out` : `${release.title} won't be added`);
    } catch {
      revision++;
      toast.error(`${release.title} could not be changed. Try again.`);
    } finally {
      busy = "";
    }
  }
  // The address is made the first time it is asked for, so it is read only when the fold opens.
  async function loadCalendar() {
    if (calendar || calendarLoading) return;
    calendarLoading = true;
    calendarError = "";
    try {
      calendar = await releaseInbox.calendar();
    } catch {
      calendarError = "The calendar address could not be loaded. Try again.";
    } finally {
      calendarLoading = false;
    }
  }
  $effect(() => {
    if (calendarOpen) void loadCalendar();
  });
  async function copy() {
    if (!address) return;
    try {
      if (!navigator.clipboard?.writeText) throw new Error();
      await navigator.clipboard.writeText(address);
      toast.success("Calendar address copied.");
    } catch {
      addressField?.focus();
      addressField?.select();
      toast.info("Select and copy the highlighted address.");
    }
  }
  async function reset() {
    if (resetting) return;
    resetting = true;
    resetError = "";
    try {
      calendar = await releaseInbox.resetCalendar();
      resetOpen = false;
      toast.success("New calendar address made. Subscribe again with it.");
    } catch {
      resetError = "A new address could not be made. Try again.";
    } finally {
      resetting = false;
    }
  }
</script>

<section class="panel upcoming" aria-labelledby="upcoming-heading">
  <PageHeader level={3} id="upcoming-heading" title="Coming up">
    {#snippet status()}<small class="muted">
        {upcoming.length
          ? `${countLabel(upcoming.length, "announced release")}${preAdded ? ` · ${preAdded} to add when out` : ""}`
          : "Nothing announced yet"}
      </small>{/snippet}
  </PageHeader>
  {#if upcoming.length}
    {#key revision}
      <ul class="upcoming-list">
        {#each visible as release (release.id)}
          <li>
            <span class="upcoming-date">{upcomingWhen(release)}</span>
            <span class="upcoming-copy">
              <strong>{release.title}</strong><small>{release.artist} · {upcomingType(release)}</small>
            </span>
            <label class="upcoming-add">
              <span>Add when it's out</span><Switch
                checked={release.preAdded}
                disabled={Boolean(busy)}
                aria-label={`Add ${release.title} when it's out`}
                onchange={event => void setPreAdd(release, event.currentTarget.checked)}
              />
            </label>
          </li>
        {/each}
      </ul>
    {/key}
    {#if upcoming.length > 6}<Button variant="text" size="sm" onclick={() => (showAll = !showAll)}>
        {showAll ? "Show fewer" : `Show all ${upcoming.length}`}
      </Button>{/if}
  {:else}<p class="muted">
      Announced albums, EPs and singles from artists you follow appear here before they come out.
    </p>{/if}
  <AdvancedFold placement="flush" label="Subscribe in your calendar app" bind:open={calendarOpen}>
    <div class="calendar">
      <p class="muted">Your calendar app shows each announced release on its day. The address is private to you.</p>
      {#if calendarLoading}<InlineLoading label="Getting your address" />
      {:else if calendarError}<Notice tone="error" urgent>
          {calendarError}
          {#snippet action()}<Button variant="text" size="sm" onclick={() => void loadCalendar()}>
              Try again
            </Button>{/snippet}
        </Notice>
      {:else if calendar}
        <span class="calendar-value">
          <Field label="Calendar address" hideLabel class="calendar-field">
            {#snippet children({ id, describedby })}<Input
                bind:ref={addressField}
                {id}
                aria-describedby={describedby}
                value={address}
                readonly
                spellcheck="false"
              />{/snippet}
          </Field>
          <Button variant="secondary" aria-label="Copy calendar address" onclick={() => void copy()}>
            <Copy size={16} aria-hidden="true" />Copy
          </Button>
        </span>
        {#if !calendar.url}<p class="muted">
            Put your server's music address in front of this path. An administrator can set the music address in
            Settings → Apps.
          </p>{/if}
        <Button
          variant="text"
          size="sm"
          class="calendar-reset"
          onclick={() => {
            resetError = "";
            resetOpen = true;
          }}
        >
          Make a new address
        </Button>
      {/if}
    </div>
  </AdvancedFold>
</section>
<ConfirmDialog
  bind:open={resetOpen}
  title="Make a new calendar address?"
  description="The current address stops working, so calendars subscribed to it stop updating until you subscribe with the new one."
  confirmLabel="Make a new address"
  closeOnConfirm={false}
  disabled={resetting}
  error={resetError}
  onConfirm={reset}
/>

<style>
  .upcoming {
    display: grid;
    gap: var(--space-3);
    min-width: 0;
    padding: var(--surface-gutter);
  }
  .muted {
    color: var(--color-ink-muted);
    font-size: var(--text-sm);
    line-height: 1.5;
  }
  .upcoming-list {
    display: grid;
    list-style: none;
    margin: 0;
    padding: 0;
  }
  .upcoming-list li {
    display: grid;
    grid-template-columns: 10rem minmax(0, 1fr) auto;
    align-items: center;
    gap: var(--space-2) var(--space-4);
    min-height: 56px;
    padding-block: var(--space-2);
  }
  .upcoming-list li + li {
    border-top: 1px solid var(--color-edge);
  }
  .upcoming-date {
    color: var(--color-signal-text);
    font-size: var(--text-sm);
    font-weight: 600;
    font-variant-numeric: tabular-nums;
  }
  .upcoming-copy {
    display: grid;
    gap: 2px;
    min-width: 0;
    overflow-wrap: anywhere;
  }
  .upcoming-copy strong {
    font-size: var(--text-sm);
    font-weight: 600;
  }
  .upcoming-copy small {
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
  }
  .upcoming-add {
    display: flex;
    align-items: center;
    gap: var(--space-3);
    min-height: 44px;
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
    cursor: pointer;
  }
  .calendar {
    display: grid;
    gap: var(--space-3);
    padding-block: var(--space-3);
    min-width: 0;
  }
  .calendar-value {
    display: flex;
    align-items: center;
    gap: var(--space-2);
    min-width: 0;
  }
  .calendar-value :global(.calendar-field) {
    flex: 1;
  }
  .calendar :global(.calendar-reset) {
    justify-self: start;
    color: var(--danger);
  }
  @media (max-width: 599px) {
    .upcoming-list li {
      grid-template-columns: minmax(0, 1fr) auto;
    }
    .upcoming-date {
      grid-column: 1 / -1;
    }
    .upcoming-add > span {
      position: absolute;
      width: 1px;
      height: 1px;
      overflow: hidden;
      clip-path: inset(50%);
      white-space: nowrap;
    }
  }
</style>
