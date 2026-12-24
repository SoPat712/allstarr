using allstarr.Core.Caching;
using allstarr.Core.Identity;
using allstarr.Core.Playback;
using allstarr.Models.Domain;
using allstarr.Core.Operations;
using allstarr.Core.Protocols;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using System.Net;

namespace allstarr.Tests;

public sealed class ExternalPlaybackMetadataResolverTests
{
    [Fact]
    public async Task ResolvesAppleDownloadPlayerMetadata()
    {
        var service = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        service.Setup(item => item.GetPublicSongAsync("apple-download", "1573475841", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Song
            {
                Title = "Sunflower",
                Artist = "Post Malone, Swae Lee",
                Duration = 158,
                CoverArtUrlLarge = "https://artwork.example/sunflower.jpg"
            });
        var resolver = new ExternalPlaybackMetadataResolver(
            service.Object,
            new TestMemoryApplicationCache(),
            new StubHttpClientFactory(new HttpClient()),
            new SystemPlatformClock(),
            NullLogger<ExternalPlaybackMetadataResolver>.Instance);

        var result = await resolver.ResolveAsync("ext-apple-download-song-1573475841", CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal("Sunflower", result.Title);
        Assert.Equal(158, result.DurationSeconds);
        Assert.Equal("https://artwork.example/sunflower.jpg", result.CoverArtUrl);
        service.VerifyAll();
        service.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ResolvesOnlyBoundedImageArtwork()
    {
        var service = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        service.Setup(item => item.GetPublicSongAsync("deezer", "42", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Song { CoverArtUrl = "https://cdn.example/cover.png" });
        var resolver = new ExternalPlaybackMetadataResolver(
            service.Object,
            new TestMemoryApplicationCache(),
            new StubHttpClientFactory(new HttpClient(new StubHandler())),
            new SystemPlatformClock(),
            NullLogger<ExternalPlaybackMetadataResolver>.Instance);

        var result = await resolver.ResolveArtworkAsync(
            "ext-deezer-song-42", CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal("image/png", result.ContentType);
        Assert.Equal([1, 2, 3], result.Content);
        service.VerifyAll();
        service.VerifyNoOtherCalls();
    }

    [Theory]
    // Saved art first, then the song as the listener reads it, then its album; a service's mark is never a cover.
    [InlineData("https://cdn.example/saved.png", null, null, true)]
    [InlineData(null, "https://cdn.example/song.png", null, true)]
    [InlineData(null, "/api/admin/providers/deezer/cover", "https://cdn.example/album.png", true)]
    [InlineData(null, "/api/admin/providers/deezer/cover", "/api/admin/providers/deezer/cover", false)]
    [InlineData(null, null, null, false)]
    public async Task ACoverForAFileIsTheSongsRealOneOrNothing(string? saved, string? songCover, string? albumCover, bool found)
    {
        var context = new allstarr.Core.Protocols.ProtocolExecutionContext(allstarr.Core.Protocols.ProtocolKind.Jellyfin, "primary", "listener",
            null, "correlation", DateTimeOffset.UtcNow.AddMinutes(1), CancellationToken.None);
        var service = new Mock<IProtocolProviderGateway>();
        service.Setup(item => item.GetStoredSongArtworkAsync(context, "deezer", "42")).ReturnsAsync(saved);
        service.Setup(item => item.GetSongAsync(context, "deezer", "42"))
            .ReturnsAsync(new Song { CoverArtUrl = songCover, AlbumId = "ext-deezer-album-7", ExternalProvider = "deezer" });
        service.Setup(item => item.GetAlbumAsync(context, "deezer", "7")).ReturnsAsync(new Album { CoverArtUrl = albumCover });
        var resolver = new ExternalPlaybackMetadataResolver(
            service.Object,
            new TestMemoryApplicationCache(),
            new StubHttpClientFactory(new HttpClient(new StubHandler())),
            new SystemPlatformClock(),
            NullLogger<ExternalPlaybackMetadataResolver>.Instance);

        var result = await resolver.ResolveArtworkAsync("ext-deezer-song-42", context, CancellationToken.None);

        Assert.Equal(found, result != null);
        if (found) Assert.Equal([1, 2, 3], result!.Content);
        // The public read, which answers with the service's mark for apps to show, is never used for a file.
        service.Verify(item => item.GetPublicSongAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task MetadataMissesUseTheNegativeCache()
    {
        var service = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        service.Setup(item => item.GetPublicSongAsync("deezer", "404", It.IsAny<CancellationToken>()))
            .ReturnsAsync((Song?)null);
        var cache = new TestMemoryApplicationCache();
        var resolver = new ExternalPlaybackMetadataResolver(
            service.Object,
            cache,
            new StubHttpClientFactory(new HttpClient()),
            new SystemPlatformClock(),
            NullLogger<ExternalPlaybackMetadataResolver>.Instance);

        Assert.Null(await resolver.ResolveAsync("ext-deezer-song-404", CancellationToken.None));
        Assert.Null(await resolver.ResolveAsync("ext-deezer-song-404", CancellationToken.None));

        service.Verify(
            item => item.GetPublicSongAsync("deezer", "404", It.IsAny<CancellationToken>()),
            Times.Once);
        service.VerifyNoOtherCalls();
        Assert.Contains(
            CacheKeyBuilder.BuildPlaybackMetadataNegativeKey("deezer", "404"),
            cache.GetKeysByPattern("negative:*"));
    }

    [Fact]
    public async Task ConcurrentMetadataRequestsShareOneProviderFetch()
    {
        var release = new TaskCompletionSource<Song?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var service = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        service.Setup(item => item.GetPublicSongAsync("deezer", "42", It.IsAny<CancellationToken>()))
            .Returns(release.Task);
        var resolver = new ExternalPlaybackMetadataResolver(
            service.Object,
            new TestMemoryApplicationCache(),
            new StubHttpClientFactory(new HttpClient()),
            new SystemPlatformClock(),
            NullLogger<ExternalPlaybackMetadataResolver>.Instance);

        var first = resolver.ResolveAsync("ext-deezer-song-42", CancellationToken.None);
        var second = resolver.ResolveAsync("ext-deezer-song-42", CancellationToken.None);
        release.SetResult(new Song { Title = "Shared", Artist = "Artist" });

        var results = await Task.WhenAll(first, second);
        Assert.All(results, result => Assert.Equal("Shared", result!.Title));
        service.Verify(
            item => item.GetPublicSongAsync("deezer", "42", It.IsAny<CancellationToken>()),
            Times.Once);
        service.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task StaleMetadataReturnsWhileOneRefreshRuns()
    {
        var clock = new TestClock(
            new DateTimeOffset(2026, 7, 26, 12, 0, 0, TimeSpan.Zero));
        var refreshStarted = new TaskCompletionSource(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var refreshRelease = new TaskCompletionSource<Song?>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var metrics = new ApplicationCacheActivityMetrics();
        var calls = 0;
        var service = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        service.Setup(item => item.GetPublicSongAsync("deezer", "42", It.IsAny<CancellationToken>()))
            .Returns(() =>
            {
                if (Interlocked.Increment(ref calls) == 1)
                    return Task.FromResult<Song?>(new Song { Title = "Stale", Artist = "Artist" });
                refreshStarted.TrySetResult();
                return refreshRelease.Task;
            });
        var resolver = new ExternalPlaybackMetadataResolver(
            service.Object,
            new TestMemoryApplicationCache(),
            new StubHttpClientFactory(new HttpClient()),
            clock,
            NullLogger<ExternalPlaybackMetadataResolver>.Instance,
            metrics);
        Assert.Equal(
            "Stale",
            (await resolver.ResolveAsync("ext-deezer-song-42", CancellationToken.None))!.Title);
        clock.UtcNow = clock.UtcNow.AddMinutes(11);

        var stale = await resolver.ResolveAsync(
            "ext-deezer-song-42",
            CancellationToken.None);
        await refreshStarted.Task.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal("Stale", stale!.Title);
        Assert.Equal(2, calls);
        Assert.Equal(1, metrics.Snapshot().StaleServes);
        service.Verify(item => item.GetPublicSongAsync("deezer", "42", It.IsAny<CancellationToken>()), Times.Exactly(2));
        service.VerifyNoOtherCalls();
        refreshRelease.SetResult(new Song { Title = "Fresh", Artist = "Artist" });
    }

    [Fact]
    public async Task PublicLookupFailureCannotFallBackToAccountMetadataOrExposeProviderDetails()
    {
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        gateway.Setup(item => item.GetPublicSongAsync("fixture", "private-id", It.IsAny<CancellationToken>()))
            .ThrowsAsync(new UnauthorizedAccessException("fixture-secret provider payload"));
        var http = new Mock<IHttpClientFactory>(MockBehavior.Strict);
        var logger = new RecordingLogger();
        var resolver = new ExternalPlaybackMetadataResolver(
            gateway.Object,
            new TestMemoryApplicationCache(),
            http.Object,
            new SystemPlatformClock(),
            logger);

        Assert.Null(await resolver.ResolveAsync("ext-fixture-song-private-id", CancellationToken.None));
        Assert.Null(await resolver.ResolveAsync("ext-fixture-song-private-id", CancellationToken.None));
        Assert.Null(await resolver.ResolveArtworkAsync("ext-fixture-song-private-id", CancellationToken.None));

        gateway.Verify(item => item.GetPublicSongAsync("fixture", "private-id", It.IsAny<CancellationToken>()), Times.Exactly(2));
        gateway.VerifyNoOtherCalls();
        http.VerifyNoOtherCalls();
        Assert.Equal(
            ["Unable to resolve playback metadata.", "Unable to resolve public playback artwork."],
            logger.Messages);
        Assert.All(logger.Exceptions, Assert.Null);
    }

    [Fact]
    public async Task ASongOnlyTheListenersAccountReachesIsReadAndKeptForThatListener()
    {
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        gateway.Setup(item => item.GetPublicSongAsync("fixture", "42", It.IsAny<CancellationToken>())).ReturnsAsync((Song?)null);
        var one = Listener("one");
        var two = Listener("two");
        gateway.Setup(item => item.GetSongAsync(It.Is<ProtocolExecutionContext>(context => context.Principal == one.Principal), "fixture", "42"))
            .ReturnsAsync(new Song { Title = "Found", Artist = "Fixture", Duration = 186 });
        gateway.Setup(item => item.GetSongAsync(It.Is<ProtocolExecutionContext>(context => context.Principal == two.Principal), "fixture", "42"))
            .ThrowsAsync(new UnauthorizedAccessException("fixture-secret provider payload"));
        var logger = new RecordingLogger();
        var resolver = new ExternalPlaybackMetadataResolver(gateway.Object, new TestMemoryApplicationCache(),
            new Mock<IHttpClientFactory>(MockBehavior.Strict).Object, new SystemPlatformClock(), logger);

        for (var report = 0; report < 2; report++)
        {
            var heard = await resolver.ResolveAsync("ext-fixture-song-42", one, CancellationToken.None);
            Assert.Equal(("Found", "Fixture", 186), (heard?.Title, heard?.Artist, heard?.DurationSeconds));
            Assert.Null(await resolver.ResolveAsync("ext-fixture-song-42", two, CancellationToken.None));
            Assert.Null(await resolver.ResolveAsync("ext-fixture-song-42", CancellationToken.None));
        }

        // One read for each of them, however often the song's play is reported.
        gateway.Verify(item => item.GetPublicSongAsync("fixture", "42", It.IsAny<CancellationToken>()), Times.Once);
        gateway.Verify(item => item.GetSongAsync(It.IsAny<ProtocolExecutionContext>(), "fixture", "42"), Times.Exactly(2));
        Assert.All(logger.Messages, message => Assert.DoesNotContain("fixture-secret", message));
        Assert.All(logger.Exceptions, Assert.Null);

        static ProtocolExecutionContext Listener(string name) => new(ProtocolKind.Jellyfin, "primary", name,
            new AllstarrPrincipal(Guid.NewGuid(), "jellyfin", "primary", name, name, false), "correlation",
            DateTimeOffset.UtcNow.AddMinutes(1), CancellationToken.None);
    }

    private sealed class RecordingLogger : ILogger<ExternalPlaybackMetadataResolver>
    {
        public List<string> Messages { get; } = [];
        public List<Exception?> Exceptions { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Messages.Add(formatter(state, exception));
            Exceptions.Add(exception);
        }
    }

    private sealed class StubHttpClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class StubHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent([1, 2, 3])
                {
                    Headers = { ContentType = new("image/png") }
                }
            });
    }

    private sealed class TestClock(DateTimeOffset now) : IPlatformClock
    {
        public DateTimeOffset UtcNow { get; set; } = now;
    }
}
