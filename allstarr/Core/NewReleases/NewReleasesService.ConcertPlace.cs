using allstarr.Core.Concerts;

namespace allstarr.Core.Releases;

public sealed partial class NewReleasesService
{
    private const string ConcertPlaceKind = "concert-place";

    /// <summary>Where "near" is for this listener's concerts when they chose their own place; null uses the household's.</summary>
    public async Task<ConcertPlace?> ConcertPlaceAsync(Guid owner, CancellationToken token = default)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var user = await UserAsync(db, owner, token);
        return Read<SavedConcertPlace>(await LatestAsync(db, ConcertPlaceKind, Scope(user), token))?.Place;
    }

    public async Task SetConcertPlaceAsync(Guid owner, ConcertPlace? place, CancellationToken token = default)
    {
        await Gate.WaitAsync(token);
        try
        {
            await using var db = await factory.CreateDbContextAsync(token);
            var user = await UserAsync(db, owner, token);
            await SaveAsync(db, user, ConcertPlaceKind, Scope(user), new SavedConcertPlace(place), token);
            await db.SaveChangesAsync(token);
        }
        finally { Gate.Release(); }
    }

    private sealed record SavedConcertPlace(ConcertPlace? Place);
}
