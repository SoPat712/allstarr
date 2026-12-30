using System.Net;
using allstarr.Core.Artwork;
using allstarr.Core.Caching;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using allstarr.Controllers;
using allstarr.Providers.Contracts;
using allstarr.Core.Identity;
using allstarr.Core.Matching;
using allstarr.Core.Operations;
using allstarr.Core.Playlists;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Services.Admin;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace allstarr.Tests;

public sealed class TrackMatchReviewSnapshotTests
{
    [Theory]
    [InlineData("spotify")]
    [InlineData("listenbrainz")]
    [InlineData("lastfm")]
    [InlineData("allstarr")]
    public async Task ReviewAndSelectionOnlyIncludeCurrentSongsInApps(string provider)
    {
        await using var fixture = await Fixture.CreateAsync();
        await using var db = fixture.Factory.CreateDbContext();
        var link = await db.PlaylistLinks.SingleAsync();
        link.SourceProviderId = provider;
        var orphan = fixture.Snapshot("track", "unadded", """{"Title":"Unadded feed song","Artist":"Someone"}""");
        var accepted = fixture.Snapshot("track", "rotated", """{"Title":"Rotated song","Artist":"Someone"}""");
        var refreshed = fixture.Snapshot("track", "source", """{"Title":"Refreshed title","Artist":"Retained artist"}""", version: 2);
        db.ExternalMetadataSnapshots.AddRange(orphan, accepted, refreshed);
        var recordingId = Guid.CreateVersion7();
        db.CanonicalRecordings.Add(new()
        {
            Id = recordingId,
            CreatedByUserId = fixture.Owner,
            Title = "Rotated song",
            PublicId = CanonicalRecordingRecord.DefaultPublicId(recordingId),
            Revision = 1
        });
        db.TrackMatches.Add(new()
        {
            Id = Guid.CreateVersion7(),
            OwnerUserId = fixture.Owner,
            ExternalSnapshotId = accepted.Id,
            CanonicalRecordingId = recordingId,
            State = TrackMatchState.Accepted,
            DecisionVersion = 1,
            SourceSnapshotVersion = 1,
            Revision = 1
        });
        db.PlaylistSourceEntries.Add(new()
        {
            Id = Guid.CreateVersion7(),
            PlaylistSourceSnapshotId = await db.PlaylistSourceSnapshots.Select(item => item.Id).SingleAsync(),
            ExternalMetadataSnapshotId = accepted.Id,
            SourcePosition = 99,
            SourceEntryIdHash = Hash("rotated-entry")
        });
        db.ManualTrackOverrides.Add(new()
        {
            Id = Guid.CreateVersion7(),
            OwnerUserId = fixture.Owner,
            ExternalSnapshotId = orphan.Id,
            SourceProviderId = orphan.ProviderId,
            SourceExternalIdHash = orphan.ExternalIdHash,
            Decision = ManualOverrideDecision.Reject,
            DecisionVersion = 1,
            Revision = 1
        });
        var current = new PlaylistSourceSnapshotRecord
        {
            Id = Guid.CreateVersion7(),
            OwnerUserId = fixture.Owner,
            PlaylistLinkId = link.Id,
            SnapshotVersion = 2,
            PublishedAt = DateTimeOffset.UtcNow,
            Name = "Added feed or mix",
            PayloadSha256 = Hash("current")
        };
        db.PlaylistSourceSnapshots.Add(current);
        db.PlaylistSourceEntries.Add(new()
        {
            Id = Guid.CreateVersion7(),
            PlaylistSourceSnapshotId = current.Id,
            ExternalMetadataSnapshotId = refreshed.Id,
            SourcePosition = 0,
            SourceEntryIdHash = Hash("current-entry")
        });
        await db.SaveChangesAsync();
        var controller = fixture.Controller();
        var listed = Json(await controller.List(pageSize: 1));
        Assert.Equal(1, listed.GetProperty("stats").GetProperty("total").GetInt32());
        Assert.Equal(1, listed.GetProperty("stats").GetProperty("playlistCount").GetInt32());
        Assert.Equal(1, listed.GetProperty("stats").GetProperty("manualMatches").GetInt32());
        Assert.Equal(0, listed.GetProperty("stats").GetProperty("unresolved").GetInt32());
        Assert.Equal(0, listed.GetProperty("stats").GetProperty("manualRejections").GetInt32());
        Assert.Equal(1, listed.GetProperty("pagination").GetProperty("total").GetInt32());
        Assert.Equal(refreshed.Id, Assert.Single(listed.GetProperty("matches").EnumerateArray()).GetProperty("externalSnapshotId").GetGuid());
        Assert.Empty(Json(await controller.List(page: 2, pageSize: 1)).GetProperty("matches").EnumerateArray());
        Assert.Single(Json(await controller.Selection()).GetProperty("matches").EnumerateArray());
        var scoped = await fixture.Service.GetReviewDataAsync(new(fixture.Owner, false), scanLimit: 1,
            playlistSongKeys: [SongPlaylistMembershipReader.SongKey("spotify", Hash("source"))]);
        Assert.Equal(refreshed.Id, Assert.Single(scoped.Snapshots).Id);
        foreach (var state in new[] { "", "needs", "attention", "matched", "history", "automatic", "manual_matches", "manual_rejections", "accepted", "pinned", "rejected", "unresolved", "suggested", "ambiguous" })
        {
            Assert.All(Json(await controller.List(state: state)).GetProperty("matches").EnumerateArray(),
                row => Assert.Equal(refreshed.Id, row.GetProperty("externalSnapshotId").GetGuid()));
            Assert.All(Json(await controller.Selection(state: state)).GetProperty("matches").EnumerateArray(),
                row => Assert.Equal(refreshed.Id, row.GetProperty("externalSnapshotId").GetGuid()));
        }
        Assert.Empty(Json(await controller.List(search: "Unadded")).GetProperty("matches").EnumerateArray());
        Assert.Empty(Json(await controller.List(externalSnapshotId: orphan.Id)).GetProperty("matches").EnumerateArray());
        Assert.Single(await db.ManualTrackOverrides.Where(item => item.ExternalSnapshotId == fixture.TrackId).ToArrayAsync());
    }

