using allstarr.Core.Enrichment;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace allstarr.Tests;

// The tags come from the add's song on Deezer. The first copy comes from Qobuz, the next from Deezer itself. The test
// audio is one second long.
public sealed partial class LibraryPromotionTests
{
    [Fact]
    public async Task ACopyFromTheSongsOwnServiceIsAddedWithoutAskingTheService()
    {
        var add = await AddFromAnotherServiceAsync(new Song { Title = "Song", Duration = 15 }, null, firstFromQobuz: false);

        Assert.Equal("Placed", add.Run.Outcome);
        Assert.Equal("deezer", add.Run.Tracks[0].Provider);
        add.Gateway.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ACopyFromAnotherServiceWithTheSameFactsIsAdded()
    {
        var add = await AddFromAnotherServiceAsync(
            new Song { Title = "Song", Duration = 1, Isrc = "USRC17607839", ExplicitContentLyrics = 1 },
            new Song { Title = "Song", Duration = 1, Isrc = "US-RC1-76-07839", ExplicitContentLyrics = 1 });

        Assert.Equal("Placed", add.Run.Outcome);
        Assert.Equal("qobuz", add.Run.Tracks[0].Provider);
        Assert.Empty(add.Run.Tracks[0].SourceAttempts);
        add.Gateway.Verify(item => item.GetExactSongAsync(It.IsAny<ProtocolExecutionContext>(), "qobuz", "q1"), Times.Once);
    }

    [Theory]
    [InlineData(1, "explicit")]
    [InlineData(3, "clean")]
    [InlineData(0, null)]
    [InlineData(2, null)]
    [InlineData(null, null)]
    public async Task AnAddedSongIsMarkedAsItsServiceStatesIt(int? rating, string? advisory)
    {
        var add = await AddFromAnotherServiceAsync(new Song { Title = "Song", Duration = 1, ExplicitContentLyrics = rating }, null, firstFromQobuz: false);

        Assert.Equal("Placed", add.Run.Outcome);
        Assert.Equal(advisory, TagLibManagedTagFileMutator.ReadAdvisory(add.Run.Tracks[0].DestinationPath!));
    }

    [Theory]
    [InlineData(15, null, null, "Song", null, null, "Song", "length differs by 14 seconds")]
    [InlineData(1, null, 1, "Song", null, 0, "Song (Clean)", "it is clean and the song is explicit")]
    [InlineData(1, null, null, "Song", null, null, "Song (Live)", "its title says \"live\"")]
    public async Task AnotherVersionFromAnotherServiceIsPassedOverForTheNextSource(int length, string? isrc, int? rating, string title,
        string? copyIsrc, int? copyRating, string copyTitle, string why)
    {
        var add = await AddFromAnotherServiceAsync(new Song { Title = title, Duration = length, Isrc = isrc, ExplicitContentLyrics = rating },
            new Song { Title = copyTitle, Duration = 1, Isrc = copyIsrc, ExplicitContentLyrics = copyRating });

        var track = Assert.Single(add.Run.Tracks);
        Assert.Equal("Placed", add.Run.Outcome);
        Assert.Equal("deezer", track.Provider);
        var attempt = Assert.Single(track.SourceAttempts);
        Assert.Equal("qobuz", attempt.Provider);
        Assert.Equal(PromotionAudioFit.DifferentVersion, attempt.Outcome);
        Assert.Equal($"Qobuz's copy is a different version ({why}).", attempt.Reason);
        Assert.Equal($"Qobuz's copy is a different version ({why}). Trying the next source.", add.FirstStep.Reason);
        // A length that already tells costs no lookup.
        add.Gateway.Verify(item => item.GetExactSongAsync(It.IsAny<ProtocolExecutionContext>(), "qobuz", "q1"),
            length == 1 ? Times.Once() : Times.Never());
    }

    [Fact]
    public async Task ACopyUnderAnotherIsrcWithARemasterNoteIsAddedWhenNothingElseDiffers()
    {
        var add = await AddFromAnotherServiceAsync(new Song { Title = "Song", Duration = 1, Isrc = "USRC17607839" },
            new Song { Title = "Song (2011 Remaster)", Duration = 1, Isrc = "USRC11100001" });

        Assert.Equal("Placed", add.Run.Outcome);
        Assert.Equal("qobuz", add.Run.Tracks[0].Provider);
        Assert.Empty(add.Run.Tracks[0].SourceAttempts);
    }

    [Fact]
    public async Task ACopyOnAnotherEditionAtAnotherTrackNumberIsAdded()
    {
        var add = await AddFromAnotherServiceAsync(
            new Song { Title = "Song", Album = "Album", Track = 1, TotalTracks = 10, Year = 2019, Duration = 1 },
            new Song { Title = "Song", Album = "Album (Deluxe Edition)", Track = 7, TotalTracks = 20, Year = 2021, Duration = 1 });

        Assert.Equal("Placed", add.Run.Outcome);
        Assert.Equal("qobuz", add.Run.Tracks[0].Provider);
    }

    [Fact]
    public async Task ACopyWhoseServiceCannotBeAskedIsAddedWhenItsLengthFits()
    {
        var add = await AddFromAnotherServiceAsync(new Song { Title = "Song", Duration = 3 }, null,
            lookup: setup => setup.ThrowsAsync(new HttpRequestException("unavailable")));

        Assert.Equal("Placed", add.Run.Outcome);
        Assert.Equal("qobuz", add.Run.Tracks[0].Provider);
    }

    [Fact]
    public async Task AnAddWhoseEveryCopyIsAnotherVersionIsHeldWithThatReason()
    {
        var add = await AddFromAnotherServiceAsync(new Song { Title = "Song", Duration = 1, Isrc = "USRC17607839" },
            new Song { Title = "Song (Live)", Duration = 1, Isrc = "USRC11100001" }, otherSourceLeft: false);

        var track = Assert.Single(add.Run.Tracks);
        Assert.Equal("Needs review", add.Run.Outcome);
        Assert.Equal("Needs review", track.Outcome);
        Assert.Null(track.ManagedFileId);
        var step = Assert.Single(track.Steps);
        Assert.Equal("Acquire", step.Name);
        Assert.Equal("Needs review", step.Outcome);
        Assert.StartsWith("The available copies were a different version of this song (Qobuz)", step.Reason);
        await using var db = factory.CreateDbContext();
        Assert.Empty(await db.ManagedFiles.ToArrayAsync());
    }

    // A kept copy is offered with the service and song it was downloaded from, so it is checked like a fresh copy.
    [Fact]
    public async Task AKeptCopyFromTheSongsOwnServiceIsAddedWithoutAskingTheService()
    {
        var add = await AddFromAnotherServiceAsync(new Song { Title = "Song", Duration = 15 }, null, firstFromQobuz: false, kept: true);

        Assert.Equal("Placed", add.Run.Outcome);
        Assert.Equal("deezer", add.Run.Tracks[0].Provider);
        Assert.Empty(add.Run.Tracks[0].SourceAttempts);
        add.Gateway.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task AKeptCopyFromAnotherServiceThatIsALiveVersionIsPassedOverForTheNextSource()
    {
        var add = await AddFromAnotherServiceAsync(new Song { Title = "Song", Duration = 1 },
            new Song { Title = "Song (Live)", Duration = 1 }, kept: true);

        var track = Assert.Single(add.Run.Tracks);
        Assert.Equal("Placed", add.Run.Outcome);
        Assert.Equal("deezer", track.Provider);
        var attempt = Assert.Single(track.SourceAttempts);
        Assert.Equal("qobuz", attempt.Provider);
        Assert.Equal(PromotionAudioFit.DifferentVersion, attempt.Outcome);
        Assert.Equal("Qobuz's copy is a different version (its title says \"live\").", attempt.Reason);
        add.Gateway.Verify(item => item.GetExactSongAsync(It.IsAny<ProtocolExecutionContext>(), "qobuz", "q1"), Times.Once);
    }

    [Fact]
    public async Task AKeptCopyFromAnotherServiceThatFitsIsAdded()
    {
        var add = await AddFromAnotherServiceAsync(new Song { Title = "Song", Duration = 1, ExplicitContentLyrics = 1 },
            new Song { Title = "Song", Duration = 1, ExplicitContentLyrics = 1 }, kept: true);

        Assert.Equal("Placed", add.Run.Outcome);
        Assert.Equal("qobuz", add.Run.Tracks[0].Provider);
        Assert.Empty(add.Run.Tracks[0].SourceAttempts);
        add.Gateway.Verify(item => item.GetExactSongAsync(It.IsAny<ProtocolExecutionContext>(), "qobuz", "q1"), Times.Once);
    }

    private sealed record FitAdd(PromotionRunRecord Run, PromotionTrackStep FirstStep, Mock<IProtocolProviderGateway> Gateway);

    private async Task<FitAdd> AddFromAnotherServiceAsync(Song song, Song? copy, bool firstFromQobuz = true, bool otherSourceLeft = true,
        Action<Moq.Language.Flow.ISetup<IProtocolProviderGateway, Task<Song?>>>? lookup = null, bool kept = false)
    {
        await SaveBatchProfileAsync();
        song.CanonicalRecordingId = recordingId;
        song.ExternalProvider = "deezer";
        song.ExternalId = "track";
        var catalog = new Mock<IPromotionCatalog>();
        catalog.Setup(item => item.ResolveAsync(It.IsAny<ProtocolExecutionContext>(), recordingId, "song", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { song });
        var deezer = await WaveSourceAsync();
        var qobuz = deezer with { Id = Guid.NewGuid(), ProviderId = "qobuz", SourceExternalTrackId = "q1" };
        // The first source is then the listener's kept copy, as the kept files offer it for the add.
        var firstSource = kept ? (firstFromQobuz ? qobuz : deezer) with { ManagedFileId = Guid.NewGuid() } : firstFromQobuz ? qobuz : deezer;
        var acquisition = new Mock<IPromotionAcquisition>();
        acquisition.Setup(item => item.AcquireAsync(owner, It.IsAny<Guid>(), It.IsAny<PromotionTrack>(), It.IsAny<PromotionProfile>(), It.IsAny<CancellationToken>()))
            .Returns<Guid, Guid, PromotionTrack, PromotionProfile, CancellationToken>((_, _, track, _, _) => Task.FromResult(
                track.SourceAttempt == 0 && (firstFromQobuz || kept) ? new PromotionAcquisitionResult(firstSource, false, "Verified source.") :
                otherSourceLeft ? new PromotionAcquisitionResult(deezer, false, "Verified source.") :
                new PromotionAcquisitionResult(null, false, "No authorized download identity remains for this recording.")));
        var gateway = new Mock<IProtocolProviderGateway>();
        var answer = gateway.Setup(item => item.GetExactSongAsync(It.IsAny<ProtocolExecutionContext>(), "qobuz", "q1"));
        if (lookup != null) lookup(answer);
        else answer.ReturnsAsync(copy == null ? (Song?)null : Copy(copy));
        var batch = BatchService(catalog.Object, acquisition.Object, gateway: gateway.Object);
        var run = await batch.StartAsync(Context, Request() with { Unit = "song", ArtifactId = Guid.Empty });
        await ExecuteBatchAsync(batch);
        var first = (await batch.GetAsync(Context, run.Id)).Tracks[0].Steps.FirstOrDefault(step => step.Name == "Acquire") ?? new("Acquire", "", "");
        if ((await batch.GetAsync(Context, run.Id)).Outcome == "Running") await ExecuteDueAsync(batch);
        return new(await batch.GetAsync(Context, run.Id), first, gateway);
    }

    private static Song Copy(Song copy)
    {
        copy.ExternalProvider = "qobuz";
        copy.ExternalId = "q1";
        return copy;
    }
}
