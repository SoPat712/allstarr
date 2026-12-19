import type { SimilarSourceState } from "./api";
import { formatLocalDateTime } from "./dates";

type Tone = "ok" | "warn" | "stop" | "neutral";
const states: Record<string, { text: string; tone: Tone }> = {
  ok: { text: "Working", tone: "ok" },
  empty: { text: "No suggestions last time", tone: "neutral" },
  refused: { text: "Refused", tone: "stop" },
  "token-required": { text: "Needs an account", tone: "warn" },
  "rate-limited": { text: "Resting after too many requests", tone: "warn" },
  unavailable: { text: "Unavailable", tone: "warn" },
  timeout: { text: "Timed out", tone: "warn" },
  disabled: { text: "Turned off", tone: "neutral" },
  "not-set-up": { text: "Not set up", tone: "neutral" },
  "not-used-yet": { text: "Not asked yet", tone: "neutral" },
};

/** How a similar-song source answered last, in words; a source turned off in settings always says so. */
export function similarSourceStatus(source: SimilarSourceState) {
  const state = source.enabled
    ? (states[source.state] ?? { text: "Unknown", tone: "neutral" as Tone })
    : states.disabled;
  const when = source.checkedAt
    ? `Checked ${formatLocalDateTime(source.checkedAt, "at an unknown time")}`
    : "Not asked since Allstarr started";
  const detail = source.enabled ? (source.detail?.trim() ?? "") : "";
  const needsAccount =
    source.enabled && source.needsAccount && (source.state === "token-required" || source.state === "not-set-up");
  return { ...state, line: [when, detail].filter(Boolean).join(" · "), needsAccount };
}
