// What this browser remembers. Where storage is switched off nothing is kept, and every page works without it.
type Kept = "always" | "this tab";

const area = (kept: Kept) => (kept === "always" ? localStorage : sessionStorage);

export function recall(key: string, kept: Kept = "always"): string | null {
  try {
    return area(kept).getItem(key);
  } catch {
    return null;
  }
}

/** The object saved as JSON under a key; empty when there is none or it can't be read. */
export function recallObject(key: string): Record<string, unknown> {
  try {
    const saved: unknown = JSON.parse(recall(key) ?? "{}");
    return saved && typeof saved === "object" && !Array.isArray(saved) ? (saved as Record<string, unknown>) : {};
  } catch {
    return {};
  }
}

/** Saves a value; null forgets the key. */
export function remember(key: string, value: string | null, kept: Kept = "always") {
  try {
    if (value === null) area(kept).removeItem(key);
    else area(kept).setItem(key, value);
  } catch {
    /* kept for this visit only */
  }
}
