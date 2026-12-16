using System.Net;
using System.Text;
using System.Text.Json;
using System.Web;
using allstarr.Controllers;
using allstarr.Core.Caching;
using allstarr.Core.ClientApiV2;
using allstarr.Core.Concerts;
using allstarr.Core.Operations;
using allstarr.Core.Releases;
using allstarr.Core.Routing;
using allstarr.Core.Secrets;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using allstarr.Services.Admin;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Moq;

namespace allstarr.Tests;

public sealed class ConcertTests
{
    private static readonly ConcertPlace Berlin = ConcertPlace.Create("de", " Berlin ", null, null, null);
    private static readonly ConcertPlace NearBerlin = ConcertPlace.Create("DE", null, 52.5204, 13.4049, 300);

    [Fact]
    public async Task Nothing_is_asked_while_no_key_is_saved()
    {
        await using var f = await Fixture.CreateAsync();
        await f.Releases.FollowAsync(f.Owner, new("deezer", "1", "Sigur Rós"));
        Assert.Equal(ConcertAvailability.NotSetUp, (await f.Service.AvailabilityAsync(default)).Status);
        var artist = await f.Service.ArtistAsync(f.Owner, "Sigur Rós", default);
        Assert.Equal(ConcertAvailability.NotSetUp, artist.Availability.Status);
        Assert.Equal(ConcertArtistState.Pending, artist.State);
        Assert.Empty(artist.Nearby);
        Assert.Empty(artist.Other);
        var followed = await f.Service.FollowedAsync(f.Owner, ConcertService.MaximumLookups, default);
        Assert.Equal(ConcertAvailability.NotSetUp, followed.Availability.Status);
        Assert.Equal(1, followed.Followed);
        Assert.Equal(0, followed.Pending);
        Assert.Empty(followed.Artists);
        var settings = await f.Settings.GetAsync(default);
        Assert.False(settings.KeyConfigured);
        Assert.Null(settings.Place);
        Assert.Empty(f.Requests);
    }

    [Fact]
    public async Task The_key_is_saved_encrypted_never_read_back_and_removable()
    {
        await using var f = await Fixture.CreateAsync();
        await f.ConfigureAsync(Berlin);
        var saved = await f.Settings.GetAsync(default);
        Assert.True(saved.KeyConfigured);
        Assert.Equal(new ConcertPlace("DE", "Berlin", null, null, ConcertPlace.DefaultRadiusKm), saved.Place);
        Assert.DoesNotContain(Fixture.Key, JsonSerializer.Serialize(saved), StringComparison.Ordinal);
        await using (var db = f.Factory.CreateDbContext())
        {
            Assert.DoesNotContain(Fixture.Key, JsonSerializer.Serialize(await db.RuntimeSettings.ToListAsync()), StringComparison.Ordinal);
            Assert.DoesNotContain(Fixture.Key, JsonSerializer.Serialize(await db.SecretVersions.ToListAsync()), StringComparison.Ordinal);
            Assert.DoesNotContain(Fixture.Key, JsonSerializer.Serialize(await db.AuditEvents.ToListAsync()), StringComparison.Ordinal);
        }
        Assert.Equal(ConcertAvailability.Ready, (await f.Service.AvailabilityAsync(default)).Status);

        // A stale page cannot overwrite newer settings, and a null key keeps the saved one while the place changes.
        await Assert.ThrowsAsync<RuntimeSettingConflictException>(() =>
            f.Settings.ApplyAsync(f.Actor, new("other-key", "DE", null, null, null, null, ""), default));
        await f.Settings.ApplyAsync(f.Actor, new(null, "se", null, 59.3293, 18.0686, 50, saved.Revision), default);
        var moved = await f.Settings.GetAsync(default);
        Assert.True(moved.KeyConfigured);
        Assert.Equal(new ConcertPlace("SE", null, 59.33, 18.07, 50), moved.Place);
        await using (var db = f.Factory.CreateDbContext())
            Assert.Single(await db.SecretVersions.ToListAsync());

        await f.Settings.ApplyAsync(f.Actor, new("", null, null, null, null, null, moved.Revision), default);
        var removed = await f.Settings.GetAsync(default);
        Assert.False(removed.KeyConfigured);
        Assert.Null(removed.Place);
        Assert.Equal(ConcertAvailability.NotSetUp, (await f.Service.ArtistAsync(f.Owner, "Sigur Rós", default)).Availability.Status);
        Assert.Empty(f.Requests);
    }

    [Theory]
    [InlineData("Germany", null, null, null, null)]
    [InlineData("", "Berlin", null, null, null)]
    [InlineData("DE", "Berlin", 52.5, 13.4, null)]
    [InlineData("DE", null, 52.5, null, null)]
    [InlineData("DE", null, 91.0, 13.4, null)]
    [InlineData("DE", null, 52.5, 181.0, null)]
    [InlineData("DE", null, 52.5, 13.4, 0)]
    [InlineData("DE", null, 52.5, 13.4, 501)]
    public void A_place_needs_a_country_and_a_city_or_a_point(string? country, string? city, double? latitude, double? longitude, int? radius) =>
        Assert.Throws<ArgumentException>(() => ConcertPlace.Create(country, city, latitude, longitude, radius));

