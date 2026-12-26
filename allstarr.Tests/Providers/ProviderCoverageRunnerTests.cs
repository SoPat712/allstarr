using allstarr.Core.Providers;
using allstarr.Core.Capabilities;
using allstarr.Core.Matching;
using allstarr.Core.Intelligence;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace allstarr.Tests;

public sealed class ProviderCoverageRunnerTests : IAsyncLifetime
{
    private readonly SqliteConnection connection = new("Data Source=:memory:");
    private readonly TestClock clock = new();
    private readonly Mock<IProtocolProviderGateway> gateway = new();
    private ProviderCheckServiceTests.Factory factory = null!;
    private readonly Guid admin = Guid.NewGuid();

    private sealed class TestClock : TimeProvider
    {
        private DateTimeOffset now = new(2026, 11, 1, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan by) => now += by;
    }

    public async Task InitializeAsync()
    {
        await connection.OpenAsync();
        factory = new(new DbContextOptionsBuilder<AllstarrDbContext>().UseSqlite(connection).Options);
        await using var db = factory.CreateDbContext();
        await db.Database.EnsureCreatedAsync();
        db.Users.Add(new()
        {
            Id = admin,
            DisplayName = "Admin",
            BackendType = "jellyfin",
            BackendInstanceId = "main",
            BackendPrincipalId = "admin",
            Enabled = true,
            IsAdmin = true
        });
        await db.SaveChangesAsync();
        gateway.Setup(item => item.GetProviderOrder(ProviderCapabilityKind.Streaming)).Returns(["has-it", "missing-it", "broken"]);
        gateway.Setup(item => item.GetProviderOrder(ProviderCapabilityKind.Lyrics)).Returns(["kept", "words"]);
        gateway.Setup(item => item.SearchAutomaticProviderSongsAsync(It.IsAny<ProtocolExecutionContext>(), "has-it", It.IsAny<string>(), 15))
            .ReturnsAsync(ProviderOutcome<IReadOnlyList<Song>>.Success([
                new() { ExternalProvider = "has-it", ExternalId = "song", Title = "Song", Artist = "Artist", Album = "Album" }]));
        gateway.Setup(item => item.SearchAutomaticProviderSongsAsync(It.IsAny<ProtocolExecutionContext>(), "missing-it", It.IsAny<string>(), 15))
            .ReturnsAsync(ProviderOutcome<IReadOnlyList<Song>>.Success([
                new() { ExternalProvider = "missing-it", ExternalId = "other", Title = "Songs About Something", Artist = "Artist", Album = "Album" }]));
        gateway.Setup(item => item.SearchAutomaticProviderSongsAsync(It.IsAny<ProtocolExecutionContext>(), "broken", It.IsAny<string>(), 15))
            .ReturnsAsync(ProviderOutcome<IReadOnlyList<Song>>.Failure(new(ProviderErrorKind.TransientFailure)));
    }

    public async Task DisposeAsync() => await connection.DisposeAsync();

    private ProviderCoverageRunner Runner() => new(factory,
        new TrackMatchPlayableSearch(gateway.Object, new(), NullLogger<TrackMatchPlayableSearch>.Instance), gateway.Object, clock);

    private async Task Play(string title, int times, Guid? recording = null, long? length = 200_400, long? fileLength = null)
    {
        await using var db = factory.CreateDbContext();
        if (recording is { } id) db.CanonicalRecordings.Add(new() { Id = id, CreatedByUserId = admin });
        if (recording != null && fileLength != null)
            db.LibraryTracks.Add(new()
            {
                Id = Guid.CreateVersion7(),
                OwnerUserId = admin,
                CanonicalRecordingId = recording,
                BackendInstanceId = "main",
                BackendLibraryId = "music",
                BackendItemId = Guid.NewGuid().ToString("N"),
                Protocol = "jellyfin",
                Title = title,
                Artist = "Artist",
                DurationMilliseconds = fileLength
            });
        for (var index = 0; index < times; index++)
            db.ListeningEvents.Add(new()
            {
                Id = Guid.CreateVersion7(),
                OwnerUserId = admin,
                Protocol = "jellyfin",
                BackendInstanceId = "main",
                OccurrenceKey = Guid.NewGuid().ToString("N"),
                State = ListeningEventState.Completed,
                ListenedAt = clock.GetUtcNow(),
                UpdatedAt = clock.GetUtcNow(),
                SourceKind = "import",
                TrackReference = title,
                Title = title,
                Artist = "Artist",
                Album = "Album",
                DurationMilliseconds = length,
                CanonicalRecordingId = recording
            });
        await db.SaveChangesAsync();
    }

