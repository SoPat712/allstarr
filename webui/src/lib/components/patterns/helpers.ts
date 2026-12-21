export type StatusTone = "neutral" | "good" | "warn" | "stop" | "info" | "accent" | "empty";
/** `text` is how the value reads in the legend when the plain number would not (a size, say). */
export type StatusSegment = { label: string; value: number; tone: StatusTone; text?: string };
export type FilterOption = { id: string; label: string; count?: number };
/** One answer in a ChoiceGroup: `label` names it, `description` says what picking it does. */
export type ChoiceOption = { value: string; label: string; description?: string; disabled?: boolean };
/** Who a choice applies to: the listener alone, or everyone in the household. */
export type ScopeKind = "personal" | "household";
type FilterStorage = Pick<Storage, "getItem" | "setItem">;

export function segmentShares(segments: readonly StatusSegment[]) {
  const values = segments.map(segment => (Number.isFinite(segment.value) ? Math.max(0, segment.value) : 0));
  const total = values.reduce((sum, value) => sum + value, 0);
  return segments.map((segment, index) => ({
    ...segment,
    value: values[index],
    percentage: total ? (values[index] / total) * 100 : 0,
  }));
}

export function readFilter(
  key: string | undefined,
  ids: readonly string[],
  storage?: FilterStorage,
): string | undefined {
  if (!key) return undefined;
  try {
    const saved = (storage ?? globalThis.localStorage)?.getItem(key);
    return saved !== null && saved !== undefined && ids.includes(saved) ? saved : undefined;
  } catch {
    return undefined;
  }
}

export function writeFilter(key: string | undefined, value: string, storage?: FilterStorage): void {
  if (!key) return;
  try {
    (storage ?? globalThis.localStorage)?.setItem(key, value);
  } catch {
    // A filter still works when the browser blocks storage.
  }
}

export function nextFilterIndex(key: string, current: number, count: number): number | undefined {
  if (count < 1) return undefined;
  if (key === "Home") return 0;
  if (key === "End") return count - 1;
  const position = current >= 0 && current < count ? current : -1;
  if (key === "ArrowRight" || key === "ArrowDown") return (position + 1) % count;
  if (key === "ArrowLeft" || key === "ArrowUp") return position < 0 ? count - 1 : (position - 1 + count) % count;
  return undefined;
}

export function isTypingTarget(target: EventTarget | null): boolean {
  return (
    typeof Element !== "undefined" &&
    target instanceof Element &&
    Boolean(
      target.closest(
        'input, textarea, select, [contenteditable]:not([contenteditable="false"]), [role="textbox"], [role="combobox"], [role="listbox"], [role="menu"], [role="slider"], [role="radiogroup"]',
      ),
    )
  );
}

// Text from the browser or a failed request ("Cannot read properties of undefined", "502 Bad Gateway",
// "provider_unavailable") means nothing to a listener; a sentence the server wrote for people does.
const developerText =
  /cannot read propert|\bundefined\b|\bnull is not|is not a function|is not defined|is not iterable|unexpected token|unexpected end of|json\.parse|\b(?:syntax|type|reference|range)error\b|failed to fetch|networkerror|load failed|\baborted\b|internal server error|exception|\bNaN\b|\bat \S+ \(|[{}<>]|^\d{3}\b|\b[a-z]+_[a-z_]+\b/i;
export function isDeveloperError(text?: string | null): boolean {
  const value = text?.trim() ?? "";
  return Boolean(value) && (developerText.test(value) || !/\s/.test(value));
}

/** The one wording for a personal-or-household choice, the words Sources → Accounts uses for an account's audience. */
export function scopeLabel(kind: ScopeKind, person?: string | null): string {
  if (kind === "household") return "Everyone in the household";
  return person ? `Only ${person}` : "Only you";
}
