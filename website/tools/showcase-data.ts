import type { Page, Route } from "@playwright/test";
import { mockApi } from "../../webui/tests/app-api-mocks";
import { panelFixture, settingsFixture } from "../../webui/tests/shared-design-fixtures";

// Invented household data for the website's dashboard pictures. The people, accounts, playlists and listening are
// made up; the songs are well-known released recordings, and every cover is generated here, not a real album cover.
// Every request is answered in the browser. Anything not on 127.0.0.1 is refused.

export const now = "2026-11-12T17:00:00Z";
const ago = (minutes: number) => new Date(Date.parse(now) - minutes * 60_000).toISOString();
const ahead = (minutes: number) => new Date(Date.parse(now) + minutes * 60_000).toISOString();

const people = { maya: { id: "listener-maya", name: "Maya" }, theo: { id: "listener-theo", name: "Theo" }, ines: { id: "listener-ines", name: "Ines" } };

type Song = { id: string; title: string; artist: string; album: string; seconds: number };
const song = (id: string, title: string, artist: string, album: string, seconds: number): Song => ({ id, title, artist, album, seconds });
export const songs: Song[] = [
  song("s-dreams", "Dreams", "Fleetwood Mac", "Rumours", 257),
  song("s-midnight", "Midnight City", "M83", "Hurry Up, We're Dreaming", 243),
  song("s-electric", "Electric Feel", "MGMT", "Oracular Spectacular", 229),
  song("s-holocene", "Holocene", "Bon Iver", "Bon Iver, Bon Iver", 337),
  song("s-redbone", "Redbone", "Childish Gambino", "\"Awaken, My Love!\"", 327),
  song("s-teardrop", "Teardrop", "Massive Attack", "Mezzanine", 330),
  song("s-myth", "Myth", "Beach House", "Bloom", 258),
  song("s-hill", "Running Up That Hill", "Kate Bush", "Hounds of Love", 300),
  song("s-lucky", "Get Lucky", "Daft Punk", "Random Access Memories", 369),
  song("s-heroes", "\"Heroes\"", "David Bowie", "\"Heroes\"", 371),
  song("s-takeonme", "Take On Me", "a-ha", "Hunting High and Low", 225),
  song("s-dancing", "Dancing Queen", "ABBA", "Arrival", 231),
  song("s-pinkwhite", "Pink + White", "Frank Ocean", "Blonde", 184),
  song("s-space", "Space Song", "Beach House", "Depression Cherry", 320),
  song("s-borderline", "Borderline", "Tame Impala", "The Slow Rush", 237),
  song("s-motion", "Motion Sickness", "Phoebe Bridgers", "Stranger in the Alps", 230),
  song("s-dog", "Dog Days Are Over", "Florence + The Machine", "Lungs", 252),
  song("s-sweet", "Sweet Disposition", "The Temper Trap", "Conditions", 233),
  song("s-young", "Young Folks", "Peter Bjorn and John", "Writer's Block", 277),
  song("s-intro", "Intro", "The xx", "xx", 127),
];
const byId = new Map(songs.map(item => [item.id, item]));
const pick = (...ids: string[]) => ids.map(id => byId.get(id)!);

// Abstract covers: a palette and a pattern chosen from the id, so a song keeps its cover in every picture.
const palettes = [
  ["#0b57d0", "#7cacf8", "#e8f0fe"], ["#b3261e", "#f2b8b5", "#fff8f6"], ["#006c4c", "#8bd8b8", "#e6f6ef"],
  ["#7d5700", "#f7bd48", "#fff3d9"], ["#745574", "#e3badf", "#fbeefa"], ["#006780", "#7bd7f4", "#e3f7fd"],
  ["#1a1c20", "#9b405f", "#ffb0c8"], ["#2c3e50", "#f39c6b", "#fde4d6"], ["#3d2c8d", "#916bbf", "#c996cc"],
  ["#0e3b43", "#2ec4b6", "#cbf3f0"], ["#5c1a1b", "#e76f51", "#f4a261"], ["#14213d", "#fca311", "#e5e5e5"],
];
function hash(text: string) { let value = 2166136261; for (const char of text) value = Math.imul(value ^ char.charCodeAt(0), 16777619); return value >>> 0; }
export function cover(key: string) {
  const h = hash(key), [a, b, c] = palettes[h % palettes.length], kind = (h >>> 8) % 5, r = (n: number) => ((h >>> n) % 97) / 97;
  const shapes = [
    `<circle cx="${180 + r(3) * 160}" cy="${200 + r(5) * 120}" r="150" fill="${b}"/><circle cx="${180 + r(3) * 160}" cy="${200 + r(5) * 120}" r="70" fill="${c}"/>`,
    Array.from({ length: 7 }, (_, i) => `<rect x="${-120 + i * 110}" y="-60" width="52" height="700" fill="${i % 2 ? b : c}" transform="rotate(${25 + r(7) * 20} 256 256)"/>`).join(""),
    `<rect y="${300 + r(4) * 60}" width="512" height="260" fill="${b}"/><circle cx="${140 + r(6) * 230}" cy="${300 + r(4) * 60}" r="96" fill="${c}"/>`,
    Array.from({ length: 36 }, (_, i) => `<circle cx="${56 + (i % 6) * 80}" cy="${56 + Math.floor(i / 6) * 80}" r="${12 + ((h >>> (i % 24)) % 20)}" fill="${i % 3 ? b : c}"/>`).join(""),
    Array.from({ length: 6 }, (_, i) => `<path d="M-20 ${120 + i * 60} Q 128 ${60 + i * 60 + r(i) * 80} 256 ${120 + i * 60} T 532 ${120 + i * 60}" stroke="${i % 2 ? b : c}" stroke-width="26" fill="none"/>`).join(""),
  ];
  return `<svg xmlns="http://www.w3.org/2000/svg" width="512" height="512" viewBox="0 0 512 512"><rect width="512" height="512" fill="${a}"/>${shapes[kind]}</svg>`;
}

