using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Tests;

public sealed partial class LibraryIndexServiceTests
{
    [Fact]
    public async Task KeepListed_CountsTheSongsOfTheLastListingAsSeenAndLeavesTheOthers()
    {
        var context = Context(_userA, "principal-a");
        await _service.UpsertAsync(context, Input() with { BackendItemId = "unseen", FilePath = "/media/music/unseen.flac", Title = "unseen", Isrc = null });
        _clock.UtcNow = _clock.UtcNow.AddMinutes(30);
        var listedAt = _clock.UtcNow;
        await _service.UpsertAsync(context, Input() with { BackendItemId = "listed", FilePath = "/media/music/listed.flac", Title = "listed", Isrc = null });
        await _service.UpsertAsync(context, Input() with { BackendItemId = "gone", FilePath = "/media/music/gone.flac", Title = "gone", Isrc = null });
        await using (var db = await _factory.CreateDbContextAsync())
            await db.LibraryTracks.Where(track => track.BackendItemId == "gone")
                .ExecuteUpdateAsync(update => update.SetProperty(track => track.IndexedAt, LibraryTrackRecord.Gone));

        _clock.UtcNow = _clock.UtcNow.AddMinutes(15);
        await _service.KeepListedAsync(context, "music", listedAt);

        await using var after = await _factory.CreateDbContextAsync();
        var seen = await after.LibraryTracks.ToDictionaryAsync(track => track.BackendItemId, track => track.IndexedAt);
        Assert.Equal(_clock.UtcNow, seen["listed"]);
        Assert.Equal(listedAt.AddMinutes(-30), seen["unseen"]);
        Assert.Equal(LibraryTrackRecord.Gone, seen["gone"]);
    }
}
