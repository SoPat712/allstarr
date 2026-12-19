import { describe, expect, it } from "vitest";
import { importAccounts, importGroups, playlistGroups } from "./env-migration";

const item = (key: string, action: string, extra: object = {}) => ({
  key,
  sourceLine: 1,
  action,
  reason: "",
  sensitive: false,
  ...extra,
});

describe("old settings import groups", () => {
  // The action codes are the ones a real version 2 file produces.
  const items = [
    item("DEEZER_QUALITY", "import_if_absent"),
    item("EXTENSION_REPOSITORIES", "import_registry"),
    item("BACKEND_TYPE", "save_verified_connection"),
    item("JELLYFIN_API_KEY", "verify_backend_access", { sensitive: true }),
    item("DEEZER_ARL", "create_disabled_if_missing", { sensitive: true, providerId: "deezer" }),
    item("SCROBBLING_LASTFM_USERNAME", "import_for_current_user", { providerId: "lastfm" }),
    item("SCROBBLING_LASTFM_SESSION_KEY", "import_for_current_user", { sensitive: true, providerId: "lastfm" }),
    item("SPOTIFY_IMPORT_PLAYLISTS", "import_playlist_links"),
    item("MUSIC_SERVICE", "choose_source"),
    item("APPLE_MUSIC_AIO_URL", "setup_apple"),
    item("ADMIN_BIND_ANY_IP", "retain_in_deployment"),
    item("REDIS_ENABLED", "deprecated_manual_review"),
    item("MUSICBRAINZ_PASSWORD", "retired_credential", { sensitive: true }),
    item("DEBUG_REDACT_SENSITIVE_REQUEST_VALUES", "always_redacted"),
    item("QOBUZ_USER_ID", "ignore_empty"),
  ];

  it("lists only plain settings as settings", () => {
    expect(importGroups(items).imported.map(entry => entry.key)).toEqual(["DEEZER_QUALITY", "EXTENSION_REPOSITORIES"]);
  });

  it("asks the person only about lines that need a decision", () => {
    expect(importGroups(items).needs.map(entry => entry.key)).toEqual(["MUSIC_SERVICE", "APPLE_MUSIC_AIO_URL"]);
  });

  it("does not repeat the playlist setting when each waiting playlist is listed by name", () => {
    const setting = item("SPOTIFY_IMPORT_PLAYLISTS", "requires_target_selection");
    const waiting = { name: "Discover Weekly", action: "requires_target_selection" } as Parameters<
      typeof playlistGroups
    >[0][number];
    expect(importGroups([setting]).needs.map(entry => entry.key)).toEqual(["SPOTIFY_IMPORT_PLAYLISTS"]);
    expect(importGroups([setting], [waiting]).needs).toEqual([]);
    expect(importGroups([setting], [{ ...waiting, action: "import_playlist_link" }]).needs).toHaveLength(1);
  });

  it("separates what stays in the compose file, what is no longer used and what was empty", () => {
    const groups = importGroups(items);
    expect(groups.kept.map(entry => entry.key)).toEqual(["ADMIN_BIND_ANY_IP"]);
    expect(groups.unused.map(entry => entry.key)).toEqual([
      "REDIS_ENABLED",
      "MUSICBRAINZ_PASSWORD",
      "DEBUG_REDACT_SENSITIVE_REQUEST_VALUES",
    ]);
    expect(groups.empty).toBe(1);
  });

  it("names every account once, shared or personal", () => {
    expect(
      importAccounts({ items, providerAccounts: [{ providerId: "Deezer", reason: "", enabledAfterImport: false }] }),
    ).toEqual(["deezer", "lastfm"]);
    // An account already saved is kept as it is, so it isn't listed as one to import.
    expect(
      importAccounts({
        items,
        providerAccounts: [
          { providerId: "Deezer", reason: "", enabledAfterImport: false, action: "kept_existing" },
          { providerId: "Qobuz", reason: "", enabledAfterImport: false, action: "create_disabled_if_missing" },
        ],
      }),
    ).toEqual(["qobuz", "lastfm"]);
  });

  it("keeps playlists that still need something apart from the ones that can sync", () => {
    const playlists = [
      { name: "Ready", sourcePlaylistId: "1", action: "import_playlist_link", reason: "" },
      {
        name: "No account",
        sourcePlaylistId: "2",
        action: "requires_source_account",
        reason: "Connect Spotify first.",
      },
      {
        name: "Linked before",
        sourcePlaylistId: "3",
        action: "conflict_existing",
        reason: "Already linked, with its schedule.",
      },
    ];
    expect(playlistGroups(playlists).ready.map(entry => entry.name)).toEqual(["Ready"]);
    expect(playlistGroups(playlists).needs.map(entry => entry.name)).toEqual(["No account"]);
    expect(playlistGroups(playlists).linked.map(entry => entry.name)).toEqual(["Linked before"]);
  });
});
