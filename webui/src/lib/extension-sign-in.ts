import type { ExtensionSession } from "$lib/api";
import { formatLocalDate } from "./dates";
import { listNames } from "./link-review";

// What the sign-in panel of an extension says. It loads with the panel, so the pages around it stay small.

const sessionReasons: Record<string, string> = {
  grant_required: "Paste the link or code shown after verification.",
  grant_invalid: "That isn't a sign-in link. Copy the full link or code shown after verification.",
  grant_wrong_extension:
    "That sign-in link belongs to a different extension. Start verification here and use the new link.",
  grant_rejected: "The service rejected this code. It may have expired or already been used. Start verification again.",
  session_rejected: "The service refused to start a sign-in for this extension version. Check for an extension update.",
  provider_unavailable: "The sign-in service is unavailable right now. Try again in a few minutes.",
  origin_not_approved:
    "The sign-in service isn't in this extension's approved network access. Use Review access to allow it, then try again.",
  unexpected_response:
    "The sign-in service returned an unexpected response. Try again, or check for an extension update.",
  shared_sign_in_unavailable:
    "The service doesn't take a supporter email for this version of the extension. Update the extension, then try again.",
  session_unreadable:
    "The saved sign-in couldn't be read, usually after restoring a backup made by an older version. Sign in again.",
};

export function sessionReasonText(reasonCode?: string | null) {
  if (!reasonCode) return "";
  return sessionReasons[reasonCode] ?? "Sign-in didn't complete. Try again.";
}

export function renewalFailureText(reasonCode?: string | null, expiresAt?: string | null) {
  if (!reasonCode) return "";
  if (reasonCode === "renewal_capped") {
    const limit = expiresAt
      ? `past ${new Date(expiresAt).toLocaleString(undefined, { weekday: "short", hour: "numeric", minute: "2-digit" })}`
      : "any further";
    return `This service limits how long a sign-in lasts, so it can't be renewed ${limit}. Sign in again before then to avoid an interruption.`;
  }
  if (reasonCode === "verification_required")
    return "The sign-in reached the service's time limit and needs verifying again. Use Sign in to do that.";
  const reasons: Record<string, string> = {
    provider_unavailable: "The sign-in service is unavailable.",
    renewal_rejected: "The sign-in service refused renewal.",
    origin_not_approved: "The sign-in service needs approved network access.",
    unexpected_response: "The sign-in service returned an unexpected response.",
  };
  return `Last automatic renewal failed. ${reasons[reasonCode] ?? "Renewal could not complete."} Your sign-in was kept; renewal will be retried while the session is valid.`;
}

export function supporterText(supporter: NonNullable<ExtensionSession["supporter"]>, locale?: string) {
  const covers = supporter.covers.length > 1 ? ` It counts for ${listNames(supporter.covers)}.` : "";
  if (supporter.active) {
    const until = supporter.until ? ` until ${formatLocalDate(supporter.until, "", { locale })}` : "";
    return `Signed in as a supporter${until}.${covers}`;
  }
  return supporter.ended
    ? "Your supporter access ended. If you still donate, sign in with your email again."
    : `Do you donate on Ko-fi or Patreon? Sign in with that email once.${covers}`;
}

export function verificationHost(url?: string | null) {
  if (!url) return "";
  try {
    const parsed = new URL(url);
    return parsed.protocol === "https:" ? parsed.host : "";
  } catch {
    return "";
  }
}
