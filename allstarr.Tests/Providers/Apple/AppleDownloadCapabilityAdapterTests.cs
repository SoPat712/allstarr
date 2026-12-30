using allstarr.Core.Providers.Lyrics;
using allstarr.Core.Providers.AppleMusicKit;
using allstarr.Core.Storage;
using allstarr.Core.Music;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using allstarr.Core.Capabilities;
using allstarr.Core.Downloads;
using allstarr.Core.Providers.AppleDownload;
using allstarr.Models.Settings;
using allstarr.Models.Domain;
using allstarr.Models.Lyrics;
using allstarr.Services.AppleMusic;
using Microsoft.Extensions.Options;
using Moq;

namespace allstarr.Tests;

public sealed class AppleDownloadCapabilityAdapterTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "allstarr-apple-capability", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task SharedStreamingAccountWorksForBothListeners()
    {
        var gateway = new GatewayHandler(Encoding.UTF8.GetBytes("progressive audio"), "audio/flac");
        var settings = new AppleDownloadSettings { BaseUrl = "https://gateway.test/" };
        using var http = new HttpClient(gateway);
        var discovery = new AppleDownloadEndpointDiscovery(new StaticClientFactory(http), Options.Create(settings));
        var adapter = new AppleDownloadStreamingCapabilityAdapter(http, settings, discovery, AppleProviderTestFactory.Client());
        var owner = Context(Guid.CreateVersion7());
        var account = new ProviderAccountContext(Guid.CreateVersion7(), "apple-musickit", ProviderAccountScope.Shared,
            1, secretReferenceId: Guid.CreateVersion7());
        foreach (var listener in new[] { owner.Actor.EffectiveUserId!.Value, Guid.CreateVersion7() })
        {
            var context = new ProviderExecutionContext(new(ProviderActorKind.User, listener, owner.Actor.BackendPrincipal),
                "apple-musickit", account, new(new(ProviderAudioQuality.Any, ProviderAudioQuality.HighResolution, true),
                    ProviderExplicitContentPolicy.Allow, true, true, true, ["apple-musickit"]),
                "stream", "fixture", owner.Deadline, default);
            var result = await adapter.GetStreamLeaseAsync(context, new(new("apple-musickit", ProviderResourceKind.Track, "101")));
            Assert.True(result.IsSuccess, result.Error?.SafeMessage);
        }
        Assert.Throws<UnauthorizedAccessException>(() => new ProviderExecutionContext(
            new(ProviderActorKind.User, Guid.CreateVersion7(), owner.Actor.BackendPrincipal), "apple-musickit", owner.Account,
            owner.Policy, "stream", "fixture", owner.Deadline, default));
    }

    [Fact]
    public async Task Download_UsesDiscoveredGatewayAndResolvesHostOwnedArtifact()
    {
        var audio = Encoding.UTF8.GetBytes("fake flac audio bytes");
        var gateway = new GatewayHandler(audio, "audio/flac");
        var settings = new AppleDownloadSettings { BaseUrl = "https://gateway.test/", Quality = "alac-16-44" };
        var client = new HttpClient(gateway);
        var discovery = new AppleDownloadEndpointDiscovery(
            new StaticClientFactory(client), Options.Create(settings));
        var store = new MemoryStore();
        var resolver = new ProviderDownloadArtifactResolver(store, new() { RootPath = root }, audioVerifier: FixtureAudioVerifier.Instance);
        var adapter = new AppleDownloadCapabilityAdapter(client, settings, discovery, resolver, 1024 * 1024, AppleProviderTestFactory.Client());
        var user = Guid.CreateVersion7();
        var job = Guid.CreateVersion7();
        var workspace = await resolver.CreateWorkspaceAsync(new(
            user, job, AppleDownloadCapabilityAdapter.StableProviderId, null, "favorite:apple-track"));
        var context = Context(user);
        var track = new ProviderExternalResourceId(
            AppleDownloadCapabilityAdapter.StableProviderId, ProviderResourceKind.Track, "101");

        var availability = await adapter.CheckAvailabilityAsync(context, new(track));
        var outcome = await adapter.DownloadAsync(context, new(
            track, job, workspace.Reference, ProviderAudioQuality.Lossless));

        Assert.True(availability.IsSuccess);
        Assert.Equal(ProviderDownloadAvailabilityState.Available, availability.RequireValue().State);
        var output = outcome.RequireValue();
        Assert.EndsWith(".flac", output.ArtifactId, StringComparison.Ordinal);
        Assert.DoesNotContain("apple/track", output.ArtifactId, StringComparison.Ordinal);
        Assert.Equal(audio.Length, output.SizeBytes);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(audio)).ToLowerInvariant(), output.Sha256);
        Assert.Equal("flac", output.Media.Codec);

        var verified = await resolver.ResolveAsync(workspace.Reference, output);
        Assert.Equal(audio, await File.ReadAllBytesAsync(verified.SourcePath));
        Assert.Equal(ProviderDownloadArtifactState.Verified, verified.State);
        Assert.Single(store.Artifacts);
        Assert.Contains(gateway.Requests, uri =>
            uri.PathAndQuery == "/api/download/101?quality=alac-16-44");
    }

    // A song whose file can't be played is the song's trouble: reported as an outage, a download asked for the same file
    // every minute for over an hour. An error without such a reason still counts as one.
    [Theory]
    [InlineData("transcode_failed", true)]
    [InlineData("artifact_missing", true)]
    [InlineData("download_failed", false)]
    [InlineData("timeout", false)]
    public async Task Download_TellsASongThatCannotBePlayedFromAnOutage(string detail, bool aboutTheSong)
    {
        var gateway = new GatewayHandler([], "audio/flac") { DownloadError = detail };
        var settings = new AppleDownloadSettings { BaseUrl = "https://gateway.test/" };
        using var http = new HttpClient(gateway);
        var discovery = new AppleDownloadEndpointDiscovery(new StaticClientFactory(http), Options.Create(settings));
        var resolver = new ProviderDownloadArtifactResolver(new MemoryStore(), new() { RootPath = root }, audioVerifier: FixtureAudioVerifier.Instance);
        var adapter = new AppleDownloadCapabilityAdapter(http, settings, discovery, resolver, 1024 * 1024, AppleProviderTestFactory.Client());
        var user = Guid.CreateVersion7();
        var job = Guid.CreateVersion7();
        var workspace = await resolver.CreateWorkspaceAsync(new(
            user, job, AppleDownloadCapabilityAdapter.StableProviderId, null, "promotion:apple-track"));
        var track = new ProviderExternalResourceId(AppleDownloadCapabilityAdapter.StableProviderId, ProviderResourceKind.Track, "101");

        var outcome = await adapter.DownloadAsync(Context(user), new(track, job, workspace.Reference, ProviderAudioQuality.Lossless));

        Assert.False(outcome.IsSuccess);
        Assert.Equal(aboutTheSong, outcome.Error!.IsTrackScoped);
        Assert.Equal(aboutTheSong ? ProviderErrorKind.NotFound : ProviderErrorKind.TransientFailure, outcome.Error.Kind);
    }

    [Theory]
    [InlineData(ProviderAudioQuality.Any, "alac-16-44", "alac-16-44")]
    [InlineData(ProviderAudioQuality.HighResolution, "alac-16-44", "alac-16-44")]
    [InlineData(ProviderAudioQuality.HighResolution, "alac-24-96", "alac-24-96")]
    [InlineData(ProviderAudioQuality.Lossless, "alac-24-96", "alac-16-44")]
    [InlineData(ProviderAudioQuality.Lossy, "alac-16-44", "aac-320")]
    [InlineData(ProviderAudioQuality.Lossy, "aac-96", "aac-96")]
    [InlineData(ProviderAudioQuality.DataSaver, "alac-24-192", "aac-96")]
    public void Quality_UsesConfiguredQualityOrAnAppropriateLowerClientTier(
        ProviderAudioQuality requested,
        string configured,
        string expected)
    {
        Assert.Equal(expected, AppleDownloadCapabilityAdapter.Quality(requested, configured));
    }

    [Fact]
    public async Task DownloadAndStream_RejectUnrecognizedMedia()
    {
        var gateway = new GatewayHandler(Encoding.UTF8.GetBytes("not audio"), "text/html");
        var settings = new AppleDownloadSettings { BaseUrl = "https://gateway.test/" };
        var client = new HttpClient(gateway);
        var discovery = new AppleDownloadEndpointDiscovery(
            new StaticClientFactory(client), Options.Create(settings));
        var store = new MemoryStore();
        var resolver = new ProviderDownloadArtifactResolver(store, new() { RootPath = root }, audioVerifier: FixtureAudioVerifier.Instance);
        var adapter = new AppleDownloadCapabilityAdapter(client, settings, discovery, resolver, 1024, AppleProviderTestFactory.Client());
        var streaming = new AppleDownloadStreamingCapabilityAdapter(client, settings, discovery, AppleProviderTestFactory.Client());
        var user = Guid.CreateVersion7();
        var job = Guid.CreateVersion7();
        var workspace = await resolver.CreateWorkspaceAsync(new(
            user, job, AppleDownloadCapabilityAdapter.StableProviderId, null, "favorite:bad-media"));
        var track = new ProviderExternalResourceId(
            AppleDownloadCapabilityAdapter.StableProviderId, ProviderResourceKind.Track, "104");

        var outcome = await adapter.DownloadAsync(Context(user), new(
            track, job, workspace.Reference, ProviderAudioQuality.Any));
        var lease = (await streaming.GetStreamLeaseAsync(
            Context(user), new(track))).RequireValue();
        using var streamRequest = new HttpRequestMessage(HttpMethod.Get, lease.ProtectedSourceUri);

        Assert.False(outcome.IsSuccess);
        Assert.Equal(ProviderErrorKind.IncompatibleMedia, outcome.Error!.Kind);
        await Assert.ThrowsAsync<InvalidDataException>(() =>
            lease.ProtectedResponseFactory!(streamRequest, CancellationToken.None));
        Assert.Empty(Directory.EnumerateFiles(Path.Combine(root, workspace.Reference.WorkspaceId)));
        Assert.Empty(store.Artifacts);
    }

    [Fact]
    public async Task Availability_DoesNotAdvertiseDownloadWhenManifestOmitsRoute()
    {
        var gateway = new GatewayHandler([], "audio/flac") { AdvertiseDownload = false };
        var settings = new AppleDownloadSettings { BaseUrl = "https://gateway.test/" };
        var client = new HttpClient(gateway);
        var discovery = new AppleDownloadEndpointDiscovery(
            new StaticClientFactory(client), Options.Create(settings));
        var resolver = new ProviderDownloadArtifactResolver(new MemoryStore(), new() { RootPath = root }, audioVerifier: FixtureAudioVerifier.Instance);
        var adapter = new AppleDownloadCapabilityAdapter(client, settings, discovery, resolver, 1024, AppleProviderTestFactory.Client());
        var user = Guid.CreateVersion7();
        var track = new ProviderExternalResourceId(
            AppleDownloadCapabilityAdapter.StableProviderId, ProviderResourceKind.Track, "missing-route");

        var outcome = await adapter.CheckAvailabilityAsync(Context(user), new(track));

        Assert.Equal(ProviderDownloadAvailabilityState.Unavailable, outcome.RequireValue().State);
    }

    [Fact]
    public async Task Stream_UsesTheProgressiveGatewayWithoutAdvertisingRanges()
    {
        var audio = Encoding.UTF8.GetBytes("progressive apple audio");
        var gateway = new GatewayHandler(audio, "audio/flac");
        var settings = new AppleDownloadSettings
        {
            BaseUrl = "https://gateway.test/",
            Quality = "alac-24-96"
        };
        var client = new HttpClient(gateway);
        var discovery = new AppleDownloadEndpointDiscovery(
            new StaticClientFactory(client), Options.Create(settings));
        var adapter = new AppleDownloadStreamingCapabilityAdapter(client, settings, discovery, AppleProviderTestFactory.Client());
        var user = Guid.CreateVersion7();
        var track = new ProviderExternalResourceId(
            AppleDownloadCapabilityAdapter.StableProviderId,
            ProviderResourceKind.Track,
            "101");

        var lease = (await adapter.GetStreamLeaseAsync(
            Context(user), new(track, ProviderAudioQuality.HighResolution))).RequireValue();
        using var request = new HttpRequestMessage(HttpMethod.Get, lease.ProtectedSourceUri);
        using var response = await lease.ProtectedResponseFactory!(request, CancellationToken.None);

        Assert.False(lease.SupportsByteRanges);
        Assert.False(lease.SupportsSeeking);
        Assert.Equal(ProviderStreamRetryBehavior.RetrySameLeaseOnce, lease.RetryBehavior);
        Assert.Equal("audio/flac", lease.Media.MimeType);
        Assert.Equal("flac", lease.Media.Codec);
        Assert.Null(lease.Media.BitDepth);
        Assert.Null(lease.Media.SampleRate);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(audio, await response.Content.ReadAsByteArrayAsync());
        Assert.Contains(gateway.Requests, uri =>
            uri.PathAndQuery == "/api/stream/101?quality=alac-24-96");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Stream_OpensUnknownLengthAudioWithoutBufferingItsBody(bool audioFile)
    {
        var audio = Encoding.UTF8.GetBytes("progressive apple audio");
        using var source = new UnbufferedAudio(audio);
        var gateway = new GatewayHandler(audio, "audio/flac")
        {
            AdvertiseAudioFile = audioFile,
            AudioSource = source
        };
        var settings = new AppleDownloadSettings { BaseUrl = "https://gateway.test/" };
        using var http = new HttpClient(gateway);
        var discovery = new AppleDownloadEndpointDiscovery(new StaticClientFactory(http), Options.Create(settings));
        var adapter = new AppleDownloadStreamingCapabilityAdapter(http, settings, discovery, AppleProviderTestFactory.Client());
        var track = new ProviderExternalResourceId(AppleDownloadCapabilityAdapter.StableProviderId, ProviderResourceKind.Track, "101");
        var lease = (await adapter.GetStreamLeaseAsync(Context(Guid.CreateVersion7()), new(track))).RequireValue();
        using var request = new HttpRequestMessage(HttpMethod.Get, lease.ProtectedSourceUri);

        using var response = await lease.ProtectedResponseFactory!(request, CancellationToken.None);

        Assert.Null(response.Content.Headers.ContentLength);
        Assert.True(response.Headers.TransferEncodingChunked);
        Assert.False(source.ReadStarted);
        Assert.Equal(audioFile ? "/api/audio/101" : "/api/stream/101", request.RequestUri!.AbsolutePath);
        Assert.Equal(audio, await response.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task Stream_UsesAudioFileAndPreservesByteRanges()
    {
        var audio = Encoding.UTF8.GetBytes("apple audio file");
        var gateway = new GatewayHandler(audio, "audio/flac")
        {
            AdvertiseAudioFile = true,
            AdvertiseStream = false
        };
        var settings = new AppleDownloadSettings { BaseUrl = "https://gateway.test/", Quality = "alac-24-96" };
        using var http = new HttpClient(gateway);
        var discovery = new AppleDownloadEndpointDiscovery(new StaticClientFactory(http), Options.Create(settings));
        var adapter = new AppleDownloadStreamingCapabilityAdapter(http, settings, discovery, AppleProviderTestFactory.Client());
        var context = Context(Guid.CreateVersion7());
        var track = new ProviderExternalResourceId(AppleDownloadCapabilityAdapter.StableProviderId, ProviderResourceKind.Track, "101");

        var lease = (await adapter.GetStreamLeaseAsync(context,
            new(track, ProviderAudioQuality.HighResolution, 4))).RequireValue();
        using var request = new HttpRequestMessage(HttpMethod.Get, lease.ProtectedSourceUri);
        request.Headers.Range = new(4, 9);
        using var response = await lease.ProtectedResponseFactory!(request, CancellationToken.None);

        Assert.IsAssignableFrom<IProviderDownloadStreamingCapability>(adapter);
        Assert.True(lease.SupportsByteRanges);
        Assert.True(lease.SupportsSeeking);
        Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode);
        Assert.Equal("bytes 4-9/16", response.Content.Headers.ContentRange!.ToString());
        Assert.Equal("bytes=4-9", gateway.AudioRange);
        Assert.Contains(gateway.Requests, uri => uri.PathAndQuery ==
            "/api/audio/101?quality=alac-24-96");
        Assert.DoesNotContain(gateway.Requests, uri => uri.AbsolutePath.StartsWith("/api/stream/", StringComparison.Ordinal));
        Assert.True((await adapter.ProbeStreamAsync(context, new(track))).RequireValue().Available);
    }

    [Theory]
    [InlineData("audio/flac")]
    [InlineData("audio/mp4")]
    public async Task Stream_PrefersAudioFileAndAcceptsItsActualMedia(string contentType)
    {
        var gateway = new GatewayHandler([1, 2, 3], contentType) { AdvertiseAudioFile = true };
        var settings = new AppleDownloadSettings { BaseUrl = "https://gateway.test/" };
        using var http = new HttpClient(gateway);
        var discovery = new AppleDownloadEndpointDiscovery(new StaticClientFactory(http), Options.Create(settings));
        var adapter = new AppleDownloadStreamingCapabilityAdapter(http, settings, discovery, AppleProviderTestFactory.Client());
        var track = new ProviderExternalResourceId(AppleDownloadCapabilityAdapter.StableProviderId, ProviderResourceKind.Track, "101");

        var lease = (await adapter.GetStreamLeaseAsync(Context(Guid.CreateVersion7()), new(track))).RequireValue();
        using var request = new HttpRequestMessage(HttpMethod.Get, lease.ProtectedSourceUri);
        using var response = await lease.ProtectedResponseFactory!(request, CancellationToken.None);

        Assert.Equal("/api/audio/101", lease.ProtectedSourceUri.AbsolutePath);
        Assert.Equal("unknown", lease.Media.Codec);
        Assert.Equal("unknown", lease.Media.Container);
        Assert.Equal(contentType, response.Content.Headers.ContentType!.MediaType);
    }

    [Fact]
    public async Task Stream_MissingAudioFileUsesFallbackEligibleTransportStatus()
    {
        var gateway = new GatewayHandler([], "audio/flac")
        {
            AdvertiseAudioFile = true,
            AudioStatus = HttpStatusCode.BadGateway,
            AudioError = "audio_artifact_missing"
        };
        var settings = new AppleDownloadSettings { BaseUrl = "https://gateway.test/" };
        using var http = new HttpClient(gateway);
        var discovery = new AppleDownloadEndpointDiscovery(new StaticClientFactory(http), Options.Create(settings));
        var adapter = new AppleDownloadStreamingCapabilityAdapter(http, settings, discovery, AppleProviderTestFactory.Client());
        var track = new ProviderExternalResourceId(AppleDownloadCapabilityAdapter.StableProviderId, ProviderResourceKind.Track, "101");
        var lease = (await adapter.GetStreamLeaseAsync(Context(Guid.CreateVersion7()), new(track))).RequireValue();
        using var request = new HttpRequestMessage(HttpMethod.Get, lease.ProtectedSourceUri);

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => lease.ProtectedResponseFactory!(request, CancellationToken.None));

        Assert.Equal(HttpStatusCode.NotFound, error.StatusCode);
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, "account_mismatch")]
    [InlineData(HttpStatusCode.GatewayTimeout, "audio_prepare_timeout")]
    [InlineData(HttpStatusCode.BadGateway, "wrapper_unavailable")]
    public async Task Stream_PreservesAccountAndTransientErrors(HttpStatusCode status, string detail)
    {
        var gateway = new GatewayHandler([], "audio/flac")
        {
            AdvertiseAudioFile = true,
            AudioStatus = status,
            AudioError = detail
        };
        var settings = new AppleDownloadSettings { BaseUrl = "https://gateway.test/" };
        using var http = new HttpClient(gateway);
        var discovery = new AppleDownloadEndpointDiscovery(new StaticClientFactory(http), Options.Create(settings));
        var adapter = new AppleDownloadStreamingCapabilityAdapter(http, settings, discovery, AppleProviderTestFactory.Client());
        var track = new ProviderExternalResourceId(AppleDownloadCapabilityAdapter.StableProviderId, ProviderResourceKind.Track, "101");
        var lease = (await adapter.GetStreamLeaseAsync(Context(Guid.CreateVersion7()), new(track))).RequireValue();
        using var request = new HttpRequestMessage(HttpMethod.Get, lease.ProtectedSourceUri);
        using var response = await lease.ProtectedResponseFactory!(request, CancellationToken.None);

        Assert.Equal(status, response.StatusCode);
        Assert.Contains(detail, await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Lyrics_ReturnsTimedGamdlArtifactWhenGatewayAdvertisesIt()
    {
        var gateway = new GatewayHandler([], "audio/flac") { AdvertiseLyrics = true };
        var settings = new AppleDownloadSettings { BaseUrl = "https://gateway.test/" };
        var client = new HttpClient(gateway);
        var discovery = new AppleDownloadEndpointDiscovery(
            new StaticClientFactory(client), Options.Create(settings));
        var adapter = new AppleDownloadLyricsCapabilityAdapter(client, settings, discovery, AppleProviderTestFactory.Client());
        var user = Guid.CreateVersion7();
        var track = new ProviderExternalResourceId(
            AppleDownloadCapabilityAdapter.StableProviderId, ProviderResourceKind.Track, "103");

        var outcome = await adapter.FetchLyricsAsync(Context(user), new(
            Guid.CreateVersion7(), track, preferredFormat: ProviderLyricsFormat.LineTimed));

        Assert.True(outcome.IsSuccess, outcome.Error?.Kind.ToString());
        Assert.Equal("GAMDL", outcome.Value!.Source);
        Assert.Equal(ProviderLyricsFormat.LineTimed, outcome.Value.Format);
        Assert.Equal("[00:01.00]Fixture lyrics\n", outcome.Value.Content);
        Assert.DoesNotContain(gateway.Requests, uri =>
            uri.AbsolutePath.StartsWith("/api/download/", StringComparison.Ordinal) ||
            uri.AbsolutePath.StartsWith("/api/stream/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Lyrics_PreservesTtmlWordSpansFromGateway()
    {
        var gateway = new GatewayHandler([], "audio/flac")
        {
            AdvertiseLyrics = true,
            LyricsPayload = System.Text.Json.JsonSerializer.Serialize(new
            {
                source = "GAMDL",
                format = "TTML",
                content = """
                    <tt xmlns="http://www.w3.org/ns/ttml" xmlns:ttm="http://www.w3.org/ns/ttml#metadata"
                        xmlns:itunes="http://music.apple.com/lyric-ttml-internal" itunes:timing="Word" xml:space="preserve">
                      <body><div><p begin="0:01.000" end="0:03.000"><span begin="0:01.000" end="0:01.400">Sample </span><span begin="0:01.400" end="0:01.700">sun</span><span begin="0:01.700" end="0:02.000">shine</span><span ttm:role="x-bg" begin="0:01.500" end="0:02.800"><span begin="0:01.500" end="0:02.000">Soft </span><span begin="0:02.000" end="0:02.800">echo</span></span></p></div></body>
                    </tt>
                    """
            })
        };
        var settings = new AppleDownloadSettings { BaseUrl = "https://gateway.test/" };
        using var client = new HttpClient(gateway);
        var adapter = new AppleDownloadLyricsCapabilityAdapter(client, settings,
            new AppleDownloadEndpointDiscovery(new StaticClientFactory(client), Options.Create(settings)), AppleProviderTestFactory.Client());
        var value = (await adapter.FetchLyricsAsync(Context(Guid.CreateVersion7()), new(Guid.CreateVersion7(),
            new(AppleDownloadCapabilityAdapter.StableProviderId, ProviderResourceKind.Track, "103")))).RequireValue();
        Assert.Equal("GAMDL", value.Source);
        Assert.Equal(ProviderLyricsFormat.WordTimed, value.Format);
        var line = Assert.Single(value.TimedLines!);
        Assert.Equal(5, line.Segments!.Count);
        Assert.Equal(TimeSpan.FromMilliseconds(1400), line.Segments[1].Start);
        Assert.Equal(TimeSpan.FromMilliseconds(300), line.Segments[1].Duration);
        Assert.True(line.Segments[3].IsBackground);
        var lyrics = new LyricsInfo { Source = "apple", SyncedLyrics = value.Content, TimedLines = value.TimedLines };
        var rich = RichLyricsMapper.Map(lyrics)!;
        Assert.Equal("word", rich.Format);
        var lead = Assert.Single(rich.Lines, item => item.Part == "lead");
        Assert.Equal("Sample sunshine", lead.Text);
        Assert.Equal(new long[] { 1000, 1400, 1700 }, lead.Words.Select(word => word.StartMs));
        Assert.Equal(new long?[] { 1400, 1700, 2000 }, lead.Words.Select(word => word.EndMs));
        var background = Assert.Single(rich.Lines, item => item.Part == "background");
        Assert.Equal("Soft echo", background.Text);
        Assert.Equal(new long[] { 1500, 2000 }, background.Words.Select(word => word.StartMs));
        var score = LyricsQuality.Evaluate(lyrics, new Song { Duration = 3 })!;
        Assert.Contains("synced_words", score.Reasons);
        Assert.Contains("duration_fits", score.Reasons);
        Assert.True(score.Score > LyricsQuality.Evaluate(new LyricsInfo { SyncedLyrics = "[00:01]Sample sunshine" }, new Song())!.Score);
        Assert.False(LyricsQuality.CanImprove("apple", 0, score.Score, 0, new Song { Duration = 3 }));
    }

    [Fact]
    public async Task Lyrics_MissingCachedArtifactDoesNotTriggerMediaDownload()
    {
        var gateway = new GatewayHandler([], "audio/flac")
        {
            AdvertiseLyrics = true,
            MissingLyrics = true
        };
        var settings = new AppleDownloadSettings { BaseUrl = "https://gateway.test/" };
        var client = new HttpClient(gateway);
        var discovery = new AppleDownloadEndpointDiscovery(
            new StaticClientFactory(client), Options.Create(settings));
        var adapter = new AppleDownloadLyricsCapabilityAdapter(client, settings, discovery, AppleProviderTestFactory.Client());
        var track = new ProviderExternalResourceId(
            AppleDownloadCapabilityAdapter.StableProviderId, ProviderResourceKind.Track, "404");

        var outcome = await adapter.FetchLyricsAsync(
            Context(Guid.CreateVersion7()),
            new(Guid.CreateVersion7(), track, preferredFormat: ProviderLyricsFormat.LineTimed));

        Assert.True(outcome.IsSuccess, outcome.Error?.Kind.ToString());
        Assert.Equal(ProviderLyricsAvailabilityState.Unavailable, outcome.Value!.Availability);
        Assert.DoesNotContain(gateway.Requests, uri =>
            uri.AbsolutePath.StartsWith("/api/download/", StringComparison.Ordinal) ||
            uri.AbsolutePath.StartsWith("/api/stream/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Lyrics_CacheOnlyReturnsUnavailableWithoutGatewayDiscovery()
    {
        var discovery = new CountingDiscovery();
        var settings = new AppleDownloadSettings { BaseUrl = "https://gateway.test/" };
        var gateway = new GatewayHandler([], "audio/flac") { AdvertiseLyrics = true };
        var client = new HttpClient(gateway);
        var adapter = new AppleDownloadLyricsCapabilityAdapter(client, settings, discovery, AppleProviderTestFactory.Client());
        var source = (IInternalLyricsCapability)adapter;
        var result = await source.FetchAsync(Context(Guid.CreateVersion7()), new(
            Guid.CreateVersion7(), new("apple-musickit", ProviderResourceKind.Track, "103")), new(
            LyricsCompletionMode.CacheOnly, await source.CaptureSourceAsync(default)));

        Assert.True(result.IsSuccess);
        Assert.Equal(ProviderLyricsAvailabilityState.Unavailable, result.Value!.Availability);
        Assert.Equal(0, discovery.Calls);
        Assert.Empty(gateway.Requests);
    }

    [Fact]
    public async Task Lyrics_SharedLookupChecksGatewayCapabilitiesOnce()
    {
        var discovery = new CountingDiscovery();
        var adapter = new AppleDownloadLyricsCapabilityAdapter(new HttpClient(new GatewayHandler([], "audio/flac")),
            new AppleDownloadSettings { BaseUrl = "https://gateway.test/" }, discovery, AppleProviderTestFactory.Client());
        var source = (IInternalLyricsCapability)adapter;
        var snapshot = new LyricsExecutionSnapshot();
        var context = Context(Guid.CreateVersion7());
        var request = new ProviderLyricsRequest(Guid.CreateVersion7(), new("apple-musickit", ProviderResourceKind.Track, "103"));
        var execution = new LyricsExecution(LyricsCompletionMode.OwnedAutomatic, await source.CaptureSourceAsync(default), snapshot);
        await Task.WhenAll(source.FetchAsync(context, request, execution), source.FetchAsync(context, request, execution));
        Assert.Equal(1, discovery.Calls);
    }

    [Fact]
    public async Task Lyrics_CacheOnlyReturnsStoredContentWithoutGatewayDiscovery()
    {
        var cached = new ProviderLyricsResult(ProviderLyricsAvailabilityState.Available, "GAMDL", ProviderLyricsFormat.LineTimed, "[00:01]Stored words");
        var cache = new Moq.Mock<allstarr.Core.Caching.IApplicationCache>(Moq.MockBehavior.Strict);
        cache.Setup(item => item.GetAsync<ProviderLyricsResult>(Moq.It.IsAny<string>())).ReturnsAsync(cached);
        var discovery = new CountingDiscovery();
        var adapter = new AppleDownloadLyricsCapabilityAdapter(new HttpClient(new GatewayHandler([], "audio/flac")),
            new AppleDownloadSettings { BaseUrl = "https://gateway.test/" }, discovery, AppleProviderTestFactory.Client(), cache.Object);
        var source = (IInternalLyricsCapability)adapter;
        var result = await source.FetchAsync(Context(Guid.CreateVersion7()), new(
            Guid.CreateVersion7(), new("apple-musickit", ProviderResourceKind.Track, "103")), new(
            LyricsCompletionMode.CacheOnly, await source.CaptureSourceAsync(default)));
        Assert.Same(cached, result.RequireValue());
        Assert.Equal(0, discovery.Calls);
        cache.Verify(item => item.GetAsync<ProviderLyricsResult>(Moq.It.IsAny<string>()), Moq.Times.Once);
        cache.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Lyrics_CompletedLookupWarmsTheExistingCache()
    {
        allstarr.Core.Caching.CacheExtensions.InitializeCacheSettings(Mock.Of<IServiceProvider>());
        var entries = new Dictionary<string, ProviderLyricsResult>();
        var cache = new Mock<allstarr.Core.Caching.IApplicationCache>(MockBehavior.Strict);
        cache.Setup(item => item.GetAsync<ProviderLyricsResult>(It.IsAny<string>()))
            .Returns<string>(key => Task.FromResult(entries.GetValueOrDefault(key)));
        cache.Setup(item => item.SetAsync(It.IsAny<string>(), It.IsAny<ProviderLyricsResult>(), It.IsAny<TimeSpan?>()))
            .Callback<string, ProviderLyricsResult, TimeSpan?>((key, result, _) => entries[key] = result).ReturnsAsync(true);
        var handler = new GatewayHandler([], "audio/flac") { AdvertiseLyrics = true };
        using var http = new HttpClient(handler);
        var settings = new AppleDownloadSettings { BaseUrl = "https://gateway.test/" };
        var discovery = new AppleDownloadEndpointDiscovery(new StaticClientFactory(http), Options.Create(settings));
        var adapter = new AppleDownloadLyricsCapabilityAdapter(http, settings, discovery, AppleProviderTestFactory.Client(), cache.Object);
        var context = Context(Guid.CreateVersion7());
        var request = new ProviderLyricsRequest(Guid.CreateVersion7(), new("apple-musickit", ProviderResourceKind.Track, "103"));
        var completed = await adapter.FetchLyricsAsync(context, request);
        Assert.True(completed.IsSuccess, completed.Error?.Kind.ToString());
        Assert.Equal("[00:01.00]Fixture lyrics\n", completed.RequireValue().Content);
        cache.Verify(item => item.SetAsync(It.IsAny<string>(), It.IsAny<ProviderLyricsResult>(), It.IsAny<TimeSpan?>()), Times.Once);
        var calls = handler.Requests.Count;
        var restarted = new AppleDownloadLyricsCapabilityAdapter(http, settings, discovery, AppleProviderTestFactory.Client(), cache.Object);
        var source = (IInternalLyricsCapability)restarted;
        var replay = await source.FetchAsync(context, request, new(LyricsCompletionMode.CacheOnly, await source.CaptureSourceAsync(default)));
        Assert.Equal("[00:01.00]Fixture lyrics\n", replay.RequireValue().Content);
        Assert.Equal(calls, handler.Requests.Count);
        Assert.Single(entries);
        Assert.True((await restarted.FetchLyricsAsync(context, request with { Refresh = true })).IsSuccess);
        Assert.True(handler.Requests.Count > calls);
        Assert.Single(entries);
    }

    private static ProviderExecutionContext Context(Guid user) => new(
        new ProviderActorContext(ProviderActorKind.User, user,
            new ProviderBackendPrincipal("jellyfin", "primary", "user")),
        AppleDownloadCapabilityAdapter.StableProviderId,
        account: new(Guid.Parse("11111111-1111-1111-1111-111111111111"), AppleMusicClient.ProviderId, ProviderAccountScope.Personal, 1, ownerUserId: user, secretReferenceId: Guid.NewGuid()),
        new ProviderExecutionPolicy(
            new ProviderQualityPolicy(ProviderAudioQuality.Any, ProviderAudioQuality.HighResolution, true),
            ProviderExplicitContentPolicy.Allow,
            allowFallback: true,
            allowSharedAccount: false,
            allowManagedDownloads: true,
            [AppleDownloadCapabilityAdapter.StableProviderId]),
        "download-test",
        "correlation-test",
        DateTimeOffset.UtcNow.AddMinutes(1),
        CancellationToken.None,
        "favorite:test");

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
    }

    private sealed class CountingDiscovery : IAppleDownloadEndpointDiscovery
    {
        public int Calls { get; private set; }

        public Task<AppleDownloadEndpointSnapshot> DiscoverAsync(CancellationToken cancellationToken = default)
        {
            Calls++;
            return Task.FromResult(new AppleDownloadEndpointSnapshot(
                AppleDownloadEndpointState.Available, null, "2.0", true,
                [new("synced-lyrics-artifact", AppleDownloadCapabilityState.Available)]));
        }
    }

    private sealed class StaticClientFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class GatewayHandler(byte[] audio, string contentType) : HttpMessageHandler
    {
        public bool AdvertiseDownload { get; init; } = true;
        public bool AdvertiseStream { get; init; } = true;
        public bool AdvertiseAudioFile { get; init; }
        public HttpStatusCode AudioStatus { get; init; } = HttpStatusCode.OK;
        public string? AudioError { get; init; }
        public string? DownloadError { get; init; }
        public Stream? AudioSource { get; init; }
        public string? AudioRange { get; private set; }
        public bool AdvertiseLyrics { get; init; }
        public bool MissingLyrics { get; init; }
        public string? LyricsPayload { get; init; }
        public List<Uri> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add(request.RequestUri!);
            var path = request.RequestUri!.AbsolutePath;
            HttpResponseMessage response = path switch
            {
                "/api/capabilities" => Json($$"""
                    {"sidecarApiVersion":"2.0","capabilities":[
                      {"id":"metadata-search-song","state":"supported"},
                      {"id":"metadata-song","state":"supported"}
                      {{(AdvertiseStream ? ",{\"id\":\"stream-audio-song\",\"state\":\"supported\"}" : string.Empty)}}
                      {{(AdvertiseAudioFile ? ",{\"id\":\"audio-file\",\"state\":\"supported\"}" : string.Empty)}}
                      {{(AdvertiseDownload ? ",{\"id\":\"download-audio-song\",\"state\":\"supported\"}" : string.Empty)}}
                      {{(AdvertiseLyrics ? ",{\"id\":\"synced-lyrics-artifact\",\"state\":\"supported\"}" : string.Empty)}}
                    ]}
                    """),
                "/api/health" => Json("{\"staged\":true,\"daemon_running\":true,\"wrapper_healthy\":true,\"logged_in\":true}"),
                "/api/me" => Json("{\"authenticated\":true}"),
                _ when path.StartsWith("/api/download/", StringComparison.Ordinal) && DownloadError == "timeout" =>
                    throw new TaskCanceledException("The request timed out.", new TimeoutException()),
                _ when path.StartsWith("/api/download/", StringComparison.Ordinal) => DownloadError == null ? Audio()
                    : new(HttpStatusCode.BadGateway)
                    {
                        Content = new StringContent($$"""{"detail":"{{DownloadError}}"}""", Encoding.UTF8, "application/json")
                    },
                _ when path.StartsWith("/api/stream/", StringComparison.Ordinal) => Audio(),
                _ when path.StartsWith("/api/audio/", StringComparison.Ordinal) => AudioFile(request),
                _ when path.StartsWith("/api/lyrics/", StringComparison.Ordinal) => MissingLyrics
                    ? new(HttpStatusCode.NotFound)
                    : Json(LyricsPayload ?? "{\"source\":\"GAMDL\",\"format\":\"LineTimed\",\"content\":\"[00:01.00]Fixture lyrics\\n\"}"),
                _ => new(HttpStatusCode.NotFound)
            };
            response.RequestMessage = request;
            return Task.FromResult(response);
        }

        private HttpResponseMessage Audio()
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = AudioSource == null ? new ByteArrayContent(audio) : new StreamContent(AudioSource)
            };
            if (AudioSource != null) response.Headers.TransferEncodingChunked = true;
            response.Content.Headers.ContentType = new(contentType);
            return response;
        }

        private HttpResponseMessage AudioFile(HttpRequestMessage request)
        {
            AudioRange = request.Headers.Range?.ToString();
            if (AudioError != null)
            {
                var failure = Json($$"""{"detail":"{{AudioError}}"}""");
                failure.StatusCode = AudioStatus;
                return failure;
            }
            var response = Audio();
            if (request.Headers.Range != null)
            {
                response.StatusCode = HttpStatusCode.PartialContent;
                response.Content.Headers.ContentRange = new(4, 9, audio.Length);
            }
            return response;
        }

        private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
    }

    private sealed class UnbufferedAudio(byte[] bytes) : MemoryStream(bytes)
    {
        public bool ReadStarted { get; private set; }
        public override bool CanSeek => false;
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            ReadStarted = true;
            return base.ReadAsync(buffer, cancellationToken);
        }
        public override Task CopyToAsync(Stream destination, int bufferSize, CancellationToken cancellationToken)
        {
            ReadStarted = true;
            return base.CopyToAsync(destination, bufferSize, cancellationToken);
        }
    }

    private sealed class MemoryStore : IProviderDownloadArtifactStore
    {
        public List<ProviderDownloadWorkspaceEntity> Workspaces { get; } = [];
        public List<ProviderDownloadArtifactEntity> Artifacts { get; } = [];
        public Task<ProviderDownloadWorkspaceEntity> CreateWorkspaceAsync(ProviderDownloadWorkspaceEntity value, CancellationToken token)
        {
            var existing = Workspaces.SingleOrDefault(item => item.WorkspaceId == value.WorkspaceId);
            if (existing != null) return Task.FromResult(existing);
            Workspaces.Add(value);
            return Task.FromResult(value);
        }
        public Task<ProviderDownloadWorkspaceEntity?> GetWorkspaceAsync(string id, CancellationToken token) =>
            Task.FromResult(Workspaces.SingleOrDefault(item => item.WorkspaceId == id));
        public Task<ProviderDownloadArtifactEntity> AddVerifiedAsync(ProviderDownloadArtifactEntity value, CancellationToken token)
        {
            var existing = Artifacts.SingleOrDefault(item =>
                item.WorkspaceRecordId == value.WorkspaceRecordId && item.ProviderArtifactId == value.ProviderArtifactId);
            if (existing != null) return Task.FromResult(existing);
            Artifacts.Add(value);
            return Task.FromResult(value);
        }
        public Task<ProviderDownloadArtifactEntity?> FindByJobAsync(Guid jobId, string provider, CancellationToken token) =>
            Task.FromResult(Artifacts.SingleOrDefault(item =>
                item.DurableJobId == jobId && item.ProviderId == provider));
        public Task<bool> SupersedeAsync(VerifiedProviderDownloadArtifact expected, long revision, int attempt,
            DateTimeOffset now, CancellationToken token) => Task.FromResult(false);
        public Task<IReadOnlyList<ProviderDownloadWorkspaceEntity>> FindDiscardableWorkspacesAsync(Guid owner,
            Guid job, string? provider, CancellationToken token, ProviderDownloadWorkspaceRequest? legacyWorkspace = null) =>
            Task.FromResult<IReadOnlyList<ProviderDownloadWorkspaceEntity>>([]);
        public Task MarkPlacedAsync(Guid id, Guid managedId, CancellationToken token) => Task.CompletedTask;
    }
}
