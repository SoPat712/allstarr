<script lang="ts">
  import { countLabel } from "$lib/count-label";
  import { formatDecimal } from "$lib/intelligence";
  import { cubicOut } from "svelte/easing";
  import { slide } from "svelte/transition";

  import { capabilityScore, qualityTargetLabel, scoreParts } from "$lib/provider-score";
  import { checkGuide, humanize } from "$lib/sources";

  import type { ProviderScore } from "$lib/api";

  let {
    score,
    capability,
    ranked = true,
    qualityTarget,
  }: {
    score: ProviderScore;
    capability: string;
    ranked?: boolean;
    qualityTarget?: string;
  } = $props();

  const seconds = (value: number | null) =>
    value == null ? "—" : value < 1000 ? `${value} ms` : `${formatDecimal(value / 1000)} s`;
  const days = $derived(score.days.slice(-14));
  const parts = $derived(ranked ? scoreParts(score, capability) : null);
  const feature = $derived(score.capabilities.find(item => item.capability === capability));
  const featureName = $derived(humanize(capability).toLowerCase());
  const speedCounts = $derived(Boolean(parts?.speedOutOf));
  const qualityCounts = $derived(Boolean(parts?.qualityOutOf));
  const timing = $derived(parts?.typicalMilliseconds ?? null);
  const speedDetail = $derived(
    timing == null
      ? "Not timed yet"
      : `${capability === "streaming" ? "Songs start in about" : capability === "download" ? "Downloads take about" : "Answers in about"} ${seconds(timing)}`,
  );
  const targetLabel = $derived(qualityTargetLabel(qualityTarget));
  const songsCount = $derived(Boolean(parts?.coverageOutOf));
  const songsApply = $derived(capability === "streaming" || capability === "download" || capability === "lyrics");
  const songs = $derived(parts?.songsTried != null ? parts : score.parts);
  const songsDetail = $derived(
    songs?.songsTried == null
      ? "Checked every 6 hours"
      : capability === "lyrics"
        ? `Found lyrics for ${songs.songsFound} of ${countLabel(songs.songsTried, "most-played song")}`
        : `Found ${songs.songsFound} of ${songs.songsTried} of your most-played songs`,
  );
  const realPlays = $derived(
    parts?.realPlays
      ? `, and ${parts.realPlays - (parts.realPlayFailures ?? 0)} of ${countLabel(parts.realPlays, "real play")}`
      : "",
  );
  const shares = $derived(
    parts
      ? [
          {
            label: "Reliability",
            counted: true,
            note: "",
            points: parts.reliability,
            outOf: parts.reliabilityOutOf,
            detail: `Passed ${feature?.uptimePercent}% of ${countLabel(feature?.checks ?? 0, "check")}${realPlays}`,
          },
          ...(songsApply || songs?.songsTried != null
            ? [
                {
                  label: capability === "lyrics" ? "Has the lyrics" : "Has the song",
                  counted: songsCount,
                  note: songsApply ? "Still measuring" : "Doesn't count here",
                  points: parts.coverage ?? 0,
                  outOf: parts.coverageOutOf ?? 0,
                  detail: songsDetail,
                },
              ]
            : []),
          ...(capability === "lyrics"
            ? [
                {
                  label: "Quality",
                  counted: qualityCounts,
                  note: "Still measuring",
                  points: parts.quality,
                  outOf: parts.qualityOutOf,
                  detail: "Timing, singers and backing vocals, next to other sources",
                },
              ]
            : []),
          ...(capability !== "lyrics" && (score.quality || qualityCounts)
            ? [
                {
                  label: "Quality",
                  counted: qualityCounts,
                  note: "Doesn't count here",
                  points: parts.quality,
                  outOf: parts.qualityOutOf,
                  detail: qualityCounts
                    ? `${parts.quality === parts.qualityOutOf ? "Meets" : "Below"} your ${targetLabel} setting`
                    : score.quality?.lossless
                      ? "Lossless"
                      : score.quality
                        ? "Lossy"
                        : "Not measured yet",
                },
              ]
            : []),
          {
            label: "Speed",
            counted: speedCounts,
            note: "Doesn't count here",
            points: parts.speed,
            outOf: parts.speedOutOf,
            detail: `${speedDetail}${parts.timedOnRealPlays ? " in real plays" : ""}`,
          },
        ]
      : [],
  );
  const window = "measured over the last 30 days with the last week counting double.";
  const ceiling = $derived(
    `Quality is judged against your ${targetLabel} setting, and sources below it are held to a ceiling.`,
  );
</script>

