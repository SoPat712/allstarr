using System.Text.Json;
using allstarr.Core.Capabilities;
using allstarr.Core.Identity;
using allstarr.Core.Matching;
using allstarr.Core.Protocols;
using allstarr.Core.Releases;
using allstarr.Core.Routing;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using allstarr.Services.MusicBrainz;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace allstarr.Tests;

public sealed partial class NewReleasesTests
{
    [Fact]
    public async Task LibraryIndex_artist_votes_count_recordings_once_and_require_a_strict_majority()
    {
        var first = await ArtistSongAsync("First", "winner");
        await ArtistIdentityAsync(first, "winner");
        await ArtistSongAsync("Second", "winner");
        await ArtistSongAsync("Third", "other");
        var index = ArtistIndex();

        Assert.Equal("winner", Assert.Single(await index.ReadAsync(_first, "Artist")).ArtistId);
        await ArtistSongAsync("Fourth", "other");
        Assert.Empty(await index.ReadAsync(_first, "Artist"));
        await ArtistSongAsync("Fifth", "third");
        Assert.Empty(await index.ReadAsync(_first, "Artist"));
    }

    [Fact]
    public async Task LibraryIndex_artist_links_on_one_song_when_the_service_credits_the_same_name()
    {
        await ArtistSongAsync("Only", "solo");

        Assert.Equal(new LibraryArtistLink("deezer", "solo"), Assert.Single(await ArtistIndex().ReadAsync(_first, "Artist")));
    }

    [Fact]
    public async Task LibraryIndex_artist_credited_under_another_name_needs_two_songs()
    {
        // A CD rip tagged differently from the service still links once two of its songs match.
        var first = await ArtistSongAsync("First", null);
        await ArtistIdentityAsync(first, "renamed", creditedAs: "Artiste");
        Assert.Empty(await ArtistIndex().ReadAsync(_first, "Artist"));

        var second = await ArtistSongAsync("Second", null);
        await ArtistIdentityAsync(second, "renamed", creditedAs: "Artiste");
        Assert.Equal("renamed", Assert.Single(await ArtistIndex().ReadAsync(_first, "Artist")).ArtistId);
    }

    [Fact]
    public async Task LibraryIndex_artist_songs_link_only_when_the_library_and_the_service_report_the_same_isrc()
    {
        // Both songs are matched to the service's songs, but the library has no ISRC for one and the service reports
        // another ISRC for the other, so neither shows that the service's song is the library's.
        var first = await ArtistSongAsync("First", null, isrc: null);
        var second = await ArtistSongAsync("Second", null, isrc: "XXTST2600002");
        await ArtistIdentityAsync(first, "namesake", isrc: "XXTST2600001");
        await ArtistIdentityAsync(second, "namesake", isrc: "XXTST2600099");
        var index = ArtistIndex();

        Assert.Empty(await index.ReadAsync(_first, "Artist"));
        var unproven = (await index.ReadReviewAsync(_first, ["Artist"], detail: true))["Artist"];
        Assert.Empty(unproven.Songs);
        Assert.Empty(unproven.Evidence);

        // The same songs once the library's tags carry the ISRCs the service reports, however they are written.
        await using (var db = _factory.CreateDbContext())
        {
            foreach (var song in await db.LibraryTracks.ToArrayAsync())
            {
                song.Isrc = song.Title == "First" ? "xx-tst-26-00001" : "XXTST2600099";
                song.Revision++;
            }
            await db.SaveChangesAsync();
        }
        Assert.Equal(new LibraryArtistLink("deezer", "namesake"), Assert.Single(await index.ReadAsync(_first, "Artist")));
        var proven = Assert.Single((await index.ReadReviewAsync(_first, ["Artist"], detail: true))["Artist"].Evidence);
        Assert.Equal(2, proven.SharedSongs);
    }

