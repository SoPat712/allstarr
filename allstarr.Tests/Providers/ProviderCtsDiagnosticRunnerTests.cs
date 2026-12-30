using allstarr.Providers.Spotify;
using allstarr.Providers.Qobuz;
using allstarr.Providers.Deezer;
using allstarr.Providers.Apple;
using allstarr.Core.Playback;
using allstarr.Core.Providers;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using allstarr.Providers.Contracts;
using allstarr.Core.Health;
using allstarr.Core.Storage;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace allstarr.Tests;

public sealed class ProviderCtsDiagnosticRunnerTests
{
    [Fact]
    public async Task MeasureLocalConversionSaturationIsNeutralAndDoesNotRetryAnotherSample()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        var health = new ProviderRuntimeHealth();
        var attempts = 0;
        var streaming = new Mock<IProviderStreamingCapability>();
        streaming.SetupGet(item => item.ProviderId).Returns("fixture");
        streaming.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Streaming);
        streaming.Setup(item => item.GetStreamLeaseAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderStreamLeaseRequest>()))
            .Returns(() =>
            {
                attempts++;
                return Task.FromResult(ProviderOutcome<ProviderStreamLease>.Failure(ProviderError.LocalCapacity()));
            });
        var metadata = new Mock<IProviderMetadataCapability>();
        metadata.Setup(item => item.SearchTracksAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()))
            .ReturnsAsync(ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Success(new("fixture",
                [new(new("fixture", ProviderResourceKind.Track, "sample"), "Song", [new("Artist")])])));
        var registry = AccountFreeRegistry("fixture", ObservedProviderCapabilities.Wrap(streaming.Object, health), metadata.Object);
        using var selector = new ProviderCtsTrackSelector(new TestDbContextFactory(database.Options));
        var runner = new ProviderCtsDiagnosticRunner(registry.Object, Mock.Of<IProviderRouteAccountResolver>(), selector, health);
        var result = await runner.MeasureAsync(Actor(), "fixture", null, ProviderAudioQuality.Any, "local-capacity");
        Assert.False(result.Succeeded);
        Assert.Equal(503, result.StatusCode);
        Assert.Equal(LocalCapacityException.Code, result.ReasonCode);
        Assert.Equal(5, result.RetryAfterSeconds);
        Assert.Equal(1, attempts);
        Assert.Null(health.Get(ProviderRuntimeStatusKey.CreateAccountFree("fixture", "streaming")));
        Assert.False(health.GetRouteStatus("fixture", null, ProviderCapabilityKind.Streaming).CircuitOpen);
    }

    [Fact]
    public async Task Measure_AServiceThatSaysToWaitIsNotAskedForAnotherSong()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        var attempts = 0;
        var health = new ProviderRuntimeHealth();
        var streaming = new Mock<IProviderStreamingCapability>();
        streaming.Setup(item => item.GetStreamLeaseAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderStreamLeaseRequest>()))
            .Returns(() =>
            {
                attempts++;
                return Task.FromResult(ProviderOutcome<ProviderStreamLease>.Failure(new(ProviderErrorKind.RateLimited, TimeSpan.FromMinutes(5))));
            });
        var metadata = new Mock<IProviderMetadataCapability>();
        metadata.Setup(item => item.SearchTracksAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()))
            .ReturnsAsync(ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Success(new("fixture", Enumerable.Range(1, 3)
                .Select(i => new ProviderTrackMetadata(new("fixture", ProviderResourceKind.Track, $"song-{i}"), "Song", [new("Artist")])).ToArray())));
        var registry = AccountFreeRegistry("fixture", streaming.Object, metadata.Object);
        using var selector = new ProviderCtsTrackSelector(new TestDbContextFactory(database.Options));
        var runner = new ProviderCtsDiagnosticRunner(registry.Object, Mock.Of<IProviderRouteAccountResolver>(), selector, health);
        var result = await runner.MeasureAsync(Actor(), "fixture", null, ProviderAudioQuality.Any, "asked-to-wait");
        Assert.Equal(1, attempts);
        Assert.Equal(nameof(ProviderErrorKind.RateLimited), result.ReasonCode);
        Assert.True(health.GetRouteStatus("fixture", null, ProviderCapabilityKind.Streaming).CircuitOpen);
    }

    [Fact]
    public async Task Measure_OneFailedSampleCannotOpenACircuitThroughPassiveObservation()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        var attempts = 0;
        var health = new ProviderRuntimeHealth();
        var streaming = new Mock<IProviderStreamingCapability>();
        streaming.SetupGet(item => item.ProviderId).Returns("fixture");
        streaming.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Streaming);
        streaming.Setup(item => item.GetStreamLeaseAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderStreamLeaseRequest>()))
            .Returns(() => Task.FromResult(ProviderOutcome<ProviderStreamLease>.Failure(++attempts == 1
                ? new(ProviderErrorKind.TransientFailure) : new(ProviderErrorKind.NotFound))));
        var metadata = new Mock<IProviderMetadataCapability>();
        metadata.Setup(item => item.SearchTracksAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()))
            .ReturnsAsync(ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Success(new("fixture", Enumerable.Range(1, 3)
                .Select(i => new ProviderTrackMetadata(new("fixture", ProviderResourceKind.Track, $"song-{i}"), "Song", [new("Artist")])).ToArray())));
        var registry = AccountFreeRegistry("fixture", ObservedProviderCapabilities.Wrap(streaming.Object, health), metadata.Object);
        using var selector = new ProviderCtsTrackSelector(new TestDbContextFactory(database.Options));
        var runner = new ProviderCtsDiagnosticRunner(registry.Object, Mock.Of<IProviderRouteAccountResolver>(), selector, health);
        var result = await runner.MeasureAsync(Actor(), "fixture", null, ProviderAudioQuality.Any, "sample-observation");
        Assert.Equal("sample-unavailable", result.ReasonCode);
        Assert.Equal(3, attempts);
        Assert.Null(health.Get(ProviderRuntimeStatusKey.CreateAccountFree("fixture", "streaming")));
        Assert.False(health.GetRouteStatus("fixture", null, ProviderCapabilityKind.Streaming).CircuitOpen);
    }

    [Fact]
    public async Task Measure_DiscoveryHasRoomAfterCuratedSearchResultsAreAllRemoved()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        var searches = 0;
        var attempts = 0;
        var metadata = new Mock<IProviderMetadataCapability>();
        metadata.Setup(item => item.SearchTracksAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()))
            .Returns(() =>
            {
                var batch = ++searches;
                return Task.FromResult(ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Success(new("fixture",
                    Enumerable.Range(1, 3).Select(i => new ProviderTrackMetadata(
                        new("fixture", ProviderResourceKind.Track, $"batch-{batch}-{i}"), "Song", [new("Artist")])).ToArray())));
            });
        var streaming = new Mock<IProviderStreamingCapability>();
        streaming.Setup(item => item.GetStreamLeaseAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderStreamLeaseRequest>()))
            .Returns(() =>
            {
                attempts++;
                return Task.FromResult(ProviderOutcome<ProviderStreamLease>.Success(new("lease", new Uri("https://media.example.test/song"),
                    DateTimeOffset.UtcNow.AddMinutes(1), false, false, new("audio/aac", "aac", "aac"),
                    ProviderStreamRetryBehavior.DoNotRetry, (_, _) => Task.FromResult(new HttpResponseMessage(
                        searches <= 8 ? HttpStatusCode.NotFound : HttpStatusCode.OK)
                    { Content = new ByteArrayContent([1, 2, 3, 4]) }))));
            });
        var registry = AccountFreeRegistry("fixture", streaming.Object, metadata.Object);
        using var selector = new ProviderCtsTrackSelector(new TestDbContextFactory(database.Options));
        var runner = new ProviderCtsDiagnosticRunner(registry.Object, Mock.Of<IProviderRouteAccountResolver>(), selector, Mock.Of<IProviderOutcomeObserver>());
        var result = await runner.MeasureAsync(Actor(), "fixture", null, ProviderAudioQuality.Any, "fresh-sample");
        Assert.True(result.Succeeded);
        Assert.Equal(9, searches);
        Assert.Equal(25, attempts);
    }

    [Fact]
    public async Task Measure_LastWorkingSampleTakesPriorityOverStoredCorpusRotation()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        await using (var db = new AllstarrDbContext(database.Options))
        {
            var user = Guid.CreateVersion7();
            db.Users.Add(new() { Id = user, BackendType = "fixture", BackendInstanceId = "fixture", BackendPrincipalId = "listener" });
            for (var i = 0; i < 3; i++)
            {
                var recording = Guid.CreateVersion7();
                db.CanonicalRecordings.Add(new() { Id = recording, CreatedByUserId = user, Title = "Song", Revision = 1 });
                db.ProviderTrackIdentities.Add(new()
                {
                    Id = Guid.CreateVersion7(),
                    CanonicalRecordingId = recording,
                    ProviderId = "fixture",
                    ResourceKind = ProviderResourceKind.Track,
                    Scope = ProviderIdentityScope.Catalog,
                    ExternalId = $"stored-{i}",
                    ExternalIdHash = new string((char)('a' + i), 64),
                    Verification = ProviderIdentityVerification.Verified,
                    VerificationMethod = "fixture",
                    DecisionVersion = 1,
                    Revision = 1
                });
            }
            await db.SaveChangesAsync();
        }
        var attempts = new List<string>();
        var streaming = new Mock<IProviderStreamingCapability>();
        streaming.Setup(item => item.GetStreamLeaseAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderStreamLeaseRequest>()))
            .Returns((ProviderExecutionContext _, ProviderStreamLeaseRequest request) =>
            {
                attempts.Add(request.TrackId.Value);
                return Task.FromResult(ProviderOutcome<ProviderStreamLease>.Success(new("lease", new Uri("https://media.example.test/song"),
                    DateTimeOffset.UtcNow.AddMinutes(1), false, false, new("audio/aac", "aac", "aac"),
                    ProviderStreamRetryBehavior.DoNotRetry, (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                    { Content = new ByteArrayContent([1, 2, 3, 4]) }))));
            });
        var registry = AccountFreeRegistry("fixture", streaming.Object, Mock.Of<IProviderMetadataCapability>(MockBehavior.Strict));
        using var selector = new ProviderCtsTrackSelector(new TestDbContextFactory(database.Options));
        var runner = new ProviderCtsDiagnosticRunner(registry.Object, Mock.Of<IProviderRouteAccountResolver>(), selector, Mock.Of<IProviderOutcomeObserver>());
        for (var i = 0; i < 3; i++)
            Assert.True((await runner.MeasureAsync(Actor(), "fixture", null, ProviderAudioQuality.Any, "cached-sample")).Succeeded);
        Assert.Equal(3, attempts.Count);
        Assert.Single(attempts.Distinct());
    }

    [Fact]
    public async Task Measure_SelectionDeadlineAfterMissingSamplesStaysNeutral()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<ProviderOutcome<ProviderPage<ProviderTrackMetadata>>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var metadata = new Mock<IProviderMetadataCapability>();
        metadata.Setup(item => item.SearchTracksAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()))
            .Returns(() =>
            {
                if (++calls == 1) return Task.FromResult(ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Success(new("fixture", [])));
                entered.TrySetResult();
                return release.Task;
            });
        var registry = AccountFreeRegistry("fixture", Mock.Of<IProviderStreamingCapability>(), metadata.Object);
        using var selector = new ProviderCtsTrackSelector(new TestDbContextFactory(database.Options));
        var health = new ProviderRuntimeHealth();
        var runner = new ProviderCtsDiagnosticRunner(registry.Object, Mock.Of<IProviderRouteAccountResolver>(), selector, health, timeProvider: clock);
        var pending = runner.MeasureAsync(Actor(), "fixture", null, ProviderAudioQuality.Any, "selection-deadline");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        clock.Advance(TimeSpan.FromSeconds(30));
        try
        {
            var result = await pending.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal("sample-unavailable", result.ReasonCode);
            Assert.Null(health.Get(ProviderRuntimeStatusKey.CreateAccountFree("fixture", "streaming")));
        }
        finally { release.TrySetResult(ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Success(new("fixture", []))); }
    }

    [Theory]
    [InlineData(404)]
    [InlineData(410)]
    public async Task Measure_ExplicitRemovedTrackDoesNotFailTheSource(int status)
    {
        var streaming = new Mock<IProviderStreamingCapability>();
        streaming.Setup(item => item.GetStreamLeaseAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderStreamLeaseRequest>()))
            .ReturnsAsync(ProviderOutcome<ProviderStreamLease>.Success(new("lease", new Uri("https://media.example.test/song"),
                DateTimeOffset.UtcNow.AddMinutes(1), false, false, new("audio/aac", "aac", "aac"), ProviderStreamRetryBehavior.DoNotRetry,
                (_, _) => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status)))));
        var registry = AccountFreeRegistry("fixture", streaming.Object, Mock.Of<IProviderMetadataCapability>());
        using var selector = new ProviderCtsTrackSelector(Mock.Of<IDbContextFactory<AllstarrDbContext>>(MockBehavior.Strict));
        var health = new ProviderRuntimeHealth();
        var runner = new ProviderCtsDiagnosticRunner(registry.Object, Mock.Of<IProviderRouteAccountResolver>(), selector, health);
        var result = await runner.MeasureAsync(Actor(), "fixture", null, ProviderAudioQuality.Any, "removed-track", "song");
        Assert.False(result.Succeeded);
        Assert.Equal($"http-{status}", result.ReasonCode);
        Assert.Null(health.Get(ProviderRuntimeStatusKey.CreateAccountFree("fixture", "streaming")));
    }

    [Theory]
    [InlineData("missing", true, 2, null)]
    [InlineData("outage", false, 3, "http-503")]
    [InlineData("expired", false, 3, "expired-lease")]
    [InlineData("connection", true, 2, null)]
    [InlineData("connection-outage", false, 3, "endpoint-unreachable")]
    [InlineData("io-outage", false, 3, "endpoint-unreachable")]
    [InlineData("empty", false, 3, "empty-media-response")]
    public async Task Measure_AutomaticMediaRetriesDistinctSamplesBeforeReportingFailure(string response, bool succeeds, int attempts, string? reason)
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        var tried = new HashSet<string>();
        var streaming = new Mock<IProviderStreamingCapability>();
        streaming.Setup(item => item.GetStreamLeaseAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderStreamLeaseRequest>()))
            .Returns((ProviderExecutionContext _, ProviderStreamLeaseRequest request) =>
            {
                tried.Add(request.TrackId.Value);
                var missing = response == "missing" && tried.Count == 1;
                return Task.FromResult(ProviderOutcome<ProviderStreamLease>.Success(new("lease", new Uri("https://media.example.test/song"),
                    DateTimeOffset.UtcNow.AddMinutes(response == "expired" ? -1 : 1), false, false, new("audio/aac", "aac", "aac"),
                    ProviderStreamRetryBehavior.DoNotRetry, (_, _) => response switch
                    {
                        "connection" when tried.Count == 1 => throw new HttpRequestException(),
                        "connection-outage" => throw new HttpRequestException(),
                        "io-outage" => throw new IOException(),
                        _ => Task.FromResult(new HttpResponseMessage(
                        missing ? HttpStatusCode.NotFound : response == "outage" ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK)
                        { Content = new ByteArrayContent(response == "empty" ? [] : [1, 2, 3, 4]) })
                    })));
            });
        var metadata = new Mock<IProviderMetadataCapability>();
        metadata.Setup(item => item.SearchTracksAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()))
            .ReturnsAsync(ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Success(new("fixture", Enumerable.Range(1, 3)
                .Select(index => new ProviderTrackMetadata(new("fixture", ProviderResourceKind.Track, $"sample-{index}"), "Song", [new("Artist")])).ToArray())));
        var registry = AccountFreeRegistry("fixture", streaming.Object, metadata.Object);
        using var selector = new ProviderCtsTrackSelector(new TestDbContextFactory(database.Options));
        var runner = new ProviderCtsDiagnosticRunner(registry.Object, Mock.Of<IProviderRouteAccountResolver>(), selector, Mock.Of<IProviderOutcomeObserver>());
        var result = await runner.MeasureAsync(Actor(), "fixture", null, ProviderAudioQuality.Any, "media-samples");
        Assert.Equal(succeeds, result.Succeeded);
        Assert.Equal(reason, result.ReasonCode);
        Assert.Equal(attempts, tried.Count);
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(false, true, true)]
    [InlineData(false, true, false)]
    public async Task Measure_RecordsDownloadProofOnlyAfterSuccessfulDownloadBackedMedia(bool downloads, bool sameFile, bool succeeds)
    {
        // A built-in source plays the file a download would fetch; an extension downloads what it plays.
        var downloadBacked = downloads || sameFile;
        await using var database = await SqliteTestDatabase.CreateAsync();
        var factory = new TestDbContextFactory(database.Options);
        var streaming = new Mock<IProviderStreamingCapability>();
        if (downloads) streaming.As<IProviderDownloadStreamingCapability>();
        streaming.SetupGet(item => item.ProviderId).Returns("fixture");
        streaming.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Streaming);
        var download = new Mock<IProviderDownloadCapability>();
        download.SetupGet(item => item.ProviderId).Returns("fixture");
        download.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Download);
        var lease = new ProviderStreamLease("lease", new Uri("https://media.example.test/track"),
            DateTimeOffset.UtcNow.AddMinutes(1), false, false, new("audio/flac", "flac", "flac"),
            ProviderStreamRetryBehavior.DoNotRetry, (_, _) => Task.FromResult(new HttpResponseMessage(
                succeeds ? HttpStatusCode.OK : HttpStatusCode.ServiceUnavailable)
            { Content = new ByteArrayContent([102, 76, 97, 67]) }))
        { ProvesDownload = sameFile };
        streaming.Setup(item => item.GetStreamLeaseAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderStreamLeaseRequest>()))
            .ReturnsAsync(ProviderOutcome<ProviderStreamLease>.Success(lease));
        var descriptor = new ProviderDescriptor("fixture", "Fixture", "Fixture", ProviderOrigin.Extension, "1", "1",
            [new(ProviderCapabilityKind.Streaming, ProviderCapabilitySupportState.Supported, ProviderAccountRequirement.None,
                "1", ["getStreamLease", "probeStream"]), new(ProviderCapabilityKind.Download, ProviderCapabilitySupportState.Supported,
                ProviderAccountRequirement.None, "1", ["download", "checkAvailability"])], new(), entryPoint: "index.js");
        var registry = new ProviderRegistry([new(descriptor, [streaming.Object, download.Object])]);
        await using var services = new ServiceCollection().AddSingleton<IProviderRegistry>(registry).BuildServiceProvider();
        var health = new ProviderRuntimeHealth();
        var status = new ProviderStatusManager(new ConfigurationBuilder().Build(), Mock.Of<IHttpClientFactory>(),
            NullLogger<ProviderStatusManager>.Instance, Options.Create(new SpotifyApiSettings()),
            Options.Create(new AppleDownloadSettings()), Options.Create(new DeezerSettings()), Options.Create(new QobuzSettings()),
            health: health, services: services);
        using var selector = new ProviderCtsTrackSelector(factory);
        var runner = new ProviderCtsDiagnosticRunner(registry, Mock.Of<IProviderRouteAccountResolver>(),
            selector, health, factory, statusManager: status);

        var result = await runner.MeasureAsync(new(ProviderActorKind.SystemJob, null, durableJobId: Guid.NewGuid()),
            "fixture", null, ProviderAudioQuality.Any, "download-proof", "track");

        using var json = JsonDocument.Parse(JsonSerializer.Serialize(result));
        Assert.Equal(downloadBacked && succeeds, json.RootElement.GetProperty("DownloadVerified").GetBoolean());
        Assert.NotEqual(Guid.Empty, json.RootElement.GetProperty("MeasurementId").GetGuid());
        var current = status.GetAccountFreeStatus("fixture", "download");
        Assert.Equal(downloadBacked && succeeds ? ProviderHealthState.Healthy : ProviderHealthState.Unknown, current.Health);
        Assert.Equal(downloadBacked && succeeds ? result.MeasurementId : (Guid?)null, current.VerificationMeasurementId);
        // The displayed status shows the failed check; routing waits for sustained failures (below).
        Assert.Equal(succeeds ? ProviderHealthState.Healthy : ProviderHealthState.Degraded,
            status.GetAccountFreeStatus("fixture", "streaming").Health);
        if (!succeeds)
        {
            var key = ProviderRuntimeStatusKey.CreateAccountFree("fixture", "streaming");
            Assert.Equal(1, health.Get(key)!.ConsecutiveFailures);
            for (var attempt = 2; attempt <= 3; attempt++)
            {
                await runner.MeasureAsync(new(ProviderActorKind.SystemJob, null, durableJobId: Guid.NewGuid()),
                    "fixture", null, ProviderAudioQuality.Any, "download-proof", "track");
                Assert.Equal(attempt, health.Get(key)!.ConsecutiveFailures);
            }
            Assert.Equal(ProviderHealthState.Degraded, status.GetAccountFreeStatus("fixture", "streaming").Health);
        }
        var history = await new ProviderCheckHistory(factory, TimeProvider.System).ReadLatestAsync(default);
        Assert.Contains(history, item => item.Key.Capability == "streaming");
        if (downloadBacked && succeeds)
            Assert.Contains(history, item => item.Key.Capability == "download" && item.Status.VerificationMeasurementId == result.MeasurementId);
    }

    [Theory]
    [InlineData(ProviderErrorKind.RateLimited, "rate-limited")]
    [InlineData(ProviderErrorKind.TransientFailure, "transient-failure")]
    [InlineData(ProviderErrorKind.IncompatibleMedia, "container-conversion-failed")]
    [InlineData(ProviderErrorKind.CapabilityUnavailable, "media-tools-unavailable")]
    public async Task Measure_PreservesDownloadFailureCodes(ProviderErrorKind kind, string expected)
    {
        var streaming = new Mock<IProviderStreamingCapability>(MockBehavior.Strict);
        streaming.As<IProviderDownloadStreamingCapability>();
        var error = expected switch
        {
            "container-conversion-failed" => ProviderError.DownloadContainerConversionFailed(),
            "media-tools-unavailable" => ProviderError.DownloadMediaToolsUnavailable(),
            _ => new ProviderError(kind, kind == ProviderErrorKind.RateLimited ? TimeSpan.FromSeconds(30) : null)
        };
        streaming.Setup(item => item.GetStreamLeaseAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderStreamLeaseRequest>()))
            .ReturnsAsync(ProviderOutcome<ProviderStreamLease>.Failure(error));
        var registry = AccountFreeRegistry("fixture", streaming.Object, Mock.Of<IProviderMetadataCapability>(MockBehavior.Strict));
        using var selector = new ProviderCtsTrackSelector(Mock.Of<IDbContextFactory<AllstarrDbContext>>(MockBehavior.Strict));
        var health = new Mock<IProviderOutcomeObserver>(MockBehavior.Strict);
        health.Setup(item => item.Observe(It.IsAny<ProviderExecutionContext>(), ProviderCapabilityKind.Streaming,
            It.Is<ProviderError?>(failure => failure == error), It.IsAny<TimeSpan>()));
        var runner = new ProviderCtsDiagnosticRunner(registry.Object, Mock.Of<IProviderRouteAccountResolver>(MockBehavior.Strict),
            selector, health.Object);

        var result = await runner.MeasureAsync(Actor(), "fixture", null, ProviderAudioQuality.Any, "failure-code", "track");

        Assert.False(result.Succeeded);
        Assert.Equal(expected, result.ReasonCode);
        health.VerifyAll();
    }

    [Theory]
    [InlineData("spotiflac-jiosaavn", "Arijit Singh")]
    [InlineData("spotiflac-jiosaavn", "A. R. Rahman")]
    [InlineData("spotiflac-jiosaavn", "Shreya Ghoshal")]
    [InlineData("regional-jiosaavn", "Ilaiyaraaja")]
    [InlineData("jiosaavn", "Arijit Singh")]
    [InlineData("fixture", "Daft Punk")]
    public async Task Measure_ExhaustsCuratedRecordingsBeforeProviderDiscovery(string provider, string matchingQuery)
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        var queries = new List<string>();
        var metadata = new Mock<IProviderMetadataCapability>(MockBehavior.Strict);
        metadata.Setup(item => item.SearchTracksAsync(
                It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()))
            .Returns((ProviderExecutionContext _, ProviderMetadataSearchRequest request) =>
            {
                queries.Add(request.Query);
                return Task.FromResult(ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Success(new(provider,
                    request.Query == matchingQuery
                        ? [new ProviderTrackMetadata(new(provider, ProviderResourceKind.Track, "catalog-track"), "Song", [new("Artist")])]
                        : [])));
            });
        var lease = new ProviderStreamLease("lease", new Uri("https://media.example.test/track"),
            DateTimeOffset.UtcNow.AddMinutes(1), false, false, new("audio/aac", "aac", "aac"),
            ProviderStreamRetryBehavior.DoNotRetry, (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent([1, 2, 3, 4])
            }));
        var streaming = new Mock<IProviderStreamingCapability>(MockBehavior.Strict);
        streaming.Setup(item => item.GetStreamLeaseAsync(It.IsAny<ProviderExecutionContext>(),
                It.Is<ProviderStreamLeaseRequest>(request => request.TrackId.Value == "catalog-track")))
            .ReturnsAsync(ProviderOutcome<ProviderStreamLease>.Success(lease));
        var providers = AccountFreeRegistry(provider, streaming.Object, metadata.Object);
        using var selector = new ProviderCtsTrackSelector(new TestDbContextFactory(database.Options));
        var runner = new ProviderCtsDiagnosticRunner(providers.Object,
            Mock.Of<IProviderRouteAccountResolver>(MockBehavior.Strict), selector, Mock.Of<IProviderOutcomeObserver>());

        var result = await runner.MeasureAsync(Actor(), provider, null, ProviderAudioQuality.Any, "catalog-queries");

        Assert.True(result.Succeeded);
        Assert.Equal("search", result.SelectionMode);
        Assert.Equal(4, result.SampleBytes);
        var discovery = ProviderDiagnosticSamples.DiscoveryQueries(provider).ToArray();
        Assert.Equal(ProviderDiagnosticSamples.Recordings(provider).Select(item => item.Query.Trim())
            .Concat(discovery.Take(Array.IndexOf(discovery, matchingQuery) + 1)), queries);
        streaming.VerifyAll();
    }

    [Theory]
    [InlineData("bytes 0-9/100", 10, "byte-range")]
    [InlineData("bytes 0-9/*", 10, "sequential")]
    [InlineData("bytes 0-9/100", 9, "sequential")]
    [InlineData("items 0-9/100", 10, "sequential")]
    [InlineData("bytes */100", 10, "sequential")]
    [InlineData("invalid", 10, "sequential")]
    [InlineData("bytes 10-19/100", 10, "sequential")]
    [InlineData("bytes 0-8/100", 9, "sequential")]
    public void SeekRung_RequiresActualBytesAndKnownTotal(string contentRange, long length, string expected)
    {
        var result = new ProviderCtsDiagnosticResult
        {
            Succeeded = true,
            LeaseSupportsByteRanges = true,
            LeaseSupportsSeeking = false,
            UpstreamStatusCode = 206,
            RequestedRange = "bytes=0-9",
            ContentRange = contentRange,
            ContentLength = length
        };
        Assert.Equal(expected, result.SeekRung);
    }

    [Theory]
    [InlineData("honored")]
    [InlineData("ignored")]
    [InlineData("wrong-start")]
    [InlineData("wrong-end")]
    public async Task Measure_BoundsAndRedactsTheRecordedMediaSample(string rangeBehavior)
    {
        const int sampleLimit = 65_536;
        var userId = Guid.CreateVersion7();
        var accountId = Guid.CreateVersion7();
        var body = Enumerable.Range(0, 80_000).Select(value => (byte)(value % 251)).ToArray();
        string? observedRange = null;
        var media = new ProviderMediaFormat("audio/flac", "flac", "flac", 1_411_000, 44_100, 16, 2);
        var lease = new ProviderStreamLease(
            "lease",
            new Uri("https://media.example.test/track?signed=private-secret"),
            DateTimeOffset.UtcNow.AddMinutes(1),
            supportsByteRanges: true,
            supportsSeeking: true,
            media,
            ProviderStreamRetryBehavior.DoNotRetry,
            (request, _) =>
            {
                observedRange = request.Headers.Range?.ToString();
                var response = new HttpResponseMessage(rangeBehavior == "ignored" ? HttpStatusCode.OK : HttpStatusCode.PartialContent)
                {
                    Content = new ByteArrayContent(rangeBehavior == "ignored" ? body :
                        body[..(rangeBehavior == "wrong-end" ? sampleLimit - 1 : sampleLimit)])
                };
                response.Content.Headers.ContentType = new MediaTypeHeaderValue("audio/flac");
                response.Content.Headers.ContentRange = rangeBehavior switch
                {
                    "wrong-start" => new ContentRangeHeaderValue(1, sampleLimit, body.Length),
                    "wrong-end" => new ContentRangeHeaderValue(0, sampleLimit - 2, body.Length),
                    _ => new ContentRangeHeaderValue(0, sampleLimit - 1, body.Length)
                };
                response.Headers.AcceptRanges.Add("bytes");
                response.Headers.TryAddWithoutValidation("X-Cache", "HIT private-cache-node");
                return Task.FromResult(response);
            },
            qualityDowngradeReason: "The account tier limits this track to lossless audio.");
        var capability = new Mock<IProviderStreamingCapability>(MockBehavior.Strict);
        capability.Setup(item => item.GetStreamLeaseAsync(
                It.IsAny<ProviderExecutionContext>(),
                It.Is<ProviderStreamLeaseRequest>(request =>
                    request.TrackId.Value == "private-track-id" &&
                    request.RequestedQuality == ProviderAudioQuality.Lossless)))
            .ReturnsAsync(ProviderOutcome<ProviderStreamLease>.Success(lease));
        IProviderStreamingCapability? registered = capability.Object;
        var providers = new Mock<IProviderRegistry>(MockBehavior.Strict);
        providers.Setup(item => item.TryGetCapability<IProviderStreamingCapability>(
                "qobuz", ProviderCapabilityKind.Streaming, out registered))
            .Returns(true);
        providers.Setup(item => item.GetRequired("qobuz"))
            .Returns(Descriptor("qobuz", ProviderAccountRequirement.Required));
        var account = new ProviderAccountContext(
            accountId,
            "qobuz",
            ProviderAccountScope.Personal,
            revision: 1,
            ownerUserId: userId);
        var accounts = new Mock<IProviderRouteAccountResolver>(MockBehavior.Strict);
        accounts.Setup(item => item.ResolveAsync(
                It.Is<ProviderRouteAccountRequest>(request => request.RequestedAccountId == accountId),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProviderRouteAccountResolution(account, 1));
        var health = new Mock<IProviderOutcomeObserver>(MockBehavior.Strict);
        health.Setup(item => item.Observe(
            It.Is<ProviderExecutionContext>(context => context.ProviderId == "qobuz" && context.Account != null &&
                context.Account.AccountId == accountId && context.Account.Revision == 1),
            ProviderCapabilityKind.Streaming, It.IsAny<ProviderError?>(), It.IsAny<TimeSpan>()));
        if (!rangeBehavior.StartsWith("wrong-", StringComparison.Ordinal))
            health.Setup(item => item.ObservePlaybackStart(
                It.Is<ProviderExecutionContext>(context => context.Account != null && context.Account.AccountId == accountId && context.Account.Revision == 1),
                ProviderAudioQuality.Lossless, It.IsAny<TimeSpan>(), media));
        using var selector = new ProviderCtsTrackSelector(
            Mock.Of<IDbContextFactory<AllstarrDbContext>>(MockBehavior.Strict));
        var runner = new ProviderCtsDiagnosticRunner(
            providers.Object,
            accounts.Object,
            selector,
            health.Object);
        var actor = new ProviderActorContext(
            ProviderActorKind.User,
            userId,
            new ProviderBackendPrincipal("jellyfin", "fixture", "principal"));

        var result = await runner.MeasureAsync(
            actor,
            "qobuz",
            accountId,
            ProviderAudioQuality.Lossless,
            "fixture-correlation",
            "private-track-id");

        if (rangeBehavior.StartsWith("wrong-", StringComparison.Ordinal))
        {
            Assert.False(result.Succeeded);
            Assert.Equal("response-range", result.Stage);
            Assert.Equal("range-response-mismatch", result.Error);
            Assert.Equal(0, result.SampleBytes);
            Assert.Equal("unavailable", result.SeekRung);
            health.VerifyAll();
            return;
        }
        Assert.True(result.Succeeded);
        Assert.Equal("bytes=0-65535", observedRange);
        Assert.Equal(sampleLimit, result.SampleBytes);
        Assert.Equal(sampleLimit, result.Limit.SampleBytes);
        Assert.Equal(rangeBehavior == "ignored" ? 200 : 206, result.UpstreamStatusCode);
        Assert.Equal(rangeBehavior == "ignored" ? body.Length : sampleLimit, result.ContentLength);
        Assert.Equal(rangeBehavior == "ignored" ? null : $"bytes 0-{sampleLimit - 1}/{body.Length}", result.ContentRange);
        Assert.Equal(rangeBehavior != "ignored", result.AcceptsByteRanges);
        Assert.Equal(rangeBehavior == "ignored" ? "sequential" : "byte-range", result.SeekRung);
        Assert.True(result.LeaseSupportsByteRanges);
        Assert.True(result.LeaseSupportsSeeking);
        Assert.Equal(media, result.Media);
        Assert.Equal(
            "The account tier limits this track to lossless audio.",
            result.QualityDowngradeReason);
        Assert.Equal("hit", result.CacheState);
        Assert.Equal(
            Convert.ToHexString(SHA256.HashData(body.AsSpan(0, sampleLimit))).ToLowerInvariant(),
            result.SampleSha256);
        Assert.NotNull(result.RouteMilliseconds);
        Assert.NotNull(result.PreparationMilliseconds);
        Assert.NotNull(result.UpstreamHeadersMilliseconds);
        Assert.NotNull(result.FirstByteMilliseconds);
        Assert.NotNull(result.TotalMilliseconds);
        var json = JsonSerializer.Serialize(result);
        Assert.DoesNotContain("private-track-id", json, StringComparison.Ordinal);
        Assert.DoesNotContain("private-secret", json, StringComparison.Ordinal);
        Assert.DoesNotContain("private-cache-node", json, StringComparison.Ordinal);
        capability.VerifyAll();
        providers.VerifyAll();
        accounts.VerifyAll();
        health.VerifyAll();
    }

    [Theory]
    [InlineData(ProviderAccountRequirement.None)]
    [InlineData(ProviderAccountRequirement.Optional)]
    public async Task Measure_AllowsAccountFreeStreamingWithoutInventingAnAccount(ProviderAccountRequirement requirement)
    {
        var media = new ProviderMediaFormat("audio/flac", "flac", "flac");
        var lease = new ProviderStreamLease(
            "lease",
            new Uri("https://media.example.test/apple"),
            DateTimeOffset.UtcNow.AddMinutes(1),
            supportsByteRanges: false,
            supportsSeeking: false,
            media,
            ProviderStreamRetryBehavior.DoNotRetry,
            (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent([1, 2, 3, 4])
            }));
        var capability = new Mock<IProviderStreamingCapability>(MockBehavior.Strict);
        capability.Setup(item => item.GetStreamLeaseAsync(
                It.Is<ProviderExecutionContext>(context => context.Account == null),
                It.Is<ProviderStreamLeaseRequest>(request => request.TrackId.Value == "apple-track")))
            .ReturnsAsync(ProviderOutcome<ProviderStreamLease>.Success(lease));
        IProviderStreamingCapability? registered = capability.Object;
        var providers = new Mock<IProviderRegistry>(MockBehavior.Strict);
        providers.Setup(item => item.TryGetCapability<IProviderStreamingCapability>(
                "apple-download", ProviderCapabilityKind.Streaming, out registered))
            .Returns(true);
        providers.Setup(item => item.GetRequired("apple-download"))
            .Returns(Descriptor("apple-download", requirement));
        using var selector = new ProviderCtsTrackSelector(
            Mock.Of<IDbContextFactory<AllstarrDbContext>>(MockBehavior.Strict));
        var observer = new Mock<IProviderOutcomeObserver>(MockBehavior.Strict);
        observer.Setup(item => item.Observe(It.Is<ProviderExecutionContext>(context => context.Account == null),
            ProviderCapabilityKind.Streaming, null, It.IsAny<TimeSpan>()));
        observer.Setup(item => item.ObservePlaybackStart(
            It.Is<ProviderExecutionContext>(context => context.Account == null),
            ProviderAudioQuality.Lossless, It.IsAny<TimeSpan>(), It.Is<ProviderMediaFormat>(media => media.Codec == "flac")));
        var accounts = new Mock<IProviderRouteAccountResolver>(MockBehavior.Strict);
        accounts.Setup(item => item.ResolveAsync(It.IsAny<ProviderRouteAccountRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProviderRouteAccountResolution?)null);
        var runner = new ProviderCtsDiagnosticRunner(
            providers.Object,
            accounts.Object,
            selector,
            observer.Object);
        var actor = new ProviderActorContext(
            ProviderActorKind.User,
            Guid.CreateVersion7(),
            new ProviderBackendPrincipal("jellyfin", "fixture", "principal"));

        var result = await runner.MeasureAsync(
            actor,
            "apple-download",
            null,
            ProviderAudioQuality.Lossless,
            "account-free-correlation",
            "apple-track");

        Assert.True(result.Succeeded);
        Assert.Null(result.ProviderAccountId);
        Assert.Equal(4, result.SampleBytes);
        Assert.Equal(media, result.Media);
        observer.VerifyAll();
        capability.VerifyAll();
        providers.VerifyAll();
    }

    [Fact]
    public async Task Measure_RequiresAnAccountForAccountBoundStreaming()
    {
        IProviderStreamingCapability? registered = Mock.Of<IProviderStreamingCapability>();
        var providers = new Mock<IProviderRegistry>(MockBehavior.Strict);
        providers.Setup(item => item.TryGetCapability<IProviderStreamingCapability>(
                "qobuz", ProviderCapabilityKind.Streaming, out registered))
            .Returns(true);
        providers.Setup(item => item.GetRequired("qobuz"))
            .Returns(Descriptor("qobuz", ProviderAccountRequirement.Required));
        using var selector = new ProviderCtsTrackSelector(
            Mock.Of<IDbContextFactory<AllstarrDbContext>>(MockBehavior.Strict));
        var runner = new ProviderCtsDiagnosticRunner(
            providers.Object,
            Mock.Of<IProviderRouteAccountResolver>(MockBehavior.Strict),
            selector,
            Mock.Of<IProviderOutcomeObserver>(MockBehavior.Strict));
        var actor = new ProviderActorContext(
            ProviderActorKind.User,
            Guid.CreateVersion7(),
            new ProviderBackendPrincipal("jellyfin", "fixture", "principal"));

        var result = await runner.MeasureAsync(
            actor,
            "qobuz",
            null,
            ProviderAudioQuality.Any,
            "missing-account");

        Assert.False(result.Succeeded);
        Assert.Equal(StatusCodes.Status400BadRequest, result.StatusCode);
        Assert.Equal("account-resolution", result.Stage);
        providers.VerifyAll();
    }

    [Fact]
    public async Task Measure_ManagedDiagnosticAccountScopesExecutionToOwnerAndAuditsAdministrator()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        var administratorId = Guid.CreateVersion7();
        var ownerId = Guid.CreateVersion7();
        var accountId = Guid.CreateVersion7();
        var now = DateTimeOffset.UtcNow;
        await using (var db = new AllstarrDbContext(database.Options))
        {
            db.Users.AddRange(
                TestRows.User(administratorId, "diagnostic-admin", "Diagnostic administrator", at: now, admin: true, instance: "fixture"),
                TestRows.User(ownerId, "account-owner", "Account owner", at: now, instance: "fixture"));
            db.ProviderAccounts.Add(TestRows.Account(accountId, ownerId, "qobuz", "Owner Qobuz", at: now, revision: 4));
            await db.SaveChangesAsync();
        }

        var lease = new ProviderStreamLease(
            "fixture-lease",
            new Uri("https://media.example.test/diagnostic"),
            DateTimeOffset.UtcNow.AddMinutes(1),
            supportsByteRanges: false,
            supportsSeeking: false,
            new ProviderMediaFormat("audio/mpeg", "mp3", "mp3"),
            ProviderStreamRetryBehavior.DoNotRetry,
            (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent([1, 2, 3, 4])
            }));
        ProviderExecutionContext? observedExecution = null;
        var streaming = new Mock<IProviderStreamingCapability>(MockBehavior.Strict);
        streaming.Setup(item => item.GetStreamLeaseAsync(
                It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderStreamLeaseRequest>()))
            .Callback<ProviderExecutionContext, ProviderStreamLeaseRequest>((context, _) => observedExecution = context)
            .ReturnsAsync(ProviderOutcome<ProviderStreamLease>.Success(lease));
        IProviderStreamingCapability? registered = streaming.Object;
        var providers = new Mock<IProviderRegistry>(MockBehavior.Strict);
        providers.Setup(item => item.TryGetCapability<IProviderStreamingCapability>(
                "qobuz", ProviderCapabilityKind.Streaming, out registered))
            .Returns(true);
        providers.Setup(item => item.GetRequired("qobuz"))
            .Returns(Descriptor("qobuz", ProviderAccountRequirement.Required));
        var observer = new Mock<IProviderOutcomeObserver>(MockBehavior.Strict);
        observer.Setup(item => item.Observe(
            It.IsAny<ProviderExecutionContext>(), ProviderCapabilityKind.Streaming, null,
            It.IsAny<TimeSpan>()));
        var accounts = new DurableProviderRouteAccountResolver(
            new allstarr.Core.Identity.ProviderAccountResolver(new TestDbContextFactory(database.Options)),
            Mock.Of<IProviderRouteHealthSource>());
        observer.Setup(item => item.ObservePlaybackStart(It.IsAny<ProviderExecutionContext>(),
            ProviderAudioQuality.Lossless, It.IsAny<TimeSpan>(), It.IsAny<ProviderMediaFormat>()));
        using var selector = new ProviderCtsTrackSelector(new TestDbContextFactory(database.Options));
        var runner = new ProviderCtsDiagnosticRunner(
            providers.Object,
            accounts,
            selector,
            observer.Object,
            new TestDbContextFactory(database.Options));
        var actor = new ProviderActorContext(
            ProviderActorKind.Administrator,
            administratorId,
            new ProviderBackendPrincipal("jellyfin", "fixture", "diagnostic-admin"));

        var result = await runner.MeasureAsync(
            actor,
            "qobuz",
            accountId,
            ProviderAudioQuality.Lossless,
            "managed-diagnostic-correlation",
            "managed-diagnostic-track");

        Assert.True(result.Succeeded);
        Assert.NotNull(observedExecution);
        Assert.Equal(ProviderActorKind.Administrator, observedExecution.Actor.Kind);
        Assert.Equal(administratorId, observedExecution.Actor.UserId);
        Assert.Equal(ownerId, observedExecution.Actor.ActingForUserId);
        Assert.Equal(ownerId, observedExecution.Actor.EffectiveUserId);
        Assert.Equal(ownerId, observedExecution.Account!.OwnerUserId);
        Assert.Equal(4, observedExecution.Account.Revision);

        await using var verification = new AllstarrDbContext(database.Options);
        var audit = Assert.Single(await verification.AuditEvents.AsNoTracking()
            .Where(item => item.Category == "provider-cts")
            .ToListAsync());
        Assert.Equal(administratorId, audit.ActorUserId);
        Assert.Equal("managed-diagnostic-correlation", audit.CorrelationId);
        Assert.Equal("succeeded", audit.Outcome);
        Assert.Contains(accountId.ToString(), audit.DetailsJson, StringComparison.OrdinalIgnoreCase);
        streaming.VerifyAll();
        providers.VerifyAll();
        observer.VerifyAll();
    }

    [Fact]
    public async Task Measure_SearchesTheProviderWhenNoKnownTrackIsStored()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        var lease = new ProviderStreamLease(
            "lease",
            new Uri("https://media.example.test/searched"),
            DateTimeOffset.UtcNow.AddMinutes(1),
            supportsByteRanges: false,
            supportsSeeking: false,
            new ProviderMediaFormat("audio/flac", "flac", "flac"),
            ProviderStreamRetryBehavior.DoNotRetry,
            (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent([1, 2, 3, 4])
            }));
        var streaming = new Mock<IProviderStreamingCapability>(MockBehavior.Strict);
        streaming.Setup(item => item.GetStreamLeaseAsync(
                It.IsAny<ProviderExecutionContext>(),
                It.Is<ProviderStreamLeaseRequest>(request => request.TrackId.Value == "searched-track")))
            .ReturnsAsync(ProviderOutcome<ProviderStreamLease>.Success(lease));
        var queries = new List<string>();
        var metadata = new Mock<IProviderMetadataCapability>(MockBehavior.Strict);
        metadata.Setup(item => item.SearchTracksAsync(
                It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()))
            .ReturnsAsync((ProviderExecutionContext _, ProviderMetadataSearchRequest request) =>
            {
                queries.Add(request.Query);
                return ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Success(new("amazon", queries.Count == 1
                    ? []
                    : [new ProviderTrackMetadata(new("amazon", ProviderResourceKind.Track, "searched-track"),
                        "Song", [new("Artist")])]));
            });
        var providers = AccountFreeRegistry("amazon", streaming.Object, metadata.Object);
        var observer = new Mock<IProviderOutcomeObserver>(MockBehavior.Strict);
        observer.Setup(item => item.Observe(It.IsAny<ProviderExecutionContext>(),
            ProviderCapabilityKind.Streaming, null, It.IsAny<TimeSpan>()));
        observer.Setup(item => item.ObservePlaybackStart(It.IsAny<ProviderExecutionContext>(),
            ProviderAudioQuality.Lossless, It.IsAny<TimeSpan>(), It.IsAny<ProviderMediaFormat>()));
        using var selector = new ProviderCtsTrackSelector(new TestDbContextFactory(database.Options));
        var runner = new ProviderCtsDiagnosticRunner(
            providers.Object,
            Mock.Of<IProviderRouteAccountResolver>(MockBehavior.Strict),
            selector,
            observer.Object);

        var result = await runner.MeasureAsync(
            Actor(), "amazon", null, ProviderAudioQuality.Lossless, "search-fallback");

        Assert.True(result.Succeeded);
        Assert.Equal("search", result.SelectionMode);
        Assert.Equal(2, queries.Count);
        streaming.VerifyAll();
    }

    [Theory]
    [InlineData(ProviderAccountScope.Shared)]
    [InlineData(ProviderAccountScope.Personal)]
    public async Task Measure_AutomaticSelectionPreservesTheResolvedAccountForSearchAndStreaming(
        ProviderAccountScope scope)
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        var administratorId = Guid.CreateVersion7();
        Guid? ownerId = scope == ProviderAccountScope.Personal ? Guid.CreateVersion7() : null;
        var account = new ProviderAccountContext(
            Guid.CreateVersion7(), "fixture", scope, revision: 4, ownerUserId: ownerId);
        var actor = new ProviderActorContext(
            ProviderActorKind.Administrator,
            administratorId,
            new ProviderBackendPrincipal("jellyfin", "fixture", "diagnostic-admin"));
        var accounts = new Mock<IProviderRouteAccountResolver>(MockBehavior.Strict);
        accounts.Setup(item => item.ResolveAsync(
                It.Is<ProviderRouteAccountRequest>(request =>
                    request.RequestedAccountId == account.AccountId &&
                    request.Capability == ProviderCapabilityKind.Streaming &&
                    request.AllowManagedDiagnosticAccount),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProviderRouteAccountResolution(account, account.Revision));
        ProviderExecutionContext? searchExecution = null;
        var metadata = new Mock<IProviderMetadataCapability>(MockBehavior.Strict);
        metadata.Setup(item => item.SearchTracksAsync(
                It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()))
            .Callback<ProviderExecutionContext, ProviderMetadataSearchRequest>((context, _) => searchExecution = context)
            .ReturnsAsync(ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Success(new("fixture",
                [new ProviderTrackMetadata(new("fixture", ProviderResourceKind.Track, "searched-track"),
                    "Song", [new("Artist")])])));
        var lease = new ProviderStreamLease(
            "lease", new Uri("https://media.example.test/searched"), DateTimeOffset.UtcNow.AddMinutes(1),
            false, false, new ProviderMediaFormat("audio/flac", "flac", "flac"),
            ProviderStreamRetryBehavior.DoNotRetry,
            (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent([1, 2, 3, 4])
            }));
        ProviderExecutionContext? streamExecution = null;
        var streaming = new Mock<IProviderStreamingCapability>(MockBehavior.Strict);
        streaming.Setup(item => item.GetStreamLeaseAsync(
                It.IsAny<ProviderExecutionContext>(),
                It.Is<ProviderStreamLeaseRequest>(request => request.TrackId.Value == "searched-track")))
            .Callback<ProviderExecutionContext, ProviderStreamLeaseRequest>((context, _) => streamExecution = context)
            .ReturnsAsync(ProviderOutcome<ProviderStreamLease>.Success(lease));
        var providers = AccountFreeRegistry("fixture", streaming.Object, metadata.Object);
        providers.Setup(item => item.GetRequired("fixture"))
            .Returns(Descriptor("fixture", ProviderAccountRequirement.Required));
        var observer = new Mock<IProviderOutcomeObserver>(MockBehavior.Strict);
        observer.Setup(item => item.Observe(It.IsAny<ProviderExecutionContext>(),
            ProviderCapabilityKind.Streaming, null, It.IsAny<TimeSpan>()));
        observer.Setup(item => item.ObservePlaybackStart(It.IsAny<ProviderExecutionContext>(),
            ProviderAudioQuality.Lossless, It.IsAny<TimeSpan>(), It.IsAny<ProviderMediaFormat>()));
        using var selector = new ProviderCtsTrackSelector(new TestDbContextFactory(database.Options));
        var runner = new ProviderCtsDiagnosticRunner(
            providers.Object, accounts.Object, selector, observer.Object);

        var result = await runner.MeasureAsync(
            actor, "fixture", account.AccountId, ProviderAudioQuality.Lossless, "automatic-account");

        Assert.True(result.Succeeded);
        Assert.Equal("search", result.SelectionMode);
        Assert.Equal(account.AccountId, result.ProviderAccountId);
        Assert.NotNull(searchExecution);
        Assert.Same(searchExecution, streamExecution);
        Assert.Same(account, searchExecution.Account);
        Assert.Equal(4, searchExecution.Account!.Revision);
        Assert.Equal(administratorId, searchExecution.Actor.UserId);
        Assert.Equal(ownerId, searchExecution.Actor.ActingForUserId);
        Assert.Equal(ownerId ?? administratorId, searchExecution.Actor.EffectiveUserId);
        Assert.True(searchExecution.Policy.AllowManagedDownloads);
        metadata.VerifyAll();
        streaming.VerifyAll();
        accounts.VerifyAll();
        providers.VerifyAll();
        observer.VerifyAll();
    }

    [Theory]
    [InlineData(ProviderAccountRequirement.None)]
    [InlineData(ProviderAccountRequirement.Optional)]
    [InlineData(ProviderAccountRequirement.Required)]
    public async Task Measure_SignedOutProviderReportsSignInBeforeSelectingTracks(ProviderAccountRequirement requirement)
    {
        var registry = AccountFreeRegistry("fixture", Mock.Of<IProviderStreamingCapability>(MockBehavior.Strict),
            Mock.Of<IProviderMetadataCapability>(MockBehavior.Strict));
        registry.Setup(item => item.GetRequired("fixture"))
            .Returns(Descriptor("fixture", requirement) with { UsesSignedSession = true });
        var accounts = new Mock<IProviderRouteAccountResolver>(MockBehavior.Strict);
        accounts.Setup(item => item.ResolveAsync(It.IsAny<ProviderRouteAccountRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((ProviderRouteAccountResolution?)null);
        using var selector = new ProviderCtsTrackSelector(Mock.Of<IDbContextFactory<AllstarrDbContext>>(MockBehavior.Strict));
        var runner = new ProviderCtsDiagnosticRunner(registry.Object, accounts.Object, selector, Mock.Of<IProviderOutcomeObserver>());

        var result = await runner.MeasureAsync(Actor(), "fixture", null, ProviderAudioQuality.Any, "signed-out");

        Assert.False(result.Succeeded);
        Assert.Equal("account-resolution", result.Stage);
        Assert.Equal("sign_in_needed", result.ReasonCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Measure_ChecksResolvedSignedSessionBeforeStreaming(bool signedIn)
    {
        var streaming = new Mock<IProviderStreamingCapability>(MockBehavior.Strict);
        streaming.Setup(item => item.GetStreamLeaseAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderStreamLeaseRequest>()))
            .ReturnsAsync(ProviderOutcome<ProviderStreamLease>.Failure(new(ProviderErrorKind.IncompatibleMedia)));
        var registry = AccountFreeRegistry("fixture", streaming.Object, Mock.Of<IProviderMetadataCapability>(MockBehavior.Strict));
        registry.Setup(item => item.GetRequired("fixture"))
            .Returns(Descriptor("fixture", ProviderAccountRequirement.Required) with { UsesSignedSession = true });
        var actor = Actor();
        var account = new ProviderAccountContext(Guid.CreateVersion7(), "fixture", ProviderAccountScope.Personal, 1, ownerUserId: actor.EffectiveUserId);
        var accounts = new Mock<IProviderRouteAccountResolver>(MockBehavior.Strict);
        accounts.Setup(item => item.ResolveAsync(It.IsAny<ProviderRouteAccountRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ProviderRouteAccountResolution(account, 1));
        var sessions = new Mock<IProviderCheckSessions>(MockBehavior.Strict);
        sessions.Setup(item => item.IsSignedInAsync("fixture", account.AccountId, It.IsAny<CancellationToken>())).ReturnsAsync(signedIn);
        // A connection in use that isn't signed in needs a sign-in.
        if (!signedIn)
            sessions.Setup(item => item.NotSignedInReasonAsync("fixture", account.AccountId, It.IsAny<CancellationToken>()))
                .ReturnsAsync((string?)null);
        using var selector = new ProviderCtsTrackSelector(Mock.Of<IDbContextFactory<AllstarrDbContext>>(MockBehavior.Strict));
        var runner = new ProviderCtsDiagnosticRunner(registry.Object, accounts.Object, selector, Mock.Of<IProviderOutcomeObserver>(), sessions: sessions.Object);

        var result = await runner.MeasureAsync(actor, "fixture", account.AccountId, ProviderAudioQuality.Any, "session-check", "track");

        Assert.False(result.Succeeded);
        Assert.Equal(signedIn ? "resolve" : "account-resolution", result.Stage);
        Assert.Equal(signedIn ? "IncompatibleMedia" : "account-needs-reauthentication", result.ReasonCode);
        streaming.Verify(item => item.GetStreamLeaseAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderStreamLeaseRequest>()),
            Times.Exactly(signedIn ? 1 : 0));
        sessions.VerifyAll();
    }

    [Fact]
    public async Task Measure_ExplainsWhenTheProviderHasNoSongToTest()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        var metadata = new Mock<IProviderMetadataCapability>(MockBehavior.Strict);
        metadata.Setup(item => item.SearchTracksAsync(
                It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()))
            .ReturnsAsync(ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Success(new("amazon", [])));
        var providers = AccountFreeRegistry(
            "amazon", Mock.Of<IProviderStreamingCapability>(MockBehavior.Strict), metadata.Object);
        using var selector = new ProviderCtsTrackSelector(new TestDbContextFactory(database.Options));
        var runner = new ProviderCtsDiagnosticRunner(
            providers.Object,
            Mock.Of<IProviderRouteAccountResolver>(MockBehavior.Strict),
            selector,
            Mock.Of<IProviderOutcomeObserver>(MockBehavior.Strict));

        var result = await runner.MeasureAsync(
            Actor(), "amazon", null, ProviderAudioQuality.Lossless, "search-empty");

        Assert.False(result.Succeeded);
        Assert.Equal(StatusCodes.Status409Conflict, result.StatusCode);
        Assert.Equal("track-selection", result.Stage);
        Assert.Equal(
            "sample-unavailable",
            result.Error);
        metadata.Verify(item => item.SearchTracksAsync(
            It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()), Times.Exactly(16));
    }

    [Theory]
    [InlineData("account_mismatch", "account_mismatch")]
    [InlineData("raw-private-provider-payload", "http-403")]
    public async Task MeasurePreservesOnlyRecognizedSafeFailureCodes(string code, string expected)
    {
        var lease = new ProviderStreamLease("lease", new Uri("https://media.example.test/track"),
            DateTimeOffset.UtcNow.AddMinutes(1), false, false, new("audio/flac", "flac", "flac"),
            ProviderStreamRetryBehavior.DoNotRetry, (_, _) =>
            {
                var response = new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("raw-private-provider-payload") };
                response.Headers.Add("X-Allstarr-Failure-Code", code);
                return Task.FromResult(response);
            });
        var streaming = new Mock<IProviderStreamingCapability>(MockBehavior.Strict);
        streaming.Setup(item => item.GetStreamLeaseAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderStreamLeaseRequest>()))
            .ReturnsAsync(ProviderOutcome<ProviderStreamLease>.Success(lease));
        var registry = AccountFreeRegistry("fixture", streaming.Object, Mock.Of<IProviderMetadataCapability>(MockBehavior.Strict));
        using var selector = new ProviderCtsTrackSelector(Mock.Of<IDbContextFactory<AllstarrDbContext>>(MockBehavior.Strict));
        var runner = new ProviderCtsDiagnosticRunner(registry.Object, Mock.Of<IProviderRouteAccountResolver>(MockBehavior.Strict), selector, Mock.Of<IProviderOutcomeObserver>());
        var result = await runner.MeasureAsync(Actor(), "fixture", null, ProviderAudioQuality.Any, "failure-code", "track");
        Assert.False(result.Succeeded);
        Assert.Equal("first-byte", result.Stage);
        Assert.Equal(expected, result.Error);
        Assert.DoesNotContain("raw-private", JsonSerializer.Serialize(result), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true, false, "none")]
    [InlineData(false, false, "none")]
    [InlineData(false, true, "none")]
    [InlineData(true, false, "error")]
    [InlineData(true, false, "empty")]
    [InlineData(true, false, "track-failures")]
    [InlineData(true, false, "catalog-track-failures")]
    public async Task Measure_DownloadFallbackTriesCatalogSamplesWhenSearchCannotSupplyPlayableTracks(bool available, bool timeout, string search)
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        var now = DateTimeOffset.UtcNow;
        var user = Guid.CreateVersion7();
        await using (var db = new AllstarrDbContext(database.Options))
        {
            db.Users.Add(new UserRecord { Id = user, BackendType = "fixture", BackendInstanceId = "fixture", BackendPrincipalId = user.ToString() });
            for (var index = 0; index < 4; index++)
            {
                var recording = Guid.CreateVersion7();
                var identity = Guid.CreateVersion7();
                db.CanonicalRecordings.Add(new CanonicalRecordingRecord { Id = recording, CreatedByUserId = user, Title = "Song", Revision = 1 });
                db.ProviderTrackIdentities.Add(new ProviderTrackIdentityRecord
                {
                    Id = identity,
                    CanonicalRecordingId = recording,
                    ProviderId = "deezer",
                    ResourceKind = ProviderResourceKind.Track,
                    Scope = ProviderIdentityScope.Catalog,
                    ExternalId = index.ToString(),
                    ExternalIdHash = new string((char)('a' + index), 64),
                    Verification = ProviderIdentityVerification.Verified,
                    VerificationMethod = "fixture",
                    DecisionVersion = 1,
                    VerifiedAt = now,
                    Revision = 1
                });
                db.ExternalMetadataSnapshots.Add(new ExternalMetadataSnapshotRecord
                {
                    Id = Guid.CreateVersion7(),
                    OwnerUserId = user,
                    ProviderTrackIdentityId = identity,
                    ProviderId = "deezer",
                    ResourceKind = "track",
                    ExternalIdHash = new string((char)('a' + index), 64),
                    SnapshotVersion = 1,
                    PayloadSha256 = new string('a', 64),
                    RetrievedAt = now,
                    PayloadJson = """{"Title":"Song","Artist":"Artist"}"""
                });
            }
            await db.SaveChangesAsync();
        }
        var calls = 0;
        var clock = new ManualTimeProvider(now);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<ProviderOutcome<ProviderRecordingAvailability>>(TaskCreationOptions.RunContinuationsAsynchronously);
        var streaming = new Mock<IProviderDownloadStreamingCapability>(MockBehavior.Strict);
        streaming.SetupGet(item => item.SupportsRecordingAvailability).Returns(true);
        streaming.Setup(item => item.ResolveRecordingAsync(It.IsAny<ProviderExecutionContext>(),
                It.IsAny<ProviderRecordingAvailabilityRequest>(), ProviderAudioQuality.Any))
            .Returns((ProviderExecutionContext _, ProviderRecordingAvailabilityRequest sample, ProviderAudioQuality _) =>
            {
                Assert.True(sample.ProviderIds.ContainsKey("deezer") || sample.Isrc != null);
                calls++;
                entered.TrySetResult();
                if (timeout) return release.Task;
                return Task.FromResult(ProviderOutcome<ProviderRecordingAvailability>.Success(new(
                    available && calls == 2 ? new("fixture", ProviderResourceKind.Track, "resolved") :
                        search == "catalog-track-failures" && calls == 1 ? new("fixture", ProviderResourceKind.Track, "catalog-preview") : null,
                    "not_found_on_pandora")));
            });
        streaming.Setup(item => item.GetStreamLeaseAsync(It.IsAny<ProviderExecutionContext>(),
                It.Is<ProviderStreamLeaseRequest>(request => request.TrackId.Value == "resolved")))
            .ReturnsAsync(ProviderOutcome<ProviderStreamLease>.Success(new("lease", new Uri("https://media.example.test/audio"),
                now.AddMinutes(5), false, false, new("audio/mpeg", "mp3", "mp3"), ProviderStreamRetryBehavior.DoNotRetry,
                (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent([1, 2, 3, 4]) }))));
        streaming.Setup(item => item.GetStreamLeaseAsync(It.IsAny<ProviderExecutionContext>(),
                It.Is<ProviderStreamLeaseRequest>(request => request.TrackId.Value == "catalog-preview")))
            .ReturnsAsync(ProviderOutcome<ProviderStreamLease>.Failure(new(ProviderErrorKind.IncompatibleMedia)));
        var metadata = new Mock<IProviderMetadataCapability>(MockBehavior.Strict);
        metadata.Setup(item => item.SearchTracksAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()))
            .ReturnsAsync(() => search == "error"
                ? ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Failure(ProviderError.ServiceUnavailable())
                : ProviderOutcome<ProviderPage<ProviderTrackMetadata>>.Success(new("fixture", search == "track-failures"
                    ? [new(new("fixture", ProviderResourceKind.Track, "preview"), "Song", [new("Artist")])] : [])));
        streaming.Setup(item => item.GetStreamLeaseAsync(It.IsAny<ProviderExecutionContext>(),
                It.Is<ProviderStreamLeaseRequest>(request => request.TrackId.Value == "preview")))
            .ReturnsAsync(ProviderOutcome<ProviderStreamLease>.Failure(new(ProviderErrorKind.IncompatibleMedia)));
        var registry = AccountFreeRegistry("fixture", streaming.Object, metadata.Object);
        if (search == "none")
        {
            IProviderMetadataCapability? absent = null;
            registry.Setup(item => item.TryGetCapability<IProviderMetadataCapability>("fixture", ProviderCapabilityKind.Metadata, out absent)).Returns(false);
        }
        using var selector = new ProviderCtsTrackSelector(new TestDbContextFactory(database.Options));
        var runner = new ProviderCtsDiagnosticRunner(registry.Object, Mock.Of<IProviderRouteAccountResolver>(MockBehavior.Strict),
            selector, Mock.Of<IProviderOutcomeObserver>(), timeProvider: clock);
        var pending = runner.MeasureAsync(Actor(), "fixture", null, ProviderAudioQuality.Any, "recording-samples");
        if (timeout)
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            clock.Advance(TimeSpan.FromSeconds(180));
            try
            {
                var expired = await pending.WaitAsync(TimeSpan.FromSeconds(10));
                Assert.False(expired.Succeeded);
                Assert.Equal("track-selection", expired.Stage);
                Assert.Equal("sample-unavailable", expired.ReasonCode);
                Assert.Equal(1, calls);
            }
            finally { release.TrySetResult(ProviderOutcome<ProviderRecordingAvailability>.Success(new(null))); }
            return;
        }
        var result = await pending;
        Assert.Equal(available, result.Succeeded);
        metadata.Verify(item => item.SearchTracksAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()),
            Times.Exactly(search == "none" ? 0 : search == "error" ? 3 : 16));
        streaming.Verify(item => item.GetStreamLeaseAsync(It.IsAny<ProviderExecutionContext>(),
            It.Is<ProviderStreamLeaseRequest>(request => request.TrackId.Value == "preview")), Times.Exactly(search == "track-failures" ? 1 : 0));
        streaming.Verify(item => item.GetStreamLeaseAsync(It.IsAny<ProviderExecutionContext>(),
            It.Is<ProviderStreamLeaseRequest>(request => request.TrackId.Value == "catalog-preview")), Times.Exactly(search == "catalog-track-failures" ? 1 : 0));
        Assert.Equal(available ? 2 : 12, calls);
        if (available) Assert.Equal("availability-corpus", result.SelectionMode);
        else
        {
            Assert.Equal("track-selection", result.Stage);
            Assert.Equal("sample-unavailable", result.ReasonCode);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Measure_RecordingFallbackUsesRequestingAdministratorsOwnMetadata(bool actingForAnotherUser)
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        var now = DateTimeOffset.UtcNow;
        var user = Guid.CreateVersion7();
        var otherUser = Guid.CreateVersion7();
        var recording = Guid.CreateVersion7();
        await using (var db = new AllstarrDbContext(database.Options))
        {
            foreach (var owner in new[] { user, otherUser })
                db.Users.Add(new UserRecord { Id = owner, BackendType = "fixture", BackendInstanceId = "fixture", BackendPrincipalId = owner.ToString() });
            db.CanonicalRecordings.Add(new CanonicalRecordingRecord { Id = recording, CreatedByUserId = user, Title = "Song", Revision = 1 });
            db.ProviderTrackIdentities.Add(new ProviderTrackIdentityRecord
            {
                Id = Guid.CreateVersion7(),
                CanonicalRecordingId = recording,
                ProviderId = "deezer",
                ResourceKind = ProviderResourceKind.Track,
                Scope = ProviderIdentityScope.Catalog,
                ExternalId = "123",
                ExternalIdHash = new string('a', 64),
                Verification = ProviderIdentityVerification.Verified,
                VerificationMethod = "automatic-match",
                DecisionVersion = 1,
                VerifiedAt = now,
                Revision = 1
            });
            foreach (var owner in new[] { user, otherUser })
            {
                var account = Guid.CreateVersion7();
                db.ProviderAccounts.Add(TestRows.Account(account, owner, "spotify", "Private", at: now, enabled: false));
                var identity = new ProviderTrackIdentityRecord
                {
                    Id = Guid.CreateVersion7(),
                    CanonicalRecordingId = recording,
                    ProviderId = "spotify",
                    ProviderAccountId = account,
                    ResourceKind = ProviderResourceKind.Track,
                    Scope = ProviderIdentityScope.Account,
                    ExternalId = owner.ToString("N"),
                    ExternalIdHash = owner.ToString("N") + owner.ToString("N"),
                    Verification = ProviderIdentityVerification.Verified,
                    VerificationMethod = "source-snapshot-hash",
                    DecisionVersion = 1,
                    VerifiedAt = now,
                    Revision = 1
                };
                db.ProviderTrackIdentities.Add(identity);
                db.ExternalMetadataSnapshots.Add(new ExternalMetadataSnapshotRecord
                {
                    Id = Guid.CreateVersion7(),
                    OwnerUserId = owner,
                    ProviderTrackIdentityId = identity.Id,
                    ProviderAccountId = account,
                    ProviderId = "spotify",
                    ResourceKind = "track",
                    ExternalIdHash = identity.ExternalIdHash,
                    SnapshotVersion = 1,
                    PayloadSha256 = new string('a', 64),
                    RetrievedAt = owner == user ? now : now.AddMinutes(1),
                    PayloadJson = owner == user ? """{"Artist":"Own artist"}""" : """{"Artist":"Other artist"}"""
                });
            }
            await db.SaveChangesAsync();
        }
        var streaming = new Mock<IProviderDownloadStreamingCapability>(MockBehavior.Strict);
        streaming.SetupGet(item => item.SupportsRecordingAvailability).Returns(true);
        streaming.Setup(item => item.ResolveRecordingAsync(It.IsAny<ProviderExecutionContext>(),
                It.IsAny<ProviderRecordingAvailabilityRequest>(), ProviderAudioQuality.Any))
            .Returns((ProviderExecutionContext _, ProviderRecordingAvailabilityRequest sample, ProviderAudioQuality _) =>
            {
                if (sample.ProviderIds.Count > 0)
                {
                    Assert.Equal(new[] { "Own artist" }, sample.ArtistNames);
                    Assert.Equal("deezer", Assert.Single(sample.ProviderIds).Key);
                }
                else Assert.Contains(sample.Title, ProviderDiagnosticSamples.Recordings("fixture").Select(item => item.Title));
                return Task.FromResult(ProviderOutcome<ProviderRecordingAvailability>.Success(new(null, "unavailable")));
            });
        var registry = AccountFreeRegistry("fixture", streaming.Object, Mock.Of<IProviderMetadataCapability>(MockBehavior.Strict));
        IProviderMetadataCapability? absent = null;
        registry.Setup(item => item.TryGetCapability<IProviderMetadataCapability>("fixture", ProviderCapabilityKind.Metadata, out absent)).Returns(false);
        using var selector = new ProviderCtsTrackSelector(new TestDbContextFactory(database.Options));
        var runner = new ProviderCtsDiagnosticRunner(registry.Object, Mock.Of<IProviderRouteAccountResolver>(MockBehavior.Strict),
            selector, Mock.Of<IProviderOutcomeObserver>());
        var actor = new ProviderActorContext(ProviderActorKind.Administrator, user,
            new ProviderBackendPrincipal("fixture", "fixture", "principal"), actingForUserId: actingForAnotherUser ? otherUser : null);

        var result = await runner.MeasureAsync(actor, "fixture", null, ProviderAudioQuality.Any, "recording-metadata");

        Assert.Equal("track-selection", result.Stage);
        Assert.Contains("unavailable", result.Error, StringComparison.Ordinal);
        streaming.Verify(item => item.ResolveRecordingAsync(It.IsAny<ProviderExecutionContext>(),
            It.IsAny<ProviderRecordingAvailabilityRequest>(), ProviderAudioQuality.Any), Times.Exactly(9));
    }

    private static ProviderActorContext Actor() => new(
        ProviderActorKind.User,
        Guid.CreateVersion7(),
        new ProviderBackendPrincipal("jellyfin", "fixture", "principal"));

    private static Mock<IProviderRegistry> AccountFreeRegistry(
        string providerId,
        IProviderStreamingCapability streaming,
        IProviderMetadataCapability metadata)
    {
        IProviderStreamingCapability? registeredStreaming = streaming;
        IProviderMetadataCapability? registeredMetadata = metadata;
        var providers = new Mock<IProviderRegistry>(MockBehavior.Strict);
        providers.Setup(item => item.TryGetCapability<IProviderStreamingCapability>(
                providerId, ProviderCapabilityKind.Streaming, out registeredStreaming))
            .Returns(true);
        providers.Setup(item => item.TryGetCapability<IProviderMetadataCapability>(
                providerId, ProviderCapabilityKind.Metadata, out registeredMetadata))
            .Returns(true);
        providers.Setup(item => item.GetRequired(providerId))
            .Returns(Descriptor(providerId, ProviderAccountRequirement.None));
        return providers;
    }

    private static ProviderDescriptor Descriptor(
        string providerId,
        ProviderAccountRequirement requirement) => new(
        providerId,
        providerId,
        "Fixture streaming provider.",
        ProviderOrigin.BuiltIn,
        "1",
        "1",
        [new ProviderCapabilityDescriptor(
            ProviderCapabilityKind.Streaming,
            ProviderCapabilitySupportState.Supported,
            requirement,
            "1",
            ["getStreamLease"],
            requirement == ProviderAccountRequirement.None ? [] : [ProviderAccountScope.Personal])],
        new ProviderPermissionDescriptor());
}
