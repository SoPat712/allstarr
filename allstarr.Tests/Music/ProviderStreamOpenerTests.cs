using System.Net;
using System.Buffers.Binary;
using System.Net.Http.Headers;
using allstarr.Models.Domain;
using allstarr.Providers.Contracts;
using allstarr.Core.Music;
using allstarr.Core.Protocols;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Microsoft.Extensions.Configuration;

namespace allstarr.Tests;

public sealed partial class ProviderStreamOpenerTests
{
    private readonly ProtocolExecutionContext _context = new(
        ProtocolKind.Jellyfin, "backend", "principal", null, "stream-test",
        DateTimeOffset.UtcNow.AddMinutes(1), CancellationToken.None);

    [Fact]
    public async Task MissingRouteReportsThatNoSourceIsAvailable()
    {
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        gateway.Setup(item => item.OpenStreamAsync(_context, "deezer", "42", ProviderAudioQuality.Lossless, null, false))
            .ReturnsAsync((ProtocolProviderStream?)null);

        var http = new DefaultHttpContext();
        var result = await new ProviderStreamOpener(gateway.Object, new ProtocolStreamingResponseAdapter())
            .OpenAsync(http, _context, "deezer", "42", ProviderAudioQuality.Lossless);

        var unavailable = Assert.IsType<ObjectResult>(result);
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, unavailable.StatusCode);
        Assert.Equal("30", http.Response.Headers.RetryAfter.ToString());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task PlaybackOpenDistinguishesProviderFailuresFromClientCancellation(bool throws, bool clientAbort)
    {
        var principal = new allstarr.Core.Identity.AllstarrPrincipal(Guid.NewGuid(), "jellyfin", "backend", "principal", "Listener", false);
        var context = new ProtocolExecutionContext(ProtocolKind.Jellyfin, "backend", "principal", principal,
            "failed-stream", DateTimeOffset.UtcNow.AddMinutes(1), default, new("client", "device"));
        using var activity = new allstarr.Core.Playback.PlaybackDeliveryActivityStore();
        using var cancellation = new CancellationTokenSource();
        if (clientAbort) cancellation.Cancel();
        var http = new DefaultHttpContext { RequestAborted = cancellation.Token };
        var gateway = new Mock<IProtocolProviderGateway>();
        if (throws)
        {
            Exception failure = clientAbort ? new OperationCanceledException(cancellation.Token) : new HttpRequestException("Source unavailable");
            gateway.Setup(value => value.OpenStreamAsync(context, "deezer", "42", ProviderAudioQuality.Any, null, false))
                .ThrowsAsync(failure);
        }
        var opener = new ProviderStreamOpener(gateway.Object, new ProtocolStreamingResponseAdapter(), activity: activity);
        if (clientAbort) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => opener.OpenAsync(http, context, "deezer", "42", ProviderAudioQuality.Any));
        else if (throws) await Assert.ThrowsAsync<HttpRequestException>(() => opener.OpenAsync(http, context, "deezer", "42", ProviderAudioQuality.Any));
        else await opener.OpenAsync(http, context, "deezer", "42", ProviderAudioQuality.Any);
        Assert.Equal(!clientAbort, activity.WasInterrupted(context, "device", "ext-deezer-song-42", DateTimeOffset.UtcNow));
    }

    [Fact]
    public async Task UpstreamFailureKeepsItsStatusAndForwardsRangeAndHead()
    {
        var upstream = new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable);
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        gateway.Setup(item => item.OpenStreamAsync(_context, "deezer", "42", ProviderAudioQuality.Any, "bytes=10-", true))
            .ReturnsAsync(new ProtocolProviderStream(upstream, Lease(), "deezer"));
        var http = new DefaultHttpContext();
        http.Request.Method = HttpMethods.Head;
        http.Request.Headers.Range = "bytes=10-";

        var result = await new ProviderStreamOpener(gateway.Object, new ProtocolStreamingResponseAdapter())
            .OpenAsync(http, _context, "deezer", "42", ProviderAudioQuality.Any);

        Assert.Equal(StatusCodes.Status416RangeNotSatisfiable, Assert.IsType<StatusCodeResult>(result).StatusCode);
        gateway.VerifyAll();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SequentialFlacFillsDurationAndRemovesLegacyTagBeforeDelivery(bool legacyTag)
    {
        var bytes = Flac();
        if (legacyTag) bytes = ((byte[])[73, 68, 51, 4, 0, 0, 0, 0, 0, 0]).Concat(bytes).ToArray();
        using var upstream = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new MemoryStream(bytes)) };
        upstream.Content.Headers.ContentType = new MediaTypeHeaderValue("audio/flac");
        upstream.Content.Headers.ContentLength = bytes.Length;
        upstream.Headers.Add("X-Allstarr-Duration-Seconds", "2.5");
        var gateway = Gateway(upstream, false);
        var http = new DefaultHttpContext();
        http.Request.Headers.Range = "bytes=100-";
        gateway.Setup(item => item.OpenStreamAsync(_context, "deezer", "42", ProviderAudioQuality.Any, "bytes=100-", false))
            .ReturnsAsync(new ProtocolProviderStream(upstream, SequentialLease(), "deezer", "42"));

        var result = await new ProviderStreamOpener(gateway.Object, new ProtocolStreamingResponseAdapter())
            .OpenAsync(http, _context, "deezer", "42", ProviderAudioQuality.Any);
        var file = Assert.IsType<FileStreamResult>(result);
        using var output = new MemoryStream();
        await file.FileStream.CopyToAsync(output);
        var delivered = output.ToArray();

        Assert.Equal(120000UL, BinaryPrimitives.ReadUInt64BigEndian(delivered.AsSpan(18, 8)) & ((1UL << 36) - 1));
        Assert.Equal(Flac()[26..], delivered[26..]);
        Assert.Null(http.Response.ContentLength);
        Assert.Equal(200, http.Response.StatusCode);
        Assert.Equal(0, http.Response.Headers.AcceptRanges.Count);
        Assert.Equal(0, http.Response.Headers.ContentRange.Count);
        Assert.False(file.EnableRangeProcessing);
        gateway.Verify(item => item.GetSongAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task MissingProbeUsesSongMetadataOnceAndReplaysEveryByte()
    {
        using var upstream = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Flac()) };
        var gateway = Gateway(upstream, false);
        gateway.Setup(item => item.GetSongAsync(_context, "deezer", "42"))
            .ReturnsAsync(new Song { Duration = 3 });
        var result = await new ProviderStreamOpener(gateway.Object, new ProtocolStreamingResponseAdapter())
            .OpenAsync(new DefaultHttpContext(), _context, "deezer", "42", ProviderAudioQuality.Any);
        using var output = new MemoryStream();
        await Assert.IsType<FileStreamResult>(result).FileStream.CopyToAsync(output);
        var delivered = output.ToArray();
        Assert.Equal(144000UL, BinaryPrimitives.ReadUInt64BigEndian(delivered.AsSpan(18, 8)) & ((1UL << 36) - 1));
        Assert.Equal(Flac()[26..], delivered[26..]);
        gateway.Verify(item => item.GetSongAsync(_context, "deezer", "42"), Times.Once);
    }

    [Theory]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("-1")]
    public async Task InvalidDurationAndFailedMetadataKeepSequentialBytes(string duration)
    {
        using var upstream = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Flac()) };
        upstream.Headers.Add("X-Allstarr-Duration-Seconds", duration);
        var gateway = Gateway(upstream, false);
        gateway.Setup(item => item.GetSongAsync(_context, "deezer", "42")).ThrowsAsync(new HttpRequestException());
        var result = await new ProviderStreamOpener(gateway.Object, new ProtocolStreamingResponseAdapter())
            .OpenAsync(new DefaultHttpContext(), _context, "deezer", "42", ProviderAudioQuality.Any);
        using var output = new MemoryStream();
        await Assert.IsType<FileStreamResult>(result).FileStream.CopyToAsync(output);
        Assert.Equal(Flac(), output.ToArray());
    }

    [Fact]
    public async Task TrueRangeTransportKeepsEncodedBytesAndDoesNotFetchMetadata()
    {
        using var upstream = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Flac()) };
        upstream.Headers.Add("X-Allstarr-Duration-Seconds", "2.5");
        var gateway = Gateway(upstream, true);
        var result = await new ProviderStreamOpener(gateway.Object, new ProtocolStreamingResponseAdapter())
            .OpenAsync(new DefaultHttpContext(), _context, "deezer", "42", ProviderAudioQuality.Any);
        using var output = new MemoryStream();
        await Assert.IsType<FileStreamResult>(result).FileStream.CopyToAsync(output);
        Assert.Equal(Flac(), output.ToArray());
        gateway.VerifyAll();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SongStillBeingMadeGetsItsLengthEvenWhenItsSourceWillServeRanges(bool download)
    {
        using var source = new ProgressiveAudioTail(Flac(), false);
        source.Completion.SetResult();
        using var upstream = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(source) };
        upstream.Headers.Add("X-Allstarr-Duration-Seconds", "2.5");
        var context = _context with { IsOriginalDownload = download };
        var gateway = new Mock<IProtocolProviderGateway>();
        gateway.Setup(item => item.OpenStreamAsync(context, "deezer", "42", ProviderAudioQuality.Any, null, false))
            .ReturnsAsync(new ProtocolProviderStream(upstream, Lease(), "deezer", "42"));

        var result = await new ProviderStreamOpener(gateway.Object, new ProtocolStreamingResponseAdapter())
            .OpenAsync(new DefaultHttpContext(), context, "deezer", "42", ProviderAudioQuality.Any);
        using var output = new MemoryStream();
        await Assert.IsType<FileStreamResult>(result).FileStream.CopyToAsync(output);
        var delivered = output.ToArray();

        Assert.Equal(120000UL, BinaryPrimitives.ReadUInt64BigEndian(delivered.AsSpan(18, 8)) & ((1UL << 36) - 1));
        Assert.Equal(Flac()[26..], delivered[26..]);
    }

    [Fact]
    public void MappingRetainsSubsecondDurationWithoutChangingSongWireShape()
    {
        var duration = TimeSpan.FromSeconds(2.56789);
        var song = ProtocolProviderGateway.Map(new ProviderTrackMetadata(new("deezer", ProviderResourceKind.Track, "42"),
            "Fixture", [new ProviderArtistCredit("Artist")], duration: duration));
        Assert.Equal(duration, song.PreciseDuration);
        Assert.Equal(2, song.Duration);
        Assert.DoesNotContain("PreciseDuration", System.Text.Json.JsonSerializer.Serialize(song), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task DelayedAudio_StartsHeadersBeforeReadingAndPatchesLazilyFromCatalog(bool cacheEnabled) =>
        VerifyBodyStartAsync(cacheEnabled, truncated: false);

    [Fact]
    public Task TruncatedDeclaredFlacCannotBePublishedAfterLazyNormalization() =>
        VerifyBodyStartAsync(cacheEnabled: true, truncated: true);

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task AppleProgressiveAudioWithoutLength_PublishesOnlyAfterSuccessfulCompletion(bool cacheEnabled, bool abort)
    {
        var root = Path.Combine(Path.GetTempPath(), "allstarr-tests", Guid.NewGuid().ToString("N"));
        var protocol = new ProtocolExecutionContext(ProtocolKind.Jellyfin, "backend", "principal",
            new allstarr.Core.Identity.AllstarrPrincipal(Guid.NewGuid(), "jellyfin", "backend", "principal", "Listener", false),
            "progressive-stream", DateTimeOffset.UtcNow.AddMinutes(1), CancellationToken.None,
            new ProtocolClientDescriptor("client", "device"));
        string? registeredPath = null;
        var library = new Mock<allstarr.Services.Local.ILocalLibraryService>(MockBehavior.Strict);
        library.Setup(item => item.GetLocalPathForExternalSongAsync(
                It.IsAny<allstarr.Core.Downloads.DownloadedSongMappingScope>(), "apple-musickit", "101"))
            .ReturnsAsync(() => registeredPath);
        library.Setup(item => item.RegisterDownloadedSongAsync(
                It.IsAny<allstarr.Core.Downloads.DownloadedSongMappingScope>(), It.IsAny<Song>(), It.IsAny<string>()))
            .Callback<allstarr.Core.Downloads.DownloadedSongMappingScope, Song, string>((_, _, path) => registeredPath = path)
            .Returns(Task.CompletedTask);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["Library:DownloadPath"] = root }).Build();
        var cache = cacheEnabled ? new allstarr.Core.Playback.ManagedTrackCacheService(configuration,
            Microsoft.Extensions.Options.Options.Create(new allstarr.Models.Settings.SubsonicSettings
            { StorageMode = allstarr.Models.Settings.StorageMode.Cache }), library.Object,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<allstarr.Core.Playback.ManagedTrackCacheService>.Instance,
            audioVerifier: FixtureAudioVerifier.Instance) : null;
        using var source = new ProgressiveAudioTail(Flac(), abort);
        using var upstream = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(source) };
        upstream.Content.Headers.ContentType = new("audio/flac");
        upstream.Headers.TransferEncodingChunked = true;
        upstream.Headers.Add("X-Allstarr-Duration-Seconds", "2.5");
        var routed = new ProtocolProviderStream(upstream, SequentialLease(), "apple-musickit", "101");
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        gateway.Setup(item => item.OpenStreamAsync(protocol, "apple-musickit", "101", ProviderAudioQuality.Any, null, false))
            .ReturnsAsync(routed);
        gateway.Setup(item => item.GetSongAsync(protocol, "apple-musickit", "101"))
            .ReturnsAsync(new Song { Title = "Fixture", Duration = 3 });
        using var activity = new allstarr.Core.Playback.PlaybackDeliveryActivityStore();
        activity.StreamOpened(protocol, "ext-apple-musickit-song-101", ProviderAudioQuality.Any, routed);
        var http = new DefaultHttpContext();
        try
        {
            var result = await new ProviderStreamOpener(gateway.Object, new ProtocolStreamingResponseAdapter(), cache, activity)
                .OpenAsync(http, protocol, "apple-musickit", "101", ProviderAudioQuality.Any);
            Assert.Null(http.Response.ContentLength);
            var file = Assert.IsType<FileStreamResult>(result);
            await using var reader = file.FileStream;
            using var output = new MemoryStream();
            var first = new byte[Flac().Length];
            var read = await reader.ReadAsync(first).AsTask().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.True(read > 0);
            Assert.Equal("fLaC"u8.ToArray(), first[..4]);
            output.Write(first, 0, read);
            Assert.Null(registeredPath);
            source.Completion.TrySetResult();

            if (abort)
            {
                await Assert.ThrowsAnyAsync<IOException>(() => reader.CopyToAsync(output).WaitAsync(TimeSpan.FromSeconds(10)));
                Assert.True(activity.WasInterrupted(protocol, "device", "ext-apple-musickit-song-101", DateTimeOffset.UtcNow));
                Assert.Null(registeredPath);
                if (cache != null)
                {
                    await cache.DisposeAsync();
                    Assert.Empty(Directory.GetFiles(root, "*", SearchOption.AllDirectories));
                }
            }
            else
            {
                await reader.CopyToAsync(output).WaitAsync(TimeSpan.FromSeconds(10));
                var delivered = output.ToArray();
                Assert.Equal(Flac().Length, delivered.Length);
                Assert.Equal(Flac()[26..], delivered[26..]);
                Assert.Equal(120000UL, BinaryPrimitives.ReadUInt64BigEndian(delivered.AsSpan(18, 8)) & ((1UL << 36) - 1));
                Assert.False(activity.WasInterrupted(protocol, "device", "ext-apple-musickit-song-101", DateTimeOffset.UtcNow));
                if (cache != null)
                {
                    Assert.NotNull(registeredPath);
                    Assert.Equal(delivered, await File.ReadAllBytesAsync(registeredPath));
                }
            }
        }
        finally
        {
            source.Completion.TrySetResult();
            upstream.Dispose();
            if (cache != null) await cache.DisposeAsync();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    private async Task VerifyBodyStartAsync(bool cacheEnabled, bool truncated)
    {
        var root = Path.Combine(Path.GetTempPath(), "allstarr-tests", Guid.NewGuid().ToString("N"));
        var protocol = new ProtocolExecutionContext(ProtocolKind.Jellyfin, "backend", "principal",
            new allstarr.Core.Identity.AllstarrPrincipal(Guid.NewGuid(), "jellyfin", "backend", "principal", "Listener", false),
            "delayed-stream", DateTimeOffset.UtcNow.AddMinutes(1), CancellationToken.None,
            new ProtocolClientDescriptor("client", "device"));
        string? registeredPath = null;
        var library = new Mock<allstarr.Services.Local.ILocalLibraryService>(MockBehavior.Strict);
        library.Setup(item => item.GetLocalPathForExternalSongAsync(
                It.IsAny<allstarr.Core.Downloads.DownloadedSongMappingScope>(), "deezer", "42"))
            .ReturnsAsync(() => registeredPath);
        library.Setup(item => item.RegisterDownloadedSongAsync(
                It.IsAny<allstarr.Core.Downloads.DownloadedSongMappingScope>(), It.IsAny<Song>(), It.IsAny<string>()))
            .Callback<allstarr.Core.Downloads.DownloadedSongMappingScope, Song, string>((_, _, path) => registeredPath = path)
            .Returns(Task.CompletedTask);
        var configuration = new Microsoft.Extensions.Configuration.ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Library:DownloadPath"] = root }).Build();
        var cache = cacheEnabled ? new allstarr.Core.Playback.ManagedTrackCacheService(configuration,
            Microsoft.Extensions.Options.Options.Create(new allstarr.Models.Settings.SubsonicSettings
            { StorageMode = allstarr.Models.Settings.StorageMode.Cache }), library.Object,
            Microsoft.Extensions.Logging.Abstractions.NullLogger<allstarr.Core.Playback.ManagedTrackCacheService>.Instance,
            audioVerifier: FixtureAudioVerifier.Instance) : null;
        using var canceled = new CancellationTokenSource();
        var source = new DelayedAudio(Flac());
        using var upstream = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(source) };
        upstream.Content.Headers.ContentType = new("audio/flac");
        if (truncated) upstream.Content.Headers.ContentLength = Flac().Length + 1;
        using var activity = new allstarr.Core.Playback.PlaybackDeliveryActivityStore();
        var routed = new ProtocolProviderStream(upstream, SequentialLease(), "deezer", "42");
        activity.StreamOpened(protocol, "ext-deezer-song-42", ProviderAudioQuality.Any, routed);
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        gateway.Setup(item => item.OpenStreamAsync(protocol, "deezer", "42", ProviderAudioQuality.Any, null, false))
            .ReturnsAsync(routed);
        gateway.Setup(item => item.GetSongAsync(protocol, "deezer", "42"))
            .ReturnsAsync(new Song { PreciseDuration = TimeSpan.FromSeconds(2.5) });
        var http = new DefaultHttpContext();
        http.RequestAborted = canceled.Token;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        source.HeadersStarted = started.Task;
        using var body = new MemoryStream();
        http.Features.Set<Microsoft.AspNetCore.Http.Features.IHttpResponseBodyFeature>(new StartedBody(body, started));
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        Microsoft.Extensions.DependencyInjection.LoggingServiceCollectionExtensions.AddLogging(services);
        Microsoft.Extensions.DependencyInjection.MvcServiceCollectionExtensions.AddControllers(services);
        await using var provider = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(services);
        http.RequestServices = provider;
        try
        {
            var result = await new ProviderStreamOpener(gateway.Object, new ProtocolStreamingResponseAdapter(), cache, activity)
                .OpenAsync(http, protocol, "deezer", "42", ProviderAudioQuality.Any).WaitAsync(TimeSpan.FromSeconds(30));
            Assert.Equal(cacheEnabled ? "sequential-cache" : "sequential",
                activity.StreamFor(protocol, "ext-deezer-song-42", ProviderAudioQuality.Any)!.SeekRung);
            Assert.False(source.ReadStarted);
            var execution = result.ExecuteResultAsync(new ActionContext(http, new Microsoft.AspNetCore.Routing.RouteData(),
                new Microsoft.AspNetCore.Mvc.Abstractions.ActionDescriptor()));
            await started.Task.WaitAsync(TimeSpan.FromSeconds(30));
            await source.Started.Task.WaitAsync(TimeSpan.FromSeconds(30));
            Assert.True(started.Task.IsCompletedSuccessfully);
            Assert.False(execution.IsCompleted);
            source.Release.TrySetResult();
            if (truncated)
            {
                await Assert.ThrowsAsync<IOException>(() => execution.WaitAsync(TimeSpan.FromSeconds(30)));
                Assert.Null(registeredPath);
                await cache!.DisposeAsync();
                Assert.Empty(Directory.GetFiles(root, "*", SearchOption.AllDirectories));
                return;
            }
            await execution.WaitAsync(TimeSpan.FromSeconds(30));
            var delivered = body.ToArray();
            Assert.Equal(120000UL, BinaryPrimitives.ReadUInt64BigEndian(delivered.AsSpan(18, 8)) & ((1UL << 36) - 1));
            Assert.Equal(Flac()[26..], delivered[26..]);
            Assert.Equal("flac-duration", activity.StreamFor(protocol, "ext-deezer-song-42", ProviderAudioQuality.Any)!.SeekRung);
            gateway.Verify(item => item.GetSongAsync(protocol, "deezer", "42"), Times.Once);
            if (cacheEnabled)
            {
                Assert.NotNull(registeredPath);
                Assert.Equal(delivered, await File.ReadAllBytesAsync(registeredPath));
            }
        }
        finally
        {
            canceled.Cancel();
            source.Release.TrySetResult();
            upstream.Dispose();
            if (cache != null) await cache.DisposeAsync();
            if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task CancelingBody_StopsWaitingForUnavailableDurationMetadata()
    {
        using var canceled = new CancellationTokenSource();
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var metadata = new TaskCompletionSource<Song?>(TaskCreationOptions.RunContinuationsAsynchronously);
        using var upstream = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(Flac()) };
        var gateway = Gateway(upstream, false);
        gateway.Setup(item => item.GetSongAsync(_context, "deezer", "42"))
            .Callback(() => requested.TrySetResult()).Returns(metadata.Task);
        var result = await new ProviderStreamOpener(gateway.Object, new ProtocolStreamingResponseAdapter())
            .OpenAsync(new DefaultHttpContext(), _context, "deezer", "42", ProviderAudioQuality.Any);
        var reading = Assert.IsType<FileStreamResult>(result).FileStream.ReadAsync(new byte[50], canceled.Token).AsTask();
        try
        {
            await requested.Task.WaitAsync(TimeSpan.FromSeconds(30));
            canceled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reading.WaitAsync(TimeSpan.FromSeconds(30)));
        }
        finally
        {
            metadata.TrySetResult(null);
            try { await reading; } catch (OperationCanceledException) { }
        }
    }

    private sealed class DelayedAudio(byte[] bytes) : MemoryStream(bytes)
    {
        public bool ReadStarted;
        public Task HeadersStarted { get; set; } = Task.CompletedTask;
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override bool CanSeek => false;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!ReadStarted)
            {
                Assert.True(HeadersStarted.IsCompletedSuccessfully);
                ReadStarted = true;
                Started.TrySetResult();
                await Release.Task.WaitAsync(cancellationToken);
            }
            return await base.ReadAsync(buffer, cancellationToken);
        }
    }

    private sealed class ProgressiveAudioTail(byte[] bytes, bool abort) : MemoryStream(bytes)
    {
        public readonly TaskCompletionSource Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override bool CanSeek => false;
        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (Position == Length)
            {
                await Completion.Task.WaitAsync(cancellationToken);
                if (abort) throw new HttpIOException(HttpRequestError.ResponseEnded, "The audio transport ended unexpectedly.");
            }
            return await base.ReadAsync(buffer, cancellationToken);
        }
    }

    private sealed class StartedBody(Stream stream, TaskCompletionSource started) : Microsoft.AspNetCore.Http.Features.IHttpResponseBodyFeature
    {
        public Stream Stream => stream;
        public System.IO.Pipelines.PipeWriter Writer { get; } = System.IO.Pipelines.PipeWriter.Create(stream);
        public void DisableBuffering() { }
        public Task StartAsync(CancellationToken cancellationToken = default) { started.TrySetResult(); return Task.CompletedTask; }
        public Task CompleteAsync() => Task.CompletedTask;
        public Task SendFileAsync(string path, long offset, long? count, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private Mock<IProtocolProviderGateway> Gateway(HttpResponseMessage upstream, bool ranges)
    {
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        gateway.Setup(item => item.OpenStreamAsync(_context, "deezer", "42", ProviderAudioQuality.Any, null, false))
            .ReturnsAsync(new ProtocolProviderStream(upstream, ranges ? Lease() : SequentialLease(), "deezer", "42"));
        return gateway;
    }

    private static byte[] Flac()
    {
        var bytes = new byte[50];
        "fLaC"u8.CopyTo(bytes);
        bytes[7] = 34;
        BinaryPrimitives.WriteUInt64BigEndian(bytes.AsSpan(18, 8), (48000UL << 44) | (1UL << 41) | (15UL << 36));
        bytes[49] = 99;
        return bytes;
    }

    private static ProviderStreamLease SequentialLease() => new("sequential", new Uri("https://media.example.test/track"),
        DateTimeOffset.UtcNow.AddMinutes(1), false, false, new("audio/flac", "flac", "flac"), ProviderStreamRetryBehavior.DoNotRetry);

    private static ProviderStreamLease Lease() => new(
        "lease",
        new Uri("https://media.example.test/track"),
        DateTimeOffset.UtcNow.AddMinutes(1),
        supportsByteRanges: true,
        supportsSeeking: true,
        new ProviderMediaFormat("audio/flac", "flac", "flac"),
        ProviderStreamRetryBehavior.DoNotRetry);
}