const mix = (id: string, kind: string, name: string, description: string, section: "madeForYou" | "moods" | "custom" | "yourServices", art: string[], extra: Record<string, unknown> = {}) => ({
  id, kind, name, description, section, sortOrder: 0, sourceLabel: null, recipeVersion: null, updatedAt: ago(780),
  readiness: { ready: true, message: "Ready" }, inApps: true, appsAllowed: true, coverArtwork: art, songCount: 50,
  publication: { status: "healthy", lastPublishedAt: ago(780), reason: null }, ...extra,
});
const inApps = new Set(["daily-1", "afternoons", "on-repeat", "custom", "lastfm-loved"]);
export const mixes = [
  mix("daily-1", "daily-1", "Dream Pop Blend", "Made for you · dream pop · Beach House, M83, The xx", "madeForYou", ["s-myth", "s-midnight", "s-space", "s-intro"]),
  mix("daily-2", "daily-2", "Indie Blend", "Made for you · indie · MGMT, Tame Impala, Phoebe Bridgers", "madeForYou", ["s-electric", "s-borderline", "s-motion", "s-young"]),
  mix("daily-3", "daily-3", "Soul Blend", "Made for you · R&B · Frank Ocean, Childish Gambino", "madeForYou", ["s-pinkwhite", "s-redbone", "s-teardrop", "s-dreams"]),
  mix("afternoons", "time-of-day", "Your Afternoons", "Songs you play in the afternoon", "madeForYou", ["s-dog", "s-sweet", "s-takeonme", "s-lucky"]),
  mix("discover-weekly", "discover-weekly", "Uncharted", "New to you, based on your taste", "madeForYou", ["s-sweet", "s-young", "s-borderline", "s-holocene"], { inApps: false }),
  mix("release-radar", "release-radar", "Just Dropped", "New from artists you play", "madeForYou", ["s-borderline", "s-motion", "s-myth", "s-electric"]),
  mix("on-repeat", "on-repeat", "Heavy Rotation", "What you're playing most right now", "madeForYou", ["s-dreams", "s-hill", "s-heroes", "s-midnight"]),
  mix("rewind", "rewind", "Long Lost", "Songs you loved and haven't played lately", "madeForYou", ["s-takeonme", "s-dancing", "s-heroes", "s-hill"]),
  ...["Chill", "Focus", "Workout", "Party", "Sleep"].map((name, index) => mix(name.toLowerCase(), name.toLowerCase(), name,
    ["Calm songs from your library", "Steady songs without many words", "Fast, high-energy songs", "Songs to dance to", "Slow, quiet songs"][index], "moods",
    [["s-holocene", "s-intro", "s-space", "s-teardrop"], ["s-intro", "s-teardrop", "s-holocene", "s-myth"], ["s-lucky", "s-dog", "s-takeonme", "s-electric"], ["s-dancing", "s-lucky", "s-takeonme", "s-young"], ["s-space", "s-holocene", "s-myth", "s-intro"]][index],
    { inApps: index === 0 || index === 4 })),
  mix("custom", "custom", "Saturday Cleaning", "Started from Dancing Queen", "custom", ["s-dancing", "s-takeonme", "s-dog", "s-lucky"]),
  { ...mix("lastfm-loved", "external", "Loved on Last.fm", "From Last.fm · kept in sync", "yourServices", ["s-dreams", "s-heroes", "s-hill", "s-redbone"]), sourceLabel: "Last.fm" },
  { ...mix("lb-weekly", "external", "Weekly Exploration", "From ListenBrainz · kept in sync", "yourServices", ["s-young", "s-sweet", "s-intro", "s-motion"]), sourceLabel: "ListenBrainz" },
];
for (const item of mixes) if (item.section !== "moods") item.inApps = inApps.has(item.id);
const mixSongs = (ids: string[]) => ids.map((id, index) => ({ mixId: "daily-1", generation: 1, source: index % 3 ? "library" : "service",
  reason: ["Played 9 times in 30 days", "Similar to Beach House", "From your hearts", "Sounds like your evenings"][index % 4], score: 1,
  song: { id, canonicalRecordingId: null, title: byId.get(id)!.title, artist: byId.get(id)!.artist, album: byId.get(id)!.album, durationMilliseconds: byId.get(id)!.seconds * 1000 } }));

