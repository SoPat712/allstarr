using System.Net;
using allstarr.Core.Identity;
using allstarr.Core.Matching;
using allstarr.Core.Protocols;
using allstarr.Core.Routing;
using Microsoft.Extensions.Configuration;
using Moq;
using allstarr.Core.Capabilities;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Tests;

public sealed partial class TrackIdentityServiceTests
{
    [Fact]
    public async Task PlayedCatalogMetadataMakesTheExistingRecordingAvailableWithoutChangingItsIdentity()
    {
        var actor = Actor(_userA);
        var execution = Context(actor, "qobuz");
        var track = Track("qobuz", "played-track");
        var id = await _service.RememberSourceAsync(execution, track, "ext-qobuz-song-played-track", ProviderIdentityScope.Catalog);
        await _service.RememberPlaybackMetadataAsync(execution, track, new()
        { Title = "Played title", Artist = "Played artist", Duration = 180, Isrc = "USRC17607839" });
        await _service.RememberPlaybackMetadataAsync(execution, track, new()
        { Title = "Played title", Artist = "Played artist", Duration = 180, Isrc = "USRC17607839" });
        var evidence = await _service.GetRecordingAvailabilityAsync(Context(actor, "pandora"), "ext-qobuz-song-played-track");
        Assert.NotNull(evidence);
        Assert.Equal(id.ToString("D"), evidence.SampleId);
        Assert.Equal("Played title", evidence.Title);
        Assert.Equal("USRC17607839", evidence.Isrc);
        Assert.Equal(180000, evidence.DurationMilliseconds);
        await using var db = await _factory.CreateDbContextAsync();
        Assert.Single(await db.ExternalMetadataSnapshots.Where(item => item.ResourceKind == "playback-metadata").ToArrayAsync());
    }

    // A mix knows a song with its ISRC, a search without, and they took turns storing what they know.
    [Fact]
    public async Task CallersWhoKnowASongDifferently_DoNotTakeTurnsStoringIt()
    {
        var actor = Actor(_userA);
        var execution = Context(actor, "qobuz");
        var track = Track("qobuz", "taking-turns");
        await _service.RememberSourceAsync(execution, track, "ext-qobuz-song-taking-turns", ProviderIdentityScope.Catalog);
        Song Told(string? isrc, string? artistId, TimeSpan? precise = null, string title = "Weightless") => new()
        { Title = title, Artist = "Marconi Union", Artists = ["Marconi Union"], ArtistId = artistId, Isrc = isrc, Duration = 480, PreciseDuration = precise };

        for (var turn = 0; turn < 4; turn++)
        {
            await _service.RememberPlaybackMetadataAsync(execution, track, Told("GBAYE1100001", ""));
            await _service.RememberPlaybackMetadataAsync(execution, track, Told(null, null, TimeSpan.FromMilliseconds(480_250)));
        }

        await using var db = await _factory.CreateDbContextAsync();
        async Task<string[]> VersionsAsync() => await db.ExternalMetadataSnapshots.AsNoTracking().Where(item => item.ResourceKind == "playback-metadata")
            .OrderBy(item => item.SnapshotVersion).Select(item => item.PayloadJson).ToArrayAsync();
        var versions = await VersionsAsync();
        Assert.Equal(2, versions.Length);
        Assert.Contains("GBAYE1100001", versions[^1]);

        // Something nobody knew yet, and a new title, are still stored.
        await _service.RememberPlaybackMetadataAsync(execution, track, Told(null, "artist-1"));
        await _service.RememberPlaybackMetadataAsync(execution, track, Told(null, null, title: "Weightless (Ambient)"));
        versions = await VersionsAsync();
        Assert.Equal(4, versions.Length);
        Assert.Contains("artist-1", versions[2]);
        Assert.Contains("Weightless (Ambient)", versions[3]);
        Assert.DoesNotContain("GBAYE1100001", versions[3]);
    }

