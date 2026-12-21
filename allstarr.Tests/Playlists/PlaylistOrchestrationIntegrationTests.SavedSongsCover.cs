using allstarr.Core.Capabilities;
using allstarr.Core.Playlists;
using allstarr.Core.Playlists.Targets;
using allstarr.Core.Storage;
using allstarr.Models.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Moq;
using SkiaSharp;

namespace allstarr.Tests;

public sealed partial class PlaylistOrchestrationIntegrationTests
{
    [Fact]
    public async Task ASavedSongsPlaylistGetsTheLikedSongsCoverOnceAndBackWhenItIsReplaced()
    {
        await SavedSongsLinkAsync(syncArtwork: true);
        var backend = new BackendPlaylistTargetTests.JellyfinFakeBackend("someone-else", "Road Trip", ["manual"])
        { UseArtworkHashTag = true };
        var service = JellyfinService(backend);
        _source.Snapshot = Snapshot("liked-1", Entry(0, "one", "source-1", "One")) with { ArtworkReferenceKey = null };

        var first = await service.RunAsync(Context(), new(_link, 9301));

        Assert.Equal(PlaylistSyncState.Succeeded, first.State);
        Assert.Equal(SavedSongsCover.Bytes, backend.ExistingArtwork);
        Assert.Equal("image/png", backend.UploadContentType);
        Assert.True(backend.Playlists["p2"].Artwork);
        Assert.False(backend.Playlists["someone-else"].Artwork);
        Assert.Equal(0, _source.ArtworkCalls);
        var tag = await PrimaryImageTagAsync(backend, "p2");
        Assert.NotNull(tag);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var marker = Assert.Single(await db.ExternalMetadataSnapshots
                .Where(item => item.ResourceKind == "playlist-saved-songs-cover").ToListAsync());
            Assert.Equal(SavedSongsCover.Version, marker.ProviderRevision);
            Assert.Contains(tag!, marker.PayloadJson, StringComparison.Ordinal);
            Assert.Contains(SavedSongsCover.Sha256, marker.PayloadJson, StringComparison.Ordinal);
        }

        backend.Requests.Clear();
        _source.Snapshot = Snapshot("liked-2", Entry(0, "two", "source-2", "Two"), Entry(1, "one", "source-1", "One")) with
        {
            ArtworkReferenceKey = null
        };
        var second = await service.RunAsync(Context(), new(_link, 9302));

        Assert.Equal(PlaylistSyncState.Succeeded, second.State);
        Assert.Contains("local-2", backend.Playlists["p2"].Members);
        Assert.DoesNotContain(backend.Requests, request => request.Path.EndsWith("/Images/Primary", StringComparison.Ordinal));
        Assert.Equal(tag, await PrimaryImageTagAsync(backend, "p2"));

        // Someone put another picture on the playlist; the next sync puts the cover back.
        backend.ExistingArtwork = [9, 9, 9];
        Assert.NotEqual(tag, await PrimaryImageTagAsync(backend, "p2"));
        await service.RunAsync(Context(), new(_link, 9303));

