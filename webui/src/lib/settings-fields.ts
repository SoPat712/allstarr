import type { ConfigField } from "$lib/api";
import { pathValue } from "$lib/settings";

export function settingRestartNote(description: string) {
  return `${description.trim() ? " · " : ""}Restarts Allstarr`;
}

export function settingValue(config: Record<string, unknown>, field: ConfigField): string {
  if (field.sensitive) return "";
  const value = pathValue(config, field.valuePath);
  if (field.type === "toggle" || field.type === "boolean")
    return String(value === true || String(value).toLowerCase() === "true");
  return value == null ? "" : String(value);
}

export function splitLibraryIds(value: string): string[] {
  return [
    ...new Set(
      value
        .split(",")
        .map(id => id.trim())
        .filter(Boolean),
    ),
  ];
}

export function joinLibraryIds(ids: string[]): string {
  return splitLibraryIds(ids.join(",")).join(",");
}

// Plain names and short help for server settings, shared by the settings pages and Find a setting.
export const settingNames: Record<string, string> = {
  PLAYBACK_START_PREFERENCE: "Playback start for everyone",
  EXPLICIT_FILTER: "Explicit songs for everyone",
  STORAGE_MODE: "Cache played songs",
  CACHE_DURATION_HOURS: "Keep cached songs for (hours)",
  BACKEND_MUSIC_LIBRARY_IDS: "Libraries to use",
  ODESLI_ENABLED: "Look up songs on your other services",
  ODESLI_API_KEY: "song.link API key",
  MUSICLINK_API_KEY: "MusicLink API key",
  SONGPORT_API_KEY: "SongPort API key",
  ODESLI_RATE_LIMIT_MS: "Wait between song.link lookups (milliseconds)",
  EXTENSIONS_ALLOW_REMOTE_INSTALL: "Install extensions from outside your home network",
  PLAYBACK_LASTFM_SIMILAR_ENABLED: "Similar songs from Last.fm when a service has none",
  PLAYBACK_LISTENBRAINZ_SIMILAR_ENABLED: "Similar songs from ListenBrainz",
  PLAYBACK_DEEZER_SIMILAR_ENABLED: "Similar songs from Deezer as a last resort",
  SCROBBLING_LOCAL_TRACKS_ENABLED: "Scrobble songs from your own library",
  ADMIN_BIND_ANY_IP: "Admin page on all network interfaces",
  ADMIN_TRUSTED_SUBNETS: "Trusted admin networks",
  DEBUG_LOG_ALL_REQUESTS: "Log request usage",
  NEW_VERSION_CHECK_ENABLED: "Check for new versions",
  LIBRARY_DOWNLOAD_PATH: "Downloads",
  LIBRARY_KEPT_PATH: "Kept songs",
};

export const settingHelp: Record<string, string> = {
  NEW_VERSION_CHECK_ENABLED:
    "Asks GitHub once a day which versions are out, without saying anything about this server. It never updates anything.",
  CLIENT_API_ENABLED: "Let apps made for Allstarr, such as Songbird, use song details, synced lyrics and mixes.",
  LISTENERS_CAN_CONNECT_OWN_ACCOUNTS: "Let listeners connect personal accounts. Existing connections stay usable.",
  DOWNLOAD_MODE: "Save just the song, or its whole album.",
  PLAYBACK_START_PREFERENCE: "Balanced favors quality when starts stay under 3 seconds.",
  PLAYBACK_LASTFM_SIMILAR_ENABLED: "Use a connected Last.fm account when a service has no suggestions.",
  PLAYBACK_LISTENBRAINZ_SIMILAR_ENABLED: "Use ListenBrainz when the service and Last.fm have no suggestions.",
  PLAYBACK_DEEZER_SIMILAR_ENABLED: "Use Deezer's public catalog, no account needed, when the others have none.",
  SCROBBLING_LOCAL_TRACKS_ENABLED:
    "Leave off when your server's own scrobbler (like Jellyfin's Last.fm plugin) sends them. Streamed songs always scrobble.",
  BACKEND_MUSIC_LIBRARY_IDS: "Choose libraries, or use every library your server allows.",
  ODESLI_ENABLED:
    "Asks link services such as song.link where else each song lives, when your services' own search isn't sure, so playback and lyrics can fall back to your other enabled services",
  ODESLI_API_KEY:
    "Optional. With a key, the official song.link API is asked before song.link's public page. Leave unchanged to keep it.",
  MUSICLINK_API_KEY:
    "Optional. A free key from musiclink.one finds songs by ISRC on Apple Music, Spotify, YouTube Music and more, and is asked first. Leave unchanged to keep it.",
  SONGPORT_API_KEY:
    "Optional. A key from songport.link. Its monthly allowance is small, so it is asked last, only when the other link services found nothing. Leave unchanged to keep it.",
  STORAGE_MODE:
    "Songs saved after streaming start faster next time. Hearts, Keep and retained playlists protect their copies in either mode.",
  CACHE_DURATION_HOURS: "After the last play. The size limit can remove cached songs sooner.",
  MATCHING_LOCAL_PREFERENCE_PERCENT:
    "When no version is a clear match, prefer your own copy over a service's if it scores within this many points.",
};
