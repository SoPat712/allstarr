using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using allstarr.Providers.Contracts;
using allstarr.Core.Downloads;
using allstarr.Providers.Extensions;
using allstarr.Core.Jobs;
using allstarr.Core.Playback;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace allstarr.Tests;

public sealed class ExtensionAutomaticUpdateTests : IAsyncLifetime
{
    private const string Id = "fixture-source";
    private const string Script = "registerExtension({ searchTracks: function() { return { items: [] }; }, getTrack: function() { return null; } });";
    private readonly string _root = Path.Combine(Path.GetTempPath(), "extension-own-updates", Guid.NewGuid().ToString("N"));
    private readonly Guid _reviewer = Guid.CreateVersion7();
    private readonly TestClock _clock = new(new(2026, 12, 1, 5, 40, 0, TimeSpan.Zero));
    private readonly Catalogs _catalogs = new();
    private readonly Playing _playing = new();
    private readonly Mock<IPlaybackDeliveryActivitySource> _deliveries = new();
    private readonly Registrations _registry = new();
    private SqliteTestDatabase _database = null!;
    private TestDbContextFactory _factory = null!;
    private DurableRuntimeSettingsService _settings = null!;
    private ExtensionControlPlaneService _service = null!;
    private ExtensionManager _manager = null!;
    private ExtensionRuntimeCoordinator _runtime = null!;
    private DurableJobQueue _jobs = null!;
    private ExtensionUpdateCheck _check = null!;
    private ExtensionUpdateJobHandler _handler = null!;
    private ExtensionRegistryRecord _catalog = null!;
    private Func<Registrations, ExtensionRuntimeCoordinator> _runtimeWith = null!;

