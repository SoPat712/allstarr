using allstarr.Core.Storage;
using allstarr.Core.ListeningHistory;
using allstarr.Core.Music;
using allstarr.Core.Playback;
using allstarr.Core.Playlists;
using allstarr.Core.Playlists.Targets;
using allstarr.Core.Protocols;
using allstarr.Models.Domain;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace allstarr.Tests;

public sealed partial class PersonalMixServiceTests
{
    private async Task<Song> Played(string id, string title, string artist, IEnumerable<DateTimeOffset> plays, Guid? user = null,
        string source = "import", Guid? libraryTrack = null, string? reference = null)
    {
        await using var db = factory.CreateDbContext();
        var recording = Guid.NewGuid();
        db.CanonicalRecordings.Add(new() { Id = recording, CreatedByUserId = user ?? owner });
        var song = new Song
        {
            Id = reference ?? "ext-deezer-song-" + id,
            ExternalProvider = reference == null ? "deezer" : null,
            ExternalId = reference == null ? id : null,
            IsLocal = reference != null,
            CanonicalRecordingId = recording,
            Artist = artist,
            Title = title,
            ExplicitContentLyrics = 0,
            Album = "Album",
            Duration = 180
        };
        if (reference == null) songs[id] = song;
        await db.SaveChangesAsync();
        db.ListeningEvents.AddRange(plays.Select(at => new ListeningEventRecord
        {
            Id = Guid.NewGuid(),
            OwnerUserId = user ?? owner,
            Protocol = protocol,
            BackendInstanceId = "main",
            OccurrenceKey = Guid.NewGuid().ToString(),
            State = ListeningEventState.Completed,
            TrackReference = song.Id,
            CanonicalRecordingId = recording,
            LibraryTrackId = libraryTrack,
            Title = title,
            Artist = artist,
            StartedAt = at,
            ListenedAt = at,
            UpdatedAt = at,
            SourceKind = source,
            ImportProvenance = source == "import" ? "history" : null,
            DurationMilliseconds = 180000
        }));
        await db.SaveChangesAsync();
        return song;
    }

    private async Task<PersonalMix> Generate(string kind)
    {
        var id = (await service.ListAsync(owner, "UTC")).Single(item => item.Kind == kind).Id;
        return (await service.GenerateAsync(owner, id)).Single(item => item.Id == id);
    }

    [Theory]
    [InlineData("2026-07-01T12:00:00Z", false)]
    [InlineData("2026-11-14T12:00:00Z", false)]
    [InlineData("2026-11-15T12:00:00Z", true)]
    [InlineData("2027-01-06T12:00:00Z", true)]
    [InlineData("2027-01-07T12:00:00Z", false)]
    public async Task Christmas_songs_stay_out_of_mixes_outside_their_season(string now, bool shown)
    {
        clock.UtcNow = DateTimeOffset.Parse(now);
        await Played("1", "Last Christmas", "Artist 1", [clock.UtcNow.AddDays(-1), clock.UtcNow.AddDays(-2)]);
        await Played("2", "Summer Song", "Artist 2", [clock.UtcNow.AddDays(-1)]);

        var mix = await Generate("on-repeat");

        Assert.Equal(shown, mix.Songs.Any(item => item.Song.Title == "Last Christmas"));
        Assert.Contains(mix.Songs, item => item.Song.Title == "Summer Song");
        Assert.Equal(shown ? 0 : 1, mix.Evidence!.Excluded.GetValueOrDefault("Out of season"));
    }

    [Fact]
    public async Task A_song_marked_seasonal_by_hand_waits_for_its_season()
    {
        clock.UtcNow = DateTimeOffset.Parse("2026-07-01T12:00:00Z");
        var marked = await Played("1", "Snow Day", "Artist 1", [clock.UtcNow.AddDays(-1)]);
        await Played("2", "Summer Song", "Artist 2", [clock.UtcNow.AddDays(-1)]);
        await taste.MarkSeasonalAsync(owner, PersonalMixRules.Key(marked), true);

        var mix = await Generate("on-repeat");

        Assert.Equal(["Summer Song"], mix.Songs.Select(item => item.Song.Title));
        Assert.True((await taste.GetAsync(owner)).SeasonalMarks[PersonalMixRules.Key(marked)]);
    }

