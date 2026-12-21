<script lang="ts">
  import { onMount, untrack } from "svelte";
  import { ListMusic, Plus, Shuffle, Trash2 } from "@lucide/svelte";
  import { home } from "$lib/api";
  import { ApiError } from "$lib/api-client";
  import { relativeTime } from "$lib/activity";
  import { countLabel } from "$lib/count-label";
  import { createRefreshScheduler, liveUpdates } from "$lib/live-updates.svelte";
  import { toast } from "$lib/toasts";
  import { formatCount } from "$lib/intelligence";
  import {
    smartPlaylists,
    type MixRecipeSource,
    type SmartPlaylistCard,
    type SmartPlaylistFields,
    type SmartPlaylistPreview,
  } from "$lib/smart-playlists";
  import {
    cardSummary,
    draftFromCard,
    draftProblem,
    emptyDraft,
    fieldFor,
    hourLabel,
    inputFromDraft,
    newRow,
    operatorLabel,
    playlistField,
    shareTotal,
    sortOptions,
    sourceLabels,
    starters,
    toggleSource,
    valueKind,
    weekdays,
    withOperator,
    type SmartDraft,
    type SmartRow,
  } from "$lib/smart-playlist-editor";
  import PageStatus from "./patterns/PageStatus.svelte";
  import PageHeader from "./patterns/PageHeader.svelte";
  import Field from "./patterns/Field.svelte";
  import Notice from "./patterns/Notice.svelte";
  import { Input, Textarea } from "./ui/input";
  import ItemRow from "./patterns/ItemRow.svelte";
  import StatePill from "./patterns/StatePill.svelte";
  import RowsSkeleton from "./patterns/RowsSkeleton.svelte";
  import ErrorState from "./patterns/ErrorState.svelte";
  import EmptyState from "./patterns/EmptyState.svelte";
  import SidePanel from "./patterns/SidePanel.svelte";
  import SegmentedNav from "./SegmentedNav.svelte";
  import SelectField from "./SelectField.svelte";
  import ConfirmDialog from "./ConfirmDialog.svelte";
  import { Button } from "./ui/button";
  import { Checkbox } from "./ui/checkbox";
  import { Switch } from "./ui/switch";

  let { administrator = false }: { administrator?: boolean } = $props();

  let playlists = $state<SmartPlaylistCard[] | null>(null),
    fields = $state<SmartPlaylistFields | null>(null);
  let loading = $state(true),
    error = $state("");
  let providers = $state(new Map<string, string>());
  let open = $state(false),
    editingId = $state<string | null>(null),
    draft = $state<SmartDraft>(emptyDraft());
  let preview = $state<SmartPlaylistPreview | null>(null),
    previewing = $state(false),
    previewError = $state("");
  let saving = $state(false),
    saveError = $state(""),
    refreshing = $state(false),
    deleting = $state(false),
    confirmDelete = $state(false);
  let revision = 0,
    previewRequest = 0,
    disposed = false;

  const editing = $derived(playlists?.find(item => item.id === editingId) ?? null);
  const problem = $derived(draftProblem(draft, fields));
  const previewProblem = $derived(draftProblem(draft, fields, false));
  const fieldOptions = $derived([
    ...(fields?.fields ?? []).map(field => ({ value: field.name, label: field.label })),
    ...((playlists ?? []).some(item => item.id !== editingId)
      ? [{ value: playlistField.name, label: playlistField.label }]
      : []),
  ]);
  const playlistOptions = $derived(
    (playlists ?? []).filter(item => item.id !== editingId).map(item => ({ value: item.id, label: item.name })),
  );
  const sourceOptions = $derived([
    { value: "library", label: "Your library" },
    ...[...providers].map(([value, label]) => ({ value, label })),
  ]);
  const designedCount = $derived((playlists ?? []).filter(item => item.kind === "recipe").length);
  const hiddenCount = $derived((playlists ?? []).filter(item => !item.inApps).length);
  const statusItems = $derived(
    playlists
      ? [
          { label: countLabel(playlists.length - designedCount, "smart playlist"), emphasis: true },
          ...(designedCount ? [{ label: countLabel(designedCount, "designed mix", "designed mixes") }] : []),
          ...(hiddenCount ? [{ label: `${formatCount(hiddenCount)} not in your apps`, hideOnPhone: true }] : []),
        ]
      : [],
  );

  async function refresh() {
    const current = ++revision;
    try {
      const [list, catalogue] = await Promise.all([
        smartPlaylists.list(),
        fields ? Promise.resolve(fields) : smartPlaylists.fields(),
      ]);
      if (current !== revision || disposed) return;
      playlists = list;
      fields = catalogue;
      error = "";
    } catch (cause) {
      if (current === revision && !disposed)
        error = cause instanceof Error ? cause.message : "Your smart playlists could not be loaded.";
    } finally {
      if (current === revision && !disposed) loading = false;
    }
  }

  function startNew(start?: SmartDraft) {
    editingId = null;
    draft = start ?? {
      ...emptyDraft(),
      rows: fields?.fields[0] ? [newRow(fields.fields.find(field => field.name === "loved") ?? fields.fields[0])] : [],
    };
    preview = null;
    saveError = "";
    open = true;
  }
  function edit(card: SmartPlaylistCard) {
    editingId = card.id;
    draft = draftFromCard(card, fields);
    preview = null;
    saveError = "";
    open = true;
  }

  function addRow() {
    const field = fields?.fields.find(item => !draft.rows.some(row => row.field === item.name)) ?? fields?.fields[0];
    if (field) draft.rows = [...draft.rows, newRow(field)];
  }
  function updateRow(key: string, change: (row: SmartRow) => SmartRow) {
    draft.rows = draft.rows.map(row => (row.key === key ? change(row) : row));
  }
  function chooseField(row: SmartRow, name: string) {
    const field = fieldFor(name, fields);
    if (field && field.name !== row.field) updateRow(row.key, current => ({ ...newRow(field), key: current.key }));
  }

  // The preview follows the editor, a moment after the last change.
  $effect(() => {
    if (!open) return;
    const snapshot = $state.snapshot(draft) as SmartDraft;
    if (previewProblem) {
      previewing = false;
      previewError = "";
      return;
    }
    const current = ++previewRequest;
    previewing = true;
    previewError = "";
    const timer = setTimeout(async () => {
      try {
        const result = await smartPlaylists.preview({
          ...inputFromDraft(
            snapshot,
            untrack(() => fields),
          ),
          name: snapshot.name.trim() || "Preview",
        });
        if (!disposed && current === previewRequest) preview = result;
      } catch (cause) {
        if (!disposed && current === previewRequest)
          previewError =
            cause instanceof ApiError && cause.status === 400
              ? cause.message
              : "The preview could not be loaded. Change a rule to try again.";
      } finally {
        if (!disposed && current === previewRequest) previewing = false;
      }
    }, 400);
    return () => clearTimeout(timer);
  });

  async function save() {
    if (saving || problem) return;
    saving = true;
    saveError = "";
    const input = inputFromDraft($state.snapshot(draft) as SmartDraft, fields, editing?.revision);
    try {
      const saved = editing ? await smartPlaylists.update(editing.id, input) : await smartPlaylists.create(input);
      if (disposed) return;
      playlists = editing
        ? (playlists ?? []).map(item => (item.id === saved.id ? saved : item))
        : [...(playlists ?? []), saved];
      editingId = saved.id;
      draft = draftFromCard(saved, fields);
      toast.success(
        saved.inApps ? `${saved.name} is saved. Your apps show it as a playlist.` : `${saved.name} is saved.`,
      );
    } catch (cause) {
      if (disposed) return;
      saveError =
        cause instanceof ApiError && cause.status === 409
          ? `${cause.message} Your changes are still here.`
          : cause instanceof ApiError && cause.status === 400
            ? cause.message
            : "It could not be saved. Try again.";
    } finally {
      if (!disposed) saving = false;
    }
  }

  async function refreshNow() {
    if (!editing || refreshing) return;
    refreshing = true;
    try {
      await smartPlaylists.refresh(editing.id);
      toast.success(`Working out ${editing.name} again. Its songs update in a moment.`);
    } catch (cause) {
      toast.error(
        cause instanceof ApiError && cause.status === 409
          ? cause.message
          : `${editing.name} could not be refreshed. Try again.`,
      );
    } finally {
      refreshing = false;
    }
  }

  async function remove() {
    if (!editing || deleting) return;
    const removed = editing;
    deleting = true;
    try {
      await smartPlaylists.delete(removed.id);
      playlists = (playlists ?? []).filter(item => item.id !== removed.id);
      confirmDelete = false;
      open = false;
      editingId = null;
      toast.success(`${removed.name} is deleted and has left your apps.`);
    } catch {
      toast.error(`${removed.name} could not be deleted. Try again.`);
    } finally {
      deleting = false;
    }
  }

  function sourceName(source: string) {
    return source === "library" ? "Your library" : (providers.get(source) ?? source);
  }
  function setRecipeSource(source: MixRecipeSource, on: boolean) {
    draft.recipe = toggleSource(draft.recipe, source, on);
  }
  function setShare(source: MixRecipeSource, value: string) {
    draft.recipe = {
      ...draft.recipe,
      ingredients: draft.recipe.ingredients.map(item =>
        item.source === source ? { ...item, share: Math.max(0, Math.min(100, Math.round(Number(value) || 0))) } : item,
      ),
    };
  }

  const scheduler = createRefreshScheduler(refresh, 250, 1000);
  onMount(() => {
    void refresh();
    void home
      .schema()
      .then(schema => {
        if (!disposed) providers = new Map(schema.providers.map(item => [item.id, item.name]));
      })
      .catch(() => {});
    const unsubscribe = liveUpdates.subscribe(() => {
      if (document.visibilityState !== "hidden" && !open) scheduler.schedule();
    }, 10000);
    return () => {
      disposed = true;
      ++revision;
      unsubscribe();
      scheduler.cancel();
    };
  });
