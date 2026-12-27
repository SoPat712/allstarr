<!--
  The old and the new file of a replacement, to hear before either goes: one player that keeps its place when the
  other file is picked, the lyrics of the one that plays, and what the two files are, side by side.
-->
<script lang="ts">
  import { onMount, untrack } from "svelte";
  import { adminUrl } from "$lib/admin-url";
  import {
    songReplacements,
    type ReplacementLyrics,
    type ReplacementSide,
    type SongReplacement,
  } from "$lib/song-replacements";
  import {
    comparisonRows,
    currentLine,
    lineParts,
    ratingLabel,
    sameRecordingNote,
    soundWarning,
  } from "$lib/song-replacements-presentation";
  import ChoiceGroup from "./patterns/ChoiceGroup.svelte";
  import Fact from "./patterns/Fact.svelte";
  import Facts from "./patterns/Facts.svelte";
  import InlineLoading from "./patterns/InlineLoading.svelte";
  import Notice from "./patterns/Notice.svelte";

  let {
    item,
    sourceName,
    place = $bindable(0),
  }: {
    item: SongReplacement;
    sourceName: string;
    /** Seconds into the song, kept by the page so that another version goes on from there. */
    place?: number;
  } = $props();

  const uid = $props.id();
  // Once the old file is deleted there is only the new one to hear.
  const both = $derived(!item.oldDeletedAt);
  const sides = $derived<ReplacementSide[]>(both ? ["old", "new"] : ["new"]);
  // Your own file can be heard while the new one is still on its way.
  const options = $derived([
    {
      value: "old",
      label: item.state === "replaced" ? "Your old file" : "Your file",
      description: ratingLabel(item.old?.rating ?? null),
    },
    {
      value: "new",
      label: "New version",
      description: item.new
        ? `${ratingLabel(item.new.rating)} · ${sourceName}`
        : `${item.working ? "On its way" : "Not here"} · ${sourceName}`,
      disabled: !item.new,
    },
  ]);
  const warning = $derived(soundWarning(item.new?.check));
  const same = $derived(item.state === "ready" ? sameRecordingNote(item) : "");

  let side = $state<ReplacementSide>(untrack(() => (item.new ? "new" : "old")));
  let players = $state<Partial<Record<ReplacementSide, HTMLAudioElement>>>({});
  let now = $state(untrack(() => place * 1000)),
    playing = $state(false),
    unplayable = $state<Partial<Record<ReplacementSide, boolean>>>({});
  let lyrics = $state<Partial<Record<ReplacementSide, ReplacementLyrics>>>({}),
    lyricsError = $state(false);
  let list = $state<HTMLElement>(),
    listen = $state<HTMLElement>();
  // Somebody reading ahead isn't pulled back to the line being sung for a moment.
  let scrolledAt = 0;

  // The files change places when they are swapped, so they have another address from then on.
  const source = (which: ReplacementSide) =>
    adminUrl(`${songReplacements.audioUrl(item.id, which)}?at=${encodeURIComponent(item.replacedAt ?? "open")}`);

  // The new file is what somebody waits for, unless they are listening to their own meanwhile.
  $effect(() => {
    if (!item.new || !players.new || untrack(() => side === "new" || playing)) return;
    untrack(() => hear("new"));
    side = "new";
  });

  function hear(next: ReplacementSide) {
    const from = players[next === "old" ? "new" : "old"],
      to = players[next];
    if (!from || !to) return;
    const going = !from.paused;
    from.pause();
    to.currentTime = Number.isFinite(to.duration) ? Math.min(from.currentTime, to.duration) : from.currentTime;
    [to.volume, to.muted] = [from.volume, from.muted];
    if (going) void to.play().catch(() => {});
    now = to.currentTime * 1000;
  }

  const shown = $derived(lyrics[side]);
  const active = $derived(shown && shown.timing !== "none" ? currentLine(shown.lines, now) : -1);

  $effect(() => {
    const id = item.id,
      which = side;
    if (untrack(() => lyrics[which])) return;
    const leaving = new AbortController();
    lyricsError = false;
    songReplacements
      .lyrics(id, which, leaving.signal)
      .then(found => (lyrics = { ...lyrics, [which]: found }))
      .catch(() => {
        if (!leaving.signal.aborted) lyricsError = true;
      });
    return () => leaving.abort();
  });

  // The player tells the time four times a second, too coarse for single words, so it is read on every frame.
  $effect(() => {
    const player = players[side];
    if (!playing || !player) return;
    let frame = requestAnimationFrame(function tell() {
      now = player.currentTime * 1000;
      frame = requestAnimationFrame(tell);
    });
    return () => cancelAnimationFrame(frame);
  });

  $effect(() => {
    const line = list?.children[active] as HTMLElement | undefined;
    if (!list || !line || Date.now() - scrolledAt < 4_000) return;
    list.scrollTo({
      top: line.offsetTop - list.clientHeight / 2 + line.offsetHeight / 2,
      behavior: matchMedia("(prefers-reduced-motion: reduce)").matches ? "auto" : "smooth",
    });
  });

  // In one column the player stands under the versions, so it comes into view when there is something to hear.
  onMount(() =>
    listen?.scrollIntoView({
      block: "nearest",
      behavior: matchMedia("(prefers-reduced-motion: reduce)").matches ? "auto" : "smooth",
    }),
  );

  function goTo(milliseconds: number) {
    const player = players[side];
    if (!player) return;
    player.currentTime = milliseconds / 1000;
    now = milliseconds;
    scrolledAt = 0;
  }
</script>