    [Fact]
    public async Task Only_administrators_change_the_settings_and_a_wrong_place_is_refused()
    {
        await using var f = await Fixture.CreateAsync();
        var listener = new AdminAuthSession
        {
            SessionId = "listener",
            UserId = "second",
            UserName = "Second",
            AllstarrUserId = f.Second,
            IsAdministrator = false,
            BackendType = "Jellyfin",
            BackendInstanceId = "primary",
            JellyfinAccessToken = "",
            ExpiresAtUtc = DateTime.UtcNow.AddHours(1)
        };
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            f.Settings.ApplyAsync(listener, new(Fixture.Key, "DE", null, null, null, null, ""), default));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            f.Settings.ApplyAsync(f.Actor, new(Fixture.Key, "Germany", null, null, null, null, ""), default));
        await Assert.ThrowsAsync<ArgumentException>(() =>
            f.Settings.ApplyAsync(f.Actor, new("two words", "DE", null, null, null, null, ""), default));
        Assert.False((await f.Settings.GetAsync(default)).KeyConfigured);

        var controller = f.Controller(listener);
        Assert.Equal(403, Assert.IsType<ObjectResult>(await controller.Settings(default)).StatusCode);
        Assert.Equal(403, Assert.IsType<ObjectResult>(await controller.Configure(new() { ApiKey = Fixture.Key, CountryCode = "DE" }, default)).StatusCode);
        Assert.False((await f.Settings.GetAsync(default)).KeyConfigured);
    }

    [Fact]
    public void The_artist_is_the_attraction_of_exactly_that_name_and_a_music_one_first()
    {
        TicketmasterAttraction Attraction(string id, string name, string? segment, int events = 1) => new(id, name, null, segment, events);
        var tribute = Attraction("tribute", "Sigur Rós Tribute Night", "Music", 50);
        var team = Attraction("team", "Sigur Ros", "Sports", 40);
        var band = Attraction("band", "Sigur Rós", "Music", 5);
        var quiet = Attraction("quiet", "SIGUR RÓS", "Music", 0);
        var plain = Attraction("plain", "sigur ros", null);

        Assert.Equal("band", ConcertService.Match("Sigur Ros", [tribute, team, quiet, band, plain])!.Id);
        // Without a music one, only an attraction of no kind may be the artist.
        Assert.Equal("plain", ConcertService.Match("Sigur Rós", [tribute, team, plain])!.Id);
        Assert.Null(ConcertService.Match("Sigur Rós", [tribute, team]));
        // A longer or shorter name is another artist, however close.
        Assert.Null(ConcertService.Match("Sigur", [tribute, band]));
        Assert.Null(ConcertService.Match("Sigur Rós Tribute", [tribute, band]));
        Assert.Equal("pink", ConcertService.Match("P!nk", [Attraction("pink", "P!NK", "Music"), Attraction("other", "Pink", "Music")])!.Id);
        Assert.Equal("and", ConcertService.Match("Simon & Garfunkel", [Attraction("and", "Simon and Garfunkel", "Music")])!.Id);
        Assert.Equal("signs", ConcertService.Match("!!!", [Attraction("other", "???", "Music"), Attraction("signs", "!!!", "Music")])!.Id);
    }

    [Fact]
    public async Task An_artist_with_a_city_place_gets_nearby_dates_and_the_rest_apart()
    {
        await using var f = await Fixture.CreateAsync();
        await f.ConfigureAsync(Berlin);
        var result = await f.Service.ArtistAsync(f.Owner, "Sigur Ros", default);
        Assert.Equal(ConcertAvailability.Ready, result.Availability.Status);
        Assert.Equal(ConcertArtistState.Ready, result.State);
        Assert.Equal("https://www.ticketmaster.example/sigur-ros-tickets/artist/900003", result.Url);
        Assert.Equal(f.Clock.UtcNow, result.CheckedAt);
        Assert.False(result.MoreDates);

        // One search by name, then that attraction's dates; the key goes only where the API takes it.
        Assert.Equal(2, f.Requests.Count);
        Assert.All(f.Requests, request => Assert.Equal("app.ticketmaster.com", request.Host));
        Assert.Equal("/discovery/v2/attractions.json", f.Requests[0].AbsolutePath);
        Assert.Equal("Sigur Ros", f.Query(0)["keyword"]);
        Assert.Equal("/discovery/v2/events.json", f.Requests[1].AbsolutePath);
        Assert.Equal("KfixtureMusic01", f.Query(1)["attractionId"]);
        Assert.Equal("date,asc", f.Query(1)["sort"]);
        Assert.Null(f.Query(1)["countryCode"]);
        Assert.All(f.Requests, request => Assert.Equal(Fixture.Key, HttpUtility.ParseQueryString(request.Query)["apikey"]));

        var shown = V2Concerts.From(result, f.Clock.UtcNow);
        Assert.Equal("ticketmaster", shown.Source);
        Assert.Equal(new V2ConcertPlace("DE", "Berlin", null, null, 100), shown.Place);
        Assert.False(shown.PlaceIsPersonal);
        var near = Assert.Single(shown.Nearby);
        Assert.Equal(new V2Concert("EfixtureBerlin01", "Sigur Rós", "https://www.ticketmaster.example/event/EfixtureBerlin01", "2027-03-14", "20:00",
            new DateTimeOffset(2027, 3, 14, 19, 0, 0, TimeSpan.Zero), "Europe/Berlin", ConcertStatus.OnSale,
            new DateTimeOffset(2026, 10, 2, 8, 0, 0, TimeSpan.Zero), new("Fixture Halle", "Berlin", null, "DE"), null), near);
        Assert.Equal(new[] { "EfixtureHamburg01", "EfixtureParis01", "EfixtureMontreal01" }, shown.Other.Select(item => item.Id));
        // A date without a time has no moment; public sale that has not started is "not yet on sale".
        var hamburg = shown.Other[0];
        Assert.Equal(((string?)"2027-03-16", (string?)null, (DateTimeOffset?)null, (string?)"Europe/Berlin"), (hamburg.Date, hamburg.Time, hamburg.StartsAt, hamburg.TimeZone));
        Assert.Equal(ConcertStatus.NotYetOnSale, hamburg.Status);
        Assert.Equal(ConcertStatus.Cancelled, shown.Other[1].Status);
        // A date still to be decided has no day, and an address that is not secure is not passed on.
        var montreal = shown.Other[2];
        Assert.Equal(((string?)null, (string?)null, (string?)null, ConcertStatus.Postponed, (DateTimeOffset?)null), (montreal.Date, montreal.Time, montreal.Url, montreal.Status, montreal.OnSaleAt));
        Assert.Equal(new V2ConcertVenue("Fixture Theatre", "Montreal", "Quebec", "CA"), montreal.Venue);
    }

    [Fact]
    public async Task A_point_place_uses_the_radius_and_says_how_far_each_venue_is()
    {
        await using var f = await Fixture.CreateAsync();
        await f.ConfigureAsync(NearBerlin);
        var shown = V2Concerts.From(await f.Service.ArtistAsync(f.Owner, "Sigur Rós", default), f.Clock.UtcNow);
        Assert.Equal(new[] { "EfixtureBerlin01", "EfixtureHamburg01" }, shown.Nearby.Select(item => item.Id));
        Assert.Equal(0, shown.Nearby[0].DistanceKm);
        Assert.InRange(shown.Nearby[1].DistanceKm!.Value, 250, 260);
        // A venue without coordinates cannot be placed, so it is never called near.
        Assert.Equal(new[] { "EfixtureParis01", "EfixtureMontreal01" }, shown.Other.Select(item => item.Id));
        Assert.InRange(shown.Other[0].DistanceKm!.Value, 870, 885);
        Assert.Null(shown.Other[1].DistanceKm);

        // The whole country is near when the place is only a country; with no place every date is "other".
        var country = await f.Settings.GetAsync(default);
        await f.Settings.ApplyAsync(f.Actor, new(null, "FR", null, null, null, null, country.Revision), default);
        Assert.Equal("EfixtureParis01", Assert.Single((await f.Service.ArtistAsync(f.Owner, "Sigur Rós", default)).Nearby).Id);
        await f.Settings.ApplyAsync(f.Actor, new(null, null, null, null, null, null, (await f.Settings.GetAsync(default)).Revision), default);
        var unplaced = await f.Service.ArtistAsync(f.Owner, "Sigur Rós", default);
        Assert.Empty(unplaced.Nearby);
        Assert.Equal(4, unplaced.Other.Count);
        // Changing the place asked Ticketmaster nothing more.
        Assert.Equal(2, f.Requests.Count);
    }

    [Fact]
    public async Task A_listener_s_own_place_replaces_the_household_s_for_that_listener_only()
    {
        await using var f = await Fixture.CreateAsync();
        await f.ConfigureAsync(Berlin);
        var places = await f.Service.SetPlaceAsync(f.Second, ConcertPlace.Create("FR", "paris", null, null, null), default);
        Assert.Equal("Berlin", places.Household!.City);
        Assert.Equal("paris", places.Effective!.City);
        Assert.Equal("EfixtureParis01", Assert.Single((await f.Service.ArtistAsync(f.Second, "Sigur Rós", default)).Nearby).Id);
        Assert.Equal("EfixtureBerlin01", Assert.Single((await f.Service.ArtistAsync(f.Owner, "Sigur Rós", default)).Nearby).Id);
        Assert.Null((await f.Service.PlacesAsync(f.Owner, default)).Personal);
        Assert.True(V2Concerts.From(await f.Service.ArtistAsync(f.Second, "Sigur Rós", default), f.Clock.UtcNow).PlaceIsPersonal);

        Assert.Null((await f.Service.SetPlaceAsync(f.Second, null, default)).Personal);
        Assert.Equal("EfixtureBerlin01", Assert.Single((await f.Service.ArtistAsync(f.Second, "Sigur Rós", default)).Nearby).Id);
        Assert.Equal(2, f.Requests.Count);
    }

    [Fact]
    public async Task A_name_ticketmaster_lists_only_for_others_is_not_found_and_not_asked_again_that_day()
    {
        await using var f = await Fixture.CreateAsync();
        await f.ConfigureAsync(Berlin);
        var result = await f.Service.ArtistAsync(f.Owner, "Sigur Rós Tribute", default);
        Assert.Equal(ConcertAvailability.Ready, result.Availability.Status);
        Assert.Equal(ConcertArtistState.NotFound, result.State);
        Assert.Empty(result.Nearby);
        Assert.Empty(result.Other);
        // No dates are read for an artist that was not found.
        Assert.Equal("/discovery/v2/attractions.json", Assert.Single(f.Requests).AbsolutePath);

        f.Clock.UtcNow += TimeSpan.FromHours(23);
        Assert.Equal(ConcertArtistState.NotFound, (await f.Service.ArtistAsync(f.Owner, "sigur ros tribute", default)).State);
        Assert.Single(f.Requests);
        f.Clock.UtcNow += TimeSpan.FromHours(2);
        await f.Service.ArtistAsync(f.Owner, "Sigur Rós Tribute", default);
        Assert.Equal(2, f.Requests.Count);
    }

    [Fact]
    public async Task Dates_are_kept_twelve_hours_and_the_artist_a_week_and_past_dates_drop_out()
    {
        await using var f = await Fixture.CreateAsync();
        await f.ConfigureAsync(Berlin);
        f.Clock.UtcNow = new(2027, 3, 14, 12, 0, 0, TimeSpan.Zero);
        Assert.Equal(4, (await f.Service.ArtistAsync(f.Owner, "Sigur Rós", default)).Other.Count + 1);
        Assert.Equal(2, f.Requests.Count);

        // Folded spellings of the name share one answer.
        f.Clock.UtcNow += TimeSpan.FromHours(11);
        var later = await f.Service.ArtistAsync(f.Second, "SIGUR ROS", default);
        Assert.Equal(2, f.Requests.Count);
        // The Berlin date began four hours ago, so it is no longer upcoming.
        Assert.Empty(later.Nearby);
        Assert.Equal(new[] { "EfixtureHamburg01", "EfixtureParis01", "EfixtureMontreal01" }, later.Other.Select(item => item.Id));

        f.Clock.UtcNow += TimeSpan.FromHours(2);
        await f.Service.ArtistAsync(f.Owner, "Sigur Rós", default);
        Assert.Equal(new[] { "/discovery/v2/attractions.json", "/discovery/v2/events.json", "/discovery/v2/events.json" },
            f.Requests.Select(item => item.AbsolutePath));

        f.Clock.UtcNow += TimeSpan.FromDays(7);
        await f.Service.ArtistAsync(f.Owner, "Sigur Rós", default);
        Assert.Equal(5, f.Requests.Count);
        Assert.Equal("/discovery/v2/attractions.json", f.Requests[3].AbsolutePath);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_artist_with_more_dates_than_one_answer_holds_is_asked_for_the_nearby_ones(bool point)
    {
        await using var f = await Fixture.CreateAsync();
        await f.ConfigureAsync(point ? NearBerlin : Berlin);
        var all = Fixture.Capture("events-sigur-ros").Replace("\"totalElements\": 4", "\"totalElements\": 180", StringComparison.Ordinal);
        f.Respond = request => request.RequestUri!.AbsolutePath.EndsWith("/attractions.json", StringComparison.Ordinal)
            ? Fixture.Json(Fixture.Capture("attractions-sigur-ros"))
            : Fixture.Json(HttpUtility.ParseQueryString(request.RequestUri.Query)["geoPoint"] != null ||
                HttpUtility.ParseQueryString(request.RequestUri.Query)["countryCode"] != null
                ? Fixture.Capture("events-sigur-ros").Replace("EfixtureBerlin01", "EfixtureNear01", StringComparison.Ordinal) : all);
        var result = await f.Service.ArtistAsync(f.Owner, "Sigur Rós", default);
        Assert.True(result.MoreDates);
        Assert.Equal(3, f.Requests.Count);
        var near = f.Query(2);
        Assert.Equal("KfixtureMusic01", near["attractionId"]);
        if (point)
        {
            Assert.StartsWith("u33", near["geoPoint"], StringComparison.Ordinal);
            Assert.Equal(9, near["geoPoint"]!.Length);
            Assert.Equal(("300", "km"), (near["radius"], near["unit"]));
            Assert.Null(near["countryCode"]);
        }
        else Assert.Equal(("DE", "Berlin", null), (near["countryCode"], near["city"], near["geoPoint"]));
        // Ticketmaster's own answer for the place is the nearby list; the rest of the first answer is "other".
        Assert.Contains(result.Nearby, item => item.Id == "EfixtureNear01");
        Assert.DoesNotContain(result.Other, item => result.Nearby.Any(near => near.Id == item.Id));
        Assert.Contains(result.Other, item => item.Id == "EfixtureBerlin01");
        await f.Service.ArtistAsync(f.Owner, "Sigur Rós", default);
        Assert.Equal(3, f.Requests.Count);
    }

    [Fact]
    public void The_position_is_sent_as_a_geohash() =>
        Assert.Equal("u4pruydqq", new ConcertPlace("DK", null, 57.64911, 10.40744, 50).GeoHash());

    [Fact]
    public async Task The_followed_list_looks_up_a_few_artists_per_request_and_counts_the_rest()
    {
        await using var f = await Fixture.CreateAsync();
        await f.ConfigureAsync(Berlin);
        f.Respond = Fixture.AnyArtist;
        var names = Enumerable.Range(1, 13).Select(index => $"Artist {index:00}").ToArray();
        foreach (var name in names) await f.Releases.FollowAsync(f.Owner, new("deezer", name, name));
        // The same artist followed on two services is one artist here; "Nobody" is not listed by Ticketmaster.
        await f.Releases.FollowAsync(f.Owner, new("qobuz", "again", "ARTIST 01"));
        await f.Releases.FollowAsync(f.Owner, new("deezer", "nobody", "Nobody"));

        var nothing = await f.Service.FollowedAsync(f.Owner, 0, default);
        Assert.Equal((14, 14, 0), (nothing.Followed, nothing.Pending, nothing.NotFound));
        Assert.Empty(nothing.Artists);
        Assert.Empty(f.Requests);

        var first = await f.Service.FollowedAsync(f.Owner, 99, default);
        Assert.Equal(ConcertAvailability.Ready, first.Availability.Status);
        Assert.Equal((14, 4, 0), (first.Followed, first.Pending, first.NotFound));
        Assert.Equal(names.Take(10), first.Artists.Select(item => item.Artist.DisplayName));
        Assert.Equal(20, f.Requests.Count);
        Assert.Equal(10, f.Requests.Count(item => item.AbsolutePath.EndsWith("/attractions.json", StringComparison.Ordinal)));
        Assert.All(first.Artists, item => Assert.Equal("Berlin", Assert.Single(item.Nearby).Venue.City));

        var second = await f.Service.FollowedAsync(f.Owner, ConcertService.MaximumLookups, default);
        Assert.Equal((14, 0, 1), (second.Followed, second.Pending, second.NotFound));
        Assert.Equal(names, second.Artists.Select(item => item.Artist.DisplayName));
        // Three more artists with their dates, and the one that was not found.
        Assert.Equal(27, f.Requests.Count);

        await f.Service.FollowedAsync(f.Owner, ConcertService.MaximumLookups, default);
        await f.Service.ArtistAsync(f.Owner, "artist 07", default);
        Assert.Equal(27, f.Requests.Count);
        // Another listener's list holds only their own follows.
        Assert.Equal(0, (await f.Service.FollowedAsync(f.Second, ConcertService.MaximumLookups, default)).Followed);

        var shown = V2Concerts.From(second, f.Clock.UtcNow);
        Assert.Equal((14, 0, 1, "ready"), (shown.Followed, shown.Pending, shown.NotFound, shown.Status));
        Assert.StartsWith("art_", shown.Artists[0].Artist.Id, StringComparison.Ordinal);
        Assert.Equal(0, shown.Artists[0].OtherCount);
    }

    [Fact]
    public async Task Artists_playing_nearby_come_before_those_with_dates_elsewhere()
    {
        await using var f = await Fixture.CreateAsync();
        await f.ConfigureAsync(ConcertPlace.Create("FR", "Paris", null, null, null));
        f.Respond = request => request.RequestUri!.Query.Contains("Sigur", StringComparison.Ordinal) ||
            request.RequestUri.Query.Contains("KfixtureMusic01", StringComparison.Ordinal) ? f.Default(request) : Fixture.AnyArtist(request);
        await f.Releases.FollowAsync(f.Owner, new("deezer", "a", "Artist A"));
        await f.Releases.FollowAsync(f.Owner, new("deezer", "s", "Sigur Rós"));
        var list = await f.Service.FollowedAsync(f.Owner, ConcertService.MaximumLookups, default);
        Assert.Equal(new[] { "Sigur Rós", "Artist A" }, list.Artists.Select(item => item.Artist.DisplayName));
        Assert.Equal((1, 3), (list.Artists[0].Nearby.Count, list.Artists[0].OtherCount));
        Assert.Equal((0, 1), (list.Artists[1].Nearby.Count, list.Artists[1].OtherCount));
    }

    [Fact]
    public async Task A_used_up_day_stops_every_lookup_until_the_reset_time()
    {
        await using var f = await Fixture.CreateAsync();
        await f.ConfigureAsync(Berlin);
        foreach (var name in new[] { "Artist 01", "Artist 02", "Artist 03" }) await f.Releases.FollowAsync(f.Owner, new("deezer", name, name));
        var reset = f.Clock.UtcNow.AddHours(5);
        f.Respond = _ =>
        {
            var response = Fixture.Json("""{"fault":{"faultstring":"Rate limit quota violation. Quota limit exceeded.","detail":{"errorcode":"policies.ratelimit.QuotaViolation"}}}""",
                HttpStatusCode.TooManyRequests);
            response.Headers.Add("Rate-Limit", "5000");
            response.Headers.Add("Rate-Limit-Available", "0");
            response.Headers.Add("Rate-Limit-Reset", reset.ToUnixTimeMilliseconds().ToString());
            return response;
        };
        var list = await f.Service.FollowedAsync(f.Owner, ConcertService.MaximumLookups, default);
        Assert.Equal((ConcertAvailability.Paused, (DateTimeOffset?)reset, 3), (list.Availability.Status, list.Availability.ResumesAt, list.Pending));
        // The first refusal ends the request's lookups, and nothing is asked again before the reset time.
        Assert.Single(f.Requests);
        var artist = await f.Service.ArtistAsync(f.Owner, "Artist 01", default);
        Assert.Equal((ConcertAvailability.Paused, (DateTimeOffset?)reset, ConcertArtistState.Pending), (artist.Availability.Status, artist.Availability.ResumesAt, artist.State));
        Assert.Equal(new ConcertAvailability(ConcertAvailability.Paused, reset), await f.Service.AvailabilityAsync(default));
        f.Clock.UtcNow += TimeSpan.FromHours(4);
        await f.Service.FollowedAsync(f.Owner, ConcertService.MaximumLookups, default);
        Assert.Single(f.Requests);

        f.Clock.UtcNow += TimeSpan.FromHours(1) + TimeSpan.FromSeconds(1);
        f.Respond = Fixture.AnyArtist;
        var resumed = await f.Service.FollowedAsync(f.Owner, ConcertService.MaximumLookups, default);
        Assert.Equal((ConcertAvailability.Ready, 0, 3), (resumed.Availability.Status, resumed.Pending, resumed.Artists.Count));
    }

    [Fact]
    public async Task The_last_allowed_request_of_the_day_is_answered_and_then_lookups_pause()
    {
        await using var f = await Fixture.CreateAsync();
        await f.ConfigureAsync(Berlin);
        f.Respond = request =>
        {
            var response = f.Default(request);
            response.Headers.Add("Rate-Limit-Available", request.RequestUri!.AbsolutePath.EndsWith("/events.json", StringComparison.Ordinal) ? "0" : "1");
            return response;
        };
        var answered = await f.Service.ArtistAsync(f.Owner, "Sigur Rós", default);
        Assert.Equal((ConcertAvailability.Ready, ConcertArtistState.Ready), (answered.Availability.Status, answered.State));
        // No reset time came with the answer, so the pause lasts until the next UTC day.
        var paused = await f.Service.ArtistAsync(f.Owner, "Another artist", default);
        Assert.Equal((ConcertAvailability.Paused, new DateTimeOffset(2026, 12, 16, 0, 0, 0, TimeSpan.Zero)), (paused.Availability.Status, paused.Availability.ResumesAt!.Value));
        Assert.Equal(2, f.Requests.Count);
        // What is already known is still shown while paused.
        var known = await f.Service.ArtistAsync(f.Owner, "Sigur Rós", default);
        Assert.Equal((ConcertAvailability.Paused, ConcertArtistState.Ready, 1), (known.Availability.Status, known.State, known.Nearby.Count));
    }

    [Fact]
    public async Task A_refused_key_is_not_tried_again_until_it_is_replaced()
    {
        await using var f = await Fixture.CreateAsync();
        await f.ConfigureAsync(Berlin);
        f.Respond = _ => Fixture.Json("""{"fault":{"faultstring":"Invalid ApiKey","detail":{"errorcode":"oauth.v2.InvalidApiKey"}}}""", HttpStatusCode.Unauthorized);
        Assert.Equal(ConcertAvailability.KeyRejected, (await f.Service.ArtistAsync(f.Owner, "Sigur Rós", default)).Availability.Status);
        Assert.Equal(ConcertAvailability.KeyRejected, (await f.Service.ArtistAsync(f.Owner, "Sigur Rós", default)).Availability.Status);
        Assert.Single(f.Requests);
        var settings = Assert.IsType<ConcertSettingsResponse>(Assert.IsType<OkObjectResult>(await f.Controller(f.Actor).Settings(default)).Value);
        Assert.Equal((true, ConcertAvailability.KeyRejected, (DateTimeOffset?)f.Clock.UtcNow.AddMinutes(10)), (settings.KeyConfigured, settings.Status, settings.ResumesAt));

        f.Respond = f.Default;
        var saved = Assert.IsType<ConcertSettingsResponse>(Assert.IsType<OkObjectResult>(await f.Controller(f.Actor).Configure(
            new() { ApiKey = "replacement-key", CountryCode = "DE", City = "Berlin", Revision = settings.Revision }, default)).Value);
        Assert.Equal((true, ConcertAvailability.Ready, "Berlin"), (saved.KeyConfigured, saved.Status, saved.Place!.City));
        Assert.DoesNotContain("replacement-key", JsonSerializer.Serialize(saved), StringComparison.Ordinal);
        Assert.Equal(ConcertArtistState.Ready, (await f.Service.ArtistAsync(f.Owner, "Sigur Rós", default)).State);
        Assert.Equal("replacement-key", f.Query(1)["apikey"]);
    }

    [Theory]
    [InlineData(500)]
    [InlineData(200)]
    [InlineData(0)]
    public async Task A_failed_or_unreadable_answer_is_unavailable_keeps_nothing_and_never_carries_the_key(int status)
    {
        await using var f = await Fixture.CreateAsync();
        await f.ConfigureAsync(Berlin);
        await f.Releases.FollowAsync(f.Owner, new("deezer", "1", "Sigur Rós"));
        f.Respond = request => status == 0 ? throw new HttpRequestException("Connection failed for " + request.RequestUri)
            : Fixture.Json("<html>not json</html>", (HttpStatusCode)status);
        var artist = await f.Service.ArtistAsync(f.Owner, "Sigur Rós", default);
        Assert.Equal((ConcertAvailability.Unavailable, ConcertArtistState.Pending), (artist.Availability.Status, artist.State));
        var list = await f.Service.FollowedAsync(f.Owner, ConcertService.MaximumLookups, default);
        Assert.Equal((ConcertAvailability.Unavailable, 1), (list.Availability.Status, list.Pending));
        Assert.DoesNotContain(Fixture.Key, JsonSerializer.Serialize(V2Concerts.From(artist, f.Clock.UtcNow)) +
            JsonSerializer.Serialize(V2Concerts.From(list, f.Clock.UtcNow)), StringComparison.Ordinal);
        // The next person to open the page asks again: a failure is not kept.
        f.Respond = f.Default;
        Assert.Equal(ConcertArtistState.Ready, (await f.Service.ArtistAsync(f.Owner, "Sigur Rós", default)).State);
    }

    [Fact]
    public async Task With_the_cache_switched_off_an_answer_is_still_complete()
    {
        await using var f = await Fixture.CreateAsync(new Mock<IApplicationCache>().Object);
        await f.ConfigureAsync(Berlin);
        var result = await f.Service.ArtistAsync(f.Owner, "Sigur Rós", default);
        Assert.Equal((ConcertArtistState.Ready, 1, 3), (result.State, result.Nearby.Count, result.Other.Count));
        Assert.Equal(ConcertArtistState.NotFound, (await f.Service.ArtistAsync(f.Owner, "Sigur Rós Tribute", default)).State);
        Assert.Equal(3, f.Requests.Count);
    }

    [Fact]
    public async Task Requests_leave_one_at_a_time_with_a_gap_well_under_the_allowed_rate()
    {
        Assert.True(TicketmasterClient.DefaultSpacing >= TimeSpan.FromMilliseconds(300));
        var time = new ManualTimeProvider(new DateTimeOffset(2026, 12, 15, 12, 0, 0, TimeSpan.Zero));
        var sent = 0;
        var clients = new Mock<IHttpClientFactory>();
        clients.Setup(factory => factory.CreateClient(TicketmasterClient.HttpClientName)).Returns(() => new HttpClient(new AudioMuseTests.Handler(_ =>
        {
            Interlocked.Increment(ref sent);
            return Fixture.Json(Fixture.Capture("attractions-sigur-ros"));
        })));
        var client = new TicketmasterClient(clients.Object, time, TicketmasterClient.DefaultSpacing);
        Assert.Equal(4, (await client.AttractionsAsync(Fixture.Key, "Sigur Rós", default)).Count);
        var second = client.AttractionsAsync(Fixture.Key, "Sigur Rós", default);
        var third = client.AttractionsAsync(Fixture.Key, "Sigur Rós", default);
        Assert.Equal(TicketmasterClient.DefaultSpacing, await time.NextTimerAsync());
        Assert.Equal(1, Volatile.Read(ref sent));
        time.Advance(TicketmasterClient.DefaultSpacing);
        await Task.WhenAny(second, third);
        Assert.Equal(TicketmasterClient.DefaultSpacing, await time.NextTimerAsync());
        Assert.Equal(2, Volatile.Read(ref sent));
        time.Advance(TicketmasterClient.DefaultSpacing);
        await Task.WhenAll(second, third);
        Assert.Equal(3, Volatile.Read(ref sent));
    }

    [Fact]
    public async Task The_dashboard_routes_answer_in_the_client_api_shapes()
    {
        await using var f = await Fixture.CreateAsync();
        var controller = f.Controller(f.Actor);
        var empty = Assert.IsType<V2FollowedConcerts>(Assert.IsType<OkObjectResult>(await controller.Followed(null, default)).Value);
        Assert.Equal((ConcertAvailability.NotSetUp, 0), (empty.Status, empty.Followed));
        var unset = Assert.IsType<ConcertSettingsResponse>(Assert.IsType<OkObjectResult>(await controller.Settings(default)).Value);
        Assert.Equal((false, ConcertAvailability.NotSetUp, ""), (unset.KeyConfigured, unset.Status, unset.Revision));
        Assert.IsType<BadRequestObjectResult>(await controller.Configure(new() { ApiKey = Fixture.Key, CountryCode = "Germany" }, default));
        Assert.IsType<OkObjectResult>(await controller.Configure(new() { ApiKey = Fixture.Key, CountryCode = "DE", City = "Berlin", Revision = "" }, default));
        Assert.IsType<ConflictObjectResult>(await controller.Configure(new() { CountryCode = "FR", Revision = "" }, default));
        Assert.Empty(f.Requests);

        await f.Releases.FollowAsync(f.Owner, new("deezer", "1", "Sigur Rós"));
        Assert.IsType<BadRequestObjectResult>(await controller.Followed(11, default));
        var list = Assert.IsType<V2FollowedConcerts>(Assert.IsType<OkObjectResult>(await controller.Followed(null, default)).Value);
        Assert.Equal(("ready", 1, 0, "Sigur Rós", 3), (list.Status, list.Followed, list.Pending, list.Artists[0].Artist.Name, list.Artists[0].OtherCount));
        var artist = Assert.IsType<V2ArtistConcerts>(Assert.IsType<OkObjectResult>(await controller.Artist("Sigur Rós", default)).Value);
        Assert.Equal(("ready", "EfixtureBerlin01", 3), (artist.Artist.State, Assert.Single(artist.Nearby).Id, artist.Other.Count));
        Assert.IsType<BadRequestObjectResult>(await controller.Artist(" ", default));

        var listener = f.Controller(f.Actor);
        var place = Assert.IsType<V2ConcertPlaces>(Assert.IsType<OkObjectResult>(await listener.SetPlace(new("fr", "Paris"), default)).Value);
        Assert.Equal(("Berlin", "Paris", "FR"), (place.Household!.City, place.Personal!.City, place.Personal.CountryCode));
        Assert.IsType<BadRequestObjectResult>(await listener.SetPlace(new("FR", "Paris", 48.85, 2.35), default));
        Assert.Null(Assert.IsType<V2ConcertPlaces>(Assert.IsType<OkObjectResult>(await listener.ClearPlace(default)).Value).Personal);
        Assert.Equal("Berlin", Assert.IsType<V2ConcertPlaces>(Assert.IsType<OkObjectResult>(await listener.Place(default)).Value).Household!.City);
    }

    internal sealed class Fixture : IAsyncDisposable
    {
        internal const string Key = "private-ticket-key";
        private readonly SqliteTestDatabase _database;
        internal AudioMuseTests.Factory Factory { get; }
        internal TestClock Clock { get; }
        internal ConcertSettings Settings { get; }
        internal NewReleasesService Releases { get; }
        internal ConcertService Service { get; }
        internal AdminAuthSession Actor { get; }
        internal Guid Owner => Actor.AllstarrUserId!.Value;
        internal Guid Second { get; }
        internal List<Uri> Requests { get; } = [];
        internal Func<HttpRequestMessage, HttpResponseMessage> Respond { get; set; }

        private Fixture(SqliteTestDatabase database, AudioMuseTests.Factory factory, EncryptedSecretStore secrets, TestClock clock, AdminAuthSession actor, Guid second,
            IApplicationCache? cache)
        {
            (_database, Factory, Clock, Actor, Second) = (database, factory, clock, actor, second);
            Respond = Default;
            var durable = new DurableRuntimeSettingsService(factory, new ConfigurationManager(), clock, new RuntimeSettingsChangeSignal());
            Settings = new(factory, durable, secrets, clock);
            Releases = new(factory, clock, new Mock<IProviderRouter>().Object, durable);
            var clients = new Mock<IHttpClientFactory>();
            clients.Setup(item => item.CreateClient(TicketmasterClient.HttpClientName)).Returns(() => new HttpClient(new AudioMuseTests.Handler(request =>
            {
                lock (Requests) Requests.Add(request.RequestUri!);
                Assert.Equal(HttpMethod.Get, request.Method);
                return Respond(request);
            })));
            Service = new(Settings, new TicketmasterClient(clients.Object, clock, TimeSpan.Zero), Releases, cache ?? new MemoryApplicationCache(clock), clock);
        }

        internal static async Task<Fixture> CreateAsync(IApplicationCache? cache = null)
        {
            var database = await SqliteTestDatabase.CreateAsync();
            var factory = new AudioMuseTests.Factory(database.Options);
            var options = new SecretStoreOptions { KeyRingPath = Path.Combine(database.StorageOptions.DataDirectory, "keyring.json") };
            var ring = new FileSecretKeyRingProvider(options);
            await ring.CreateIfMissingAsync(false);
            var clock = new TestClock();
            var actor = new AdminAuthSession
            {
                SessionId = "fixture",
                UserId = "listener",
                UserName = "Listener",
                AllstarrUserId = Guid.NewGuid(),
                IsAdministrator = true,
                BackendType = "Jellyfin",
                BackendInstanceId = "primary",
                JellyfinAccessToken = "",
                ExpiresAtUtc = DateTime.UtcNow.AddHours(1)
            };
            var second = Guid.NewGuid();
            await using var db = factory.CreateDbContext();
            foreach (var (id, principal, admin) in new[] { (actor.AllstarrUserId.Value, "listener", true), (second, "second", false) })
                db.Users.Add(new UserRecord
                {
                    Id = id,
                    BackendType = "jellyfin",
                    BackendInstanceId = "primary",
                    BackendPrincipalId = principal,
                    Enabled = true,
                    IsAdmin = admin,
                    DisplayName = principal,
                    CreatedAt = clock.UtcNow,
                    UpdatedAt = clock.UtcNow
                });
            await db.SaveChangesAsync();
            return new(database, factory, new(factory, ring, options, clock), clock, actor, second, cache);
        }

        internal async Task ConfigureAsync(ConcertPlace place) => await Settings.ApplyAsync(Actor,
            new(Key, place.CountryCode, place.City, place.Latitude, place.Longitude, place.RadiusKm, (await Settings.GetAsync(default)).Revision), default);

        internal ConcertsAdminController Controller(AdminAuthSession session)
        {
            var http = new DefaultHttpContext();
            http.Items[AdminAuthSessionService.HttpContextSessionItemKey] = session;
            return new(Service, Settings, Clock) { ControllerContext = new() { HttpContext = http } };
        }

        internal System.Collections.Specialized.NameValueCollection Query(int index) => HttpUtility.ParseQueryString(Requests[index].Query);

        internal HttpResponseMessage Default(HttpRequestMessage request) =>
            request.RequestUri!.AbsolutePath.EndsWith("/attractions.json", StringComparison.Ordinal) ? Json(Capture("attractions-sigur-ros"))
            : request.RequestUri.AbsolutePath.EndsWith("/events.json", StringComparison.Ordinal) ? Json(Capture("events-sigur-ros"))
            : Json("{}", HttpStatusCode.NotFound);

        /// <summary>Every name but "Nobody" is a music artist with one date in Berlin.</summary>
        internal static HttpResponseMessage AnyArtist(HttpRequestMessage request)
        {
            var query = HttpUtility.ParseQueryString(request.RequestUri!.Query);
            if (request.RequestUri.AbsolutePath.EndsWith("/attractions.json", StringComparison.Ordinal))
            {
                var name = query["keyword"]!;
                return Json(name == "Nobody" ? """{"page":{"size":20,"totalElements":0,"totalPages":0,"number":0}}""" : JsonSerializer.Serialize(new
                {
                    _embedded = new
                    {
                        attractions = new[]
                        {
                            new { id = "K" + Convert.ToHexString(Encoding.UTF8.GetBytes(name)), name, classifications = new[] { new { primary = true, segment = new { name = "Music" } } } }
                        }
                    }
                }));
            }
            var id = query["attractionId"]!;
            return Json(JsonSerializer.Serialize(new
            {
                _embedded = new
                {
                    events = new[]
                    {
                        new
                        {
                            id = "E" + id,
                            name = "Concert",
                            url = "https://www.ticketmaster.example/event/E" + id,
                            dates = new { start = new { localDate = "2027-05-01", localTime = "20:00:00", dateTime = "2027-05-01T18:00:00Z" }, status = new { code = "onsale" } },
                            _embedded = new { venues = new[] { new { name = "Fixture Halle", city = new { name = "Berlin" }, country = new { countryCode = "DE" } } } }
                        }
                    }
                },
                page = new { size = 100, totalElements = 1, totalPages = 1, number = 0 }
            }));
        }

        internal static string Capture(string name) => File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Ticketmaster", name + ".json"));
        internal static HttpResponseMessage Json(string json, HttpStatusCode code = HttpStatusCode.OK) =>
            new(code) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
        public ValueTask DisposeAsync() => _database.DisposeAsync();
    }

    internal sealed class TestClock : TimeProvider, IPlatformClock
    {
        public DateTimeOffset UtcNow { get; set; } = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => UtcNow;
    }
}
