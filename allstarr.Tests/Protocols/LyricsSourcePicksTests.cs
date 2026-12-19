using allstarr.Core.Caching;
using allstarr.Core.Capabilities;
using allstarr.Core.Identity;
using allstarr.Core.Music;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using allstarr.Models.Lyrics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;

namespace allstarr.Tests;

public sealed class LyricsSourcePicksTests
{
    private const string WordFits = "[01:50]<01:50>Two <01:51>words";
    private const string LineFits = "[01:50]Words";
    private const string WordLate = "[00:10]<00:10>Two <00:11>words";
    private const string LineLate = "[00:10]Words";
    private static readonly Song Timed = new() { Duration = 120 };

    [Fact]
    public void NoLiftBelowTheMinimumNumberOfPicks()
    {
        var shares = LyricsPickShares.From(["lrclib", "lrclib:version-a", "genius"]);
        var score = Score(LineFits);
        var applied = shares.Apply(score, "lrclib");
        Assert.Equal(0, shares.Bonus("lrclib"));
        Assert.Equal(0, applied!.PickBonus);
        Assert.Equal(score.Score, applied.Ranked);
        Assert.DoesNotContain(LyricsPickShares.Reason, applied.Reasons);
    }

    [Fact]
    public void LiftIsSmallCappedAndFollowsTheShareOfPicks()
    {
        var only = LyricsPickShares.From(Enumerable.Repeat("lrclib", 50));
        Assert.Equal(LyricsPickShares.MaximumBonus, only.Bonus("lrclib"), 6);
        Assert.Equal(0.04, LyricsPickShares.MaximumBonus, 6);

        var mixed = LyricsPickShares.From([.. Enumerable.Repeat("lrclib:version-a", 3), .. Enumerable.Repeat("musixmatch", 3), "genius", "genius"]);
        Assert.Equal(0.04 * 3 / 8, mixed.Bonus("lrclib"), 4);
        Assert.Equal(0.04 * 3 / 8, mixed.Bonus("lrclib:another-version"), 4);
        Assert.Equal(0, mixed.Bonus("genius"));

        var score = Score(LineFits);
        var lifted = LyricsQuality.WithPickBonus(score, 1.0)!;
        Assert.Equal(LyricsPickShares.MaximumBonus, lifted.PickBonus, 6);
        Assert.Equal(score.Score, lifted.Score);
        Assert.Contains(LyricsPickShares.Reason, lifted.Reasons);
        Assert.Same(lifted, LyricsQuality.WithPickBonus(lifted, 0.04));
    }

    [Fact]
    public void LiftBreaksATieBetweenVersionsOfTheSameFormat()
    {
        var shares = LyricsPickShares.From(Enumerable.Repeat("musixmatch", 3));
        var picked = shares.Apply(Score(LineFits), "musixmatch:version-a")!;
        var longer = shares.Apply(Score("[00:30]First words\n" + LineFits), "lrclib")!;
        Assert.Equal(picked.Score, longer.Score);
        Assert.True(LyricsQuality.Better(longer, Score(LineFits)));
        Assert.True(LyricsQuality.Better(picked, longer));
        Assert.False(LyricsQuality.Better(longer, picked));
        Assert.Contains(LyricsPickShares.Reason, picked.Reasons);
    }

    [Theory]
    [InlineData(null, "Words", 120, LineLate, null)]
    [InlineData(LineFits, null, 120, WordFits, null)]
    [InlineData(null, "Words", 0, LineFits, null)]
    [InlineData(LineFits, null, 0, WordFits, null)]
    [InlineData(WordLate, null, 120, LineFits, null)]
    [InlineData(LineLate, null, 120, LineFits, null)]
    public void LiftNeverBeatsABetterFormatOrATimingMismatch(string? pickedSynced, string? pickedPlain, int duration,
        string? otherSynced, string? otherPlain)
    {
        var song = duration > 0 ? new Song { Duration = duration } : new Song();
        var shares = LyricsPickShares.From(Enumerable.Repeat("picked", 10));
        var picked = shares.Apply(Score(pickedSynced, pickedPlain, song), "picked")!;
        var other = shares.Apply(Score(otherSynced, otherPlain, song), "other")!;
        Assert.False(LyricsQuality.Better(picked, other));
        Assert.True(LyricsQuality.Better(other, picked));
        if (picked.Reasons.Contains("duration_mismatch")) Assert.Equal(0, picked.PickBonus);
    }

    [Fact]
    public void ASourceThatCouldOnlyTieIsStillAskedWhenItsLiftWouldWin()
    {
        var best = Score(LineFits);
        Assert.False(LyricsQuality.CanImprove("spotify", 1, best.Ranked, 0, Timed));
        Assert.True(LyricsQuality.CanImprove("spotify", 1, best.Ranked, 0, Timed, bonus: 0.04));
        Assert.False(LyricsQuality.CanImprove("genius", 1, best.Ranked, 0, Timed, bonus: 0.04));
    }