<section class="compare" bind:this={listen} aria-labelledby={`${uid}-listen`}>
  <h3 class="sec-label" id={`${uid}-listen`}>{both ? "Listen to both" : "Listen"}</h3>
  {#if both}<ChoiceGroup
      class="which"
      label="Which file plays"
      hideLabel
      layout="inline"
      {options}
      value={side}
      onchange={next => {
        hear(next as ReplacementSide);
        side = next as ReplacementSide;
      }}
    />{/if}
  {#each sides.filter(which => which === "old" || item.new) as which (which)}
    <audio
      bind:this={players[which]}
      class:waiting={side !== which}
      controls
      preload="metadata"
      src={source(which)}
      aria-label={which === "old" ? "Your file" : "New version"}
      onplay={() => {
        if (side === which) playing = true;
      }}
      onpause={() => {
        if (side === which) playing = false;
      }}
      onloadedmetadata={event => {
        const player = event.currentTarget;
        if (place > 0 && player.currentTime === 0) player.currentTime = Math.min(place, player.duration || place);
      }}
      ontimeupdate={event => {
        if (side !== which) return;
        place = event.currentTarget.currentTime;
        now = place * 1000;
      }}
      onerror={() => (unplayable = { ...unplayable, [which]: true })}
    ></audio>
  {/each}
  {#if item.new && both}<p class="hint">Switching keeps your place in the song.</p>
  {:else if !item.new && item.working}<InlineLoading
      label={(item.message ?? "Getting it ready").replace(/\.$/, "")}
    />{/if}
  {#if unplayable[side]}<Notice tone="warn">Your browser couldn't play this file.</Notice>{/if}
  {#if warning}<Notice tone="warn">{warning}</Notice>{/if}
  {#if same}<Notice tone="warn">{same}</Notice>{/if}
</section>

<section class="compare" aria-labelledby={`${uid}-lyrics`}>
  <h3 class="sec-label" id={`${uid}-lyrics`}>Lyrics</h3>
  {#if lyricsError}<p class="hint">The lyrics could not be loaded.</p>
  {:else if !shown}<InlineLoading label="Loading the lyrics" />
  {:else if !shown.lines.length}<p class="hint">
      {side === "old" ? "Your file has no lyrics." : "No lyrics were found for the new version."}
    </p>
  {:else}
    <ol
      class="lyrics"
      class:timed={shown.timing !== "none"}
      bind:this={list}
      onwheel={() => (scrolledAt = Date.now())}
      ontouchmove={() => (scrolledAt = Date.now())}
    >
      {#each shown.lines as line, index}
        <li class:current={index === active} class:sung={index < active}>
          {#if shown.timing === "none"}{line.text || " "}
          {:else}<button
              type="button"
              tabindex={index === Math.max(active, 0) ? 0 : -1}
              aria-current={index === active ? "true" : undefined}
              onclick={() => goTo(line.startMilliseconds)}
            >
              {#if !line.text}<span aria-label="No words">♪</span>
              {:else if index === active && shown.timing === "word"}{#each lineParts(line) as part}<span
                    class:ahead={part.start != null && part.start > now}
                  >
                    {part.text}
                  </span>{/each}
              {:else}{line.text}{/if}
            </button>{/if}
        </li>
      {/each}
    </ol>
    {#if shown.timing === "none"}<p class="hint">These lyrics have no times, so they don't follow the song.</p>{/if}
  {/if}
</section>

<section class="compare" aria-labelledby={`${uid}-files`}>
  <h3 class="sec-label" id={`${uid}-files`}>The two files</h3>
  <Facts dense columns={[options[0].label, "New version"]}>
    {#each comparisonRows(item) as row (row.label)}<Fact label={row.label} values={row.values} />{/each}
  </Facts>
  <p class="path"><code>{item.path}</code></p>
</section>

<style>
  .compare {
    display: grid;
    min-width: 0;
    gap: var(--space-3);
  }
  .compare :is(h3.sec-label, p) {
    margin: 0;
  }
  .compare :global(.which) {
    --choice-min-width: 9rem;
  }
  /* The two players fill the same place, and only the one that is heard shows. */
  audio {
    display: block;
    width: 100%;
    height: 2.75rem;
  }
  audio.waiting {
    display: none;
  }
  .hint {
    color: var(--color-ink-muted);
    font-size: var(--text-sm);
    line-height: 1.45;
  }
  .path {
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
    overflow-wrap: anywhere;
  }
  .lyrics {
    position: relative;
    display: grid;
    max-height: 15rem;
    min-width: 0;
    margin: 0;
    overflow-y: auto;
    border: 1px solid var(--color-edge);
    border-radius: var(--radius-md);
    padding: var(--space-3) var(--space-4);
    font-size: var(--text-md);
    line-height: 1.5;
    list-style: none;
    overscroll-behavior: contain;
  }
  .lyrics li {
    min-width: 0;
    overflow-wrap: anywhere;
    white-space: pre-wrap;
  }
  .lyrics button {
    width: 100%;
    border: 0;
    border-radius: var(--radius-sm);
    padding: 0.25rem 0.375rem;
    background: none;
    color: var(--color-ink-muted);
    font: inherit;
    text-align: start;
    cursor: pointer;
    transition: color var(--motion-standard);
  }
  .lyrics button:hover {
    background: var(--color-panel-raised);
  }
  .lyrics button:focus-visible {
    outline: 2px solid var(--focus-ring);
    outline-offset: -2px;
  }
  .lyrics .current button {
    color: var(--color-ink);
    font-weight: 600;
  }
  .lyrics .current .ahead {
    color: var(--color-ink-muted);
  }
</style>