<div class="score-details" transition:slide={{ duration: 240, easing: cubicOut }}>
  <p class="score-summary">
    {#if !ranked}You choose this source yourself and Allstarr never picks it automatically, so it isn't scored or
      ranked. It passed {score.uptimePercent}% of {countLabel(score.checks, "check")} in the last 30 days.
    {:else if capabilityScore(score, capability) == null}Not rated for {featureName} yet. A score needs at least 20 {featureName}
      checks; this source has {feature?.checks ?? 0}.
    {:else if capability === "streaming"}Only streaming checks count here, {window} Speed is how fast songs start: full points
      at 0.5 s, none at 8 s. {ceiling}
    {:else if capability === "download"}Only download checks count here, {window} How long a download takes doesn't count.
      {ceiling}
    {:else}Only {featureName} checks count here, {window} Speed earns full points at 0.5 s and none at 8 s.{#if capability === "lyrics"}{" "}How
        good the lyrics are counts most.{/if}{/if}
  </p>
  {#if shares.length}
    <div class="score-parts">
      {#each shares as share (share.label)}
        <div class="score-part" class:dimmed={!share.counted}>
          <span class="score-part-head">
            <strong>{share.label}</strong><span>
              {share.counted ? `${share.points} of ${share.outOf}` : share.note}
            </span>
          </span>
          <span class="score-bar" aria-hidden="true">
            {#if share.counted}<span style={`width:${(share.points / share.outOf) * 100}%`}></span>{/if}
          </span>
          <small>{share.detail}</small>
        </div>
      {/each}
    </div>
  {/if}
  {#if parts?.cappedAt != null}
    <p class="score-cap">
      Earned {parts.earned}, held at {parts.cappedAt} because this source delivers {score.quality?.typical ??
        "lossy audio"} and you've asked for {targetLabel}.
    </p>
  {/if}
  {#if score.quality}
    <p class="score-quality" class:dimmed={ranked && !qualityCounts}>
      <strong>Delivers {score.quality.typical}</strong>{#if score.quality.best}{" · "}up to {score.quality.best}{/if}
      <small>from {score.quality.samples} playback tests</small>
    </p>
  {/if}
  {#if days.length}
    <div class="score-history" class:dimmed={ranked}>
      <span class="score-rows-title">All checks, last {countLabel(days.length, "day")}</span>
      <div
        class="score-days"
        role="img"
        aria-label={`Daily check results for the last ${countLabel(days.length, "day")}`}
      >
        {#each days as day (day.day)}
          <span
            title={`${day.day}: ${day.passed} passed, ${day.failed} failed`}
            style={`--passed:${day.passed + day.failed ? (day.passed / (day.passed + day.failed)) * 100 : 0}%`}
          ></span>
        {/each}
      </div>
    </div>
  {/if}
  <div class="score-rows">
    <span class="score-rows-title">Checks passed by feature</span>
    {#each score.capabilities as item (item.capability)}
      {@const current = ranked && item.capability === capability}
      <div class="score-row" class:current class:dimmed={ranked && !current}>
        <strong>{humanize(item.capability)}</strong>
        <span class="score-bar" aria-hidden="true"><span style={`width:${item.uptimePercent ?? 0}%`}></span></span>
        <span>{item.uptimePercent ?? 0}%</span>
        <small>
          <span class:dimmed={current && !speedCounts}>
            {seconds(item.typicalLatencyMilliseconds)} typical
          </span>{#if item.failures}{" · "}{item.failures} failed{#if item.lastFailureCode}, last: {checkGuide(
                item.lastFailureCode,
              )?.label ?? humanize(item.lastFailureCode)}{/if}{/if}
        </small>
      </div>
    {/each}
  </div>
</div>

<style>
  .score-details {
    grid-column: 1 / -1;
    display: grid;
    gap: var(--space-3);
    padding: 0 var(--space-3) var(--space-2) 5.5rem;
    cursor: auto;
  }
  .dimmed {
    opacity: 0.55;
  }
  .score-history {
    display: grid;
    gap: var(--space-2);
  }
  .score-summary {
    color: var(--color-ink-muted);
    font-size: var(--text-sm);
  }
  .score-parts {
    display: grid;
    grid-template-columns: repeat(auto-fit, minmax(8.5rem, 1fr));
    gap: var(--space-4);
  }
  .score-part {
    display: grid;
    align-content: start;
    gap: var(--space-1);
    font-size: var(--text-sm);
  }
  .score-part-head {
    display: flex;
    justify-content: space-between;
    gap: var(--space-2);
  }
  .score-part-head strong {
    font-weight: 600;
  }
  .score-part small {
    color: var(--color-ink-muted);
    font-size: 0.8125rem;
  }
  .score-cap {
    color: var(--color-ink-muted);
    font-size: var(--text-sm);
  }
  .score-rows-title {
    color: var(--color-ink-muted);
    font-size: 0.8125rem;
    font-weight: 600;
  }
  .score-quality {
    font-size: var(--text-sm);
  }
  .score-quality strong {
    font-weight: 600;
  }
  .score-quality small {
    color: var(--color-ink-muted);
  }
  .score-days {
    display: flex;
    align-items: flex-end;
    gap: 3px;
    height: 2rem;
  }
  .score-days span {
    position: relative;
    flex: 1;
    max-width: 1.25rem;
    height: 100%;
    overflow: hidden;
    border-radius: 3px;
    background: var(--md-sys-color-error-container);
  }
  .score-days span::after {
    position: absolute;
    right: 0;
    bottom: 0;
    left: 0;
    height: var(--passed);
    background: var(--success);
    content: "";
  }
  .score-rows {
    display: grid;
    gap: var(--space-2);
  }
  .score-row {
    display: grid;
    grid-template-columns: 6rem minmax(3rem, 1fr) 3.25rem minmax(0, 2fr);
    align-items: center;
    gap: var(--space-3);
    font-size: var(--text-sm);
  }
  .score-row strong {
    font-weight: 500;
  }
  .score-row.current strong {
    font-weight: 700;
    color: var(--color-ink);
  }
  .score-row.current > span:nth-of-type(2) {
    font-weight: 600;
  }
  .score-row small {
    overflow: hidden;
    color: var(--color-ink-muted);
    font-size: 0.8125rem;
    text-overflow: ellipsis;
    white-space: nowrap;
  }
  .score-bar {
    height: 6px;
    overflow: hidden;
    border-radius: 999px;
    background: color-mix(in srgb, var(--color-ink) 12%, transparent);
  }
  .score-bar span {
    display: block;
    height: 100%;
    border-radius: inherit;
    background: var(--color-signal);
    transition: width 480ms var(--ease-emphasized);
  }
  @media (max-width: 760px) {
    .score-details {
      padding-inline: var(--space-3);
    }
    .score-row {
      grid-template-columns: 5rem minmax(0, 1fr) 3rem;
    }
    .score-row small {
      grid-column: 1 / -1;
      white-space: normal;
    }
  }
</style>