    [Fact]
    public async Task DescriptionsStoredAgainAndAgain_KeepOnlyTheLatestOfEach()
    {
        var actor = Actor(_userA);
        await using (var db = await _factory.CreateDbContextAsync())
        {
            for (var version = 1; version <= 9; version++) db.ExternalMetadataSnapshots.Add(Description("repeated", version, version % 2 == 0 ? "with" : "without"));
            db.ExternalMetadataSnapshots.Add(Description("once", 1, "with"));
            db.ExternalMetadataSnapshots.Add(Description("repeated", 10, "with", "track"));
            db.ExternalMetadataSnapshots.Add(Description("repeated", 11, "with", "track"));
            await db.SaveChangesAsync();
            var wanted = await db.ExternalMetadataSnapshots.SingleAsync(item => item.ResourceKind == "playback-metadata" && item.SnapshotVersion == 3);
            db.WantedSongs.Add(new()
            { Id = Guid.CreateVersion7(), OwnerUserId = _userA, Kind = "addition", SubjectKey = "wanted", Title = "Wanted", Artist = "Somebody", Reason = "test", ExternalSnapshotId = wanted.Id, FirstSeenAt = _clock.UtcNow, NextTryAt = _clock.UtcNow });
            await db.SaveChangesAsync();
        }

        await using (var db = await _factory.CreateDbContextAsync())
        {
            Assert.Equal(6, await SongMetadataRetention.PruneRepeatsAsync(db, default));
            Assert.Equal(0, await SongMetadataRetention.PruneRepeatsAsync(db, default));
        }

        await using var after = await _factory.CreateDbContextAsync();
        var repeated = CanonicalCatalogKeys.Hash("repeated");
        var kept = await after.ExternalMetadataSnapshots.Where(item => item.ExternalIdHash == repeated && item.ResourceKind == "playback-metadata")
            .OrderBy(item => item.SnapshotVersion).Select(item => item.SnapshotVersion).ToArrayAsync();
        Assert.Equal([3, 8, 9], kept);
        Assert.Equal(3, await after.ExternalMetadataSnapshots.CountAsync(item => item.ExternalIdHash != repeated || item.ResourceKind == "track"));

        ExternalMetadataSnapshotRecord Description(string song, int version, string payload, string kind = "playback-metadata") => new()
        {
            Id = Guid.CreateVersion7(),
            OwnerUserId = _userA,
            BackendInstanceId = "fixture",
            BackendPrincipalId = _userA.ToString("N"),
            Protocol = "jellyfin",
            ProviderId = "qobuz",
            ResourceKind = kind,
            ExternalIdHash = CanonicalCatalogKeys.Hash(song),
            SnapshotVersion = version,
            ProviderRevision = "playback:0",
            PayloadJson = $$"""{"Title":"{{payload}}"}""",
            PayloadSha256 = CanonicalCatalogKeys.Hash(payload),
            CorrelationId = "mixes",
            RetrievedAt = _clock.UtcNow
        };
    }

