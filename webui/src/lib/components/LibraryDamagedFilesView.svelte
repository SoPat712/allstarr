<script lang="ts">
  import { onMount } from "svelte";
  import { activityWork } from "$lib/api";
  import { ApiError } from "$lib/api-client";
  import { formatLocalDateTime } from "$lib/dates";
  import { toast } from "$lib/toasts";
  import { damagedFiles, type DamagedFile } from "$lib/library-damaged-files";
  import {
    allBreaks,
    breakSummary,
    checkedMessage,
    checkOutcome,
    damagedSubtitle,
    filterDamaged,
    sortDamaged,
    stillUnopened,
    type DamagedFilter,
    type DamagedSort,
  } from "$lib/library-damaged-files-presentation";
  import DataTable, { type DataColumn, type SortDirection } from "./patterns/DataTable.svelte";
  import EmptyState from "./patterns/EmptyState.svelte";
  import ErrorState from "./patterns/ErrorState.svelte";
  import FilterSegments from "./patterns/FilterSegments.svelte";
  import OverflowMenu from "./patterns/OverflowMenu.svelte";
  import PageHeader from "./patterns/PageHeader.svelte";
  import RowsSkeleton from "./patterns/RowsSkeleton.svelte";
  import { copyText } from "./patterns/clipboard";
  import { replaceHref } from "$lib/song-replacements-presentation";
  import RefreshButton from "./RefreshButton.svelte";
  import { Button } from "./ui/button";

  type Column = DamagedSort | "breaks" | "replace" | "check" | "actions";
  const columns: DataColumn<Column>[] = [
    { key: "song", label: "Song", sortable: true },
    { key: "breaks", label: "Can't be read at", width: "8.5rem" },
    { key: "checked", label: "Checked", sortable: true, wide: true, width: "10rem" },
    { key: "replace", label: "", srLabel: "Replace", align: "end", wide: true, width: "6.5rem" },
    { key: "check", label: "", srLabel: "Check again", align: "end", wide: true, width: "8.5rem" },
    { key: "actions", label: "", srLabel: "More actions", align: "end", width: "4.5rem" },
  ];
  // A check waits for playback to need less, so it is followed for a few minutes and then left to finish by itself.
  const CHECK_EVERY = 3_000,
    CHECK_FOR = 5 * 60_000;

  let files = $state<DamagedFile[] | null>(null);
  let error = $state("");
  let filter = $state<DamagedFilter>("shown");
  let sort = $state<{ key: DamagedSort; direction: SortDirection }>({ key: "song", direction: "ascending" });
  let checking = $state(new Set<string>()),
    changing = $state(new Set<string>());
  let csrf = "",
    revision = 0;
  const leaving = new AbortController();

  const hiddenCount = $derived(filterDamaged(files ?? [], "hidden").length);
  // The Hidden filter goes away with the last hidden file, so the list never stays on an answer nobody can pick.
  const showing = $derived<DamagedFilter>(hiddenCount ? filter : "shown");
  const visible = $derived(sortDamaged(filterDamaged(files ?? [], showing), sort));

  async function load() {
    const current = ++revision;
    try {
      const result = await damagedFiles.list();
      if (current !== revision) return;
      files = result.files;
      csrf = result.csrfToken;
      error = "";
    } catch (cause) {
      if (current === revision) error = messageOf(cause, "The damaged files list could not be loaded.");
    }
  }

  const messageOf = (cause: unknown, fallback: string) => (cause instanceof Error ? cause.message : fallback);
  const withId = (set: Set<string>, id: string, on: boolean) => {
    const next = new Set(set);
    if (on) next.add(id);
    else next.delete(id);
    return next;
  };

  // A page left open too long, or a file that isn't marked any more, only needs the list again.
  async function reloadAfter(cause: unknown) {
    const code = cause instanceof ApiError ? (cause.details as { code?: string } | null)?.code : undefined;
    if (cause instanceof ApiError && (cause.status === 404 || code === "damaged_files_csrf_required")) await load();
  }

  function sortBy(key: Column) {
    if (key !== "song" && key !== "checked") return;
    sort = {
      key,
      direction: sort.key === key && sort.direction === "ascending" ? "descending" : "ascending",
    };
  }

  const wait = () =>
    new Promise<void>(resolve => {
      const timer = setTimeout(resolve, CHECK_EVERY);
      leaving.signal.addEventListener("abort", () => (clearTimeout(timer), resolve()), { once: true });
    });

  async function checkAgain(file: DamagedFile) {
    if (checking.has(file.id)) return;
    checking = withId(checking, file.id, true);
    try {
      const { jobId } = await damagedFiles.check(file.id, csrf);
      const until = Date.now() + CHECK_FOR;
      let outcome = checkOutcome("pending");
      while (outcome === "waiting" && Date.now() < until) {
        await wait();
        if (leaving.signal.aborted) return;
        outcome = checkOutcome((await activityWork.detail(jobId, "", "", leaving.signal)).job.state);
      }
      if (outcome === "waiting") {
        toast.info(`“${file.title}” is still waiting to be checked. Refresh this list in a while.`);
        return;
      }
      if (outcome === "failed") {
        toast.error(
          file.unopened
            ? stillUnopened(file.title)
            : `Allstarr couldn't open the file of “${file.title}”, so nothing changed here.`,
        );
        return;
      }
      await load();
      const result = checkedMessage(file.title, files ?? [], file.id);
      if (result.ok) toast.success(result.message);
      else toast.info(result.message);
    } catch (cause) {
      if (leaving.signal.aborted) return;
      toast.error(messageOf(cause, `“${file.title}” could not be checked. Try again.`));
      await reloadAfter(cause);
    } finally {
      checking = withId(checking, file.id, false);
    }
  }

  async function setHidden(file: DamagedFile, hidden: boolean) {
    if (changing.has(file.id)) return;
    changing = withId(changing, file.id, true);
    try {
      await (hidden ? damagedFiles.hide(file.id, csrf) : damagedFiles.show(file.id, csrf));
      files = files?.map(item => (item.id === file.id ? { ...item, hidden } : item)) ?? null;
      toast.success(hidden ? `“${file.title}” is hidden from this list.` : `“${file.title}” is back in the list.`, {
        label: "Undo",
        run: () => setHidden({ ...file, hidden }, !hidden),
      });
    } catch (cause) {
      toast.error(messageOf(cause, `“${file.title}” could not be changed. Try again.`));
      await reloadAfter(cause);
    } finally {
      changing = withId(changing, file.id, false);
    }
  }

  async function copyPath(file: DamagedFile) {
    if (await copyText(file.filePath)) toast.success("File path copied.");
    else toast.error("Your browser didn't allow copying. Select the path in the list instead.");
  }

  const replaceLink = (file: DamagedFile) => replaceHref({ ...file, id: file.libraryTrackId }, "damaged");
  const menu = (file: DamagedFile) => [
    // Phones have no room for the buttons in the row.
    { label: "Replace", onSelect: () => (window.location.hash = replaceLink(file)) },
    {
      label: checking.has(file.id) ? "Checking…" : "Check again",
      disabled: checking.has(file.id),
      onSelect: () => void checkAgain(file),
    },
    { label: "Copy file path", onSelect: () => void copyPath(file) },
    file.hidden
      ? { label: "Show in the list", onSelect: () => void setHidden(file, false) }
      : { label: "Hide", hint: "Until the file changes", onSelect: () => void setHidden(file, true) },
  ];

  onMount(() => {
    void load();
    return () => {
      ++revision;
      leaving.abort();
    };
  });
