<script lang="ts">
  import { tick, untrack } from "svelte";
  import { ExternalLink } from "@lucide/svelte";
  import {
    ApiError,
    extensions,
    sources,
    type ProviderAccount,
    type ExtensionPackage,
    type ExtensionSession,
  } from "$lib/api";
  import AccountAccessDialog from "$lib/components/AccountAccessDialog.svelte";
  import { sharingDescription } from "$lib/sources";
  import { AlertDialog } from "$lib/components/ui/alert-dialog";
  import { Badge } from "$lib/components/ui/badge";
  import { Button, buttonVariants } from "$lib/components/ui/button";
  import { renewalFailureText, sessionReasonText, sessionSummary, verificationHost } from "$lib/extensions";

  let { item, onchanged }: { item: ExtensionPackage; onchanged: () => Promise<void> } = $props();

  let session = $state<ExtensionSession | null>(null);
  let loadFailed = $state(false);
  let accounts = $state<ProviderAccount[]>([]);
  let users = $state<{ id: string; displayName: string }[]>([]);
  let accountId = $state("");
  let accessOpen = $state(false);
  const selectedAccount = $derived(accounts.find(account => account.id === accountId) ?? null);
  let busy = $state<"" | "start" | "grant" | "clear">("");
  let grant = $state("");
  let message = $state("");
  let problem = $state("");
  let confirmOpen = $state(false);
  let startButton = $state<HTMLElement | null>(null);
  let verificationLink = $state<HTMLElement | null>(null);
  let signOutButton = $state<HTMLElement | null>(null);

  const titleId = $derived(`extension-session-${item.id}`);
  const grantId = $derived(`extension-session-grant-${item.id}`);
  const summary = $derived(session ? sessionSummary(session) : null);
  const host = $derived(verificationHost(session?.verificationUrl));
  const packageKey = $derived(`${item.id}:${item.revision}`);
  // While the sign-in helper can do it, it signs in; the verification page is for when it could not, or is off.
  const helper = $derived(session?.helper ?? null);
  const helperWorking = $derived(helper === "working" && session?.state !== "signed_in");

  $effect(() => {
    void packageKey;
    untrack(() => void load(item));
  });

  // Look again every few seconds while the helper works, for up to three minutes.
  $effect(() => {
    if (!helperWorking) return;
    let checks = 0;
    const timer = setInterval(() => {
      if (++checks > 36 || busy) {
        if (checks > 36) clearInterval(timer);
        return;
      }
      void refreshSession();
    }, 5000);
    return () => clearInterval(timer);
  });

  async function refreshSession() {
    try {
      const next = await extensions.session(item, accountId || undefined);
      const signedIn = next.state === "signed_in" && session?.state !== "signed_in";
      session = next;
      if (signedIn) {
        message = "Signed in by the sign-in helper.";
        await onchanged();
      }
    } catch {
      /* the next look tries again */
    }
  }

  async function load(target: ExtensionPackage) {
    try {
      const available = await sources.accounts();
      accounts = available.accounts.filter(account => account.providerId === target.extensionId);
      users = available.audienceUsers ?? [];
      // Each signed extension has one connection; the server picks it.
      session = await extensions.session(target);
      accountId = session.accountId ?? "";
      loadFailed = false;
    } catch {
      loadFailed = true;
    }
  }

  async function accessSaved(value: string) {
    message = value;
    await load(item);
    await onchanged();
  }

  async function act(
    kind: "start" | "grant" | "clear",
    operation: () => Promise<ExtensionSession>,
    success: (next: ExtensionSession) => string,
  ) {
    if (busy) return false;
    const before = session?.state;
    busy = kind;
    message = "";
    problem = "";
    try {
      const next = await operation();
      session = next;
      if (next.reasonCode) problem = sessionReasonText(next.reasonCode);
      else message = success(next);
      await onchanged();
      return !next.reasonCode;
    } catch (cause) {
      if (cause instanceof ApiError && [404, 409].includes(cause.status)) {
        problem =
          "This extension changed while you were signing in. The latest version is shown; start sign-in again if it's still needed.";
        await onchanged();
      } else {
        problem = cause instanceof Error ? cause.message : "Sign-in could not be updated. Try again.";
      }
      return false;
    } finally {
      busy = "";
      if (session?.state !== before) await focusCurrentStep();
    }
  }

  async function focusCurrentStep() {
    await tick();
    (session?.state === "verification_pending"
      ? (verificationLink ?? startButton)
      : session?.state === "signed_in"
        ? signOutButton
        : startButton
    )?.focus();
  }

  function start(manual = false) {
    return act(
      "start",
      () => extensions.startSession(item, accountId || undefined, manual),
      next =>
        next.state === "signed_in"
          ? "Sign-in restored."
          : next.state === "verification_pending"
            ? "Verification started. Open the verification page to continue."
            : "The sign-in helper is signing in.",
    );
  }

  async function complete(event: SubmitEvent) {
    event.preventDefault();
    const value = grant.trim();
    if (!value) {
      message = "";
      problem = sessionReasonText("grant_required");
      return;
    }
    if (
      await act(
        "grant",
        () => extensions.completeSession(item, value, accountId || undefined),
        () => "Signed in.",
      )
    )
      grant = "";
  }

  function cancel() {
    grant = "";
    return act(
      "clear",
      () => extensions.clearSession(item, accountId || undefined),
      () => "Sign-in cancelled.",
    );
  }

  async function signOut() {
    if (
      await act(
        "clear",
        () => extensions.clearSession(item, accountId || undefined),
        () => "Signed out.",
      )
    )
      confirmOpen = false;
  }
