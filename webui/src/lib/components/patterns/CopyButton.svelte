<!--
  The one copy button. `label` names it for screen readers; `select` is the field or text to highlight, for a browser that
  refuses the clipboard. `value` may be a function, for text that has to be fetched first.
-->
<script lang="ts">
  import { Copy } from "@lucide/svelte";
  import { Button, type ButtonProps } from "$lib/components/ui/button";
  import { toast } from "$lib/toasts";
  import { copyText } from "./clipboard";

  let {
    value,
    label,
    text = "Copy",
    select,
    copied = "Copied.",
    fallback = "Select and copy the highlighted text.",
    variant = "secondary",
    size,
    disabled = false,
    ...props
  }: Omit<ButtonProps, "onclick" | "children" | "value" | "href"> & {
    value: string | null | undefined | (() => string | Promise<string>);
    label: string;
    text?: string;
    select?: HTMLElement | null;
    /** The toast after a copy. */
    copied?: string;
    /** The toast when nothing could be copied and `select` is highlighted instead. */
    fallback?: string;
  } = $props();

  // Said when a fetched value couldn't be loaded, or nothing could be copied and there is no `select`.
  const failed = "That couldn't be copied. Try again.";
  let busy = false;
  async function copy() {
    if (busy) return;
    busy = true;
    try {
      const content = typeof value === "function" ? await value() : value;
      if (!content) return;
      if (await copyText(content, { select })) toast.success(copied);
      else if (select) toast.info(fallback);
      else toast.error(failed);
    } catch {
      toast.error(failed);
    } finally {
      busy = false;
    }
  }
</script>

<Button {...props} {variant} {size} aria-label={label} disabled={disabled || !value} onclick={() => void copy()}>
  <Copy size={16} aria-hidden="true" />{text}
</Button>
