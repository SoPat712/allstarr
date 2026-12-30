// The Clipboard API needs HTTPS or localhost, which a dashboard at a home-network address isn't, so the older copy command
// is the fallback. When that is refused too, `select` stays highlighted for copying by hand.

export type CopyOptions = {
  /** The field or text that shows the value; highlighted when the Clipboard API isn't available. */
  select?: HTMLElement | null;
  /** Where the hidden field goes, for a dialog that keeps focus inside itself. Defaults to the focused element's dialog. */
  within?: Element | null;
};

/** Copies `text` and returns whether it was copied. */
export async function copyText(text: string, options: CopyOptions = {}): Promise<boolean> {
  try {
    if (navigator.clipboard?.writeText) {
      await navigator.clipboard.writeText(text);
      return true;
    }
  } catch {}
  return copyWithCommand(text, options);
}

/** Highlights a field's value, or the text inside any other element. */
function highlight(element: HTMLElement) {
  if (element instanceof HTMLInputElement || element instanceof HTMLTextAreaElement) {
    element.focus();
    element.select();
    return;
  }
  const range = document.createRange();
  range.selectNodeContents(element);
  const selection = window.getSelection();
  selection?.removeAllRanges();
  selection?.addRange(range);
}

function copyWithCommand(text: string, { select, within }: CopyOptions): boolean {
  const focused = document.activeElement;
  const field = document.createElement("textarea");
  field.value = text;
  field.readOnly = true;
  field.setAttribute("aria-hidden", "true");
  field.tabIndex = -1;
  field.style.cssText = "position:fixed;left:-9999px;top:0;opacity:0";
  (within ?? focused?.closest('[role="dialog"]') ?? document.body).appendChild(field);
  try {
    field.select();
    return document.execCommand("copy");
  } catch {
    return false;
  } finally {
    field.remove();
    if (select) highlight(select);
    else if (focused instanceof HTMLElement) focused.focus({ preventScroll: true });
  }
}
