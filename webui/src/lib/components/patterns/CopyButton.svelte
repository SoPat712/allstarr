<!--
  The one copy button: copies `value` and says so in a toast. `label` names it for screen readers ("Copy server
  address"); the visible text stays "Copy" unless `text` says otherwise, or the button is `iconOnly`.
  `select` is the field or text that shows the value. Where the browser blocks the clipboard (a dashboard opened over
  plain HTTP, a refused permission) the value is still copied when the browser allows the older copy command, and
  `select` is highlighted either way; if nothing could be copied, the toast asks the person to copy it by hand.
  `value` may be a function, for text that has to be fetched first; it is fetched once per press.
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
    iconOnly = false,
    select,
    copied = "Copied.",
    fallback = "Select and copy the highlighted text.",
    failed = "That couldn't be copied. Try again.",
    variant = "secondary",
    size,
    disabled = false,
    ...props
  }: Omit<ButtonProps, "onclick" | "children" | "value" | "href"> & {
    value: string | null | undefined | (() => string | Promise<string>);
    label: string;
    text?: string;
    iconOnly?: boolean;
    select?: HTMLElement | null;
    /** The toast after a copy. */
    copied?: string;
    /** The toast when nothing could be copied and `select` is highlighted instead. */
    fallback?: string;
    /** The toast when a fetched value couldn't be loaded, or nothing could be copied and there is no `select`. */
    failed?: string;
  } = $props();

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

<Button
  {...props}
  {variant}
  size={size ?? (iconOnly ? "icon" : "default")}
  aria-label={label}
  title={iconOnly ? (props.title ?? label) : props.title}
  disabled={disabled || !value}
  onclick={() => void copy()}
>
  <Copy size={16} aria-hidden="true" />{#if !iconOnly}{text}{/if}
</Button>
