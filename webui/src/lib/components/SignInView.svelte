<script lang="ts">
  import { Button } from "$lib/components/ui/button";
  import { Input } from "$lib/components/ui/input";
  import { Checkbox } from "$lib/components/ui/checkbox";
  import Field from "$lib/components/patterns/Field.svelte";
  import Notice from "$lib/components/patterns/Notice.svelte";
  import { adminUrl } from "$lib/admin-url";
  import AppMark from "$lib/components/patterns/AppMark.svelte";
  import type { OidcStatus } from "$lib/admin-oidc";
  let {
    backend,
    oidc,
    username = $bindable(""),
    password = $bindable(""),
    rememberMe = $bindable(true),
    managePlaylists = $bindable(false),
    busy = false,
    error = "",
    onlogin,
    oncancel,
  }: {
    backend: string;
    oidc: OidcStatus;
    username?: string;
    password?: string;
    rememberMe?: boolean;
    managePlaylists?: boolean;
    busy?: boolean;
    error?: string;
    onlogin: () => Promise<void>;
    oncancel: () => Promise<void>;
  } = $props();
  // Setup signs in the administrator it verified. Only when that didn't hold across the restart (the media server didn't
  // answer, or the session couldn't be kept) do they land here; the name is carried over for this browser tab only
  // (never the password).
  let justConnected = $state(false),
    accessAllowed = $state(false);
  $effect.pre(() => {
    try {
      const name = sessionStorage.getItem("allstarr.setup.username");
      if (name) {
        justConnected = true;
        if (!username) username = name;
        sessionStorage.removeItem("allstarr.setup.username");
      }
      if (sessionStorage.getItem("allstarr.setup.subsonicAccess") === "1") {
        accessAllowed = true;
        sessionStorage.removeItem("allstarr.setup.subsonicAccess");
      }
    } catch {
      /* storage can be unavailable; the form still works */
    }
  });
  // With only single sign-on allowed, the password form appears just for linking a new SSO identity.
  const ssoOnly = $derived(oidc.enabled && oidc.passwordSignIn === false && !oidc.linkPending && !!oidc.loginUrl);
</script>

<main class="grid min-h-screen place-items-center p-6">
  <section class="panel sign-in-card w-full max-w-sm p-6 sm:p-8" aria-labelledby="login-title">
    <div class="sign-in-brand">
      <AppMark /><strong>Allstarr</strong>
    </div>
    <h1 id="login-title" class="mt-2 text-3xl font-semibold tracking-tight">Sign in</h1>
    <p class="mt-3 text-sm leading-6 text-ink-muted">
      {#if oidc.linkPending}
        Link your {backend} account to SSO. Your media server still controls your access.
        {#if backend.toLowerCase() === "subsonic"}
          Allstarr will keep your media-server credential encrypted to verify future SSO logins.
        {/if}
      {:else if ssoOnly}
        Sign in with {oidc.displayName}. Your music apps keep using your {backend} account as before.
      {:else if justConnected}
        Your {backend} server is connected. Allstarr restarted to use it and couldn't keep you signed in, so sign in once
        more with the administrator account you just used.
      {:else}
        Use your {backend} account: the same username and password your music apps use.
      {/if}
    </p>

    {#if ssoOnly}
      <div class="mt-8 space-y-4">
        {#if error}<Notice tone="error" urgent>{error}</Notice>{/if}
        <Button class="w-full" href={adminUrl(oidc.loginUrl!)}>Continue with {oidc.displayName}</Button>
      </div>
    {:else}<form
        class="mt-8 space-y-4"
        aria-busy={busy}
        onsubmit={event => {
          event.preventDefault();
          void onlogin();
        }}
      >
        <Field label="Username">
          {#snippet children({ id })}<Input
              {id}
              bind:value={username}
              autocomplete="username"
              required
              disabled={busy}
            />{/snippet}
        </Field>
        <Field label="Password">
          {#snippet children({ id })}<Input
              {id}
              bind:value={password}
              type="password"
              autocomplete="current-password"
              required
              disabled={busy}
            />{/snippet}
        </Field>
        {#if !oidc.linkPending}<label class="flex min-h-11 items-center gap-3 text-sm text-ink-muted">
            <Checkbox bind:checked={rememberMe} disabled={busy} />
            Keep me signed in
          </label>{/if}
        {#if backend.toLowerCase() === "subsonic" && !accessAllowed}
          <label class="flex min-h-11 items-center gap-3 text-sm text-ink-muted">
            <Checkbox bind:checked={managePlaylists} disabled={busy} />
            <span>
              Allow Subsonic access<small class="block text-xs">
                Keeps your password encrypted so Allstarr can read your library in the background and keep your
                playlists on {backend} in order.
              </small>
            </span>
          </label>
        {/if}
        {#if error}<Notice tone="error" urgent>{error}</Notice>{/if}
        <Button class="w-full" type="submit" disabled={busy}>
          {busy ? "Signing in…" : oidc.linkPending ? "Link account and sign in" : "Sign in"}
        </Button>
        {#if oidc.enabled && !oidc.linkPending && oidc.loginUrl}
          <div class="sign-in-divider">or</div>
          <Button variant="outline" class="w-full" href={adminUrl(oidc.loginUrl)}>
            Continue with {oidc.displayName}
          </Button>
        {/if}
        {#if oidc.linkPending}
          <Button variant="outline" class="w-full" type="button" disabled={busy} onclick={() => void oncancel()}>
            {oidc.passwordSignIn === false ? "Cancel" : "Continue without linking"}
          </Button>
        {/if}
      </form>{/if}
  </section>
</main>

<style>
  .sign-in-card {
    max-width: 400px;
  }
  .sign-in-brand {
    display: flex;
    align-items: center;
    gap: var(--space-3);
    margin-bottom: var(--space-6);
    font-size: 1.25rem;
  }
  .sign-in-divider {
    display: flex;
    align-items: center;
    gap: var(--space-3);
    color: var(--color-ink-muted);
    font-size: var(--text-sm);
  }
  .sign-in-divider::before,
  .sign-in-divider::after {
    content: "";
    height: 1px;
    flex: 1;
    background: var(--color-edge);
  }
</style>
