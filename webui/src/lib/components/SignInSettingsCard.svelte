<script lang="ts">
  import { onMount } from "svelte";
  import ConfirmDialog from "$lib/components/ConfirmDialog.svelte";
  import Notice from "$lib/components/patterns/Notice.svelte";
  import PageHeader from "$lib/components/patterns/PageHeader.svelte";
  import RowsSkeleton from "$lib/components/patterns/RowsSkeleton.svelte";
  import UiIcon from "$lib/components/UiIcon.svelte";
  import { Badge } from "$lib/components/ui/badge";
  import { Button } from "$lib/components/ui/button";
  import { Switch } from "$lib/components/ui/switch";
  import { adminOidc, type OidcStatus } from "$lib/admin-oidc";
  import { setupAccess, type PasswordSignInAccess } from "$lib/api";
  import { toast } from "$lib/toasts";

  // Administrators get the password switch and their own link; listeners only their link.
  let { administrator }: { administrator: boolean } = $props();
  let status = $state<OidcStatus | null>(null),
    access = $state<PasswordSignInAccess | null>(null),
    csrf = $state(""),
    loadError = $state("");
  let passwordOn = $state(true),
    busy = $state(false),
    turnOffOpen = $state(false),
    turnOffError = $state(""),
    disconnectOpen = $state(false),
    disconnectError = $state("");
  const ssoName = $derived(access?.ssoName || status?.displayName || "single sign-on");
  const onlyWayIn = $derived(status?.passwordSignIn === false);

  async function load() {
    loadError = "";
    try {
      const [oidc, signIn] = await Promise.all([
        adminOidc.status(),
        administrator ? setupAccess.signIn() : Promise.resolve(null),
      ]);
      status = oidc;
      if (signIn?.settings) {
        access = signIn.settings;
        passwordOn = signIn.settings.passwordSignIn;
        csrf = signIn.csrfToken;
      }
    } catch {
      // A fixed sentence: a raw server message means nothing to the person reading Settings.
      loadError = "Couldn't load the sign-in settings. Reload the page to try again.";
    }
  }

  async function savePassword(value: boolean) {
    if (!access || busy) return;
    busy = true;
    turnOffError = "";
    try {
      const saved = await setupAccess.saveSignIn(value, access.revision, csrf);
      access = saved.settings;
      csrf = saved.csrfToken;
      passwordOn = saved.settings.passwordSignIn;
      status = await adminOidc.status().catch(() => status);
      busy = false;
      // Close after the switch is usable again, so focus can go back to it.
      turnOffOpen = false;
      toast.success(value ? "Password sign-in is on." : `Password sign-in is off. Only ${ssoName} works now.`);
    } catch (cause) {
      const message = cause instanceof Error ? cause.message : "Sign-in settings could not be saved. Reload and retry.";
      if (turnOffOpen) turnOffError = message;
      else toast.error(message);
      passwordOn = access.passwordSignIn;
    } finally {
      busy = false;
    }
  }

  function changePassword(value: boolean) {
    passwordOn = value;
    if (value) void savePassword(true);
    else {
      turnOffError = "";
      turnOffOpen = true;
    }
  }

  // Closing the dialog without confirming puts the switch back.
  $effect(() => {
    if (!turnOffOpen && !busy && access && passwordOn !== access.passwordSignIn) passwordOn = access.passwordSignIn;
  });

  async function disconnect() {
    if (!status || busy) return;
    busy = true;
    disconnectError = "";
    try {
      await adminOidc.unlink(status.csrfToken ?? "");
      // A session that came from single sign-on ends with the link, so the sign-in page comes next.
      if (status.signedInWithSso) {
        window.location.reload();
        return;
      }
      await load();
      busy = false;
      disconnectOpen = false;
      toast.success(`Disconnected from ${ssoName}.`);
    } catch (cause) {
      disconnectError = cause instanceof Error ? cause.message : "Single sign-on could not be disconnected.";
    } finally {
      busy = false;
    }
  }

  onMount(() => void load());
