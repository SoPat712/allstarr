using System.Security.Cryptography;
using System.Text;
using allstarr.Core.Caching;
using allstarr.Core.Releases;
using allstarr.Services.Common;

namespace allstarr.Core.Concerts;

/// <summary>Whether concerts can be looked up now: ready, notSetUp, paused, keyRejected or unavailable.</summary>
public sealed record ConcertAvailability(string Status, DateTimeOffset? ResumesAt = null)
{
    public const string Ready = "ready", NotSetUp = "notSetUp", Paused = "paused", KeyRejected = "keyRejected", Unavailable = "unavailable";
}

public static class ConcertArtistState
{
    /// <summary>Looked up and found, not listed by Ticketmaster under exactly this name, or not looked up yet.</summary>
    public const string Ready = "ready", NotFound = "notFound", Pending = "pending";
}

public sealed record ConcertPlaces(ConcertPlace? Household, ConcertPlace? Personal)
{
    public ConcertPlace? Effective => Personal ?? Household;
}

public sealed record ArtistConcerts(ConcertAvailability Availability, string Name, string State, string? Url, ConcertPlaces Places,
    IReadOnlyList<Concert> Nearby, IReadOnlyList<Concert> Other, bool MoreDates, DateTimeOffset? CheckedAt);

public sealed record FollowedArtistConcerts(FollowedReleaseArtist Artist, string? Url, IReadOnlyList<Concert> Nearby, int OtherCount, DateTimeOffset CheckedAt);

public sealed record FollowedConcerts(ConcertAvailability Availability, ConcertPlaces Places, IReadOnlyList<FollowedArtistConcerts> Artists,
    int Followed, int Pending, int NotFound);

