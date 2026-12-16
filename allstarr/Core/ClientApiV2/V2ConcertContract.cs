using System.ComponentModel;
using System.Text.Json.Serialization;
using allstarr.Core.ClientApi;
using allstarr.Core.Concerts;

namespace allstarr.Core.ClientApiV2;

[Description("Where near is for concerts: a country and, inside it, either a city or a latitude and longitude with a radius. With neither, the whole country is near.")]
public sealed record V2ConcertPlace(
    [property: JsonPropertyName("countryCode"), Description("Two-letter country code, such as US.")] string CountryCode,
    [property: JsonPropertyName("city")] string? City,
    [property: JsonPropertyName("latitude"), Description("Kept to two decimals.")] double? Latitude,
    [property: JsonPropertyName("longitude")] double? Longitude,
    [property: JsonPropertyName("radiusKm"), Description("1 to 500; used with a latitude and longitude.")] int RadiusKm);

public sealed record V2ConcertPlaces(
    [property: JsonPropertyName("household"), Description("The place an administrator set for everyone, or null.")] V2ConcertPlace? Household,
    [property: JsonPropertyName("personal"), Description("This listener's own place, or null while they use the household's.")] V2ConcertPlace? Personal);

[Description("A listener's own place for concerts. Give a city or a latitude and longitude, not both; radiusKm defaults to 100.")]
public sealed record V2SetConcertPlace(
    [property: JsonPropertyName("countryCode")] string? CountryCode,
    [property: JsonPropertyName("city")] string? City = null,
    [property: JsonPropertyName("latitude")] double? Latitude = null,
    [property: JsonPropertyName("longitude")] double? Longitude = null,
    [property: JsonPropertyName("radiusKm")] int? RadiusKm = null);

public sealed record V2ConcertVenue(
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("city")] string? City,
    [property: JsonPropertyName("region"), Description("The state or province, where the venue has one.")] string? Region,
    [property: JsonPropertyName("countryCode")] string? CountryCode);

public sealed record V2Concert(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("url"), Description("Ticketmaster's page for the date, where tickets are sold. Open it in a browser.")] string? Url,
    [property: JsonPropertyName("date"), Description("The day at the venue, yyyy-MM-dd; null while the date is to be announced.")] string? Date,
    [property: JsonPropertyName("time"), Description("The start at the venue, HH:mm; null while it is not known.")] string? Time,
    [property: JsonPropertyName("startsAt"), Description("The same start as a moment in UTC, when the time is known.")] DateTimeOffset? StartsAt,
    [property: JsonPropertyName("timeZone"), Description("The venue's time zone name, such as Europe/Berlin.")] string? TimeZone,
    [property: JsonPropertyName("status"), Description("onSale, offSale, notYetOnSale, cancelled, postponed, rescheduled or unknown.")] string Status,
    [property: JsonPropertyName("onSaleAt"), Description("When public sale starts or started, when Ticketmaster says.")] DateTimeOffset? OnSaleAt,
    [property: JsonPropertyName("venue")] V2ConcertVenue Venue,
    [property: JsonPropertyName("distanceKm"), Description("From the place's latitude and longitude to the venue, when both are known.")] int? DistanceKm);

public sealed record V2ConcertArtist(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("state"), Description("ready: looked up. notFound: Ticketmaster lists no artist of exactly this name. pending: not looked up yet; see status.")] string State,
    [property: JsonPropertyName("url"), Description("Ticketmaster's page for the artist.")] string? Url);

public sealed record V2ArtistConcerts(
    [property: JsonPropertyName("status"), Description("ready, notSetUp (no Ticketmaster key is saved), paused (the day's requests are used up), keyRejected or unavailable.")] string Status,
    [property: JsonPropertyName("resumesAt"), Description("When lookups resume, while status is paused or keyRejected.")] DateTimeOffset? ResumesAt,
    [property: JsonPropertyName("source"), Description("Where the dates come from: ticketmaster.")] string Source,
    [property: JsonPropertyName("artist")] V2ConcertArtist Artist,
    [property: JsonPropertyName("place"), Description("The place nearby was worked out for, or null when none is set; then every date is in other.")] V2ConcertPlace? Place,
    [property: JsonPropertyName("placeIsPersonal")] bool PlaceIsPersonal,
    [property: JsonPropertyName("nearby"), Description("Upcoming dates near the place, soonest first.")] IReadOnlyList<V2Concert> Nearby,
    [property: JsonPropertyName("other"), Description("The artist's other upcoming dates, soonest first.")] IReadOnlyList<V2Concert> Other,
    [property: JsonPropertyName("moreDates"), Description("True when the artist has more dates than other lists; the artist's url shows them all.")] bool MoreDates,
    [property: JsonPropertyName("checkedAt"), Description("When Ticketmaster was last asked about this artist.")] DateTimeOffset? CheckedAt);

