using allstarr.Providers.Tidal;
using allstarr.Providers.Contracts;
using allstarr.Models.Admin;

namespace allstarr.Core.Providers;

public static class CurrentProviderSupportCatalog
{
    public const string Supported = "supported";
    public const string Partial = "partial";
    public const string Unavailable = "unavailable";
    private static readonly string[] CapabilityIds =
    [
        "metadata",
        "streaming",
        "download",
        "playlist",
        "lyrics",
        "health",
        "scrobbling",
        "enrichment",
        "recommendation"
    ];

    // The built-in Tidal source is frozen for 3.0 (TidalProviderRegistration.Offered); it isn't listed while frozen.
    public static IReadOnlyList<AdminUiProviderSupport> All { get; } = Everything()
        .Where(item => item.Id != TidalProvider.StableProviderId || TidalProviderRegistration.Offered).ToArray();

    // Every source this build has code for, frozen ones included.
    internal static IReadOnlyList<AdminUiProviderSupport> Everything() =>
    [
        Provider(
            ProviderIds.AppleMusicKit, ProviderIds.AppleMusicKit, "Apple Music", "user",
            "Personal Media User Token and storefront; public catalog access requires no user token.",
            Capability("metadata", Supported, "Public catalog search, ISRC, track/album/artist detail and paging; private library lookups use the selected account. Web-player authorization is fetched automatically.", "AppleMusicKitMetadataCapabilityAdapterTests; AppleMusicClientTests; AppleWebTokenProviderTests"),
            Capability("playlist", Supported, "Public playlists and selected personal-library playlists, with ordered paging and bounded artwork. Source writeback is unavailable.", "AppleMusicKitPlaylistCapabilityAdapterTests; AppleMusicClientTests"),
            Capability("streaming", Supported, "Optional gateway API 2 streams with the exact selected account. Cold progressive responses do not advertise byte ranges.", "AppleDownloadCapabilityAdapterTests; ProtocolProviderStreamingGatewayTests"),
            Capability("download", Partial, "Optional account-bound managed track artifacts. Wrapper-backed audio requires the selected account to match the wrapper account.", "AppleDownloadCapabilityAdapterTests; apple-gateway tests"),
            Capability("lyrics", Supported, "Optional account-bound synced lyrics artifacts for single tracks.", "AppleDownloadCapabilityAdapterTests; apple-gateway tests"),
            Capability("health", Partial, "Public web-token failures appear on the account card. Optional gateway discovery checks API version, authentication and advertised features.", "AppleMusicClientTests; AppleDownloadEndpointDiscoveryTests")),
        Provider(
            "deezer",
            "deezer",
            "Deezer",
            "mixed",
            "Public metadata; an ARL is required on each managed account used for download or stream work.",
            Capability("metadata", Supported, "Catalog song, album, artist, playlist, and ISRC operations.", "DeezerProviderTests"),
            Capability("streaming", Supported, "Selected-account streams use an exact-provider typed lease and incremental 2 KiB decryption without buffering the full track or advertising ranges.", "DirectProviderDownloadCapabilityAdapterTests; ProtocolProviderStreamingGatewayTests"),
            Capability("download", Supported, "Account-bound encrypted transfer and decryption use a typed host-owned workspace with size, checksum, progress, cancellation, cleanup, and retry contracts.", "DirectProviderDownloadCapabilityAdapterTests; ProviderDownloadArtifactResolverTests"),
            Capability("playlist", Supported, "Read/discovery only; no provider-neutral write contract.", "DeezerProviderTests"),
            Capability("health", Partial, "Account-scoped metadata, playlist, stream, and download probes with durable capability samples.", "ProviderStatusManagerTests; ConfigControllerAuthorizationTests")),
        Provider(
            "qobuz",
            "qobuz",
            "Qobuz",
            "mixed",
            "A user token and user ID belong to each managed account used for stream or download work.",
            Capability("metadata", Supported, "Catalog song, album, artist, playlist, and paged artist-track reads.", "QobuzProviderTests"),
            Capability("streaming", Supported, "Selected-account signed streams use an exact-provider typed lease and preserve real upstream byte ranges and media facts.", "DirectProviderDownloadCapabilityAdapterTests; ProtocolProviderStreamingGatewayTests"),
            Capability("download", Supported, "Account-bound signed downloads use a typed host-owned workspace with media facts, size, checksum, progress, cancellation, cleanup, and retry contracts.", "DirectProviderDownloadCapabilityAdapterTests; ProviderDownloadArtifactResolverTests"),
            Capability("playlist", Partial, "Read/discovery only.", "QobuzProviderTests"),
            Capability("health", Partial, "Account-scoped metadata, playlist, stream, and download probes with durable capability samples.", "ProviderStatusManagerTests; ConfigControllerAuthorizationTests")),
        Provider(
            "tidal",
            "tidal",
            "Tidal",
            "user",
            "A refresh token from the listener's own Tidal sign-in belongs to each managed account; access tokens stay in memory.",
            Capability("metadata", Supported, "Account-bound song, album, artist, ISRC and similar-song reads with artwork, explicit flags and quality labels.", "TidalProviderTests"),
            Capability("streaming", Supported, "Selected-account lossless and lossy files keep real byte ranges; hi-res FLAC is relayed as one sequential fragmented MP4 with its length filled in.", "TidalProviderTests"),
            Capability("health", Partial, "Account-scoped metadata and stream checks through shared diagnostic samples.", "ProviderStatusManagerTests")),
        Provider(
            "monochrome", "monochrome", "Monochrome", "none",
            "Account-free lossless streaming; uses verified Tracks identities or one exact ISRC lookup during playback.",
            Capability("streaming", Supported, "Direct FLAC with measured byte ranges or duration guidance and progressive caching. Tidal IDs are a separate namespace.", "MonochromeProviderTests; TrackIdentityServiceTests"),
            Capability("health", Supported, "Bounded streaming checks use rotating recordings and native catalog discovery.", "MonochromeProviderTests; ProviderStatusManagerTests")),
        Provider(
            "spotify",
            "spotify",
            "Spotify",
            "user",
            "A selected managed account cookie is resolved from its encrypted provider-account secret.",
            Capability("metadata", Unavailable, "No metadata capability is registered.", "none (unsupported)"),
            Capability("playlist", Supported, "Account-bound source paging, snapshots, artwork, provider-neutral matching, virtual reads, and manual/scheduled Jellyfin or Navidrome materialization.", "SpotifyPlaylistCapabilityAdapterTests; PlaylistOrchestrationIntegrationTests; VirtualPlaylistProtocolAdapterTests"),
            Capability("lyrics", Supported, "Native account-bound Spotify lyrics reuse expiring tokens and preserve plain/timed content, source and stable revisions through shared Jellyfin/Subsonic routing.", "SpotifyPlaylistCapabilityAdapterTests; ProtocolLyricsResolverTests"),
            Capability("health", Partial, "Playlist and native lyrics probes remain independently sampled, so one lane does not mask the other.", "ProviderStatusManagerTests; ConfigControllerAuthorizationTests")),
        Provider(
            "amll", "amll", "AMLL TTML DB", "none",
            "Public word timing with strict recording identity checks; no account required.",
            Capability("lyrics", Supported, "Word timing, shared caching and lookup budgets.", "CommunityWordLyricsTests; ChineseWordLyricsCapabilityAdapterTests"),
            Capability("health", Supported, "Bounded public lyrics probe.", "ProviderStatusManagerTests")),
        Provider(
            "zarzlrc", "zarzlrc", "Zarz-LRC", "none",
            "Public Apple Music lyrics by Apple song id; the id is found through the iTunes Search API with strict recording identity checks; no account required.",
            Capability("lyrics", Supported, "Word timing from Apple TTML, shared caching and lookup budgets.", "ZarzLrcLyricsCapabilityAdapterTests"),
            Capability("health", Supported, "Bounded public lyrics probe.", "ProviderStatusManagerTests")),
        Provider(
            "paxsenix", "paxsenix", "Paxsenix", "none",
            "Public Apple Music lyrics by Apple song id; the id is found through the iTunes Search API with strict recording identity checks; no account required.",
            Capability("lyrics", Supported, "Word timing from Apple TTML, shared caching and lookup budgets.", "PaxsenixLyricsCapabilityAdapterTests"),
            Capability("health", Supported, "Bounded public lyrics probe.", "ProviderStatusManagerTests")),
        Provider(
            "neteaselyrics", "neteaselyrics", "NetEase Lyrics", "none",
            "Public word timing with strict recording identity checks; no account required.",
            Capability("lyrics", Supported, "Word timing, shared caching and lookup budgets.", "CommunityWordLyricsTests; ChineseWordLyricsCapabilityAdapterTests"),
            Capability("health", Supported, "Bounded public lyrics probe.", "ProviderStatusManagerTests")),
        Provider(
            "qqlyrics", "qqlyrics", "QQ Music Lyrics", "none",
            "Public word timing with strict recording identity checks; no account required.",
            Capability("lyrics", Supported, "Word timing, shared caching and lookup budgets.", "CommunityWordLyricsTests; ChineseWordLyricsCapabilityAdapterTests"),
            Capability("health", Supported, "Bounded public lyrics probe.", "ProviderStatusManagerTests")),
        Provider(
            "kugoulyrics", "kugoulyrics", "Kugou Lyrics", "none",
            "Public word timing with strict recording identity checks; no account required.",
            Capability("lyrics", Supported, "Word timing, shared caching and lookup budgets.", "CommunityWordLyricsTests; ChineseWordLyricsCapabilityAdapterTests"),
            Capability("health", Supported, "Bounded public lyrics probe.", "ProviderStatusManagerTests")),
        Provider(
            "lrcmux", "lrcmux", "LRCMux", "none",
            "Public word timing with strict recording identity checks; no account required.",
            Capability("lyrics", Supported, "Word timing, shared caching and lookup budgets.", "CommunityWordLyricsTests; ChineseWordLyricsCapabilityAdapterTests"),
            Capability("health", Supported, "Bounded public lyrics probe.", "ProviderStatusManagerTests")),
        Provider(
            "lrcred", "lrcred", "lrc.red", "none",
            "Public ISRC and metadata matching; no account or token required.",
            Capability("lyrics", Supported, "TTML lookup preserves word timing and background vocals.", "LrcRedCapabilityAdapterTests; ProtocolLyricsResolverTests"),
            Capability("health", Supported, "Bounded public metadata and TTML probe.", "ProviderStatusManagerTests")),
        Provider(
            "unison", "unison", "Unison", "none",
            "Lyrics from Unison (https://unison.boidu.dev)",
            Capability("lyrics", Supported, "Public community lyrics in TTML, LRC or plain text; paced reads and cached results.", "UnisonCapabilityAdapterTests"),
            Capability("health", Supported, "Bounded public metadata probe.", "ProviderStatusManagerTests")),
        Provider(
            "lyricsplus", "lyricsplus", "LyricsPlus", "none",
            "Public instances with fallback, or an exclusive optional self-hosted URL.",
            Capability("lyrics", Supported, "Metadata lookup preserves plain content and millisecond line timing through the shared resolver.", "LyricsPlusCapabilityAdapterTests; ProtocolLyricsResolverTests")),
        Provider(
            "musixmatch", "musixmatch", "Musixmatch", "none",
            "Automatic mobile access, with optional encrypted app Debug Info or a user token.",
            Capability("lyrics", Supported, "Identity-checked mobile macro responses prefer richsync, subtitles and plain lyrics with separate automatic and account caches.", "MusixmatchLyricsCapabilityAdapterTests; ProtocolLyricsResolverTests")),
        Provider(
            "musicbrainz",
            "musicbrainz",
            "MusicBrainz",
            "none",
            "Meaningful User-Agent/contact and responsible rate limiting.",
            Capability("metadata", Unavailable, "Not registered as a general search/playback metadata provider.", "none (unsupported)"),
            Capability("enrichment", Supported, "Managed-file identity, credits, release facts, genres, and deterministic tag planning.", "MetadataEnrichmentTests; TrackIdentityServiceTests"),
            Capability("recommendation", Supported, "Verified MusicBrainz relationships improve habit-seeded local similarity; MusicBrainz is not presented as a personalized remote service.", "RecommendationSourceAdapterTests; IntelligenceCoreTests")),
        Provider(
            "lastfm",
            "lastfm",
            "Last.fm",
            "user",
            "Shared API credentials plus an exact user-scoped encrypted session-key reference.",
            Capability("scrobbling", Supported, "Durable Jellyfin and Subsonic playback delivery with idempotent checkpoints and exact user/account scope.", "PlaybackSignalPipelineTests; ScrobblingAdminControllerTests"),
            Capability("recommendation", Supported, "Current listening habits seed bounded similar-track requests with retained explanations.", "RecommendationSourceAdapterTests; IntelligenceCoreTests"),
            Capability("health", Partial, "Connection testing and readiness are exposed; provider failure degrades only this target/source.", "ScrobblingAdminControllerTests; RecommendationSourceAdapterTests")),
        Provider(
            "listenbrainz",
            "listenbrainz",
            "ListenBrainz",
            "user",
            "Exact user-scoped encrypted token with an optional compatible listening address.",
            Capability("playlist", Supported, "Public JSPF playlists, the connected listener's own and created-for playlists, and following the newest playlist of the same kind.", "ListenBrainzPlaylistCapabilityAdapterTests; PlaylistPersistenceServiceTests"),
            Capability("scrobbling", Supported, "Durable Jellyfin and Subsonic playback delivery with idempotent checkpoints and exact user/account scope.", "PlaybackSignalPipelineTests; ScrobblingAdminControllerTests"),
            Capability("recommendation", Supported, "Collaborative-filtering recording recommendations join the same explained, scoped candidate pipeline.", "RecommendationSourceAdapterTests; IntelligenceCoreTests"),
            Capability("health", Partial, "Token validation and source readiness are exposed; provider failure remains isolated.", "ScrobblingAdminControllerTests; RecommendationSourceAdapterTests")),
        Provider("multi-scrobbler", "multi-scrobbler", "multi-scrobbler", "user",
            "Encrypted endpoint token and a configured ListenBrainz-compatible base URL.",
            Capability("scrobbling", Supported, "Durable, destination-bound delivery with retry and uncertain-send review.", "ScopedListenBrainzTargetTests; PlaybackSignalPipelineTests"),
            Capability("health", Supported, "Token validation against the configured endpoint.", "ProviderStatusManagerTests")),
        Provider("koito", "koito", "Koito", "user",
            "Encrypted API token and the instance's ListenBrainz-compatible base URL.",
            Capability("scrobbling", Supported, "Durable, destination-bound delivery with retry and uncertain-send review.", "ScopedListenBrainzTargetTests; PlaybackSignalPipelineTests"),
            Capability("health", Supported, "Token validation against the configured endpoint.", "ProviderStatusManagerTests")),
        Provider(
            "lrclib",
            "lrclib",
            "LRCLib",
            "none",
            "Public API.",
            Capability("lyrics", Supported, "Typed metadata lookup preserves plain/timed content, source, and stable content revision through shared Jellyfin/Subsonic routing.", "BuiltInLyricsCapabilityAdapterTests; ProtocolLyricsResolverTests; LrclibServiceTests")),
        Provider(
            "genius", "genius", "Genius", "none",
            "Public title and artist lookup through the Genius worker; no account required.",
            Capability("lyrics", Supported, "Plain lyrics preserve section headings and remove page footers with bounded reads and failure caching.", "MetadataLyricsCapabilityAdapterTests; ProtocolLyricsResolverTests"),
            Capability("health", Supported, "Bounded public lyrics probe.", "ProviderStatusManagerTests")),
        Provider(
            "extensions",
            "extensions",
            "Trusted JavaScript extensions",
            "mixed",
            "Verified SDK v1 package, explicit permission review, declared account scopes, and staged activation.",
            Capability("metadata", Supported, "Typed search and direct-get hooks run through the permissioned SDK adapter and the shared Jellyfin/Subsonic protocol provider gateway.", "ExtensionCapabilityAdapterTests; ExtensionSdkV1Tests; ProtocolRouteFixtureTests"),
            Capability("streaming", Supported, "Typed stream leases route through the shared Jellyfin/Subsonic provider gateway with network and secret permissions; signed source URLs stay server-side and ranges are forwarded only when advertised.", "ExtensionCapabilityAdapterTests; ProviderRouterTests; ProtocolRouteFixtureTests; ProtocolStreamingResponseAdapterTests"),
            Capability("download", Supported, "Typed download hooks stream approved HTTPS responses through the host-owned artifact broker into the exact durable job workspace; host-derived IDs, checksums, size limits, cancellation, and lineage are enforced.", "ExtensionCapabilityAdapterTests; ProviderDownloadArtifactResolverTests"),
            Capability("playlist", Supported, "Typed playlist discovery, item paging, and permissioned artwork resolution are available; provider mutation remains host-only.", "ExtensionCapabilityAdapterTests; PlaylistOrchestrationIntegrationTests"),
            Capability("lyrics", Supported, "Permissioned typed lyrics lookup reaches both Jellyfin and Subsonic through the shared scoped protocol resolver.", "ExtensionCapabilityAdapterTests; ExtensionSdkV1Tests; ProtocolLyricsResolverTests"),
            Capability("health", Supported, "Account-aware health hooks feed the same provider health path.", "ExtensionCapabilityAdapterTests; ProviderStatusManagerTests"))
    ];

    private static AdminUiProviderSupport Provider(
        string id,
        string? runtimeId,
        string name,
        string accountScope,
        string configuration,
        params AdminUiCapabilitySupport[] overrides)
    {
        var byId = overrides.ToDictionary(item => item.Id, StringComparer.OrdinalIgnoreCase);
        return new AdminUiProviderSupport
        {
            Id = id,
            RuntimeId = runtimeId,
            Name = name,
            AccountScope = accountScope,
            Configuration = configuration,
            Capabilities = CapabilityIds
                .Select(capability => byId.GetValueOrDefault(capability) ?? Capability(
                    capability,
                    Unavailable,
                    "No current Allstarr adapter.",
                    "none (unsupported)"))
                .ToList()
        };
    }

    private static AdminUiCapabilitySupport Capability(
        string id,
        string state,
        string protocolLimit,
        string testCoverage) => new()
        {
            Id = id,
            State = state,
            ProtocolLimit = protocolLimit,
            TestCoverage = testCoverage
        };
}