</script>

<section class="extension-session" aria-labelledby={titleId} aria-busy={busy ? "true" : undefined}>
  <header>
    <span>
      <strong id={titleId}>Sign-in</strong>
      <small>
        {summary ? summary.detail : loadFailed ? "Sign-in status is unavailable right now." : "Checking sign-in…"}
      </small>
    </span>
    {#if summary}<Badge state={summary.badge}>{summary.label}</Badge>{/if}
  </header>
  {#if selectedAccount}
    <div class="extension-session-connection">
      <div class="extension-connection-row">
        <span>
          <strong>Who can use this sign-in</strong>
          <small>
            {selectedAccount.scope === "Shared"
              ? sharingDescription(selectedAccount)
              : `Only ${selectedAccount.ownerDisplayName ?? "its owner"} can use it.`}
          </small>
        </span>
        {#if selectedAccount.canChangeAudience}<Button
            size="sm"
            variant="secondary"
            onclick={() => (accessOpen = true)}
          >
            Change
          </Button>{/if}
      </div>
    </div>
  {/if}
  {#if problem}<p class="notice-error" role="alert">{problem}</p>{:else if message}<p
      class="extension-session-message"
      role="status"
    >
      {message}
    </p>{/if}
  {#if session?.lastRenewalFailure}<p class="notice-error" role="status">
      {renewalFailureText(session.lastRenewalFailure, session.expiresAt)}
    </p>{/if}

  {#if loadFailed && !session}
    <div class="extension-session-actions">
      <Button size="sm" variant="secondary" onclick={() => void load(item)}>Check again</Button>
    </div>
  {:else if session?.state === "verification_pending"}
    <ol class="extension-session-steps">
      <li>
        {#if host}
          <Button
            bind:ref={verificationLink}
            size="sm"
            href={session.verificationUrl ?? undefined}
            target="_blank"
            rel="noopener noreferrer"
          >
            Open verification page<ExternalLink aria-hidden="true" />
          </Button>
          <small>Opens {host} in a new tab.</small>
        {:else}
          <small>The verification page isn't available. Start again to get a new link.</small>
        {/if}
      </li>
      <li>
        <form onsubmit={event => void complete(event)}>
          <label for={grantId}>Sign-in link or code</label>
          <input
            id={grantId}
            bind:value={grant}
            autocomplete="off"
            autocapitalize="off"
            spellcheck="false"
            maxlength="16384"
            placeholder="Paste what the verification page shows"
          />
          <Button type="submit" size="sm" disabled={Boolean(busy)}>
            {busy === "grant" ? "Completing…" : "Complete sign-in"}
          </Button>
        </form>
      </li>
    </ol>
    <div class="extension-session-actions">
      <Button
        bind:ref={startButton}
        size="sm"
        variant="secondary"
        disabled={Boolean(busy)}
        onclick={() => void start()}
      >
        {busy === "start" ? "Starting…" : "Get a new link"}
      </Button>
      <Button size="sm" variant="outline" disabled={Boolean(busy)} onclick={() => void cancel()}>
        {busy === "clear" ? "Cancelling…" : "Cancel sign-in"}
      </Button>
    </div>
  {:else if session?.state === "signed_in"}
    <div class="extension-session-actions">
      <Button
        bind:ref={signOutButton}
        size="sm"
        variant="secondary"
        disabled={Boolean(busy)}
        onclick={() => {
          problem = "";
          confirmOpen = true;
        }}
      >
        Sign out
      </Button>
    </div>
  {:else if session && helperWorking}
    <p class="extension-session-message" role="status">
      Allstarr's sign-in helper is signing in. This usually takes under a minute.
    </p>
    <div class="extension-session-actions">
      <Button
        bind:ref={startButton}
        size="sm"
        variant="secondary"
        disabled={Boolean(busy)}
        onclick={() => void refreshSession()}
      >
        Check now
      </Button>
    </div>
  {:else if session && helper === "failed"}
    <p class="notice-error" role="status">
      The sign-in helper couldn't complete the sign-in. Try it again, or verify by hand.
    </p>
    <div class="extension-session-actions">
      <Button bind:ref={startButton} size="sm" disabled={Boolean(busy)} onclick={() => void start()}>
        {busy === "start" ? "Starting…" : "Try the helper again"}
      </Button>
      <Button size="sm" variant="outline" disabled={Boolean(busy)} onclick={() => void start(true)}>
        Verify by hand
      </Button>
    </div>
  {:else if session}
    <div class="extension-session-actions">
      <Button bind:ref={startButton} size="sm" disabled={Boolean(busy)} onclick={() => void start()}>
        {busy === "start"
          ? "Starting…"
          : session.state === "expired"
            ? "Reconnect"
            : helper
              ? "Sign in"
              : "Start verification"}
      </Button>
    </div>
  {/if}
</section>

<AlertDialog.Root bind:open={confirmOpen}>
  <AlertDialog.Portal>
    <AlertDialog.Overlay class="dialog-overlay" /><AlertDialog.Content class="confirm-dialog">
      <AlertDialog.Title>Sign out of {item.displayName}?</AlertDialog.Title>
      <AlertDialog.Description>
        The extension stops using its service until you complete verification again. Its installation, permissions and
        Source accounts stay as they are.
      </AlertDialog.Description>
      {#if problem}<p class="notice-error" role="alert">{problem}</p>{/if}
      <footer class="dialog-actions">
        <AlertDialog.Cancel class={buttonVariants({ variant: "text" })} disabled={Boolean(busy)}>
          Cancel
        </AlertDialog.Cancel><Button variant="destructive" disabled={Boolean(busy)} onclick={() => void signOut()}>
          {busy === "clear" ? "Signing out…" : "Sign out"}
        </Button>
      </footer>
    </AlertDialog.Content>
  </AlertDialog.Portal>
</AlertDialog.Root>

<AccountAccessDialog bind:open={accessOpen} account={selectedAccount} {users} onSaved={accessSaved} />
