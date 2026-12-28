<script lang="ts">
  import { tick, untrack } from "svelte";
  import { ExternalLink } from "@lucide/svelte";
  import { ApiError, extensions, type ExtensionPackage, type ExtensionSession } from "$lib/api";
  import { Button } from "$lib/components/ui/button";
  import { Input } from "$lib/components/ui/input";
  import ConfirmDialog from "$lib/components/ConfirmDialog.svelte";
  import Field from "$lib/components/patterns/Field.svelte";
  import InlineLoading from "$lib/components/patterns/InlineLoading.svelte";
  import Notice from "$lib/components/patterns/Notice.svelte";
  import { formatLocalTime } from "$lib/dates";
  import { renewalFailureText, sessionReasonText, supporterText, verificationHost } from "$lib/extension-sign-in";
  import { sessionSummary } from "$lib/extensions";

  // The sign-in of one extension connection, shown inside that connection's account card: its state in a sentence and
  // the one action it needs. Who can use the connection lives on the card itself.
  let {
    item,
    accountId = "",
    canManage = true,
    onchanged,
  }: { item: ExtensionPackage; accountId?: string; canManage?: boolean; onchanged: () => Promise<void> } = $props();

  let session = $state<ExtensionSession | null>(null);
  let loadFailed = $state(false);
  let busy = $state<"" | "start" | "grant" | "clear" | "send" | "code">("");
  let grant = $state("");
  let message = $state("");
  let problem = $state("");
  let confirmOpen = $state(false);
  let startButton = $state<HTMLElement | null>(null);
  let verificationLink = $state<HTMLElement | null>(null);
  let signOutButton = $state<HTMLElement | null>(null);
  // A supporter's sign-in: their email, then the code the service sends there. The connection can be signed in meanwhile.
  let emailOpen = $state(false);
  let email = $state("");
  let code = $state("");
  let emailField = $state<HTMLInputElement | null>(null);
  let codeField = $state<HTMLInputElement | null>(null);
  let now = $state(Date.now());
  // The service's own page for it, while its steps are open; for when the code can't be had here.
  let supporterPage = $state("");
  let supporterLink = $state<HTMLElement | null>(null);
  let supporterButton = $state<HTMLElement | null>(null);

  const titleId = $derived(`extension-session-${item.id}-${accountId}`);
  const summary = $derived(session ? sessionSummary(session) : null);
  const host = $derived(verificationHost(session?.verificationUrl));
  const packageKey = $derived(`${item.id}:${item.revision}:${accountId}`);
  // While the sign-in helper can do it, it signs in; the verification page is for when it could not, or is off.
  const helper = $derived(session?.helper ?? null);
  const helperWorking = $derived(helper === "working" && session?.state !== "signed_in");
  const retryAt = $derived(helperWorking ? (session?.helperRetryAt ?? null) : null);

  const awaited = $derived(session?.supporter?.code ?? null);
  const kept = $derived(session?.supporter?.email ?? "");
  const resendIn = $derived(awaited ? Math.max(0, Math.ceil((Date.parse(awaited.resendAt) - now) / 1000)) : 0);

  $effect(() => {
    if (!awaited) return;
    now = Date.now();
    const timer = setInterval(() => (now = Date.now()), 1000);
    return () => clearInterval(timer);
  });

  $effect(() => {
    void packageKey;
    untrack(() => void load(item));
  });

  // Look again every few seconds while the helper works, for up to three minutes. A try that waits is left alone till then.
  $effect(() => {
    if (!helperWorking) return;
    const from = retryAt ? Date.parse(retryAt) : 0;
    let checks = 0;
    const timer = setInterval(() => {
      if (Date.now() < from) return;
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
      session = await extensions.session(target, accountId || undefined);
      loadFailed = false;
    } catch {
      loadFailed = true;
    }
  }

  async function act(
    kind: "start" | "grant" | "clear" | "send" | "code",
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
      () => extensions.startSession(item, accountId || undefined, manual ? "manual" : undefined),
      next =>
        next.state === "signed_in"
          ? "Sign-in restored."
          : next.state === "verification_pending"
            ? "Verification started. Open the verification page to continue."
            : // The step below says what the helper is doing.
              "",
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

  async function openEmail() {
    message = "";
    problem = "";
    emailOpen = true;
    await tick();
    emailField?.focus();
  }

  async function closeEmail() {
    emailOpen = false;
    email = "";
    code = "";
    await tick();
    supporterButton?.focus();
  }

  async function sendCode(event?: SubmitEvent) {
    event?.preventDefault();
    const value = email.trim();
    if (!awaited && !kept && !value.includes("@")) {
      message = "";
      problem = sessionReasonText("supporter_email_required");
      return;
    }
    const sent = await act(
      "send",
      () => extensions.sendSupporterCode(item, value || undefined, accountId || undefined),
      () => "",
    );
    if (!sent) return;
    code = "";
    await tick();
    codeField?.focus();
  }

  async function completeCode(event: SubmitEvent) {
    event.preventDefault();
    if (!/\d/.test(code)) {
      message = "";
      problem = sessionReasonText("supporter_code_required");
      return;
    }
    const done = await act(
      "code",
      () => extensions.completeSupporterCode(item, code, accountId || undefined),
      () => "Signed in as a supporter.",
    );
    if (!done) return;
    if (!session?.supporter?.active) {
      message = "";
      problem = "Signed in, but the service didn't say you're a supporter. Check that it's the email you donate with.";
    }
    await closeEmail();
  }

  async function cancelCode(forget = false) {
    const cancelled = await act(
      "clear",
      () => extensions.cancelSupporterCode(item, forget, accountId || undefined),
      () => (forget ? "Email forgotten." : "Sign-in cancelled."),
    );
    if (cancelled) await closeEmail();
  }

  async function startSupporter() {
    const opened = await act(
      "start",
      () => extensions.startSession(item, accountId || undefined, "supporter"),
      () => "",
    );
    if (!opened || !session?.verificationUrl) return;
    grant = "";
    emailOpen = false;
    supporterPage = session.verificationUrl;
    await tick();
    supporterLink?.focus();
  }

  async function completeSupporter(event: SubmitEvent) {
    event.preventDefault();
    const value = grant.trim();
    if (!value) {
      message = "";
      problem = sessionReasonText("grant_required");
      return;
    }
    if (
      !(await act(
        "grant",
        () => extensions.completeSession(item, value, accountId || undefined),
        () => "Signed in as a supporter.",
      ))
    )
      return;
    grant = "";
    supporterPage = "";
    if (!session?.supporter?.active) {
      message = "";
      problem =
        "Signed in, but the service didn't say you're a supporter. Pick the email option on its page and try again.";
    }
    await tick();
    supporterButton?.focus();
  }

  async function closeSupporter() {
    grant = "";
    supporterPage = "";
    await tick();
    supporterButton?.focus();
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
  <div class="extension-session-state">
    <strong id={titleId}>Sign-in</strong>
    {#if summary || loadFailed}<span>
        {summary ? `${summary.label}. ${summary.detail}` : "Sign-in status is unavailable right now."}
      </span>{:else}<InlineLoading label="Checking sign-in" />{/if}
  </div>
  {#if problem}<Notice tone="error" urgent>{problem}</Notice>{:else if message}<Notice tone="ok">{message}</Notice>{/if}
  {#if session?.lastRenewalFailure}<Notice tone="warn">
      {renewalFailureText(session.lastRenewalFailure, session.expiresAt)}
    </Notice>{/if}

  {#if loadFailed && !session}
    <div class="extension-session-actions">
      <Button size="sm" variant="secondary" onclick={() => void load(item)}>Try again</Button>
    </div>
  {:else if !canManage}
    <!-- Only someone who manages this connection signs it in. -->
  {:else if supporterPage}
    <ol class="extension-session-steps">
      <li>
        <Button bind:ref={supporterLink} size="sm" href={supporterPage} target="_blank" rel="noopener noreferrer">
          Open sign-in page<ExternalLink aria-hidden="true" />
        </Button>
        <small>
          Pick “Verify with your supporter email” there and enter the code it sends you.
        </small>
      </li>
      <li>
        <form onsubmit={event => void completeSupporter(event)}>
          <Field label="Link from that page" class="grant-field">
            {#snippet children({ id, describedby })}<Input
                {id}
                aria-describedby={describedby}
                bind:value={grant}
                autocomplete="off"
                autocapitalize="off"
                spellcheck="false"
                maxlength={16384}
                placeholder="It shows up a few seconds after the code"
              />{/snippet}
          </Field>
          <Button type="submit" size="sm" disabled={Boolean(busy)}>
            {busy === "grant" ? "Signing in…" : "Finish"}
          </Button>
        </form>
      </li>
    </ol>
    <div class="extension-session-actions">
      <Button size="sm" variant="outline" disabled={Boolean(busy)} onclick={() => void closeSupporter()}>Cancel</Button>
    </div>
  {:else if awaited || emailOpen}
    <!-- The supporter's steps below take the place of the others. -->
  {:else if session?.state === "verification_pending"}
    <!-- The helper opens a verification of its own while it works, so these steps are only for when it can't. -->
    {#if helperWorking}<p class="extension-session-message" role="status">
        Allstarr's sign-in helper is working on this verification. You only need the steps below if it can't finish.
      </p>{/if}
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
          <Field label="Sign-in link or code" class="grant-field">
            {#snippet children({ id, describedby })}<Input
                {id}
                aria-describedby={describedby}
                bind:value={grant}
                autocomplete="off"
                autocapitalize="off"
                spellcheck="false"
                maxlength={16384}
                placeholder="Paste what the verification page shows"
              />{/snippet}
          </Field>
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
    {#if retryAt}<Notice tone="warn">
        The service turned the last try down. Allstarr's sign-in helper tries again at {formatLocalTime(retryAt)}.
      </Notice>{:else}<Notice>Allstarr's sign-in helper is signing in. This usually takes under a minute.</Notice>{/if}
    <div class="extension-session-actions">
      <Button
        bind:ref={startButton}
        size="sm"
        variant="secondary"
        disabled={Boolean(busy)}
        onclick={() => void refreshSession()}
      >
        Refresh
      </Button>
      {#if retryAt}<Button size="sm" variant="outline" disabled={Boolean(busy)} onclick={() => void start(true)}>
          Verify by hand
        </Button>{/if}
    </div>
  {:else if session && helper === "failed"}
    <Notice tone="error">The sign-in helper couldn't complete the sign-in. Try it again, or verify by hand.</Notice>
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
            ? "Sign in"
            : helper
              ? "Sign in"
              : "Start verification"}
      </Button>
    </div>
  {/if}

  {#if canManage && awaited && !supporterPage}
    <form class="extension-session-email" novalidate onsubmit={event => void completeCode(event)}>
      <Field label="Code from the email" class="grant-field" help={`Sent to ${awaited.email}. It can take a minute.`}>
        {#snippet children({ id, describedby })}<Input
            {id}
            bind:ref={codeField}
            aria-describedby={describedby}
            bind:value={code}
            inputmode="numeric"
            autocomplete="one-time-code"
            maxlength={32}
          />{/snippet}
      </Field>
      <div class="extension-session-actions">
        <Button type="submit" size="sm" disabled={Boolean(busy)}>
          {busy === "code" ? "Signing in…" : "Sign in"}
        </Button>
        <Button
          size="sm"
          variant="secondary"
          disabled={Boolean(busy) || resendIn > 0}
          onclick={() => {
            email = "";
            void sendCode();
          }}
        >
          {busy === "send" ? "Sending…" : resendIn > 0 ? `Send a new code in ${resendIn} s` : "Send a new code"}
        </Button>
        <Button size="sm" variant="outline" disabled={Boolean(busy)} onclick={() => void cancelCode()}>
          {busy === "clear" ? "Cancelling…" : "Cancel"}
        </Button>
      </div>
    </form>
  {:else if canManage && emailOpen && session?.supporter && !supporterPage}
    <form class="extension-session-email" novalidate onsubmit={event => void sendCode(event)}>
      <Field
        label="Supporter email"
        class="grant-field"
        help={kept
          ? `Leave it empty to use ${kept} again.`
          : "The one you donate with on Ko-fi or Patreon. The service sends a code there. Allstarr keeps the email, encrypted, for next time."}
      >
        {#snippet children({ id, describedby })}<Input
            {id}
            bind:ref={emailField}
            type="email"
            aria-describedby={describedby}
            bind:value={email}
            autocomplete="email"
            autocapitalize="off"
            spellcheck="false"
            maxlength={254}
          />{/snippet}
      </Field>
      <div class="extension-session-actions">
        <Button type="submit" size="sm" disabled={Boolean(busy)}>
          {busy === "send" ? "Sending…" : "Send code"}
        </Button>
        <Button size="sm" variant="secondary" disabled={Boolean(busy)} onclick={() => void startSupporter()}>
          Use their page instead
        </Button>
        {#if kept}<Button size="sm" variant="outline" disabled={Boolean(busy)} onclick={() => void cancelCode(true)}>
            Forget this email
          </Button>{/if}
        <Button size="sm" variant="outline" disabled={Boolean(busy)} onclick={() => void closeEmail()}>Cancel</Button>
      </div>
    </form>
  {:else if canManage && session?.supporter && !supporterPage}
    <div class="extension-session-supporter">
      <p>{supporterText(session.supporter)}</p>
      <Button
        bind:ref={supporterButton}
        size="sm"
        variant="outline"
        disabled={Boolean(busy)}
        onclick={() => void openEmail()}
      >
        {session.supporter.active ? "Use another supporter email" : "Use a supporter email"}
      </Button>
    </div>
  {/if}
</section>

<ConfirmDialog
  bind:open={confirmOpen}
  title={`Sign out of ${item.displayName}?`}
  description="The extension stops using its service until you complete verification again. Its installation, permissions and Source accounts stay as they are."
  confirmLabel={busy === "clear" ? "Signing out…" : "Sign out"}
  disabled={Boolean(busy)}
  closeOnConfirm={false}
  error={confirmOpen ? problem : ""}
  onConfirm={signOut}
/>

<style>
  .extension-session-steps form {
    align-items: end;
  }
  .extension-session-steps :global(.grant-field) {
    flex: 1 1 14rem;
  }
  .extension-session-email {
    display: grid;
    gap: var(--space-3);
    max-width: 32rem;
    padding-top: var(--space-3);
    border-top: 1px solid var(--color-edge);
  }
  .extension-session-supporter {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    justify-content: space-between;
    gap: var(--space-2);
    padding-top: var(--space-3);
    border-top: 1px solid var(--color-edge);
  }
  .extension-session-supporter p {
    flex: 1 1 18rem;
    margin: 0;
    color: var(--color-ink-muted);
    font-size: 0.875rem;
    line-height: 1.5;
  }
</style>
