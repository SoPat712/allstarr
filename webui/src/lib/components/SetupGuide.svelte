<script lang="ts">
  import { countLabel } from "$lib/count-label";
  import { tick } from "svelte";
  import { matchReview, onboarding, playlistLinks, settings, type OnboardingState } from "$lib/api";
  import { humanize } from "$lib/sources";
  import { Button } from "$lib/components/ui/button";
  import { Badge } from "$lib/components/ui/badge";
  import { ChevronDown } from "@lucide/svelte";
  import EnvMigrationCard from "$lib/components/EnvMigrationCard.svelte";
  import StorageVerificationCard from "$lib/components/StorageVerificationCard.svelte";
  import ExtensionCatalogOffer from "$lib/components/ExtensionCatalogOffer.svelte";
  let {
    state: guideState,
    onChanged,
    embedded = false,
  }: { state: OnboardingState; onChanged: (value: OnboardingState) => void; embedded?: boolean } = $props();
  // A link such as Activity's import report can open one step: #/settings/setup?step=legacy-environment.
  const linkedStep =
    typeof window === "undefined"
      ? ""
      : (new URLSearchParams(window.location.hash.split("?", 2)[1] ?? "").get("step") ?? "");
  let selected = $state(linkedStep),
    busy = $state(false),
    error = $state("");
  let showAll = $state(false);
  // On a phone the list of steps folds away so the step itself comes first.
  let stepsOpen = $state(false);
  let heading: HTMLHeadingElement | undefined = $state();
  const steps = $derived(guideState.steps ?? []);
  // Someone upgrading from version 2 starts on the import: before it, to run it (it also saves the media-server
  // connection); after an automatic import, to see what came over until they mark it reviewed.
  const upgrade = $derived(
    guideState.migration?.sourcePresent || guideState.migration?.completed
      ? steps.find(step => step.id === "legacy-environment" && step.state === "pending")
      : undefined,
  );
  // Only the upgrade guide has a step about the older version's files; a new installation gets the short guide.
  const newInstall = $derived(!steps.some(step => step.id === "deployment"));
  const nextStep = $derived(upgrade ?? steps.find(step => step.state === "pending"));
  const current = $derived(steps.find(step => step.id === selected) ?? nextStep ?? steps[0]);
  // The import step needs the administrator while the automatic import holds things back for them.
  const importWaits = $derived(Boolean(guideState.migration?.waitingForAdministrator?.length));
  const stepNote = (step: NonNullable<OnboardingState["steps"]>[number]) =>
    step.id === "legacy-environment" && importWaits
      ? "Needs you"
      : step.state === "reviewed"
        ? "Reviewed"
        : step.state === "skipped"
          ? "Skipped"
          : step.required
            ? "Required"
            : "Optional";
  const indexWaits = $derived(guideState.libraryIndex?.state === "waiting_for_subsonic_access");
  // Each step's button names the page it opens.
  const destinations: Record<string, string> = {
    "#/sources/services": "Sources",
    "#/sources/accounts": "Accounts",
    "#/sources/services/apple-musickit": "Apple downloads",
    "#/settings": "Settings",
    "#/settings/people": "People and sign-in",
    "#/settings/apps": "Apps",
    "#/settings/quality": "Sound quality",
    "#/settings/sources": "Music sources",
    "#/settings/backups": "Backups",
    "#/settings/health": "Health",
    "#/library/playlists": "Playlists",
    "#/library/matches": "Matches",
    "#/library/kept": "Kept songs",
  };
  // A step whose address is not listed (an older alias) still gets its page's name.
  const stepDestinations: Record<string, string> = {
    sources: "Sources",
    "routing-quality": "Sound quality",
    playlists: "Playlists",
    matching: "Matches",
    "lyrics-kept": "Music sources",
    scrobbling: "Accounts",
    listeners: "People and sign-in",
    apps: "Apps",
    apple: "Apple downloads",
    "original-media": "Kept songs",
    deployment: "Backups",
  };
  // A step about one thing on a wider page names that thing.
  const stepActions: Record<string, string> = { "lyrics-kept": "Choose lyrics sources" };
  const openLabel = (href: string) => {
    if (current && stepActions[current.id]) return stepActions[current.id];
    const page = destinations[href] ?? (current ? stepDestinations[current.id] : undefined);
    return page ? `Open ${page}` : "Open this page";
  };
  // The review steps say so when there is nothing to review yet; each count is read once, when its step opens.
  let playlistCount = $state<number | null>(null),
    matchCount = $state<number | null>(null);
  // After an upgrade, the steps that hold what the import left off say so: paused playlists, accounts that are off.
  let pausedPlaylists = $state<string[]>([]),
    accountsOff = $state<string[]>([]);
  const scrobblers = new Set(["lastfm", "listenbrainz"]);
  const counted = new Set<string>();
  $effect(() => {
    const id = current?.id;
    if (!id || counted.has(id)) return;
    if (id === "playlists") {
      counted.add(id);
      void playlistLinks
        .list()
        .then(value => {
          playlistCount = value.playlistLinks?.length ?? null;
          pausedPlaylists = (value.playlistLinks ?? []).filter(link => !link.enabled).map(link => link.name);
        })
        .catch(() => {});
    }
    if ((id === "sources" || id === "scrobbling") && guideState.migration?.completed && !counted.has("accounts")) {
      counted.add("accounts");
      void settings
        .migrationStatus()
        .then(value => {
          accountsOff = (value.accountChecks ?? value.lastResult?.accountChecks ?? [])
            .filter(check => !check.enabled)
            .map(check => check.providerId.toLowerCase());
        })
        .catch(() => {});
    }
    if (id === "matching") {
      counted.add(id);
      void matchReview
        .list({ pageSize: 1 })
        .then(value => {
          matchCount = value.stats?.total ?? null;
        })
        .catch(() => {});
    }
  });
  const nothingToReview = $derived(
    current?.id === "playlists" && playlistCount === 0
      ? "There are no playlists yet, so there is nothing to review. Add one from Playlists whenever you like."
      : current?.id === "matching" && matchCount === 0
        ? "There are no matches to review yet. Allstarr matches the songs of each playlist you add."
        : "",
  );
  const names = (items: string[]) =>
    items.length < 3 ? items.join(" and ") : `${items.slice(0, -1).join(", ")} and ${items.at(-1)}`;
  const offHere = $derived(
    accountsOff.filter(id =>
      current?.id === "scrobbling" ? scrobblers.has(id) : current?.id === "sources" && !scrobblers.has(id),
    ),
  );
  const pendingHere = $derived(
    current?.id === "playlists" && pausedPlaylists.length
      ? `${countLabel(pausedPlaylists.length, "playlist is", "playlists are")} paused: ${names(pausedPlaylists.slice(0, 4))}${pausedPlaylists.length > 4 ? " and more" : ""}. Resume them from Playlists once their account works again.`
      : offHere.length
        ? `${names(offHere.map(id => humanize(id)))} ${offHere.length === 1 ? "was" : "were"} left off after the import. Sign in again from Accounts to switch ${offHere.length === 1 ? "it" : "them"} on.`
        : "",
  );
  async function save(action: string) {
    if (!current || busy) return;
    busy = true;
    error = "";
    try {
      // The step list already shows each step as reviewed or skipped, and any step can be opened again, so routine
      // progress needs no notification.
      let next = await onboarding.step(current.id, action, guideState.revision);
      // Reviewing the import step means its automatic result has been looked at.
      const importId = guideState.migration?.lastResult?.importId;
      if (current.id === "legacy-environment" && action === "review" && guideState.migration?.needsReview && importId)
        next = await onboarding.acknowledgeImport(importId).catch(() => next);
      // The last step reviewed or skipped finishes setup: there is nothing left to press "Finish" for.
      if (action !== "reset" && !next.completed && !(next.steps ?? []).some(step => step.state === "pending")) {
        onChanged(await onboarding.complete());
        window.location.hash = "#/";
        return;
      }
      onChanged(next);
      selected = next.steps?.find(step => step.state === "pending")?.id ?? current.id;
      await tick();
      heading?.focus();
    } catch (cause) {
      error = cause instanceof Error ? cause.message : "This step could not be saved. Reload the guide and retry.";
    } finally {
      busy = false;
    }
  }
  async function finish() {
    busy = true;
    error = "";
    try {
      onChanged(await onboarding.complete());
      window.location.hash = "#/";
    } catch (cause) {
      error = cause instanceof Error ? cause.message : "Setup could not be completed.";
    } finally {
      busy = false;
    }
  }