const providers = [
  { id: "jellyfin", name: "Jellyfin", categories: ["streaming"] },
  { id: "spotify", name: "Spotify", categories: ["metadata", "playlists"], runtimeCapabilities: [{ id: "playlists", health: "healthy", ready: true, canTest: true }] },
  { id: "deezer", name: "Deezer", implementationOrigin: "extension", categories: ["metadata", "streaming", "playlists"], runtimeCapabilities: [{ id: "streaming", health: "healthy", ready: true, canTest: true }] },
  { id: "qobuz", name: "Qobuz", implementationOrigin: "extension", categories: ["streaming", "download"], runtimeCapabilities: [{ id: "streaming", health: "healthy", ready: true, canTest: true }] },
  { id: "apple-musickit", name: "Apple Music", categories: ["metadata", "playlists", "streaming", "lyrics"], runtimeCapabilities: [{ id: "streaming", health: "healthy", ready: true, canTest: true }] },
  { id: "monochrome", name: "Monochrome", categories: ["streaming"], runtimeCapabilities: [{ id: "streaming", health: "healthy", ready: true, canTest: true }] },
  { id: "lrclib", name: "LRCLIB", categories: ["lyrics"] },
  { id: "musicbrainz", name: "MusicBrainz", categories: ["metadata"] },
  { id: "lastfm", name: "Last.fm", categories: ["scrobbling", "playlists"] },
  { id: "listenbrainz", name: "ListenBrainz", categories: ["scrobbling", "playlists"] },
];
const capability = (provider: string, cap: string, account: string, scope = "shared") => ({ provider, providerAccountId: `acct-${provider}`, providerAccountName: account,
  capability: cap, accountScope: scope, supported: true, enabled: true, configuration: "configured", health: "healthy", ready: true, canAttempt: true, canTest: true, testedAt: ago(20) });
const statuses = [
  capability("deezer", "streaming", "Household Deezer"), capability("deezer", "metadata", "Household Deezer"),
  capability("qobuz", "streaming", "Household Qobuz"), capability("apple-musickit", "streaming", "Maya's Apple Music", "personal"),
  capability("spotify", "playlists", "Maya's Spotify", "personal"), capability("monochrome", "streaming", "Public access", "public"),
  capability("lastfm", "scrobbling", "Maya's Last.fm", "personal"), capability("listenbrainz", "scrobbling", "Theo's ListenBrainz", "personal"),
];
const account = (provider: string, displayName: string, scope: "Shared" | "Personal", owner?: { id: string; name: string }) => ({
  id: `acct-${provider}`, providerId: provider, displayName, sourceDisplayName: providers.find(item => item.id === provider)?.name, scope, enabled: true, revision: 1,
  canManage: true, canChangeAudience: true, ownerUserId: owner?.id ?? null, ownerDisplayName: owner?.name ?? null, createdByUserId: people.maya.id,
  creatorDisplayName: people.maya.name, configuredFields: ["token"], secret: { configured: true, revoked: false }, createdAt: ago(60 * 24 * 40), updatedAt: ago(60 * 24 * 3),
});
const accounts = [
  account("deezer", "Household Deezer", "Shared"), account("qobuz", "Household Qobuz", "Shared"),
  account("apple-musickit", "Maya's Apple Music", "Personal", people.maya), account("spotify", "Maya's Spotify", "Personal", people.maya),
  account("lastfm", "Maya's Last.fm", "Personal", people.maya), account("listenbrainz", "Theo's ListenBrainz", "Personal", people.theo),
];
const packages = [
  { id: "deezer", extensionId: "deezer", displayName: "Deezer", version: "2.1.0", description: "Search the catalog and stream full songs from your connected Deezer account.", lifecycle: "active", state: "active", active: true, installed: true, permissionReviewRequired: false, hasPermissions: true, capabilities: ["metadata", "streaming", "playlists"], revision: 1 },
  { id: "qobuz", extensionId: "qobuz", displayName: "Qobuz", version: "1.4.2", description: "Stream and save lossless songs from your Qobuz account.", lifecycle: "active", state: "active", active: true, installed: true, permissionReviewRequired: false, hasPermissions: true, capabilities: ["streaming", "download"], revision: 1 },
];

