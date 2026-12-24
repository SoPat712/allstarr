<!--
  The component gallery: every shared piece from lib/components/patterns and the ui/ controls, each with normal text,
  long text (stretched like a translation, plus a word with no break in it) and nothing in it, at the page's width
  and in 720, 480 and 320px boxes, the room a page has beside a side panel. tests/component-gallery.e2e.ts measures
  it at desktop and phone widths in both themes. A new shared piece gets a section here.
-->
<script lang="ts">
  import { onMount, type Snippet } from "svelte";
  import { CircleCheck, Download, Music, Plus, RefreshCw, Search, TriangleAlert } from "@lucide/svelte";
  import AdvancedFold from "$lib/components/patterns/AdvancedFold.svelte";
  import AppDialog from "$lib/components/patterns/AppDialog.svelte";
  import AppMark from "$lib/components/patterns/AppMark.svelte";
  import DataTable, { type DataColumn, type SortDirection } from "$lib/components/patterns/DataTable.svelte";
  import EmptyState from "$lib/components/patterns/EmptyState.svelte";
  import ErrorState from "$lib/components/patterns/ErrorState.svelte";
  import Field from "$lib/components/patterns/Field.svelte";
  import FilterSegments from "$lib/components/patterns/FilterSegments.svelte";
  import GroupedRow from "$lib/components/patterns/GroupedRow.svelte";
  import InlineLoading from "$lib/components/patterns/InlineLoading.svelte";
  import ItemRow from "$lib/components/patterns/ItemRow.svelte";
  import LikedSongsArt from "$lib/components/patterns/LikedSongsArt.svelte";
  import Notice from "$lib/components/patterns/Notice.svelte";
  import OverflowMenu, { type MenuAction } from "$lib/components/patterns/OverflowMenu.svelte";
  import PageHeader from "$lib/components/patterns/PageHeader.svelte";
  import PageStatus from "$lib/components/patterns/PageStatus.svelte";
  import RowsSkeleton from "$lib/components/patterns/RowsSkeleton.svelte";
  import SavedMark from "$lib/components/patterns/SavedMark.svelte";
  import SidePanel from "$lib/components/patterns/SidePanel.svelte";
  import SplitButton from "$lib/components/patterns/SplitButton.svelte";
  import StatePill from "$lib/components/patterns/StatePill.svelte";
  import StatusGauge from "$lib/components/patterns/StatusGauge.svelte";
  import StepMark from "$lib/components/patterns/StepMark.svelte";
  import type { FilterOption, StatusSegment } from "$lib/components/patterns/helpers";
  import SelectField from "$lib/components/SelectField.svelte";
  import Badge from "$lib/components/ui/badge/Badge.svelte";
  import { Button } from "$lib/components/ui/button";
  import { Checkbox } from "$lib/components/ui/checkbox";
  import { Input, Textarea } from "$lib/components/ui/input";
  import Progress from "$lib/components/ui/progress/progress.svelte";
  import Skeleton from "$lib/components/ui/skeleton/skeleton.svelte";
  import Switch from "$lib/components/ui/switch/switch.svelte";
  import { applyThemeMode, readThemeMode, saveThemeMode, type ThemeMode } from "$lib/theme";
  import { stretchString, unbroken } from "../long-text";

  type TextCase = "normal" | "long" | "empty";
  // The page's own width with every case, then the boxes a page has beside a docked side panel with the cases that
  // stretch a layout (fewer, to keep the page short enough to screenshot whole).
  const boxes: { label: string; width: string; cases: TextCase[] }[] = [
    { label: "Page width", width: "100%", cases: ["normal", "long", "empty"] },
    { label: "720px box", width: "720px", cases: ["normal", "long"] },
    { label: "480px box", width: "480px", cases: ["long"] },
    { label: "320px box", width: "320px", cases: ["normal", "long"] },
  ];
  const cases: { id: TextCase; label: string }[] = [
    { id: "normal", label: "Normal text" },
    { id: "long", label: "Long text" },
    { id: "empty", label: "Empty" },
  ];
  /** Long text: stretched like a translation, ending in a word with no break in it (a pasted address, a name). */
  const long = (text: string) => `${stretchString(text)} ${unbroken}${unbroken}`;
  /** Long labels: buttons, pills and menu items get longer in translation but keep their spaces. */
  const wordy = (text: string) => stretchString(text).replace(unbroken, "").trim();
  /** Names, titles, messages and values: anything that can come from a person, a service or a server. */
  const say = (mode: TextCase, text: string) => (mode === "long" ? long(text) : mode === "empty" ? "" : text);
  /** A control's label or a short status: the app's own words. */
  const tag = (mode: TextCase, text: string) => (mode === "long" ? wordy(text) : mode === "empty" ? "" : text);

  // A resized table: its column widths are saved before it mounts, the way a person's drag leaves them.
  const resizedLabel = "Gallery resized songs";
  try {
    localStorage.setItem(
      `allstarr.table-columns.${resizedLabel}`,
      JSON.stringify({ title: 220, artist: 160, album: 160, source: 120, quality: 110, added: 110, plays: 80 }),
    );
  } catch {}

  // ?section=<id> shows one section, for a quick look in dev and for the tests that open overlays.
  const only = new URLSearchParams(location.search).get("section");
  const shown = (id: string) => !only || only === id;

  let theme = $state<ThemeMode>("system");
  let ready = $state(false);
  onMount(() => {
    const asked = new URLSearchParams(location.search).get("theme");
    theme = asked === "light" || asked === "dark" ? asked : readThemeMode();
    applyThemeMode(theme);
    ready = true;
  });
  function chooseTheme(mode: ThemeMode) {
    theme = mode;
    saveThemeMode(mode);
  }

  type Song = {
    title: string;
    artist: string;
    album: string;
    source: string;
    quality: string;
    added: string;
    plays: number;
    size: string;
    state: string;
  };
  type SongKey = keyof Song | "actions";
  const songs: Song[] = [
    {
      title: "Bohemian Rhapsody",
      artist: "Queen",
      album: "A Night at the Opera",
      source: "Library",
      quality: "FLAC 16/44.1",
      added: "Mar 3",
      plays: 42,
      size: "38 MB",
      state: "Ready",
    },
    {
      title: "Hey Ya!",
      artist: "OutKast",
      album: "Speakerboxxx/The Love Below",
      source: "Example Music",
      quality: "AAC 256",
      added: "Feb 18",
      plays: 7,
      size: "9 MB",
      state: "Pending",
    },
    {
      title: "Dancing Queen",
      artist: "ABBA",
      album: "Arrival",
      source: "Library",
      quality: "MP3 320",
      added: "Jan 9",
      plays: 120,
      size: "8 MB",
      state: "Failed",
    },
  ];
  const stretchSong = (song: Song): Song => ({
    ...song,
    title: long(song.title),
    artist: long(song.artist),
    album: long(song.album),
    source: wordy(song.source),
    state: wordy(song.state),
  });
  const columns: DataColumn<SongKey>[] = [
    { key: "title", label: "Title", sortable: true },
    { key: "artist", label: "Artist", sortable: true },
    { key: "album", label: "Album", sortable: true, wide: true },
    { key: "source", label: "Source", wide: true },
    { key: "quality", label: "Quality", wide: true },
    { key: "added", label: "Added", sortable: true, wide: true },
    { key: "plays", label: "Plays", align: "end", sortable: true },
    { key: "size", label: "Size", align: "end", wide: true },
    { key: "state", label: "State" },
    { key: "actions", label: "", srLabel: "Actions", align: "end", width: "4rem" },
  ];
  let sort = $state<{ key: SongKey; direction: SortDirection }>({ key: "title", direction: "ascending" });
  function sortBy(key: SongKey) {
    sort = { key, direction: sort.key === key && sort.direction === "ascending" ? "descending" : "ascending" };
  }
  function sorted(rows: Song[]) {
    const key = sort.key === "actions" ? "title" : sort.key;
    const order = sort.direction === "ascending" ? 1 : -1;
    return [...rows].sort((a, b) => (a[key] > b[key] ? order : a[key] < b[key] ? -order : 0));
  }

  const menuItems = (mode: TextCase): MenuAction[] => [
    { label: tag(mode, "Play next") || "Play next", onSelect: () => {} },
    { label: tag(mode, "Find a better copy") || "Find a better copy", hint: say(mode, "Looks in every source") },
    {
      label: "Add to playlist",
      submenu: [
        { label: "Road trip", onSelect: () => {} },
        { label: tag(mode, "Sunday morning") || "Sunday morning", onSelect: () => {} },
      ],
    },
    { label: "Download", disabled: true, hint: say(mode, "Downloads are off on this server") },
    { label: tag(mode, "Remove from library") || "Remove from library", destructive: true, onSelect: () => {} },
  ];

  const filterOptions = (mode: TextCase): FilterOption[] =>
    mode === "empty"
      ? [{ id: "all", label: "All", count: 0 }]
      : ["All", "Needs review", "Matched", "Not found", "Ignored", "From playlists", "Local only", "Downloading"].map(
          (label, index) => ({
            id: label.toLowerCase().replace(/\W+/g, "-"),
            label: mode === "long" ? wordy(label) : label,
            count: index === 3 ? 0 : (index + 1) * 137,
          }),
        );

  const segments = (mode: TextCase): StatusSegment[] =>
    mode === "empty"
      ? [
          { label: "Matched", value: 0, tone: "good" },
          { label: "Missing", value: 0, tone: "stop" },
        ]
      : [
          { label: tag(mode, "Matched"), value: 1240, tone: "good" },
          { label: tag(mode, "Needs review"), value: 85, tone: "warn" },
          { label: tag(mode, "Not found"), value: 12, tone: "stop" },
          { label: tag(mode, "Downloading"), value: 3, tone: "info" },
          { label: tag(mode, "Kept"), value: 1, tone: "accent" },
          { label: tag(mode, "Free space"), value: 400, tone: "empty", text: "400 GB" },
        ];
  const statusItems = (mode: TextCase) =>
    mode === "empty"
      ? []
      : [
          { label: tag(mode, "1,341 songs") },
          { label: tag(mode, "85 need review"), tone: "warn" as const },
          { label: say(mode, "12 not found"), tone: "stop" as const, href: "#not-found" },
          { label: tag(mode, "Checked 4 minutes ago"), hideOnPhone: true },
        ];

  const noticeTones = ["info", "ok", "warn", "error"] as const;
  const pillTones = ["ok", "warn", "stop", "info", "neutral"] as const;
  const pillWords = { ok: "Working", warn: "Partly working", stop: "Not working", info: "Checking", neutral: "Off" };
  const badgeTones = ["neutral", "accent", "success", "warning", "danger"] as const;
  const foldPlacements = ["card", "standalone", "flush"] as const;
  const buttonKinds = [
    "default",
    "secondary",
    "outline",
    "text",
    "ghost",
    "destructive",
    "destructive-tonal",
    "destructive-text",
    "link",
  ] as const;
  const buttonSizes = ["xs", "sm", "default", "lg"] as const;
  const themes = ["system", "light", "dark"] as const;
  const dialogSizes = [
    ["sm", "Rename playlist"],
    ["md", "Connect an account"],
    ["lg", "Compare copies"],
  ] as const;
  const panelKinds = [
    ["normal", "normal"],
    ["long", "long"],
    ["wrapped", "long"],
  ] as const;
  const capital = (text: string) => `${text[0].toUpperCase()}${text.slice(1)}`;

  // Every section, in page order. The contents links and the browser test read this list from the page.
  const sections: { id: string; title: string; about: string; content: Snippet<[TextCase]> }[] = [
    { id: "notice", title: "Notice", about: "Every tone, with and without an action.", content: notices },
    {
      id: "data-table",
      title: "DataTable",
      about: "Ten columns, sorted by title; the second table is resized.",
      content: tables,
    },
    {
      id: "item-row",
      title: "ItemRow",
      about: "Selection, artwork, chips, a pill, a button and a menu.",
      content: itemRows,
    },
    {
      id: "grouped-row",
      title: "GroupedRow",
      about: "An open group with an action, and a plain group label.",
      content: groupedRows,
    },
    { id: "field", title: "Field", about: "Input, Textarea and SelectField with help and errors.", content: fields },
    { id: "filter-segments", title: "FilterSegments", about: "Many options with counts.", content: filters },
    { id: "page-header", title: "PageHeader", about: "Title, description, status and actions.", content: headers },
    { id: "page-status", title: "PageStatus", about: "Status items with a gauge and its legend.", content: statuses },
    {
      id: "state-pill",
      title: "StatePill, Badge, SavedMark and StepMark",
      about: "Every tone, filled, outlined and compact; a step's number and its tick.",
      content: pills,
    },
    {
      id: "status-gauge",
      title: "StatusGauge and Progress",
      about: "Segments, the compact gauge and a bar.",
      content: gauges,
    },
    {
      id: "states",
      title: "Empty, error and loading states",
      about: "EmptyState, ErrorState, RowsSkeleton, InlineLoading.",
      content: states,
    },
    { id: "advanced-fold", title: "AdvancedFold", about: "Each placement, open and closed.", content: folds },
    {
      id: "buttons",
      title: "Buttons, SplitButton and OverflowMenu",
      about: "Every variant and size.",
      content: buttons,
    },
    {
      id: "inputs",
      title: "Inputs and marks",
      about: "Text boxes, a checkbox, a switch, a skeleton and the marks.",
      content: inputs,
    },
  ];

  let dialogs = $state({ sm: false, md: false, lg: false, long: false });
  let panels = $state({ normal: false, long: false, wrapped: false });
  let panelIndex = $state(0);
  let saved = $state(true);
