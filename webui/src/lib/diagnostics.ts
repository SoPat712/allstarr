import { checkGuide, retryLine } from "./sources";

export type DiagnosticFailure = {
  stage?: string;
  failureCode?: string | null;
  reasonCode?: string | null;
  error?: string | null;
  metric?: string;
  capability?: string | null;
  retryAt?: string | null;
  failedCapabilities?: { capability: string; reasonCode?: string | null; retryAt?: string | null }[];
};
// The service asked Allstarr to wait: a pause, not a fault.
const rateLimitCodes = ["ratelimited", "rate-limited", "rate_limited", "http-429", "http_429"];
const isRateLimited = (result: DiagnosticFailure) =>
  rateLimitCodes.includes((result.failureCode ?? result.reasonCode ?? result.error ?? "").toLowerCase()) ||
  Boolean(result.failedCapabilities?.length && result.failedCapabilities.every(isRateLimited));

export function diagnosticIsNeutral(result: DiagnosticFailure) {
  return (
    isRateLimited(result) ||
    ["probe_not_available", "download-not-verified", "sample-unavailable"].includes(
      (result.failureCode ?? result.reasonCode ?? result.error ?? "").toLowerCase(),
    )
  );
}

export function diagnosticFailureMessage(result: DiagnosticFailure) {
  const failed = result.metric === "api-latency" ? result.failedCapabilities?.[0] : undefined;
  if (failed) return diagnosticFailureMessage({ ...failed, metric: "api-latency" });
  const code = (result.failureCode ?? result.reasonCode ?? result.error ?? "").toLowerCase();
  if (isRateLimited(result)) {
    const retryAt = result.retryAt ?? result.failedCapabilities?.find(item => item.retryAt)?.retryAt;
    return retryAt ? retryLine(retryAt) : checkGuide("rate-limited")!.step;
  }
  if (code === "probe_not_available" || code === "download-not-verified" || code === "sample-unavailable")
    return checkGuide(code)!.step;
  if (
    code === "lyrics-upstream-busy-or-timed-out" ||
    (result.capability === "lyrics" && ["timeout", "service_unavailable"].includes(code))
  )
    return "The lyrics upstream is busy or timed out. Try another lyrics source.";
  if (code === "provider-contract-changed" || code === "browser-check-required") return checkGuide(code)!.step;
  if (["service_unavailable", "transientfailure", "transient-failure"].includes(code) || /^http-5\d{2}$/.test(code))
    return checkGuide("service_unavailable")!.step;
  if (
    result.metric === "api-latency" ||
    (result.capability && !["streaming", "download"].includes(result.capability))
  ) {
    const guide = checkGuide(code);
    if (guide) return guide.step;
    const capability = result.capability ?? "connection";
    return `The ${capability} check failed. Check this source's connection and setup, then try again.`;
  }
  if (code === "timeout") return checkGuide(code)!.step;
  if (code.includes("account_mismatch") || code.includes("account-mismatch"))
    return "Use the same Apple account for the Media User Token and playback sign-in. Check steps 1 and 2.";
  if (code.includes("sign-in-required") || code.includes("needs_login"))
    return "Apple Music needs a playback sign-in. Open step 2 and sign in, then test again.";
  if (
    code.includes("unauthorized") ||
    code.includes("needsconfiguration") ||
    code.includes("accountneedsconfiguration")
  )
    return "The connection needs attention. Check its saved account details and sign-in, then test again.";
  const messages: Record<string, string> = {
    capability: "This source does not offer playback testing. Choose a source with streaming support.",
    "account-resolution": "Check this account's account access and whether it is enabled, then test again.",
    concurrency: "Wait for another test to finish, then try again.",
    "track-selection":
      "No song is available to test. Add a playlist from this source or choose a song, then try again.",
    resolve: "The playback connection could not be prepared. Check this source's setup and sign-in, then test again.",
    "lease-validation":
      "The playback link is not usable. Run a fresh test; if it still fails, check the source's setup.",
    "response-range":
      "The source returned the wrong part of the audio. Run a fresh test; if it still fails, check the source. Full playback may still work.",
    "first-byte": "The source did not return usable audio. Check its connection and sign-in, then test again.",
  };
  return messages[result.stage ?? ""] ?? "Playback could not be tested. Check the source's connection and try again.";
}