    [Fact]
    public async Task SummaryCacheRechecksPlaylistMembershipAndEnabledLinks()
    {
        await using var fixture = await Fixture.CreateAsync();
        var controller = fixture.Controller(new TestMemoryApplicationCache());
        Assert.Equal(2, Json(await controller.List(pageSize: 1)).GetProperty("stats").GetProperty("total").GetInt32());
        await using var db = fixture.Factory.CreateDbContext();
        var link = await db.PlaylistLinks.SingleAsync();
        link.Enabled = false;
        link.Revision++;
        await db.SaveChangesAsync();
        Assert.Equal(0, Json(await controller.List(pageSize: 1)).GetProperty("stats").GetProperty("total").GetInt32());
        Assert.Empty(Json(await controller.Selection()).GetProperty("matches").EnumerateArray());
        link.Enabled = true;
        link.Revision++;
        await db.SaveChangesAsync();
        Assert.Equal(2, Json(await controller.List(pageSize: 1)).GetProperty("stats").GetProperty("total").GetInt32());
        await db.PlaylistSourceEntries.ExecuteDeleteAsync();
        Assert.Equal(0, Json(await controller.List(pageSize: 1)).GetProperty("stats").GetProperty("total").GetInt32());
    }

    [Fact]
    public async Task SummaryCacheKeepsResponseShapeAndRechecksDecisionsAuthoritiesAndAccess()
    {
        await using var fixture = await Fixture.CreateAsync();
        var cache = new TestMemoryApplicationCache();
        static JsonElement Raw(IActionResult result) => JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(result).Value);
        async Task<JsonElement> Read() => Raw(await fixture.Controller(cache).List(pageSize: 1));
        var initial = await Read();
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(initial.GetRawText()), JsonNode.Parse((await Read()).GetRawText())));
        Guid sourceId;
        await using (var db = fixture.Factory.CreateDbContext())
        {
            var source = await db.ExternalMetadataSnapshots.SingleAsync(item => item.ResourceKind == "track" && item.ExternalIdHash == Hash("older"));
            sourceId = source.Id;
            db.TrackMatches.Add(new()
            {
                Id = Guid.NewGuid(),
                OwnerUserId = fixture.Owner,
                ExternalSnapshotId = sourceId,
                State = TrackMatchState.Rejected,
                DecisionVersion = 1,
                SourceSnapshotVersion = source.SnapshotVersion,
                Revision = 1,
                DecidedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }
        var changed = await Read();
        Assert.Equal(initial.GetProperty("stats").GetProperty("rejected").GetInt32() + 1, changed.GetProperty("stats").GetProperty("rejected").GetInt32());
        Assert.Equal(Raw(await fixture.Controller(cache).List(pageSize: 50)).GetProperty("stats").GetRawText(), changed.GetProperty("stats").GetRawText());
        await using (var db = fixture.Factory.CreateDbContext())
        {
            var source = await db.ExternalMetadataSnapshots.SingleAsync(item => item.Id == sourceId);
            db.ManualTrackOverrides.Add(new()
            {
                Id = Guid.NewGuid(),
                ExternalSnapshotId = sourceId,
                OwnerUserId = fixture.Owner,
                SourceProviderId = source.ProviderId,
                SourceExternalIdHash = source.ExternalIdHash,
                Decision = ManualOverrideDecision.Reject,
                Revision = 1,
                DecisionVersion = 1,
                CreatedAt = DateTimeOffset.UtcNow
            });
            await db.SaveChangesAsync();
        }
        var manual = await Read();
        Assert.Equal(1, manual.GetProperty("stats").GetProperty("manualRejections").GetInt32());
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(manual.GetRawText()), JsonNode.Parse((await Read()).GetRawText())));
        await using (var db = fixture.Factory.CreateDbContext())
        {
            var authority = await db.ManualTrackOverrides.SingleAsync(item => item.ExternalSnapshotId == sourceId);
            authority.RevokedAt = DateTimeOffset.UtcNow;
            authority.Revision++;
            await db.SaveChangesAsync();
        }
        Assert.Equal(0, (await Read()).GetProperty("stats").GetProperty("manualRejections").GetInt32());
        await using (var db = fixture.Factory.CreateDbContext())
        {
            (await db.Users.SingleAsync(item => item.Id == fixture.Owner)).Enabled = false;
            await db.SaveChangesAsync();
        }
        Assert.Equal(403, Assert.IsType<ObjectResult>(await fixture.Controller(cache).List(pageSize: 1)).StatusCode);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Retained")]
    [Trait("Category", "Sqlite")]
    public async Task ReviewFiltersKindsAndInvalidLabelsBeforeTheScanLimit(string? search)
    {
        await using var fixture = await Fixture.CreateAsync();
        var review = await fixture.Service.GetReviewDataAsync(new(fixture.Owner, false), search: search, scanLimit: 1);
        Assert.Equal(fixture.TrackId, Assert.Single(review.Snapshots).Id);
        await using var db = fixture.Factory.CreateDbContext();
        Assert.Equal(11, await db.ExternalMetadataSnapshots.CountAsync());
        Assert.Equal("{\"members\":[]}", (await db.ExternalMetadataSnapshots.SingleAsync(item => item.ResourceKind == "playlist-membership")).PayloadJson);
        Assert.Contains("DurationSeconds", (await db.ExternalMetadataSnapshots.FirstAsync(item => item.ResourceKind == "track-media")).PayloadJson);
    }

    [Fact]
    [Trait("Category", "Sqlite")]
    public async Task ReviewCountsSearchAndPagesContainOnlyTracksAndKeepManualChoices()
    {
        await using var fixture = await Fixture.CreateAsync();
        var controller = fixture.Controller();
        var first = Json(await controller.List(pageSize: 1));
        Assert.Equal(2, first.GetProperty("stats").GetProperty("total").GetInt32());
        Assert.Equal(1, first.GetProperty("stats").GetProperty("manualMatches").GetInt32());
        Assert.Equal(2, first.GetProperty("pagination").GetProperty("totalPages").GetInt32());
        var track = Assert.Single(first.GetProperty("matches").EnumerateArray());
        Assert.Equal(fixture.TrackId, track.GetProperty("externalSnapshotId").GetGuid());
        Assert.Equal("Retained title", track.GetProperty("title").GetString());
        Assert.Equal("Retained artist", track.GetProperty("artist").GetString());
        Assert.Equal(244220, track.GetProperty("durationMilliseconds").GetInt64());
        Assert.Equal("flac", track.GetProperty("media").GetProperty("codec").GetString());
        Assert.Equal("qobuz", Assert.Single(track.GetProperty("manualAuthorities").EnumerateArray()).GetProperty("targetProviderId").GetString());
        var second = Json(await controller.List(page: 2, pageSize: 1));
        Assert.Equal("Older title", Assert.Single(second.GetProperty("matches").EnumerateArray()).GetProperty("title").GetString());
        var found = Json(await controller.List(search: "Retained artist", pageSize: 1));
        Assert.Equal(1, found.GetProperty("pagination").GetProperty("total").GetInt32());
        var missing = Json(await controller.List(search: "diagnostic"));
        Assert.Empty(missing.GetProperty("matches").EnumerateArray());
        Assert.Empty(Json(await controller.List(externalSnapshotId: fixture.MediaId)).GetProperty("matches").EnumerateArray());
        await using var db = fixture.Factory.CreateDbContext();
        Assert.Single(await db.ManualTrackOverrides.ToArrayAsync());
        Assert.Empty(await db.TrackMatches.ToArrayAsync());
    }

    [Theory]
    [InlineData("track-media")]
    [InlineData("playlist-membership")]
    [InlineData("playback-metadata")]
    [Trait("Category", "Sqlite")]
    public async Task NonTrackSnapshotsCannotBeRematchedResolvedOrOverridden(string kind)
    {
        await using var fixture = await Fixture.CreateAsync();
        await using var db = fixture.Factory.CreateDbContext();
        var snapshot = await db.ExternalMetadataSnapshots.FirstAsync(item => item.ResourceKind == kind);
        Assert.Equal(snapshot.Id, (await fixture.Service.FindSnapshotAsync(snapshot.Id))!.Id);
        var actor = new TrackMatchActor(fixture.Owner, false);
        Assert.Equal(TrackMatchCommandFailure.Invalid, (await fixture.Service.RematchSnapshotAsync(actor, snapshot.Id, "review")).Failure);
        Assert.Equal(TrackMatchCommandFailure.Invalid, (await fixture.Service.ResolveSnapshotAsync(actor, snapshot.Id, new("reject"), "review")).Failure);
        var controller = fixture.Controller();
        Assert.IsType<BadRequestObjectResult>(await controller.Rematch(snapshot.Id));
        Assert.IsType<BadRequestObjectResult>(await controller.Resolve(snapshot.Id, new("reject")));
        Assert.Equal(TrackMatchCommandFailure.Invalid, (await fixture.Service.ClearManualAuthorityAsync(actor, snapshot.Id,
            ManualTrackAuthorityKind.ProviderMatch, Guid.CreateVersion7(), 1, "review")).Failure);
        await Assert.ThrowsAsync<ArgumentException>(() => fixture.Service.SetOverrideAsync(fixture.Protocol,
            new(snapshot.Id, ManualOverrideDecision.Reject, null, "review")));
        await Assert.ThrowsAsync<ArgumentException>(() => fixture.Service.RecordDecisionAsync(fixture.Protocol,
            new(snapshot.Id, null, null, TrackMatchState.Unresolved, 0, .88, 1, 1, 0, "fixture", "fixture", "[]", "[]", "[]")));
        Assert.Empty(await db.TrackMatches.ToArrayAsync());
        Assert.Single(await db.ManualTrackOverrides.ToArrayAsync());
        Assert.Equal(11, await db.ExternalMetadataSnapshots.CountAsync());
    }

    [Fact]
    [Trait("Category", "Sqlite")]
    public async Task ReviewDoesNotUseForeignOwnerOrAccountMetadata()
    {
        await using var fixture = await Fixture.CreateAsync();
        await using var db = fixture.Factory.CreateDbContext();
        var foreign = Guid.CreateVersion7();
        var account = Guid.CreateVersion7();
        db.Users.Add(new() { Id = foreign, DisplayName = "Other listener", Enabled = true });
        db.ProviderAccounts.Add(TestRows.Account(account, foreign, "spotify"));
        var foreignTrack = fixture.Snapshot("track", "private", "{\"Title\":\"Private title\",\"Artist\":\"Private artist\"}");
        foreignTrack.OwnerUserId = foreign;
        db.ExternalMetadataSnapshots.Add(foreignTrack);
        var foreignAccount = fixture.Snapshot("track", "private-account", foreignTrack.PayloadJson);
        foreignAccount.ProviderAccountId = account;
        db.ExternalMetadataSnapshots.Add(foreignAccount);
        var media = fixture.Snapshot("track-media", "source", "{\"DurationSeconds\":999,\"Media\":{\"Codec\":\"mp3\"}}", version: 2);
        media.ProviderAccountId = account;
        db.ExternalMetadataSnapshots.Add(media);
        await db.SaveChangesAsync();
        var review = await fixture.Service.GetReviewDataAsync(new(fixture.Owner, false));
        Assert.Equal(2, review.Snapshots.Count);
        var value = Json(await fixture.Controller().List());
        var row = Assert.Single(value.GetProperty("matches").EnumerateArray(), item => item.GetProperty("externalSnapshotId").GetGuid() == fixture.TrackId);
        Assert.Equal(244220, row.GetProperty("durationMilliseconds").GetInt64());
        Assert.Equal("flac", row.GetProperty("media").GetProperty("codec").GetString());
    }

    [Theory]
    [InlineData("missing-media")]
    [InlineData("invalid-json")]
    [Trait("Category", "Sqlite")]
    public async Task MalformedMediaFactsCannotSupplyLabelsOrBreakReview(string shape)
    {
        await using var fixture = await Fixture.CreateAsync();
        await using var db = fixture.Factory.CreateDbContext();
        var media = await db.ExternalMetadataSnapshots.SingleAsync(item => item.Id == fixture.MediaId);
        var malformed = fixture.Snapshot("track-media", "source",
            shape == "missing-media" ? """{"DurationSeconds":900,"Title":"Wrong"}""" : "[]", version: 2,
            at: media.RetrievedAt.AddMinutes(1));
        db.ExternalMetadataSnapshots.Add(malformed);
        await db.SaveChangesAsync();
        var row = Assert.Single(Json(await fixture.Controller().List(externalSnapshotId: fixture.TrackId)).GetProperty("matches").EnumerateArray());
        Assert.Equal("Retained title", row.GetProperty("title").GetString());
        Assert.Equal("Retained artist", row.GetProperty("artist").GetString());
        Assert.Equal(JsonValueKind.Null, row.GetProperty("durationMilliseconds").ValueKind);
    }

    [Fact]
    public async Task CoversOfAMatchAreReadThroughAllstarrAndOnlyByTheirListener()
    {
        await using var fixture = await Fixture.CreateAsync(Song("https://i.scdn.co/image/cover"));
        static string Song(string cover) => JsonSerializer.Serialize(new { Title = "Retained title", Artist = "Retained artist", ArtworkUrl = cover });
        var local = new LibraryTrackRecord
        {
            Id = Guid.CreateVersion7(),
            OwnerUserId = fixture.Owner,
            Protocol = "jellyfin",
            BackendInstanceId = "fixture",
            BackendLibraryId = "music",
            BackendItemId = "local-song",
            FilePath = "/music/local-song.flac",
            Title = "Retained title",
            Artist = "Retained artist",
            CoverArtReference = "cover-tag"
        };
        ExternalMetadataSnapshotRecord[] refused = [fixture.Snapshot("track", "elsewhere", Song("https://images.example.test/cover")),
            fixture.Snapshot("track", "unencrypted", Song("http://i.scdn.co/image/cover"))];
        await using (var db = fixture.Factory.CreateDbContext())
        {
            db.LibraryTracks.Add(local);
            db.ExternalMetadataSnapshots.AddRange(refused);
            var pin = await db.ManualTrackOverrides.SingleAsync();
            (pin.LibraryTrackId, pin.TargetProviderId, pin.TargetExternalId) = (local.Id, null, null);
            await db.SaveChangesAsync();
        }
        var asked = new List<string>();
        using var covers = new StubHttpHandler(request =>
        {
            asked.Add(request.RequestUri!.AbsoluteUri);
            return new(HttpStatusCode.OK)
            { RequestMessage = request, Content = new ByteArrayContent([1, 2, 3]) { Headers = { ContentType = new("image/png") } } };
        });
        TrackMatchesController Signed(Guid user) => fixture.Controller(user: user, http: new TestHttpClientFactory(covers));

        var row = Assert.Single(Json(await Signed(fixture.Owner).List(externalSnapshotId: fixture.TrackId)).GetProperty("matches").EnumerateArray());
        Assert.Equal($"/api/admin/track-matches/{fixture.TrackId}/artwork", row.GetProperty("sourceArtworkUrl").GetString());
        Assert.Equal("/api/admin/downloads/artwork/local-song", row.GetProperty("candidateArtworkUrl").GetString());
        Assert.DoesNotContain("scdn.co", row.GetRawText(), StringComparison.Ordinal);

        Assert.IsType<NotFoundResult>(await Signed(Guid.CreateVersion7()).SourceArtwork(fixture.TrackId, default));
        Assert.Empty(asked);
        var cover = Assert.IsType<FileContentResult>(await Signed(fixture.Owner).SourceArtwork(fixture.TrackId, default));
        Assert.Equal([1, 2, 3], cover.FileContents);
        Assert.Equal(["https://i.scdn.co/image/cover"], asked);

        foreach (var song in refused)
            Assert.IsType<NotFoundResult>(await Signed(fixture.Owner).SourceArtwork(song.Id, default));
        Assert.Single(asked);
    }

    [Fact]
    [Trait("Category", "Sqlite")]
    public async Task ItemDetailsShareTheLibraryUntilASongOrTheListenersAccessChanges()
    {
        await using var fixture = await Fixture.CreateAsync();
        var access = new TestBackendLibraryAccess(fixture.Factory, "music");
        var service = new TrackMatchCommandService(fixture.Factory, new TrackMatchDecisionEngine(),
            new ProviderAccountResolver(fixture.Factory), new SystemPlatformClock(), access);
        LibraryTrackRecord Local(string item) => new()
        {
            Id = Guid.CreateVersion7(),
            OwnerUserId = fixture.Owner,
            Protocol = "jellyfin",
            BackendInstanceId = "fixture",
            BackendLibraryId = "music",
            BackendItemId = item,
            FilePath = $"/music/{item}.flac",
            Title = "Retained title",
            Artist = "Retained artist",
            IndexedAt = DateTimeOffset.UtcNow,
            SourceModifiedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow
        };
        async Task Add(string item)
        {
            await using var db = fixture.Factory.CreateDbContext();
            db.LibraryTracks.Add(Local(item));
            await db.SaveChangesAsync();
        }
        async Task<IReadOnlyList<LibraryTrackRecord>> Read() => (await service.GetClientReviewDataAsync(
            new(fixture.Owner, false), fixture.TrackId, default, new TrackMatchLibraryMemo())).LibraryTracks;

        async Task Update(Func<IQueryable<LibraryTrackRecord>, Task> change)
        {
            await using var db = fixture.Factory.CreateDbContext();
            await change(db.LibraryTracks);
        }

        await Add("local-1");
        var first = Assert.Single(await Read());
        Assert.Same(first, Assert.Single(await Read()));
        // An index pass stamps every song it sees, changed or not; one that changed nothing keeps the shared copy.
        await Update(tracks => tracks.ExecuteUpdateAsync(update => update.SetProperty(item => item.IndexedAt, DateTimeOffset.UtcNow.AddMinutes(1))));
        Assert.Same(first, Assert.Single(await Read()));

        await Add("local-2");
        Assert.Equal(2, (await Read()).Count);
        // A song gone from the library is left out; when it comes back only its index time changes, and it is in again.
        await Update(tracks => tracks.Where(item => item.BackendItemId == "local-2").ExecuteUpdateAsync(update => update
            .SetProperty(item => item.IndexedAt, LibraryTrackRecord.Gone).SetProperty(item => item.UpdatedAt, DateTimeOffset.UtcNow.AddMinutes(2))));
        Assert.Single(await Read());
        await Update(tracks => tracks.Where(item => item.BackendItemId == "local-2").ExecuteUpdateAsync(update => update
            .SetProperty(item => item.IndexedAt, DateTimeOffset.UtcNow.AddMinutes(3))));
        Assert.Equal(2, (await Read()).Count);

        access.Permissions[fixture.Owner] = new(true, ["other"]);
        Assert.Empty(await Read());
    }

    [Fact]
    [Trait("Category", "Sqlite")]
    public async Task AListenersSongReviewsFindTheirSnapshotsThroughTheSongKeys()
    {
        await using var fixture = await Fixture.CreateAsync();
        var own = Guid.CreateVersion7();
        var foreign = Guid.CreateVersion7();
        var ownCopy = fixture.Snapshot("track", "source", """{"Title":"Retained title","Artist":"Retained artist"}""");
        ownCopy.ProviderAccountId = own;
        var foreignCopy = fixture.Snapshot("track", "source", ownCopy.PayloadJson);
        foreignCopy.ProviderAccountId = foreign;
        await using (var db = fixture.Factory.CreateDbContext())
        {
            var other = Guid.CreateVersion7();
            db.Users.Add(new() { Id = other, DisplayName = "Other listener", Enabled = true });
            db.ProviderAccounts.AddRange(TestRows.Account(own, fixture.Owner, "spotify"),
                TestRows.Account(foreign, other, "spotify"));
            db.ExternalMetadataSnapshots.AddRange(ownCopy, foreignCopy);
            // A large library of songs nobody asked about, none of them from an account.
            for (var index = 0; index < 400; index++)
                db.ExternalMetadataSnapshots.Add(fixture.Snapshot("track", "library-" + index, """{"Title":"Other","Artist":"Other"}"""));
            await db.SaveChangesAsync();
            await db.Database.ExecuteSqlRawAsync("ANALYZE");
        }
        var reads = new SnapshotReads();
        // Lists go to SQLite as one JSON value, as the application sends them.
        var factory = new TestDbContextFactory(new DbContextOptionsBuilder<AllstarrDbContext>()
            .UseSqlite(fixture.Database.ConnectionString, sqlite => sqlite.UseParameterizedCollectionMode(ParameterTranslationMode.Parameter))
            .AddInterceptors(new SqlitePragmaInterceptor(), reads).Options);
        var service = new TrackMatchCommandService(factory, new TrackMatchDecisionEngine(), new ProviderAccountResolver(factory),
            new SystemPlatformClock(), new TestBackendLibraryAccess(factory, "music"));

        var reviews = await service.GetClientReviewsAsync(new(fixture.Owner, false), [fixture.TrackId], default, new TrackMatchLibraryMemo());

        var shown = reviews[fixture.TrackId].Snapshots.Select(item => item.Id).ToArray();
        Assert.Contains(fixture.TrackId, shown);
        Assert.Contains(ownCopy.Id, shown);
        Assert.DoesNotContain(foreignCopy.Id, shown);
        // Each search of the snapshots goes straight to the asked songs: one that stopped before the song key read every
        // snapshot without an account, about 50 ms a request on a large library.
        var commands = reads.Commands.Where(item => item.Sql.Contains("\"RetrievedAt\" DESC", StringComparison.Ordinal) &&
            item.Sql.Contains("\"ResourceKind\" = 'track'", StringComparison.Ordinal)).ToArray();
        Assert.NotEmpty(commands);
        await using var check = factory.CreateDbContext();
        await check.Database.OpenConnectionAsync();
        foreach (var (sql, parameters) in commands)
        {
            await using var command = check.Database.GetDbConnection().CreateCommand();
            command.CommandText = "EXPLAIN QUERY PLAN " + sql;
            foreach (var (name, value) in parameters)
            {
                var parameter = command.CreateParameter();
                parameter.ParameterName = name;
                parameter.Value = value ?? DBNull.Value;
                command.Parameters.Add(parameter);
            }
            var plan = new List<string>();
            await using (var reader = await command.ExecuteReaderAsync())
                while (await reader.ReadAsync()) plan.Add(reader.GetString(3));
            var snapshotSteps = plan.Where(line => System.Text.RegularExpressions.Regex.IsMatch(line, @"^(SEARCH|SCAN) e\d* ")).ToArray();
            Assert.NotEmpty(snapshotSteps);
            Assert.True(snapshotSteps.All(line => line.Contains("ExternalIdHash=?", StringComparison.Ordinal)),
                string.Join(" | ", plan) + "\n" + sql);
        }
    }

    private sealed class SnapshotReads : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        public System.Collections.Concurrent.ConcurrentBag<(string Sql, (string Name, object? Value)[] Parameters)> Commands { get; } = [];

        public override Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> ReaderExecuting(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result)
        {
            Record(command);
            return result;
        }

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader>> ReaderExecutingAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData,
            Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<System.Data.Common.DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Record(command);
            return ValueTask.FromResult(result);
        }

        private void Record(System.Data.Common.DbCommand command)
        {
            if (command.CommandText.Contains("external_metadata_snapshots", StringComparison.Ordinal))
                Commands.Add((command.CommandText, command.Parameters.Cast<System.Data.Common.DbParameter>()
                    .Select(item => (item.ParameterName, item.Value)).ToArray()));
        }
    }

    private static JsonElement Json(IActionResult result) => JsonSerializer.SerializeToElement(Assert.IsType<OkObjectResult>(result).Value, new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private sealed class Fixture(SqliteTestDatabase database) : IAsyncDisposable
    {
        private static readonly DateTimeOffset Now = new(2026, 10, 28, 12, 0, 0, TimeSpan.Zero);
        public TestDbContextFactory Factory { get; } = new(database.Options);
        public SqliteTestDatabase Database => database;
        public Guid Owner { get; } = Guid.CreateVersion7();
        public Guid TrackId { get; private set; }
        public Guid MediaId { get; private set; }
        public TrackMatchCommandService Service { get; private set; } = null!;
        public ProtocolExecutionContext Protocol => new(ProtocolKind.Jellyfin, "fixture", "listener",
            new AllstarrPrincipal(Owner, "jellyfin", "fixture", "listener", "Listener", false), "review",
            DateTimeOffset.UtcNow.AddMinutes(1), default);

        public static async Task<Fixture> CreateAsync(string sourceSong = """{"Title":"Retained title","Artist":"Retained artist"}""")
        {
            var fixture = new Fixture(await SqliteTestDatabase.CreateAsync());
            await using var db = fixture.Factory.CreateDbContext();
            db.Users.Add(TestRows.User(fixture.Owner, "listener", "Listener", instance: "fixture"));
            var track = fixture.Snapshot("track", "source", sourceSong, at: Now);
            fixture.TrackId = track.Id;
            var media = fixture.Snapshot("track-media", "source", "{\"Title\":\"diagnostic\",\"Artist\":\"diagnostic\",\"DurationSeconds\":244.22,\"Media\":{\"MimeType\":\"audio/flac\",\"Container\":\"flac\",\"Codec\":\"flac\"}}");
            fixture.MediaId = media.Id;
            db.ExternalMetadataSnapshots.AddRange(track, media,
                fixture.Snapshot("track", "older", "{\"Title\":\"Older title\",\"Artists\":[{\"Name\":\"Older artist\"}]}", at: Now.AddMinutes(-1)),
                fixture.Snapshot("track-media", "only-media", media.PayloadJson),
                fixture.Snapshot("playlist-membership", "playlist", "{\"members\":[]}", "allstarr"),
                fixture.Snapshot("playback-metadata", "source", "{\"Title\":\"diagnostic\",\"Artist\":\"diagnostic\"}"),
                fixture.Snapshot("track", "internal", """{"Title":"Internal title","Artist":"Internal artist"}""", "allstarr"),
                fixture.Snapshot("track", "missing-title", "{\"Artist\":\"Retained artist\"}"),
                fixture.Snapshot("track", "missing-artist", "{\"Title\":\"Retained title\"}"),
                fixture.Snapshot("track", "malformed", "{\"Title\":{},\"Artists\":[null,7]}"),
                fixture.Snapshot("track", "blank", """{"Title":"  ","Artist":"  "}"""));
            db.ManualTrackOverrides.Add(new()
            {
                Id = Guid.CreateVersion7(),
                OwnerUserId = fixture.Owner,
                ExternalSnapshotId = track.Id,
                SourceProviderId = "spotify",
                SourceExternalIdHash = track.ExternalIdHash,
                Decision = ManualOverrideDecision.Pin,
                TargetProviderId = "qobuz",
                TargetExternalId = "kept-target",
                Reason = "Preferred source",
                DecisionVersion = 1,
                Revision = 1,
                CreatedAt = Now
            });
            var link = Guid.CreateVersion7();
            var playlist = Guid.CreateVersion7();
            db.PlaylistLinks.Add(new()
            {
                Id = link,
                OwnerUserId = fixture.Owner,
                SourceProviderId = "spotify",
                SourcePlaylistId = "added",
                SourcePlaylistIdHash = Hash("added"),
                TargetProtocol = "jellyfin",
                TargetBackendInstanceId = "fixture"
            });
            db.PlaylistSourceSnapshots.Add(new()
            {
                Id = playlist,
                OwnerUserId = fixture.Owner,
                PlaylistLinkId = link,
                SnapshotVersion = 1,
                PublishedAt = Now,
                Name = "Added playlist",
                PayloadSha256 = Hash("added")
            });
            var songs = db.ExternalMetadataSnapshots.Local.Where(item => item.ResourceKind == "track" && item.ProviderId == "spotify").ToArray();
            for (var index = 0; index < songs.Length; index++)
                db.PlaylistSourceEntries.Add(new()
                {
                    Id = Guid.CreateVersion7(),
                    PlaylistSourceSnapshotId = playlist,
                    ExternalMetadataSnapshotId = songs[index].Id,
                    SourcePosition = index,
                    SourceEntryIdHash = Hash("entry:" + index)
                });
            await db.SaveChangesAsync();
            fixture.Service = new(fixture.Factory, new TrackMatchDecisionEngine(), new ProviderAccountResolver(fixture.Factory),
                new SystemPlatformClock(), new TestBackendLibraryAccess(fixture.Factory, "music"));
            return fixture;
        }

        public ExternalMetadataSnapshotRecord Snapshot(string kind, string id, string payload, string provider = "spotify", int version = 1, DateTimeOffset? at = null) => new()
        {
            Id = Guid.CreateVersion7(),
            OwnerUserId = Owner,
            ProviderId = provider,
            ResourceKind = kind,
            ExternalIdHash = Hash(id),
            PayloadJson = payload,
            PayloadSha256 = Hash(payload),
            SnapshotVersion = version,
            ProviderRevision = kind == "track-media" ? "media:0" : "fixture",
            BackendInstanceId = "fixture",
            BackendPrincipalId = "listener",
            Protocol = "jellyfin",
            RetrievedAt = at ?? Now.AddMinutes(1)
        };

        public TrackMatchesController Controller(IApplicationCache? cache = null, Guid? user = null, IHttpClientFactory? http = null)
        {
            var gateway = new Mock<IProtocolProviderGateway>();
            gateway.Setup(item => item.GetPlayableProviderOrderAsync(It.IsAny<ProviderActorContext>(), It.IsAny<CancellationToken>())).ReturnsAsync(new[] { "qobuz" });
            var context = new DefaultHttpContext();
            context.SignIn(user ?? Owner, backendType: "jellyfin", instance: "fixture");
            return new(Service, gateway.Object, new AdminProtocolExecutionContextFactory(Factory, new SystemPlatformClock()),
                Factory, http!, new MediaAssetResolver(new TestMemoryApplicationCache(), NullLogger<MediaAssetResolver>.Instance),
                new TrackMatchDecisionEngine(), null!, applicationCache: cache)
            { ControllerContext = new() { HttpContext = context } };
        }

        public ValueTask DisposeAsync() => database.DisposeAsync();
    }

    private static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
}