public sealed record V2FollowedArtistConcerts(
    [property: JsonPropertyName("artist")] V2ReleaseArtist Artist,
    [property: JsonPropertyName("url"), Description("Ticketmaster's page for the artist.")] string? Url,
    [property: JsonPropertyName("nearby")] IReadOnlyList<V2Concert> Nearby,
    [property: JsonPropertyName("otherCount"), Description("How many other upcoming dates the artist's own concerts list has.")] int OtherCount,
    [property: JsonPropertyName("checkedAt")] DateTimeOffset CheckedAt);

public sealed record V2FollowedConcerts(
    [property: JsonPropertyName("status"), Description("ready, notSetUp (no Ticketmaster key is saved), paused (the day's requests are used up), keyRejected or unavailable.")] string Status,
    [property: JsonPropertyName("resumesAt"), Description("When lookups resume, while status is paused or keyRejected.")] DateTimeOffset? ResumesAt,
    [property: JsonPropertyName("source"), Description("Where the dates come from: ticketmaster.")] string Source,
    [property: JsonPropertyName("place")] V2ConcertPlace? Place,
    [property: JsonPropertyName("placeIsPersonal")] bool PlaceIsPersonal,
    [property: JsonPropertyName("artists"), Description("Followed artists with upcoming dates: those playing nearby first, by their next date there, then the others by name.")] IReadOnlyList<V2FollowedArtistConcerts> Artists,
    [property: JsonPropertyName("followed"), Description("How many artists the listener follows.")] int Followed,
    [property: JsonPropertyName("pending"), Description("How many followed artists are still to be looked up. Ask again while this is above zero and status is ready.")] int Pending,
    [property: JsonPropertyName("notFound"), Description("How many followed artists Ticketmaster does not list under exactly their name.")] int NotFound);

/// <summary>Turns concert answers into the shapes both the client API and the dashboard API send.</summary>
public static class V2Concerts
{
    public const string Source = "ticketmaster";

    public static V2ConcertPlace? From(ConcertPlace? place) =>
        place == null ? null : new(place.CountryCode, place.City, place.Latitude, place.Longitude, place.RadiusKm);

    public static V2ConcertPlaces From(ConcertPlaces places) => new(From(places.Household), From(places.Personal));

    public static V2ArtistConcerts From(ArtistConcerts concerts, DateTimeOffset now) => new(concerts.Availability.Status,
        concerts.Availability.ResumesAt, Source, new(concerts.Name, concerts.State, concerts.Url), From(concerts.Places.Effective),
        concerts.Places.Personal != null, concerts.Nearby.Select(item => From(item, concerts.Places.Effective, now)).ToArray(),
        concerts.Other.Select(item => From(item, concerts.Places.Effective, now)).ToArray(), concerts.MoreDates, concerts.CheckedAt);

    public static V2FollowedConcerts From(FollowedConcerts concerts, DateTimeOffset now) => new(concerts.Availability.Status,
        concerts.Availability.ResumesAt, Source, From(concerts.Places.Effective), concerts.Places.Personal != null,
        concerts.Artists.Select(item =>
        {
            var artist = ReleaseReader.FollowedArtist(item.Artist);
            return new V2FollowedArtistConcerts(new(artist.ArtistId == null ? null : V2Ids.Artist(artist.ArtistId), artist.Name, artist.ImageUrl),
                item.Url, item.Nearby.Select(concert => From(concert, concerts.Places.Effective, now)).ToArray(), item.OtherCount, item.CheckedAt);
        }).ToArray(), concerts.Followed, concerts.Pending, concerts.NotFound);

    private static V2Concert From(Concert concert, ConcertPlace? place, DateTimeOffset now) => new(concert.Id, concert.Name, concert.Url,
        concert.Date, concert.Time, concert.StartsAt, concert.TimeZone,
        // A date whose public sale has not started is not on sale yet, whatever its sale state says.
        concert.Status is ConcertStatus.OnSale or ConcertStatus.OffSale or ConcertStatus.Unknown && concert.OnSaleAt > now
            ? ConcertStatus.NotYetOnSale : concert.Status,
        concert.OnSaleAt, new(concert.Venue.Name, concert.Venue.City, concert.Venue.Region, concert.Venue.CountryCode),
        place?.DistanceKm(concert.Venue) is { } distance ? (int)Math.Round(distance) : null);
}