    // A song first played from a source that needs an account is remembered under that account. The search for the same
    // song at another source asks with that other source's account, and must still see what the song is.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecordingAvailabilityEvidence_ReadsASongRememberedUnderAnotherUsableAccount(bool askingAccount)
    {
        var actor = Actor(_userA);
        var community = await SeedSharedAccount("community-source");
        var source = Context(actor, "community-source", community);
        var track = Track("community-source", "tidal:1");
        var id = await _service.RememberSourceAsync(source, track, "ext-community-source-song-tidal:1", ProviderIdentityScope.Account);
        await _service.RememberPlaybackMetadataAsync(source, track, new()
        { Title = "The Black Dog", Artist = "Taylor Swift", Duration = 238, Isrc = "USUG12400910" });
        var asking = askingAccount ? Context(actor, "qobuz", await SeedSharedAccount("qobuz")) : Context(actor, "qobuz");

        var evidence = await _service.GetRecordingAvailabilityAsync(asking, "ext-community-source-song-tidal:1");

        Assert.NotNull(evidence);
        Assert.Equal(id.ToString("D"), evidence.SampleId);
        Assert.Equal("The Black Dog", evidence.Title);
        Assert.Equal(["Taylor Swift"], evidence.ArtistNames);
        Assert.Equal("USUG12400910", evidence.Isrc);
        Assert.Equal(238000, evidence.DurationMilliseconds);
        // Linked only under the other account, so not a source this one can already open.
        Assert.Empty(evidence.ProviderIds);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecordingAvailabilityEvidence_LeavesOutAnotherListenersAndDisabledAccounts(bool disabled)
    {
        var account = disabled ? await SeedSharedAccount("community-source") : await SeedUserAccount("community-source", _userB);
        var owner = Actor(disabled ? _userA : _userB);
        var track = Track("community-source", "tidal:2");
        await _service.RememberSourceAsync(Context(owner, "community-source", account), track,
            "ext-community-source-song-tidal:2", ProviderIdentityScope.Account);
        await _service.RememberPlaybackMetadataAsync(Context(owner, "community-source", account), track, new()
        { Title = "Private title", Artist = "Private artist", Duration = 200 });
        if (disabled)
        {
            await using var db = await _factory.CreateDbContextAsync();
            var stored = await db.ProviderAccounts.SingleAsync(item => item.Id == account.Id);
            stored.Enabled = false;
            await db.SaveChangesAsync();
        }

        Assert.Null(await _service.GetRecordingAvailabilityAsync(Context(Actor(_userA), "qobuz"), "ext-community-source-song-tidal:2"));
    }

    private async Task<ProviderAccountRecord> SeedSharedAccount(string providerId)
    {
        var account = new ProviderAccountRecord
        {
            Id = Guid.CreateVersion7(),
            ProviderId = providerId,
            DisplayName = $"{providerId} shared",
            Enabled = true,
            CreatedAt = _clock.UtcNow,
            UpdatedAt = _clock.UtcNow
        };
        await using var context = await _factory.CreateDbContextAsync();
        context.ProviderAccounts.Add(account);
        await context.SaveChangesAsync();
        return account;
    }

    // One recording on two albums of a service is still a song that service has. It used to be left out, so the search for
    // another source skipped a service that could play it.
    [Fact]
    public async Task RecordingAvailabilityEvidence_NamesAServiceThatHasTheRecordingTwice()
    {
        var actor = Actor(_userA);
        var recording = (await _service.CreateRecordingAsync(actor, "availability-two-copies", "USRC17607840")).Recording;
        await Link(recording.Id, Context(actor, "qobuz"), "verified-track");
        await Link(recording.Id, Context(actor, "deezer"), "album-copy");
        await Link(recording.Id, Context(actor, "deezer"), "deluxe-copy");
        await SeedAvailabilitySnapshot("verified-track");

        var evidence = await _service.GetRecordingAvailabilityAsync(Context(actor, "pandora"), recording.PublicId);

        var target = await _service.ResolveTargetAsync(Context(actor, "deezer"), recording.Id, new ProviderTrackIdentityTarget("deezer"));
        Assert.Equal(target!.ExternalId.Value, evidence!.ProviderIds["deezer"]);
        Assert.Equal("verified-track", evidence.ProviderIds["qobuz"]);
    }

    // The same recording on another album has that album's facts and often a code of its own.
    [Fact]
    public async Task RecordingAvailabilityEvidence_DescribesTheCopyAskedForAndKnowsEveryCode()
    {
        var actor = Actor(_userA);
        var recording = (await _service.CreateRecordingAsync(actor, "availability-two-codes", "GBAYE1600192")).Recording;
        await Link(recording.Id, Context(actor, "qobuz"), "album-copy");
        await Link(recording.Id, Context(actor, "qobuz"), "compilation-copy");
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.RecordingIdentifiers.Add(new()
            {
                Id = Guid.CreateVersion7(),
                RecordingId = recording.Id,
                Kind = RecordingIdentifierKinds.Isrc,
                Value = "GBAYE0200772",
                Source = "test",
                CreatedAt = _clock.UtcNow.AddDays(1)
            });
            await db.SaveChangesAsync();
        }
        await SeedAvailabilitySnapshot("album-copy", album: "The album", isrc: "GBAYE0200772");
        await SeedAvailabilitySnapshot("compilation-copy", album: "A compilation", isrc: "GBAYE1600192", retrievedAfter: TimeSpan.FromDays(1));

        var evidence = await _service.GetRecordingAvailabilityAsync(Context(actor, "pandora"), "ext-qobuz-song-album-copy");

        Assert.Equal("The album", evidence!.Album);
        Assert.Equal("GBAYE0200772", evidence.Isrc);
        Assert.Equal(["GBAYE0200772", "GBAYE1600192"], evidence.Isrcs);
    }

