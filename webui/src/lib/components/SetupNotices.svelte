<!--
  What setup still needs from an administrator, at the top of Home: background access to a Subsonic library, the result
  of an automatic upgrade from version 2, or the next steps of setup itself.
-->
<script lang="ts">
  import type { OnboardingState } from "$lib/api";
  import PageHeader from "./patterns/PageHeader.svelte";
  import { Button } from "./ui/button";

  let { setup }: { setup: OnboardingState } = $props();

  // Home's setup banner: after an automatic upgrade, the import's result until it is looked at; otherwise how far setup got.
  const setupImportPending = $derived(
    Boolean(
      setup.migration?.needsReview ||
      (setup.migration?.completed &&
        (setup.steps ?? []).some(step => step.id === "legacy-environment" && step.state === "pending")),
    ),
  );
  const importedOn = $derived(
    setup.migration?.lastAppliedAt
      ? new Date(setup.migration.lastAppliedAt).toLocaleDateString(undefined, {
          day: "numeric",
          month: "long",
        })
      : "",
  );
  const setupStarted = $derived(
    (setup.steps ?? []).some(step => step.state !== "pending" && step.id !== "backend-identity"),
  );
</script>

{#if setup.libraryIndex?.state === "waiting_for_subsonic_access"}
  <!-- Background reads of a Subsonic library need one listener's stored sign-in; until then nothing is indexed. -->
  <section class="panel m-4 p-5" aria-label="Library index">
    <PageHeader
      title="Your Subsonic library isn't indexed yet"
      description={setup.libraryIndex.message ??
        "Allstarr needs one listener to allow Subsonic access before it can read the library in the background."}
    >
      {#snippet actions()}<Button href={setup.libraryIndex?.action?.href ?? "#/sources/accounts"}>
          Allow Subsonic access
        </Button>{/snippet}
    </PageHeader>
  </section>
{/if}
{#if !setup.completed}
  <section class="panel m-4 p-5" aria-label="Setup progress">
    {#if setupImportPending}
      <!-- An automatic upgrade imports version 2's settings before anyone signs in; this stays until the result is looked at. -->
      <PageHeader
        title="Your Allstarr 2 settings were brought over"
        description={(importedOn ? `Imported ${importedOn}. ` : "") +
          "Some accounts or playlists may be off until you sign in to them again. See what came over and what still needs you."}
      >
        {#snippet actions()}<Button href="#/settings/setup?step=legacy-environment">
            See what was imported
          </Button>{/snippet}
      </PageHeader>
    {:else}
      <PageHeader
        title={setupStarted ? "Continue setting up Allstarr" : "Set up Allstarr"}
        description={setupStarted ? "Your progress is saved. Next up:" : "Next up:"}
      >
        {#snippet status()}<ul class="m-0 list-none p-0 text-sm text-ink-muted">
            {#each (setup.steps ?? []).filter(step => step.state === "pending").slice(0, 3) as step}<li>
                {step.title} · {step.required ? "Required" : "Optional"}
              </li>{/each}
          </ul>{/snippet}
        {#snippet actions()}<Button href="#/settings/setup">
            {setupStarted ? "Continue setup" : "Start setup"}
          </Button>{/snippet}
      </PageHeader>
    {/if}
  </section>
{/if}