    public async Task InitializeAsync()
    {
        Directory.CreateDirectory(_root);
        _database = await SqliteTestDatabase.CreateAsync();
        _factory = new(_database.Options);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["Extensions:Directory"] = Path.Combine(_root, "extensions") }).Build();
        _settings = new(_factory, configuration, _clock, new RuntimeSettingsChangeSignal());
        _service = new(_factory, _clock, configuration, _settings);
        var clients = new Mock<IHttpClientFactory>();
        clients.Setup(item => item.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(_catalogs, false));
        _manager = new(clients.Object, NullLogger<ExtensionManager>.Instance, configuration, _service);
        var workspace = new ProviderDownloadWorkspaceOptions { RootPath = Path.Combine(_root, "downloads") };
        _runtimeWith = registry => new(_factory, _service, registry, registry.Inner, clients.Object,
            Mock.Of<allstarr.Providers.Spotify.IProviderAccountSecretAccessor>(),
            new ProviderDownloadArtifactResolver(Mock.Of<IProviderDownloadArtifactStore>(), workspace, audioVerifier: FixtureAudioVerifier.Instance),
            workspace, configuration, NullLogger<ExtensionRuntimeCoordinator>.Instance);
        _runtime = _runtimeWith(_registry);
        var options = new DurableJobOptions();
        _jobs = new(_factory, options, new JobPayloadPolicy(options), _clock);
        _check = new(_service, _manager, _jobs, _factory, _clock, NullLogger<ExtensionUpdateCheck>.Instance);
        _handler = new(_service, _manager, _runtime, _clock, NullLogger<ExtensionUpdateJobHandler>.Instance, [_playing], _deliveries.Object);
        await using var db = _factory.CreateDbContext();
        db.Users.Add(TestRows.User(_reviewer, "reviewer", "Reviewer", admin: true, instance: "fixture"));
        await db.SaveChangesAsync();
        _catalog = await _service.AddRegistryAsync(new("Fixture catalog", "https://catalog.example.test/index.json"));
    }

    [Fact]
    public async Task OnlyAnExtensionThatUpdatesItselfIsLookedUpAndItTakesTheNewerVersion()
    {
        var first = await InstallAsync("1.0.0");
        Assert.False(first.UpdatesItself);
        Offer("2.0.0");
        _catalogs.Requests.Clear();
        Assert.Null(await CheckAsync());
        // Nobody asked for updates, so nothing was asked of the catalog either.
        Assert.Empty(_catalogs.Requests);

        first = await _service.SetUpdatesItselfAsync(first.Id, true, first.Revision);
        Assert.Equal(DurableJobCompletionKind.Succeeded, (await CheckAndRunAsync()).Kind);

        var second = await RunningAsync();
        Assert.Equal(("2.0.0", _catalog.Id, true, null), (second.Version, second.RegistryId!.Value, second.UpdatesItself, second.HeldVersion));
        Assert.True(_registry.Inner.TryGet(Id, out _));
        // The approvals are the ones the version before it had, with who gave them.
        Assert.All(await _service.ListPermissionReviewsAsync(second.Id), item =>
            Assert.Equal((ExtensionPermissionDecision.Approved, (Guid?)_reviewer), (item.Decision, item.ReviewedByUserId)));
        Assert.Equal((ExtensionControlPlaneService.UpdateInstalled, "Fixture source updated itself from version 1.0.0 to 2.0.0."), Assert.Single(await ActivityAsync()));
        // It can be gone back on like any other update.
        Assert.Equal(first.Id, Assert.Single(await _service.ListPackagesAsync(), item => item.KeptAt != null).Id);
        Assert.Equal("1.0.0", (await _service.StageGoingBackAsync(second.Id, second.Revision)).Version);
    }

    [Fact]
    public async Task AnotherCatalogWithTheSameExtensionIsNeverUsed()
    {
        var other = await _service.AddRegistryAsync(new("A first catalog", "https://another.example.test/index.json"));
        await SelfUpdatingAsync("1.0.0");
        Offer("9.0.0", catalog: other);
        _catalogs.Requests.Clear();

        Assert.Null(await CheckAsync());

        Assert.Equal(["https://catalog.example.test/index.json"], _catalogs.Requests);
        // Even while it updates from its own catalog, the higher number of the other one doesn't count.
        Offer("2.0.0");
        await CheckAndRunAsync();
        var running = await RunningAsync();
        Assert.Equal(("2.0.0", _catalog.Id), (running.Version, running.RegistryId!.Value));
        Assert.DoesNotContain(_catalogs.Requests, item => item.StartsWith("https://another.", StringComparison.Ordinal));
        var foreign = Assert.Single(await _manager.ReadCatalogAsync(other, default));
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => _manager.StageUpdateAsync(running, foreign, default));
        Assert.Equal("An extension updates itself only from the catalog it was installed from.", refused.Message);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("address", false)]
    [InlineData("new use", false)]
    public async Task AListOfUpdatesKnowsWhichAskForNothingNew(string? change, bool nothingNew)
    {
        // Updated by hand, so the new version waits for its review whatever it asks for.
        var first = await InstallAsync("1.0.0");
        var offer = Offer("2.0.0", change);
        var waiting = await _manager.StageExtensionAsync(offer.Url, Hash(offer.Archive), _catalog.Id, true);
        Assert.Equal(ExtensionPackageState.ReviewRequired, waiting.State);

        var packages = await _service.ListPackagesAsync();
        var asking = await _service.AskingNothingNewAsync(packages);

        Assert.Equal(nothingNew, asking.Contains(waiting.Id));
        Assert.DoesNotContain(first.Id, asking);
    }

    [Theory]
    [InlineData("address", "access to second.example.test")]
    [InlineData("wider address", "access to *.example.test")]
    [InlineData("credential", "the saved “accountToken” setting")]
    [InlineData("credential setting", "the saved “servicePassword” setting")]
    [InlineData("credential setting without its permission", "the “Service password” setting")]
    [InlineData("sign-in", "a sign-in at login.example.test")]
    [InlineData("cache", "its own cache for “covers”")]
    [InlineData("new use", "a new use (lyrics)")]
    public async Task AVersionThatAsksForAnythingNewWaitsForItsReview(string change, string asks)
    {
        var first = await SelfUpdatingAsync("1.0.0");
        Offer("2.0.0", change);

        Assert.Equal(DurableJobCompletionKind.Succeeded, (await CheckAndRunAsync()).Kind);

        Assert.Equal((first.Id, first.Revision), ((await RunningAsync()).Id, (await RunningAsync()).Revision));
        var waiting = Assert.Single(await _service.ListPackagesAsync(), item => item.Version == "2.0.0");
        Assert.Equal(ExtensionPackageState.ReviewRequired, waiting.State);
        Assert.All(await _service.ListPermissionReviewsAsync(waiting.Id), item => Assert.Equal(ExtensionPermissionDecision.Pending, item.Decision));
        var (outcome, message) = Assert.Single(await ActivityAsync());
        Assert.Equal(ExtensionControlPlaneService.UpdateNeedsReview, outcome);
        Assert.Equal($"Fixture source 2.0.0 needs your review before it can replace version 1.0.0. It asks for {asks}.", message);
        // It waits, however often the catalog is read.
        _clock.UtcNow += TimeSpan.FromDays(1);
        Assert.Null(await CheckAsync());
        Assert.Single(await ActivityAsync());

        // These two can't be turned on as they are here: one needs its sign-in, the other is refused for what it leaves out.
        if (change is "sign-in" or "credential setting without its permission") return;
        waiting = await ApproveAsync(waiting);
        waiting = await _runtime.ActivateAsync(waiting.Id, waiting.Revision);
        Assert.True(waiting.UpdatesItself);
        Assert.Null(waiting.HeldVersion);
    }

    [Fact]
    public void AVersionThatWouldReadASecretInPlainTextWaitsForItsReview()
    {
        // A name like "password" makes a setting a secret whatever its type says; this one doesn't.
        static string WithArl(string version) => Manifest(version, "credential setting").Replace("servicePassword", "arl", StringComparison.Ordinal);
        var running = WithArl("1.0.0");
        IReadOnlyList<string> Asks(string update, string? before = null) => ExtensionControlPlaneService.NewRequests(ExtensionSdkV1.ParseManifest(running),
            ExtensionSdkV1.ParseManifest(update), [new() { PermissionKind = "network", PermissionValue = "https://api.example.test/", Decision = ExtensionPermissionDecision.Approved },
                new() { PermissionKind = "secret", PermissionValue = "arl", Decision = ExtensionPermissionDecision.Approved }], before == null ? [] : [before]);

        Assert.Empty(Asks(WithArl("2.0.0")));
        Assert.Equal(["a different way to run its script"],
            Asks(WithArl("2.0.0").Replace("{\"id\"", "{\"compatibility\":\"another\",\"id\"", StringComparison.Ordinal)));
        var plain = JsonSerializer.Serialize(new
        {
            id = Id,
            displayName = "Fixture source",
            version = "2.0.0",
            sdkVersion = "1",
            entryPoint = "index.js",
            capabilities = new[] { new { kind = "metadata", hooks = new[] { "searchTracks", "getTrack" }, accountScopes = Array.Empty<string>(), accountRequired = false } },
            permissions = new[] { new { kind = "network", value = "https://api.example.test/", required = true } },
            settings = new[] { new { key = "arl", label = "Service password", type = "text", secret = false } }
        });
        Assert.Equal(["the “Service password” setting in plain text"], Asks(plain));
        // Left out by one version and back with the next, it still holds what was saved as a secret.
        running = Manifest("1.5.0", null);
        Assert.Empty(Asks(plain));
        Assert.Equal(["the “Service password” setting in plain text"], Asks(plain, WithArl("1.0.0")));
    }

    [Fact]
    public async Task APermissionThatWasDeniedIsNotTakenAsApproved()
    {
        var first = await InstallAsync("1.0.0", "optional address", deny: "https://second.example.test/");
        await _service.SetUpdatesItselfAsync(first.Id, true, first.Revision);
        Offer("2.0.0", "optional address");

        await CheckAndRunAsync();

        Assert.Equal("1.0.0", (await RunningAsync()).Version);
        Assert.Equal(ExtensionControlPlaneService.UpdateNeedsReview, Assert.Single(await ActivityAsync()).Outcome);
    }

    [Fact]
    public async Task ANewerVersionTakesThePlaceOfOneThatWaits()
    {
        await SelfUpdatingAsync("1.0.0");
        Offer("2.0.0", "address");
        await CheckAndRunAsync();
        var waiting = Assert.Single(await _service.ListPackagesAsync(), item => item.Version == "2.0.0");
        Offer("2.1.0");
        _clock.UtcNow += TimeSpan.FromDays(1);

        await CheckAndRunAsync();

        Assert.Equal("2.1.0", (await RunningAsync()).Version);
        Assert.Equal(ExtensionPackageState.Uninstalled, (await _service.ListPackagesAsync()).Single(item => item.Id == waiting.Id).State);
        Assert.False(Directory.Exists(waiting.PackagePath));

        // One that somebody fetched by hand and that is newer still keeps waiting for them.
        var offer = Offer("3.0.0");
        var byHand = await _manager.StageExtensionAsync(offer.Url, Hash(offer.Archive), _catalog.Id, true);
        Offer("2.2.0");
        _clock.UtcNow += TimeSpan.FromDays(1);
        await CheckAndRunAsync();
        Assert.Equal("2.2.0", (await RunningAsync()).Version);
        Assert.Equal(ExtensionPackageState.ReviewRequired, (await _service.ListPackagesAsync()).Single(item => item.Id == byHand.Id).State);
    }

    [Theory]
    [InlineData("checksum", "didn't pass its checks: ")]
    [InlineData("damaged archive", "didn't pass its checks.")]
    [InlineData("other version inside", "didn't pass its checks: ")]
    [InlineData("unknown feature", "didn't start.")]
    [InlineData("broken script", "didn't start.")]
    [InlineData("missing hook", "didn't start.")]
    public async Task AVersionThatDoesNotWorkIsHeldAfterOneTryAndTheRunningOneStays(string damage, string reason)
    {
        var first = await SelfUpdatingAsync("1.0.0");
        Offer("2.0.0", damage);

        Assert.Equal(DurableJobCompletionKind.Succeeded, (await CheckAndRunAsync()).Kind);

        var running = await RunningAsync();
        Assert.Equal((first.Id, "2.0.0", true, true), (running.Id, running.HeldVersion, running.HeldVersionFailed, running.UpdatesItself));
        Assert.True(_registry.Inner.TryGet(Id, out _));
        Assert.Single(await _service.ListPackagesAsync(), item => item.State != ExtensionPackageState.Uninstalled);
        var (action, message) = Assert.Single(await ActivityAsync());
        Assert.Equal(ExtensionControlPlaneService.UpdateFailed, action);
        Assert.StartsWith($"Version 2.0.0 of Fixture source {reason}", message, StringComparison.Ordinal);
        Assert.EndsWith(". It stays on version 1.0.0, and Allstarr won't try version 2.0.0 again.", message, StringComparison.Ordinal);
        Assert.Single(Directory.GetFiles(Path.Combine(_root, "extensions"), "index.js", SearchOption.AllDirectories));

        // Never a second try of the same version, not even a download.
        _clock.UtcNow += TimeSpan.FromDays(1);
        _catalogs.Requests.Clear();
        Assert.Null(await CheckAsync());
        Assert.Equal(["https://catalog.example.test/index.json"], _catalogs.Requests);

        Offer("2.0.1");
        await CheckAndRunAsync();
        running = await RunningAsync();
        Assert.Equal(("2.0.1", null, false), (running.Version, running.HeldVersion, running.HeldVersionFailed));
    }

    [Fact]
    public async Task AVersionThatFailsAfterItTookOverGivesItsPlaceBack()
    {
        await SelfUpdatingAsync("1.0.0");
        Offer("2.0.0");
        _registry.FailNext = true;

        Assert.Equal(DurableJobCompletionKind.Succeeded, (await CheckAndRunAsync()).Kind);

        var running = await RunningAsync();
        Assert.Equal(("1.0.0", "2.0.0", true, true), (running.Version, running.HeldVersion, running.HeldVersionFailed, running.UpdatesItself));
        Assert.True(_registry.Inner.TryGet(Id, out _));
        Assert.All(await _service.ListPermissionReviewsAsync(running.Id), item =>
            Assert.Equal((ExtensionPermissionDecision.Approved, (Guid?)_reviewer), (item.Decision, item.ReviewedByUserId)));
        Assert.Equal((ExtensionControlPlaneService.UpdateFailed, "Version 2.0.0 of Fixture source didn't start. It stays on version 1.0.0, " +
            "and Allstarr won't try version 2.0.0 again."), Assert.Single(await ActivityAsync()));
        _clock.UtcNow += TimeSpan.FromDays(1);
        Assert.Null(await CheckAsync());
    }

    [Fact]
    public async Task ItWaitsWhileACallRunsThroughTheExtension()
    {
        await SelfUpdatingAsync("1.0.0", "slow search");
        Offer("2.0.0", "slow search");
        var claim = (await CheckAsync())!;
        Assert.True(_registry.Inner.TryGetCapability<ExtensionMetadataCapabilityAdapter>(Id, ProviderCapabilityKind.Metadata, out var search));
        _catalogs.Hold = new(TaskCreationOptions.RunContinuationsAsynchronously);
        var running = Task.Run(() => search!.SearchTracksAsync(Context(), new("Song", new())));
        await _catalogs.Held.Task.WaitAsync(TimeSpan.FromSeconds(10));
        _catalogs.Requests.Clear();
        Assert.True(_runtime.IsInUse(Id));

        var waiting = await RunAsync(claim);

        Assert.Equal((DurableJobCompletionKind.Deferred, "extension_in_use"), (waiting.Kind, waiting.ErrorCode));
        Assert.Equal(_clock.UtcNow + TimeSpan.FromMinutes(5), waiting.WaitingUntil);
        Assert.Equal("Fixture source is in use. It updates once nothing plays or downloads through it.", waiting.SafeMessage);
        Assert.Empty(_catalogs.Requests);
        Assert.Equal("1.0.0", (await RunningAsync()).Version);

        _catalogs.Hold.SetResult();
        await running;
        Assert.False(_runtime.IsInUse(Id));
        Assert.Equal(DurableJobCompletionKind.Succeeded, (await RunAsync(claim)).Kind);
        Assert.Equal("2.0.0", (await RunningAsync()).Version);
    }

    [Fact]
    public async Task ItWaitsWhileAnAppPlaysASongFromTheExtensionAlsoWhenThatStartedDuringTheDownload()
    {
        var listener = Guid.CreateVersion7();
        await SelfUpdatingAsync("1.0.0");
        Offer("2.0.0");
        var claim = (await CheckAsync())!;
        _deliveries.Setup(item => item.StreamFor(listener, "phone", "song")).Returns(
            new PlaybackStreamSource(Id, "track", null, "jellyfin", "fixture", false, _clock.UtcNow, "fixture"));
        _playing.States = [new("phone", "song", 0, DateTime.UtcNow, listener)];

        Assert.Equal("extension_in_use", (await RunAsync(claim)).ErrorCode);

        // Quiet when it began, playing by the time the new version was ready to take over.
        _playing.States = [];
        _catalogs.BeforePackage = () => _playing.States = [new("phone", "song", 0, DateTime.UtcNow, listener)];
        Assert.Equal("extension_in_use", (await RunAsync(claim)).ErrorCode);
        var running = await RunningAsync();
        Assert.Equal(("1.0.0", null, false), (running.Version, running.HeldVersion, running.HeldVersionFailed));
        Assert.Single(await _service.ListPackagesAsync(), item => item.State != ExtensionPackageState.Uninstalled);
        Assert.Empty(await ActivityAsync());

        // Another source's song doesn't matter.
        _catalogs.BeforePackage = null;
        _deliveries.Setup(item => item.StreamFor(listener, "phone", "song")).Returns(
            new PlaybackStreamSource("deezer", "track", null, "jellyfin", "fixture", false, _clock.UtcNow, "fixture"));
        await RunAsync(claim);
        Assert.Equal("2.0.0", (await RunningAsync()).Version);
    }

    [Fact]
    public async Task ASongOpenedByAnExtensionCountsAsUseUntilItsReaderIsDone()
    {
        var folder = Path.Combine(_root, "stream");
        Directory.CreateDirectory(folder);
        _catalogs.Packages["https://api.example.test/song"] = Encoding.UTF8.GetBytes("audio");
        var clients = new Mock<IHttpClientFactory>();
        clients.Setup(item => item.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(_catalogs, false));
        var sandbox = new ExtensionSandbox(folder, Manifest("1.0.0", null), Script, clients.Object, NullLogger.Instance,
            new(new HashSet<string>(["https://api.example.test/"]), new HashSet<string>(), new HashSet<string>()), runtimeStateDirectory: folder);
        using (var response = await sandbox.OpenStreamAsync(new(HttpMethod.Get, "https://api.example.test/song"), default))
        {
            Assert.True(sandbox.IsInUse);
            Assert.Equal(5, response.Content.Headers.ContentLength);
            await using var stream = await response.Content.ReadAsStreamAsync();
            using var reader = new StreamReader(stream);
            Assert.Equal("audio", await reader.ReadToEndAsync());
        }
        Assert.False(sandbox.IsInUse);
        await Assert.ThrowsAsync<HttpRequestException>(() => sandbox.OpenStreamAsync(new(HttpMethod.Get, "https://elsewhere.example.test/song"), default));
        Assert.False(sandbox.IsInUse);
        sandbox.Cleanup();
    }

    [Fact]
    public async Task AVersionSomebodyWentBackFromStaysAwayUntilANewerOneAppears()
    {
        await SelfUpdatingAsync("1.0.0");
        Offer("2.0.0");
        await CheckAndRunAsync();
        var second = await RunningAsync();
        var back = await _service.StageGoingBackAsync(second.Id, second.Revision);
        _clock.UtcNow += TimeSpan.FromDays(1);
        // Not while the step back waits for its review either.
        Offer("2.0.5");
        Assert.Null(await CheckAsync());
        Offer("2.0.0");
        back = await ApproveAsync(back);
        back = await _runtime.ActivateAsync(back.Id, back.Revision);
        Assert.Equal(("1.0.0", "2.0.0", false, true), (back.Version, back.HeldVersion, back.HeldVersionFailed, back.UpdatesItself));

        Assert.Null(await CheckAsync());
        Assert.Equal("1.0.0", (await RunningAsync()).Version);

        Offer("2.1.0");
        await CheckAndRunAsync();
        Assert.Equal(("2.1.0", null), ((await RunningAsync()).Version, (await RunningAsync()).HeldVersion));
    }

    [Theory]
    [InlineData("https://catalog.example.test/index.json", "extension_catalog_unreachable")]
    [InlineData("https://packages.example.test/2.0.0.zip", "extension_download_failed")]
    public async Task ADownloadThatCannotBeReachedIsTriedAgainAndHoldsNothing(string unreachable, string code)
    {
        await SelfUpdatingAsync("1.0.0");
        Offer("2.0.0");
        var claim = (await CheckAsync())!;
        _catalogs.Unreachable.Add(unreachable);

        var completion = await RunAsync(claim);

        Assert.Equal((DurableJobCompletionKind.Retry, code), (completion.Kind, completion.ErrorCode));
        var running = await RunningAsync();
        Assert.Equal(("1.0.0", null), (running.Version, running.HeldVersion));
        Assert.Empty(await ActivityAsync());
        _catalogs.Unreachable.Clear();
        await RunAsync(claim);
        Assert.Equal("2.0.0", (await RunningAsync()).Version);
    }

    [Fact]
    public async Task ACatalogThatIsDownDoesNotKeepTheOthersFromBeingRead()
    {
        var down = await _service.AddRegistryAsync(new("Down", "https://down.example.test/index.json"));
        Offer("1.0.0", catalog: down, id: "another-source");
        var other = await InstallAsync("1.0.0", catalog: down, id: "another-source");
        await _service.SetUpdatesItselfAsync(other.Id, true, other.Revision);
        await SelfUpdatingAsync("1.0.0");
        Offer("2.0.0");
        _catalogs.Unreachable.Add(down.RegistryUrl);

        await CheckAndRunAsync();

        Assert.Equal("2.0.0", (await _service.ListPackagesAsync(Id)).Single(item => item.State == ExtensionPackageState.Active).Version);
        // One that's turned off in Sources isn't read at all.
        Offer("3.0.0");
        _catalogs.Requests.Clear();
        await _service.SetRegistryEnabledAsync(_catalog.Id, false, (await _service.ListRegistriesAsync()).Single(item => item.Id == _catalog.Id).Revision);
        _clock.UtcNow += TimeSpan.FromDays(1);
        Assert.Null(await CheckAsync());
        Assert.DoesNotContain(_catalog.RegistryUrl, _catalogs.Requests);
    }

    [Theory]
    [InlineData("switched off")]
    [InlineData("turned off")]
    public async Task AnExtensionThatChangedMeanwhileIsLeftAlone(string change)
    {
        var first = await SelfUpdatingAsync("1.0.0");
        Offer("2.0.0");
        var claim = (await CheckAsync())!;
        if (change == "switched off") await _service.SetUpdatesItselfAsync(first.Id, false, first.Revision);
        else _catalogs.BeforePackage = () => _runtime.DisableAsync(first.Id, first.Revision).GetAwaiter().GetResult();

        var completion = await RunAsync(claim);

        Assert.Equal(change == "switched off" ? DurableJobCompletionKind.Succeeded : DurableJobCompletionKind.Retry, completion.Kind);
        var package = Assert.Single(await _service.ListPackagesAsync(), item => item.State != ExtensionPackageState.Uninstalled);
        Assert.Equal((first.Id, change == "switched off" ? ExtensionPackageState.Active : ExtensionPackageState.Disabled, null),
            (package.Id, package.State, package.HeldVersion));
        _catalogs.BeforePackage = null;
        Assert.Equal(DurableJobCompletionKind.Succeeded, (await RunAsync(claim)).Kind);
        Assert.Single(await _service.ListPackagesAsync(), item => item.State != ExtensionPackageState.Uninstalled);
        Assert.Empty(await ActivityAsync());
    }

    [Fact]
    public async Task AnUpdateAllstarrStoppedInTheMiddleOfIsNotTriedASecondTime()
    {
        var first = await SelfUpdatingAsync("1.0.0");
        Offer("2.0.0");
        var claim = (await CheckAsync())!;
        var offer = Assert.Single(await _manager.ReadCatalogAsync(_catalog, default));
        var staged = await _manager.StageUpdateAsync(first, offer, default);
        await _service.StartUpdateAsync(first.Id, staged.Id, claim.JobId, default);

        await RunAsync(claim with { AttemptNumber = 2 });

        var running = await RunningAsync();
        Assert.Equal((first.Id, "2.0.0", true), (running.Id, running.HeldVersion, running.HeldVersionFailed));
        Assert.Equal("Version 2.0.0 of Fixture source didn't get installed: Allstarr stopped in the middle of it. It stays on version 1.0.0, " +
            "and Allstarr won't try version 2.0.0 again.", Assert.Single(await ActivityAsync()).Message);
        Assert.False(Directory.Exists(staged.PackagePath));
    }

    [Fact]
    public async Task ACatalogWithoutChecksumsIsReadAfreshEvenAtTheSameAddress()
    {
        var first = await InstallAsync("1.0.0", id: "spotiflac-fixture", address: "https://packages.example.test/latest.sflx");
        // Browsing the catalog remembers the checksum of what the address held then.
        Assert.Equal(first.Sha256, Assert.Single((await _manager.FetchStoreCatalogAsync()).Items).Sha256);
        await _service.SetUpdatesItselfAsync(first.Id, true, first.Revision);
        Offer("2.0.0", id: "spotiflac-fixture", address: "https://packages.example.test/latest.sflx");

        await CheckAndRunAsync();

        Assert.Equal("2.0.0", (await RunningAsync()).Version);
    }

    [Fact]
    public async Task OneSwitchDecidesForExtensionsInstalledFromNowOn()
    {
        var first = await InstallAsync("1.0.0");
        Assert.False(await _service.UpdatesNewExtensionsAsync());
        Assert.False(first.UpdatesItself);

        await _service.SetUpdatesNewExtensionsAsync(true, _reviewer);

        // One that is installed already keeps its own choice, also when it's updated by hand.
        Assert.False((await RunningAsync()).UpdatesItself);
        Assert.False((await InstallAsync("2.0.0")).UpdatesItself);
        Assert.True((await InstallAsync("1.0.0", id: "another-source")).UpdatesItself);
        // A file has no catalog to look in.
        var archive = Path.Combine(_root, "upload.zip");
        await File.WriteAllBytesAsync(archive, Archive("1.0.0", null, "uploaded-source"));
        var uploaded = await _service.StageAsync(ExtensionSdkV1.VerifyArchive(archive, Hash(await File.ReadAllBytesAsync(archive)),
            Path.Combine(_root, "extensions", "uploaded")));
        uploaded = await ApproveAsync(uploaded);
        uploaded = await _service.ActivateAsync(uploaded.Id, uploaded.Revision);
        Assert.False(uploaded.UpdatesItself);
        var refused = await Assert.ThrowsAsync<InvalidOperationException>(() => _service.SetUpdatesItselfAsync(uploaded.Id, true, uploaded.Revision));
        Assert.Equal("Fixture source didn't come from a catalog, so there's nowhere to look for a newer version.", refused.Message);
        // Trust in one catalog isn't trust in the next.
        await _service.SetUpdatesNewExtensionsAsync(false, _reviewer);
        var other = await _service.AddRegistryAsync(new("Other", "https://another.example.test/index.json"));
        Assert.False((await InstallAsync("1.1.0", id: "another-source", catalog: other)).UpdatesItself);
    }

    [Fact]
    public async Task TheSwitchNeedsTheInstalledPackageAsItWasRead()
    {
        var first = await InstallAsync("1.0.0");
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => _service.SetUpdatesItselfAsync(first.Id, true, first.Revision - 1));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => _service.SetUpdatesItselfAsync(Guid.CreateVersion7(), true, 0));
        var second = await InstallAsync("2.0.0");
        first = (await _service.ListPackagesAsync()).Single(item => item.Id == first.Id);
        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.SetUpdatesItselfAsync(first.Id, true, first.Revision));
        Assert.Equal(second.Revision, (await _service.SetUpdatesItselfAsync(second.Id, false, second.Revision)).Revision);
    }

    [Fact]
    public async Task AnUpdateInstalledWhileAllstarrStartsIsNotReplacedByTheVersionBeforeIt()
    {
        await InstallAsync("1.0.0", id: "a-source");
        await SelfUpdatingAsync("1.0.0");
        Offer("2.0.0");
        var claim = (await CheckAsync())!;
        await _runtime.StopAsync(default);

        // Allstarr starts again. The first extension takes a while to come back, and the update that was waiting runs.
        using var comingBack = new ManualResetEventSlim();
        var registry = new Registrations { HoldsUp = ("a-source", comingBack) };
        await using var restarted = _runtimeWith(registry);
        var handler = new ExtensionUpdateJobHandler(_service, _manager, restarted, _clock, NullLogger<ExtensionUpdateJobHandler>.Instance, [_playing], _deliveries.Object);
        await restarted.StartAsync(default);
        await registry.Held.Task.WaitAsync(TimeSpan.FromSeconds(10));
        var update = Task.Run(() => handler.ExecuteAsync(new DurableJobExecutionContext(claim, Mock.Of<IServiceProvider>()), default));
        // Checked and approved, the new version waits for its turn behind the extension that is coming back.
        for (var tries = 0; tries < 200 && (await _service.ListPackagesAsync(Id)).All(item => item.Version != "2.0.0" || item.State == ExtensionPackageState.ReviewRequired); tries++)
            await Task.Delay(50);
        await Task.Delay(500);
        comingBack.Set();
        Assert.Equal(DurableJobCompletionKind.Succeeded, (await update).Kind);
        await restarted.Restored;

        Assert.Equal("2.0.0", (await _service.ListPackagesAsync(Id)).Single(item => item.State == ExtensionPackageState.Active).Version);
        Assert.True(registry.Inner.TryGet(Id, out var running));
        Assert.Equal("Fixture source 2.0.0", running!.Description);
        Assert.True(registry.Inner.TryGet("a-source", out _));
    }

    private async Task<ExtensionPackageRecord> SelfUpdatingAsync(string version, string? change = null)
    {
        var package = await InstallAsync(version, change);
        return await _service.SetUpdatesItselfAsync(package.Id, true, package.Revision);
    }

    private async Task<ExtensionPackageRecord> InstallAsync(string version, string? change = null, string? deny = null,
        ExtensionRegistryRecord? catalog = null, string id = Id, string? address = null)
    {
        var offer = Offer(version, change, catalog, id, address);
        var package = await _manager.StageExtensionAsync(offer.Url, Hash(_catalogs.Packages[offer.Url]), (catalog ?? _catalog).Id, true);
        package = await ApproveAsync(package, deny);
        return await _runtime.ActivateAsync(package.Id, package.Revision);
    }

    private async Task<ExtensionPackageRecord> ApproveAsync(ExtensionPackageRecord package, string? deny = null) =>
        await _service.ReviewAsync(package.Id, _reviewer, package.Revision, (await _service.ListPermissionReviewsAsync(package.Id))
            .Select(item => new ExtensionPermissionDecisionInput(item.PermissionKind, item.PermissionValue, item.PermissionValue != deny)).ToArray());

    // Runs the daily check and returns the job it queued, claimed the way the worker claims it.
    private async Task<DurableJobClaim?> CheckAsync()
    {
        await _check.RunAsync(default);
        var claim = await _jobs.ClaimNextAsync("fixture", [ExtensionUpdateJobHandler.Type]);
        if (claim != null) Assert.True((await new DurableJobContextAuthorizer(_factory).ReauthorizeAsync(claim)).Authorized);
        return claim;
    }

    private Task<DurableJobCompletion> RunAsync(DurableJobClaim claim) =>
        _handler.ExecuteAsync(new DurableJobExecutionContext(claim, Mock.Of<IServiceProvider>()), default);

    private async Task<DurableJobCompletion> CheckAndRunAsync()
    {
        var claim = await CheckAsync();
        Assert.NotNull(claim);
        // A second check while one is queued or running adds nothing.
        await _check.RunAsync(default);
        Assert.Null(await _jobs.ClaimNextAsync("fixture", [ExtensionUpdateJobHandler.Type]));
        var completion = await RunAsync(claim);
        await _jobs.CompleteAsync(claim, completion);
        return completion;
    }

    private async Task<ExtensionPackageRecord> RunningAsync() =>
        (await _service.ListPackagesAsync()).Single(item => item.State == ExtensionPackageState.Active);

    private async Task<(string Outcome, string Message)[]> ActivityAsync()
    {
        await using var db = _factory.CreateDbContext();
        var events = await db.AuditEvents.AsNoTracking().Where(item => item.Category == ExtensionControlPlaneService.UpdateActivityCategory)
            .OrderBy(item => item.CreatedAt).ToArrayAsync();
        Assert.All(events, item => Assert.Null(item.ActorUserId));
        return events.Select(item => (item.Outcome, JsonDocument.Parse(item.DetailsJson).RootElement.GetProperty("message").GetString()!)).ToArray();
    }

    private (string Url, byte[] Archive) Offer(string version, string? change = null, ExtensionRegistryRecord? catalog = null,
        string id = Id, string? address = null)
    {
        var url = address ?? (id == Id ? $"https://packages.example.test/{version}.zip" : $"https://packages.example.test/{id}-{version}.zip");
        var archive = change == "damaged archive" ? Encoding.UTF8.GetBytes("not an archive") : Archive(version, change, id);
        _catalogs.Packages[url] = archive;
        var offers = _catalogs.Offers.TryGetValue((catalog ?? _catalog).RegistryUrl, out var known) ? known : _catalogs.Offers[(catalog ?? _catalog).RegistryUrl] = [];
        offers.RemoveAll(item => item.Id == id);
        offers.Add((id, version, url, address?.EndsWith(".sflx", StringComparison.Ordinal) == true ? ""
            : change == "checksum" ? new string('a', 64) : Hash(archive)));
        return (url, archive);
    }

    private static string Hash(byte[] archive) => Convert.ToHexString(SHA256.HashData(archive)).ToLowerInvariant();

    private static byte[] Archive(string version, string? change, string id)
    {
        using var content = new MemoryStream();
        using (var archive = new ZipArchive(content, ZipArchiveMode.Create, true))
        {
            Write("manifest.json", Manifest(change == "other version inside" ? "1.9.0" : version, change, id));
            Write("index.js", change switch
            {
                "broken script" => "throw new Error('broken');",
                "missing hook" => "registerExtension({ getTrack: function() { return null; } });",
                "slow search" => "registerExtension({ searchTracks: function() { fetch('https://api.example.test/hold'); return { items: [] }; }, getTrack: function() { return null; } });",
                "new use" => "registerExtension({ searchTracks: function() { return { items: [] }; }, getTrack: function() { return null; }, fetchLyrics: function() { return null; } });",
                _ => $"{Script} // {version}"
            });
            void Write(string name, string text)
            {
                using var writer = new StreamWriter(archive.CreateEntry(name).Open());
                writer.Write(text);
            }
        }
        return content.ToArray();
    }

    private static string Manifest(string version, string? change, string id = Id)
    {
        var permissions = new List<object> { new { kind = "network", value = "https://api.example.test/", required = true } };
        if (change == "address") permissions.Add(new { kind = "network", value = "https://second.example.test/", required = true });
        if (change == "optional address") permissions.Add(new { kind = "network", value = "https://second.example.test/", required = false });
        if (change == "wider address") permissions.Add(new { kind = "network", value = "https://*.example.test/", required = false });
        if (change == "credential setting") permissions.Add(new { kind = "secret", value = "servicePassword", required = false });
        if (change == "credential") permissions.Add(new { kind = "secret", value = "accountToken", required = false });
        if (change == "cache") permissions.Add(new { kind = "cache", value = "covers", required = false });
        var capabilities = new List<object> { new { kind = "metadata", hooks = new[] { "searchTracks", "getTrack" }, accountScopes = Array.Empty<string>(), accountRequired = false } };
        if (change == "new use") capabilities.Add(new { kind = "lyrics", hooks = new[] { "fetchLyrics" }, accountScopes = Array.Empty<string>(), accountRequired = false });
        var manifest = new Dictionary<string, object>
        {
            ["id"] = id,
            ["displayName"] = "Fixture source",
            ["description"] = "Fixture source " + version,
            ["version"] = version,
            ["sdkVersion"] = "1",
            ["entryPoint"] = "index.js",
            ["capabilities"] = capabilities,
            ["permissions"] = permissions
        };
        if (change?.StartsWith("credential setting", StringComparison.Ordinal) == true) manifest["settings"] = new[] { new { key = "servicePassword", label = "Service password", type = "password" } };
        if (change == "unknown feature") manifest["requiredRuntimeFeatures"] = new[] { "futureFeature@999" };
        if (change == "sign-in")
        {
            manifest["requiredRuntimeFeatures"] = new[] { "signedSession@1" };
            manifest["signedSession"] = new { @namespace = "fixture-v1", baseUrl = "https://login.example.test/v1" };
        }
        return JsonSerializer.Serialize(manifest);
    }

    private static ProviderExecutionContext Context() => new(new(ProviderActorKind.User, Guid.CreateVersion7(), new("jellyfin", "fixture", "listener")), Id, null,
        new(new(ProviderAudioQuality.Any, ProviderAudioQuality.HighResolution, true), ProviderExplicitContentPolicy.Allow, true, false, true, [Id]),
        "search", "search", DateTimeOffset.UtcNow.AddMinutes(1), default);

    public async Task DisposeAsync()
    {
        await _runtime.DisposeAsync();
        _manager.Dispose();
        _settings.Dispose();
        _catalogs.Dispose();
        await _database.DisposeAsync();
        Directory.Delete(_root, true);
    }

    private sealed class Playing : IPlaybackActivitySource
    {
        public PlaybackActivityState[] States { get; set; } = [];
        public IReadOnlyList<PlaybackActivityState> GetActivePlaybackStates(TimeSpan maxAge) => States;
    }

    private sealed class Registrations : IDynamicProviderRegistry
    {
        public ProviderRegistry Inner { get; } = new([]);
        public bool FailNext { get; set; }
        /// <summary>An extension whose registration waits until it is let go.</summary>
        public (string Id, ManualResetEventSlim Until)? HoldsUp { get; set; }
        public TaskCompletionSource Held { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void RegisterOrReplaceExtension(ProviderRegistration registration)
        {
            if (HoldsUp is { } held && held.Id == registration.Descriptor.Id)
            {
                Held.TrySetResult();
                held.Until.Wait(TimeSpan.FromSeconds(30));
            }
            if (FailNext)
            {
                FailNext = false;
                throw new InvalidOperationException("The extension can't be registered.");
            }
            Inner.RegisterOrReplaceExtension(registration);
        }

        public bool RemoveExtension(string providerId) => Inner.RemoveExtension(providerId);
    }

    private sealed class Catalogs : HttpMessageHandler
    {
        public Dictionary<string, List<(string Id, string Version, string Url, string Sha256)>> Offers { get; } = [];
        public Dictionary<string, byte[]> Packages { get; } = [];
        public HashSet<string> Unreachable { get; } = [];
        public List<string> Requests { get; } = [];
        public Action? BeforePackage { get; set; }
        public TaskCompletionSource? Hold { get; set; }
        public TaskCompletionSource Held { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var address = request.RequestUri!.AbsoluteUri;
            if (address == "https://api.example.test/hold")
            {
                Held.TrySetResult();
                if (Hold != null) await Hold.Task.WaitAsync(cancellationToken);
                return new(HttpStatusCode.OK) { Content = new StringContent("{}"), RequestMessage = request };
            }
            Requests.Add(address);
            if (Unreachable.Contains(address)) return new(HttpStatusCode.ServiceUnavailable) { RequestMessage = request };
            if (Offers.TryGetValue(address, out var offers))
                return new(HttpStatusCode.OK)
                {
                    RequestMessage = request,
                    Content = new StringContent(JsonSerializer.Serialize(new
                    {
                        extensions = offers.Select(item => new { id = item.Id, version = item.Version, downloadUrl = item.Url, sha256 = item.Sha256 })
                    }))
                };
            if (!Packages.TryGetValue(address, out var archive)) return new(HttpStatusCode.NotFound) { RequestMessage = request };
            BeforePackage?.Invoke();
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(archive), RequestMessage = request };
        }
    }
}
