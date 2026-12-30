using allstarr.Providers.Contracts;
using allstarr.Core.Matching;
using allstarr.Core.Playlists.Sources;
using allstarr.Core.Storage;

namespace allstarr.Tests;

public sealed partial class TrackIdentityServiceTests
{
    [Fact]
    public async Task StoredArtwork_IsFoundForSongsWhoseIdIsTheHashOfTheSourceId()
    {
        // A collected playlist keeps the hash of the Spotify id, and its songs use that hash as their id.
        var hashed = CanonicalCatalogKeys.Hash("4uLU6hMCjMI75M1A2tKUQC");
        var payload = """{"ProviderTrackIdHash":"HASH","Title":"Iris","Artists":["The Goo Goo Dolls"],"ArtworkUrl":"https://images.example.test/iris.jpg"}"""
            .Replace("HASH", hashed, StringComparison.Ordinal);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.ExternalMetadataSnapshots.Add(new()
            {
                Id = Guid.CreateVersion7(),
                OwnerUserId = _userA,
                BackendInstanceId = "fixture",
                BackendPrincipalId = _userA.ToString("N"),
                Protocol = "jellyfin",
                ProviderId = "spotify",
                ResourceKind = "track",
                ExternalIdHash = hashed,
                SnapshotVersion = 1,
                ProviderRevision = "collected",
                PayloadJson = payload,
                PayloadSha256 = CanonicalCatalogKeys.Hash(payload),
                CorrelationId = "collected-playlist",
                RetrievedAt = _clock.UtcNow
            });
            await db.SaveChangesAsync();
        }

        Assert.Equal("https://images.example.test/iris.jpg",
            (await _service.GetStoredArtworkUriAsync(new("spotify", ProviderResourceKind.Track, hashed)))?.AbsoluteUri);
        Assert.Equal("https://images.example.test/iris.jpg",
            (await _service.GetStoredArtworkUriAsync(Track("spotify", "4uLU6hMCjMI75M1A2tKUQC")))?.AbsoluteUri);
        Assert.Null(await _service.GetStoredArtworkUriAsync(new("spotify", ProviderResourceKind.Track, hashed.ToUpperInvariant())));
    }

    [Fact]
    public async Task StoredArtwork_OfARecordingComesFromTheSourcesLinkedToIt()
    {
        var actor = Actor(_userA);
        var recording = await _service.RememberSourceAsync(Context(actor, "qobuz"), Track("qobuz", "77"), "ext-qobuz-song-77", ProviderIdentityScope.Catalog);
        var other = await _service.RememberSourceAsync(Context(actor, "deezer"), Track("deezer", "78"), "ext-deezer-song-78", ProviderIdentityScope.Catalog);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            // Another service can use the same number for another song.
            foreach (var (provider, kind, age) in new[] { ("deezer", "track", 0), ("qobuz", "track", 2), ("qobuz", "playback-metadata", 1), ("qobuz", "track-media", 0) })
            {
                var payload = $$"""{"Title":"Song","Artist":"Band","CoverArtUrl":"https://images.example.test/{{provider}}-{{kind}}.jpg"}""";
                db.ExternalMetadataSnapshots.Add(new()
                {
                    Id = Guid.CreateVersion7(),
                    OwnerUserId = _userA,
                    BackendInstanceId = "fixture",
                    BackendPrincipalId = _userA.ToString("N"),
                    Protocol = "jellyfin",
                    ProviderId = provider,
                    ResourceKind = kind,
                    ExternalIdHash = CanonicalCatalogKeys.Hash("77"),
                    SnapshotVersion = 1,
                    ProviderRevision = "collected",
                    PayloadJson = payload,
                    PayloadSha256 = CanonicalCatalogKeys.Hash(payload),
                    CorrelationId = "covers",
                    RetrievedAt = _clock.UtcNow.AddMinutes(-age)
                });
            }
            await db.SaveChangesAsync();
        }

        Assert.Equal("https://images.example.test/qobuz-playback-metadata.jpg",
            (await _service.GetStoredArtworkUriAsync(Track("allstarr", recording.ToString("D"))))?.AbsoluteUri);
        Assert.Null(await _service.GetStoredArtworkUriAsync(Track("allstarr", other.ToString("D"))));
        Assert.Null(await _service.GetStoredArtworkUriAsync(Track("allstarr", Guid.NewGuid().ToString("D"))));
    }

    // A synced playlist keeps its songs under a key that also covers the service and the catalog. When that key wasn't
    // tried, the covers of a whole playlist counted as missing and each song was read from its service again.
    [Fact]
    public async Task StoredArtwork_IsFoundForSongsASyncedPlaylistKeeps()
    {
        var track = Track("qobuz", "91");
        var recording = await _service.RememberSourceAsync(Context(Actor(_userA), "qobuz"), track, "ext-qobuz-song-91", ProviderIdentityScope.Catalog);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            const string payload = """{"Title":"Song","Artists":["Band"],"ArtworkUrl":"https://images.example.test/playlist.jpg"}""";
            db.ExternalMetadataSnapshots.Add(new()
            {
                Id = Guid.CreateVersion7(),
                OwnerUserId = _userA,
                BackendInstanceId = "fixture",
                BackendPrincipalId = _userA.ToString("N"),
                Protocol = "jellyfin",
                ProviderId = "qobuz",
                ResourceKind = "track",
                ExternalIdHash = ProviderPlaylistSnapshotCollector.HashResource(track),
                SnapshotVersion = 1,
                ProviderRevision = "collected",
                PayloadJson = payload,
                PayloadSha256 = CanonicalCatalogKeys.Hash(payload),
                CorrelationId = "covers",
                RetrievedAt = _clock.UtcNow
            });
            await db.SaveChangesAsync();
        }

        Assert.Equal("https://images.example.test/playlist.jpg", (await _service.GetStoredArtworkUriAsync(track))?.AbsoluteUri);
        Assert.Equal("https://images.example.test/playlist.jpg",
            (await _service.GetStoredArtworkUriAsync(Track("allstarr", recording.ToString("D"))))?.AbsoluteUri);
        Assert.Null(await _service.GetStoredArtworkUriAsync(Track("deezer", "91")));
    }

    [Theory]
    [InlineData("4uLU6hMCjMI75M1A2tKUQC", 1)]
    [InlineData("1234567890", 1)]
    [InlineData("c343adaad187f75ee7b91f9ffb8a22fbfcbb55c9cddde4b1314c3a0e822392cb", 2)]
    public void StoredKeys_TreatOnlyLowercaseSha256TextAsAlreadyHashed(string value, int count)
    {
        var keys = CanonicalCatalogKeys.StoredKeys(value);
        Assert.Equal(count, keys.Length);
        Assert.Equal(CanonicalCatalogKeys.Hash(value), keys[0]);
    }
}
