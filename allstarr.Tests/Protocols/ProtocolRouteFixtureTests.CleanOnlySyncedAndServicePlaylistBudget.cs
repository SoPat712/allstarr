using System.Collections.Immutable;
using System.Diagnostics;
using allstarr.Core.Capabilities;
using allstarr.Core.Identity;
using allstarr.Core.Matching;
using allstarr.Core.Playlists;
using allstarr.Core.Protocols;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using allstarr.Models.Search;
using Moq;

namespace allstarr.Tests;

// Synced playlists and service playlists look up the clean versions of their explicit songs together, within one time
// limit for the whole page, for a clean-only listener.
public sealed partial class ProtocolRouteFixtureTests
{
    [Theory]
    [InlineData("synced")]
    [InlineData("service")]
    public async Task CleanOnlySyncedAndServicePlaylistsFindManyCleanVersionsWithinOnePageBudget(string path)
    {
        var gateway = CounterpartGateway(async query =>
        {
            await Task.Delay(TimeSpan.FromSeconds(1));
            return CleanVersion(query);
        });
        var context = CleanOnlyBudgetContext();

        var watch = Stopwatch.StartNew();
        var rows = await ProjectCleanOnlyPlaylistAsync(path, context, gateway, new CleanCounterpartLookups(), 20);
        watch.Stop();

        // Every song keeps its place and gets its clean version, as when each was looked up in turn.
        Assert.Equal(21, rows.Count);
        for (var index = 0; index < 20; index++)
        {
            Assert.Equal($"ext-deezer-song-clean-{index}", rows[index].Id);
            Assert.Equal($"explicit-{index}", rows[index].OriginalItemId);
        }
        Assert.Equal("clean", rows[20].Id);
        Assert.True(watch.Elapsed < CleanOnlyProtocolContent.CounterpartPageBudget + TimeSpan.FromSeconds(2), $"The page took {watch.Elapsed}.");
        gateway.Verify(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), 20, 0, 0, null), Times.Exactly(20));
    }

    [Theory]
    [InlineData("synced")]
    [InlineData("service")]
    public async Task CleanOnlySyncedAndServicePlaylistsLeaveOutExplicitSongsWhoseCleanVersionDoesNotArriveInTime(string path)
    {
        var gateway = CounterpartGateway(_ => new TaskCompletionSource<SearchResult>().Task);

        var watch = Stopwatch.StartNew();
        var rows = await ProjectCleanOnlyPlaylistAsync(path, CleanOnlyBudgetContext(), gateway, new CleanCounterpartLookups(), 3);
        watch.Stop();

        Assert.Equal("clean", Assert.Single(rows).Id);
        Assert.True(watch.Elapsed < CleanOnlyProtocolContent.CounterpartPageBudget + TimeSpan.FromSeconds(2), $"The page took {watch.Elapsed}.");
    }

    [Theory]
    [InlineData("synced")]
    [InlineData("service")]
    public async Task CleanOnlySyncedAndServicePlaylistsShowLateCleanVersionsOnTheNextVisitWithoutSearchingAgain(string path)
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var answered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var count = 0;
        var gateway = CounterpartGateway(async query =>
        {
            await release.Task;
            var result = CleanVersion(query);
            if (Interlocked.Increment(ref count) == 3) answered.TrySetResult();
            return result;
        });
        var context = CleanOnlyBudgetContext();
        var lookups = new CleanCounterpartLookups();

        Assert.Equal("clean", Assert.Single(await ProjectCleanOnlyPlaylistAsync(path, context, gateway, lookups, 3)).Id);
        release.SetResult();
        await answered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var rows = await ProjectCleanOnlyPlaylistAsync(path, context, gateway, lookups, 3);

        Assert.Equal(new[] { "ext-deezer-song-clean-0", "ext-deezer-song-clean-1", "ext-deezer-song-clean-2", "clean" }, rows.Select(row => row.Id));
        gateway.Verify(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), 20, 0, 0, null), Times.Exactly(3));
    }

    private static ProtocolExecutionContext CleanOnlyBudgetContext()
    {
        var user = Guid.CreateVersion7();
        var policy = new EffectiveProviderPolicySnapshot(ImmutableDictionary<ProviderCapabilityKind, ImmutableArray<string>>.Empty,
            ImmutableHashSet<string>.Empty, "Lossless", 0.07)
        {
            UserId = user,
            Preferences = new("CleanOnly")
        };
        return new ProtocolExecutionContext(ProtocolKind.Jellyfin, "backend", "principal",
            new AllstarrPrincipal(user, "jellyfin", "backend", "principal", "User", false), "clean-only-budget",
            DateTimeOffset.UtcNow.AddMinutes(1), CancellationToken.None)
        {
            Policy = policy
        };
    }

    // A playlist of explicit songs followed by one clean song, as a synced playlist or as a service playlist.
    private static async Task<IReadOnlyList<CleanPlaylistRow>> ProjectCleanOnlyPlaylistAsync(string path,
        ProtocolExecutionContext context, Mock<IProtocolProviderGateway> gateway, CleanCounterpartLookups lookups, int explicitSongs)
    {
        var indexes = Enumerable.Range(0, explicitSongs).ToArray();
        if (path == "synced")
        {
            var clean = new VirtualPlaylistTrack(explicitSongs, "clean", "Clean", "Artist", "Album", null, 180_000, null,
                TrackMatchState.Accepted, "spotify", "clean", TrackRouteKind.External, "spotify", "clean")
            {
                PlaybackExplicitContentLyrics = 3
            };
            var tracks = indexes.Select(index => new VirtualPlaylistTrack(index, $"explicit-{index}", ExplicitTitle(index), "Artist", "Album",
                    null, 180_000, null, TrackMatchState.Accepted, "spotify", $"explicit-{index}", TrackRouteKind.External, "spotify",
                    $"explicit-{index}", SourceMetadata: new PlaylistSourceMetadata(IsExplicit: true)))
                .Append(clean)
                .ToArray();
            var playlist = new VirtualPlaylistReadModel("synced", Guid.NewGuid(), Guid.NewGuid(), "Synced", null, null, "spotify",
                "playlist", "revision", PlaylistLinkMode.Virtual, tracks);
            var projected = await CleanOnlyPlaylistProjection.ApplyAsync(playlist, context, gateway.Object, counterparts: lookups);
            return projected.Tracks.Select(track => new CleanPlaylistRow(track.BackendItemId, track.OriginalItemId)).ToArray();
        }
        var songs = indexes.Select(index => ServiceSong($"explicit-{index}", ExplicitTitle(index), 1))
            .Append(ServiceSong("clean", "Clean", 3))
            .ToList();
        var result = await ProtocolProviderGateway.ProjectCleanPlaylistAsync(context, songs, context.Policy, gateway.Object, lookups);
        return result.Select(song => new CleanPlaylistRow(song.Id, song.OriginalItemId)).ToArray();

        static Song ServiceSong(string id, string title, int rating) => new()
        {
            Id = id,
            Title = title,
            Artist = "Artist",
            Album = "Album",
            Duration = 180,
            ExternalProvider = "spotify",
            ExternalId = id,
            ExplicitContentLyrics = rating
        };
    }
}
