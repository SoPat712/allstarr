import { adminOidc, type OidcStatus } from "./admin-oidc";
import { adminUrl } from "./admin-url";
import { toast } from "./toasts";

// Only needed once a sign-in has run out, so the dashboard loads this then and not on its first visit.

const ssoAgainKey = "allstarr.sign-in.sso-again";
let told = 0;

/** Whether somebody's own words would be lost by leaving: what they typed last is still on the page. */
export function hasTyped(field: EventTarget | null) {
  return (
    field instanceof HTMLElement &&
    field.isConnected &&
    (field as HTMLInputElement).type !== "search" &&
    Boolean((field as HTMLInputElement).value ?? field.textContent)
  );
}

/** Leaves the page as it is. A sign-in in another tab counts for this one too, so it can be saved after that. */
export function staySignedOut(oidc: OidcStatus) {
  // Every refused request ends up here; one message a minute says enough.
  if (Date.now() - told < 60_000) return;
  told = Date.now();
  const address = adminUrl(oidc.enabled && oidc.signedInWithSso && oidc.loginUrl ? oidc.loginUrl : "/");
  toast.error(
    "Your sign-in ended. Sign in in a new tab, then carry on here: what you typed is still on this page.",
    { label: "Sign in", run: () => void window.open(address, "_blank", "noopener") },
    { key: "sign-in-ended" },
  );
}

/** Asks again how people sign in, and goes back through single sign-on when that is how this person came in. */
export async function leaveSignedOut(before: OidcStatus, placeKey: string) {
  const oidc: OidcStatus = await adminOidc.status().catch(() => ({ enabled: false }));
  const again = oidc.enabled && oidc.loginUrl && (before.signedInWithSso === true || oidc.passwordSignIn === false);
  try {
    if (window.location.hash.length > 2) sessionStorage.setItem(placeKey, window.location.hash);
    // Not twice in a row: when coming back signed in doesn't hold, the sign-in screen is shown instead of going round.
    if (again && Date.now() - Number(sessionStorage.getItem(ssoAgainKey)) > 60_000) {
      sessionStorage.setItem(ssoAgainKey, String(Date.now()));
      window.location.assign(adminUrl(oidc.loginUrl!));
      return { oidc, leaving: true };
    }
  } catch {
    /* without storage the sign-in screen is the way back */
  }
  return { oidc, leaving: false };
}
