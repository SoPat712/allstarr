<script lang="ts">
  import { untrack } from "svelte";
  import { onboarding, type FirstVisit } from "$lib/api";
  import PageHeader from "$lib/components/patterns/PageHeader.svelte";
  import StatePill from "$lib/components/patterns/StatePill.svelte";
  import StepMark from "$lib/components/patterns/StepMark.svelte";
  import { Button } from "$lib/components/ui/button";
  import { toast } from "$lib/toasts";

  // What a listener can do for themselves when they are new here. The server decides which steps they may take, ticks
  // each one from what they have, and remembers what they skipped or hid. `revision` changes when Home reads again.
  let { revision = undefined }: { revision?: unknown } = $props();
  let steps = $state<FirstVisit["steps"]>([]);
  // The answer that finishes the steps is the last one that lists them, so they stay up until the listener leaves Home.
  let finished = $state(false),
    busy = $state(false);
  let open = $state("");
  let request = 0;
  const next = $derived(steps.find(step => step.state === "pending")?.id);
  const done = $derived(steps.filter(step => step.state === "done").length);
  // What each step's button opens: a page, or for the two without a page, the card right here.
  const actions: Record<string, string> = {
    apps: "Show how",
    account: "Connect account",
    playlist: "Add playlist",
    artists: "Pick artists",
  };

  function take(value: FirstVisit) {
    const answer = Array.isArray(value?.steps) ? value.steps : [];
    finished = !value?.show;
    // Nothing on screen and nothing to show: these steps were finished or hidden before.
    if (!steps.length && finished) return;
    if (!steps.length && answer[0]?.id === "apps" && answer[0].state === "pending") open = "apps";
    steps = answer;
  }
  async function load() {
    if (finished) return;
    const current = ++request;
    try {
      const value = await onboarding.firstVisit();
      if (current === request) take(value);
    } catch {
      // Home works without these steps; they are read again when Home is.
    }
  }
  async function change(action: "skip" | "reset" | "hide" | "show", stepId?: string) {
    if (busy) return false;
    busy = true;
    const current = ++request;
    try {
      const value = await onboarding.changeFirstVisit(action, stepId);
      if (current === request) take(value);
      if (action === "skip" && open === stepId) open = "";
      return true;
    } catch (cause) {
      toast.error(cause instanceof Error && cause.message ? cause.message : "Your steps could not be changed.");
      return false;
    } finally {
      busy = false;
    }
  }
  async function hide() {
    if (finished) {
      steps = [];
      return;
    }
    if (await change("hide"))
      toast.success("Steps hidden. The address for your apps is in Listening settings.", {
        label: "Undo",
        run: async () => {
          await change("show");
        },
      });
  }
  $effect(() => {
    void revision;
    untrack(() => void load());
  });
</script>

{#if steps.length}
  <section class="first-visit panel" aria-labelledby="first-visit-title">
    <PageHeader
      id="first-visit-title"
      title="Get started"
      description={finished
        ? "That's everything. The address for your apps and your starting artists stay in Listening settings."
        : `${done} of ${steps.length} done. Skip anything you don't need.`}
    >
      {#snippet actions()}<Button variant="text" disabled={busy} onclick={hide}>
          {finished ? "Done" : "Hide these steps"}
        </Button>{/snippet}
    </PageHeader>
    <ol>
      {#each steps as step, index (step.id)}
        {@const pending = step.state === "pending"}
        <li>
          <div class="step">
            <StepMark number={index + 1} done={step.state === "done"} />
            <div class="step-text">
              <h3>{step.title}</h3>
              {#if pending}<p>{step.explanation}</p>{/if}
            </div>
            <div class="step-actions">
              {#if step.state === "done"}<StatePill tone="ok" text="Done" />{:else if !pending}<StatePill
                  text="Skipped"
                /><Button
                  variant="text"
                  disabled={busy}
                  aria-label={`Bring back: ${step.title}`}
                  onclick={() => change("reset", step.id)}
                >
                  Undo
                </Button>{:else}<Button
                  variant="text"
                  disabled={busy}
                  aria-label={`Skip for now: ${step.title}`}
                  onclick={() => change("skip", step.id)}
                >
                  Skip for now
                </Button>{/if}
              {#if pending && step.href}<Button variant={step.id === next ? "default" : "outline"} href={step.href}>
                  {actions[step.id] ?? "Open"}
                </Button>{:else if !step.href && (pending || open === step.id)}<Button
                  variant={step.id === next && open !== step.id ? "default" : "outline"}
                  aria-expanded={open === step.id}
                  aria-controls={`first-visit-${step.id}`}
                  onclick={() => (open = open === step.id ? "" : step.id)}
                >
                  {open === step.id ? "Close" : actions[step.id]}
                </Button>{/if}
            </div>
          </div>
          {#if !step.href}<div id={`first-visit-${step.id}`} class="step-body" hidden={open !== step.id}>
              {#if open === step.id && step.id === "apps"}{#await import("./ConnectCard.svelte") then { default: ConnectCard }}<ConnectCard
                    embedded
                  />{/await}
              {:else if open === step.id}{#await import("./StartingArtistsCard.svelte") then { default: StartingArtists }}<StartingArtists
                    embedded
                    onsaved={load}
                  />{/await}{/if}
            </div>{/if}
        </li>
      {/each}
    </ol>
  </section>
{/if}

<style>
  .first-visit {
    overflow: hidden;
    border: 1px solid var(--color-edge);
    border-radius: var(--radius-list);
    container-type: inline-size;
  }
  .first-visit > :global(.page-header) {
    padding: var(--space-3) var(--space-4);
  }
  ol {
    margin: 0;
    padding: 0;
    list-style: none;
  }
  li {
    border-top: 1px solid var(--color-edge);
  }
  .step {
    display: flex;
    min-height: 60px;
    align-items: center;
    gap: var(--space-3);
    padding: var(--space-2) var(--space-4);
  }
  .step-text {
    min-width: 0;
    flex: 1;
  }
  h3 {
    margin: 0;
    font-size: var(--text-sm);
    font-weight: 500;
  }
  p {
    max-width: 44rem;
    margin: 0;
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
    line-height: 1.5;
  }
  .step-actions {
    display: flex;
    flex: none;
    align-items: center;
    gap: var(--space-2);
  }
  /* A card of its own under the step's text, so its rows aren't mistaken for more steps. */
  .step-body {
    margin: 0 var(--space-4) var(--space-4) calc(28px + var(--space-3) + var(--space-4));
    border: 1px solid var(--color-edge);
    border-radius: var(--radius-list);
  }
  /* In a narrow card the buttons go under the text, lined up with it. */
  @container (max-width: 36rem) {
    .step {
      flex-wrap: wrap;
    }
    .step-actions {
      flex: 1 1 100%;
      flex-wrap: wrap;
      padding-left: calc(28px + var(--space-3));
    }
    .step-body {
      margin-left: var(--space-4);
    }
  }
</style>