type Link = Record<string, unknown>;
const link = (id: string, name: string, source: string, total: number, local: number, extra: Link = {}): Link => ({
  id, name, enabled: true, revision: 1, playlistKind: "yours", inApps: true, countsTowardLibrary: true, sourceProviderId: source, sourcePlaylistId: id,
  providerAccountId: `acct-${source}`, targetProtocol: "jellyfin", targetBackendInstanceId: "home", targetPlaylistId: `${id}-copy`, artworkUrl: `/api/admin/playlist-links/${id}/artwork/cover`,
  mode: "hybrid", importMode: "linked", projectionMode: "resolved", materializationMode: "reconcile", trackRetention: "onDemand",
  mirrorStaleEntries: true, preserveManualEntries: true, syncName: true, syncDescription: true, syncArtwork: true, ruleVersion: "1", policyVersion: "1",
  trackCount: total, matchedCount: total, unmatchedCount: 0, playableCount: total, materializedCount: local, lastRunCode: null, lastSyncedAt: ago(95),
  routeCoverage: [{ providerId: "local", count: local }, { providerId: source === "spotify" ? "deezer" : source, count: total - local }],
  metrics: { total, matched: total, unresolved: 0, review: 0, rejected: 0, playable: total, materialized: local }, ...extra,
});
export const playlistLinks = [
  link("sunday", "Sunday Morning", "spotify", 48, 31),
  link("roadtrip", "Road Trip", "spotify", 112, 64),
  link("latenight", "Late Night Drive", "deezer", 36, 12),
  link("kitchen", "Kitchen Dancing", "apple-musickit", 57, 40),
  link("focus", "Deep Focus", "qobuz", 74, 22, { importMode: "oneTime" }),
  link("top-world", "Top Worldwide", "deezer", 100, 18, { playlistKind: "feed", countsTowardLibrary: false }),
  link("lb-weekly", "Weekly Exploration", "listenbrainz", 50, 9, { playlistKind: "feed", countsTowardLibrary: false }),
];

const activity = [
  { id: "a1", kind: "playlist", label: "Update playlist", state: "succeeded", detail: "Road Trip · 3 songs added, order kept.", playlistName: "Road Trip", occurredAt: ago(12), actorDisplayName: "Maya" },
  { id: "a2", kind: "caching", label: "Song kept", state: "verified", detail: "Midnight City · M83 · Lossless copy saved.", sourceTitle: "Midnight City", sourceArtist: "M83", providerId: "qobuz", occurredAt: ago(26), actorDisplayName: "Theo", artworkUrl: "/api/admin/downloads/artwork/s-midnight" },
  { id: "a3", kind: "scrobble", label: "Send a listen", state: "succeeded", detail: "Dreams · Fleetwood Mac · Last.fm", sourceTitle: "Dreams", sourceArtist: "Fleetwood Mac", occurredAt: ago(31), actorDisplayName: "Maya" },
  { id: "a4", kind: "match", label: "Song matched", state: "succeeded", detail: "Borderline · Tame Impala · your library", sourceTitle: "Borderline", sourceArtist: "Tame Impala", occurredAt: ago(48), actorDisplayName: "Maya" },
  { id: "a5", kind: "playlist", label: "Import playlist", state: "succeeded", detail: "Kitchen Dancing · 57 songs, all playable.", playlistName: "Kitchen Dancing", occurredAt: ago(130), actorDisplayName: "Ines" },
  { id: "a6", kind: "job", label: "Refresh mixes", state: "succeeded", detail: "16 mixes ready for Maya.", occurredAt: ago(600), actorDisplayName: "Maya" },
  { id: "a7", kind: "job", label: "Back up settings and history", state: "succeeded", detail: "Verified backup, 42 MB.", occurredAt: ago(840), actorDisplayName: "Allstarr" },
].map(item => ({ source: "System", actorUserId: people.maya.id, ...item }));

