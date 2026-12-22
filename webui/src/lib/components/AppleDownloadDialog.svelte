<script lang="ts">
  import RefreshButton from "$lib/components/RefreshButton.svelte";
  import AdvancedFold from "$lib/components/patterns/AdvancedFold.svelte";
  import AppDialog from "$lib/components/patterns/AppDialog.svelte";
  import Field from "$lib/components/patterns/Field.svelte";
  import InlineLoading from "$lib/components/patterns/InlineLoading.svelte";
  import Notice from "$lib/components/patterns/Notice.svelte";
  import { Button } from "$lib/components/ui/button";
  import { Input } from "$lib/components/ui/input";
  import { appleDownload, ApiError, normalizeResponse, type AppleDownloadStatus } from "$lib/api";
  import { docsUrl } from "$lib/docs";
  import { toast } from "$lib/toasts";
  import { diagnosticFailureMessage } from "$lib/diagnostics";

  let { open = $bindable(false), onStatus }: { open: boolean; onStatus?: (status: AppleDownloadStatus) => void } =
    $props();
  let status = $state<AppleDownloadStatus | null>(null);
  let checked = $state(false);
  let packageFile = $state<File | null>(null);
  let upload = $state<{ message?: string; fileName?: string; sizeBytes?: number } | null>(null);
  let username = $state("");
  let password = $state("");
  let code = $state("");
  let action = $state("");
  let error = $state("");
  let advanced = $state(false);
  let request = 0;
  const loginState = $derived(
    String(status?.login_state || status?.account?.state || "")
      .toLowerCase()
      .replaceAll("-", "_"),
  );
  const awaiting2fa = $derived(
    ["awaiting_2fa", "awaiting2fa", "needs_2fa", "2fa_required", "two_factor_required"].includes(loginState),
  );
  const gatewayReady = $derived(Boolean(status?.staged && status?.daemon_running && status?.wrapper_healthy));
  const packageReady = $derived(Boolean(status?.staged || upload));

  async function load() {
    const current = ++request;
    try {
      const result = await appleDownload.status();
      if (current !== request) return;
      status = result;
      checked = true;
      advanced = !result.staged || !result.daemon_running || !result.wrapper_healthy;
      onStatus?.(result);
    } catch {
      if (current !== request) return;
      checked = true;
      error = "Apple Music setup could not be checked. Refresh status and try again.";
    }
  }
  async function run(name: string, operation: () => Promise<unknown>, message: string) {
    if (action) return;
    action = name;
    error = "";
    try {
      await operation();
      await load();
      if ((name === "login" || name === "2fa") && status?.logged_in) {
        open = false;
        toast.success("Signed in to Apple Music");
      } else toast.info(message);
    } catch (cause) {
      const details = cause instanceof ApiError ? (normalizeResponse(cause.details) as { error?: string }) : {};
      error = details.error?.includes("account_mismatch")
        ? diagnosticFailureMessage({ failureCode: details.error })
        : "Apple Music could not complete this step. Check the details you entered and try again.";
    } finally {
      action = "";
      password = "";
      code = "";
    }
  }
  async function uploadPackage() {
    if (!packageFile) return;
    await run(
      "upload",
      async () => {
        upload = await appleDownload.setup(packageFile!);
        packageFile = null;
      },
      "Package staged. Run the host install command next.",
    );
  }
  $effect(() => {
    if (open) {
      checked = false;
      status = null;
      error = "";
      void load();
    } else {
      request++;
      password = "";
      code = "";
    }
  });
</script>

<AppDialog
  bind:open
  size="lg"
  class="apple-download-dialog"
  title="Sign in to Apple Music"
  description="Use the same Apple account as your Media User Token. This sign-in enables playback, downloads and synced lyrics."
  closeLabel="Close Apple Music sign-in"
  busy={Boolean(action)}
