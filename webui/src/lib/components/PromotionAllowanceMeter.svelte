<script lang="ts">
  import type { AllowanceMeter } from "$lib/promotion-allowance";
  import StatusGauge from "./patterns/StatusGauge.svelte";
  import StatePill from "./patterns/StatePill.svelte";

  let { meter }: { meter: AllowanceMeter } = $props();
</script>

<section class="allowance-meter" class:used-up={meter.usedUp} aria-label="Your allowance">
  <header>
    <h3>{meter.title}</h3>
    {#if meter.usedUp}<StatePill filled compact tone="warn" text="Used up" />{/if}
  </header>
  {#if meter.bars.length}<div class="allowance-bars">
      {#each meter.bars as bar (bar.label)}
        <div class="allowance-bar">
          <div class="allowance-bar-copy"><span>{bar.label}</span><strong>{bar.text}</strong></div>
          <StatusGauge
            label={`${bar.label}: ${bar.text}`}
            segments={[
              { label: "Used", value: Math.min(bar.used, bar.limit), tone: bar.tone },
              { label: "Left", value: Math.max(0, bar.limit - bar.used), tone: "empty" },
            ]}
          />
        </div>
      {/each}
    </div>{/if}
  {#each meter.notes as note}<p>{note}</p>{/each}
</section>

<style>
  .allowance-meter {
    display: grid;
    width: min(100%, 44rem);
    min-width: 0;
    gap: var(--space-3);
    border: 1px solid var(--color-edge);
    border-radius: var(--radius-list);
    padding: var(--space-3) var(--space-4);
    background: var(--color-panel);
  }
  .allowance-meter.used-up {
    border-left: 3px solid var(--warning);
  }
  header {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    justify-content: space-between;
    gap: var(--space-2);
  }
  h3 {
    margin: 0;
    color: var(--color-ink);
    font-size: var(--text-sm);
    font-weight: 600;
  }
  .allowance-bars {
    display: grid;
    grid-template-columns: repeat(auto-fit, minmax(min(100%, 14rem), 1fr));
    gap: var(--space-3) var(--space-6);
  }
  .allowance-bar {
    display: grid;
    min-width: 0;
    gap: var(--space-2);
  }
  .allowance-bar-copy {
    display: flex;
    min-width: 0;
    flex-wrap: wrap;
    align-items: baseline;
    justify-content: space-between;
    gap: var(--space-1) var(--space-3);
    font-size: var(--text-sm);
  }
  .allowance-bar-copy span {
    color: var(--color-ink-muted);
  }
  .allowance-bar-copy strong {
    color: var(--color-ink);
    font-weight: 500;
    font-variant-numeric: tabular-nums;
  }
  p {
    margin: 0;
    color: var(--color-ink-muted);
    font-size: var(--text-sm);
    line-height: 1.5;
  }
  .used-up p:first-of-type {
    color: var(--color-ink);
  }
</style>