    [Fact]
    public async Task Time_of_day_mix_holds_what_the_listener_plays_at_this_hour()
    {
        clock.UtcNow = DateTimeOffset.Parse("2026-10-29T09:00:00Z");
        for (var i = 0; i < 12; i++)
        {
            await Played("m" + i, "Morning " + i, "Morning artist " + i, Enumerable.Range(1, 3).Select(day => clock.UtcNow.Date.AddDays(-day).AddHours(7.5)).Select(at => new DateTimeOffset(at, TimeSpan.Zero)));
            await Played("e" + i, "Evening " + i, "Evening artist " + i, Enumerable.Range(1, 3).Select(day => clock.UtcNow.Date.AddDays(-day).AddHours(19)).Select(at => new DateTimeOffset(at, TimeSpan.Zero)));
        }

        var mix = await Generate(PersonalMixRules.TimeOfDay);

        Assert.True(mix.Readiness.Ready);
        Assert.Equal("Your Mornings", mix.Name);
        Assert.Equal(12, mix.Songs.Count);
        Assert.All(mix.Songs, item => Assert.StartsWith("Morning ", item.Song.Title));
        Assert.All(mix.Songs, item => Assert.Equal("Played 3 times in the morning", item.Reason));
        Assert.Equal("0 5,12,17,22 * * *", PersonalMixRules.Cron(PersonalMixRules.TimeOfDay));
    }

    [Fact]
    public async Task On_this_day_mix_plays_this_week_in_the_earlier_year_with_the_most_songs()
    {
        for (var i = 0; i < 12; i++)
        {
            await Played("a" + i, "Back then " + i, "Artist a" + i, [DateTimeOffset.Parse("2024-10-27T12:00:00Z")]);
            await Played("b" + i, "Other week " + i, "Artist b" + i, [DateTimeOffset.Parse("2025-06-01T12:00:00Z")]);
        }
        await Played("c", "Last year this week", "Artist c", [DateTimeOffset.Parse("2025-10-30T12:00:00Z")]);

        var mix = await Generate(PersonalMixRules.OnThisDay);

        Assert.True(mix.Readiness.Ready);
        Assert.Equal("This Week in 2024", mix.Name);
        Assert.Equal(12, mix.Songs.Count);
        Assert.All(mix.Songs, item => Assert.Equal("Played once this week in 2024", item.Reason));
    }

    [Fact]
    public async Task On_this_day_mix_waits_until_an_earlier_year_holds_enough_songs()
    {
        for (var i = 0; i < 3; i++) await Played("a" + i, "Back then " + i, "Artist a" + i, [DateTimeOffset.Parse("2024-10-29T12:00:00Z")]);

        var mix = await Generate(PersonalMixRules.OnThisDay);

        Assert.False(mix.Readiness.Ready);
        Assert.Empty(mix.Songs);
        Assert.Equal("Not enough listening from this week in earlier years yet.", mix.Readiness.Message);
    }

    [Theory]
    [InlineData("2026-12-05T12:00:00Z", "Your 2026", "This year")]
    [InlineData("2026-10-29T12:00:00Z", "Your 2025", "Last year")]
    public async Task Your_year_mix_sums_up_the_year_from_december_and_the_year_before_until_then(string now, string name, string kept)
    {
        clock.UtcNow = DateTimeOffset.Parse(now);
        await Played("top", "This year 0", "Artist top", Enumerable.Repeat(DateTimeOffset.Parse("2026-03-01T12:00:00Z"), 5));
        for (var i = 1; i < 12; i++)
        {
            await Played("t" + i, "This year " + i, "Artist t" + i, [DateTimeOffset.Parse("2026-03-01T12:00:00Z")]);
            await Played("l" + i, "Last year " + i, "Artist l" + i, Enumerable.Repeat(DateTimeOffset.Parse("2025-03-01T12:00:00Z"), i == 1 ? 5 : 1));
        }

        var mix = await Generate(PersonalMixRules.YourYear);

        Assert.Equal(name, mix.Name);
        Assert.All(mix.Songs, item => Assert.StartsWith(kept, item.Song.Title));
        Assert.Equal(5, mix.Songs.Count == 0 ? 0 : int.Parse(mix.Songs[0].Reason.Split(' ')[1]));
    }

