<script lang="ts">
  import InlineLoading from "$lib/components/patterns/InlineLoading.svelte";
  import { onMount } from "svelte";
  import { ChevronRight } from "@lucide/svelte";
  import { settings } from "$lib/api";
  import { countLabel } from "$lib/count-label";

  // The last step of an upgrade: what the import left for the administrator, each with the page that settles it, then
  // the housekeeping that keeps a way back. Read from the import's own result, so it lists only what is really left.
  type Item = { label: string; detail: string; href: string; action: string };
  let items = $state<Item[] | null>(null);

  onMount(async () => {
    try {
      const status = await settings.migrationStatus();
      const result = status.lastResult;
      const off = (result?.accountChecks ?? []).filter(check => !check.enabled);
      const paused = (result?.playlistResults ?? []).filter(item => !item.enabled && item.outcome === "linked_paused");
      const waiting = (status.waitingForAdministrator ?? []).reduce((sum, part) => sum + part.count, 0);
      items = [
        ...(off.length
          ? [
              {
                label: `${countLabel(off.length, "imported account")} ${off.length === 1 ? "is" : "are"} off`,
                detail: "Sign in to each again to switch it on.",
                href: "#/sources/accounts",
                action: "Open Accounts",
              },
            ]
          : []),
        ...(paused.length
          ? [
              {
                label: `${countLabel(paused.length, "playlist")} ${paused.length === 1 ? "is" : "are"} paused`,
                detail: "They sync again once their service account works.",
                href: "#/library/playlists",
                action: "Open Playlists",
              },
            ]
          : []),
        ...(waiting
          ? [
              {
                label: `${countLabel(waiting, "item")} ${waiting === 1 ? "waits" : "wait"} for you`,
                detail: "Personal accounts, playlists or kept songs the automatic import held back.",
                href: "#/settings/setup?step=legacy-environment",
                action: "Import them",
              },
            ]
          : []),
      ];
    } catch {
      items = [];
    }
  });
</script>

<section class="upgrade-checklist" aria-label="What's left of the upgrade">
  {#if items === null}<InlineLoading label="Checking what the import left" />
  {:else}
    {#if items.length}
      <ul>
        {#each items as item (item.label)}<li>
            <a href={item.href}>
              <span><strong>{item.label}</strong><small>{item.detail}</small></span><span class="go">
                {item.action}<ChevronRight size={16} aria-hidden="true" />
              </span>
            </a>
          </li>{/each}
      </ul>
    {:else}<p class="all-done">Everything the import brought over is working; nothing is waiting for you.</p>{/if}
    <ul class="housekeeping">
      <li>
        <a href="#/settings/backups">
          <span>
            <strong>Download a backup</strong><small>
              Keep it with your version 2 folders until you are sure you won't go back.
            </small>
          </span><span class="go">Open Backups<ChevronRight size={16} aria-hidden="true" /></span>
        </a>
      </li>
    </ul>
  {/if}
</section>

<style>
  .upgrade-checklist {
    display: grid;
    gap: var(--space-3);
  }
  ul {
    display: grid;
    margin: 0;
    padding: 0;
    list-style: none;
    border: 1px solid var(--color-edge);
    border-radius: var(--radius-md);
  }
  li + li {
    border-top: 1px solid var(--color-edge);
  }
  a {
    display: flex;
    align-items: center;
    justify-content: space-between;
    gap: var(--space-3);
    min-height: 56px;
    padding: var(--space-2) var(--space-4);
    color: var(--color-ink);
    text-decoration: none;
  }
  a:hover {
    background: var(--row-hover);
  }
  a:focus-visible {
    outline: 2px solid var(--focus-ring);
    outline-offset: -2px;
  }
  a > span:first-child {
    display: grid;
    gap: 2px;
    min-width: 0;
  }
  strong {
    font-size: var(--text-sm);
    font-weight: 600;
  }
  small {
    color: var(--color-ink-muted);
    font-size: var(--text-xs);
    line-height: 1.4;
  }
  .go {
    display: inline-flex;
    flex: none;
    align-items: center;
    gap: var(--space-1);
    color: var(--color-signal-text, var(--color-signal));
    font-size: var(--text-sm);
    font-weight: 500;
  }
  .all-done {
    margin: 0;
    padding: var(--space-3) var(--space-4);
    border-radius: var(--radius-md);
    background: var(--color-panel-raised);
    font-size: var(--text-sm);
  }
</style>