/// <summary>
/// Upcoming concerts of artists, from Ticketmaster. Answers are kept for hours and Ticketmaster is asked only while a
/// person waits for a page: one artist's page, or the followed artists' list, which looks up a few artists per request
/// and says how many are left. Nothing here runs on a timer.
/// </summary>
public sealed class ConcertService(ConcertSettings settings, TicketmasterClient ticketmaster, NewReleasesService releases,
    IApplicationCache cache, TimeProvider clock)
{
    /// <summary>The most artists one request for the followed list may look up.</summary>
    public const int MaximumLookups = 10;
    internal const string CachePrefix = "concerts:v1:";
    internal static readonly TimeSpan EventsFreshFor = TimeSpan.FromHours(12);
    internal static readonly TimeSpan AttractionFreshFor = TimeSpan.FromDays(7);
    internal static readonly TimeSpan NotFoundFreshFor = TimeSpan.FromDays(1);
    private readonly SemaphoreSlim _lookups = new(1, 1);

    public async Task<ConcertAvailability> AvailabilityAsync(CancellationToken token) =>
        await settings.KeyAsync(token) is { } key ? Availability(key) : new(ConcertAvailability.NotSetUp);

    public async Task<ConcertPlaces> PlacesAsync(Guid owner, CancellationToken token) =>
        new(await settings.PlaceAsync(token), await releases.ConcertPlaceAsync(owner, token));

    /// <summary>Saves this listener's own place, or with null goes back to the household's.</summary>
    public async Task<ConcertPlaces> SetPlaceAsync(Guid owner, ConcertPlace? place, CancellationToken token)
    {
        await releases.SetConcertPlaceAsync(owner, place, token);
        return await PlacesAsync(owner, token);
    }

    /// <summary>One artist's upcoming dates: those near the listener's place, and the rest.</summary>
    public async Task<ArtistConcerts> ArtistAsync(Guid owner, string name, CancellationToken token)
    {
        name = name.Trim();
        if (name.Length is 0 or > 200 || name.Any(char.IsControl)) throw new ArgumentException("An artist name is required.");
        var places = await PlacesAsync(owner, token);
        if (await settings.KeyAsync(token) is not { } key)
            return new(new(ConcertAvailability.NotSetUp), name, ConcertArtistState.Pending, null, places, [], [], false, null);
        var availability = Availability(key);
        var found = await LookupAsync(key, name, places.Effective, availability.Status == ConcertAvailability.Ready, token);
        if (found.Failure != null) availability = found.Failure;
        return new(availability, name, found.State, found.Url, places, found.Nearby, found.Other, found.MoreDates, found.CheckedAt);
    }

    /// <summary>
    /// The followed artists who have upcoming dates. Artists already looked up are read from the cache; at most
    /// <paramref name="lookups"/> others are looked up now, and the rest are counted as pending for a later request.
    /// </summary>
    public async Task<FollowedConcerts> FollowedAsync(Guid owner, int lookups, CancellationToken token)
    {
        var places = await PlacesAsync(owner, token);
        var follows = (await releases.ListAsync(owner, token)).Where(item => !string.IsNullOrWhiteSpace(item.DisplayName))
            .DistinctBy(item => Fold(item.DisplayName)).ToArray();
        if (await settings.KeyAsync(token) is not { } key)
            return new(new(ConcertAvailability.NotSetUp), places, [], follows.Length, 0, 0);
        var availability = Availability(key);
        var budget = availability.Status == ConcertAvailability.Ready ? Math.Clamp(lookups, 0, MaximumLookups) : 0;
        var artists = new List<FollowedArtistConcerts>();
        int pending = 0, notFound = 0;
        foreach (var follow in follows)
        {
            var found = await LookupAsync(key, follow.DisplayName, places.Effective, budget > 0, token);
            if (found.Asked) budget--;
            if (found.Failure != null)
            {
                // Ticketmaster stopped answering: the artists left are read from the cache only.
                availability = found.Failure;
                budget = 0;
            }
            if (found.State == ConcertArtistState.Pending) pending++;
            else if (found.State == ConcertArtistState.NotFound) notFound++;
            else if (found.Nearby.Count + found.Other.Count > 0 || found.MoreDates)
                artists.Add(new(follow, found.Url, found.Nearby, found.Other.Count, found.CheckedAt!.Value));
        }
        // Artists playing nearby come first, by their next date there; the others follow by name.
        return new(availability, places, artists.OrderBy(item => item.Nearby.Count == 0)
            .ThenBy(item => item.Nearby.FirstOrDefault()?.Date ?? "9999", StringComparer.Ordinal)
            .ThenBy(item => item.Artist.DisplayName, StringComparer.OrdinalIgnoreCase).ToArray(), follows.Length, pending, notFound);
    }

    /// <summary>
    /// Picks the attraction that is this artist: its name must be the same once case, accents and punctuation are folded.
    /// Among several of that name a music one wins, the one with the most dates first. Without a music one, only an
    /// attraction with no kind at all may be the artist; a team or a stage show of the same name is someone else.
    /// </summary>
    internal static TicketmasterAttraction? Match(string name, IEnumerable<TicketmasterAttraction> candidates)
    {
        var wanted = Fold(name);
        var same = candidates.Where(item => Fold(item.Name) == wanted).ToArray();
        return same.Where(item => "Music".Equals(item.Segment, StringComparison.OrdinalIgnoreCase)).OrderByDescending(item => item.UpcomingEvents).FirstOrDefault()
            ?? same.Where(item => item.Segment == null || item.Segment.Equals("Undefined", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(item => item.UpcomingEvents).FirstOrDefault();
    }

    // A name made only of signs, such as "!!!", folds to nothing and is compared as written.
    internal static string Fold(string name) =>
        UnicodeText.FoldWords(name, ampersandAsAnd: true) is { Length: > 0 } folded ? folded : name.Trim().ToLowerInvariant();

    private ConcertAvailability Availability(string key) => ticketmaster.Hold(key) is { } hold
        ? new(hold.Reason == TicketmasterUnavailable.KeyRejected ? ConcertAvailability.KeyRejected : ConcertAvailability.Paused, hold.Until)
        : new(ConcertAvailability.Ready);

    private sealed record Lookup(string State, string? Url, IReadOnlyList<Concert> Nearby, IReadOnlyList<Concert> Other, bool MoreDates,
        DateTimeOffset? CheckedAt, bool Asked, ConcertAvailability? Failure)
    {
        internal static Lookup Pending(bool asked, ConcertAvailability? failure = null) =>
            new(ConcertArtistState.Pending, null, [], [], false, null, asked, failure);
    }

    internal sealed record CachedAttraction(string? Id, string? Url, DateTimeOffset CheckedAt);
    internal sealed record CachedEvents(Concert[] Events, int Total, DateTimeOffset CheckedAt);

    private async Task<Lookup> LookupAsync(string key, string name, ConcertPlace? place, bool mayAsk, CancellationToken token)
    {
        if (await ReadAsync(name, place) is { } cached) return cached;
        if (!mayAsk) return Lookup.Pending(false);
        // One lookup at a time: a second request for the same artist waits and then finds the first one's answer.
        await _lookups.WaitAsync(token);
        try
        {
            if (await ReadAsync(name, place) is { } answered) return answered;
            var asked = false;
            try
            {
                var attractionKey = AttractionKey(name);
                var attraction = await cache.GetAsync<CachedAttraction>(attractionKey);
                if (attraction == null)
                {
                    asked = true;
                    var match = Match(name, await ticketmaster.AttractionsAsync(key, name, token));
                    attraction = new(match?.Id, match?.Url, clock.GetUtcNow());
                    await cache.SetAsync(attractionKey, attraction, match == null ? NotFoundFreshFor : AttractionFreshFor);
                }
                if (attraction.Id == null) return Compose(attraction, null, null, place)! with { Asked = asked };
                var events = await cache.GetAsync<CachedEvents>(EventsKey(attraction.Id));
                if (events == null)
                {
                    asked = true;
                    var all = await ticketmaster.EventsAsync(key, attraction.Id, null, token);
                    events = new([.. all.Events], all.Total, clock.GetUtcNow());
                    await cache.SetAsync(EventsKey(attraction.Id), events, EventsFreshFor);
                }
                // An artist with more dates than one answer holds is asked once more for the dates near the place.
                CachedEvents? near = null;
                if (place != null && events.Total > events.Events.Length &&
                    (near = await cache.GetAsync<CachedEvents>(NearKey(attraction.Id, place))) == null)
                {
                    asked = true;
                    var found = await ticketmaster.EventsAsync(key, attraction.Id, place, token);
                    near = new([.. found.Events], found.Total, clock.GetUtcNow());
                    await cache.SetAsync(NearKey(attraction.Id, place), near, EventsFreshFor);
                }
                // The answer is built from what was just read, so it is right even when the cache is switched off.
                return Compose(attraction, events, near, place)! with { Asked = asked };
            }
            catch (TicketmasterUnavailable error)
            {
                return Lookup.Pending(asked, new(error.Reason switch
                {
                    TicketmasterUnavailable.Paused => ConcertAvailability.Paused,
                    TicketmasterUnavailable.KeyRejected => ConcertAvailability.KeyRejected,
                    _ => ConcertAvailability.Unavailable
                }, error.Until));
            }
        }
        finally { _lookups.Release(); }
    }

    // What the cache already holds for an artist and a place, or null when Ticketmaster has to be asked.
    private async Task<Lookup?> ReadAsync(string name, ConcertPlace? place)
    {
        if (await cache.GetAsync<CachedAttraction>(AttractionKey(name)) is not { } attraction) return null;
        if (attraction.Id == null) return Compose(attraction, null, null, place);
        if (await cache.GetAsync<CachedEvents>(EventsKey(attraction.Id)) is not { } events) return null;
        return Compose(attraction, events, place != null && events.Total > events.Events.Length
            ? await cache.GetAsync<CachedEvents>(NearKey(attraction.Id, place)) : null, place);
    }

    // Splits an artist's dates into those near the place and the rest; null when the dates near the place are still missing.
    private Lookup? Compose(CachedAttraction attraction, CachedEvents? events, CachedEvents? near, ConcertPlace? place)
    {
        if (attraction.Id == null || events == null) return new(ConcertArtistState.NotFound, null, [], [], false, attraction.CheckedAt, false, null);
        var now = clock.GetUtcNow();
        var upcoming = events.Events.Where(item => !item.IsOver(now)).ToArray();
        var complete = events.Total <= events.Events.Length;
        Concert[] nearby = [];
        if (place != null)
        {
            if (complete) nearby = upcoming.Where(item => place.IsNear(item.Venue)).ToArray();
            else if (near != null) nearby = near.Events.Where(item => !item.IsOver(now)).ToArray();
            else return null;
        }
        var ids = nearby.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
        return new(ConcertArtistState.Ready, attraction.Url, nearby, upcoming.Where(item => !ids.Contains(item.Id)).ToArray(),
            !complete, events.CheckedAt, false, null);
    }

    private static string AttractionKey(string name) => CachePrefix + "attraction:" + Hash(Fold(name));
    private static string EventsKey(string attractionId) => CachePrefix + "events:" + Hash(attractionId);
    private static string NearKey(string attractionId, ConcertPlace place) => CachePrefix + "near:" + Hash(attractionId) + ":" + Hash(place.Key);
    private static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..32];
}