    [Fact]
    public async Task Plays_during_private_listening_stay_in_history_but_out_of_mixes_and_recap()
    {
        await Played("1", "Before", "Artist 1", [clock.UtcNow.AddHours(-2)], source: "protocol");
        await taste.SetPausedAsync(owner, true);
        clock.UtcNow += TimeSpan.FromHours(1);
        await Played("2", "Private", "Artist 2", [clock.UtcNow], source: "protocol");
        clock.UtcNow += TimeSpan.FromHours(1);
        await taste.SetPausedAsync(owner, false);
        clock.UtcNow += TimeSpan.FromMinutes(1);

        var mix = await Generate("on-repeat");

        Assert.Equal(["Before"], mix.Songs.Select(item => item.Song.Title));
        await using var db = factory.CreateDbContext();
        Assert.Equal(2, await db.ListeningEvents.CountAsync(item => item.OwnerUserId == owner));
        var scope = new IntelligenceScope(owner, protocol, "main");
        var period = ListeningStatsService.CreatePeriod("all", null, clock.UtcNow, TimeZoneInfo.Utc);
        var counted = await ListeningStatsService.ReadAsync(db, scope, period, TimeZoneInfo.Utc, default, clock.UtcNow,
            exclusions: await TasteService.ExclusionsAsync(db, owner, default));
        Assert.Equal(1, counted.PlayCount);
        Assert.Equal("Before", counted.FirstSong!.Title);
        Assert.Equal(new ListeningStatsPoint("2026-10", 1), counted.TopMonth);
        Assert.Equal(2, (await ListeningStatsService.ReadAsync(db, scope, period, TimeZoneInfo.Utc, default, clock.UtcNow)).PlayCount);
    }

    [Fact]
    public async Task Songs_in_a_playlist_left_out_dont_shape_mixes_until_it_counts_again()
    {
        var sleep = await Played("1", "Rain sounds", "Artist 1", [clock.UtcNow.AddDays(-1)]);
        await Played("2", "Daytime", "Artist 2", [clock.UtcNow.AddDays(-1)]);
        var target = new Mock<IBackendPlaylistTarget>();
        target.Setup(item => item.ReadAsync(It.Is<BackendPlaylistTargetContext>(context => context.VerifiedPrincipalId == owner.ToString()), "sleep", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BackendPlaylistTargetResult<BackendPlaylistSnapshot>(BackendPlaylistTargetStatus.Success,
                new BackendPlaylistSnapshot("sleep", "Sleep", [new BackendPlaylistMember(sleep.Id)], "1")));
        var targets = new Mock<IBackendPlaylistTargetResolver>();
        targets.Setup(item => item.Resolve(protocol)).Returns(target.Object);

        await taste.SetPlaylistCountedAsync(owner, "sleep", false, targets.Object);
        var left = await Generate("on-repeat");
        await taste.SetPlaylistCountedAsync(owner, "sleep", true, targets.Object);
        clock.UtcNow += TimeSpan.FromMinutes(16);
        var counted = await Generate("on-repeat");

        Assert.Equal(["Daytime"], left.Songs.Select(item => item.Song.Title));
        Assert.Equal(2, counted.Songs.Count);
        Assert.Empty((await taste.GetAsync(owner)).UncountedPlaylists);
    }

    [Fact]
    public async Task Leaving_out_a_playlist_lists_it_with_its_song_count()
    {
        var sleep = await Played("1", "Rain sounds", "Artist 1", [clock.UtcNow.AddDays(-1)]);
        var target = new Mock<IBackendPlaylistTarget>();
        target.Setup(item => item.ReadAsync(It.IsAny<BackendPlaylistTargetContext>(), "sleep", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BackendPlaylistTargetResult<BackendPlaylistSnapshot>(BackendPlaylistTargetStatus.Success,
                new BackendPlaylistSnapshot("sleep", "Sleep", [new BackendPlaylistMember(sleep.Id), new BackendPlaylistMember("another")], "1")));
        var targets = new Mock<IBackendPlaylistTargetResolver>();
        targets.Setup(item => item.Resolve(protocol)).Returns(target.Object);

        await taste.SetPlaylistCountedAsync(owner, "sleep", false, targets.Object);

        Assert.Equal(new TasteUncountedPlaylistSummary("sleep", "Sleep", 2), Assert.Single((await taste.GetAsync(owner)).UncountedPlaylists));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => taste.SetPlaylistCountedAsync(owner, "missing", false, targets.Object));
    }

    private async Task<Guid[]> SharedLibrary()
    {
        access.Setup(item => item.ResolveAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<CancellationToken>())).ReturnsAsync(new BackendLibraryAccess(true, ["music"]));
        await using var db = factory.CreateDbContext();
        (await db.Users.SingleAsync(item => item.Id == other)).DisplayName = "Robin";
        var ids = new[] { "shared", "mine", "theirs" }.Select(name =>
        {
            var id = Guid.NewGuid();
            db.LibraryTracks.Add(new()
            {
                Id = id,
                OwnerUserId = owner,
                Protocol = protocol,
                BackendInstanceId = "main",
                BackendLibraryId = "music",
                BackendItemId = "local-" + name,
                Title = "Song " + name,
                Artist = "Band",
                Album = "Album",
                DurationMilliseconds = 180000
            });
            return id;
        }).ToArray();
        await db.SaveChangesAsync();
        return ids;
    }