const nowPlaying = [
  { deviceId: "phone-maya", userId: people.maya.id, userName: "Maya", client: "Finamp", device: "Phone", itemId: "s-myth", title: "Myth", artist: "Beach House", album: "Bloom",
    providerId: "jellyfin", catalogProviderId: "jellyfin", sourceConfirmed: true, artworkUrl: "/api/admin/downloads/artwork/s-myth", positionSeconds: 151, durationSeconds: 258, progress: 151 / 258,
    isPaused: false, lastActivity: ago(0), positionUpdatedAt: now, scrobbleThresholdSeconds: 129, scrobbleEligible: true, scrobbled: true,
    scrobbleDeliveries: [{ targetId: "lastfm", kind: "scrobble", state: "delivered" }] },
  { deviceId: "desk-theo", userId: people.theo.id, userName: "Theo", client: "Feishin", device: "Desktop", itemId: "ext-qobuz-borderline", title: "Borderline", artist: "Tame Impala", album: "The Slow Rush",
    providerId: "qobuz", providerAccountName: "Household Qobuz", catalogProviderId: "qobuz", sourceConfirmed: true, cached: true, artworkUrl: "/api/admin/downloads/artwork/s-borderline", positionSeconds: 64, durationSeconds: 237, progress: 64 / 237,
    isPaused: false, lastActivity: ago(0), positionUpdatedAt: now, scrobbleThresholdSeconds: 118, scrobbleEligible: false, scrobbled: false, scrobbleDeliveries: [] },
];

const stats = (days: number) => ({
  period: { from: null, to: "2026-11-12", timeZoneId: "America/New_York" }, playCount: days > 7 ? 412 : 96, activeDays: Math.min(days, 7), importedCount: 0, observedSince: "2025-03-02",
  estimatedTimeFromSongLengthsMilliseconds: (days > 7 ? 412 : 96) * 240_000, coverage: { unknownSongIdentityCount: 0, unknownDurationCount: 0 },
  topSongs: pick("s-myth", "s-dreams", "s-midnight", "s-borderline", "s-hill").map((item, index) => ({ title: item.title, artist: item.artist, album: item.album, playCount: 14 - index * 2, artworkUrl: `/api/admin/downloads/artwork/${item.id}` })),
  topArtists: ["Beach House", "Fleetwood Mac", "M83", "Tame Impala", "Frank Ocean"].map((artist, index) => ({ artist, playCount: 31 - index * 4, artworkUrl: `/api/admin/downloads/artwork/artist-${index}` })),
  topAlbums: pick("s-myth", "s-dreams", "s-midnight").map((item, index) => ({ album: item.album, artist: item.artist, playCount: 22 - index * 5, artworkUrl: `/api/admin/downloads/artwork/${item.id}` })),
  uniqueSongs: 230, uniqueArtists: 74, timelineUnit: "day",
  timeline: ["2026-11-06", "2026-11-07", "2026-11-08", "2026-11-09", "2026-11-10", "2026-11-11", "2026-11-12"].map((key, index) => ({ key, plays: [11, 18, 22, 9, 13, 15, 8][index] })),
  longestStreakDays: 23,
});

const home = {
  schema: { providers, activeBackend: "Jellyfin" },
  status: { version: "3.0.0", backendType: "Jellyfin", durableStorage: { readiness: "Ready" } },
  stats: { linkedPlaylists: playlistLinks.length, playableTracks: 4_812, unresolvedTracks: 0, activeJobs: 0, completedListens: 31, currentWeekListens: 96,
    previousWeekListens: 81, scrobbleDeliveries: 96, cacheTracks: 214, keptTracks: 38, topArtist: { name: "Beach House", listens: 31 } },
  providerHealth: { providers: ["deezer", "qobuz", "apple-musickit", "monochrome"].map(providerId => ({ providerId, enabledAccountCount: 1, capabilityTotal: 2, healthyCapabilityCount: 2, failedCapabilityCount: 0, lastCheckedAt: ago(20) })) },
  activity: { items: activity, hasMore: false },
};