        Assert.Equal(SavedSongsCover.Bytes, backend.ExistingArtwork);
        Assert.Equal(tag, await PrimaryImageTagAsync(backend, "p2"));
        await using var verify = await _factory.CreateDbContextAsync();
        Assert.Single(await verify.ExternalMetadataSnapshots.Where(item => item.ResourceKind == "playlist-saved-songs-cover").ToListAsync());
    }

    [Fact]
    public async Task ASavedSongsPlaylistKeepsItsPictureWhenArtworkSyncIsOff()
    {
        await SavedSongsLinkAsync(syncArtwork: false);
        var backend = new BackendPlaylistTargetTests.JellyfinFakeBackend("someone-else", "Road Trip", [])
        { UseArtworkHashTag = true };
        _source.Snapshot = Snapshot("liked-off", Entry(0, "one", "source-1", "One")) with { ArtworkReferenceKey = null };

        var result = await JellyfinService(backend).RunAsync(Context(), new(_link, 9311));

        Assert.Equal(PlaylistSyncState.Succeeded, result.State);
        Assert.False(backend.ArtworkWritten);
        Assert.DoesNotContain(backend.Requests, request => request.Path.EndsWith("/Images/Primary", StringComparison.Ordinal));
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Empty(await db.ExternalMetadataSnapshots.Where(item => item.ResourceKind == "playlist-saved-songs-cover").ToListAsync());
    }

    [Fact]
    public async Task ASavedSongsPlaylistOnAServerWithoutCoversSyncsWithoutAnArtworkProblem()
    {
        await SavedSongsLinkAsync(syncArtwork: true);
        _target.CanWriteArtwork = false;
        _source.Snapshot = Snapshot("liked-subsonic", Entry(0, "one", "source-1", "One")) with { ArtworkReferenceKey = null };

        var result = await _service.RunAsync(Context(), new(_link, 9321));

        Assert.Equal(PlaylistSyncState.Succeeded, result.State);
        Assert.Null(_target.LastWrite!.Metadata.Artwork);
        Assert.Null(_target.ArtworkOnlyBytes);
    }

    [Fact]
    public async Task AnOrdinaryPlaylistStillTakesItsCoverFromTheSource()
    {
        var backend = new BackendPlaylistTargetTests.JellyfinFakeBackend("someone-else", "Road Trip", [])
        { UseArtworkHashTag = true };
        var service = JellyfinService(backend);
        _source.Artwork = ProviderOutcome<ProviderPlaylistArtwork>.Success(new([1, 2, 3], "image/jpeg"));
        _source.Snapshot = Snapshot("ordinary-1", Entry(0, "one", "source-1", "One"));

        await service.RunAsync(Context(), new(_link, 9331));
        await service.RunAsync(Context(), new(_link, 9332));

        Assert.Equal([1, 2, 3], backend.ExistingArtwork);
        Assert.Equal("image/jpeg", backend.UploadContentType);
        Assert.Equal(2, _source.ArtworkCalls);
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Empty(await db.ExternalMetadataSnapshots.Where(item => item.ResourceKind == "playlist-saved-songs-cover").ToListAsync());
    }

    [Fact]
    public void TheSavedSongsCoverIsTheDashboardsLikedSongsArt()
    {
        var png = SavedSongsCover.Bytes;
        Assert.Equal(png, SavedSongsCover.Bytes);
        Assert.Equal(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }, png[..8]);
        using var bitmap = SKBitmap.Decode(png);
        Assert.Equal(600, bitmap.Width);
        Assert.Equal(600, bitmap.Height);
        Assert.Equal(SKColors.White, bitmap.GetPixel(300, 300));
        AssertClose(SKColor.Parse("#4b1fe0"), bitmap.GetPixel(0, 0));
        AssertClose(SKColor.Parse("#b9e4d6"), bitmap.GetPixel(599, 599));
        // Outside the heart, a little in from the top-left corner, the gradient still shows.
        Assert.NotEqual(SKColors.White, bitmap.GetPixel(150, 150));

        static void AssertClose(SKColor expected, SKColor actual)
        {
            Assert.Equal(255, actual.Alpha);
            Assert.InRange(Math.Abs(expected.Red - actual.Red), 0, 4);
            Assert.InRange(Math.Abs(expected.Green - actual.Green), 0, 4);
            Assert.InRange(Math.Abs(expected.Blue - actual.Blue), 0, 4);
        }
    }

    // A link from the service's saved songs that makes its own playlist on the media server.
    private async Task SavedSongsLinkAsync(bool syncArtwork)
    {
        await using var db = await _factory.CreateDbContextAsync();
        var link = await db.PlaylistLinks.SingleAsync();
        link.SourcePlaylistId = SavedSongsCover.SourcePlaylistId;
        link.SourcePlaylistIdHash = Hash(SavedSongsCover.SourcePlaylistId);
        link.DestinationMode = PlaylistDestinationMode.New;
        link.SyncArtwork = syncArtwork;
        await db.SaveChangesAsync();
    }

    // The playlist's Primary image tag as apps read it from the media server.
    private static async Task<string?> PrimaryImageTagAsync(BackendPlaylistTargetTests.JellyfinFakeBackend backend, string playlistId)
    {
        var clients = new Mock<IHttpClientFactory>();
        clients.Setup(item => item.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(backend, false));
        var target = new JellyfinPlaylistTarget(clients.Object, Options.Create(new JellyfinSettings
        { Url = "https://jellyfin.test", ApiKey = "server-key" }));
        var read = await target.ReadAsync(new("backend", "principal"), playlistId, default);
        return read.Value!.ArtworkReference;
    }
}
