using System.Collections.Immutable;
using System.Net;
using allstarr.Providers.Contracts;
using allstarr.Core.Downloads;
using allstarr.Core.Health;
using allstarr.Core.Music;
using allstarr.Core.Playback;
using allstarr.Core.Protocols;
using allstarr.Models.Domain;
using allstarr.Models.Settings;
using allstarr.Services.Local;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace allstarr.Tests;

public sealed partial class ProtocolProviderStreamingGatewayTests
{
    private static ProtocolProviderGateway ResumeGateway(TimeProvider clock, IProviderOutcomeObserver? outcomes,
        PlaybackDeliveryActivityStore? activity, ManagedTrackCacheService? cache, IProviderAudioVerifier? verifier,
        params Mock<IProviderStreamingCapability>[] sources)
    {
        var capabilities = sources.Select(source => source.Object).ToArray();
        var registry = Registry(capabilities);
        var router = new Mock<IProviderRouter>(MockBehavior.Strict);
        router.Setup(item => item.PlanAsync<IProviderStreamingCapability>(It.IsAny<ProviderRouteRequest>()))
            .ReturnsAsync((ProviderRouteRequest request) => Plan(request, registry, capabilities
                .Where(item => request.ProviderPriority.Contains(item.ProviderId))
                .OrderBy(item => request.ProviderPriority.ToList().IndexOf(item.ProviderId)).ToArray()));
        router.Setup(item => item.EvaluateFallback(It.IsAny<ProviderRoutePlan<IProviderStreamingCapability>>(),
                It.IsAny<int>(), It.IsAny<ProviderError>()))
            .Returns((ProviderRoutePlan<IProviderStreamingCapability> plan, int index, ProviderError error) =>
                new ProviderFallbackDecision<IProviderStreamingCapability>(
                    index + 1 == plan.Candidates.Count ? ProviderFallbackDisposition.StopFailure : ProviderFallbackDisposition.Advance,
                    error.Code, index + 1 < plan.Candidates.Count ? plan.Candidates[index + 1] : null));
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["Providers:StreamingOrder"] = string.Join(',', capabilities.Select(item => item.ProviderId)) }).Build();
        return new ProtocolProviderGateway(router.Object, registry, new HttpClientFactory(), configuration, managedTrackCache: cache,
            playbackActivity: activity, outcomes: outcomes, timeProvider: clock, audioVerifier: verifier ?? FixtureAudioVerifier.Instance);
    }

    private static readonly ProtocolExecutionContext ResumeListener = Context();

    private static ProtocolExecutionContext ResumeContext(TimeProvider clock, CancellationToken token, params string[] order)
    {
        var original = ResumeListener;
        return new(original.Protocol, original.BackendInstanceId, original.VerifiedBackendPrincipalId, original.Principal,
            original.CorrelationId, clock.GetUtcNow().AddSeconds(30), token, original.Client)
        {
            Policy = new(ImmutableDictionary<ProviderCapabilityKind, ImmutableArray<string>>.Empty.Add(
                    ProviderCapabilityKind.Streaming, [.. order]), ImmutableHashSet<string>.Empty, AudioQualityPolicy.DefaultStep, 0.07)
            { UserId = original.RequireActor().EffectiveUserId, Preferences = new(PlaybackStart: "Balanced") }
        };
    }

    private static async Task<TimeSpan> AdvanceUntilOpenAsync(ManualTimeProvider clock, Task opening, TimeSpan? limit = null)
    {
        var started = clock.GetTimestamp();
        for (var step = 0; step < 160 && !opening.IsCompleted && (limit == null || clock.GetElapsedTime(started) < limit); step++)
        {
            await Task.WhenAny(opening, Task.Delay(30));
            if (!opening.IsCompleted) clock.Advance(TimeSpan.FromMilliseconds(250));
        }
        await Task.WhenAny(opening, Task.Delay(300));
        return clock.GetElapsedTime(started);
    }

    private static HttpResponseMessage RangeOf(HttpRequestMessage request, byte[] bytes, string mime = "audio/flac")
    {
        var from = (int)(request.Headers.Range?.Ranges.Single().From ?? 0);
        var to = (int)Math.Min((request.Headers.Range?.Ranges.Single().To ?? bytes.Length - 1) + 1, bytes.Length);
        var response = new HttpResponseMessage(request.Headers.Range == null ? HttpStatusCode.OK : HttpStatusCode.PartialContent)
        { Content = new ByteArrayContent(bytes[from..to]) };
        response.Content.Headers.ContentType = new(mime);
        if (request.Headers.Range != null) response.Content.Headers.ContentRange = new(from, to - 1, bytes.Length);
        return response;
    }

    // An Apple song is rewritten when its cached copy is complete (seek table or fast start), so the copy is longer than
    // what was streamed. Seeking in the fully cached song while Apple is slow or down.
    [Theory]
    [InlineData("apple-musickit")]
    [InlineData("deezer")]
    public async Task Resume_ASeekInACompleteCachedSongNeedsNoSource(string provider)
    {
        var root = Directory.CreateTempSubdirectory("allstarr-resume-").FullName;
        try
        {
            string? published = null;
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var local = new Mock<ILocalLibraryService>();
            local.Setup(item => item.GetLocalPathForExternalSongAsync(It.IsAny<DownloadedSongMappingScope>(), provider, "source-track"))
                .ReturnsAsync(() => published);
            local.Setup(item => item.RegisterDownloadedSongAsync(It.IsAny<DownloadedSongMappingScope>(), It.IsAny<Song>(), It.IsAny<string>()))
                .Callback<DownloadedSongMappingScope, Song, string>((_, _, path) => { published = path; done.TrySetResult(); }).Returns(Task.CompletedTask);
            var bytes = Enumerable.Range(0, 64).Select(value => (byte)value).ToArray();
            await using var cache = new ManagedTrackCacheService(new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["Library:DownloadPath"] = root }).Build(), Options.Create(new SubsonicSettings()), local.Object,
                NullLogger<ManagedTrackCacheService>.Instance, audioVerifier: FixtureAudioVerifier.Instance,
                audioFinalizer: async (source, target, _, token) =>
                    await File.WriteAllBytesAsync(target, [.. await File.ReadAllBytesAsync(source, token), 200, 201, 202], token));
            using var activity = new PlaybackDeliveryActivityStore();
            var down = false;
            var opens = 0;
            var first = Streaming(provider, (request, _) =>
            {
                Interlocked.Increment(ref opens);
                return Task.FromResult(down ? AudioResponse(HttpStatusCode.BadGateway) : RangeOf(request, bytes));
            });
            var gateway = ResumeGateway(TimeProvider.System, new ProviderRuntimeHealth(), activity, cache, null, first);
            var context = ResumeContext(TimeProvider.System, default, provider);
            using (var start = (await gateway.OpenStreamAsync(context, provider, "source-track", ProviderAudioQuality.Any, null))!.Response)
                Assert.Equal(bytes, await start.Content.ReadAsByteArrayAsync());
            await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Task.Delay(500);
            Assert.True(File.Exists(published));
            down = true;
            var before = opens;

            var error = await Record.ExceptionAsync(async () =>
            {
                var seek = (await gateway.OpenStreamAsync(context, provider, "source-track", ProviderAudioQuality.Any, "bytes=32-"))!;
                using var response = seek.Response;
                Assert.True(seek.IsCached);
            });
            Assert.True(error == null && opens == before, $"seek: {error?.GetType().Name} {error?.Message}; source opens {opens - before}");
        }
        finally { Directory.Delete(root, true); }
    }

    // As the Apple gateway behaves: the first play is sent while it is prepared, without a length or ranges; afterwards the
    // gateway holds a rewritten file of another length and serves ranges of that. The listener's connection drops and the
    // app asks for the rest, with every service healthy.
    [Theory]
    [InlineData("apple-musickit", 3)]
    [InlineData("apple-musickit", 0)]
    public async Task Resume_AnAppleSongGoesOnAfterADroppedConnection(string provider, int rewritten)
    {
        var root = Directory.CreateTempSubdirectory("allstarr-resume-").FullName;
        try
        {
            string? published = null;
            var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var local = new Mock<ILocalLibraryService>();
            local.Setup(item => item.GetLocalPathForExternalSongAsync(It.IsAny<DownloadedSongMappingScope>(), provider, "source-track"))
                .ReturnsAsync(() => published);
            local.Setup(item => item.RegisterDownloadedSongAsync(It.IsAny<DownloadedSongMappingScope>(), It.IsAny<Song>(), It.IsAny<string>()))
                .Callback<DownloadedSongMappingScope, Song, string>((_, _, path) => { published = path; done.TrySetResult(); }).Returns(Task.CompletedTask);
            var bytes = Enumerable.Range(0, 64).Select(value => (byte)value).ToArray();
            byte[] later = [.. bytes, .. new byte[rewritten]];
            await using var cache = new ManagedTrackCacheService(new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["Library:DownloadPath"] = root }).Build(), Options.Create(new SubsonicSettings()), local.Object,
                NullLogger<ManagedTrackCacheService>.Instance, audioVerifier: FixtureAudioVerifier.Instance,
                audioFinalizer: async (_, target, _, token) => await File.WriteAllBytesAsync(target, later, token));
            using var activity = new PlaybackDeliveryActivityStore();
            var opens = 0;
            var first = Streaming(provider, (request, _) =>
            {
                if (Interlocked.Increment(ref opens) > 1) return Task.FromResult(RangeOf(request, later));
                var start = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new UnknownLengthStream(bytes)) };
                start.Content.Headers.ContentType = new("audio/flac");
                return Task.FromResult(start);
            });
            var gateway = ResumeGateway(TimeProvider.System, new ProviderRuntimeHealth(), activity, cache, null, first);
            var context = ResumeContext(TimeProvider.System, default, provider);
            using (var start = (await gateway.OpenStreamAsync(context, provider, "source-track", ProviderAudioQuality.Any, null))!.Response)
                Assert.Equal(bytes, await start.Content.ReadAsByteArrayAsync());
            await done.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Task.Delay(500);
            var error = await Record.ExceptionAsync(async () =>
            {
                using var response = (await gateway.OpenStreamAsync(context, provider, "source-track", ProviderAudioQuality.Any, "bytes=32-"))!.Response;
            });
            Assert.True(error == null, $"rest of the song: {error?.GetType().Name} {error?.Message}; source opens {opens}");
        }
        finally { Directory.Delete(root, true); }
    }

    public static IEnumerable<object[]> AppleSongs => AppleProgressiveFixtures.Samples.SelectMany(sample =>
        ((string)sample[0]).EndsWith(".flac", StringComparison.Ordinal) ? new object[][] { [sample[0], 0], [sample[0], 8192] } : [[sample[0], 0]]);

    // The start of the song was streamed, its copy is rewritten and saved, and then the app asks for the rest: its player let
    // go of a part, or the listener pauses and goes on. Bytes that don't fit the start stop a song with an error.
    [MediaToolsTheory]
    [MemberData(nameof(AppleSongs))]
    public async Task Resume_TheRestOfAnAppleSongFitsItsStartOnceTheCopyIsSaved(string file, int room)
    {
        var sample = AppleProgressiveFixtures.Sample(file);
        var bytes = AppleProgressiveFixtures.Bytes(file);
        if (room > 0) bytes = AppleProgressiveFixtures.WithRoom(bytes, room);
        var root = Directory.CreateTempSubdirectory("allstarr-resume-").FullName;
        try
        {
            string? published = null;
            var done = new TaskCompletionSource<DownloadedSongMappingScope>(TaskCreationOptions.RunContinuationsAsynchronously);
            var local = new Mock<ILocalLibraryService>();
            local.Setup(item => item.GetLocalPathForExternalSongAsync(It.IsAny<DownloadedSongMappingScope>(), "apple-musickit", "source-track"))
                .ReturnsAsync(() => published);
            local.Setup(item => item.RegisterDownloadedSongAsync(It.IsAny<DownloadedSongMappingScope>(), It.IsAny<Song>(), It.IsAny<string>()))
                .Callback<DownloadedSongMappingScope, Song, string>((scope, _, path) => { published = path; done.TrySetResult(scope); })
                .Returns(Task.CompletedTask);
            var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
            await using var cache = new ManagedTrackCacheService(new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["Library:DownloadPath"] = root }).Build(), Options.Create(new SubsonicSettings()), local.Object,
                NullLogger<ManagedTrackCacheService>.Instance, timeProvider: clock);
            using var activity = new PlaybackDeliveryActivityStore();
            var opens = 0;
            var source = Capability("apple-musickit", ProviderOutcome<ProviderStreamLease>.Success(new("lease",
                new Uri("https://media.example.test/audio"), DateTimeOffset.UtcNow.AddMinutes(1), false, false, sample.Media,
                ProviderStreamRetryBehavior.DoNotRetry, (_, _) =>
                {
                    Interlocked.Increment(ref opens);
                    return Task.FromResult(AppleProgressiveFixtures.Response(new UnknownLengthStream(bytes), sample.Mime));
                })));
            var gateway = ResumeGateway(TimeProvider.System, new ProviderRuntimeHealth(), activity, cache, null, source);
            var context = ResumeContext(TimeProvider.System, default, "apple-musickit");
            Task<ProtocolProviderStream?> OpenAsync(string? range) =>
                gateway.OpenStreamAsync(context, "apple-musickit", "source-track", ProviderAudioQuality.Any, range);
            async Task<byte[]> RestAsync(int from)
            {
                using var response = (await OpenAsync($"bytes={from}-"))!.Response;
                await using var body = await response.Content.ReadAsStreamAsync();
                Assert.Equal(body.Length, response.Content.Headers.ContentLength);
                body.Position = from;
                using var rest = new MemoryStream();
                await body.CopyToAsync(rest);
                return rest.ToArray();
            }

            byte[] sent;
            PlaybackStreamSource served;
            using (var start = await OpenAsync(null) is { } stream ? stream.Response : null)
            {
                served = activity.StreamFor(context.Actor!.EffectiveUserId, context.Client.DeviceId, "ext-apple-download-song-source-track")!;
                sent = await start!.Content.ReadAsByteArrayAsync();
            }
            var scope = await done.Task.WaitAsync(TimeSpan.FromSeconds(60));
            await cache.TransferCompletionAsync(new("apple-musickit", ProviderResourceKind.Track, "source-track"), scope, null)
                .WaitAsync(TimeSpan.FromSeconds(60));
            var saved = await File.ReadAllBytesAsync(published!);
            // The header of a FLAC may differ, and a request from the first byte is a new play.
            var audio = sample.Codec == "flac" ? AppleProgressiveFixtures.FlacAudioOffset(sent) : 1000;
            var middle = audio + (sent.Length - audio) * 3 / 4;

            Assert.NotEqual(sent, saved);
            Assert.Equal(sent[middle..], await RestAsync(middle));
            Assert.Equal(sent[audio..], await RestAsync(audio));
            using (var streamed = cache.OpenStreamed(served)?.Response) Assert.Equal(sample.Codec != "flac", streamed != null);

            // Played again, the song comes from the saved copy, and so does its rest.
            using (var again = (await OpenAsync(null))!.Response) Assert.Equal(saved, await again.Content.ReadAsByteArrayAsync());
            Assert.Equal(saved[middle..], await RestAsync(middle));
            clock.Advance(TimeSpan.FromMinutes(31));
            Assert.Null(cache.OpenStreamed(served));
            Assert.Equal(1, opens);
        }
        finally { Directory.Delete(root, true); }
    }

    // Some apps load a song in several parts at once, so a later part can be asked for before the first has its source.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Resume_APartAskedForWhileTheSongStartsWaitsForItsSource(bool starts)
    {
        var root = Directory.CreateTempSubdirectory("allstarr-resume-").FullName;
        try
        {
            var bytes = Enumerable.Range(0, 64).Select(value => (byte)value).ToArray();
            await using var cache = new ManagedTrackCacheService(new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["Library:DownloadPath"] = root }).Build(), Options.Create(new SubsonicSettings()),
                Mock.Of<ILocalLibraryService>(), NullLogger<ManagedTrackCacheService>.Instance, audioVerifier: FixtureAudioVerifier.Instance);
            using var activity = new PlaybackDeliveryActivityStore();
            var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var answer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var (failingOpens, appleOpens) = (0, 0);
            var failing = Streaming("deezer", (_, _) =>
            {
                Interlocked.Increment(ref failingOpens);
                return Task.FromResult(AudioResponse(HttpStatusCode.BadGateway));
            });
            var apple = Streaming("apple-musickit", async (request, token) =>
            {
                Interlocked.Increment(ref appleOpens);
                if (request.Headers.Range != null) return RangeOf(request, bytes);
                asked.TrySetResult();
                await answer.Task.WaitAsync(token);
                if (!starts) return AudioResponse(HttpStatusCode.BadGateway);
                var start = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(new UnknownLengthStream(bytes)) };
                start.Content.Headers.ContentType = new("audio/flac");
                return start;
            });
            var gateway = ResumeGateway(TimeProvider.System, null, activity, cache, null, failing, apple);
            var context = ResumeContext(TimeProvider.System, default, "deezer", "apple-musickit");
            Task<ProtocolProviderStream?> OpenAsync(string? range) =>
                gateway.OpenStreamAsync(context, "deezer", "source-track", ProviderAudioQuality.Any, range);

            var first = OpenAsync(null);
            await asked.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var before = failingOpens;
            var later = OpenAsync("bytes=32-");
            await Task.WhenAny(later, Task.Delay(300));
            Assert.False(later.IsCompleted);
            Assert.Equal(before, failingOpens);
            answer.TrySetResult();

            if (!starts)
            {
                // The start failed, so the later part looks for a source of its own.
                await Assert.ThrowsAnyAsync<Exception>(() => first);
                using var own = (await later.WaitAsync(TimeSpan.FromSeconds(10)))!.Response;
                Assert.Equal(bytes[32..], await own.Content.ReadAsByteArrayAsync());
                return;
            }
            using var whole = (await first)!.Response;
            var part = (await later.WaitAsync(TimeSpan.FromSeconds(10)))!;
            using var rest = part.Response;
            Assert.Equal(bytes, await whole.Content.ReadAsByteArrayAsync());
            Assert.Equal(("apple-musickit", true), (part.ServingProviderId, part.IsCached));
            await ManagedTrackCacheService.WaitForRangeAsync(rest.Content, "bytes=32-", default);
            var body = await rest.Content.ReadAsStreamAsync();
            body.Position = 32;
            using var read = new MemoryStream();
            await body.CopyToAsync(read);
            Assert.Equal(bytes[32..], read.ToArray());
            // The song is loaded once: a source that can't say how long it is has no later part to send yet.
            Assert.Equal((before, 1), (failingOpens, appleOpens));
        }
        finally { Directory.Delete(root, true); }
    }

    // Players on Apple devices learn the size from the first two bytes and then ask for exactly that much, so both answers
    // have to be the same file, also when a source that comes first works again by then.
    [Fact]
    public async Task Resume_AskingForTheWholeFileByItsSizeStaysWithTheSourceThatGaveTheSize()
    {
        var bytes = Enumerable.Range(0, 64).Select(value => (byte)value).ToArray();
        using var activity = new PlaybackDeliveryActivityStore();
        var works = false;
        var preferred = Streaming("qobuz", (_, _) => Task.FromResult(AudioResponse(works ? HttpStatusCode.OK : HttpStatusCode.BadGateway)));
        var other = Streaming("deezer", (request, _) => Task.FromResult(RangeOf(request, bytes)));
        var gateway = ResumeGateway(TimeProvider.System, null, activity, null, null, preferred, other);
        var context = ResumeContext(TimeProvider.System, default, "qobuz", "deezer");
        Task<ProtocolProviderStream?> OpenAsync(string range) => gateway.OpenStreamAsync(context, "deezer", "source-track", ProviderAudioQuality.Any, range);

        using (var size = (await OpenAsync("bytes=0-1"))!.Response) Assert.Equal(64, size.Content.Headers.ContentRange!.Length);
        works = true;
        var whole = (await OpenAsync("bytes=0-63"))!;
        using var response = whole.Response;

        Assert.Equal("deezer", whole.ServingProviderId);
        Assert.Equal(bytes, await response.Content.ReadAsByteArrayAsync());
    }

    private sealed class UnknownLengthStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }

    // An app without a device name seeks after a restart; its sources are tried in turn and the first hangs.
    [Fact]
    public async Task Resume_ASeekTriedInTurnOutlastsAHangingSource()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var second = 0;
        var gateway = ResumeGateway(clock, new ProviderRuntimeHealth(), null, null, null,
            Streaming("deezer", async (_, token) => { await Task.Delay(Timeout.InfiniteTimeSpan, token); return AudioResponse(); }),
            Streaming("qobuz", (request, _) => { Interlocked.Increment(ref second); return Task.FromResult(RangeOf(request, new byte[64])); }));
        var original = ResumeContext(clock, default, "deezer", "qobuz");
        var context = new ProtocolExecutionContext(original.Protocol, original.BackendInstanceId, original.VerifiedBackendPrincipalId,
            original.Principal, original.CorrelationId, original.Deadline, default);
        var opening = gateway.OpenStreamAsync(context, "allstarr", Guid.NewGuid().ToString("D"), ProviderAudioQuality.Any, "bytes=20-");
        await AdvanceUntilOpenAsync(clock, opening);
        var error = await Record.ExceptionAsync(async () => { using var response = (await opening)!.Response; });
        Assert.True(error == null, $"{error?.GetType().Name} {error?.Message}; second source asked {second} times");
    }

    // A converted song is always sent from its beginning, whatever range is asked for, so another source's copy joins nothing.
    [MediaToolsTheory]
    [InlineData(ProtocolKind.Jellyfin)]
    [InlineData(ProtocolKind.Subsonic)]
    public async Task Resume_AConvertedSongReconnectsThroughAnotherSource(ProtocolKind protocol)
    {
        using var activity = new PlaybackDeliveryActivityStore();
        var wave = new ProviderMediaFormat("audio/wav", "wav", "pcm_s16le", 512000, 16000, 16, 2);
        var down = false;
        Mock<IProviderStreamingCapability> Source(string provider, byte[] bytes, Func<bool> fails) => Capability(provider,
            ProviderOutcome<ProviderStreamLease>.Success(new("lease", new Uri("https://media.example.test/audio"),
                DateTimeOffset.UtcNow.AddMinutes(1), true, true, wave, ProviderStreamRetryBehavior.DoNotRetry,
                (request, _) => Task.FromResult(fails() ? AudioResponse(HttpStatusCode.BadGateway) : RangeOf(request, bytes, "audio/wav")))));
        var gateway = ResumeGateway(TimeProvider.System, new ProviderRuntimeHealth(), activity, null, null,
            Source("deezer", PlaybackAudioFixtures.Wave(8), () => down), Source("qobuz", PlaybackAudioFixtures.Wave(9), () => false));
        var opener = new ProviderStreamOpener(gateway, new ProtocolStreamingResponseAdapter(), activity: activity);
        var delivery = new ProviderAudioDeliveryRequest
        {
            Profiles = [new(["mp3"], ["mp3"], ["http"])],
            TranscodingProfiles = [new(["mp3"], ["mp3"], ["http"])],
            PreferredCodec = "mp3"
        };
        async Task<(int Status, int Length)> PlayAsync(string? range)
        {
            var http = new DefaultHttpContext();
            http.Request.Method = "GET";
            if (range != null) http.Request.Headers.Range = range;
            var original = ResumeContext(TimeProvider.System, default, "deezer", "qobuz");
            var context = new ProtocolExecutionContext(protocol, original.BackendInstanceId, original.VerifiedBackendPrincipalId,
                original.Principal! with { BackendType = protocol.ToString().ToLowerInvariant() }, original.CorrelationId, original.Deadline,
                default, original.Client)
            { Policy = original.Policy };
            var result = Assert.IsType<FileStreamResult>(await opener.OpenAsync(http, context, "deezer", "source-track", ProviderAudioQuality.Any, delivery));
            await using var audio = result.FileStream;
            using var output = new MemoryStream();
            await audio.CopyToAsync(output);
            return (http.Response.StatusCode, (int)output.Length);
        }
        var start = await PlayAsync(null);
        Assert.True(start.Status == 200 && start.Length > 1000, $"start {start}");
        down = true;
        (int Status, int Length) rest = default;
        var error = await Record.ExceptionAsync(async () => rest = await PlayAsync("bytes=500-"));
        Assert.True(error == null && rest.Status == 200 && rest.Length > 1000, $"reconnect: {error?.GetType().Name} {error?.Message} {rest}");
    }

    // A slow line: the source that serves the song needs 2.5 s per request, and the app reads the song in ten pieces.
    [Fact]
    public async Task Resume_SmallRangesOnASlowLineDoNotSpendOtherSourcesRequests()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        using var activity = new PlaybackDeliveryActivityStore();
        var bytes = Enumerable.Range(0, 64).Select(value => (byte)value).ToArray();
        var others = 0;
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var first = Streaming("deezer", async (request, token) =>
        {
            if (request.Headers.Range == null) return RangeOf(request, bytes);
            var answer = Task.Delay(TimeSpan.FromSeconds(2.5), clock, token);
            asked.TrySetResult();
            await answer;
            return RangeOf(request, bytes);
        });
        Mock<IProviderStreamingCapability> Other(string provider, int length) => Streaming(provider, (request, _) =>
        {
            Interlocked.Increment(ref others);
            return Task.FromResult(RangeOf(request, new byte[length]));
        });
        var gateway = ResumeGateway(clock, new ProviderRuntimeHealth(), activity, null, null, first, Other("qobuz", 70), Other("tidal", 80));
        var context = ResumeContext(clock, default, "deezer", "qobuz", "tidal");
        (await gateway.OpenStreamAsync(context, "deezer", "source-track", ProviderAudioQuality.Any, null))!.Response.Dispose();
        // Nobody can vouch for a source that never played, so the start asks them together. Only the pieces count here.
        Interlocked.Exchange(ref others, 0);
        var served = 0;
        for (var piece = 1; piece <= 10; piece++)
        {
            asked = new(TaskCreationOptions.RunContinuationsAsynchronously);
            var next = ResumeContext(clock, default, "deezer", "qobuz", "tidal");
            var opening = gateway.OpenStreamAsync(next, "deezer", "source-track", ProviderAudioQuality.Any, $"bytes={piece * 5}-");
            // The clock moves only once the source has been asked, so a busy machine cannot make it look slower.
            await asked.Task.WaitAsync(TimeSpan.FromSeconds(20));
            clock.Advance(TimeSpan.FromSeconds(2.5));
            using var response = (await opening.WaitAsync(TimeSpan.FromSeconds(20)))!.Response;
            if (response.Headers.GetValues("X-Allstarr-Provider").Single() == "deezer") served++;
        }
        Assert.True(others == 0, $"requests spent at other sources: {others}; pieces from the right source: {served}");
    }

    // ExoPlayer-based apps give up on a silent request after 8 s and ask again. The better source hangs every time.
    [Fact]
    public async Task Start_AnAppThatAsksAgainAfterEightSecondsReachesAWorkingLowerQualitySource()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        using var activity = new PlaybackDeliveryActivityStore();
        var first = Streaming("deezer", async (_, token) => { await Task.Delay(Timeout.InfiniteTimeSpan, token); return AudioResponse(); });
        first.As<IProviderAudioFormatSource>().Setup(item => item.PreferredFormat(It.IsAny<ProviderAudioQuality>()))
            .Returns(new ProviderMediaFormat("audio/flac", "flac", "flac", sampleRate: 44100, bitDepth: 16));
        var asked = 0;
        var second = Streaming("qobuz", (_, _) => { Interlocked.Increment(ref asked); return Task.FromResult(AudioResponse()); });
        second.As<IProviderAudioFormatSource>().Setup(item => item.PreferredFormat(It.IsAny<ProviderAudioQuality>()))
            .Returns(new ProviderMediaFormat("audio/mpeg", "mp3", "mp3", 320000, 44100));
        var gateway = ResumeGateway(clock, new ProviderRuntimeHealth(), activity, null, null, first, second);
        for (var attempt = 1; attempt <= 4; attempt++)
        {
            using var leaving = new CancellationTokenSource();
            var opening = gateway.OpenStreamAsync(ResumeContext(clock, leaving.Token, "deezer", "qobuz"), "deezer", "source-track",
                ProviderAudioQuality.Any, null);
            await AdvanceUntilOpenAsync(clock, opening, TimeSpan.FromSeconds(8));
            if (opening.IsCompletedSuccessfully) { (await opening)!.Response.Dispose(); return; }
            leaving.Cancel();
            await Record.ExceptionAsync(() => opening.WaitAsync(TimeSpan.FromSeconds(5)));
        }
        Assert.Fail($"four attempts of 8 s, no audio; the working source was asked {asked} times");
    }

    // The source that served the start is gone for good. Players find the next MP3 frame by themselves, so another source's
    // file of the same format and nearly the same length carries on; a 503 ends the song in most of them.
    [Fact]
    public async Task Resume_AnMp3GoesOnFromAnotherSourceWhenItsOwnIsLost()
    {
        const string codec = "mp3";
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        using var activity = new PlaybackDeliveryActivityStore();
        var down = false;
        Mock<IProviderStreamingCapability> Source(string provider, int length, Func<bool> fails) => Capability(provider,
            ProviderOutcome<ProviderStreamLease>.Success(new("lease", new Uri("https://media.example.test/audio"),
                DateTimeOffset.UtcNow.AddMinutes(1), true, true, new($"audio/{codec}", codec, codec), ProviderStreamRetryBehavior.DoNotRetry,
                (request, _) => Task.FromResult(fails() ? AudioResponse(HttpStatusCode.BadGateway) : RangeOf(request, new byte[length])))));
        var gateway = ResumeGateway(clock, new ProviderRuntimeHealth(), activity, null, null,
            Source("deezer", 1000, () => down), Source("qobuz", 1010, () => false));
        (await gateway.OpenStreamAsync(ResumeContext(clock, default, "deezer", "qobuz"), "deezer", "source-track", ProviderAudioQuality.Any, null))!.Response.Dispose();
        down = true;
        var answers = new List<string>();
        for (var attempt = 0; attempt < 4; attempt++)
        {
            var opening = gateway.OpenStreamAsync(ResumeContext(clock, default, "deezer", "qobuz"), "deezer", "source-track",
                ProviderAudioQuality.Any, "bytes=20-");
            await AdvanceUntilOpenAsync(clock, opening);
            var error = await Record.ExceptionAsync(async () => { using var response = (await opening)!.Response; });
            answers.Add(error is ProtocolProviderUnavailableException wait ? $"503 retry {wait.RetryAfter}" : error?.GetType().Name ?? "played");
            clock.Advance(TimeSpan.FromSeconds(1.5));
        }
        Assert.True(answers.Contains("played"), string.Join(" | ", answers));
    }
}
