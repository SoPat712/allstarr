using System.Globalization;
using allstarr.Services.Common;

namespace allstarr.Core.Concerts;

/// <summary>
/// Where "near" is for concerts: a country, and inside it either a city or a point with a radius. With neither, the
/// whole country counts as near.
/// </summary>
public sealed record ConcertPlace(string CountryCode, string? City, double? Latitude, double? Longitude, int RadiusKm)
{
    public const int DefaultRadiusKm = 100;
    public const int MaximumRadiusKm = 500;

    internal bool HasPoint => Latitude.HasValue && Longitude.HasValue;

    /// <summary>Checks and tidies a place someone typed. Coordinates are kept to two decimals, about a kilometre.</summary>
    public static ConcertPlace Create(string? countryCode, string? city, double? latitude, double? longitude, int? radiusKm)
    {
        var country = (countryCode ?? "").Trim().ToUpperInvariant();
        if (country.Length != 2 || !country.All(char.IsAsciiLetterUpper))
            throw new ArgumentException("The country must be a two-letter country code such as US or DE.");
        var name = string.IsNullOrWhiteSpace(city) ? null : city.Trim();
        if (name is { Length: > 100 } || name?.Any(char.IsControl) == true)
            throw new ArgumentException("The city must be at most 100 characters.");
        if (latitude.HasValue != longitude.HasValue)
            throw new ArgumentException("Give both a latitude and a longitude, or neither.");
        if (latitude is { } lat && (!double.IsFinite(lat) || lat is < -90 or > 90) ||
            longitude is { } lon && (!double.IsFinite(lon) || lon is < -180 or > 180))
            throw new ArgumentException("The latitude must be between -90 and 90 and the longitude between -180 and 180.");
        if (name != null && latitude.HasValue)
            throw new ArgumentException("Give a city or a latitude and longitude, not both.");
        var radius = radiusKm ?? DefaultRadiusKm;
        if (radius is < 1 or > MaximumRadiusKm)
            throw new ArgumentException($"The radius must be between 1 and {MaximumRadiusKm} km.");
        return new(country, name, latitude.HasValue ? Math.Round(latitude.Value, 2) : null,
            longitude.HasValue ? Math.Round(longitude.Value, 2) : null, radius);
    }

    /// <summary>Whether a venue is near: inside the radius of the point, in the city, or in the country.</summary>
    internal bool IsNear(ConcertVenue venue)
    {
        if (HasPoint) return DistanceKm(venue) is { } distance && distance <= RadiusKm;
        if (!CountryCode.Equals(venue.CountryCode, StringComparison.OrdinalIgnoreCase)) return false;
        return City == null || venue.City != null && UnicodeText.FoldWords(City) == UnicodeText.FoldWords(venue.City);
    }

    /// <summary>The distance from the point to a venue, when both have coordinates.</summary>
    internal double? DistanceKm(ConcertVenue venue)
    {
        if (!HasPoint || venue.Latitude is not { } latitude || venue.Longitude is not { } longitude) return null;
        static double Radians(double degrees) => degrees * Math.PI / 180;
        var a = Math.Pow(Math.Sin(Radians(latitude - Latitude!.Value) / 2), 2) +
            Math.Cos(Radians(Latitude.Value)) * Math.Cos(Radians(latitude)) * Math.Pow(Math.Sin(Radians(longitude - Longitude!.Value) / 2), 2);
        return 6371 * 2 * Math.Asin(Math.Min(1, Math.Sqrt(a)));
    }

    /// <summary>The same place always gives the same text, for cache keys.</summary>
    internal string Key => HasPoint
        ? string.Create(CultureInfo.InvariantCulture, $"p:{Latitude:0.00}:{Longitude:0.00}:{RadiusKm}")
        : $"c:{CountryCode}:{(City == null ? "" : UnicodeText.FoldWords(City))}";

    /// <summary>The point as a geohash, which is how the Discovery API takes a position.</summary>
    internal string GeoHash(int length = 9)
    {
        const string alphabet = "0123456789bcdefghjkmnpqrstuvwxyz";
        double south = -90, north = 90, west = -180, east = 180;
        var hash = new char[length];
        var even = true;
        for (var index = 0; index < length; index++)
        {
            var value = 0;
            for (var bit = 0; bit < 5; bit++, even = !even)
            {
                if (even)
                {
                    var middle = (west + east) / 2;
                    if (Longitude!.Value >= middle) { value = value * 2 + 1; west = middle; }
                    else { value *= 2; east = middle; }
                }
                else
                {
                    var middle = (south + north) / 2;
                    if (Latitude!.Value >= middle) { value = value * 2 + 1; south = middle; }
                    else { value *= 2; north = middle; }
                }
            }
            hash[index] = alphabet[value];
        }
        return new(hash);
    }
}

public sealed record ConcertVenue(string? Name, string? City, string? Region, string? CountryCode, double? Latitude, double? Longitude);

/// <summary>One upcoming date. Date and time are the venue's own; StartsAt is the same moment in UTC when known.</summary>
public sealed record Concert(string Id, string Name, string? Url, string? Date, string? Time, DateTimeOffset? StartsAt,
    string? TimeZone, string Status, DateTimeOffset? OnSaleAt, ConcertVenue Venue)
{
    /// <summary>Whether the date has passed: three hours after a known start, or the day after a date without a time.</summary>
    internal bool IsOver(DateTimeOffset now) => StartsAt is { } start ? start.AddHours(3) < now
        : DateOnly.TryParseExact(Date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var day) &&
          day.AddDays(1) < DateOnly.FromDateTime(now.UtcDateTime);
}