    [Fact]
    public async Task RevokedPicksDoNotCount()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        var factory = new Factory(database.Options);
        await SeedAsync(factory, ("lrclib", false), ("lrclib:version-a", false), ("lrclib", false),
            ("musixmatch", false), ("musixmatch", false), ("musixmatch", true), ("musixmatch", true), ("musixmatch", true));
        var shares = await new LyricsSourcePicks(factory, new RecentValues(TimeProvider.System), NullLogger<LyricsSourcePicks>.Instance)
            .GetAsync(default);
        Assert.Equal(0.04 * 3 / 5, shares.Bonus("lrclib"), 4);
        Assert.Equal(0, shares.Bonus("musixmatch"));
    }

    [Fact]
    public async Task AutomaticLyricsTurnToThePickedSourceOnATie()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        var factory = new Factory(database.Options);
        var context = Context();
        var song = new Song { CanonicalRecordingId = Guid.CreateVersion7(), Title = "Fixture", Artist = "Artist", Album = "Album", Duration = 120 };
        var sources = new ProtocolLyricsSources(Backend: _ => Task.FromResult<LyricsInfo?>(Line()));

        var unpicked = new ProtocolLyricsResolver(Providers(context).Object, NullLogger<ProtocolLyricsResolver>.Instance);
        Assert.Equal("backend", (await unpicked.FindAsync(context, song, "recording", sources))?.Source);

        await SeedAsync(factory, ("lyricsplus", false), ("lyricsplus", false), ("lyricsplus:version-a", false));
        var picks = new LyricsSourcePicks(factory, new RecentValues(TimeProvider.System), NullLogger<LyricsSourcePicks>.Instance);
        var picked = new ProtocolLyricsResolver(Providers(context).Object, NullLogger<ProtocolLyricsResolver>.Instance, sourcePicks: picks);
        Assert.Equal("lyricsplus", (await picked.FindAsync(context, song, "recording", sources))?.Source);
        var versions = ProtocolLyricsResolver.Assess(await picked.FindAllAsync(context, song, "recording", sources), song);
        Assert.Contains(LyricsPickShares.Reason, versions.Single(version => version.SourceId == "lyricsplus").Assessment!.Reasons);
        Assert.DoesNotContain(LyricsPickShares.Reason, versions.Single(version => version.SourceId == "backend").Assessment!.Reasons);
    }

    private static LyricsScore Score(string? synced, string? plain = null, Song? song = null) =>
        LyricsQuality.Evaluate(new LyricsInfo { SyncedLyrics = synced, PlainLyrics = plain }, song ?? Timed)!;

    private static LyricsInfo Line() => new()
    {
        SyncedLyrics = "[00:01.000]Service words",
        TimedLines = [new("Service words", TimeSpan.FromSeconds(1), TimeSpan.FromSeconds(119))]
    };

    private static Mock<IProtocolProviderGateway> Providers(ProtocolExecutionContext context)
    {
        var providers = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        providers.Setup(item => item.GetProviderOrder(ProviderCapabilityKind.Lyrics)).Returns(["backend", "lyricsplus"]);
        var lyrics = Line();
        providers.Setup(item => item.GetLyricsAsync(context, "lyricsplus", It.IsAny<string>(), ProviderLyricsFormat.LineTimed,
            "Fixture", It.IsAny<IReadOnlyList<string>>(), "Album", 120, null)).ReturnsAsync(new ProviderLyricsResult(
                ProviderLyricsAvailabilityState.Available, "lyricsplus", ProviderLyricsFormat.LineTimed, lyrics.SyncedLyrics,
                timedLines: lyrics.TimedLines));
        return providers;
    }

    private static ProtocolExecutionContext Context() => new(ProtocolKind.Jellyfin, "fixture", "listener",
        new AllstarrPrincipal(Guid.CreateVersion7(), "jellyfin", "fixture", "listener", "Listener", false),
        "lyrics-picks", DateTimeOffset.UtcNow.AddMinutes(1), default);

    // Each pick is a household choice for its own song; a revoked one has been cleared.
    private static async Task SeedAsync(Factory factory, params (string SourceId, bool Revoked)[] picks)
    {
        await using var db = await factory.CreateDbContextAsync();
        var owner = Guid.CreateVersion7();
        var now = DateTimeOffset.UtcNow;
        db.Users.Add(new() { Id = owner, BackendType = "jellyfin", BackendInstanceId = "fixture", BackendPrincipalId = "picker-" + owner, Enabled = true });
        foreach (var (sourceId, revoked) in picks)
        {
            var recording = Guid.CreateVersion7();
            db.CanonicalRecordings.Add(new() { Id = recording, CreatedByUserId = owner, Title = "Song" });
            db.RecordingLyricsChoices.Add(new()
            {
                Id = Guid.CreateVersion7(),
                CanonicalRecordingId = recording,
                SourceId = sourceId,
                Revision = 1,
                CreatedAt = now,
                UpdatedAt = now,
                RevokedAt = revoked ? now : null
            });
        }
        await db.SaveChangesAsync();
    }

    private sealed class Factory(DbContextOptions<AllstarrDbContext> options) : IDbContextFactory<AllstarrDbContext>
    {
        public AllstarrDbContext CreateDbContext() => new(options);
        public Task<AllstarrDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(new AllstarrDbContext(options));
    }
}
