<script lang="ts">
  import { ChevronRight } from "@lucide/svelte";
  import SidePanel from "$lib/components/patterns/SidePanel.svelte";
  import SavedMark from "$lib/components/patterns/SavedMark.svelte";
  import StatePill from "$lib/components/patterns/StatePill.svelte";
  import { Button } from "$lib/components/ui/button";
  import { problemAlerts, type NotificationPreview, type NotificationSettings, type NotificationTemplate } from "$lib/api";
  import { eventGroups, insertPlaceholder, templateProblem } from "$lib/alerts";
  import { toast } from "$lib/toasts";

  let { settings, onchange, onreload }: {
    settings: NotificationSettings;
    onchange: (next: NotificationSettings) => void;
    onreload: () => void | Promise<void>;
  } = $props();

  const goodNews = $derived(eventGroups(settings.events).goodNews);
  let busy = $state(false), error = $state(""), saved = $state(false), savedTimer: ReturnType<typeof setTimeout> | undefined;
  let batch = $state<number | undefined>(5), batchFor = -1;
  let open = $state(false), kind = $state(""), draft = $state<NotificationTemplate>({ single: "", batch: "" });
  let field = $state<"single" | "batch">("single"), cursor = { start: 0, end: 0 };
  let preview = $state<NotificationPreview | null>(null), previewError = $state(""), previewRequest = 0;
  const textareas: Partial<Record<"single" | "batch", HTMLTextAreaElement>> = {};
  const current = $derived(goodNews.find(item => item.kind === kind) ?? null);
  const index = $derived(goodNews.findIndex(item => item.kind === kind));
  const problems = $derived({ single: templateProblem(draft.single, settings.placeholders), batch: templateProblem(draft.batch, settings.placeholders) });
  const dirty = $derived(Boolean(current?.template && (draft.single.trim() !== current.template.single || draft.batch.trim() !== current.template.batch)));
  const atDefault = $derived(Boolean(current?.defaultTemplate && draft.single.trim() === current.defaultTemplate.single && draft.batch.trim() === current.defaultTemplate.batch));
  const message = (cause: unknown, fallback: string) => cause instanceof Error ? cause.message : fallback;

  $effect(() => { if (settings.revision !== batchFor) { batchFor = settings.revision; batch = settings.batchMinutes; } });

  // The preview follows the draft once it is valid, a moment after typing stops.
  $effect(() => {
    if (!open || !kind) return;
    const template = { single: draft.single, batch: draft.batch }, request = ++previewRequest;
    if (problems.single || problems.batch) { preview = null; previewError = ""; return; }
    const timer = setTimeout(async () => {
      try {
        const next = await problemAlerts.preview(kind, template);
        if (request === previewRequest) { preview = next; previewError = ""; }
      } catch (cause) { if (request === previewRequest) previewError = message(cause, "The preview could not be shown."); }
    }, 300);
    return () => clearTimeout(timer);
  });

  function show(next: string) {
    const item = goodNews.find(entry => entry.kind === next);
    if (!item?.template) return;
    kind = next; draft = { ...item.template }; preview = null; previewError = ""; field = "single";
    cursor = { start: item.template.single.length, end: item.template.single.length }; open = true;
  }
  function flashSaved() {
    saved = true; clearTimeout(savedTimer); savedTimer = setTimeout(() => saved = false, 2000);
  }
  async function save(templates: Record<string, NotificationTemplate | null>, batchMinutes: number, done: string, undo?: () => Promise<void>) {
    if (busy) return false;
    busy = true; error = "";
    try {
      onchange(await problemAlerts.saveNotifications(templates, batchMinutes, settings.revision));
      flashSaved();
      toast.success(done, undo ? { label: "Undo", run: undo } : undefined);
      return true;
    } catch (cause) {
      error = message(cause, "The wording could not be saved. Reload and try again.");
      return false;
    } finally { busy = false; }
  }
  async function saveTemplate(next: NotificationTemplate | null = null, reset = false) {
    const item = current;
    if (!item?.template) return;
    const value = reset ? null : next ?? { single: draft.single.trim(), batch: draft.batch.trim() };
    if (!reset && (!dirty && !next || templateProblem(value!.single, settings.placeholders) || templateProblem(value!.batch, settings.placeholders))) return;
    const previous = item.customized ? { ...item.template } : null;
    const ok = await save({ [item.kind]: value }, settings.batchMinutes, reset ? `${item.heading} uses the original wording again.` : `${item.heading} wording saved.`,
      async () => { if (await save({ [item.kind]: previous }, settings.batchMinutes, "Wording change undone.") && kind === item.kind) draft = previous ? { ...previous } : { ...item.defaultTemplate! }; });
    if (ok && reset && item.defaultTemplate && kind === item.kind) draft = { ...item.defaultTemplate };
  }
  async function saveBatch(input: HTMLInputElement) {
    if (!input.checkValidity() || typeof batch !== "number" || batch === settings.batchMinutes) return;
    const previous = settings.batchMinutes, value = batch;
    await save({}, value, value === 0 ? "Good news is sent as it happens." : `Good news is gathered for ${value} minute${value === 1 ? "" : "s"}.`,
      async () => { await save({}, previous, "Gathering time restored."); });
  }
  function remember(name: "single" | "batch", element: HTMLTextAreaElement) {
    field = name; cursor = { start: element.selectionStart, end: element.selectionEnd };
  }
  function insert(name: string) {
    const result = insertPlaceholder(draft[field], name, cursor.start, cursor.end);
    draft = { ...draft, [field]: result.text };
    cursor = { start: result.cursor, end: result.cursor };
    const element = textareas[field];
    requestAnimationFrame(() => { element?.focus(); element?.setSelectionRange(result.cursor, result.cursor); });
  }
  function step(offset: number) {
    void saveTemplate();
    const next = goodNews[index + offset];
    if (next) show(next.kind);
  }