    [Fact]
    public async Task RecordingAvailabilityEvidence_ExcludesSuggestionsAndPrivateSnapshots()
    {
        var actor = Actor(_userA);
        var recording = (await _service.CreateRecordingAsync(actor, "availability-evidence", "USRC17607839")).Recording;
        await Link(recording.Id, Context(actor, "qobuz"), "verified-track");
        var account = await SeedUserAccount("deezer", _userB);
        await Link(recording.Id, Context(Actor(_userB), "deezer", account), "private-track", ProviderIdentityScope.Account);
        await _service.LinkAsync(Context(actor, "spotify"), new(recording.Id, Track("spotify", "suggested-track"),
            ProviderIdentityScope.Catalog, ProviderIdentityVerification.Verified, "automatic-suggestion", 1));
        await SeedAvailabilitySnapshot("private-track", "Private title");
        await SeedAvailabilitySnapshot("suggested-track", "Suggested title");
        await SeedAvailabilitySnapshot("verified-track");
        var evidence = await _service.GetRecordingAvailabilityAsync(Context(actor, "pandora"), recording.PublicId);
        Assert.NotNull(evidence);
        Assert.Equal(recording.Id.ToString("D"), evidence.SampleId);
        Assert.Equal("Retained title", evidence.Title);
        Assert.Equal(["Retained artist"], evidence.ArtistNames);
        Assert.Equal(180000, evidence.DurationMilliseconds);
        Assert.Equal("USRC17607839", evidence.Isrc);
        Assert.Equal("verified-track", Assert.Single(evidence.ProviderIds).Value);
    }

    [Theory]
    [InlineData(ProviderIdentityVerification.Pinned, "manual-review")]
    [InlineData(ProviderIdentityVerification.Verified, "manual-released")]
    [InlineData(ProviderIdentityVerification.Verified, "manual-replaced")]
    public async Task RecordingAvailabilityEvidence_ManualAssociationsPreventResolution(
        ProviderIdentityVerification verification, string method)
    {
        var actor = Actor(_userA);
        var recording = (await _service.CreateRecordingAsync(actor, "manual-evidence")).Recording;
        await Link(recording.Id, Context(actor, "spotify"), "verified-track");
        await SeedAvailabilitySnapshot("verified-track");
        Assert.NotNull(await _service.GetRecordingAvailabilityAsync(Context(actor, "pandora"), recording.PublicId));
        await _service.LinkAsync(Context(actor, "qobuz"), new(recording.Id, Track("qobuz", "manual-track"),
            ProviderIdentityScope.Catalog, verification, method, 1));
        Assert.Null(await _service.GetRecordingAvailabilityAsync(Context(actor, "pandora"), recording.PublicId));
    }

