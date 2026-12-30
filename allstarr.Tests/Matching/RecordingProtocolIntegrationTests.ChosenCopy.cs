using allstarr.Providers.Contracts;
using allstarr.Core.Downloads;
using allstarr.Core.Matching;
using allstarr.Core.Playback;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using allstarr.Models.Settings;
using allstarr.Services.Local;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;

namespace allstarr.Tests;

public sealed partial class TrackIdentityServiceTests
{
    // The other source would play "found" by itself; the listener picked another of its songs.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ChosenCopy_PlaysInPlaceOfTheSongUntilTheChoiceIsTakenBack(bool household)
    {
        var (gateway, context) = await ServiceAwayAsync(new() { AudioSource = true }, ListedSong, "tidal");
        var choice = await ChooseCopyAsync("qobuz", "chosen", household ? null : _userA);

        Assert.Equal("chosen", await PlayedCopyAsync());
        await using (var db = await _factory.CreateDbContextAsync())
            await db.ManualTrackOverrides.Where(item => item.Id == choice).ExecuteUpdateAsync(set => set.SetProperty(item => item.RevokedAt, _clock.UtcNow));
        Assert.Equal("found", await PlayedCopyAsync());

        async Task<string?> PlayedCopyAsync()
        {
            var opened = await gateway.OpenStreamAsync(context(), "tidal", "shown", ProviderAudioQuality.Any, null);
            opened!.Response.Dispose();
            return opened.ServingExternalId;
        }
    }

    // One source can't deliver it, and the other is no longer installed.
    [Theory]
    [InlineData("deezer")]
    [InlineData("removed-source")]
    public async Task ChosenCopy_ThatCannotPlayLeavesTheSongPlayable(string source)
    {
        var (gateway, context) = await ServiceAwayAsync(new() { AudioSource = true, FirstFoundFails = true, OwnAudioPlays = true }, ListedSong, "tidal");
        await ChooseCopyAsync(source, "chosen", _userA);

        var opened = await gateway.OpenStreamAsync(context(), "tidal", "shown", ProviderAudioQuality.Any, null);

        Assert.Equal("shown", opened!.ServingExternalId);
        opened.Response.Dispose();
    }

    // Its source takes the request and never answers, twice. The song's own source still gets its turn inside the request.
    [Fact]
    public async Task ChosenCopy_AtASourceThatHangsLeavesTheSongPlayable()
    {
        var (gateway, context) = await ServiceAwayAsync(new() { AudioSource = true, OwnAudioPlays = true, ChosenHangs = true, Deadline = TimeSpan.FromSeconds(8) },
            ListedSong, "tidal");
        await ChooseCopyAsync("qobuz", "chosen", _userA);
        using var timing = new PlaybackStartTimings(TimeProvider.System);
        timing.Enter(); timing.Enable();

        var opened = await gateway.OpenStreamAsync(context(), "tidal", "shown", ProviderAudioQuality.Any, null).WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal("shown", opened!.ServingExternalId);
        Assert.Equal([("qobuz", PlaybackAttemptOutcome.TimedOut)], timing.Attempts.Select(attempt => (attempt.Provider, attempt.Outcome)));
        Assert.Equal(4, (await opened.Response.Content.ReadAsByteArrayAsync()).Length);
        opened.Response.Dispose();
    }

    // Another copy is heard meanwhile, and the picked one goes on loading.
    [Fact]
    public async Task ChosenCopy_ThatStartsTooLateIsThereForTheNextPlay()
    {
        var root = Directory.CreateTempSubdirectory("allstarr-chosen-copy").FullName;
        var saved = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var local = new Mock<ILocalLibraryService>();
        local.Setup(item => item.GetLocalPathForExternalSongAsync(It.IsAny<DownloadedSongMappingScope>(), "qobuz", "chosen"))
            .ReturnsAsync(() => saved.Task.IsCompletedSuccessfully ? saved.Task.Result : null);
        local.Setup(item => item.RegisterDownloadedSongAsync(It.IsAny<DownloadedSongMappingScope>(), It.IsAny<Song>(), It.IsAny<string>()))
            .Callback<DownloadedSongMappingScope, Song, string>((_, song, path) => { if (song.ExternalId == "chosen") saved.TrySetResult(path); })
            .Returns(Task.CompletedTask);
        try
        {
            await using var cache = new ManagedTrackCacheService(new ConfigurationBuilder().AddInMemoryCollection([new("Library:DownloadPath", root)]).Build(),
                Options.Create(new SubsonicSettings()), local.Object, NullLogger<ManagedTrackCacheService>.Instance, audioVerifier: FixtureAudioVerifier.Instance);
            var state = new ServiceAwayState { AudioSource = true, OwnAudioPlays = true, ChosenHangs = true };
            var (gateway, context) = await ServiceAwayAsync(state, ListedSong, "tidal", cache: cache);
            await ChooseCopyAsync("qobuz", "chosen", _userA);

            var first = await gateway.OpenStreamAsync(context(), "tidal", "shown", ProviderAudioQuality.Any, null);
            Assert.Equal("shown", first!.ServingExternalId);
            first.Response.Dispose();
            state.ChosenArrives.SetResult();
            await saved.Task.WaitAsync(TimeSpan.FromSeconds(20));
            var next = await gateway.OpenStreamAsync(context(), "tidal", "shown", ProviderAudioQuality.Any, null);

            Assert.Equal(("chosen", true), (next!.ServingExternalId, next.IsCached));
            next.Response.Dispose();
        }
        finally { Directory.Delete(root, true); }
    }