</script>

<article class="settings-card wording" role="region" aria-label="Good news wording">
  <header><div><h3>Messages</h3><small>How each kind of good news reads on every channel. <SavedMark show={saved} /></small></div></header>
  <label class="setting-field settings-row"><div><strong>Gather news for (minutes)</strong> <small>News that arrives within this time goes out as one message. 0 sends each piece as it happens.</small></div><input type="number" aria-label="Gather news for (minutes)" required min="0" max="60" step="1" bind:value={batch} disabled={busy} onchange={event => saveBatch(event.currentTarget)} /></label>
  {#if error}<div class="wording-error"><p class="notice-error" role="alert">{error}</p><Button variant="text" size="sm" onclick={() => { error = ""; void onreload(); }}>Reload</Button></div>{/if}
  <ul class="wording-list" aria-label="Good news wording by event">
    {#each goodNews as item (item.kind)}
      <li><button type="button" class="wording-row" aria-label={`Edit wording: ${item.heading}`} onclick={() => show(item.kind)}>
        <span><strong>{item.heading}{#if item.customized} <StatePill compact tone="info" text="Edited" />{/if}</strong><small>{item.template?.single}</small></span><ChevronRight size={18} aria-hidden="true" />
      </button></li>
    {/each}
  </ul>
</article>

<SidePanel bind:open title={current?.heading ?? "Message wording"} description="Message wording" navigationLabel="message" width={440} minimumContentWidth={560} wrapTitle
  onPrevious={index > 0 ? () => step(-1) : undefined} onNext={index >= 0 && index < goodNews.length - 1 ? () => step(1) : undefined} onclose={() => void saveTemplate()}>
  {#if current}
    <div class="editor" role="group" aria-label="Wording" onfocusout={event => { if (!(event.relatedTarget instanceof Node && event.currentTarget.contains(event.relatedTarget))) void saveTemplate(); }}>
      <div class="placeholders" role="group" aria-label="Insert a placeholder">
        <span>Placeholders</span>
        {#each settings.placeholders as name (name)}<button type="button" class="chip" disabled={busy} onmousedown={event => event.preventDefault()} onclick={() => insert(name)}>{`{${name}}`}</button>{/each}
      </div>
      {#each [{ name: "single" as const, label: "One piece of news", help: "Used when a single piece of news goes out." }, { name: "batch" as const, label: "Several at once", help: "Used when news was gathered together; {count} is the total." }] as box (box.name)}
        <label class="box"><span>{box.label}</span>
          <textarea bind:this={textareas[box.name]} aria-label={box.label} rows="3" maxlength="400" spellcheck="true" bind:value={draft[box.name]} disabled={busy} aria-invalid={Boolean(problems[box.name])}
            onfocus={event => remember(box.name, event.currentTarget)} onselect={event => remember(box.name, event.currentTarget)} onkeyup={event => remember(box.name, event.currentTarget)} onclick={event => remember(box.name, event.currentTarget)}
            onkeydown={event => { if (event.key === "Enter") event.preventDefault(); }}></textarea>
          <small>{box.help} {draft[box.name].length}/400</small>
          {#if problems[box.name]}<small class="problem" role="alert">{problems[box.name]}</small>{/if}
        </label>
      {/each}
      <section class="preview" aria-label="Preview" aria-live="polite">
        <span>Preview with made-up details</span>
        {#if previewError}<p class="problem">{previewError}</p>
        {:else if preview}<strong>{preview.heading}</strong><p>{preview.single}</p><p>{preview.batch}</p>
        {:else}<p class="muted">{problems.single || problems.batch ? "Fix the wording to see a preview." : "Loading the preview…"}</p>{/if}
      </section>
      <div class="editor-actions">
        <Button variant="text" disabled={busy || (atDefault && !current.customized)} onclick={() => saveTemplate(null, true)}>Reset to default</Button>
        <small>{busy ? "Saving…" : dirty ? "Saves when you leave the wording or close this panel." : current.customized ? "Edited wording" : "Original wording"}</small>
      </div>
    </div>
  {/if}
</SidePanel>

<style>
  .wording header small { display: inline-flex; flex-wrap: wrap; gap: var(--space-2); }
  .wording-error { display: flex; flex-wrap: wrap; align-items: center; gap: var(--space-2); padding: var(--space-2) var(--space-4); }
  .wording-error p { margin: 0; }
  .wording-list { margin: 0; padding: 0; list-style: none; }
  .wording-row { display: grid; grid-template-columns: minmax(0, 1fr) auto; align-items: center; gap: var(--space-3); width: 100%; min-height: 56px; border: 0; border-top: 1px solid var(--color-edge); padding: var(--space-3) var(--space-4); background: transparent; color: var(--color-ink); font: inherit; text-align: left; cursor: pointer; }
  .wording-row:hover { background: var(--row-hover); }
  .wording-row:focus-visible { outline: 2px solid var(--focus-ring); outline-offset: -2px; }
  .wording-row > span { display: grid; gap: 2px; min-width: 0; }
  .wording-row strong { display: flex; flex-wrap: wrap; align-items: center; gap: var(--space-2); font-size: 1rem; line-height: 1.5rem; font-weight: 400; }
  .wording-row small { overflow: hidden; color: var(--color-ink-muted); font-size: var(--text-sm); text-overflow: ellipsis; white-space: nowrap; }
  .editor { display: grid; gap: var(--space-4); }
  .placeholders { display: flex; flex-wrap: wrap; align-items: center; gap: var(--space-2); }
  .placeholders > span, .box > span, .preview > span { color: var(--color-ink-muted); font-size: var(--text-xs); font-weight: 500; }
  .placeholders > span { flex-basis: 100%; }
  .chip { min-height: 32px; border: 1px solid var(--color-edge-strong); border-radius: var(--radius-sm); padding: 0 var(--space-3); background: transparent; color: var(--color-ink); font: 500 var(--text-xs) / 1 var(--font-mono, ui-monospace, monospace); cursor: pointer; }
  .chip:hover:not(:disabled) { background: var(--row-hover); }
  .chip:focus-visible { outline: 2px solid var(--focus-ring); outline-offset: 2px; }
  .box { display: grid; gap: var(--space-1); min-width: 0; }
  .box textarea { width: 100%; min-width: 0; border: 1px solid var(--color-edge); border-radius: var(--radius-md); padding: var(--space-3); background: var(--color-panel-raised); color: var(--color-ink); font: inherit; font-size: var(--text-sm); resize: vertical; }
  .box textarea:focus-visible { border-color: var(--color-signal); outline: 1px solid var(--color-signal); }
  .box textarea[aria-invalid="true"] { border-color: var(--danger); }
  .box small, .editor-actions small { color: var(--color-ink-muted); font-size: var(--text-xs); }
  .problem { color: var(--danger); font-size: var(--text-xs); }
  .preview { display: grid; gap: var(--space-1); border-radius: var(--radius-md); padding: var(--space-3); background: var(--color-panel-raised); font-size: var(--text-sm); overflow-wrap: anywhere; }
  .preview p { margin: 0; }
  .preview .muted { color: var(--color-ink-muted); }
  .editor-actions { display: flex; flex-wrap: wrap; align-items: center; justify-content: space-between; gap: var(--space-2); }
</style>