</script>

<section class="smart-page" class:panel-open={open} aria-label="Smart playlists">
  <PageHeader
    title="Smart playlists"
    description="Playlists that keep themselves up to date from rules you write, such as hearted songs you haven't played in a while. Allstarr works them out again as you listen, and your apps show them as playlists."
    class="smart-heading"
  >
    {#snippet actions()}{#if playlists?.length}<Button onclick={() => startNew()} disabled={!fields}>
          <Plus size={16} aria-hidden="true" />New smart playlist
        </Button>{/if}{/snippet}
  </PageHeader>
  {#if playlists?.length}<PageStatus label="Smart playlist summary" items={statusItems} />{/if}
  {#if error}<ErrorState
      {administrator}
      title="Your smart playlists are unavailable"
      detail={error}
      onretry={refresh}
    />{/if}
  {#if loading && !playlists}<RowsSkeleton count={4} label="Loading smart playlists" />
  {:else if playlists?.length}
    <div class="smart-list">
      {#each playlists as card (card.id)}
        <ItemRow
          title={card.name}
          subtitle={card.description}
          selected={open && editingId === card.id}
          attention={Boolean(card.shortfall)}
          onclick={() => edit(card)}
          actionLabel={`Edit ${card.name}`}
        >
          {#snippet leading()}<span class="smart-icon">
              {#if card.kind === "recipe"}<Shuffle size={18} aria-hidden="true" />{:else}<ListMusic
                  size={18}
                  aria-hidden="true"
                />{/if}
            </span>{/snippet}
          {#snippet chips()}<span class="smart-meta">
              {cardSummary(card, value => relativeTime(value, "just now"))}
            </span>{/snippet}
          {#snippet pill()}
            {#if !card.inApps}<StatePill compact filled={false} text="Not in your apps" />
            {:else if card.kind === "recipe"}<StatePill compact tone="info" text="Designed mix" />
            {:else}<StatePill compact tone="ok" text="In your apps" />{/if}
          {/snippet}
        </ItemRow>
      {/each}
    </div>
  {:else if playlists && !error}
    <EmptyState
      title="No smart playlists yet"
      description="Write a few rules and Allstarr keeps the playlist current in every app. Start from one of these or from nothing."
    >
      {#snippet action()}
        {#each starters as starter (starter.id)}<Button
            variant="outline"
            disabled={!fields}
            onclick={() => startNew(starter.draft(fields))}
          >
            {starter.name}
          </Button>{/each}
        <Button disabled={!fields} onclick={() => startNew()}>
          <Plus size={16} aria-hidden="true" />New smart playlist
        </Button>
      {/snippet}
    </EmptyState>
  {/if}
</section>

<SidePanel
  bind:open
  title={editing ? editing.name : draft.kind === "recipe" ? "New designed mix" : "New smart playlist"}
  description={editing ? editing.description : "Choose the songs with rules. The preview follows as you type."}
  browsable={false}
  persistenceKey="smart-playlist"
  width={560}
  wrapTitle
  onclose={() => {
    editingId = null;
    preview = null;
  }}
>
  <form
    class="smart-editor"
    onsubmit={event => {
      event.preventDefault();
      void save();
    }}
  >
    <Field label="Name">
      {#snippet children({ id, describedby, invalid })}<Input
          {id}
          aria-describedby={describedby}
          {invalid}
          maxlength={200}
          required
          bind:value={draft.name}
          placeholder="Forgotten hearts"
          disabled={saving}
        />{/snippet}
    </Field>
    <div class="editor-group">
      <strong id="smart-kind-label">Kind</strong>
      <SegmentedNav
        variant="segments"
        label="Kind"
        items={[
          { id: "rules", label: "Smart playlist" },
          { id: "recipe", label: "Designed mix" },
        ]}
        active={draft.kind}
        onchange={value => {
          draft.kind = value as SmartDraft["kind"];
        }}
      />
      <small>
        {draft.kind === "rules"
          ? "Every song that meets the rules, kept current as you listen."
          : "A fresh mix on a schedule, made from shares of sources you choose. Rules below keep songs out."}
      </small>
    </div>

    {#if draft.kind === "recipe"}
      <fieldset class="editor-group recipe" disabled={saving}>
        <legend>Recipe</legend>
        <Field label="Songs" class="recipe-size">
          {#snippet children({ id, describedby, invalid })}<Input
              {id}
              aria-describedby={describedby}
              {invalid}
              type="number"
              aria-label="Songs in the mix"
              min={10}
              max={100}
              bind:value={draft.recipe.size}
            />{/snippet}
        </Field>
        <div class="recipe-sources" role="group" aria-label="Sources">
          {#each Object.entries(sourceLabels) as [source, label] (source)}{@const ingredient =
              draft.recipe.ingredients.find(item => item.source === source)}
            <div class="recipe-source">
              <label class="recipe-check">
                <Checkbox
                  checked={Boolean(ingredient)}
                  aria-label={label.label}
                  onCheckedChange={value => setRecipeSource(source as MixRecipeSource, value === true)}
                /><span><strong>{label.label}</strong><small>{label.detail}</small></span>
              </label>
              {#if ingredient}<span class="share">
                  <Field label={`Share for ${label.label.toLowerCase()}`} hideLabel>
                    {#snippet children({ id, describedby, invalid })}<Input
                        {id}
                        aria-describedby={describedby}
                        {invalid}
                        type="number"
                        min={1}
                        max={100}
                        value={ingredient.share}
                        oninput={event => setShare(source as MixRecipeSource, event.currentTarget.value)}
                      />{/snippet}
                  </Field><span aria-hidden="true">%</span>
                </span>{/if}
            </div>
          {/each}
          <small class:share-warning={shareTotal(draft.recipe) !== 100} role="status">
            Shares add up to {shareTotal(draft.recipe)}%{shareTotal(draft.recipe) === 100
              ? "."
              : ". Make them add up to 100%."}
          </small>
        </div>
        <div class="recipe-when">
          <label class="field compact">
            <span>Made again</span><SelectField
              label="Made again"
              value={draft.recipe.weekday == null ? "" : String(draft.recipe.weekday)}
              options={[
                { value: "", label: "Every day" },
                ...weekdays.map((day, index) => ({ value: String(index), label: `Every ${day}` })),
              ]}
              onchange={value => {
                draft.recipe.weekday = value === "" ? null : Number(value);
              }}
            />
          </label>
          <label class="field compact">
            <span>At</span><SelectField
              label="At"
              value={String(draft.recipe.hour)}
              options={Array.from({ length: 24 }, (_, hour) => ({ value: String(hour), label: hourLabel(hour) }))}
              onchange={value => {
                draft.recipe.hour = Number(value);
              }}
            />
          </label>
        </div>
        <label class="editor-switch">
          <span>
            <strong>Widen the sources when too few songs fit</strong><small>Your rules are never loosened.</small>
          </span><Switch bind:checked={draft.recipe.broaden} aria-label="Widen the sources when too few songs fit" />
        </label>
      </fieldset>
    {/if}

    <fieldset class="editor-group rules" disabled={saving}>
      <legend>{draft.kind === "recipe" ? "Only songs that match" : "Songs that match"}</legend>
      {#if draft.json !== null}
        <p class="muted">
          These rules have groups inside groups, so they're shown as written. Edit them here or start over with simple
          rules.
        </p>
        <Field label="Rules as JSON" hideLabel>
          {#snippet children({ id, describedby, invalid })}<Textarea
              {id}
              aria-describedby={describedby}
              {invalid}
              rows={10}
              spellcheck="false"
              class="rules-json"
              bind:value={draft.json}
            />{/snippet}
        </Field>
        <Button
          type="button"
          variant="text"
          size="sm"
          onclick={() => {
            draft.json = null;
            draft.rows = [];
            addRow();
          }}
        >
          Start over with simple rules
        </Button>
      {:else}
        {#if draft.rows.length > 1}
          <div class="match-choice">
            <span>Match</span><SegmentedNav
              variant="segments"
              label="Match"
              items={[
                { id: "all", label: "All rules" },
                { id: "any", label: "Any rule" },
              ]}
              active={draft.match}
              onchange={value => {
                draft.match = value as "all" | "any";
              }}
            />
          </div>
        {/if}
        {#if !draft.rows.length}<p class="muted">
            {draft.kind === "recipe"
              ? "No rules: every song from the sources can be chosen."
              : "Add a rule to choose songs."}
          </p>{/if}
        <ol class="rule-rows">
          {#each draft.rows as row, index (row.key)}{@const field = fieldFor(row.field, fields)}{@const kind =
              valueKind(row, field)}
            <li
              class="rule-row"
              class:wide={kind === "number-range" || kind === "date-range"}
              aria-label={`Rule ${index + 1}`}
            >
              <SelectField
                class="rule-field"
                label={`Rule ${index + 1} field`}
                value={row.field}
                options={fieldOptions}
                onchange={value => chooseField(row, value)}
              />
              <SelectField
                class="rule-operator"
                label={`Rule ${index + 1} test`}
                value={row.operator}
                options={(field?.operators ?? []).map(operator => ({
                  value: operator,
                  label: operatorLabel(operator, field),
                }))}
                onchange={value => field && updateRow(row.key, current => withOperator(current, field, value))}
              />
              <div class="rule-value">
                {#if kind === "text"}<Field label={`Rule ${index + 1} value`} hideLabel>
                    {#snippet children({ id, describedby, invalid })}<Input
                        {id}
                        aria-describedby={describedby}
                        {invalid}
                        maxlength={200}
                        value={row.value}
                        list={row.field === "version" ? "smart-versions" : undefined}
                        oninput={event =>
                          updateRow(row.key, current => ({ ...current, value: event.currentTarget.value }))}
                      />{/snippet}
                  </Field>
                {:else if kind === "number"}<Field label={`Rule ${index + 1} value`} hideLabel>
                    {#snippet children({ id, describedby, invalid })}<Input
                        {id}
                        aria-describedby={describedby}
                        {invalid}
                        type="number"
                        value={row.value}
                        oninput={event =>
                          updateRow(row.key, current => ({ ...current, value: event.currentTarget.value }))}
                      />{/snippet}
                  </Field>{#if field?.unit}<span class="unit">{field.unit}</span>{/if}
                {:else if kind === "days"}<Field label={`Rule ${index + 1} days`} hideLabel>
                    {#snippet children({ id, describedby, invalid })}<Input
                        {id}
                        aria-describedby={describedby}
                        {invalid}
                        type="number"
                        min={1}
                        value={row.value}
                        oninput={event =>
                          updateRow(row.key, current => ({ ...current, value: event.currentTarget.value }))}
                      />{/snippet}
                  </Field><span class="unit">days</span>
                {:else if kind === "date"}<Field label={`Rule ${index + 1} date`} hideLabel>
                    {#snippet children({ id, describedby, invalid })}<Input
                        {id}
                        aria-describedby={describedby}
                        {invalid}
                        type="date"
                        value={row.value}
                        oninput={event =>
                          updateRow(row.key, current => ({ ...current, value: event.currentTarget.value }))}
                      />{/snippet}
                  </Field>
                {:else if kind === "number-range"}<Field label={`Rule ${index + 1} from`} hideLabel>
                    {#snippet children({ id, describedby, invalid })}<Input
                        {id}
                        aria-describedby={describedby}
                        {invalid}
                        type="number"
                        value={row.value}
                        oninput={event =>
                          updateRow(row.key, current => ({ ...current, value: event.currentTarget.value }))}
                      />{/snippet}
                  </Field><span class="unit">to</span><Field label={`Rule ${index + 1} to`} hideLabel>
                    {#snippet children({ id, describedby, invalid })}<Input
                        {id}
                        aria-describedby={describedby}
                        {invalid}
                        type="number"
                        value={row.value2}
                        oninput={event =>
                          updateRow(row.key, current => ({ ...current, value2: event.currentTarget.value }))}
                      />{/snippet}
                  </Field>
                {:else if kind === "date-range"}<Field label={`Rule ${index + 1} from`} hideLabel>
                    {#snippet children({ id, describedby, invalid })}<Input
                        {id}
                        aria-describedby={describedby}
                        {invalid}
                        type="date"
                        value={row.value}
                        oninput={event =>
                          updateRow(row.key, current => ({ ...current, value: event.currentTarget.value }))}
                      />{/snippet}
                  </Field><span class="unit">to</span><Field label={`Rule ${index + 1} to`} hideLabel>
                    {#snippet children({ id, describedby, invalid })}<Input
                        {id}
                        aria-describedby={describedby}
                        {invalid}
                        type="date"
                        value={row.value2}
                        oninput={event =>
                          updateRow(row.key, current => ({ ...current, value2: event.currentTarget.value }))}
                      />{/snippet}
                  </Field>
                {:else if kind === "playlist"}<SelectField
                    label={`Rule ${index + 1} playlist`}
                    value={row.value}
                    placeholder="Choose a playlist"
                    options={playlistOptions}
                    onchange={value => updateRow(row.key, current => ({ ...current, value }))}
                  />
                {:else if kind === "source"}<SelectField
                    label={`Rule ${index + 1} source`}
                    value={row.value}
                    placeholder="Choose a source"
                    options={sourceOptions}
                    onchange={value => updateRow(row.key, current => ({ ...current, value }))}
                  />{/if}
              </div>
              <Button
                type="button"
                variant="ghost"
                size="icon"
                aria-label={`Remove rule ${index + 1}`}
                onclick={() => {
                  draft.rows = draft.rows.filter(item => item.key !== row.key);
                }}
              >
                <Trash2 size={16} aria-hidden="true" />
              </Button>
            </li>
          {/each}
        </ol>
        <datalist id="smart-versions">
          {#each ["live", "remix", "acoustic", "instrumental", "demo", "remaster", "edit", "karaoke"] as tag}<option
              value={tag}
            ></option>{/each}
        </datalist>
        <Button
          type="button"
          variant="text"
          size="sm"
          class="add-rule"
          disabled={draft.rows.length >= (fields?.maximumRules ?? 50)}
          onclick={addRow}
        >
          <Plus size={16} aria-hidden="true" />Add rule
        </Button>
      {/if}
    </fieldset>

    {#if draft.kind === "rules"}
      <fieldset class="editor-group order" disabled={saving}>
        <legend>Order and size</legend>
        <div class="order-fields">
          <label class="field compact">
            <span>Sort by</span><SelectField
              label="Sort by"
              value={draft.sort}
              options={sortOptions(fields, draft.sort)}
              onchange={value => {
                draft.sort = value;
              }}
            />
          </label>
          <label class="field compact">
            <span>Direction</span><SelectField
              label="Direction"
              value={draft.order}
              options={[
                { value: "asc", label: "Lowest or earliest first" },
                { value: "desc", label: "Highest or latest first" },
              ]}
              onchange={value => {
                draft.order = value as "asc" | "desc";
              }}
            />
          </label>
          <Field label="Keep at most">
            {#snippet children({ id, describedby, invalid })}<Input
                {id}
                aria-describedby={describedby}
                {invalid}
                type="number"
                min={1}
                max={fields?.maximumLimit ?? 1000}
                placeholder={`${formatCount(fields?.maximumLimit ?? 1000)} songs`}
                bind:value={draft.limit}
              />{/snippet}
          </Field>
        </div>
      </fieldset>
    {/if}

    <label class="editor-switch">
      <span><strong>In your apps</strong><small>As a playlist you can play but not edit there.</small></span><Switch
        bind:checked={draft.inApps}
        disabled={saving}
        aria-label="In your apps"
      />
    </label>

    <section class="smart-preview" aria-label="Preview" aria-busy={previewing}>
      <header>
        <h3>Preview</h3>
        {#if preview && !previewProblem}<small>
            {preview.matched === 1 ? "1 song matches" : `${formatCount(preview.matched)} songs match`} now
          </small>{/if}
      </header>
      {#if previewProblem}<p class="muted">{previewProblem}</p>
      {:else if previewError}<Notice tone="error" urgent>{previewError}</Notice>
      {:else if previewing && !preview}<RowsSkeleton count={3} label="Loading the preview" />
      {:else if preview}
        <div class:stale={previewing}>
          <p class="preview-description">{preview.description}</p>
          {#if preview.shortfall}<Notice tone="warn">{preview.shortfall}</Notice>{/if}
          {#if preview.songs.length}
            <ol class="preview-songs">
              {#each preview.songs as item, index (`${index}:${item.song.id}`)}
                <li>
                  <span class="position" aria-hidden="true">{index + 1}</span><span class="song">
                    <strong>{item.song.title}</strong><small>
                      {[item.song.artist, item.reason || sourceName(item.source)].filter(Boolean).join(" · ")}
                    </small>
                  </span>
                </li>
              {/each}
            </ol>
            {#if preview.matched > preview.songs.length}<p class="muted">
                Showing the first {formatCount(preview.songs.length)}.
              </p>{/if}
          {:else}<p class="muted">No songs match these rules yet.</p>{/if}
        </div>
        <p class="sr-only" role="status">
          {previewing ? "Updating the preview" : `${countLabel(preview.matched, "song")} match.`}
        </p>
      {/if}
    </section>
    {#if saveError}<Notice tone="error" urgent>{saveError}</Notice>{/if}
    <button type="submit" hidden aria-hidden="true" tabindex="-1"></button>
  </form>
  {#snippet footer()}
    <div class="editor-footer">
      {#if editing}
        <div class="secondary">
          <Button
            type="button"
            variant="text"
            size="sm"
            class="rounded-full"
            disabled={saving || deleting}
            onclick={() => {
              confirmDelete = true;
            }}
          >
            Delete
          </Button>
          <Button
            type="button"
            variant="text"
            size="sm"
            class="rounded-full"
            disabled={saving || refreshing}
            onclick={() => void refreshNow()}
          >
            {refreshing ? "Refreshing…" : "Refresh now"}
          </Button>
        </div>
      {:else}<span></span>{/if}
      <Button
        type="button"
        size="sm"
        class="rounded-full"
        disabled={saving || Boolean(problem)}
        title={problem ?? undefined}
        onclick={() => void save()}
      >
        {saving ? "Saving…" : editing ? "Save changes" : "Save"}
      </Button>
    </div>
  {/snippet}
</SidePanel>

<ConfirmDialog
  bind:open={confirmDelete}
  title={`Delete ${editing?.name ?? "this smart playlist"}?`}
  description="It leaves your apps. The songs stay in your library and services."
  confirmLabel={deleting ? "Deleting…" : "Delete"}
  disabled={deleting}
  closeOnConfirm={false}
  onConfirm={() => void remove()}
/>

<style>
  .smart-page {
    display: grid;
    min-width: 0;
    align-content: start;
    justify-items: start;
    gap: 18px;
  }
  .smart-page > :global(*) {
    max-width: 100%;
  }
  .smart-page > :global(.smart-heading) {
    width: 100%;
  }
  .smart-list {
    width: 100%;
    min-width: 0;
    overflow: hidden;
    border: 1px solid var(--color-edge);
    border-radius: var(--radius-list);
  }
  .smart-icon {
    display: grid;
    width: 100%;
    height: 100%;
    place-items: center;
    background: var(--color-panel-raised);
    color: var(--color-ink-muted);
  }
  .smart-meta {
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
    line-height: 1.4;
    overflow-wrap: anywhere;
  }
  .smart-editor {
    display: grid;
    gap: var(--space-5);
    min-width: 0;
  }
  .editor-group {
    display: grid;
    gap: var(--space-2);
    min-width: 0;
    margin: 0;
    padding: 0;
    border: 0;
  }
  .editor-group > strong,
  .editor-group > legend {
    margin-bottom: var(--space-1);
    padding: 0;
    font-size: var(--text-sm);
    font-weight: 600;
  }
  .editor-group small,
  .muted,
  .smart-preview header small {
    margin: 0;
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
    line-height: 1.5;
  }
  .smart-editor :global(.rules-json) {
    min-height: 10rem;
    font-family: var(--font-mono, monospace);
    font-size: var(--text-xs);
  }
  .match-choice {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: var(--space-3);
    font-size: var(--text-sm);
  }
  .rule-rows {
    display: grid;
    gap: var(--space-2);
    margin: 0;
    padding: 0;
    list-style: none;
  }
  .rule-row {
    display: grid;
    grid-template-columns: minmax(0, 1fr) minmax(0, 1fr) minmax(0, 1.3fr) auto;
    align-items: center;
    gap: var(--space-2);
    min-width: 0;
  }
  .rule-value {
    display: flex;
    align-items: center;
    gap: var(--space-2);
    min-width: 0;
  }
  /* Two values need the row's width, so they take a line of their own under the field and test. */
  .rule-row.wide .rule-value {
    grid-column: 1 / 4;
    grid-row: 2;
  }
  .rule-row.wide > :global(:last-child) {
    grid-column: 4;
    grid-row: 1;
  }
  .rule-value > :global(.ui-field) {
    flex: 1 1 0;
  }
  .rule-value :global(.select-trigger) {
    width: 100%;
  }
  .unit {
    flex: 0 0 auto;
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
  }
  .smart-editor :global(.add-rule) {
    justify-self: start;
  }
  .recipe {
    gap: var(--space-3);
  }
  .recipe > :global(.recipe-size) {
    max-width: 12rem;
  }
  .recipe-sources {
    display: grid;
    gap: var(--space-1);
  }
  .recipe-source {
    display: flex;
    align-items: center;
    justify-content: space-between;
    gap: var(--space-3);
    min-width: 0;
  }
  .recipe-check {
    display: flex;
    align-items: center;
    gap: var(--space-3);
    min-width: 0;
    min-height: 44px;
    cursor: pointer;
  }
  .recipe-check > span {
    display: grid;
    gap: 2px;
    min-width: 0;
  }
  .recipe-check strong {
    font-size: var(--text-sm);
    font-weight: 500;
  }
  .share {
    display: flex;
    flex: 0 0 auto;
    align-items: center;
    gap: var(--space-1);
    color: var(--color-ink-muted);
    font-size: var(--text-sm);
  }
  .share :global(.ui-input) {
    width: 4.5rem;
    padding-inline: var(--space-2);
    text-align: right;
  }
  .share-warning {
    color: var(--danger) !important;
  }
  .recipe-when,
  .order-fields {
    display: grid;
    grid-template-columns: repeat(auto-fit, minmax(10rem, 1fr));
    gap: var(--space-3);
  }
  .editor-switch {
    display: flex;
    align-items: center;
    justify-content: space-between;
    gap: var(--space-3);
    min-height: 44px;
    cursor: pointer;
  }
  .editor-switch > span {
    display: grid;
    gap: 2px;
    min-width: 0;
  }
  .editor-switch strong {
    font-size: var(--text-sm);
    font-weight: 600;
  }
  .editor-switch small {
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
  }
  .smart-preview {
    display: grid;
    gap: var(--space-3);
    min-width: 0;
    padding-top: var(--space-4);
    border-top: 1px solid var(--color-edge);
  }
  .smart-preview header {
    display: flex;
    flex-wrap: wrap;
    align-items: baseline;
    justify-content: space-between;
    gap: var(--space-1) var(--space-3);
  }
  .smart-preview h3 {
    margin: 0;
    font-size: var(--text-sm);
    font-weight: 600;
  }
  .smart-preview > div {
    display: grid;
    gap: var(--space-3);
    transition: opacity 150ms;
  }
  .smart-preview > div.stale {
    opacity: 0.6;
  }
  .preview-description {
    margin: 0;
    font-size: var(--text-sm);
    line-height: 1.5;
    overflow-wrap: anywhere;
  }
  .preview-songs {
    display: grid;
    gap: var(--space-2);
    margin: 0;
    padding: 0;
    list-style: none;
  }
  .preview-songs li {
    display: flex;
    align-items: baseline;
    gap: var(--space-3);
    min-width: 0;
  }
  .position {
    flex: 0 0 1.75rem;
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
    text-align: right;
    font-variant-numeric: tabular-nums;
  }
  .song {
    display: grid;
    gap: 2px;
    min-width: 0;
    overflow-wrap: anywhere;
  }
  .song strong {
    font-size: var(--text-sm);
    font-weight: 500;
  }
  .song small {
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
  }
  .editor-footer {
    display: flex;
    width: 100%;
    min-width: 0;
    flex-wrap: wrap;
    align-items: center;
    justify-content: space-between;
    gap: var(--space-2);
  }
  .editor-footer .secondary {
    display: flex;
    flex-wrap: wrap;
    gap: var(--space-1);
  }
  @media (prefers-reduced-motion: reduce) {
    .smart-preview > div {
      transition: none;
    }
  }
  @media (max-width: 650px) {
    .rule-row {
      grid-template-columns: minmax(0, 1fr) minmax(0, 1fr) auto;
      padding-bottom: var(--space-2);
      border-bottom: 1px solid var(--color-edge);
    }
    .rule-value,
    .rule-row.wide .rule-value {
      grid-column: 1 / 3;
      grid-row: 2;
    }
    .rule-row > :global(:last-child),
    .rule-row.wide > :global(:last-child) {
      grid-column: 3;
      grid-row: 1;
    }
  }
</style>