    [Fact]
    public async Task Together_mix_is_made_only_when_both_listeners_agree_and_labels_whose_pick_each_song_is()
    {
        var tracks = await SharedLibrary();
        var day = clock.UtcNow.AddDays(-1);
        await Played("x", "Song shared", "Band", Enumerable.Repeat(day, 3), libraryTrack: tracks[0], reference: "local-shared");
        await Played("y", "Song mine", "Band", Enumerable.Repeat(day, 3), libraryTrack: tracks[1], reference: "local-mine");
        await Played("z", "Song shared", "Band", Enumerable.Repeat(day, 2), user: other, libraryTrack: tracks[0], reference: "local-shared");
        await Played("w", "Song theirs", "Band", Enumerable.Repeat(day, 4), user: other, libraryTrack: tracks[2], reference: "local-theirs");
        var kind = PersonalMixRules.Together(other);

        await service.SetTogetherAsync(owner, other, true);
        var waiting = await Generate(kind);
        await service.SetTogetherAsync(other, owner, true);
        clock.UtcNow += TimeSpan.FromMinutes(16);
        var mix = await Generate(kind);

        Assert.False(waiting.Readiness.Ready);
        Assert.Equal("Waiting for Robin to share too.", waiting.Readiness.Message);
        Assert.Equal("Together with Robin", mix.Name);
        Assert.Equal(["Song shared:You both play this", "Song mine:Your pick", "Song theirs:Robin's pick"],
            mix.Songs.Select(item => item.Song.Title + ":" + item.Reason));
        Assert.Equal([new TogetherListener(other, "Robin", true, true)], await service.TogetherListenersAsync(owner));
    }

    [Fact]
    public async Task Either_listener_stopping_clears_the_together_mix_for_both()
    {
        var tracks = await SharedLibrary();
        await Played("x", "Song shared", "Band", [clock.UtcNow.AddDays(-1)], libraryTrack: tracks[0], reference: "local-shared");
        await Played("z", "Song shared", "Band", [clock.UtcNow.AddDays(-1)], user: other, libraryTrack: tracks[0], reference: "local-shared");
        await service.SetTogetherAsync(owner, other, true);
        await service.SetTogetherAsync(other, owner, true);
        Assert.NotEmpty((await Generate(PersonalMixRules.Together(other))).Songs);

        await service.SetTogetherAsync(other, owner, false);

        var cleared = (await service.ListAsync(owner)).Single(item => item.Kind == PersonalMixRules.Together(other));
        Assert.Empty(cleared.Songs);
        Assert.Equal("Robin stopped sharing this mix.", cleared.Readiness.Message);
        Assert.Equal([new TogetherListener(owner, "", false, true)], await service.TogetherListenersAsync(other));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => service.SetTogetherAsync(owner, Guid.NewGuid(), true));
    }
}