</script>

<section class="damaged-page" aria-label="Damaged files">
  <PageHeader
    title="Damaged files"
    description="Library songs whose file has a part that can't be read. Some apps stop there and go to the next song. Songs your media server can't open at all are here too; often it just isn't allowed to read the file. Allstarr reads a file once after somebody plays it, and never changes it by itself. Choose Replace to get the song from one of your sources, or put in a fresh copy yourself."
  >
    {#snippet actions()}<RefreshButton label="Refresh" onrefresh={load} />{/snippet}
  </PageHeader>
  {#if hiddenCount}<FilterSegments
      bind:value={filter}
      label="Damaged file filters"
      options={[
        { id: "shown", label: "Damaged", count: (files?.length ?? 0) - hiddenCount },
        { id: "hidden", label: "Hidden", count: hiddenCount },
      ]}
    />{/if}
  {#if error}<ErrorState
      administrator
      title="The damaged files list is unavailable"
      detail={error}
      onretry={load}
    />{/if}
  {#if !files && !error}<RowsSkeleton count={4} artwork={false} label="Loading damaged files" />
  {:else if visible.length}
    <div class="damaged-list">
      <DataTable label="Damaged files" {columns} {sort} onsort={sortBy} minWidth="50rem" fixed>
        <tbody>
          {#each visible as file (file.id)}{@const breaks = breakSummary(file)}
            <tr aria-label={file.title}>
              <td>
                <strong>{file.title}</strong><small>{damagedSubtitle(file)}</small><small>{file.filePath}</small>
              </td>
              <td class="number" title={file.ranges.length > 1 ? allBreaks(file.ranges) : undefined}>
                {breaks.first}{#if breaks.more}<small>{breaks.more}</small>{/if}
              </td>
              <td class="wide">
                <time datetime={file.checkedAt}>{formatLocalDateTime(file.checkedAt)}</time>
              </td>
              <td class="wide end">
                <Button size="sm" variant="outline" href={replaceLink(file)} aria-label={`Replace ${file.title}`}>
                  Replace
                </Button>
              </td>
              <td class="wide end">
                <Button
                  size="sm"
                  variant="outline"
                  disabled={checking.has(file.id)}
                  aria-label={`Check ${file.title} again`}
                  onclick={() => void checkAgain(file)}
                >
                  {checking.has(file.id) ? "Checking…" : "Check again"}
                </Button>
              </td>
              <td class="end">
                <OverflowMenu name={file.title} disabled={changing.has(file.id)} items={menu(file)} />
              </td>
            </tr>
          {/each}
        </tbody>
      </DataTable>
    </div>
  {:else if files && !error}
    {#if hiddenCount}<EmptyState
        title="Nothing else is damaged"
        description="Choose Hidden to see the files you hid."
      />
    {:else}<EmptyState
        title="No damaged files found"
        description="Every library song played so far reads from start to end, as far as Allstarr can tell. A song that hasn't been played yet hasn't been checked."
      />{/if}
  {/if}
</section>

<style>
  .damaged-page {
    display: grid;
    min-width: 0;
    align-content: start;
    gap: var(--section-gap);
  }
  .damaged-list {
    min-width: 0;
    overflow: hidden;
    border: 1px solid var(--color-edge);
    border-radius: var(--radius-list);
  }
  .damaged-list strong {
    font-weight: 600;
  }
  .damaged-list :is(strong, small) {
    overflow-wrap: anywhere;
  }
</style>
