using System.Text.Json;
using System.Text.Json.Nodes;
using allstarr.Providers.Contracts;
using allstarr.Core.ClientApiV2;
using allstarr.Core.Identity;
using allstarr.Core.Matching;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    [Fact]
    public async Task ClientApiV2_TrackFactsPreserveTheItemDetailsSourceFacts()
    {
        var gateway = V2BatchGateway();
        using var factory = ClientDetailsFactory(request => BackendRoute(request) == "/Users/Me"
            ? Json(200, """{"Id":"listener"}""") : Json(200, """{"Items":[]}"""), services =>
            {
                services.RemoveAll<IProtocolProviderGateway>();
                services.AddSingleton(gateway.Object);
            });
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        var recording = await SeedV2DetailsAsync(factory, "listener", "facts", personal: false);
        var read = await ReadClientLyricsJsonAsync(client, "/allstarr/v1/tracks/" + V2Ids.Track(recording));
        var track = read["track"]!;
        // The stored source facts: the service and its ISRC, with icons served by this API's icon route.
        Assert.True(track["isExternal"]!.GetValue<bool>());
        Assert.Equal("deezer", track["provider"]!["id"]!.GetValue<string>());
        Assert.StartsWith("/allstarr/v1/providers/", track["provider"]!["iconUrl"]!.GetValue<string>());
        Assert.Equal("USABC1200001", track["externalIds"]!["isrc"]!.GetValue<string>());
        // The older service spelling reads the same song, and the facts read gives the same listener facts.
        var older = (await ReadClientLyricsJsonAsync(client, "/allstarr/v1/tracks/ext-deezer-song-facts"))["track"]!;
        var facts = (await ReadClientLyricsJsonAsync(client, "/allstarr/v1/tracks/facts?ids=ext-deezer-song-facts"))["tracks"]![0]!;
        foreach (var name in new[] { "isExternal", "canonicalRecordingId", "explicit", "saved", "keep", "match", "lyrics", "playCount", "lastPlayedAt",
                     "provider", "externalIds" })
        {
            Assert.True(JsonNode.DeepEquals(track[name], older[name]), name);
            Assert.True(JsonNode.DeepEquals(track[name], facts[name]), "facts." + name);
        }
        Assert.True(JsonNode.DeepEquals(track["format"], older["format"]), "format");
        foreach (var name in new[] { "codec", "bitDepth", "sampleRate", "bitrate" })
            Assert.True(JsonNode.DeepEquals(track["format"]![name], facts["format"]![name]), "facts.format." + name);
    }

    /// <summary>
    /// An app shows a song's service on its row only when it can't play from another one. A second way to the same service
    /// isn't another one, and neither is a link that was given up or one of a service that plays nothing.
    /// </summary>
    [Fact]
    public async Task ClientApiV2_ASongSaysWhenOnlyItsOwnServiceHasIt()
    {
        var gateway = V2BatchGateway();
        using var factory = ClientDetailsFactory(request => BackendRoute(request) == "/Users/Me"
            ? Json(200, """{"Id":"listener"}""") : Json(200, """{"Items":[]}"""), services =>
            {
                services.RemoveAll<IProtocolProviderGateway>();
                services.AddSingleton(gateway.Object);
            });
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        var recording = await SeedV2DetailsAsync(factory, "listener", "facts", personal: false);

        Assert.True(await SameEverywhereAsync());
        await LinkAsync("apple-download", "given-up", CatalogIdentityPolicy.SupersededVerificationMethod);
        await LinkAsync("apple-download", "a-guess", "automatic-suggestion");
        await LinkAsync("musicbrainz", "no-audio", "isrc");
        Assert.True(await SameEverywhereAsync());
        await LinkAsync("apple-download", "found", "isrc");
        Assert.Null(await SameEverywhereAsync());

        async Task<bool?> SameEverywhereAsync()
        {
            var track = (await ReadClientLyricsJsonAsync(client, "/allstarr/v1/tracks/" + V2Ids.Track(recording)))["track"]!;
            var facts = (await ReadClientLyricsJsonAsync(client, "/allstarr/v1/tracks/facts?ids=" + V2Ids.Track(recording)))["tracks"]![0]!;
            Assert.Equal("deezer", facts["provider"]!["id"]!.GetValue<string>());
            Assert.Equal(track["onlyAtProvider"]?.GetValue<bool>(), facts["onlyAtProvider"]?.GetValue<bool>());
            return facts["onlyAtProvider"]?.GetValue<bool>();
        }

        async Task LinkAsync(string provider, string externalId, string method)
        {
            await using var db = await factory.Services.GetRequiredService<IDbContextFactory<AllstarrDbContext>>().CreateDbContextAsync();
            db.ProviderTrackIdentities.Add(new()
            {
                Id = Guid.NewGuid(),
                CanonicalRecordingId = recording,
                ProviderId = provider,
                ExternalId = externalId,
                ExternalIdHash = CanonicalCatalogKeys.Hash(externalId),
                ResourceKind = ProviderResourceKind.Track,
                Scope = ProviderIdentityScope.Catalog,
                Verification = ProviderIdentityVerification.Verified,
                VerificationMethod = method,
                DecisionVersion = 1,
                Revision = 1
            });
            await db.SaveChangesAsync();
        }
    }

    // The service copy keeps a recording of its own; only its match says it is the library song that was played.
    [Theory]
    [InlineData("accepted", 3)]
    [InlineData("pinned", 3)]
    [InlineData("pinned to a service copy", 2)]
    [InlineData("suggested", 0)]
    [InlineData("rejected by the listener", 0)]
    public async Task ClientApiV2_AMatchedServiceCopyCountsThePlaysOfItsSong(string match, int plays)
    {
        using var factory = ClientDetailsFactory(request => BackendRoute(request) == "/Users/Me"
            ? Json(200, """{"Id":"listener"}""") : Json(200, """{"Items":[]}"""));
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Add("X-Emby-Token", "listener-token");
        var copy = await SeedClientDetailsAsync(factory, "listener", "copy", personal: false);
        var played = await SeedClientDetailsAsync(factory, "listener", "played", personal: false);
        await using (var db = await factory.Services.GetRequiredService<IDbContextFactory<AllstarrDbContext>>().CreateDbContextAsync())
        {
            var decision = await db.TrackMatches.SingleAsync(item => item.CanonicalRecordingId == copy);
            var libraryTrack = Guid.NewGuid();
            db.LibraryTracks.Add(new() { Id = libraryTrack, OwnerUserId = decision.OwnerUserId, Protocol = "jellyfin", BackendInstanceId = "primary", BackendItemId = "native", CanonicalRecordingId = played, Revision = 1 });
            for (var index = 0; index < 3; index++)
                db.ListeningEvents.Add(new()
                {
                    Id = Guid.NewGuid(),
                    OwnerUserId = decision.OwnerUserId,
                    Protocol = "jellyfin",
                    BackendInstanceId = "primary",
                    OccurrenceKey = "play-" + index,
                    TrackReference = "native",
                    // A play from before the library was indexed names only the media server's item.
                    CanonicalRecordingId = index == 0 ? null : played,
                    State = ListeningEventState.Completed,
                    SourceKind = "protocol",
                    ListenedAt = DateTimeOffset.UtcNow.AddMinutes(-index)
                });
            if (match is "accepted" or "suggested" or "rejected by the listener")
            {
                decision.LibraryTrackId = libraryTrack;
                decision.CanonicalRecordingId = played;
                if (match == "suggested") decision.State = TrackMatchState.Suggested;
            }
            if (match is not ("accepted" or "suggested"))
                db.ManualTrackOverrides.Add(new()
                {
                    Id = Guid.NewGuid(),
                    OwnerUserId = decision.OwnerUserId,
                    ExternalSnapshotId = decision.ExternalSnapshotId,
                    SourceProviderId = "deezer",
                    SourceExternalIdHash = CanonicalCatalogKeys.Hash("copy"),
                    Decision = match.StartsWith("pinned", StringComparison.Ordinal) ? ManualOverrideDecision.Pin : ManualOverrideDecision.Reject,
                    LibraryTrackId = match == "pinned to a service copy" ? null : libraryTrack,
                    TargetProviderId = match == "pinned to a service copy" ? "deezer" : null,
                    TargetExternalId = match == "pinned to a service copy" ? "played" : null,
                    DecisionVersion = 1,
                    Revision = 1
                });
            await db.SaveChangesAsync();
        }

        var facts = await ReadClientLyricsJsonAsync(client, TrackFactsPath("ext-deezer-song-copy"));

        Assert.Equal(plays, facts["tracks"]![0]!["playCount"]!.GetValue<int>());
    }

    [Fact]
    public async Task ClientApiV2_TrackFactsDoNotExposeAnotherListenersStoredTrack()
    {
        using var factory = ClientDetailsFactory(request => BackendRoute(request) == "/Users/Me"
            ? Json(200, """{"Id":"listener"}""") : Json(404, "{}"));
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        var recording = await SeedV2DetailsAsync(factory, "other", "foreign", personal: false);
        var id = V2Ids.Track(recording);
        using var single = await client.GetAsync("/allstarr/v1/tracks/" + id);
        await AssertClientApiError(single, 404, "not_found");
        Assert.Equal(404, (await ReadV2Batch(client, "/allstarr/v1/tracks/" + id))["status"]!.GetValue<int>());
        var list = await ReadClientLyricsJsonAsync(client, "/allstarr/v1/tracks?ids=" + id);
        Assert.Empty(list["tracks"]!.AsArray());
        Assert.Equal(id, Assert.Single(list["missing"]!.AsArray())!.GetValue<string>());
        await AssertV2ResourceRead(client, "/allstarr/v1/tracks?ids=" + id, list);
    }

    [Fact]
    public async Task ClientApiV2_OneHundredLibraryTracksUseTwoBulkItemReads()
    {
        var itemReads = 0;
        using var factory = ClientDetailsFactory(request =>
        {
            if (BackendRoute(request) == "/Users/Me") return Json(200, """{"Id":"listener"}""");
            if (BackendRoute(request) == "/Users/listener/Items")
            {
                itemReads++;
                var ids = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(request.RequestUri!.Query)["ids"].ToString().Split(',');
                Assert.Equal(100, ids.Length);
                return Json(200, JsonSerializer.Serialize(new { Items = ids.Select(id => new { Id = id, Type = "Audio", Name = "Library song" }) }));
            }
            throw new InvalidOperationException("Unexpected upstream request");
        });
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        var result = await ReadClientLyricsJsonAsync(client, "/allstarr/v1/tracks?ids=" + string.Join(',', Enumerable.Range(0, 100).Select(index => "native" + index)));
        Assert.Equal(100, result["tracks"]!.AsArray().Count);
        Assert.Equal(2, itemReads);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClientApiV2_OneHundredTrackFactsUseBatchQueriesWithoutPerTrackLookups(bool canonical)
    {
        var reads = new ItemDetailsReads();
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        gateway.Setup(item => item.GetPlayableProviderOrderAsync(It.IsAny<ProviderActorContext>(), It.IsAny<CancellationToken>())).ReturnsAsync(["deezer"]);
        using var factory = ClientDetailsFactory(request => BackendRoute(request) == "/Users/Me"
            ? Json(200, """{"Id":"listener"}""") : Json(200, """{"Items":[]}"""), services =>
            {
                services.RemoveAll<IProtocolProviderGateway>();
                services.AddSingleton(gateway.Object);
                services.RemoveAll<IDbContextFactory<AllstarrDbContext>>();
                services.AddSingleton<IDbContextFactory<AllstarrDbContext>>(provider => new AdminAuthTestDbContextFactory(
                    new DbContextOptionsBuilder<AllstarrDbContext>(provider.GetRequiredService<DbContextOptions<AllstarrDbContext>>())
                        .AddInterceptors(reads).Options));
            });
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        var owner = (await factory.Services.GetRequiredService<BackendIdentityResolver>().ResolveAsync(new("Jellyfin", "listener")))!.UserId;
        var ids = new List<string>();
        await using (var db = await factory.Services.GetRequiredService<IDbContextFactory<AllstarrDbContext>>().CreateDbContextAsync())
        {
            for (var index = 0; index < 100; index++)
            {
                var recording = Guid.NewGuid();
                var externalId = "bulk-" + index;
                var identityId = Guid.NewGuid();
                var hash = CanonicalCatalogKeys.Hash(externalId);
                ids.Add(canonical ? V2Ids.Track(recording) : "ext-deezer-song-" + externalId);
                db.CanonicalRecordings.Add(new() { Id = recording, CreatedByUserId = owner, PublicId = CanonicalRecordingRecord.DefaultPublicId(recording), Title = "Stored song", Revision = 1 });
                db.ProviderTrackIdentities.Add(new()
                {
                    Id = identityId,
                    CanonicalRecordingId = recording,
                    ProviderId = "deezer",
                    ExternalId = externalId,
                    ExternalIdHash = hash,
                    ResourceKind = ProviderResourceKind.Track,
                    Scope = ProviderIdentityScope.Catalog,
                    Verification = ProviderIdentityVerification.Verified,
                    VerificationMethod = "isrc",
                    DecisionVersion = 1,
                    Revision = 1
                });
                var payload = JsonSerializer.Serialize(V2BatchSong(externalId));
                db.ExternalMetadataSnapshots.Add(new()
                {
                    Id = Guid.NewGuid(),
                    OwnerUserId = owner,
                    Protocol = "jellyfin",
                    BackendInstanceId = "primary",
                    BackendPrincipalId = "listener",
                    ProviderId = "deezer",
                    ProviderTrackIdentityId = identityId,
                    ResourceKind = "track",
                    ExternalIdHash = hash,
                    SnapshotVersion = 1,
                    PayloadJson = payload,
                    PayloadSha256 = CanonicalCatalogKeys.Hash(payload),
                    RetrievedAt = DateTimeOffset.UtcNow
                });
            }
            await db.SaveChangesAsync();
        }
        await ReadClientLyricsJsonAsync(client, "/allstarr/v1/tracks?ids=" + ids[0]);
        reads.Count = 0;
        var single = await ReadClientLyricsJsonAsync(client, "/allstarr/v1/tracks?ids=" + ids[0]);
        var oneReads = reads.Count;
        reads.Count = 0;
        var result = await ReadClientLyricsJsonAsync(client, "/allstarr/v1/tracks?ids=" + string.Join(',', ids));
        var coldReads = reads.Count;
        reads.Count = 0;
        var warm = await ReadClientLyricsJsonAsync(client, "/allstarr/v1/tracks?ids=" + string.Join(',', ids));
        var hundredReads = reads.Count;
        Assert.True(JsonNode.DeepEquals(result, warm));
        Assert.Equal(100, result["tracks"]!.AsArray().Count);
        Assert.Empty(result["missing"]!.AsArray());
        var track = result["tracks"]![0]!;
        Assert.True(JsonNode.DeepEquals(single["tracks"]![0], track));
        Assert.Equal("deezer", track["provider"]!["id"]!.GetValue<string>());
        Assert.True(Guid.TryParse(track["canonicalRecordingId"]!.GetValue<string>(), out _));
        var measurement = $"{(canonical ? "recording" : "service")} ids: one warm track {oneReads} database reads; 100 tracks cold {coldReads}, warm {hundredReads}";
        _lyricsSearchOutput.WriteLine(measurement);
        Assert.True(hundredReads <= oneReads + 5 && coldReads <= 80, measurement);
        gateway.Verify(item => item.GetStoredSongAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        gateway.Verify(item => item.GetSongAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        gateway.Verify(item => item.GetStreamingProviderAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task ClientApiV2_ServiceSongWithNothingStoredReadsLikeItsMediaServerItem()
    {
        // A mix or history row can name a service song this listener has no stored copy of yet; the media-server item
        // route fetches it from the service, so the client API reads it the same way instead of calling it missing.
        var gateway = V2BatchGateway();
        gateway.Setup(item => item.GetSongAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "gone"))
            .ReturnsAsync((Song?)null);
        using var factory = ClientDetailsFactory(request => BackendRoute(request) == "/Users/Me"
            ? Json(200, """{"Id":"listener"}""") : Json(200, """{"Items":[]}"""), services =>
            {
                services.RemoveAll<IProtocolProviderGateway>();
                services.AddSingleton(gateway.Object);
            });
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        var facts = await ReadClientLyricsJsonAsync(client, TrackFactsPath("ext-deezer-song-unstored", "ext-deezer-song-gone"));
        var fact = Assert.Single(facts["tracks"]!.AsArray())!;
        Assert.Equal("deezer", fact["provider"]!["id"]!.GetValue<string>());
        Assert.Equal("unstored", fact["externalIds"]!["deezer"]!.GetValue<string>());
        Assert.Equal("ext-deezer-song-gone", Assert.Single(facts["missing"]!.AsArray())!.GetValue<string>());
        var list = await ReadClientLyricsJsonAsync(client, "/allstarr/v1/tracks?ids=ext-deezer-song-unstored");
        Assert.Empty(list["missing"]!.AsArray());
        Assert.Equal("Stored song", Assert.Single(list["tracks"]!.AsArray())!["title"]!.GetValue<string>());
        var single = (await ReadClientLyricsJsonAsync(client, "/allstarr/v1/tracks/ext-deezer-song-unstored"))["track"]!;
        Assert.Equal("Stored artist", single["artists"]![0]!["name"]!.GetValue<string>());
        using var gone = await client.GetAsync("/allstarr/v1/tracks/ext-deezer-song-gone");
        await AssertClientApiError(gone, 404, "not_found");
    }

    [Fact]
    public async Task ClientApiV2_RecordingWithNothingStoredReadsFromItsLinkedService()
    {
        // A mix row named by its recording, whose stored copy belongs to a connection that is now off, still reads: the
        // service its verified link names is asked, never a search of every service.
        var gateway = V2BatchGateway();
        using var factory = ClientDetailsFactory(request => BackendRoute(request) == "/Users/Me"
            ? Json(200, """{"Id":"listener"}""") : Json(200, """{"Items":[]}"""), services =>
            {
                services.RemoveAll<IProtocolProviderGateway>();
                services.AddSingleton(gateway.Object);
            });
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        var owner = (await factory.Services.GetRequiredService<BackendIdentityResolver>().ResolveAsync(new("Jellyfin", "listener")))!.UserId;
        var recording = Guid.NewGuid();
        await using (var db = await factory.Services.GetRequiredService<IDbContextFactory<AllstarrDbContext>>().CreateDbContextAsync())
        {
            db.CanonicalRecordings.Add(new() { Id = recording, CreatedByUserId = owner, PublicId = CanonicalRecordingRecord.DefaultPublicId(recording), Title = "Stored song", Revision = 1 });
            db.ProviderTrackIdentities.Add(new()
            {
                Id = Guid.NewGuid(),
                CanonicalRecordingId = recording,
                ProviderId = "deezer",
                ExternalId = "linked",
                ExternalIdHash = CanonicalCatalogKeys.Hash("linked"),
                ResourceKind = ProviderResourceKind.Track,
                Scope = ProviderIdentityScope.Catalog,
                Verification = ProviderIdentityVerification.Verified,
                VerificationMethod = "isrc",
                DecisionVersion = 1,
                Revision = 1
            });
            await db.SaveChangesAsync();
        }
        var facts = await ReadClientLyricsJsonAsync(client, TrackFactsPath(V2Ids.Track(recording)));
        Assert.Empty(facts["missing"]!.AsArray());
        var fact = Assert.Single(facts["tracks"]!.AsArray())!;
        Assert.Equal(recording.ToString("D"), fact["canonicalRecordingId"]!.GetValue<string>());
        Assert.Equal("deezer", fact["provider"]!["id"]!.GetValue<string>());
        gateway.Verify(item => item.GetSongAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "linked"), Times.Once);
        gateway.Verify(item => item.GetSongAsync(It.IsAny<ProtocolExecutionContext>(), "allstarr", It.IsAny<string>()), Times.Never);
    }

    // A song liked at Last.fm is the newest thing said about it, and Last.fm never says how long a song is.
    [Fact]
    public async Task ClientApiV2_ARecordingNamedByACopyWithoutALengthTakesAnotherCopys()
    {
        using var factory = ClientDetailsFactory(request => BackendRoute(request) == "/Users/Me"
            ? Json(200, """{"Id":"listener"}""") : Json(200, """{"Items":[]}"""));
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        var owner = (await factory.Services.GetRequiredService<BackendIdentityResolver>().ResolveAsync(new("Jellyfin", "listener")))!.UserId;
        var recording = Guid.NewGuid();
        await using (var db = await factory.Services.GetRequiredService<IDbContextFactory<AllstarrDbContext>>().CreateDbContextAsync())
        {
            db.CanonicalRecordings.Add(new() { Id = recording, CreatedByUserId = owner, PublicId = CanonicalRecordingRecord.DefaultPublicId(recording), Revision = 1 });
            foreach (var (provider, payload, minutesAgo) in new[]
                     {
                         ("deezer", """{"Title":"Hot & talking","Artist":"Say Now","DurationMilliseconds":191440}""", 60),
                         ("lastfm", """{"Title":"Hot & talking","Artist":"Say Now"}""", 1)
                     })
            {
                var link = Guid.NewGuid();
                db.ProviderTrackIdentities.Add(new()
                {
                    Id = link,
                    CanonicalRecordingId = recording,
                    ProviderId = provider,
                    ExternalId = "liked",
                    ExternalIdHash = CanonicalCatalogKeys.Hash("liked"),
                    ResourceKind = ProviderResourceKind.Track,
                    Scope = ProviderIdentityScope.Catalog,
                    Verification = ProviderIdentityVerification.Verified,
                    VerificationMethod = "isrc",
                    DecisionVersion = 1,
                    Revision = 1
                });
                db.ExternalMetadataSnapshots.Add(new()
                {
                    Id = Guid.NewGuid(),
                    OwnerUserId = owner,
                    ProviderTrackIdentityId = link,
                    Protocol = "jellyfin",
                    BackendInstanceId = "primary",
                    BackendPrincipalId = "listener",
                    ProviderId = provider,
                    ResourceKind = "track",
                    ExternalIdHash = CanonicalCatalogKeys.Hash("liked"),
                    SnapshotVersion = 1,
                    ProviderRevision = "1",
                    PayloadJson = payload,
                    PayloadSha256 = CanonicalCatalogKeys.Hash(payload),
                    CorrelationId = "liked",
                    RetrievedAt = DateTimeOffset.UtcNow.AddMinutes(-minutesAgo)
                });
            }
            await db.SaveChangesAsync();
        }

        var track = (await ReadClientLyricsJsonAsync(client, $"/allstarr/v1/tracks/{V2Ids.Track(recording)}"))["track"]!;

        Assert.Equal("Hot & talking", track["title"]!.GetValue<string>());
        Assert.Equal(191_000, track["durationMs"]?.GetValue<long>());
    }

    private static Task<Guid> SeedV2DetailsAsync(ProtocolFactory factory, string backendUser, string externalId, bool personal, Song? song = null) =>
        SeedClientDetailsAsync(factory, backendUser, externalId, personal, song ?? V2BatchSong(externalId));
}