    [Fact]
    public async Task RecordingAvailabilityLink_ConflictingAndRejectedAssociationsRetainAuthority()
    {
        var actor = Actor(_userA);
        var first = (await _service.CreateRecordingAsync(actor, "first-recording")).Recording;
        var second = (await _service.CreateRecordingAsync(actor, "second-recording")).Recording;
        var execution = Context(actor, "pandora");
        await _service.LinkAsync(execution, new(first.Id, Track("pandora", "target-track"),
            ProviderIdentityScope.Catalog, ProviderIdentityVerification.Verified, "manual-released", 4));
        var result = await _service.LinkAsync(execution, new(second.Id, Track("pandora", "target-track"),
            ProviderIdentityScope.Catalog, ProviderIdentityVerification.Verified, "availability", 1));
        Assert.Equal(allstarr.Core.Matching.TrackIdentityLinkStatus.Conflict, result.Status);
        var retained = await _service.ResolveAsync(execution, Track("pandora", "target-track"));
        Assert.Equal(first.Id, retained!.CanonicalRecordingId);
        Assert.Equal("manual-released", retained.VerificationMethod);
        Assert.Equal(4, retained.DecisionVersion);
    }
    [Fact]
    public async Task RecordingAvailabilityLink_AccountMappingStaysPrivate()
    {
        var actor = Actor(_userA);
        var recording = (await _service.CreateRecordingAsync(actor, "private-availability")).Recording;
        var account = await SeedUserAccount("pandora", _userA);
        var other = await SeedUserAccount("pandora", _userB);
        await _service.LinkAsync(Context(actor, "pandora", account), new(recording.Id, Track("pandora", "private-target"),
            ProviderIdentityScope.Account, ProviderIdentityVerification.Verified, "availability", 1));
        Assert.NotNull(await _service.ResolveTargetAsync(Context(actor, "pandora", account), recording.Id, new("pandora")));
        Assert.Null(await _service.ResolveTargetAsync(Context(Actor(_userB), "pandora", other), recording.Id, new("pandora")));
        Assert.Null(await _service.ResolveTargetAsync(Context(actor, "pandora"), recording.Id, new("pandora")));
    }

    [Theory]
    [InlineData(ManualOverrideDecision.Pin)]
    [InlineData(ManualOverrideDecision.Reject)]
    public async Task RecordingAvailabilityEvidence_ActiveManualOverridePreventsResolution(ManualOverrideDecision decision)
    {
        var actor = Actor(_userA);
        var recording = (await _service.CreateRecordingAsync(actor, "manual-override-evidence")).Recording;
        await Link(recording.Id, Context(actor, "qobuz"), "verified-track");
        var snapshot = await SeedAvailabilitySnapshot("verified-track");
        Assert.NotNull(await _service.GetRecordingAvailabilityAsync(Context(actor, "pandora"), recording.PublicId));
        await using (var db = await _factory.CreateDbContextAsync())
        {
            db.ManualTrackOverrides.Add(new()
            {
                Id = Guid.CreateVersion7(),
                OwnerUserId = _userA,
                ExternalSnapshotId = snapshot.Id,
                SourceProviderId = "qobuz",
                SourceExternalIdHash = snapshot.ExternalIdHash,
                Decision = decision,
                DecisionVersion = 1,
                CreatedAt = _clock.UtcNow,
                TargetProviderId = decision == ManualOverrideDecision.Pin ? "qobuz" : null,
                TargetExternalId = decision == ManualOverrideDecision.Pin ? "manual-target" : null
            });
            await db.SaveChangesAsync();
        }
        Assert.Null(await _service.GetRecordingAvailabilityAsync(Context(actor, "pandora"), recording.PublicId));
    }

