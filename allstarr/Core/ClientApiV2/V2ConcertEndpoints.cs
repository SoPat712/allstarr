using allstarr.Core.ClientApi;
using allstarr.Core.Concerts;
using allstarr.Core.Protocols;

namespace allstarr.Core.ClientApiV2;

/// <summary>Concerts of followed artists and of one artist, for the client API.</summary>
public sealed class V2ConcertEndpoints(ConcertService concerts, ReleaseReader releases, V2ArtistEndpoints artists, TimeProvider clock)
{
    public Task<V2Result> FollowedAsync(ProtocolExecutionContext execution, int? lookups) => ExecuteAsync(async () =>
    {
        if (lookups is < 0 or > ConcertService.MaximumLookups) return new(400, null);
        return new(200, V2Concerts.From(await concerts.FollowedAsync(Owner(execution), lookups ?? ConcertService.MaximumLookups,
            execution.CancellationToken), clock.GetUtcNow()));
    });

    public Task<V2Result> ArtistAsync(HttpContext http, ProtocolExecutionContext execution, string id) => ExecuteAsync(async () =>
    {
        if (!V2Ids.TryDecode(id, V2IdKind.Artist, out var decoded)) return new(404, null);
        // A followed artist is known by name already; any other artist is read the way its own page reads it.
        var name = (await releases.FindFollowAsync(execution, decoded.Source!))?.DisplayName;
        if (name == null)
        {
            var read = await artists.GetAsync(http, execution, id, null);
            if (read.Body is not V2ArtistResponse artist) return read.Status is >= 200 and < 400 ? new V2Result(404, null) : new V2Result(read.Status, read.Body);
            name = artist.Artist.Name;
        }
        return new(200, V2Concerts.From(await concerts.ArtistAsync(Owner(execution), name, execution.CancellationToken), clock.GetUtcNow()));
    });

    public Task<V2Result> PlaceAsync(ProtocolExecutionContext execution) => ExecuteAsync(async () =>
        new(200, V2Concerts.From(await concerts.PlacesAsync(Owner(execution), execution.CancellationToken))));

    /// <summary>Saves the listener's own place, or with null goes back to the household's.</summary>
    public Task<V2Result> SetPlaceAsync(ProtocolExecutionContext execution, V2SetConcertPlace? request) => ExecuteAsync(async () =>
        new(200, V2Concerts.From(await concerts.SetPlaceAsync(Owner(execution), request == null ? null
            : ConcertPlace.Create(request.CountryCode, request.City, request.Latitude, request.Longitude, request.RadiusKm), execution.CancellationToken))));

    private static Guid Owner(ProtocolExecutionContext execution) => execution.RequireActor().EffectiveUserId!.Value;

    private static async Task<V2Result> ExecuteAsync(Func<Task<V2Result>> action)
    {
        try { return await action(); }
        catch (UnauthorizedAccessException) { return new(404, null); }
        catch (ArgumentException error) { return new(400, new ClientApiError(ClientApiError.ForStatus(400).Code, error.Message)); }
    }
}