</script>

{#if loadError}
  <article class="settings-card" aria-label="Signing in">
    <PageHeader level={3} title="Signing in" />
    <div class="card-notice"><Notice tone="error">{loadError}</Notice></div>
  </article>
{:else if !status}
  <RowsSkeleton count={2} />
{:else if (administrator && access) || status.enabled}
  <article class="settings-card" aria-label="Signing in">
    <PageHeader level={3} title="Signing in" />
    {#if administrator && access}
      <div class="settings-row" data-control="compact">
        <div>
          <strong id="password-sign-in-label">Sign in with media-server password</strong>
          <small id="password-sign-in-help">
            Turn this off to allow only single sign-on. Your music apps aren't affected. If your identity provider ever
            breaks, set <code>ADMIN_PASSWORD_SIGN_IN=true</code> and restart Allstarr to get passwords back.
          </small>
          {#if passwordOn && access.cannotTurnOffReason}<small class="sign-in-reason">
              {access.cannotTurnOffReason}
            </small>{/if}
          {#if access.environmentOverride !== null}<small class="sign-in-reason" role="note">
              <code>ADMIN_PASSWORD_SIGN_IN={access.environmentOverride}</code> in the container decides this for now, so
              password sign-in is {access.effective ? "on" : "off"}. Remove it and recreate the container to use the
              choice here.
            </small>{/if}
        </div>
        <span class="settings-toggle">
          <Switch
            aria-labelledby="password-sign-in-label"
            aria-describedby="password-sign-in-help"
            checked={passwordOn}
            onchange={event => changePassword(event.currentTarget.checked)}
            disabled={busy || (passwordOn && !!access.cannotTurnOffReason)}
          />
        </span>
      </div>
    {/if}
    {#if status.enabled}
      <div class="settings-row" data-control="compact">
        <div>
          <strong>Your {ssoName} link</strong>
          <small>
            {#if status.linked}
              Your account is linked, so you can sign in with {ssoName}.{status.signedInWithSso
                ? " You used it for this session."
                : ""}
            {:else}
              Not linked yet. Sign out, choose Continue with {ssoName} and sign in once with your media-server password to
              link it.
            {/if}
          </small>
          {#if status.linked && onlyWayIn}<small class="sign-in-reason">
              Password sign-in is off, so this is your only way in. It can't be disconnected until password sign-in is
              back on.
            </small>{/if}
        </div>
        {#if status.linked}
          <Button
            variant="destructive-text"
            disabled={busy || onlyWayIn}
            onclick={() => {
              disconnectError = "";
              disconnectOpen = true;
            }}
          >
            <UiIcon name="unlink" size={16} />Disconnect…
          </Button>
        {:else}<Badge>Not linked</Badge>{/if}
      </div>
    {/if}
  </article>
{/if}

<ConfirmDialog
  bind:open={turnOffOpen}
  title="Turn off password sign-in?"
  description={`Everyone signed in with a password is signed out now, and the sign-in page only offers ${ssoName} from then on.`}
  safe="Music apps keep signing in with their media-server accounts."
  confirmLabel={busy ? "Turning off…" : "Turn off"}
  disabled={busy}
  closeOnConfirm={false}
  error={turnOffError}
  onConfirm={() => savePassword(false)}
/>
<ConfirmDialog
  bind:open={disconnectOpen}
  title={`Disconnect ${ssoName}?`}
  description={status?.signedInWithSso
    ? `This session came from ${ssoName}, so you'll be signed out. Sign back in with your media-server password, or link again later.`
    : `You can't sign in with ${ssoName} until you link it again.`}
  safe="Your media-server password and your music apps keep working."
  confirmLabel={busy ? "Disconnecting…" : "Disconnect"}
  disabled={busy}
  closeOnConfirm={false}
  error={disconnectError}
  onConfirm={disconnect}
/>

<style>
  .sign-in-reason {
    color: var(--on-warning-container);
  }
  code {
    font-size: 0.95em;
    overflow-wrap: anywhere;
  }
</style>