    [Fact]
    public async Task RecordingTarget_PicksStrongestOfSeveralVerifiedReleases()
    {
        var actor = Actor(_userA);
        var recording = (await _service.CreateRecordingAsync(actor, "several-releases")).Recording;
        var execution = Context(actor, "qobuz");
        await _service.LinkAsync(execution, new(recording.Id, Track("qobuz", "album-release"),
            ProviderIdentityScope.Catalog, ProviderIdentityVerification.Verified, "playlist-match", 2));
        await _service.LinkAsync(execution, new(recording.Id, Track("qobuz", "single-release"),
            ProviderIdentityScope.Catalog, ProviderIdentityVerification.Verified, "playlist-match", 5));
        await _service.LinkAsync(execution, new(recording.Id, Track("qobuz", "suggested-release"),
            ProviderIdentityScope.Catalog, ProviderIdentityVerification.Verified, "automatic-suggestion", 9));

        var target = await _service.ResolveTargetAsync(execution, recording.Id, new("qobuz"));

        Assert.Equal("single-release", target!.ExternalId.Value);
    }

    [Fact]
    public async Task RecordingAvailabilityLink_ManualPinPreventsCompetingAssociation()
    {
        var actor = Actor(_userA);
        var recording = (await _service.CreateRecordingAsync(actor, "pinned-availability")).Recording;
        var execution = Context(actor, "pandora");
        await _service.LinkAsync(execution, new(recording.Id, Track("pandora", "pinned-target"),
            ProviderIdentityScope.Catalog, ProviderIdentityVerification.Pinned, "manual-review", 2));
        var result = await _service.LinkAsync(execution, new(recording.Id, Track("pandora", "new-target"),
            ProviderIdentityScope.Catalog, ProviderIdentityVerification.Verified, "availability", 1));
        Assert.Equal(allstarr.Core.Matching.TrackIdentityLinkStatus.Conflict, result.Status);
        var target = await _service.ResolveTargetAsync(execution, recording.Id, new("pandora"));
        Assert.Equal("pinned-target", target!.ExternalId.Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecordingAvailabilityPlayback_ResolvesRetainedRecordingAndPersistsOnce(bool legacySource)
    {
        var actor = Actor(_userA);
        var recording = (await _service.CreateRecordingAsync(actor, "retained-playback", "USRC17607839")).Recording;
        await Link(recording.Id, Context(actor, "qobuz"), "verified-track");
        await SeedAvailabilitySnapshot("verified-track");
        var capability = new Mock<IProviderDownloadStreamingCapability>();
        capability.SetupGet(item => item.ProviderId).Returns("pandora");
        capability.SetupGet(item => item.Capability).Returns(ProviderCapabilityKind.Streaming);
        capability.SetupGet(item => item.SupportsRecordingAvailability).Returns(true);
        capability.Setup(item => item.ResolveRecordingAsync(It.IsAny<ProviderExecutionContext>(),
                It.IsAny<ProviderRecordingAvailabilityRequest>(), ProviderAudioQuality.Lossless))
            .ReturnsAsync((ProviderExecutionContext _, ProviderRecordingAvailabilityRequest request, ProviderAudioQuality _) =>
            {
                Assert.Equal(recording.Id.ToString("D"), request.SampleId);
                Assert.Equal("Retained title", request.Title);
                Assert.Equal("verified-track", request.ProviderIds["qobuz"]);
                return ProviderOutcome<ProviderRecordingAvailability>.Success(new(Track("pandora", "resolved-track")));
            });
        var lease = new ProviderStreamLease("lease", new Uri("https://media.example.test/track"),
            DateTimeOffset.UtcNow.AddMinutes(1), false, false, new("audio/flac", "flac", "flac"),
            ProviderStreamRetryBehavior.DoNotRetry, (_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            { Content = new ByteArrayContent([1, 2, 3, 4]) }));
        capability.Setup(item => item.GetStreamLeaseAsync(It.IsAny<ProviderExecutionContext>(),
                It.Is<ProviderStreamLeaseRequest>(request => request.TrackId.Value == "resolved-track")))
            .ReturnsAsync(ProviderOutcome<ProviderStreamLease>.Success(lease));
        var registry = new ProviderRegistry([new ProviderRegistration(new ProviderDescriptor("pandora", "Pandora", "Test provider",
            ProviderOrigin.BuiltIn, "1", "1", [new ProviderCapabilityDescriptor(ProviderCapabilityKind.Streaming,
                ProviderCapabilitySupportState.Supported, ProviderAccountRequirement.None, "1", ["getStreamLease"])],
            new ProviderPermissionDescriptor()), [capability.Object])]);
        var health = new Mock<IProviderRouteHealthSource>();
        health.Setup(item => item.Get(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<ProviderCapabilityKind>()))
            .Returns(new ProviderRouteHealthSnapshot(ProviderRouteHealthState.Healthy, false));
        var router = new ProviderRouter(registry, Mock.Of<IProviderRouteAccountResolver>(), health.Object,
            Mock.Of<IProviderRouteSidecarSource>(), _service);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["Providers:StreamingOrder"] = "pandora" }).Build();
        var gateway = new ProtocolProviderGateway(router, registry, Mock.Of<IHttpClientFactory>(MockBehavior.Strict),
            configuration, identities: _service, audioVerifier: FixtureAudioVerifier.Instance);
        var protocol = new ProtocolExecutionContext(ProtocolKind.Jellyfin, "fixture", _userA.ToString("N"),
            new AllstarrPrincipal(_userA, "jellyfin", "fixture", _userA.ToString("N"), "User", false), "retained-playback",
            DateTimeOffset.UtcNow.AddMinutes(1), default, new("client", "device"));
        for (var play = 0; play < 2; play++)
        {
            var opened = await gateway.OpenStreamAsync(protocol, legacySource ? "qobuz" : "allstarr",
                legacySource ? "verified-track" : recording.Id.ToString("D"), ProviderAudioQuality.Lossless, null);
            Assert.NotNull(opened);
            Assert.Equal("pandora", opened.ServingProviderId);
            opened.Response.Dispose();
        }
        capability.Verify(item => item.ResolveRecordingAsync(It.IsAny<ProviderExecutionContext>(),
            It.IsAny<ProviderRecordingAvailabilityRequest>(), It.IsAny<ProviderAudioQuality>()), Times.Once);
        await using var db = await _factory.CreateDbContextAsync();
        var persisted = await db.ProviderTrackIdentities.SingleAsync(item => item.ProviderId == "pandora");
        Assert.Equal(recording.Id, persisted.CanonicalRecordingId);
        Assert.Equal("availability", persisted.VerificationMethod);
        Assert.Equal(1, persisted.DecisionVersion);
    }