>
  {#if !checked}
    <InlineLoading label="Checking setup" />
  {:else}
    {#if gatewayReady}
      {#if awaiting2fa}
        <form
          class="apple-manager-form"
          onsubmit={event => {
            event.preventDefault();
            void run(
              "2fa",
              () => appleDownload.submit2fa(code),
              "2FA code submitted. Refresh status if sign-in is still pending.",
            );
          }}
        >
          <Field label="2FA code">
            {#snippet children({ id, describedby, invalid })}<Input
                {id}
                aria-describedby={describedby}
                {invalid}
                bind:value={code}
                inputmode="numeric"
                autocomplete="one-time-code"
                required
              />{/snippet}
          </Field>
          <Button type="submit" disabled={Boolean(action)}>Submit 2FA</Button>
        </form>
      {:else if !status?.logged_in}
        <form
          class="apple-manager-form"
          onsubmit={event => {
            event.preventDefault();
            void run(
              "login",
              () => appleDownload.login(username, password),
              "Sign-in submitted. Enter your 2FA code if requested.",
            );
          }}
        >
          <Field label="Apple ID">
            {#snippet children({ id, describedby, invalid })}<Input
                {id}
                aria-describedby={describedby}
                {invalid}
                bind:value={username}
                autocomplete="username"
                required
              />{/snippet}
          </Field>
          <Field label="Password">
            {#snippet children({ id, describedby, invalid })}<Input
                {id}
                aria-describedby={describedby}
                {invalid}
                bind:value={password}
                type="password"
                autocomplete="current-password"
                required
              />{/snippet}
          </Field>
          <Button type="submit" disabled={Boolean(action)}>
            {action === "login" ? "Signing in…" : "Sign in"}
          </Button>
        </form>
      {:else}
        <Notice tone="ok" title="Signed in to Apple Music">
          {status?.account?.maskedIdentifier || "The playback session is ready."}
        </Notice>
      {/if}
    {/if}
    <AdvancedFold label="Advanced setup" placement="flush" bind:open={advanced}>
      <div class="apple-advanced-body">
        <p>
          Gateway: {gatewayReady ? "Running" : "Not set up"}. Package: {packageReady ? "Installed" : "Missing"}.
        </p>
        {#if !packageReady}
          <form
            class="apple-manager-form"
            onsubmit={event => {
              event.preventDefault();
              void uploadPackage();
            }}
          >
            <Field label="Apple Music package" help="Choose a legally obtained APK or APKM, up to 512 MB.">
              {#snippet children({ id, describedby, invalid })}<Input
                  {id}
                  aria-describedby={describedby}
                  {invalid}
                  type="file"
                  accept=".apk,.apkm,application/vnd.android.package-archive"
                  required
                  onchange={event => (packageFile = event.currentTarget.files?.[0] ?? null)}
                />{/snippet}
            </Field>
            <Button type="submit" disabled={!packageFile || Boolean(action)}>Upload package</Button>
          </form>
        {:else if !gatewayReady}
          <section class="apple-host-action">
            <strong>{upload?.fileName || "Apple Music package"} is staged</strong>
            <p>
              Run this on the Docker host, in a copy of Allstarr's repository. It verifies the package, builds the
              gateway and starts it.
            </p>
            <code>./allstarr.sh enable apple</code>
            <a
              href={docsUrl("operations/apple-download-provider.md#build-the-gateway")}
              target="_blank"
              rel="noreferrer"
            >
              What to do if you installed with one file
            </a>
          </section>
        {:else}<p>
            The gateway is already installed. API contract: {status?.api_version || "Not discovered"}.
          </p>{/if}
      </div>
    </AdvancedFold>
  {/if}
  {#if error}<Notice tone="error" urgent>{error}</Notice>{/if}
  {#snippet footer()}
    <Button variant="secondary" href="#/sources/services/apple-musickit" onclick={() => (open = false)}>
      Provider settings
    </Button>
    <RefreshButton disabled={Boolean(action)} onrefresh={() => load()} label="Refresh status" />
  {/snippet}
</AppDialog>

<style>
  .apple-advanced-body {
    display: grid;
    gap: var(--space-3);
    padding-block: var(--space-3);
  }
  .apple-advanced-body > p {
    margin: 0;
  }
</style>