const match = (id: string, source: Song, target: Partial<Song> & { providerId: string; version?: string }, confidence: number, state = "ambiguous", local = false) => ({
  externalSnapshotId: id, providerId: "spotify", state, confidence, threshold: .88, title: source.title, artist: source.artist, album: source.album, durationMilliseconds: source.seconds * 1000,
  isrc: null, playlistNames: [["Late Night Drive", "Road Trip", "Sunday Morning"][hash(id) % 3]], allowedAuthorityScopes: ["personal", "household"], canonicalRecordingId: `r-${id}`,
  providerIdentities: [], reasons: [], warnings: [], manualAuthorities: [],
  target: { providerId: target.providerId, externalId: `t-${id}`, title: target.title ?? source.title, artist: source.artist, album: target.album ?? source.album,
    durationMilliseconds: (target.seconds ?? source.seconds) * 1000, isrc: null, artworkUrl: `/api/admin/downloads/artwork/${source.id}` },
  candidates: [
    { isCurrent: true, isLocal: false, title: target.title ?? source.title, artist: source.artist, album: target.album ?? source.album, durationMilliseconds: (target.seconds ?? source.seconds) * 1000, providerTrackIds: { [target.providerId]: `t-${id}` }, confidence },
    { isLocal: local, libraryTrackId: local ? `lib-${id}` : undefined, title: source.title, artist: source.artist, album: source.album, durationMilliseconds: source.seconds * 1000, providerTrackIds: local ? {} : { qobuz: `q-${id}` }, confidence: .99,
      components: { title: 1, artist: 1, album: 1, duration: 1 }, reasons: ["title_exact", "artist_exact", "duration_close"] },
  ],
});
const lowTide = song("low-tide", "Low Tide", "Saltwater Choir", "Harbour Lights", 244);
const matches = [
  match("m1", lowTide, { providerId: "deezer", title: "Low Tide (Live)", album: "Harbour Lights Live", seconds: 262 }, .84, "ambiguous", true),
  match("m2", byId.get("s-dreams")!, { providerId: "deezer", title: "Dreams (2004 Remaster)", seconds: 258 }, .86),
  match("m3", byId.get("s-heroes")!, { providerId: "apple-musickit", title: "\"Heroes\" (Single Version)", seconds: 210 }, .79),
  ...pick("s-midnight", "s-electric", "s-holocene", "s-redbone", "s-lucky").map((item, index) => match(`a${index}`, item, { providerId: index % 2 ? "deezer" : "qobuz" }, .99 - index * .01, "accepted")),
];
const matchStats = { total: 1_212, playlistCount: 7, matched: 1_209, accepted: 1_193, automatic: 1_193, manualMatches: 16, manualRejections: 0, suggested: 0, ambiguous: 3, review: 3, unresolved: 0, rejected: 0, attention: 3,
  // Each filter chip's count, as the server sends it (needs a look, matched by Allstarr, chosen by you, no match, all).
  filters: { needs: 3, automatic: 1_193, manual: 16, rejected: 0, all: 1_212 } };

// The setup guide of a new installation, as the server lists it (Core/Configuration/OnboardingGuide.cs), with the
// first step done and "Choose your sources" open.
const guideStep = (id: string, title: string, explanation: string, href: string | null, state = "pending") => ({ id, title, explanation, href, required: id === "backend-identity", state });
const onboardingStatus = {
  completed: false, setupOpen: true, shouldRedirectToSetup: false, schemaVersion: "onboarding-v1", completedSteps: ["backend-identity"], skippedSteps: [],
  completionSource: "", revision: 2, recoveryNotices: [], migration: { available: false, completed: false, firstRun: true },
  steps: [
    guideStep("backend-identity", "Your media server", "Your media-server account decides what you can see and play. Once it is connected, your apps keep working while you finish the other steps.", null, "reviewed"),
    guideStep("sources", "Choose your sources", "Connect a streaming account or install an extension to search and play music you do not own. Your own library works without one.", "#/sources/services"),
    guideStep("routing-quality", "Set source order and quality", "Choose which service Allstarr tries first for song details, playback, downloads and lyrics. Set the highest quality you want and whether a lower quality is acceptable when that is all a service has. Your own songs always play from your library.", "#/settings/quality"),
    guideStep("playlists", "Review playlists", "Check the playlists you follow. A playlist can be copied once or kept in sync, into a new playlist or one you already have. Songs keep the order they have on the service, and a sync only removes songs that Allstarr added itself.", "#/library/playlists"),
    guideStep("matching", "Review matches", "Allstarr plays your own file for a playlist song whenever you have it. Look through the matches it was not sure about and correct any that are wrong.", "#/library/matches"),
    guideStep("lyrics-kept", "Lyrics and kept songs", "Choose where lyrics come from. Songs you heart and playlists set to keep copies can be saved for everyone on this server.", "#/settings/sources"),
    guideStep("scrobbling", "Listening history and scrobbling", "Connect Last.fm, ListenBrainz or another history service if you want your plays sent there. A play that may not have arrived is shown for you to check; it is not sent a second time on its own.", "#/sources/accounts"),
    guideStep("listeners", "Listener choices", "People sign in with their media-server account, and its role decides what they may do. Choose whether they can connect their own service accounts and which shared settings they can change for themselves.", "#/settings/people"),
    guideStep("apps", "Connect your music apps", "Set the address your listeners enter in their music apps, usually this server's address with port 5274. Then add a Jellyfin or Subsonic server in each app with that address and the usual media-server sign-in. Apps made for Allstarr, such as Songbird, also need Apps built for Allstarr turned on.", "#/settings/apps"),
    guideStep("apple", "Optional Apple downloads", "Apple downloads are off unless you turn them on, and an Apple account works without them. To turn them on, check the add-on in Sources, run the command shown there on the server, then finish the connection checks.", "#/sources/services/apple-musickit"),
  ],
};