    [Fact]
    public async Task LibraryIndex_artist_comparison_counts_each_service_artists_shared_isrc_songs_and_the_albums_the_artist_leads()
    {
        // One shared song each is no majority, so neither service artist is tied and both stay open questions.
        var first = await ArtistSongAsync("First", "one");
        var second = await ArtistSongAsync("Second", "two");
        await ArtistSongAsync("Unmatched", null);
        await using (var db = _factory.CreateDbContext())
        {
            await db.LibraryTracks.Where(song => song.Id == first.Id).ExecuteUpdateAsync(update => update.SetProperty(song => song.Album, "Lanterns Over Kelp"));
            // A guest spot on someone else's album is not one of the artist's albums.
            await db.LibraryTracks.Where(song => song.Id == second.Id).ExecuteUpdateAsync(update => update
                .SetProperty(song => song.Album, "Tidepool Static").SetProperty(song => song.AlbumArtist, "Someone Else"));
        }
        var index = ArtistIndex();

        var comparison = await index.ReadComparisonAsync(_first, "Artist");
        Assert.Empty(comparison.Proof.Songs);
        Assert.Equal(3, comparison.SongCount);
        Assert.Equal(["Lanterns Over Kelp"], comparison.AlbumTitles);
        Assert.Equal(1, comparison.SharedSongs("deezer", "one"));
        Assert.Equal(1, comparison.SharedSongs("deezer", "two"));
        Assert.Equal(0, comparison.SharedSongs("deezer", "namesake"));

        // A second shared song makes a majority: the artist is tied, and the count follows the songs.
        await ArtistSongAsync("Third", "one");
        var tied = await index.ReadComparisonAsync(_first, "Artist");
        Assert.Equal(new LibraryArtistLink("deezer", "one"), Assert.Single(tied.Proof.Songs));
        Assert.Equal(2, tied.SharedSongs("deezer", "one"));
        Assert.Equal(4, tied.SongCount);

        // While the songs are unchanged the evidence is reused rather than read again from every song's service copy:
        // only a fresh index, with nothing kept, reads the copies made unreadable here.
        await using (var db = _factory.CreateDbContext())
            await db.ExternalMetadataSnapshots.Where(row => row.ResourceKind == "playback-metadata")
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.PayloadJson, "{}"));
        Assert.Equal(2, (await index.ReadComparisonAsync(_first, "Artist")).SharedSongs("deezer", "one"));
        Assert.Equal(0, (await ArtistIndex().ReadComparisonAsync(_first, "Artist")).SharedSongs("deezer", "one"));
    }

    [Fact]
    public async Task LibraryIndex_artist_links_saved_under_an_earlier_rule_are_not_trusted_until_worked_out_again()
    {
        var song = await ArtistSongAsync("Only", null);
        await ArtistIdentityAsync(song, "namesake", isrc: null);
        var index = ArtistIndex();
        Assert.Empty(await index.ReadAsync(_first, "Artist"));
        await using (var db = _factory.CreateDbContext())
        {
            // The last save came from the earlier rule, which let a song matched without an ISRC tie the artists.
            var current = await db.ExternalMetadataSnapshots.SingleAsync(row => row.ResourceKind == "library-artist-index");
            var payload = JsonSerializer.Serialize(new[] { new LibraryArtistLink("deezer", "namesake") });
            db.ExternalMetadataSnapshots.Add(new()
            {
                Id = Guid.CreateVersion7(),
                OwnerUserId = current.OwnerUserId,
                ProviderId = current.ProviderId,
                ResourceKind = current.ResourceKind,
                ExternalIdHash = current.ExternalIdHash,
                SnapshotVersion = current.SnapshotVersion + 1,
                ProviderRevision = new string('c', 64),
                PayloadJson = payload,
                PayloadSha256 = new string('d', 64),
                Protocol = current.Protocol,
                BackendInstanceId = current.BackendInstanceId,
                BackendPrincipalId = current.BackendPrincipalId,
                RetrievedAt = _clock.UtcNow
            });
            await db.SaveChangesAsync();
        }

        // Search's quick read treats the name as never checked rather than trust the old tie.
        Assert.False((await index.ReadSavedAsync(_first, ["Artist"])).ContainsKey("Artist"));
        Assert.Empty(await index.ReadAsync(_first, "Artist"));
        Assert.Empty((await index.ReadSavedAsync(_first, ["Artist"]))["Artist"]);
    }

    [Fact]
    public async Task LibraryIndex_artist_skips_an_ambiguous_song_instead_of_the_whole_service()
    {
        var first = await ArtistSongAsync("First", "winner");
        await ArtistIdentityAsync(first, "conflict");
        await ArtistSongAsync("Second", "winner");
        await ArtistSongAsync("Third", "winner");

        Assert.Equal("winner", Assert.Single(await ArtistIndex().ReadAsync(_first, "Artist")).ArtistId);
    }

    [Fact]
    public async Task LibraryIndex_artist_fixes_cover_the_household_but_a_listeners_own_answer_wins_for_them()
    {
        await ArtistSongAsync("Only", "winner");
        var index = ArtistIndex(administrator: _first);

        // A listener's "not the same" drops the song link for them alone.
        Assert.True(await index.SetFixAsync(_second, "Artist", "deezer", "winner", false));
        Assert.Empty(await index.ReadAsync(_second, "Artist"));
        Assert.Single(await index.ReadAsync(_first, "Artist"));

        // The administrator's answers cover everyone: one adds an artist no song ties, one says the song link is wrong.
        Assert.True(await index.SetFixAsync(_first, "Artist", "apple-musickit", "apple", true));
        Assert.True(await index.SetFixAsync(_first, "Artist", "deezer", "winner", false));
        Assert.Equal([new LibraryArtistLink("apple-musickit", "apple")], await index.ReadAsync(_first, "Artist"));
        Assert.Equal([new LibraryArtistLink("apple-musickit", "apple")], await index.ReadAsync(_second, "Artist"));

        // The listener takes their own answer back and says "same" instead; theirs wins over the household's for them.
        Assert.True(await index.SetFixAsync(_second, "Artist", "deezer", "winner", true));
        Assert.Contains(new LibraryArtistLink("deezer", "winner"), await index.ReadAsync(_second, "Artist"));
        Assert.DoesNotContain(new LibraryArtistLink("deezer", "winner"), await index.ReadAsync(_first, "Artist"));
        var (_, fixes) = await index.ReadPartsAsync(_second, "Artist");
        Assert.Contains(new LibraryArtistFix("deezer", "winner", true, false), fixes);
        Assert.Contains(new LibraryArtistFix("apple-musickit", "apple", true, true), fixes);

        // Search reads saved links, and it sees every answer straight away.
        var saved = await index.ReadSavedAsync(_second, ["Artist"]);
        Assert.Contains(new LibraryArtistLink("deezer", "winner"), saved["Artist"]);
        Assert.Contains(new LibraryArtistLink("apple-musickit", "apple"), saved["Artist"]);
        Assert.True(await index.SetFixAsync(_second, "Artist", "deezer", "winner", null));
        Assert.DoesNotContain(new LibraryArtistLink("deezer", "winner"), (await index.ReadSavedAsync(_second, ["Artist"]))["Artist"]);
    }

    [Fact]
    public async Task LibrarySpellings_find_the_library_spelling_of_a_search_typed_without_spaces_or_punctuation()
    {
        // A large library: plenty of titles start with the same letter, and the right one must still be found.
        await using (var db = _factory.CreateDbContext())
        {
            db.LibraryTracks.AddRange(Enumerable.Range(0, 1200).Select(index => new LibraryTrackRecord
            {
                Id = Guid.CreateVersion7(),
                OwnerUserId = _first,
                Protocol = "subsonic",
                BackendInstanceId = "main",
                BackendLibraryId = "music",
                BackendItemId = "filler" + index,
                FilePath = "/music/filler" + index,
                Title = "Cyan Song " + index,
                Artist = "Filler",
                IndexedAt = _clock.UtcNow,
                SourceModifiedAt = _clock.UtcNow,
                UpdatedAt = _clock.UtcNow
            }));
            await db.SaveChangesAsync();
        }
        await ArtistSongAsync("Cyber Sex", null, "Doja Cat");
        await ArtistSongAsync("Thunderstruck", null, "AC/DC");
        await ArtistSongAsync("Don't Start Now", null, "Dua Lipa");
        var access = new Mock<IBackendLibraryAccessResolver>();
        access.Setup(value => value.ResolveUserAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid owner, CancellationToken _) => new BackendLibraryAccessContext(new(ProtocolKind.Subsonic, "main", owner.ToString(),
                new AllstarrPrincipal(owner, "subsonic", "main", owner.ToString(), "Listener", false), "spellings", _clock.UtcNow.AddMinutes(10), default),
                new(true, ["music"])));
        var spellings = new allstarr.Core.Music.LibrarySpellings(_factory, access.Object);
        var context = new ProtocolExecutionContext(ProtocolKind.Subsonic, "main", _first.ToString(),
            new AllstarrPrincipal(_first, "subsonic", "main", _first.ToString(), "Listener", false), "spellings", _clock.UtcNow.AddMinutes(1), default);

        Assert.Equal("Cyber Sex", await spellings.RespellAsync(context, "cybersex", default));
        Assert.Equal("AC/DC", await spellings.RespellAsync(context, "acdc", default));
        // A prefix asks for only the part typed, so "dont" asks the media server for "Don't".
        Assert.Equal("Don't", await spellings.RespellAsync(context, "dont", default));
        Assert.Null(await spellings.RespellAsync(context, "cyber sex", default));
        Assert.Null(await spellings.RespellAsync(context, "zz", default));
        Assert.Null(await spellings.RespellAsync(context, "nothing like it", default));
    }

    [Theory]
    [InlineData("Wait...", "Wait…")]
    [InlineData("Don't", "Don‘t")]
    [InlineData("Don't", "Don’t")]
    [InlineData("\"Heroes\"", "“Heroes”")]
    public void LibrarySpellings_typographic_punctuation_compares_like_the_typed_kind(string typed, string stored)
    {
        Assert.Equal(allstarr.Core.Music.LibrarySpellings.Compact(typed), allstarr.Core.Music.LibrarySpellings.Compact(stored));
        Assert.Equal(allstarr.Core.Music.LibrarySpellings.Compact(stored),
            allstarr.Core.Music.LibrarySpellings.Compact(new string(stored.Where(char.IsLetterOrDigit).ToArray())));
    }

    [Fact]
    public async Task LibraryIndex_artist_ignores_placeholder_credit_ids_that_name_no_real_artist()
    {
        var song = await ArtistSongAsync("Only", null);
        await ArtistIdentityAsync(song, "credit:n.QXJ0aXN0", "apple-musickit");

        Assert.Empty(await ArtistIndex().ReadAsync(_first, "Artist"));
    }

    [Fact]
    public async Task LibraryIndex_artist_conflicting_track_identities_leave_the_service_unlinked()
    {
        var first = await ArtistSongAsync("First", "winner");
        await ArtistSongAsync("Second", "winner");
        await ArtistIdentityAsync(first, "conflict");

        Assert.Empty(await ArtistIndex().ReadAsync(_first, "Artist"));
    }

    [Fact]
    public async Task LibraryIndex_artist_keeps_each_services_id_and_accepts_public_artist_aliases()
    {
        var first = await ArtistSongAsync("First", "deezer-artist");
        var second = await ArtistSongAsync("Second", "deezer-artist");
        await ArtistIdentityAsync(first, "apple-artist", "apple-download", "apple-download");
        await ArtistIdentityAsync(second, "apple-artist", "apple-musickit", "apple-download");

        var links = await ArtistIndex().ReadAsync(_first, "Artist");

        Assert.Equal(2, links.Count);
        Assert.Contains(new LibraryArtistLink("deezer", "deezer-artist"), links);
        Assert.Contains(new LibraryArtistLink("apple-musickit", "apple-artist"), links);
    }

    [Fact]
    public async Task LibraryIndex_album_artist_does_not_inherit_an_unrelated_performers_id()
    {
        await ArtistSongAsync("First", "performer");
        await ArtistSongAsync("Second", "performer");
        await using (var db = _factory.CreateDbContext())
        {
            foreach (var song in await db.LibraryTracks.ToArrayAsync()) song.AlbumArtist = "Compilation";
            await db.SaveChangesAsync();
        }

        Assert.Empty(await ArtistIndex().ReadAsync(_first, "Compilation"));
    }

    [Fact]
    public async Task LibraryIndex_artist_keeps_a_full_group_credit_when_it_contains_a_separator()
    {
        await ArtistSongAsync("First", "group", "Écho & South");
        await ArtistSongAsync("Second", "group", "Écho & South");
        Assert.Equal("group", Assert.Single(await ArtistIndex().ReadAsync(_first, "Écho & South")).ArtistId);
    }

    [Fact]
    public async Task LibraryIndex_artist_refreshes_after_a_song_link_or_metadata_changes_and_reuses_unchanged_snapshots()
    {
        var first = await ArtistSongAsync("First", "winner");
        var second = await ArtistSongAsync("Second", "winner");
        var index = ArtistIndex();
        Assert.Single(await index.ReadAsync(_first, "Artist"));
        Assert.Single(await index.ReadAsync(_first, "Artist"));
        await using (var db = _factory.CreateDbContext())
        {
            Assert.Single(await db.ExternalMetadataSnapshots.Where(row => row.ResourceKind == "library-artist-index").ToArrayAsync());
            foreach (var link in await db.ProviderTrackIdentities.ToArrayAsync()) link.VerificationMethod = "superseded";
            await db.SaveChangesAsync();
        }
        Assert.Empty(await index.ReadAsync(_first, "Artist"));
        await ArtistIdentityAsync(first, "winner");
        await ArtistIdentityAsync(second, "winner");
        Assert.Single(await ArtistIndex().ReadAsync(_first, "Artist"));
        await using (var db = _factory.CreateDbContext())
        {
            var old = await db.ExternalMetadataSnapshots.FirstAsync(row => row.ProviderTrackIdentityId != null &&
                row.ProviderTrackIdentityId == db.ProviderTrackIdentities.Where(link => link.CanonicalRecordingId == first.CanonicalRecordingId &&
                    link.VerificationMethod != "superseded").Select(link => link.Id).Single());
            db.ExternalMetadataSnapshots.Add(new()
            {
                Id = Guid.CreateVersion7(),
                OwnerUserId = old.OwnerUserId,
                ProviderId = old.ProviderId,
                ResourceKind = old.ResourceKind,
                ProviderTrackIdentityId = old.ProviderTrackIdentityId,
                ExternalIdHash = old.ExternalIdHash,
                SnapshotVersion = old.SnapshotVersion + 1,
                ProviderRevision = "2",
                PayloadSha256 = new string('b', 64),
                PayloadJson = JsonSerializer.Serialize(new { Title = "First", Artist = "Artist", ArtistId = "ext-deezer-artist-changed", first.Isrc }),
                Protocol = old.Protocol,
                BackendInstanceId = old.BackendInstanceId,
                BackendPrincipalId = old.BackendPrincipalId,
                RetrievedAt = _clock.UtcNow
            });
            await db.SaveChangesAsync();
        }
        Assert.Empty(await index.ReadAsync(_first, "Artist"));
    }

    [Fact]
    public async Task LibraryIndex_artist_shares_public_catalog_metadata_but_requires_access_and_verified_links()
    {
        await ArtistSongAsync("First", "winner");
        await ArtistSongAsync("Second", "winner");
        Assert.Single(await ArtistIndex().ReadAsync(_second, "Artist"));
        await using (var db = _factory.CreateDbContext())
        {
            foreach (var link in await db.ProviderTrackIdentities.ToArrayAsync()) link.VerificationMethod = "automatic-suggestion";
            await db.SaveChangesAsync();
        }
        Assert.Empty(await ArtistIndex().ReadAsync(_first, "Artist"));
        Assert.Empty(await ArtistIndex().ReadAsync(_second, "Artist"));
        Assert.Empty(await ArtistIndex(libraries: ["private"]).ReadAsync(_first, "Artist"));
    }

    [Fact]
    public async Task LibraryIndex_artist_does_not_share_private_account_identities()
    {
        var first = await ArtistSongAsync("First", null);
        var second = await ArtistSongAsync("Second", null);
        var account = Guid.CreateVersion7();
        await using (var db = _factory.CreateDbContext())
        {
            db.ProviderAccounts.Add(new() { Id = account, OwnerUserId = _first, ProviderId = "deezer", DisplayName = "Private", Enabled = true });
            await db.SaveChangesAsync();
        }
        await ArtistIdentityAsync(first, "private-artist", accountId: account);
        await ArtistIdentityAsync(second, "private-artist", accountId: account);

        Assert.Single(await ArtistIndex().ReadAsync(_first, "Artist"));
        Assert.Empty(await ArtistIndex().ReadAsync(_second, "Artist"));
    }

    [Fact]
    public async Task LibraryIndex_verified_artist_replaces_search_follows_and_drives_release_checks_without_name_search()
    {
        await ArtistSongAsync("First", "verified");
        await ArtistSongAsync("Second", "verified");
        var service = new NewReleasesService(_factory, _clock, _router.Object, _settings.Object, artistIndex: ArtistIndex());
        var resolved = await service.ResolveLibraryArtistAsync(_first, "Artist", null, [], []);
        Assert.Equal("verified", resolved?.ArtistId);
        await service.FollowAsync(_first, new("deezer", "weaker", "Artist", LibraryArtistId: "native"));
        Assert.Equal("verified", Assert.Single(await service.ListAsync(_first)).ArtistId);
        await service.PollAsync(_first, Guid.CreateVersion7(), default);
        _metadata.Verify(value => value.GetArtistAlbumsAsync(It.IsAny<ProviderExecutionContext>(),
            It.Is<ProviderArtistItemsRequest>(request => request.Id.Value == "verified")), Times.Once);
        _metadata.Verify(value => value.SearchArtistsAsync(It.IsAny<ProviderExecutionContext>(), It.IsAny<ProviderMetadataSearchRequest>()), Times.Never);
        await StoreLibraryArtistIdentifier(_first, "verified", Guid.NewGuid().ToString());
        _router.Setup(value => value.PlanAsync<IProviderMetadataCapability>(It.IsAny<ProviderRouteRequest>()))
            .ReturnsAsync((ProviderRouteRequest request) => new ProviderRoutePlan<IProviderMetadataCapability>(request, [],
                new(request.CorrelationId, request.Capability, "deezer", null, [])));
        await service.FollowAsync(_first, new("jellyfin", "native", "Artist", LibraryArtistId: "native",
            LibraryMusicBrainzArtistId: Guid.NewGuid().ToString()));
        Assert.NotNull(Assert.Single((await service.ReadAsync(_first)).Coverage).Reason);
    }

    [Fact]
    public async Task LibraryIndex_release_follow_stops_using_a_link_when_its_song_evidence_conflicts()
    {
        var first = await ArtistSongAsync("First", "verified");
        await ArtistSongAsync("Second", "verified");
        var service = new NewReleasesService(_factory, _clock, _router.Object, _settings.Object, artistIndex: ArtistIndex());
        await service.FollowAsync(_first, new("jellyfin", "native", "Artist", LibraryArtistId: "native"));
        Assert.True(Assert.Single(await service.ListAsync(_first)).FromSongLinks);
        await ArtistIdentityAsync(first, "conflict");
        Assert.Equal("jellyfin", Assert.Single(await service.ListAsync(_first)).ProviderId);
        Assert.Equal("library-only", Assert.Single((await service.ReadAsync(_first)).Coverage).Status);
    }

    [Fact]
    public async Task LibraryIndex_unlinked_follow_matches_songs_in_the_background_then_checks_releases()
    {
        await ArtistSongAsync("First", null);
        await ArtistSongAsync("Second", null);
        var gateway = new Mock<IProtocolProviderGateway>();
        gateway.Setup(value => value.GetProviderOrder(ProviderCapabilityKind.Streaming)).Returns(["deezer"]);
        gateway.Setup(value => value.SearchAutomaticProviderSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", It.IsAny<string>(), 15))
            .ReturnsAsync((ProtocolExecutionContext _, string provider, string query, int _) => ProviderOutcome<IReadOnlyList<Song>>.Success(
                new[] { "First", "Second" }.Where(query.Contains).Select(title => new Song
                {
                    Title = title,
                    Artist = "Artist",
                    Duration = 180,
                    ExternalProvider = "deezer",
                    ExternalId = title,
                    ArtistId = "ext-deezer-artist-verified"
                }).ToArray()));
        var identities = new Mock<ITrackIdentityService>();
        gateway.Setup(value => value.RememberTrackAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>()))
            .Returns(async (ProtocolExecutionContext _, string publicId) =>
            {
                await using var db = _factory.CreateDbContext();
                var local = await db.LibraryTracks.SingleAsync(row => "ext-deezer-song-" + row.Title == publicId);
                await ArtistIdentityAsync(local, "verified");
            });
        var index = ArtistIndex(gateway.Object, identities.Object);
        var service = new NewReleasesService(_factory, _clock, _router.Object, _settings.Object, artistIndex: index);
        await service.FollowAsync(_first, new("jellyfin", "native", "Artist", LibraryArtistId: "native"));

        Assert.Empty(await index.ReadAsync(_first, "Artist"));
        await service.PollAsync(_first, Guid.CreateVersion7(), default);

        Assert.Equal("verified", Assert.Single(await service.ListAsync(_first)).ArtistId);
        Assert.Equal(1, _calls);
        // The first matched song credits the same name, so the link holds and the rest of the run is skipped.
        gateway.Verify(value => value.RememberTrackAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>()), Times.Once);
        identities.Verify(value => value.LinkLibraryRecordingsAsync(It.IsAny<ProviderActorContext>(), It.IsAny<string>(), null,
            It.IsAny<Guid?>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task LibraryIndex_artist_backfill_is_bounded_across_continuations_of_the_same_run()
    {
        for (var i = 0; i < 8; i++) await ArtistSongAsync("Song " + i, null);
        var gateway = new Mock<IProtocolProviderGateway>();
        gateway.Setup(value => value.GetProviderOrder(ProviderCapabilityKind.Streaming)).Returns(["deezer"]);
        gateway.Setup(value => value.SearchAutomaticProviderSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", It.IsAny<string>(), 15))
            .ReturnsAsync(ProviderOutcome<IReadOnlyList<Song>>.Success([]));
        var index = ArtistIndex(gateway.Object);
        var job = Guid.CreateVersion7();
        Assert.Equal(5, await index.BackfillAsync(_first, "Artist", job, default));
        Assert.Equal(0, await index.BackfillAsync(_first, "Artist", job, default));
        Assert.Equal(3, await index.BackfillAsync(_first, "Artist", Guid.CreateVersion7(), default));
        Assert.Empty(await index.ReadAsync(_first, "Artist"));
        gateway.Verify(value => value.RememberTrackAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>()), Times.Never);
    }

    [Fact]
    public async Task LibraryIndex_release_read_plans_each_service_once_for_all_library_artists()
    {
        foreach (var name in new[] { "Alpha", "Beta", "Gamma" }) await ArtistSongAsync(name + " song", name.ToLowerInvariant(), artist: name);
        var service = new NewReleasesService(_factory, _clock, _router.Object, _settings.Object, artistIndex: ArtistIndex());
        foreach (var name in new[] { "Alpha", "Beta", "Gamma" })
            await service.FollowAsync(_first, new("jellyfin", "native-" + name, name, LibraryArtistId: "native-" + name));
        _router.Invocations.Clear();

        var inbox = await service.ReadAsync(_first);

        Assert.Equal(["alpha", "beta", "gamma"], inbox.Coverage.Select(item => item.Artist.ArtistId));
        Assert.All(inbox.Coverage, item => Assert.NotEqual("library-only", item.Status));
        // Checking the artists' songs and reading their catalogs share one route to the service.
        _router.Verify(value => value.PlanAsync<IProviderMetadataCapability>(It.IsAny<ProviderRouteRequest>()), Times.Once);
    }

    [Fact]
    public async Task LibraryIndex_release_list_checks_several_library_artists_at_the_same_time()
    {
        foreach (var name in new[] { "Alpha", "Beta", "Gamma" }) await ArtistSongAsync(name + " song", name.ToLowerInvariant(), artist: name);
        var waiting = 0;
        var together = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var holding = false;
        var access = new Mock<IBackendLibraryAccessResolver>();
        access.Setup(value => value.ResolveUserAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .Returns(async (Guid owner, CancellationToken _) =>
            {
                if (Volatile.Read(ref holding))
                {
                    // Each artist's check waits here until all three are waiting; one waiting alone gives up instead of hanging.
                    if (Interlocked.Increment(ref waiting) == 3) together.TrySetResult();
                    await Task.WhenAny(together.Task, Task.Delay(TimeSpan.FromSeconds(5), _));
                    Interlocked.Decrement(ref waiting);
                }
                return new BackendLibraryAccessContext(new(ProtocolKind.Subsonic, "main", owner.ToString(),
                    new AllstarrPrincipal(owner, "subsonic", "main", owner.ToString(), "Listener", false), "artist-index", _clock.UtcNow.AddMinutes(10), default),
                    new(true, ["music"]));
            });
        var gateway = Mock.Of<IProtocolProviderGateway>();
        var index = new LibraryArtistIndex(_factory, access.Object, _clock,
            new TrackMatchPlayableSearch(gateway, new(), NullLogger<TrackMatchPlayableSearch>.Instance), gateway, Mock.Of<ITrackIdentityService>());
        var service = new NewReleasesService(_factory, _clock, _router.Object, _settings.Object, artistIndex: index);
        foreach (var name in new[] { "Alpha", "Beta", "Gamma" })
            await service.FollowAsync(_first, new("jellyfin", "native-" + name, name, LibraryArtistId: "native-" + name));
        Volatile.Write(ref holding, true);

        var artists = await service.ListAsync(_first);

        Assert.True(together.Task.IsCompletedSuccessfully, "The library artists were checked one after another.");
        Assert.Equal(["alpha", "beta", "gamma"], artists.Select(item => item.ArtistId));
    }

    private LibraryArtistIndex ArtistIndex(IProtocolProviderGateway? gateway = null, ITrackIdentityService? identities = null, string[]? libraries = null,
        Guid? administrator = null, allstarr.Core.Music.EmptyServiceArtists? empty = null, IDbContextFactory<AllstarrDbContext>? factory = null,
        IProviderRegistry? registry = null, IMusicBrainzCatalogClient? musicBrainz = null)
    {
        var access = new Mock<IBackendLibraryAccessResolver>();
        access.Setup(value => value.ResolveUserAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid owner, CancellationToken _) => new BackendLibraryAccessContext(new(ProtocolKind.Subsonic, "main", owner.ToString(),
                new AllstarrPrincipal(owner, "subsonic", "main", owner.ToString(), "Listener", owner == administrator), "artist-index", _clock.UtcNow.AddMinutes(10), default),
                new(true, libraries ?? ["music"])));
        gateway ??= Mock.Of<IProtocolProviderGateway>();
        return new(factory ?? _factory, access.Object, _clock,
            new TrackMatchPlayableSearch(gateway, new(), NullLogger<TrackMatchPlayableSearch>.Instance),
            gateway, identities ?? Mock.Of<ITrackIdentityService>(), registry, empty, musicBrainz: musicBrainz);
    }

    // Stands for "a fresh ISRC of the song's own" in the song helpers below; pass null for a song without one.
    private const string OwnIsrc = "own";
    private int _isrcs;

    private async Task<LibraryTrackRecord> ArtistSongAsync(string title, string? artistId, string artist = "Artist", string? isrc = OwnIsrc)
    {
        await using var db = _factory.CreateDbContext();
        var recording = new CanonicalRecordingRecord
        {
            Id = Guid.CreateVersion7(),
            CreatedByUserId = _first,
            Title = title,
            CreatedAt = _clock.UtcNow,
            UpdatedAt = _clock.UtcNow
        };
        db.CanonicalRecordings.Add(recording);
        var song = new LibraryTrackRecord
        {
            Id = Guid.CreateVersion7(),
            OwnerUserId = _first,
            CanonicalRecordingId = recording.Id,
            Protocol = "subsonic",
            BackendInstanceId = "main",
            BackendLibraryId = "music",
            BackendItemId = title,
            FilePath = "/music/" + title,
            Title = title,
            Artist = artist,
            DurationMilliseconds = 180000,
            Isrc = isrc == OwnIsrc ? $"XXTST{Interlocked.Increment(ref _isrcs):D7}" : isrc,
            IndexedAt = _clock.UtcNow,
            SourceModifiedAt = _clock.UtcNow,
            UpdatedAt = _clock.UtcNow
        };
        db.LibraryTracks.Add(song);
        await db.SaveChangesAsync();
        if (artistId != null) await ArtistIdentityAsync(song, artistId);
        return song;
    }

    // The service's song reports the library song's ISRC unless told otherwise.
    private async Task ArtistIdentityAsync(LibraryTrackRecord song, string artistId, string provider = "deezer", string? publicProvider = null,
        Guid? accountId = null, string? creditedAs = null, string? isrc = OwnIsrc)
    {
        await using var db = _factory.CreateDbContext();
        var external = Guid.CreateVersion7().ToString();
        var link = new ProviderTrackIdentityRecord
        {
            Id = Guid.CreateVersion7(),
            CanonicalRecordingId = song.CanonicalRecordingId!.Value,
            ProviderId = provider,
            ResourceKind = ProviderResourceKind.Track,
            Scope = accountId == null ? ProviderIdentityScope.Catalog : ProviderIdentityScope.Account,
            ProviderAccountId = accountId,
            ExternalId = external,
            ExternalIdHash = CanonicalCatalogKeys.Hash(external),
            Verification = ProviderIdentityVerification.Verified,
            VerificationMethod = "availability",
            DecisionVersion = 1,
            VerifiedAt = _clock.UtcNow,
            CreatedAt = _clock.UtcNow,
            UpdatedAt = _clock.UtcNow
        };
        db.ProviderTrackIdentities.Add(link);
        db.ExternalMetadataSnapshots.Add(new()
        {
            Id = Guid.CreateVersion7(),
            OwnerUserId = _first,
            ProviderId = provider,
            ResourceKind = "playback-metadata",
            ProviderAccountId = accountId,
            ProviderTrackIdentityId = link.Id,
            ExternalIdHash = link.ExternalIdHash,
            SnapshotVersion = 1,
            ProviderRevision = "1",
            PayloadJson = JsonSerializer.Serialize(new
            {
                song.Title,
                Artist = creditedAs ?? song.Artist,
                ArtistId = $"ext-{publicProvider ?? provider}-artist-{artistId}",
                Isrc = isrc == OwnIsrc ? song.Isrc : isrc
            }),
            PayloadSha256 = new string('a', 64),
            Protocol = "subsonic",
            BackendInstanceId = "main",
            BackendPrincipalId = _first.ToString(),
            RetrievedAt = _clock.UtcNow
        });
        await db.SaveChangesAsync();
    }
}