    private async Task<Dictionary<string, string>> Recorded()
    {
        await using var db = factory.CreateDbContext();
        return (await db.AuditEvents.AsNoTracking().Where(row => row.Category == ProviderCoverageRunner.Category).ToArrayAsync())
            .ToDictionary(row => row.SubjectId!, row => row.Outcome!);
    }

    [Fact]
    public async Task RecordsWhatEachSourceHasAndSaysNothingForOneThatCannotAnswer()
    {
        await Play("Song", 3, Guid.NewGuid());
        gateway.Setup(item => item.GetRecordingLyricsAsync(It.IsAny<ProtocolExecutionContext>(), "words", It.IsAny<Guid>(),
                It.IsAny<ProviderLyricsFormat?>(), "Song", It.IsAny<IReadOnlyList<string>?>(), "Album", 200, false, null))
            .ReturnsAsync((ProviderLyricsResult?)null);
        await Runner().RunAsync(default);
        var recorded = await Recorded();
        Assert.Equal("found", recorded["has-it/streaming"]);
        Assert.Equal("missing", recorded["missing-it/streaming"]);
        Assert.False(recorded.ContainsKey("broken/streaming"));
        Assert.Equal("missing", recorded["words/lyrics"]);
        Assert.False(recorded.ContainsKey("kept/lyrics"));
    }

