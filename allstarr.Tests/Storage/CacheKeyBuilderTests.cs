using allstarr.Core.Caching;

namespace allstarr.Tests;

public class CacheKeyBuilderTests
{
    [Fact]
    public void ProviderSearchKeys_IsolateAccountRevisionsPoliciesAndRequestedCategories()
    {
        var account = Guid.CreateVersion7();
        string Key(Guid? accountId = null, long revision = 1, string scope = "listener-policy",
            string query = "private query", int limit = 10, bool albums = false) =>
            CacheKeyBuilder.BuildProviderSearchKey("qobuz", accountId ?? account, revision, scope, query,
                limit, true, albums, false);
        var key = Key();
        Assert.StartsWith("search:v3:", key, StringComparison.Ordinal);
        Assert.StartsWith("search:v4:", Key(albums: true), StringComparison.Ordinal);
        Assert.Equal(ApplicationCacheCategory.SearchResults, ApplicationCachePolicyRegistry.Classify(Key(albums: true)));
        var albumMetadata = CacheKeyBuilder.BuildProtocolMetadataKey("deezer", "scope", "Album:detail", "album");
        Assert.StartsWith("protocol:metadata:v2:", albumMetadata, StringComparison.Ordinal);
        Assert.Equal(ApplicationCacheCategory.ProviderResponse, ApplicationCachePolicyRegistry.Classify(albumMetadata));
        Assert.Equal(ApplicationCacheCategory.SearchResults, ApplicationCachePolicyRegistry.Classify(key));
        Assert.Equal(ApplicationCacheCategory.SearchResults, ApplicationCachePolicyRegistry.Classify(key.Replace("search:v3:", "search:v2:", StringComparison.Ordinal)));
        Assert.DoesNotContain("private query", key);
        Assert.DoesNotContain("listener-policy", key);
        Assert.NotEqual(key, Key(accountId: Guid.CreateVersion7()));
        Assert.NotEqual(key, Key(revision: 2));
        Assert.NotEqual(key, Key(scope: "another-listener-policy"));
        Assert.NotEqual(key, Key(query: "another query"));
        Assert.NotEqual(key, Key(limit: 20));
        Assert.NotEqual(key, Key(albums: true));
    }

    [Fact]
    public void LyricsAndMetadataKeys_ShouldMatchExpectedFormats()
    {
        Assert.StartsWith("lyrics:v2:", CacheKeyBuilder.BuildLyricsKey("Artist", "Title", "Album", 240));
        Assert.Equal("lyrics:id:v2:42", CacheKeyBuilder.BuildLyricsByIdKey(42));
        Assert.Equal(
            ApplicationCacheCategory.CanonicalMetadata,
            ApplicationCachePolicyRegistry.Classify(CacheKeyBuilder.BuildAlbumKey("qobuz", "42")));
        Assert.Equal(
            ApplicationCacheCategory.CanonicalMetadata,
            ApplicationCachePolicyRegistry.Classify(CacheKeyBuilder.BuildArtistKey("qobuz", "7")));
        Assert.Equal(
            ApplicationCacheCategory.Artwork,
            ApplicationCachePolicyRegistry.Classify(
                CacheKeyBuilder.BuildProviderPlaylistArtworkDescriptorKey("spotify", "mix", "rev")));
    }