</script>

{#snippet subsonicAccess()}
  <div class="index-waiting" role="status">
    <p>
      <strong>Your Subsonic library isn't indexed yet.</strong>
      {guideState.libraryIndex?.message ??
        "Allstarr needs one listener to allow Subsonic access before it can read the library in the background."}
    </p>
    <Button variant="outline" href={guideState.libraryIndex?.action?.href ?? "#/sources/accounts"}>
      Allow Subsonic access
    </Button>
  </div>
{/snippet}
<section class="setup-guide" aria-labelledby="setup-title" class:embedded>
  <h3 id="setup-title" class="sr-only">Set up Allstarr</h3>
  {#if indexWaits}{@render subsonicAccess()}{/if}
  {#if embedded && !selected}
    <ol class="setup-overview settings-card" aria-label="Setup steps">
      {#each showAll ? steps : steps.slice(0, 7) as step, index (step.id)}
        <li class:current={nextStep?.id === step.id}>
          <span class="step-number">{step.state === "reviewed" ? "✓" : index + 1}</span>
          <div>
            <button type="button" class="step-title" onclick={() => (selected = step.id)}>
              {step.title}
            </button>{#if nextStep?.id === step.id}<small>{step.explanation}</small>{/if}
          </div>
          {#if nextStep?.id === step.id}<Button size="sm" onclick={() => (selected = step.id)}>
              Open
            </Button>{:else if step.state !== "pending"}<Badge tone={step.state === "reviewed" ? "success" : "neutral"}>
              {step.state === "reviewed" ? "Reviewed" : "Skipped"}
            </Badge>{:else}<small>{stepNote(step)}</small>{/if}
        </li>
      {/each}
      {#if steps.length > 7}<li class="more-steps">
          <Button variant="text" onclick={() => (showAll = !showAll)}>
            {showAll ? "Show fewer steps" : `Show ${countLabel(steps.length - 7, "more step")}`}
          </Button>
        </li>{/if}
    </ol>
  {:else}
    {#if embedded}<Button variant="text" onclick={() => (selected = "")}>Back to all steps</Button>{/if}
    <div class="setup-layout">
      <button
        type="button"
        class="steps-toggle settings-card"
        aria-expanded={stepsOpen}
        aria-controls="setup-step-list"
        onclick={() => (stepsOpen = !stepsOpen)}
      >
        <span>
          Step {steps.findIndex(step => step.id === current?.id) + 1} of {steps.length}<small>
            {stepsOpen ? "Hide the steps" : "All steps"}
          </small>
        </span><ChevronDown size={18} aria-hidden="true" class={stepsOpen ? "open" : ""} />
      </button>
      <nav id="setup-step-list" class="settings-card setup-steps" class:folded={!stepsOpen} aria-label="Setup steps">
        {#each steps as step, index (step.id)}<button
            type="button"
            class:active={current?.id === step.id}
            aria-current={current?.id === step.id ? "step" : undefined}
            onclick={() => {
              selected = step.id;
              stepsOpen = false;
            }}
          >
            <span class="step-number">{step.state === "reviewed" ? "✓" : index + 1}</span><span>
              {step.title}<small>{stepNote(step)}</small>
            </span>
          </button>{/each}
      </nav>
      <div class="setup-content settings-stack">
        {#if current}
          <header>
            <p class="step-count">Step {steps.findIndex(step => step.id === current.id) + 1} of {steps.length}</p>
            <h3 bind:this={heading} tabindex="-1">{current.title}</h3>
            <p class="settings-muted">
              {current.id === "backend-identity"
                ? "Your apps reach your media server through Allstarr. Nothing in your library is moved."
                : current.explanation}
            </p>
            {#if nothingToReview}<p class="nothing-to-review">{nothingToReview}</p>{/if}{#if pendingHere}<p
                class="nothing-to-review"
                role="status"
              >
                {pendingHere}
              </p>{/if}
          </header>
          {#if current.id === "legacy-environment"}<EnvMigrationCard />
          {:else if current.id === "backend-identity"}
            {#await import("./SetupMediaServerStep.svelte") then { default: MediaServer }}<MediaServer />{/await}
          {:else if current.id === "apps"}
            {#await import("./SetupAppsStep.svelte") then { default: Apps }}<Apps />{/await}
          {:else if current.id === "original-media"}<StorageVerificationCard />
          {:else if current.id === "deployment"}{#await import("./UpgradeChecklist.svelte") then { default: UpgradeChecklist }}<UpgradeChecklist
              />{/await}
          {:else if current.id === "sources"}<ExtensionCatalogOffer /><Button
              variant="outline"
              href={current.href ?? "#/sources/services"}
            >
              {openLabel(current.href ?? "#/sources/services")}
            </Button>
          {:else if current.id === "routing-quality"}<div class="step-links">
              <!-- The order lives on Music sources and the quality on Sound quality: the step covers both. -->
              <Button variant="outline" href="#/settings/sources">Open Music sources</Button><Button
                variant="outline"
                href={current.href ?? "#/settings/quality"}
              >
                {openLabel(current.href ?? "#/settings/quality")}
              </Button>
            </div>
          {:else if current.href}<Button variant="outline" href={current.href}>{openLabel(current.href)}</Button>{/if}
          <div class="step-actions">
            <span class="settings-muted">Progress saves for your account.</span>
            <div>
              {#if current.state === "pending"}{#if !current.required}<Button
                    variant="text"
                    disabled={busy}
                    onclick={() => save("skip")}
                  >
                    Skip for now
                  </Button>{/if}<Button disabled={busy} onclick={() => save("review")}>Continue</Button>
              {:else}{#if !current.required}<Button variant="text" disabled={busy} onclick={() => save("reset")}>
                    Review again later
                  </Button>{/if}<Button disabled={busy} onclick={() => save("review")}>Continue</Button>{/if}
            </div>
          </div>
        {/if}
      </div>
    </div>
  {/if}
  {#if error}{#await import("./patterns/ErrorState.svelte") then { default: ErrorState }}<ErrorState
        administrator
        title="This step could not be saved"
        detail={error}
        onretry={async () => {
          try {
            onChanged(await onboarding.status());
            error = "";
          } catch {
            error = "Setup is unavailable. Try again.";
          }
        }}
      />{/await}{/if}
  {#if !guideState.completed}<footer class="setup-finish">
      <p>
        {newInstall
          ? "Sound quality, playlists, lyrics and listening history already have sensible defaults. Change them any time in Settings and Sources."
          : "Finishing marks the optional steps as skipped. You can come back any time."}
      </p>
      <Button variant="outline" disabled={busy} onclick={finish}>Finish setup</Button>{#if !embedded}<Button
          variant="text"
          href="#/"
        >
          Return to Home
        </Button>{/if}
    </footer>
  {:else if !embedded}<footer class="setup-finish">
      <p>Setup is finished. Any step can be opened again.</p>
      <Button variant="text" href="#/">Return to Home</Button>
    </footer>{/if}
</section>

<style>
  .setup-guide {
    display: grid;
    min-width: 0;
    gap: var(--space-4);
  }
  .setup-content h3 {
    margin: 0;
    color: var(--color-ink);
    font-size: var(--text-xl);
    font-weight: 600;
  }
  .setup-overview {
    margin: 0;
    padding: 0;
    list-style: none;
  }
  .setup-overview li {
    display: flex;
    min-width: 0;
    align-items: center;
    gap: var(--space-3);
    padding: var(--space-2) var(--space-4);
    border-bottom: 1px solid var(--color-edge);
  }
  .setup-overview li:last-child {
    border-bottom: 0;
  }
  .setup-overview li.current {
    background: var(--color-panel-raised);
  }
  .setup-overview li > div {
    flex: 1;
    min-width: 0;
  }
  .setup-overview small {
    display: block;
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
  }
  .step-title {
    min-height: 44px;
    border: 0;
    padding: 0;
    background: transparent;
    color: var(--color-ink);
    font-size: var(--text-sm);
    font-weight: 500;
    text-align: left;
    cursor: pointer;
  }
  .step-number {
    display: grid;
    width: 28px;
    height: 28px;
    flex: 0 0 auto;
    place-items: center;
    border-radius: 50%;
    background: var(--color-panel-raised);
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
  }
  .setup-layout {
    display: grid;
    grid-template-columns: minmax(170px, 1fr) minmax(0, 3fr);
    gap: var(--space-5);
    align-items: start;
  }
  .setup-steps {
    padding: var(--space-2);
  }
  .setup-steps button {
    display: flex;
    align-items: center;
    width: 100%;
    min-height: 48px;
    gap: var(--space-2);
    border: 0;
    padding: var(--space-2);
    border-radius: var(--radius-md);
    text-align: left;
    background: transparent;
    color: var(--color-ink);
    font-size: var(--text-sm);
    cursor: pointer;
  }
  .setup-steps button.active {
    background: var(--color-secondary);
    color: var(--color-secondary-foreground);
  }
  .setup-steps small {
    display: block;
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
  }
  .setup-content {
    min-width: 0;
  }
  .step-links {
    display: flex;
    flex-wrap: wrap;
    gap: var(--space-2);
  }
  .setup-content header {
    display: grid;
    gap: var(--space-2);
  }
  .setup-content p {
    margin: 0;
    font-size: var(--text-sm);
    line-height: 1.5;
  }
  .index-waiting {
    display: grid;
    gap: var(--space-3);
    justify-items: start;
    padding: var(--space-3) var(--space-4);
    border-radius: var(--radius-md);
    background: var(--color-panel-raised);
  }
  .index-waiting p {
    margin: 0;
  }
  .nothing-to-review {
    padding: var(--space-3) var(--space-4);
    border-radius: var(--radius-md);
    background: var(--color-panel-raised);
    color: var(--color-ink);
  }
  .step-count {
    color: var(--color-ink-muted);
    font-size: var(--text-xs) !important;
  }
  .step-actions,
  .setup-finish {
    display: flex;
    flex-wrap: wrap;
    gap: var(--space-3);
    align-items: center;
    justify-content: space-between;
  }
  .step-actions > div {
    display: flex;
    flex-wrap: wrap;
    gap: var(--space-2);
    margin-left: auto;
  }
  /* The note keeps a readable width; with three buttons beside it, the buttons move to their own line instead. */
  .step-actions > span,
  .setup-finish p {
    flex: 1 1 14rem;
    margin: 0;
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
  }
  .steps-toggle {
    display: none;
  }
  @media (max-width: 900px) {
    .setup-layout {
      grid-template-columns: minmax(0, 1fr);
      gap: var(--space-3);
    }
    .setup-steps {
      display: grid;
      grid-template-columns: repeat(2, minmax(0, 1fr));
    }
    .setup-steps.folded {
      display: none;
    }
    /* The folded list's button already says which step this is. */
    .step-count {
      display: none;
    }
    .steps-toggle {
      display: flex;
      align-items: center;
      justify-content: space-between;
      gap: var(--space-3);
      width: 100%;
      min-height: 56px;
      padding: var(--space-2) var(--space-4);
      border: 0;
      color: var(--color-ink);
      font: inherit;
      font-size: var(--text-sm);
      font-weight: 500;
      text-align: left;
      cursor: pointer;
    }
    .steps-toggle small {
      display: block;
      color: var(--color-ink-muted);
      font-size: var(--text-xs);
      font-weight: 400;
    }
    .steps-toggle :global(svg) {
      flex: none;
      transition: transform 160ms var(--ease-standard, ease);
    }
    .steps-toggle :global(svg.open) {
      transform: rotate(180deg);
    }
  }
  @media (prefers-reduced-motion: reduce) {
    .steps-toggle :global(svg) {
      transition: none;
    }
  }
</style>
