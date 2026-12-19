import type { EnvMigrationPreview } from "./api";

type Item = EnvMigrationPreview["items"][number];
type Playlist = NonNullable<EnvMigrationPreview["playlistHandoffs"]>[number];

// What the import will do with each line of the old file, by the action the server planned for it.
// Lines that become an account, the media-server connection or a playlist are shown as those, not as settings.
const shownElsewhere = /^(create_|save_|verify_|attach_|import_for_current_user$|import_playlist)/;
const imported = /^(import_|adopt_)/;
const needs = /^(choose_|setup_|review_|requires_|conflict_|manual_review$|needs_review$)/;
const kept = /^(kept_existing|keep_|retain_in_deployment)$/;
const empty = /^(ignore_empty|not_provided)$/;

export function importGroups(items: Item[], playlists: Playlist[] = []) {
  const groups = { imported: [] as Item[], needs: [] as Item[], kept: [] as Item[], unused: [] as Item[], empty: 0 };
  // Each playlist that cannot be linked yet is listed by name with what it needs, so the line for the setting that
  // holds them all would only repeat that.
  const playlistsListed = playlistGroups(playlists).needs.length > 0;
  for (const item of items) {
    if (empty.test(item.action)) groups.empty++;
    else if (item.action === "requires_target_selection" && playlistsListed) continue;
    else if (needs.test(item.action)) groups.needs.push(item);
    else if (shownElsewhere.test(item.action)) continue;
    else if (imported.test(item.action)) {
      if (!item.sensitive) groups.imported.push(item);
    } else if (kept.test(item.action)) groups.kept.push(item);
    else groups.unused.push(item);
  }
  return groups;
}

// Shared accounts come as their own list; personal ones (scrobbling) only as the lines that carry them.
export function importAccounts(preview: Pick<EnvMigrationPreview, "items" | "providerAccounts">) {
  // An account already saved comes back as kept_existing; only those still to be created are "will be imported".
  const ids = (preview.providerAccounts ?? [])
    .filter(account => !account.action || account.action === "create_disabled_if_missing")
    .map(account => account.providerId);
  for (const item of preview.items)
    if (item.action === "import_for_current_user" && item.providerId) ids.push(item.providerId);
  return [...new Set(ids.map(id => id.toLowerCase()))];
}

export function playlistGroups(playlists: Playlist[]) {
  const ready = /^(import_playlist_link|attach_schedule)$/;
  // A playlist linked by an earlier import needs nothing: it is neither imported again nor waiting for the person.
  const linked = (item: Playlist) => item.action === "conflict_existing";
  return {
    ready: playlists.filter(item => ready.test(item.action)),
    linked: playlists.filter(linked),
    needs: playlists.filter(item => !ready.test(item.action) && !linked(item)),
  };
}