    [Fact]
    public void MusicBrainzAndOdesliKeys_ShouldMatchExpectedFormats()
    {
        Assert.Equal(
            "musicbrainz:isrc:v3:musicbrainz:usabc123",
            CacheKeyBuilder.BuildMusicBrainzIsrcKey("USABC123"));
        Assert.StartsWith(
            "musicbrainz:search:v3:musicbrainz:",
            CacheKeyBuilder.BuildMusicBrainzSearchKey("Title", "Artist", 5));
        Assert.Equal(
            "musicbrainz:recording:v3:musicbrainz:abc-def",
            CacheKeyBuilder.BuildMusicBrainzMbidKey("abc-def"));
        Assert.NotEqual(
            CacheKeyBuilder.BuildMusicBrainzMbidKey("abc-def"),
            CacheKeyBuilder.BuildMusicBrainzMbidKey("abc-def", "brainzmash"));

        Assert.StartsWith("odesli:tidal-to-spotify:v2:", CacheKeyBuilder.BuildOdesliTidalToSpotifyKey("123"));
        var urlKey = CacheKeyBuilder.BuildOdesliUrlToSpotifyKey("https://example.com/track?token=secret");
        Assert.StartsWith("odesli:url-to-spotify:v2:", urlKey, StringComparison.Ordinal);
        Assert.DoesNotContain("example.com", urlKey, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", urlKey, StringComparison.Ordinal);

        var translationKey = CacheKeyBuilder.BuildOdesliTranslationKey(
            "https://example.com/track?token=secret",
            "Deezer");
        Assert.StartsWith("odesli:translate:v2:", translationKey, StringComparison.Ordinal);
        Assert.EndsWith(":deezer", translationKey, StringComparison.Ordinal);
        Assert.DoesNotContain("example.com", translationKey, StringComparison.Ordinal);
        Assert.DoesNotContain("secret", translationKey, StringComparison.Ordinal);
    }

    [Fact]
    public void PlaylistDiscoveryKeys_AreScopedHashedProviderResponses()
    {
        var userId = Guid.CreateVersion7();
        var accountId = Guid.CreateVersion7();
        var key = CacheKeyBuilder.BuildProviderPlaylistDiscoveryKey(
            userId, accountId, 7, "spotify", "private mix", "signed-cursor", 100);
        var otherUserKey = CacheKeyBuilder.BuildProviderPlaylistDiscoveryKey(
            Guid.CreateVersion7(), accountId, 7, "spotify", "private mix", "signed-cursor", 100);

        Assert.StartsWith(
            $"playlist:discovery:v3:{userId:N}:{accountId:N}:7:spotify:",
            key,
            StringComparison.Ordinal);
        Assert.DoesNotContain("private mix", key, StringComparison.Ordinal);
        Assert.DoesNotContain("signed-cursor", key, StringComparison.Ordinal);
        Assert.NotEqual(key, otherUserKey);
        Assert.Equal(
            $"playlist:discovery:v3:*:{accountId:N}:*",
            CacheKeyBuilder.BuildProviderPlaylistDiscoveryAccountPattern(accountId));
        Assert.Equal(
            ApplicationCacheCategory.PlaylistDiscovery,
            ApplicationCachePolicyRegistry.Classify(key));
    }

    [Fact]
    public void PlaybackMissKeys_UseTheNegativeResultPolicy()
    {
        var metadataKey = CacheKeyBuilder.BuildPlaybackMetadataNegativeKey("jellyfin", "track-1");
        var routeKey = CacheKeyBuilder.BuildPlaybackRouteNegativeKey(
            Guid.CreateVersion7(),
            "spotiflac-ytmusic-spotiflac",
            "private-track-id",
            "Lossless");

        Assert.StartsWith("negative:playback:metadata:v1:jellyfin:", metadataKey);
        Assert.DoesNotContain("track-1", metadataKey, StringComparison.Ordinal);
        Assert.Equal(
            ApplicationCacheCategory.NegativeResult,
            ApplicationCachePolicyRegistry.Classify(metadataKey));
        Assert.StartsWith("negative:playback:route:v1:", routeKey);
        Assert.DoesNotContain("private-track-id", routeKey, StringComparison.Ordinal);
        Assert.DoesNotContain("spotiflac", routeKey, StringComparison.Ordinal);
        Assert.Equal(
            ApplicationCacheCategory.NegativeResult,
            ApplicationCachePolicyRegistry.Classify(routeKey));
    }

    [Fact]
    public void EveryBuiltKeyHasACategory()
    {
        const string id = "6b1d2c1e-0f58-4b8f-9f0e-0d5f8d1c2a3b";
        string[] keys =
        [
            CacheKeyBuilder.BuildMusicBrainzIsrcKey("USRC17607839"), CacheKeyBuilder.BuildMusicBrainzSearchKey("Title", "Artist", 10),
            CacheKeyBuilder.BuildMusicBrainzMbidKey(id), CacheKeyBuilder.BuildMusicBrainzResourceKey("musicbrainz", "release-group", id),
            CacheKeyBuilder.BuildMusicBrainzNegativeKey(CacheKeyBuilder.BuildMusicBrainzMbidKey(id)),
            CacheKeyBuilder.BuildOdesliTidalToSpotifyKey("1"), CacheKeyBuilder.BuildOdesliUrlToSpotifyKey("https://music.example.test/1"),
            CacheKeyBuilder.BuildOdesliTranslationKey("https://music.example.test/1", "spotify"),
            CacheKeyBuilder.BuildLyricsKey("Artist", "Title", "Album", 200), CacheKeyBuilder.BuildLyricsByIdKey(1),
            CacheKeyBuilder.BuildJellyfinItemTypeKey("1"), CacheKeyBuilder.BuildPublicUserPlaylistDiscoveryKey("spotify", "someone"),
            CacheKeyBuilder.BuildMatchChoicesKey(Guid.Parse(id), "spotify", "hash", "song", "All", "deezer,qobuz")
        ];
        Assert.All(keys, key => Assert.True(ApplicationCachePolicyRegistry.TryClassify(key, out _), key));
    }

    [Fact]
    public void UnknownNamespaces_HaveNoSemanticOwner()
    {
        Assert.False(ApplicationCachePolicyRegistry.TryClassify(
            "abandoned:key",
            out _));
        Assert.True(ApplicationCachePolicyRegistry.TryClassify(
            "odesli:translate:v2:fixture:spotify",
            out var category));
        Assert.Equal(ApplicationCacheCategory.ProviderResponse, category);
        Assert.True(ApplicationCachePolicyRegistry.TryClassify(
            "spotify:source-user:00000000-0000-0000-0000-000000000001:2",
            out var sourceUser));
        Assert.Equal(ApplicationCacheCategory.ProviderResponse, sourceUser);
        Assert.False(ApplicationCachePolicyRegistry.TryClassify(
            "lyrics:Artist:Title:Album:240",
            out _));
    }

    [Fact]
    public void MediaDescriptorKeys_ExposeOnlyStableOwnershipDimensions()
    {
        var userId = Guid.CreateVersion7();
        var accountId = Guid.CreateVersion7();
        var key = CacheKeyBuilder.BuildMediaAssetDescriptorKey(new(
            userId,
            accountId,
            "spotify",
            "playlist",
            "private-playlist-id",
            "signed-revision",
            96,
            96));

        Assert.StartsWith(
            $"media:descriptor:v5:{userId:N}:{accountId:N}:spotify:playlist:",
            key,
            StringComparison.Ordinal);
        Assert.DoesNotContain("private-playlist-id", key, StringComparison.Ordinal);
        Assert.DoesNotContain("signed-revision", key, StringComparison.Ordinal);
        Assert.Equal(
            $"media:descriptor:v5:*:{accountId:N}:*",
            CacheKeyBuilder.BuildMediaAssetDescriptorAccountPattern(accountId));
    }
}
