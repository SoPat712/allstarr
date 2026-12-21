<script lang="ts">
  import { onMount } from "svelte";
  import { setupAccess, type FileVerification } from "$lib/api";
  import { Button } from "$lib/components/ui/button";
  import { countLabel } from "$lib/count-label";
  import Notice from "$lib/components/patterns/Notice.svelte";
  import PageHeader from "$lib/components/patterns/PageHeader.svelte";
  let status = $state<FileVerification | null>(null),
    csrf = $state(""),
    error = $state(""),
    busy = $state(false),
    message = $state(""),
    verifyFailed = $state(false);
  async function load() {
    try {
      const response = await setupAccess.files();
      status = response.settings;
      csrf = response.csrfToken;
      error = "";
    } catch (cause) {
      verifyFailed = false;
      error =
        cause instanceof Error
          ? cause.message
          : "Saved-file verification is unavailable. Check the data folder and retry.";
    }
  }
  async function verify() {
    busy = true;
    error = "";
    try {
      message = (await setupAccess.verify(csrf)).message;
      await load();
    } catch (cause) {
      verifyFailed = true;
      error = cause instanceof Error ? cause.message : "Verification could not be queued. Check the mount and retry.";
    } finally {
      busy = false;
    }
  }
  onMount(() => {
    void load();
    const timer = setInterval(() => {
      if (status?.pending) void load();
    }, 5000);
    return () => clearInterval(timer);
  });
</script>

<article class="settings-card verification-card" aria-label="Saved-file verification">
  <PageHeader
    level={3}
    title="Saved-file verification"
    description="Kept and downloaded songs are checked where they are. Nothing is moved, retagged or deleted."
  />
  {#if status}<p class="settings-impact" role="status">
      {status.pending
        ? "Checking saved files. Follow progress in Activity."
        : status.needsReview
          ? "Some saved files changed or went missing. Put the original files back where they were, then verify again."
          : status.verifiedAt
            ? "Saved files checked."
            : status.files
              ? "No check is waiting."
              : ""}
      {status.files
        ? `${countLabel(status.files, "saved song")} recorded.`
        : "No kept or downloaded songs are recorded yet."}
    </p>{/if}
  {#if message}<p class="settings-impact" role="status">{message}</p>{/if}
  {#if error}<div class="card-notice"><Notice tone="error" urgent={verifyFailed}>{error}</Notice></div>{/if}
  <footer>
    <Button variant="secondary" disabled={busy || status?.pending || !status?.available} onclick={() => void verify()}>
      {busy ? "Queuing…" : "Verify saved files"}
    </Button><Button variant="secondary" href="#/activity">Open Activity</Button>{#if error}<Button
        variant="secondary"
        onclick={() => void load()}
      >
        Try again
      </Button>{/if}
  </footer>
</article>

<style>
  .verification-card > footer {
    display: flex;
    flex-wrap: wrap;
    gap: var(--space-2);
  }
</style>