// Media servers the first-run form finds on the Docker network. Container names only; no real address.
const discovered = [
  { backend: "Jellyfin", url: "http://jellyfin:8096", product: "Jellyfin Server", version: "12.0.0", serverName: "Home music", openSubsonic: false },
  { backend: "Subsonic", url: "http://navidrome:4533", product: "Navidrome", version: "0.58.0", serverName: null, openSubsonic: true },
];

export type ShowcaseOptions = { admin?: boolean; settings?: boolean; firstRun?: boolean; setupGuide?: boolean };

// Registers the showcase answers. The shared test fixtures answer the rest of the dashboard's reads with neutral values.
export async function mockShowcase(page: Page, options: ShowcaseOptions = {}) {
  const admin = options.admin ?? true;
  const unhandled = new Set<string>();
  await page.addInitScript(() => {
    // A live-updates stream that stays connected, so the header reads as connected rather than reconnecting.
    class QuietEventSource extends EventTarget {
      readyState = 1; url: string; withCredentials = false; onerror: unknown = null; onmessage: unknown = null; onopen: unknown = null;
      constructor(url: string) { super(); this.url = url; setTimeout(() => this.dispatchEvent(new MessageEvent("stream-status", { data: "{}" })), 50); }
      close() { this.readyState = 2; }
    }
    (window as unknown as { EventSource: unknown }).EventSource = QuietEventSource;
  });
  await mockApi(page);
  await panelFixture(page);
  // The settings pages read their fields from the shared settings fixture.
  if (options.settings) await settingsFixture(page);
  await page.route("**/*", async (route: Route) => {
    const request = route.request(), url = new URL(request.url()), path = url.pathname;
    if (!["127.0.0.1", "localhost"].includes(url.hostname)) return route.abort();
    if (!path.startsWith("/api/")) return route.fallback();
    if (request.method() !== "GET") return route.fulfill({ json: {} });
    const reply = (json: unknown) => route.fulfill({ json });
    if (path.includes("/artwork")) return route.fulfill({ contentType: "image/svg+xml", body: cover(decodeURIComponent(path.split("/").filter(Boolean).at(-1) === "cover" ? path : path.split("/").at(-1)!)) });
    if (path.endsWith("/avatar")) return route.fulfill({ status: 404 });
    if (options.firstRun) {
      if (path === "/api/admin/auth/me") return reply({ authenticated: false, backend: "Jellyfin", backendConfigured: false });
      if (path === "/api/admin/auth/setup") return reply({ storageReady: true, configured: false, csrfToken: "showcase" });
      if (path === "/api/admin/auth/setup/discover") return reply({ candidates: discovered });
      if (path.startsWith("/api/admin/auth/oidc")) return reply({ enabled: false });
    }
    if (options.setupGuide && path === "/api/admin/onboarding/status") return reply(onboardingStatus);
    if (path === "/api/admin/auth/me") return reply({ authenticated: true, backend: "Jellyfin", backendConfigured: true, user: { id: people.maya.id, allstarrUserId: people.maya.id, name: people.maya.name, isAdministrator: admin } });
    if (path === "/api/admin/ui/schema" && !options.settings) return reply({ activeBackend: "Jellyfin", providers, settings: [], priorityGroups: [], configSections: [] });
    if (path === "/api/admin/ui/home") return reply(home);
    if (path === "/api/admin/ui/now-playing") return reply({ items: admin ? nowPlaying : nowPlaying.slice(0, 1) });
    if (path === "/api/admin/ui/activity") return reply({ items: activity, hasMore: false });
    if (path === "/api/admin/ui/provider-summaries") return reply({ providers: home.providerHealth.providers });
    if (path === "/api/admin/stats") return reply(stats(Number(url.searchParams.get("days") ?? 7)));
    if (path === "/api/admin/mixes") return reply(mixes);
    if (path === "/api/admin/mixes/publish-setting") return reply({ enabled: true });
    if (path.startsWith("/api/admin/mixes/")) { const item = mixes.find(entry => entry.id === path.split("/").at(-1)) ?? mixes[0]; return reply({ mix: item, songs: mixSongs(songs.slice(0, 12).map(entry => entry.id)) }); }
    if (path === "/api/admin/playlist-links") return reply({ playlistLinks });
    if (path === "/api/admin/provider-accounts") return reply({ listenersCanConnectOwnAccounts: true, accounts, audienceUsers: Object.values(people).map(person => ({ id: person.id, displayName: person.name })) });
    if (path === "/api/admin/providers/status") return reply(statuses);
    if (path === "/api/admin/extensions/packages") return reply(packages);
    if (path === "/api/admin/extensions/store") return reply({ items: [], errors: [] });
    if (path.startsWith("/api/admin/providers/use")) return reply({ householdRevision: "1", personalRevision: "1", providers: providers.map(provider => ({ providerId: provider.id, householdMode: "automatic", personalMode: null, effectiveMode: "automatic", canChoosePersonal: true })) });
    if (path === "/api/admin/providers/health-history" || path.endsWith("/health-history")) return reply({ capturedAt: ago(20), counts: { passed: 24, failed: 0, neutral: 0 }, checks: [] });
    if (path === "/api/admin/track-matches" || path === "/api/admin/track-matches/selection") {
      const state = url.searchParams.get("state"), snapshot = url.searchParams.get("externalSnapshotId");
      const rows = snapshot ? matches.filter(item => item.externalSnapshotId === snapshot) : state === "accepted" || state === "automatic" ? matches.filter(item => item.state === "accepted")
        : state === "all" ? matches : matches.filter(item => item.state === "ambiguous");
      return reply({ matches: rows, stats: matchStats, pagination: { page: 1, pageSize: 50, total: rows.length, totalPages: 1 } });
    }
    if (path.includes("/track-matches/targets/")) return reply({ tracks: [], providers: [] });
    if (path === "/api/admin/playlist-sources") return reply({ accounts: [
      { id: "acct-spotify", providerId: "spotify", displayName: "Maya's Spotify", scope: "personal" },
      { id: "acct-lastfm", providerId: "lastfm", displayName: "Maya's Last.fm", scope: "personal" },
      { id: "acct-listenbrainz", providerId: "listenbrainz", displayName: "Maya's ListenBrainz", scope: "personal" },
    ], blockedAccounts: [], providers: [] });
    if (path.startsWith("/api/admin/playlist-sources/acct-") && path.endsWith("/playlists")) {
      const account = path.split("/")[4];
      const lists = account === "acct-spotify"
        ? [["liked", "Liked Songs", 342], ["sp-rainy", "Rainy Day Records", 41], ["sp-gym", "Gym Mornings", 58], ["sp-dinner", "Dinner Party", 33]]
        : [["lb-jams", "Weekly Jams", 50], ["lb-top", "Top Discoveries of 2026", 50]];
      return reply({ items: lists.map(([id, name, trackCount]) => ({ id, providerId: account.slice(5), name, owner: "Maya", description: null, trackCount, sourceRevision: "1",
        artworkUrl: `/api/admin/playlist-sources/artwork/${id}` })), nextCursor: null, isPartial: false });
    }
    if (path === "/api/admin/downloads") return reply({ storage: url.searchParams.get("storage") ?? "cache", files: [], count: 214, managedCount: 214, diagnosticCount: 0, totalSize: 6_400_000_000, totalSizeFormatted: "6.4 GB" });
    if (path === "/api/admin/storage") return reply({ storage: { provider: "Sqlite", readiness: "Ready" }, backups: [{ id: "backup", fileName: "backup.zip", status: "verified", createdAt: ago(840), bytes: 42_000_000, origin: "scheduled" }],
      backupPolicy: { enabled: true, timeUtc: "08:00" }, backupStatus: { state: "idle", nextRunAt: ahead(600), lastSuccessAt: ago(840) } });
    if (path === "/api/admin/cache") return reply({ media: { payloadBytes: 6_400_000_000, maximumBytes: 20_000_000_000 } });
    if (path === "/api/admin/releases") return reply({ entries: ["Saltwater Choir", "Nova Hale", "The Lantern Years"].map((artist, index) => ({ id: `rel-${index}`, title: ["Afterlight", "Small Hours", "Tidal Glass"][index], artist, releaseDate: ["2026-11-07", "2026-11-04", "2026-10-31"][index], type: ["album", "single", "ep"][index], sources: [], isExplicit: false, edition: "", artworkUrl: `/api/admin/releases/artwork/rel-${index}` })), excluded: [], coverage: [] });
    unhandled.add(path);
    return route.fallback();
  });
  return unhandled;
}