</script>

{#snippet box(content: Snippet<[TextCase]>)}
  <div class="boxes">
    {#each boxes as frame}
      <div class="box" style:--box-width={frame.width} data-box={frame.label}>
        <p class="box-label">{frame.label}</p>
        {#each cases.filter(item => frame.cases.includes(item.id)) as item}
          <div class="case" data-case={item.id}>
            <p class="case-label">{item.label}</p>
            {@render content(item.id)}
          </div>
        {/each}
      </div>
    {/each}
  </div>
{/snippet}

{#snippet section(id: string, title: string, about: string, content: Snippet<[TextCase]>)}
  {#if shown(id)}
    <section class="gallery-section" aria-labelledby={`section-${id}`} {id}>
      <header class="section-heading">
        <h2 id={`section-${id}`}>{title}</h2>
        <p>{about}</p>
      </header>
      {@render box(content)}
    </section>
  {/if}
{/snippet}

{#snippet art(index: number)}
  {#if index % 2}<LikedSongsArt />{:else}<span class="gallery-art" aria-hidden="true"><Music size={18} /></span>{/if}
{/snippet}

<!-- Notice -->
{#snippet notices(mode: TextCase)}
  {#if mode === "empty"}
    <Notice tone="info" title="Title only" />
    <Notice tone="warn">Text only, no title.</Notice>
  {:else}
    {#each noticeTones as tone}
      <Notice {tone} title={say(mode, `${capital(tone)} notice with an action`)}>
        {say(mode, "Two sources are paused by the service and come back on their own.")}
        {#snippet action()}<Button variant="outline" size="sm">{tag(mode, "Review")}</Button>{/snippet}
      </Notice>
      <Notice {tone}>{say(mode, `A ${tone} notice without an action says one thing plainly.`)}</Notice>
    {/each}
  {/if}
{/snippet}

<!-- DataTable -->
{#snippet songRows(rows: Song[])}
  <tbody>
    {#each sorted(rows) as song}
      <tr>
        <td><button type="button" class="row-button">{song.title}</button><small>{song.artist}</small></td>
        <td>{song.artist}</td>
        <td class="wide">{song.album}</td>
        <td class="wide">{song.source}</td>
        <td class="wide">{song.quality}</td>
        <td class="wide">{song.added}</td>
        <td class="end number">{song.plays}</td>
        <td class="end number wide">{song.size}</td>
        <td><Badge state={song.state}>{song.state}</Badge></td>
        <td class="end">
          <span class="table-control"><OverflowMenu name={song.title} items={menuItems("normal")} /></span>
        </td>
      </tr>
    {/each}
  </tbody>
{/snippet}
{#snippet tables(mode: TextCase)}
  {#if mode === "empty"}
    <DataTable label="Gallery empty songs" {columns} {sort} onsort={sortBy}>
      <tbody><tr><td colspan={columns.length}>No songs yet.</td></tr></tbody>
    </DataTable>
  {:else}
    <DataTable label={`Gallery ${mode} songs`} {columns} {sort} onsort={sortBy}>
      {@render songRows(mode === "long" ? songs.map(stretchSong) : songs)}
    </DataTable>
    <p class="case-label">Resized, scrolls sideways</p>
    <DataTable label={resizedLabel} {columns} {sort} onsort={sortBy}>
      {@render songRows(mode === "long" ? songs.map(stretchSong) : songs)}
    </DataTable>
  {/if}
{/snippet}

<!-- ItemRow -->
{#snippet itemRows(mode: TextCase)}
  <div class="list-surface">
    {#if mode === "empty"}
      <ItemRow title="Title only" />
      <ItemRow title="" subtitle="" />
    {:else}
      {#each songs as song, index}
        <ItemRow
          title={say(mode, song.title)}
          subtitle={say(mode, `${song.artist} · ${song.album}`)}
          selected={index === 1}
          attention={index === 2}
          selection
          onclick={() => {}}
        >
          {#snippet leading()}{@render art(index)}{/snippet}
          {#snippet chips()}
            <Badge tone="accent">{tag(mode, song.quality)}</Badge>
            <Badge>{tag(mode, song.source)}</Badge>
          {/snippet}
          {#snippet pill()}<StatePill tone={index === 2 ? "stop" : "ok"} text={tag(mode, song.state)} />{/snippet}
          {#snippet trailing()}<Button variant="text" size="sm">{tag(mode, "Keep")}</Button>{/snippet}
          {#snippet menu()}<OverflowMenu name={say(mode, song.title)} items={menuItems(mode)} />{/snippet}
        </ItemRow>
      {/each}
    {/if}
  </div>
{/snippet}

<!-- GroupedRow -->
{#snippet groupedRows(mode: TextCase)}
  {#if mode === "empty"}
    <GroupedRow count={0} summary="Nothing to group" />
    <GroupedRow count={0} summary="A plain group label" collapsible={false} />
  {:else}
    <GroupedRow
      count={3}
      summary={say(mode, "songs share one recording")}
      reason={say(mode, "Same title, artist and length within two seconds")}
      expanded
    >
      {#snippet action()}<Button variant="outline" size="sm">{tag(mode, "Keep the best copy")}</Button>{/snippet}
      {#snippet members()}
        {#each songs as song}<ItemRow title={say(mode, song.title)} subtitle={say(mode, song.artist)} />{/each}
      {/snippet}
    </GroupedRow>
    <GroupedRow count={1240} summary={say(mode, "matched songs")} tone="neutral" collapsible={false}>
      {#snippet members()}<ItemRow title={say(mode, songs[0].title)} />{/snippet}
    </GroupedRow>
  {/if}
{/snippet}

<!-- Field, Input, Textarea, SelectField -->
{#snippet fields(mode: TextCase)}
  {#if mode === "empty"}
    <Field label="Server name">
      {#snippet children({ id, describedby, invalid })}<Input {id} aria-describedby={describedby} {invalid} />{/snippet}
    </Field>
  {:else}
    <Field
      label={tag(mode, "Server address")}
      help={say(mode, "The address your listeners' apps use to reach this server, with its port.")}
      required
    >
      {#snippet children({ id, describedby, invalid })}
        <Input {id} aria-describedby={describedby} {invalid} value={say(mode, "https://music.example.com:8096")} />
      {/snippet}
    </Field>
    <Field
      label={tag(mode, "Account name")}
      help={say(mode, "Shown to everyone in this household.")}
      error={say(mode, "That name is already taken by another account.")}
    >
      {#snippet children({ id, describedby, invalid })}
        <Input {id} aria-describedby={describedby} {invalid} value={say(mode, "Living room")} />
      {/snippet}
    </Field>
    <Field label={tag(mode, "Notes")} help={tag(mode, "Only administrators see these.")}>
      {#snippet children({ id, describedby, invalid })}
        <Textarea {id} aria-describedby={describedby} {invalid} rows={2} value={say(mode, "Shared with the family.")} />
      {/snippet}
    </Field>
    <Field label={tag(mode, "Audio quality")} help={tag(mode, "Higher quality uses more data on phones.")}>
      {#snippet children({ id, describedby })}
        <SelectField
          {id}
          {describedby}
          label={tag(mode, "Audio quality")}
          value="lossless"
          options={[
            { value: "lossless", label: tag(mode, "Lossless (FLAC)") },
            { value: "high", label: tag(mode, "High (320 kbps)") },
          ]}
        />
      {/snippet}
    </Field>
  {/if}
{/snippet}

<!-- FilterSegments -->
{#snippet filters(mode: TextCase)}
  <FilterSegments label={`Gallery ${mode} filter`} options={filterOptions(mode)} value={filterOptions(mode)[0].id} />
{/snippet}

<!-- PageHeader and PageStatus -->
{#snippet headers(mode: TextCase)}
  {#if mode === "empty"}
    <PageHeader title="Title only" />
    <PageHeader title="Level three, inline actions" level={3} inline>
      {#snippet actions()}<Button variant="text" size="sm">Edit</Button>{/snippet}
    </PageHeader>
  {:else}
    <PageHeader title={say(mode, "Duplicates")} description={say(mode, "Songs your library holds more than once.")}>
      {#snippet status()}<PageStatus items={statusItems(mode)} separated />{/snippet}
      {#snippet actions()}
        <Button variant="outline">{tag(mode, "Check again")}</Button>
        <Button>{tag(mode, "Review all")}</Button>
        <OverflowMenu name={say(mode, "Duplicates")} items={menuItems(mode)} />
      {/snippet}
    </PageHeader>
    <PageHeader title={say(mode, "Recent plays")} level={3} inline>
      {#snippet actions()}<Button variant="text" size="sm">{tag(mode, "See all")}</Button>{/snippet}
    </PageHeader>
  {/if}
{/snippet}
{#snippet statuses(mode: TextCase)}
  <PageStatus label={`Gallery ${mode} status`} items={statusItems(mode)} segments={segments(mode)} />
  <PageStatus label={`Gallery ${mode} status, separated`} items={statusItems(mode)} separated />
{/snippet}

<!-- StatePill, Badge, SavedMark, StatusGauge, Progress -->
{#snippet pills(mode: TextCase)}
  <div class="inline-row">
    {#each pillTones as tone}
      <StatePill {tone} text={tag(mode, pillWords[tone])}>
        {#snippet icon()}<CircleCheck size={12} />{/snippet}
      </StatePill>
      <StatePill {tone} filled={false} text={tag(mode, "Outline")} />
      <StatePill {tone} compact text={tag(mode, "Compact")} />
    {/each}
  </div>
  <div class="inline-row">
    {#each badgeTones as tone}
      <Badge {tone}>{tag(mode, `Badge ${tone}`) || " "}</Badge>
    {/each}
    <SavedMark show={saved} label={tag(mode, "Saved") || "Saved"} />
    <StepMark number={1} />
    <StepMark number={2} done />
  </div>
{/snippet}
{#snippet gauges(mode: TextCase)}
  <StatusGauge segments={segments(mode)} label={`Gallery ${mode} gauge`} />
  <StatusGauge segments={segments(mode)} compact label={`Gallery ${mode} compact gauge`} />
  <Progress value={mode === "empty" ? 0 : 64} aria-label={`Gallery ${mode} progress`} />
{/snippet}

<!-- EmptyState, ErrorState, RowsSkeleton, InlineLoading -->
{#snippet states(mode: TextCase)}
  {#if mode === "empty"}
    <EmptyState title="Title only" />
    <ErrorState title="Title only" />
    <RowsSkeleton count={0} label="Loading nothing" />
    <InlineLoading label="Loading" />
  {:else}
    <EmptyState
      title={say(mode, "No playlists yet")}
      description={say(mode, "Import one from a service or make one in your music app; it shows up here.")}
    >
      {#snippet icon()}<Music size={22} />{/snippet}
      {#snippet action()}
        <Button><Plus size={16} aria-hidden="true" />{tag(mode, "Import playlist")}</Button>
        <Button variant="outline">{tag(mode, "Learn more")}</Button>
      {/snippet}
    </EmptyState>
    <ErrorState
      title={say(mode, "Couldn't load matches")}
      detail={say(mode, "The server took too long to answer. Check that it's running.")}
      onretry={() => {}}
    />
    <ErrorState
      title={say(mode, "Couldn't load the queue")}
      detail={mode === "long"
        ? `TypeError: Cannot read properties of undefined (reading '${unbroken}${unbroken}')`
        : "TypeError: Cannot read properties of undefined (reading 'items')"}
      administrator
    />
    <RowsSkeleton count={3} label={tag(mode, "Loading songs")} />
    <RowsSkeleton count={2} artwork={false} label={tag(mode, "Loading jobs")} />
    <InlineLoading label={tag(mode, "Loading recent plays")} />
  {/if}
{/snippet}

<!-- AdvancedFold -->
{#snippet folds(mode: TextCase)}
  {#if mode === "empty"}
    <AdvancedFold placement="standalone" />
    <AdvancedFold placement="standalone" label="Open, nothing inside" open />
  {:else}
    {#each foldPlacements as placement}
      <AdvancedFold
        {placement}
        label={tag(mode, "Advanced")}
        description={say(mode, `${placement} placement, two settings changed`)}
        open={placement !== "flush"}
      >
        <div class="fold-body">
          <p>{say(mode, "Retry a failed download up to three times before giving up.")}</p>
        </div>
      </AdvancedFold>
    {/each}
  {/if}
{/snippet}

<!-- Buttons, SplitButton, OverflowMenu -->
{#snippet buttons(mode: TextCase)}
  <div class="inline-row">
    {#each buttonKinds as variant}
      <Button {variant}>{tag(mode, variant === "default" ? "Save" : capital(variant)) || "OK"}</Button>
    {/each}
  </div>
  <div class="inline-row">
    {#each buttonSizes as size}
      <Button {size} variant="outline"><Download aria-hidden="true" />{tag(mode, `Size ${size}`) || size}</Button>
    {/each}
    <Button size="icon" variant="text" aria-label="Refresh"><RefreshCw aria-hidden="true" /></Button>
    <Button size="icon-sm" variant="outline" aria-label="Search"><Search aria-hidden="true" /></Button>
    <Button disabled>{tag(mode, "Disabled") || "Off"}</Button>
    <Button href="#buttons" variant="outline">{tag(mode, "Open guide") || "Link"}</Button>
  </div>
  <div class="inline-row">
    <SplitButton
      label={tag(mode, "Download") || "Download"}
      value="album"
      options={mode === "empty"
        ? []
        : [
            { id: "album", label: tag(mode, "Whole album") },
            { id: "song", label: tag(mode, "This song") },
          ]}
    />
    <OverflowMenu name={`gallery ${mode} buttons`} items={menuItems(mode)} />
    <OverflowMenu name={`gallery ${mode} buttons, disabled`} items={[]} disabled />
  </div>
{/snippet}

<!-- Inputs, Checkbox, Switch, Skeleton, marks -->
{#snippet inputs(mode: TextCase)}
  <Input aria-label={`Gallery ${mode} search`} placeholder={tag(mode, "Search songs, albums and artists")} />
  <Input aria-label={`Gallery ${mode} value`} value={say(mode, "A value someone typed")} />
  <Input aria-label={`Gallery ${mode} invalid`} invalid value={say(mode, "not-an-address")} />
  <Input aria-label={`Gallery ${mode} disabled`} disabled value={say(mode, "Set by the server")} />
  <Textarea
    aria-label={`Gallery ${mode} notes`}
    rows={2}
    value={say(mode, "Two lines of notes about this playlist.")}
  />
  <div class="inline-row">
    <span class="control-line">
      <Checkbox id={`gallery-${mode}-check`} checked aria-labelledby={`gallery-${mode}-check-label`} />
      <span id={`gallery-${mode}-check-label`}>{tag(mode, "Keep downloaded songs") || "Keep"}</span>
    </span>
    <label class="control-line">
      <Switch checked />
      <span>{tag(mode, "Scrobble plays") || "Scrobble"}</span>
    </label>
  </div>
  <div class="inline-row">
    <Skeleton style="width: 10rem; height: 0.75rem" />
    <AppMark size={32} />
    <span class="mark-box"><LikedSongsArt /></span>
    <Music size={16} aria-hidden="true" /><TriangleAlert size={16} aria-hidden="true" />
  </div>
{/snippet}

<main class="workspace gallery" data-ready={ready || undefined}>
  <header class="gallery-heading">
    <div class="gallery-intro">
      <h1>Component gallery</h1>
      <p>
        Every shared piece with normal text, long text and nothing in it, at the page's width and in the narrower boxes
        a page has beside a side panel. New shared pieces get a section here.
      </p>
    </div>
    <nav class="gallery-contents" aria-label="Sections">
      <a href="?">Everything</a>
      <a href="?section=overlays" data-section="overlays">Dialogs and side panels</a>
      {#each sections as item (item.id)}<a href={`?section=${item.id}`} data-section={item.id}>{item.title}</a>{/each}
    </nav>
    <div class="seg" role="radiogroup" aria-label="Theme">
      {#each themes as mode}
        <button type="button" role="radio" aria-checked={theme === mode} onclick={() => chooseTheme(mode)}>
          {capital(mode)}
        </button>
      {/each}
    </div>
  </header>

  {#if shown("overlays")}
    <section class="gallery-section" aria-labelledby="section-overlays" id="overlays">
      <header class="section-heading">
        <h2 id="section-overlays">Dialogs and side panels</h2>
        <p>
          AppDialog in each size and with long text; SidePanel docked beside the page or as a sheet on phones; a menu
          with long items.
        </p>
      </header>
      <div class="inline-row">
        <Button variant="outline" onclick={() => (dialogs.sm = true)}>Small dialog</Button>
        <Button variant="outline" onclick={() => (dialogs.md = true)}>Medium dialog</Button>
        <Button variant="outline" onclick={() => (dialogs.lg = true)}>Large dialog</Button>
        <Button variant="outline" onclick={() => (dialogs.long = true)}>Long dialog</Button>
        <Button variant="outline" onclick={() => (panels.normal = true)}>Side panel</Button>
        <Button variant="outline" onclick={() => (panels.long = true)}>Long side panel</Button>
        <Button variant="outline" onclick={() => (panels.wrapped = true)}>Long side panel, wrapped title</Button>
        <OverflowMenu name="a long menu" items={menuItems("long")} />
      </div>
    </section>
  {/if}

  {#each sections as item (item.id)}{@render section(item.id, item.title, item.about, item.content)}{/each}
</main>

{#each dialogSizes as [size, title]}
  <AppDialog
    bind:open={dialogs[size]}
    {size}
    {title}
    description="A short line about what this dialog is for."
    eyebrow="Gallery"
  >
    {@render fields("normal")}
    {#snippet footer()}
      <Button variant="text" onclick={() => (dialogs[size] = false)}>Cancel</Button>
      <Button onclick={() => (dialogs[size] = false)}>Save</Button>
    {/snippet}
  </AppDialog>
{/each}
<AppDialog
  bind:open={dialogs.long}
  size="md"
  title={long("Choose which copy of this song to keep")}
  description={long("The other copies are moved aside, never deleted.")}
  eyebrow={long("Duplicates")}
>
  {#snippet media()}<span class="mark-box"><LikedSongsArt /></span>{/snippet}
  {@render notices("long")}
  {@render fields("long")}
  {#snippet footer()}
    <Button variant="text" onclick={() => (dialogs.long = false)}>{tag("long", "Cancel")}</Button>
    <Button onclick={() => (dialogs.long = false)}>{tag("long", "Keep this copy")}</Button>
  {/snippet}
</AppDialog>

{#each panelKinds as [key, mode]}
  <SidePanel
    bind:open={panels[key]}
    title={say(mode, songs[panelIndex].title)}
    description={say(mode, `${songs[panelIndex].artist} · ${songs[panelIndex].album}`)}
    wrapTitle={key === "wrapped"}
    persistenceKey="gallery"
    onPrevious={panelIndex > 0 ? () => panelIndex-- : undefined}
    onNext={panelIndex < songs.length - 1 ? () => panelIndex++ : undefined}
  >
    {#snippet artwork()}<LikedSongsArt />{/snippet}
    {#snippet header()}<PageStatus items={statusItems(mode)} separated />{/snippet}
    {#snippet menu()}<OverflowMenu name={say(mode, songs[panelIndex].title)} items={menuItems(mode)} />{/snippet}
    <div class="panel-stack">
      {@render notices(mode)}
      {@render fields(mode)}
      {@render itemRows(mode)}
      <AdvancedFold
        placement="flush"
        label={tag(mode, "Advanced")}
        description={say(mode, "two settings changed")}
        open
      >
        <div class="fold-body"><p>{say(mode, "Retry a failed download up to three times.")}</p></div>
      </AdvancedFold>
    </div>
    {#snippet footer()}
      <Button variant="text" onclick={() => (panels[key] = false)}>{tag(mode, "Close")}</Button>
      <Button>{tag(mode, "Save changes")}</Button>
    {/snippet}
  </SidePanel>
{/each}

<style>
  .gallery {
    display: grid;
    grid-template-columns: minmax(0, 1fr);
    gap: var(--space-8);
    margin-right: var(--side-panel-offset, 0px);
  }
  .gallery-heading {
    display: flex;
    flex-wrap: wrap;
    align-items: flex-start;
    justify-content: space-between;
    gap: var(--space-4);
  }
  .gallery-contents {
    display: flex;
    flex: 1 1 100%;
    flex-wrap: wrap;
    order: 3;
    gap: var(--space-1) var(--space-4);
    font-size: var(--text-sm);
  }
  .gallery-contents a {
    color: var(--color-signal-text);
  }
  .gallery-intro {
    display: grid;
    flex: 1 1 24rem;
    gap: var(--space-2);
  }
  h1 {
    margin: 0;
    font-family: var(--font-display);
    font-size: 2rem;
    font-weight: 650;
  }
  .gallery-heading p,
  .section-heading p {
    max-width: 48rem;
    margin: 0;
    color: var(--color-ink-muted);
    font-size: var(--text-sm);
  }
  .gallery-section {
    display: grid;
    grid-template-columns: minmax(0, 1fr);
    gap: var(--space-4);
  }
  .section-heading {
    display: grid;
    gap: var(--space-1);
    border-bottom: 1px solid var(--color-edge);
    padding-bottom: var(--space-2);
  }
  h2 {
    margin: 0;
    font-family: var(--font-display);
    font-size: var(--text-section);
    font-weight: 750;
  }
  .boxes {
    display: flex;
    flex-wrap: wrap;
    align-items: flex-start;
    gap: var(--space-4);
  }
  /* Each box is a surface, so anything that escapes it shows up in the layout check. */
  .box {
    display: flex;
    width: var(--box-width);
    max-width: 100%;
    flex-direction: column;
    gap: var(--space-4);
    border: 1px dashed var(--color-edge-strong);
    border-radius: var(--radius-md);
    padding: var(--space-3);
    background: var(--md-sys-color-surface-container-low, var(--color-panel));
  }
  .case {
    display: flex;
    flex-direction: column;
    gap: var(--space-3);
  }
  .box-label,
  .case-label {
    margin: 0;
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
    font-weight: 600;
  }
  .box-label {
    color: var(--color-signal-text);
  }
  .inline-row {
    display: flex;
    flex-wrap: wrap;
    align-items: center;
    gap: var(--space-2);
  }
  .list-surface {
    overflow: hidden;
    border: 1px solid var(--color-edge);
    border-radius: var(--radius-list);
  }
  .gallery-art,
  .mark-box {
    display: grid;
    width: 36px;
    height: 36px;
    place-items: center;
    border-radius: var(--radius-sm);
    background: var(--md-sys-color-primary-container);
    color: var(--md-sys-color-on-primary-container);
  }
  .mark-box :global(.liked-songs-art) {
    width: 100%;
    height: 100%;
  }
  .control-line {
    display: inline-flex;
    min-width: 0;
    align-items: center;
    gap: var(--space-2);
    font-size: var(--text-sm);
    overflow-wrap: anywhere;
  }
  .fold-body {
    padding: var(--space-3) var(--space-4);
  }
  .fold-body p {
    margin: 0;
    font-size: var(--text-sm);
  }
  .panel-stack {
    display: flex;
    flex-direction: column;
    gap: var(--space-4);
  }
</style>