    // Every service's copy is the same recording here, and the song's own source, which can play it, comes first.
    [Theory]
    [InlineData("qobuz", "chosen")]
    [InlineData("deezer", "shown")]
    public async Task ChosenCopy_OfTheSameRecordingPlaysFromTheServiceThatWasPicked(string source, string plays)
    {
        var (gateway, context) = await ServiceAwayAsync(new() { AudioSource = true, FirstFoundFails = true, OwnAudioPlays = true }, ListedSong, "tidal");
        await LinkCopiesAsync(("tidal", "shown"), ("qobuz", "chosen"), ("deezer", "chosen"));
        Assert.Equal("shown", await PlayedCopyAsync());
        await ChooseCopyAsync(source, "chosen", _userA);

        using var timing = new PlaybackStartTimings(TimeProvider.System);
        timing.Enter(); timing.Enable();
        Assert.Equal(plays, await PlayedCopyAsync());
        // An app can say that the copy the listener picked didn't play.
        Assert.Equal(plays == "chosen" ? [] : [source], timing.Attempts.Select(attempt => attempt.Provider));

        async Task<string?> PlayedCopyAsync()
        {
            var opened = await gateway.OpenStreamAsync(context(), "tidal", "shown", ProviderAudioQuality.Any, null);
            opened!.Response.Dispose();
            return opened.ServingExternalId;
        }
    }

    // The song asked for is the wrong one, so another service with the right one comes before it.
    [Fact]
    public async Task ChosenCopy_OfAnotherSongPlaysFromAnotherServiceWhenItsOwnCannot()
    {
        var (gateway, context) = await ServiceAwayAsync(new() { AudioSource = true, FirstFoundFails = true, OwnAudioPlays = true }, ListedSong, "tidal");
        await LinkCopiesAsync(("deezer", "chosen"), ("qobuz", "right"));
        await ChooseCopyAsync("deezer", "chosen", _userA);

        var opened = await gateway.OpenStreamAsync(context(), "tidal", "shown", ProviderAudioQuality.Any, null);

        Assert.Equal("right", opened!.ServingExternalId);
        opened.Response.Dispose();
    }

    // Spotify's songs have no audio of their own, so picking one means its recording, from any service that has it.
    [Fact]
    public async Task ChosenCopy_OfAServiceThatOnlyListsSongsPlaysAsItsRecording()
    {
        var (gateway, context) = await ServiceAwayAsync(new(), ListedSong, "spotify");
        await LinkCopiesAsync(("spotify", "shown"), ("qobuz", "found"));
        await ChooseCopyAsync("spotify", "shown", _userA, asked: ("qobuz", "other"));

        var opened = await gateway.OpenStreamAsync(context(), "qobuz", "other", ProviderAudioQuality.Any, null);

        Assert.Equal("found", opened!.ServingExternalId);
        opened.Response.Dispose();
    }

