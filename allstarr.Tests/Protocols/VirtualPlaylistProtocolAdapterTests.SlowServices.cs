using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using allstarr.Core.Caching;
using allstarr.Core.Matching;
using allstarr.Core.Operations;
using allstarr.Core.Playlists;
using allstarr.Core.Protocols;
using allstarr.Core.Protocols.Jellyfin;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using allstarr.Services.Jellyfin;
using Microsoft.AspNetCore.Mvc;
using Moq;

namespace allstarr.Tests;

public sealed partial class VirtualPlaylistProtocolAdapterTests
{
    [Fact]
    public async Task PlaylistPageDoesNotWaitForAServiceThatHangs()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        var factory = new TestDbContextFactory(database.Options);
        // More songs of the service that hangs than are asked for at once, all before the songs of the other one.
        var model = Model() with
        {
            Tracks = [.. Enumerable.Range(0, 20).Select(index => ServiceTrack(index, "qobuz")),
                .. Enumerable.Range(20, 5).Select(index => ServiceTrack(index, "deezer"))]
        };
        var service = new Mock<IPlaylistVirtualizationService>();
        service.Setup(item => item.ReadAsync(It.IsAny<ProtocolExecutionContext>(), ProtocolId, It.IsAny<CancellationToken>())).ReturnsAsync(model);
        var answers = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = new ConcurrentDictionary<string, int>();
        var gateway = new Mock<IProtocolProviderGateway>();
        gateway.Setup(item => item.GetSongAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<string>()))
            .Returns(async (ProtocolExecutionContext execution, string provider, string id) =>
            {
                asked.AddOrUpdate(provider + id, 1, (_, count) => count + 1);
                if (provider == "qobuz") await answers.Task.WaitAsync(execution.CancellationToken);
                return ServiceSong(provider, id);
            });
        using var cache = new MemoryApplicationCache(new SystemPlatformClock());
        var adapter = new JellyfinVirtualPlaylistProtocolAdapter(service.Object, new StubMutationResolver(null),
            responseBuilder: new JellyfinResponseBuilder(), providerGateway: gateway.Object, readContexts: factory, readCache: cache)
        { SongDetailsWait = TimeSpan.FromSeconds(1.5) };
        var user = FeedReadsTests.User("principal");
        user.BackendInstanceId = "backend";
        await using (var seed = factory.CreateDbContext())
        {
            seed.Users.Add(user);
            await seed.SaveChangesAsync();
        }
        using var leaving = new CancellationTokenSource();
        var context = FeedReadsTests.Context(user);

        var watch = Stopwatch.StartNew();
        var first = await ReadRowsAsync();
        Assert.InRange(watch.Elapsed, TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(20));

        // Every song is listed in its place; those of the hanging service with what the playlist knows about them.
        Assert.Equal(Enumerable.Range(0, 25).Select(index => ServiceTrack(index, index < 20 ? "qobuz" : "deezer").BackendItemId),
            first.Select(row => row.Id));
        Assert.All(first.Take(20), row => Assert.Equal(("Listed album [A]", null), (row.Album, row.AlbumId)));
        Assert.All(first.Skip(20), row => Assert.Equal(("Full album [A]", "ext-deezer-album-1"), (row.Album, row.AlbumId)));

        // The lookups go on without the page, and the next visit has their answers.
        answers.SetResult();
        await WaitUntilAsync(() => asked.Count == 25);
        var second = await ReadRowsAsync();
        Assert.All(second.Take(20), row => Assert.Equal(("Full album [A]", "ext-qobuz-album-1"), (row.Album, row.AlbumId)));
        // The other service's songs were kept after the first visit, so nobody asked for them again.
        Assert.All(asked.Where(pair => pair.Key.StartsWith("deezer", StringComparison.Ordinal)), pair => Assert.Equal(1, pair.Value));

        async Task<(string? Id, string? Album, string? AlbumId)[]> ReadRowsAsync()
        {
            var result = Assert.IsType<JsonResult>(await adapter.ReadItemsAsync(context, ProtocolId, null, FullQuery(), leaving.Token));
            using var json = JsonDocument.Parse(JsonSerializer.Serialize(result.Value));
            return [.. json.RootElement.GetProperty("Items").EnumerateArray().Select(row => (row.GetProperty("Id").GetString(),
                row.GetProperty("Album").GetString(), row.TryGetProperty("AlbumId", out var album) ? album.GetString() : null))];
        }
    }

    [Fact]
    public async Task PlaylistPageShowsSongsWhoseDetailsFail()
    {
        var model = Model() with { Tracks = [ServiceTrack(0, "qobuz"), ServiceTrack(1, "deezer")] };
        var gateway = new Mock<IProtocolProviderGateway>();
        gateway.Setup(item => item.GetSongAsync(It.IsAny<ProtocolExecutionContext>(), "qobuz", It.IsAny<string>()))
            .ThrowsAsync(new TaskCanceledException("The service took too long."));
        gateway.Setup(item => item.GetSongAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", It.IsAny<string>()))
            .ReturnsAsync((ProtocolExecutionContext _, string provider, string id) => ServiceSong(provider, id));
        var adapter = new JellyfinVirtualPlaylistProtocolAdapter(new StubVirtualizationService(model), new StubMutationResolver(null),
            responseBuilder: new JellyfinResponseBuilder(), providerGateway: gateway.Object);

        var result = Assert.IsType<JsonResult>(await adapter.ReadItemsAsync(
            Context(ProtocolKind.Jellyfin), ProtocolId, null, FullQuery(), CancellationToken.None));

        using var json = JsonDocument.Parse(JsonSerializer.Serialize(result.Value));
        Assert.Equal(["Listed album [A]", "Full album [A]"],
            json.RootElement.GetProperty("Items").EnumerateArray().Select(row => row.GetProperty("Album").GetString()));
    }

    private static VirtualPlaylistTrack ServiceTrack(int index, string provider) =>
        new(index, $"ext-{provider}-song-{index}", "Song " + index, "Artist", "Listed album", null, 180_000, null, TrackMatchState.Accepted,
            RouteKind: TrackRouteKind.External, RouteProviderId: provider, RouteExternalId: index.ToString(System.Globalization.CultureInfo.InvariantCulture));

    private static Song ServiceSong(string provider, string id) => new()
    {
        Id = $"ext-{provider}-song-{id}",
        Title = "Song " + id,
        Artist = "Artist",
        Album = "Full album",
        AlbumId = $"ext-{provider}-album-1",
        ExternalProvider = provider,
        ExternalId = id,
        Duration = 180
    };

    private static async Task WaitUntilAsync(Func<bool> ready)
    {
        for (var tries = 0; !ready() && tries < 400; tries++) await Task.Delay(25);
        Assert.True(ready());
    }
}