    private async Task<ExternalMetadataSnapshotRecord> SeedAvailabilitySnapshot(string externalId, string title = "Retained title",
        string? album = null, string? isrc = null, TimeSpan retrievedAfter = default)
    {
        await using var db = await _factory.CreateDbContextAsync();
        var identity = await db.ProviderTrackIdentities.SingleAsync(item => item.ExternalId == externalId);
        var payload = System.Text.Json.JsonSerializer.Serialize(new { Title = title, Artist = "Retained artist", Duration = 180, Album = album, Isrc = isrc });
        var snapshot = new ExternalMetadataSnapshotRecord
        {
            Id = Guid.CreateVersion7(),
            OwnerUserId = _userA,
            ProviderId = identity.ProviderId,
            ProviderTrackIdentityId = identity.Id,
            ProviderAccountId = identity.ProviderAccountId,
            ExternalIdHash = identity.ExternalIdHash,
            SnapshotVersion = 1,
            ResourceKind = "track",
            ProviderRevision = "1",
            PayloadJson = payload,
            PayloadSha256 = Hash(payload),
            RetrievedAt = _clock.UtcNow + retrievedAfter
        };
        db.ExternalMetadataSnapshots.Add(snapshot);
        await db.SaveChangesAsync();
        return snapshot;
    }

}