    // Another copy is another file: an app that has the first half of one can't go on with the second half of the other.
    [Fact]
    public async Task ChosenCopy_PickedWhileTheSongPlaysWaitsForItsNextStart()
    {
        var activity = new PlaybackDeliveryActivityStore();
        var (gateway, context) = await ServiceAwayAsync(new() { AudioSource = true, OwnAudioPlays = true }, ListedSong, "tidal", activity: activity);
        await LinkCopiesAsync(("tidal", "shown"), ("qobuz", "chosen"));
        Assert.Equal("shown", await PlayedCopyAsync(null));
        await ChooseCopyAsync("qobuz", "chosen", _userA);

        Assert.Equal("shown", await PlayedCopyAsync("bytes=2-"));
        Assert.Equal("chosen", await PlayedCopyAsync(null));
        Assert.Equal("chosen", await PlayedCopyAsync("bytes=2-"));

        async Task<string?> PlayedCopyAsync(string? range)
        {
            var opened = await gateway.OpenStreamAsync(context(), "tidal", "shown", ProviderAudioQuality.Any, range);
            opened!.Response.Dispose();
            return opened.ServingExternalId;
        }
    }

    [Fact]
    public async Task ChosenCopy_OfAnotherListenerChangesNothing()
    {
        var (gateway, context) = await ServiceAwayAsync(new() { AudioSource = true }, ListedSong, "tidal");
        await ChooseCopyAsync("qobuz", "chosen", _userB);

        var opened = await gateway.OpenStreamAsync(context(), "tidal", "shown", ProviderAudioQuality.Any, null);

        Assert.Equal("found", opened!.ServingExternalId);
        opened.Response.Dispose();
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task NameSong_RemembersASongThatWasOnlyListedWhenItsSourceSaysWhatItIs(bool sourceDown, bool named)
    {
        var (gateway, context) = await ServiceAwayAsync(new() { PagesFail = sourceDown }, null, "spotify");

        Assert.Equal(named, await gateway.NameSongAsync(context(), "ext-spotify-song-shown"));

        await using var db = await _factory.CreateDbContextAsync();
        Assert.Equal(named, await db.ExternalMetadataSnapshots.AnyAsync(item => item.OwnerUserId == _userA && item.ProviderId == "spotify" &&
            item.ResourceKind == "track" && item.ExternalIdHash == CanonicalCatalogKeys.Hash("shown")));
    }

    [Fact]
    public async Task NameSong_NeedsAnAccountOfTheListener()
    {
        var state = new ServiceAwayState();
        var (gateway, context) = await ServiceAwayAsync(state, null, "spotify", listener: _userB);

        Assert.False(await gateway.NameSongAsync(context(), "ext-spotify-song-shown"));
        Assert.Equal(0, state.PageReads);
    }

    private async Task LinkCopiesAsync(params (string Provider, string Id)[] copies)
    {
        var recording = await _service.CreateRecordingAsync(Actor(_userA), "same-recording");
        await using var db = await _factory.CreateDbContextAsync();
        foreach (var (provider, id) in copies)
            db.ProviderTrackIdentities.Add(new()
            {
                Id = Guid.CreateVersion7(),
                CanonicalRecordingId = recording.Recording.Id,
                ProviderId = provider,
                ResourceKind = ProviderResourceKind.Track,
                CatalogNamespace = "default",
                Scope = ProviderIdentityScope.Catalog,
                ExternalId = id,
                ExternalIdHash = CanonicalCatalogKeys.Hash(id),
                Verification = ProviderIdentityVerification.Verified,
                VerificationMethod = "fixture",
                DecisionVersion = 1,
                VerifiedAt = _clock.UtcNow,
                CreatedAt = _clock.UtcNow,
                UpdatedAt = _clock.UtcNow
            });
        await db.SaveChangesAsync();
    }

    private async Task<Guid> ChooseCopyAsync(string provider, string id, Guid? owner, (string Provider, string Id)? asked = null)
    {
        await using var db = await _factory.CreateDbContextAsync();
        var snapshot = await db.ExternalMetadataSnapshots.FirstAsync(item => item.ExternalIdHash == CanonicalCatalogKeys.Hash("shown"));
        var choice = new ManualTrackOverrideRecord
        {
            Id = Guid.CreateVersion7(),
            OwnerUserId = owner,
            ExternalSnapshotId = snapshot.Id,
            SourceProviderId = asked?.Provider ?? snapshot.ProviderId,
            SourceExternalIdHash = asked is { } song ? CanonicalCatalogKeys.Hash(song.Id) : snapshot.ExternalIdHash,
            TargetProviderId = provider,
            TargetExternalId = id,
            Decision = ManualOverrideDecision.Pin,
            Reason = "Selected",
            DecisionVersion = 1,
            Revision = 1,
            CreatedAt = _clock.UtcNow
        };
        db.ManualTrackOverrides.Add(choice);
        await db.SaveChangesAsync();
        return choice.Id;
    }
}
