using allstarr.Core.Capabilities;
using allstarr.Core.Matching;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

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

    // Its source takes the request and never answers. The song's own source still gets its turn, well inside the request.
    [Fact]
    public async Task ChosenCopy_AtASourceThatHangsLeavesTheSongPlayable()
    {
        var (gateway, context) = await ServiceAwayAsync(new() { AudioSource = true, OwnAudioPlays = true, ChosenHangs = true }, ListedSong, "tidal");
        await ChooseCopyAsync("qobuz", "chosen", _userA);

        var opened = await gateway.OpenStreamAsync(context(), "tidal", "shown", ProviderAudioQuality.Any, null).WaitAsync(TimeSpan.FromSeconds(20));

        Assert.Equal("shown", opened!.ServingExternalId);
        Assert.Equal(4, (await opened.Response.Content.ReadAsByteArrayAsync()).Length);
        opened.Response.Dispose();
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

    private async Task<Guid> ChooseCopyAsync(string provider, string id, Guid? owner)
    {
        await using var db = await _factory.CreateDbContextAsync();
        var snapshot = await db.ExternalMetadataSnapshots.FirstAsync(item => item.ExternalIdHash == CanonicalCatalogKeys.Hash("shown"));
        var choice = new ManualTrackOverrideRecord
        {
            Id = Guid.CreateVersion7(),
            OwnerUserId = owner,
            ExternalSnapshotId = snapshot.Id,
            SourceProviderId = snapshot.ProviderId,
            SourceExternalIdHash = snapshot.ExternalIdHash,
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