    [Fact]
    public async Task ASourceThatFindsLyricsByTitleIsAskedThatWayEvenForASongWithNoLinks()
    {
        // Imported plays have no recording behind them, and these sources have no id of their own for any song.
        await Play("Song", 3);
        gateway.Setup(item => item.GetProviderOrder(ProviderCapabilityKind.Lyrics)).Returns(["lrclib", "qqlyrics", "words"]);
        var asked = new List<string>();
        gateway.Setup(item => item.GetLyricsAsync(It.IsAny<ProtocolExecutionContext>(), "lrclib", It.IsAny<string>(),
                It.IsAny<ProviderLyricsFormat?>(), "Song", It.IsAny<IReadOnlyList<string>?>(), "Album", 200, null))
            .Callback<ProtocolExecutionContext, string, string, ProviderLyricsFormat?, string?, IReadOnlyList<string>?, string?, int?, string?>(
                (_, _, id, _, _, _, _, _, _) => asked.Add(id))
            .ReturnsAsync(new ProviderLyricsResult(ProviderLyricsAvailabilityState.Available, "lrclib", ProviderLyricsFormat.LineTimed,
                "[00:01.00] words"));
        gateway.Setup(item => item.GetLyricsAsync(It.IsAny<ProtocolExecutionContext>(), "qqlyrics", It.IsAny<string>(),
                It.IsAny<ProviderLyricsFormat?>(), "Song", It.IsAny<IReadOnlyList<string>?>(), "Album", 200, null))
            .ReturnsAsync((ProviderLyricsResult?)null);

        await Runner().RunAsync(default);

        var recorded = await Recorded();
        Assert.Equal("found", recorded["lrclib/lyrics"]);
        Assert.Equal("missing", recorded["qqlyrics/lyrics"]);
        // One that reads by its own id has nothing to go on for this song, and says nothing.
        Assert.False(recorded.ContainsKey("words/lyrics"));
        Assert.Equal(64, Assert.Single(asked).Length);
        gateway.Verify(item => item.GetRecordingLyricsAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<Guid>(),
            It.IsAny<ProviderLyricsFormat?>(), It.IsAny<string?>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<string?>(), It.IsAny<int?>(),
            It.IsAny<bool>(), It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public async Task ASongWithNoKnownLengthSaysNothingAboutLyrics()
    {
        // Sources that tell songs apart by length answer "no lyrics" at once without it; that isn't a miss to count.
        await Play("Song", 3, Guid.NewGuid(), length: null);
        gateway.Setup(item => item.GetProviderOrder(ProviderCapabilityKind.Lyrics)).Returns(["qqlyrics", "words"]);

        await Runner().RunAsync(default);

        var recorded = await Recorded();
        Assert.Equal("found", recorded["has-it/streaming"]);
        Assert.DoesNotContain(recorded.Keys, key => key.EndsWith("/lyrics", StringComparison.Ordinal));
        gateway.Verify(item => item.GetLyricsAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<ProviderLyricsFormat?>(), It.IsAny<string?>(), It.IsAny<IReadOnlyList<string>?>(), It.IsAny<string?>(), It.IsAny<int?>(),
            It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public async Task AnImportedPlayWithNoLengthUsesTheLibraryFilesLength()
    {
        await Play("Song", 3, Guid.NewGuid(), length: null, fileLength: 187_600);
        gateway.Setup(item => item.GetProviderOrder(ProviderCapabilityKind.Lyrics)).Returns(["lrclib"]);
        gateway.Setup(item => item.GetLyricsAsync(It.IsAny<ProtocolExecutionContext>(), "lrclib", It.IsAny<string>(),
                It.IsAny<ProviderLyricsFormat?>(), "Song", It.IsAny<IReadOnlyList<string>?>(), "Album", 188, null))
            .ReturnsAsync(new ProviderLyricsResult(ProviderLyricsAvailabilityState.Available, "lrclib", ProviderLyricsFormat.LineTimed, "[00:01.00]la"));

        await Runner().RunAsync(default);

        Assert.Equal("found", (await Recorded())["lrclib/lyrics"]);
    }

    [Fact]
    public async Task SamplesTheMostPlayedSongsAndRotatesThroughThem()
    {
        for (var index = 0; index < ProviderCoverageRunner.SongsPerRun + 2; index++) await Play($"Song {index}", index + 1);
        var titles = new List<string>();
        gateway.Setup(item => item.SearchAutomaticProviderSongsAsync(It.IsAny<ProtocolExecutionContext>(), "has-it", It.IsAny<string>(), 15))
            .Callback<ProtocolExecutionContext, string, string, int>((_, _, query, _) => titles.Add(query))
            .ReturnsAsync(ProviderOutcome<IReadOnlyList<Song>>.Success([]));
        await Runner().RunAsync(default);
        var first = titles.Distinct().Count();
        Assert.True(first >= ProviderCoverageRunner.SongsPerRun);
        titles.Clear();
        clock.Advance(TimeSpan.FromHours(6));
        await Runner().RunAsync(default);
        Assert.Contains(titles, query => query.Contains("Song 0", StringComparison.Ordinal) || query.Contains("Song 1 ", StringComparison.Ordinal));
    }

    private async Task<Dictionary<string, int>> SongsMeasured()
    {
        await using var db = factory.CreateDbContext();
        return (await db.AuditEvents.AsNoTracking().Where(row => row.Category == ProviderCoverageRunner.Category).ToArrayAsync())
            .GroupBy(row => row.SubjectId!).ToDictionary(group => group.Key, group => group.Select(row => row.CorrelationId).Distinct().Count());
    }

    [Fact]
    public async Task ASourceShortOfAScoreIsAskedAScoresWorthWhileTheOthersGetAnOrdinaryRun()
    {
        for (var index = 0; index < 40; index++) await Play($"Song {index}", index + 1);
        gateway.Setup(item => item.GetProviderOrder(ProviderCapabilityKind.Streaming)).Returns(["has-it", "broken"]);
        await Runner().RunAsync(default);
        Assert.Equal(ProviderScoreService.MinimumSongs, (await SongsMeasured())["has-it/streaming"]);

        // A source that arrives later starts from nothing: it gets its score's worth, the measured one its usual ten.
        gateway.Setup(item => item.GetProviderOrder(ProviderCapabilityKind.Streaming)).Returns(["has-it", "missing-it", "broken"]);
        var asked = new Dictionary<string, int>();
        foreach (var provider in new[] { "has-it", "missing-it", "broken" })
            gateway.Setup(item => item.SearchAutomaticProviderSongsAsync(It.IsAny<ProtocolExecutionContext>(), provider, It.IsAny<string>(), 15))
                .Callback(() => asked[provider] = asked.GetValueOrDefault(provider) + 1)
                .ReturnsAsync(provider == "broken"
                    ? ProviderOutcome<IReadOnlyList<Song>>.Failure(new(ProviderErrorKind.TransientFailure))
                    : ProviderOutcome<IReadOnlyList<Song>>.Success([]));
        clock.Advance(TimeSpan.FromHours(6));
        await Runner().RunAsync(default);
        var songs = await SongsMeasured();
        Assert.Equal(ProviderScoreService.MinimumSongs, songs["missing-it/streaming"]);
        // A song can take more than one search, so the sources are compared with each other.
        Assert.Equal(asked["has-it"] * ProviderScoreService.MinimumSongs / ProviderCoverageRunner.SongsPerRun, asked["missing-it"]);
        // One that can't answer is short of a score too, but isn't asked the extra songs.
        Assert.False(songs.ContainsKey("broken/streaming"));
        Assert.Equal(asked["has-it"], asked["broken"]);
    }

    [Fact]
    public async Task ASourceThatCouldNotAnswerForSomeSongsIsAskedMoreUntilItHasAScoresWorth()
    {
        for (var index = 0; index < 40; index++) await Play($"Song {index}", index + 1);
        gateway.Setup(item => item.GetProviderOrder(ProviderCapabilityKind.Streaming)).Returns(["has-it"]);
        // Every fourth song gets no answer, so twenty songs asked leave the source short of twenty answered.
        gateway.Setup(item => item.SearchAutomaticProviderSongsAsync(It.IsAny<ProtocolExecutionContext>(), "has-it", It.IsAny<string>(), 15))
            .ReturnsAsync((ProtocolExecutionContext _, string _, string query, int _) =>
                int.Parse(System.Text.RegularExpressions.Regex.Match(query, @"Song (\d+)").Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture) % 4 == 0
                    ? ProviderOutcome<IReadOnlyList<Song>>.Failure(new(ProviderErrorKind.TransientFailure))
                    : ProviderOutcome<IReadOnlyList<Song>>.Success([]));
        await Runner().RunAsync(default);
        Assert.Equal(ProviderScoreService.MinimumSongs, (await SongsMeasured())["has-it/streaming"]);
    }

    [Fact]
    public async Task ARunForShortSourcesAsksOnlyThemAndNothingWhenEverySourceHasAScore()
    {
        for (var index = 0; index < 40; index++) await Play($"Song {index}", index + 1);
        gateway.Setup(item => item.GetProviderOrder(ProviderCapabilityKind.Streaming)).Returns(["has-it"]);
        await Runner().RunAsync(default);
        gateway.Invocations.Clear();
        await Runner().RunAsync(default, onlyShort: true);
        gateway.Verify(item => item.SearchAutomaticProviderSongsAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>()), Times.Never);

        gateway.Setup(item => item.GetProviderOrder(ProviderCapabilityKind.Streaming)).Returns(["has-it", "missing-it"]);
        await Runner().RunAsync(default, onlyShort: true);
        gateway.Verify(item => item.SearchAutomaticProviderSongsAsync(It.IsAny<ProtocolExecutionContext>(), "has-it", It.IsAny<string>(), It.IsAny<int>()), Times.Never);
        var songs = await SongsMeasured();
        Assert.Equal(ProviderScoreService.MinimumSongs, songs["missing-it/streaming"]);
        Assert.Equal(ProviderScoreService.MinimumSongs, songs["has-it/streaming"]);
    }

    [Fact]
    public async Task DoesNothingWithoutAnAdministratorOrAnyListening()
    {
        await Runner().RunAsync(default);
        Assert.Empty(await Recorded());
        gateway.Verify(item => item.SearchAutomaticProviderSongsAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int>()), Times.Never);
    }
}
