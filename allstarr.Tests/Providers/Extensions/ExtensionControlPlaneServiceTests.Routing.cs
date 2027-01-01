using allstarr.Core.Providers;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using allstarr.Providers.Contracts;
using allstarr.Core.Downloads;
using allstarr.Providers.Extensions;
using allstarr.Core.Health;
using allstarr.Core.Identity;
using allstarr.Core.Matching;
using allstarr.Core.Operations;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace allstarr.Tests;

public sealed partial class ExtensionControlPlaneServiceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SignedConnections_ListenerRoutesOnlySignedInAudience(bool personal)
    {
        var fixture = await SignedRoutesAsync("tidal-web", personal);
        foreach (var capability in new[] { ProviderCapabilityKind.Metadata, ProviderCapabilityKind.Streaming, ProviderCapabilityKind.Download })
        {
            var resolved = await fixture.Accounts.ResolveAsync(new(fixture.Protocol.RequireActor(), fixture.Signed.ExtensionId,
                capability, null, [ProviderAccountScope.Shared, ProviderAccountScope.Personal]));
            Assert.Equal(fixture.Account.Id, resolved?.Account.AccountId);
            Assert.Equal(fixture.Account.Revision, resolved?.Account.Revision);
            Assert.Null(await fixture.Accounts.ResolveAsync(new(fixture.Protocol.RequireActor(), fixture.Expired.ExtensionId,
                capability, null, [ProviderAccountScope.Shared, ProviderAccountScope.Personal])));
        }
        Assert.Equal(0, fixture.Handler.CatalogCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SignedConnections_ListenerSearchAndMetadataUseSettingsWithoutASecret(bool personal)
    {
        var fixture = await SignedRoutesAsync("tidal-web", personal);
        var gateway = new ProtocolProviderGateway(fixture.Router, fixture.Registry, fixture.Clients, audioVerifier: FixtureAudioVerifier.Instance);
        var result = await gateway.SearchAsync(fixture.Protocol, "The Infamous Stringdusters Get Lucky", 40, 0, 0);
        var song = Assert.Single(result.Songs);
        Assert.Equal(fixture.Signed.ExtensionId, song.ExternalProvider);
        Assert.Equal("Get Lucky GB", song.Title);
        Assert.Equal("Get Lucky GB", (await gateway.GetSongAsync(fixture.Protocol, fixture.Signed.ExtensionId, "detail"))?.Title);
        Assert.True(fixture.Handler.CatalogCalls >= 2);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var account = await db.ProviderAccounts.SingleAsync(item => item.Id == fixture.Account.Id);
            var settings = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(account.SettingsJson)!;
            settings["countryCode"] = JsonSerializer.SerializeToElement("CA");
            account.SettingsJson = JsonSerializer.Serialize(settings);
            account.Revision++;
            await db.SaveChangesAsync();
        }
        var updated = await gateway.SearchAsync(fixture.Protocol, "Get Lucky", 40, 0, 0);
        Assert.Equal("Get Lucky CA", Assert.Single(updated.Songs).Title);
    }

    [Theory]
    [InlineData("amazon", false, true)]
    [InlineData("amazon", true, true)]
    [InlineData("tidal-web", false, true)]
    [InlineData("tidal-web", true, true)]
    [InlineData("tidal-web", false, false)]
    [InlineData("tidal-web", true, false)]
    public async Task SignedConnections_ListenerStreamingPreparesDownloadWithTheSelectedSession(
        string name, bool personal, bool requiresPreparation)
    {
        var fixture = await SignedRoutesAsync(name, personal, requiresPreparation);
        await using var runtime = fixture.Runtime;
        var gateway = new ProtocolProviderGateway(fixture.Router, fixture.Registry, fixture.Clients, audioVerifier: FixtureAudioVerifier.Instance);
        var stream = await gateway.OpenStreamAsync(fixture.Protocol, fixture.Signed.ExtensionId, "track",
            ProviderAudioQuality.Any, null);
        Assert.NotNull(stream);
        using (stream.Response)
            Assert.Equal(new byte[] { 1, 2, 3, 4 }, await stream.Response.Content.ReadAsByteArrayAsync());
        Assert.Single(Directory.GetDirectories(fixture.Options.RootPath));
        await fixture.Clock.WaitForTimersAsync(TimeSpan.FromSeconds(10));
        fixture.Clock.Advance(TimeSpan.FromSeconds(10));
        Assert.Empty(Directory.GetDirectories(fixture.Options.RootPath));
        Assert.True(fixture.Handler.CatalogCalls >= (requiresPreparation ? 2 : 1));
    }

    [Theory]
    [InlineData("amazon")]
    [InlineData("tidal-web")]
    public async Task SignedConnections_AutomaticStreamingCheckUsesTheSharedSession(string name)
    {
        var fixture = await SignedRoutesAsync(name, false);
        await using var runtime = fixture.Runtime;
        using var selector = new ProviderCtsTrackSelector(_factory);
        var runner = new ProviderCtsDiagnosticRunner(fixture.Registry, fixture.Accounts, selector, new ProviderRuntimeHealth(),
            sessions: new ProviderCheckSessions(_factory, fixture.Runtime));
        var result = await runner.MeasureAsync(fixture.Protocol.RequireActor(), fixture.Signed.ExtensionId,
            fixture.Account.Id, ProviderAudioQuality.Any, "signed-streaming-check");
        Assert.True(result.Succeeded, result.Stage + ": " + result.Error);
        Assert.Equal("search", result.SelectionMode);
        Assert.Equal(4, result.SampleBytes);
        Assert.Single(Directory.GetDirectories(fixture.Options.RootPath));
        await fixture.Clock.WaitForTimersAsync(TimeSpan.FromSeconds(10));
        fixture.Clock.Advance(TimeSpan.FromSeconds(10));
        Assert.Empty(Directory.GetDirectories(fixture.Options.RootPath));
    }

    [Fact]
    public async Task SignedConnections_ExpiredPersonalConnectionFallsBackToSignedInSharedConnection()
    {
        var fixture = await SignedRoutesAsync("tidal-web", false);
        var personal = await AddAccountAsync(fixture.Signed.ExtensionId);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.ProviderAccounts.SingleAsync(item => item.Id == personal.Id)).OwnerUserId = fixture.Protocol.RequireActor().EffectiveUserId;
            await db.SaveChangesAsync();
        }
        fixture.Handler.ExpiresAt = "2020-01-01T00:00:00Z";
        await fixture.Runtime.CompleteSignedSessionGrantAsync(fixture.Signed.Id, fixture.Signed.Revision, "grant-1", accountId: personal.Id);
        Assert.Equal(ExtensionSessionStates.Expired,
            (await fixture.Runtime.SignedSessionStatusAsync(fixture.Signed.Id, accountId: personal.Id)).State);
        var resolved = await fixture.Accounts.ResolveAsync(new(fixture.Protocol.RequireActor(), fixture.Signed.ExtensionId,
            ProviderCapabilityKind.Metadata, null));
        Assert.Equal(fixture.Account.Id, resolved?.Account.AccountId);
    }

    // The sign-in is for asking the service. What Allstarr stored under its account, such as where else a song is, stays readable.
    [Fact]
    public async Task SignedConnections_ASongOfASignedOutServiceStillFindsItsOtherSources()
    {
        var fixture = await SignedRoutesAsync("tidal-web", false);
        await using var runtime = fixture.Runtime;
        var (actor, signedOut, other) = (fixture.Protocol.RequireActor(), fixture.Expired.ExtensionId, fixture.Signed.ExtensionId);
        ProviderAccountRecord owner;
        await using (var db = await _factory.CreateDbContextAsync())
            owner = await db.ProviderAccounts.SingleAsync(item => item.ProviderId == signedOut && item.OwnerUserId == null);
        Assert.Null(await fixture.Accounts.ResolveAsync(new(actor, signedOut, ProviderCapabilityKind.Streaming, null)));
        var storage = new DurableStorageState(_database.StorageOptions);
        storage.Set(DurableStorageReadiness.Ready, "fixture");
        var identities = new TrackIdentityService(_factory, storage, new SystemPlatformClock());
        var recording = (await identities.CreateRecordingAsync(actor, "signed-out-song")).Recording.Id;
        var song = await LinkAsync(signedOut, owner);
        await LinkAsync(other, fixture.Account);
        var router = new ProviderRouter(fixture.Registry, fixture.Accounts, new RuntimeProviderRouteHealthSource(new ProviderRuntimeHealth()),
            Mock.Of<IProviderRouteSidecarSource>(), identities);

        Assert.Equal([other], await SourcesAsync(savedOnly: false));
        // A copy that is saved already needs nothing from its service either.
        Assert.Equal([other, signedOut], await SourcesAsync(savedOnly: true));

        async Task<ProviderExternalResourceId> LinkAsync(string provider, ProviderAccountRecord account)
        {
            var track = new ProviderExternalResourceId(provider, ProviderResourceKind.Track, "track");
            var context = new ProviderExecutionContext(actor, provider, new(account.Id, provider, account.Scope, account.Revision, true,
                account.OwnerUserId, "fixture"), new(new(ProviderAudioQuality.Any, ProviderAudioQuality.HighResolution, true),
                ProviderExplicitContentPolicy.Allow, true, true, true, [provider]), "link", "signed-out-song", fixture.Protocol.Deadline, default);
            var link = await identities.LinkAsync(context, new(recording, track, ProviderIdentityScope.Account,
                ProviderIdentityVerification.Verified, "availability", 1));
            Assert.Equal(TrackIdentityLinkStatus.Created, link.Status);
            return track;
        }

        async Task<string[]> SourcesAsync(bool savedOnly) => (await router.PlanAsync<IProviderStreamingCapability>(new(
            ProviderCapabilityKind.Streaming, actor, new(new(ProviderAudioQuality.Any, ProviderAudioQuality.HighResolution, true),
                ProviderExplicitContentPolicy.Allow, true, true, true, [other, signedOut]), "play", "signed-out-song",
            fixture.Protocol.Deadline, [other, signedOut],
            [new(other, availableQualities: [ProviderAudioQuality.Any]), new(signedOut, availableQualities: [ProviderAudioQuality.Any])], song)
        { CacheOnly = savedOnly })).Candidates.Select(candidate => candidate.Provider.Id).ToArray();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SignedConnections_ListenerDownloadUsesTheSelectedAccount(bool personal)
    {
        var fixture = await SignedRoutesAsync("tidal-web", personal);
        var provider = fixture.Signed.ExtensionId;
        var track = new ProviderExternalResourceId(provider, ProviderResourceKind.Track, "track");
        var plan = await fixture.Router.PlanAsync<IProviderDownloadCapability>(new(
            ProviderCapabilityKind.Download, fixture.Protocol.RequireActor(),
            new(new(ProviderAudioQuality.Any, ProviderAudioQuality.HighResolution, true),
                ProviderExplicitContentPolicy.Allow, false, true, true, [provider]),
            "download", "fixture", fixture.Protocol.Deadline, [provider],
            [new(provider, availableQualities: [ProviderAudioQuality.Any])], track, "download"));
        var candidate = Assert.Single(plan.Candidates);
        Assert.Equal(fixture.Account.Id, candidate.Context.Account?.AccountId);
        var availability = await candidate.Implementation.CheckAvailabilityAsync(candidate.Context, new(track));
        Assert.True(availability.IsSuccess);
        var job = Guid.CreateVersion7();
        var workspace = fixture.Artifacts.CreateTransientWorkspace(new(fixture.Protocol.RequireActor().EffectiveUserId,
            job, provider, fixture.Account.Id, "download"));
        try
        {
            var result = await candidate.Implementation.DownloadAsync(candidate.Context,
                new(track, job, workspace.Reference, ProviderAudioQuality.Any));
            Assert.True(result.IsSuccess, result.Error?.Kind.ToString());
            var artifact = await fixture.Artifacts.ResolveTransientAsync(workspace, result.RequireValue());
            Assert.Equal(new byte[] { 1, 2, 3, 4 }, await File.ReadAllBytesAsync(artifact.SourcePath));
        }
        finally { fixture.Artifacts.DeleteTransientWorkspace(workspace); }
    }

    [Fact]
    public async Task RemovedSignedConnection_CannotBeUsedByAnExistingRoute()
    {
        var fixture = await SignedRoutesAsync("tidal-web", false);
        var provider = fixture.Signed.ExtensionId;
        var track = new ProviderExternalResourceId(provider, ProviderResourceKind.Track, "track");
        var plan = await fixture.Router.PlanAsync<IProviderDownloadCapability>(new(
            ProviderCapabilityKind.Download, fixture.Protocol.RequireActor(),
            new(new(ProviderAudioQuality.Any, ProviderAudioQuality.HighResolution, true),
                ProviderExplicitContentPolicy.Allow, false, true, true, [provider]),
            "download", "fixture", fixture.Protocol.Deadline, [provider],
            [new(provider, availableQualities: [ProviderAudioQuality.Any])], track, "download"));
        var candidate = Assert.Single(plan.Candidates);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var account = await db.ProviderAccounts.SingleAsync(item => item.Id == fixture.Account.Id);
            account.SettingsJson = """{"__removed":true,"__extensionSessionSource":"local"}""";
            await db.SaveChangesAsync();
        }
        var calls = fixture.Handler.CatalogCalls;

        var result = await candidate.Implementation.CheckAvailabilityAsync(candidate.Context, new(track));

        Assert.Equal(ProviderErrorKind.Forbidden, result.Error?.Kind);
        Assert.Equal(calls, fixture.Handler.CatalogCalls);
    }

    [Fact]
    public async Task SignedConnections_UnreadableStoredSessionLeavesThatServiceSignedOutWithoutFailingRoutes()
    {
        var fixture = await SignedRoutesAsync("tidal-web", false);
        await using var runtime = fixture.Runtime;
        var actor = fixture.Protocol.RequireActor();
        Assert.NotNull(await fixture.Accounts.ResolveAsync(new(actor, fixture.Signed.ExtensionId, ProviderCapabilityKind.Metadata, null)));
        // A restored backup brings session files whose protection keys this server doesn't have.
        var files = Directory.GetFiles(Path.Combine(_root, "extensions", ".runtime", fixture.Signed.ExtensionId),
            "signed-session-*.protected", SearchOption.AllDirectories);
        Assert.NotEmpty(files);
        foreach (var file in files)
            await File.WriteAllTextAsync(file, new EphemeralDataProtectionProvider().CreateProtector("other").Protect("{}"));

        Assert.Null(await fixture.Accounts.ResolveAsync(new(actor, fixture.Signed.ExtensionId, ProviderCapabilityKind.Metadata, null)));
        Assert.Null(await fixture.Accounts.ResolveAsync(new(actor, fixture.Signed.ExtensionId, ProviderCapabilityKind.Metadata, null)));

        var view = await runtime.SignedSessionStatusAsync(fixture.Signed.Id, accountId: fixture.Account.Id);
        Assert.Equal(ExtensionSessionStates.SignedOut, view.State);
        Assert.Equal("session_unreadable", view.ReasonCode);
        // Each unreadable file is reported once, however many requests ran into it.
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal(files.Length, await db.ExtensionLogs.CountAsync(item => item.ExtensionPackageId == fixture.Signed.Id &&
            item.EventCode == "session.load-failed"));
    }

    [Fact]
    public async Task SignInCheck_ExtensionNotYetRunningCountsAsSignedOut()
    {
        var fixture = await SignedRoutesAsync("tidal-web", false);
        await using var runtime = fixture.Runtime;
        var registry = new ProviderRegistry([]);
        // Started but not yet restored: the package is active in the database and has no runtime.
        await using var idle = new ExtensionRuntimeCoordinator(_factory, _service, registry, registry, fixture.Clients,
            Mock.Of<allstarr.Providers.Spotify.IProviderAccountSecretAccessor>(MockBehavior.Strict),
            fixture.Artifacts, fixture.Options, _configuration, NullLogger<ExtensionRuntimeCoordinator>.Instance);

        Assert.True(await new ProviderCheckSessions(_factory, runtime).IsSignedInAsync(fixture.Signed.ExtensionId, fixture.Account.Id, default));
        Assert.False(await new ProviderCheckSessions(_factory, idle).IsSignedInAsync(fixture.Signed.ExtensionId, fixture.Account.Id, default));
    }

    private async Task<SignedRouteFixture> SignedRoutesAsync(string signedName, bool personal, bool requiresPreparation = true)
    {
        var listener = Guid.CreateVersion7();
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.Users.Add(TestRows.User(listener, "listener", "Listener", instance: "fixture"));
            await db.SaveChangesAsync();
        }
        var registry = new ProviderRegistry([]);
        var handler = new RoutingSessionHandler();
        var clients = new Mock<IHttpClientFactory>();
        clients.Setup(item => item.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(handler, false));
        var options = new ProviderDownloadWorkspaceOptions { RootPath = Path.Combine(_root, "route-downloads"), MaximumArtifactBytes = 1024 };
        var artifacts = new ProviderDownloadArtifactResolver(Mock.Of<IProviderDownloadArtifactStore>(), options, audioVerifier: FixtureAudioVerifier.Instance);
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var runtime = new ExtensionRuntimeCoordinator(_factory, _service, registry, registry, clients.Object,
            Mock.Of<allstarr.Providers.Spotify.IProviderAccountSecretAccessor>(MockBehavior.Strict),
            artifacts, options,
            _configuration, NullLogger<ExtensionRuntimeCoordinator>.Instance, timeProvider: clock);
        var signed = await RoutingPackageAsync(signedName, requiresPreparation);
        signed = await runtime.ActivateAsync(signed.Id, signed.Revision);
        var view = await runtime.CompleteSignedSessionGrantAsync(signed.Id, signed.Revision, "grant-1");
        Assert.Equal(ExtensionSessionStates.SignedIn, view.State);
        ProviderAccountRecord account;
        await using (var db = await _factory.CreateDbContextAsync())
        {
            account = await db.ProviderAccounts.SingleAsync(item => item.Id == view.AccountId);
            if (personal) account.OwnerUserId = listener;
            var settings = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(account.SettingsJson)!;
            settings["countryCode"] = JsonSerializer.SerializeToElement("GB");
            account.SettingsJson = JsonSerializer.Serialize(settings);
            account.Revision++;
            await db.SaveChangesAsync();
        }
        var expired = await RoutingPackageAsync(signedName == "amazon" ? "tidal-web" : "amazon");
        expired = await runtime.ActivateAsync(expired.Id, expired.Revision);
        handler.ExpiresAt = "2020-01-01T00:00:00Z";
        await runtime.CompleteSignedSessionGrantAsync(expired.Id, expired.Revision, "grant-1");
        Assert.Equal(ExtensionSessionStates.Expired, (await runtime.SignedSessionStatusAsync(expired.Id)).State);
        var other = await AddAccountAsync(expired.ExtensionId);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            (await db.ProviderAccounts.SingleAsync(item => item.Id == other.Id)).OwnerUserId = _reviewer;
            await db.SaveChangesAsync();
        }
        handler.ExpiresAt = "2099-01-01T00:00:00Z";
        await runtime.CompleteSignedSessionGrantAsync(expired.Id, expired.Revision, "grant-1", accountId: other.Id);
        var health = new RuntimeProviderRouteHealthSource(new ProviderRuntimeHealth());
        var accounts = new DurableProviderRouteAccountResolver(new ProviderAccountResolver(_factory), health,
            registry, new ProviderCheckSessions(_factory, runtime));
        var router = new ProviderRouter(registry, accounts, health, Mock.Of<IProviderRouteSidecarSource>(), Mock.Of<ITrackIdentityService>());
        var protocol = new ProtocolExecutionContext(ProtocolKind.Jellyfin, "fixture", "listener",
            new AllstarrPrincipal(listener, "jellyfin", "fixture", "listener", "Listener", false), "signed-routing",
            DateTimeOffset.UtcNow.AddMinutes(1), default);
        return new(signed, expired, account, accounts, router, registry, clients.Object, handler, protocol, options, artifacts, runtime, clock);
    }

    private async Task<ExtensionPackageRecord> RoutingPackageAsync(string name, bool requiresPreparation = true)
    {
        const string script = """
            var country = '';
            function authorize() {
              var response = session.signedFetch('GET', '/catalog', null, {});
              if (response.status !== 200) throw new Error('session unavailable');
            }
            function track(id) { return {id:id,name:'Get Lucky' + (country ? ' ' + country : ''),artists:'The Infamous Stringdusters'}; }
            registerExtension({
              initialize:function(settings){ country = settings.countryCode || ''; },
              customSearch:function(query,options){ authorize(); return options.filter === 'track' || options.filter === 'songs' ? [track('track')] : []; },
              getTrack:function(id){ authorize(); return track(id); },
              checkAvailability:function(){
                if (!requiresPreparation) throw new Error('availability must not run');
                authorize(); return {available:true,prepared_context:{ready:true}};
              },
              download:function(id,quality,path,progress,options){
                authorize();
                if (requiresPreparation && !options.preparedContext.ready) throw new Error('preparation missing');
                return file.download('https://api.zarz.moe/audio',path,{});
              }
            });
            """;
        var original = JsonNode.Parse(RepositoryFiles.Read("allstarr.Tests", "Fixtures", "Extensions", "Registry", name + ".json"))!;
        var features = original["requiredRuntimeFeatures"]!.AsArray();
        if (requiresPreparation && !features.Any(item => item!.GetValue<string>() == "preparedContext@1"))
            features.Add("preparedContext@1");
        var runtimeScript = "var requiresPreparation = " + (requiresPreparation ? "true" : "false") + ";\n" + script;
        var normalized = SpotiFlacExtensionCompatibility.NormalizeManifest(original.ToJsonString(), runtimeScript);
        var manifest = ExtensionSdkV1.ParseManifest(normalized);
        var path = Path.Combine(_root, "extensions", ".staging", name);
        Directory.CreateDirectory(path);
        await File.WriteAllTextAsync(Path.Combine(path, "manifest.json"), normalized);
        await File.WriteAllTextAsync(Path.Combine(path, "index.js"), runtimeScript);
        var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(name)));
        var package = await _service.StageAsync(new(manifest, hash, path, ExtensionSdkV1.ComputePackageContentSha256(path)));
        return await _service.ReviewAsync(package.Id, _reviewer, package.Revision,
            manifest.Permissions.Select(item => new ExtensionPermissionDecisionInput(item.Kind.ToString().ToLowerInvariant(), item.Value, true)).ToArray());
    }

    private sealed record SignedRouteFixture(ExtensionPackageRecord Signed, ExtensionPackageRecord Expired,
        ProviderAccountRecord Account, DurableProviderRouteAccountResolver Accounts, ProviderRouter Router,
        ProviderRegistry Registry, IHttpClientFactory Clients, RoutingSessionHandler Handler,
        ProtocolExecutionContext Protocol, ProviderDownloadWorkspaceOptions Options, ProviderDownloadArtifactResolver Artifacts,
        ExtensionRuntimeCoordinator Runtime, ManualTimeProvider Clock);

    private sealed class RoutingSessionHandler : HttpMessageHandler
    {
        public string ExpiresAt { get; set; } = "2099-01-01T00:00:00Z";
        public int CatalogCalls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/audio") return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new ByteArrayContent([1, 2, 3, 4]), RequestMessage = request });
            var body = path.EndsWith("/bootstrap", StringComparison.Ordinal) ? "{\"challenge_id\":\"challenge-1\"}"
                : path.EndsWith("/session/exchange", StringComparison.Ordinal)
                    ? JsonSerializer.Serialize(new { session_id = "session-1", session_secret = "secret-1", expires_at = ExpiresAt }) : "{}";
            if (path.EndsWith("/catalog", StringComparison.Ordinal))
            {
                Assert.True(request.Headers.Contains("X-Zarz-Signature"));
                CatalogCalls++;
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new StringContent(body, Encoding.UTF8, "application/json"), RequestMessage = request });
        }
    }
}
