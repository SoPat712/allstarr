using System.Text.Json;
using allstarr.Core.NewReleases;
using allstarr.Providers.MusicBrainz;
using Microsoft.EntityFrameworkCore;
using Moq;

namespace allstarr.Tests;

public sealed partial class NewReleasesTests
{
    private static string Mbid(int index) => new Guid(index, 0, 0, new byte[8]).ToString("D");

    private static MusicBrainzReleaseGroup Group(string id, string title, string artistMbid, string date, string type = "Album",
        params string[] secondary) => new()
        {
            Id = id,
            Title = title,
            PrimaryType = type,
            SecondaryTypes = secondary.ToList(),
            FirstReleaseDate = date,
            ArtistCredit = [new() { Name = "Artist " + artistMbid[..4], Artist = new() { Id = artistMbid, Name = "Artist" } }]
        };

    private Task FollowWithMbid(Guid owner, int index) => _service.FollowAsync(owner, new("deezer", "a" + index, "Artist " + index,
        LibraryArtistId: "library-" + index, LibraryMusicBrainzArtistId: Mbid(index)));

    [Fact]
    public async Task Announced_releases_come_from_one_musicbrainz_query_per_forty_followed_artists_once_a_day()
    {
        var queries = new List<string>();
        var musicBrainz = new Mock<IMusicBrainzCatalogClient>();
        musicBrainz.Setup(item => item.SearchReleaseGroupsAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string query, int _, CancellationToken _) =>
            {
                queries.Add(query);
                return new MusicBrainzReleaseGroupSearchResponse
                {
                    Count = 4,
                    ReleaseGroups = query.Contains(Mbid(1)) ?
                    [
                        Group("10000000-0000-0000-0000-000000000001", "Next Album", Mbid(1), "2026-12-01"),
                        Group("10000000-0000-0000-0000-000000000002", "Some Year", Mbid(1), "2027"),
                        Group("10000000-0000-0000-0000-000000000003", "Next Album (Live)", Mbid(1), "2026-12-02", "Album", "Live"),
                        Group("10000000-0000-0000-0000-000000000004", "Someone Else", Mbid(99), "2026-12-03")
                    ] : []
                };
            });
        _service = new(_factory, _clock, _router.Object, _settings.Object, musicBrainz: musicBrainz.Object);
        for (var index = 1; index <= 41; index++) await FollowWithMbid(_first, index);

        await _service.RefreshUpcomingAsync(_first);
        await _service.RefreshUpcomingAsync(_first);
        Assert.Equal(2, queries.Count);
        Assert.All(queries, query => Assert.Contains("firstreleasedate:[2026-10-29 TO 2027-01-26]", query));
        Assert.Equal(40, Enumerable.Range(1, 41).Count(index => queries[0].Contains(Mbid(index))));
        var upcoming = Assert.Single((await _service.ReadAsync(_first)).Upcoming);
        Assert.Equal(("Next Album", "2026-12-01", "day", "album", "musicbrainz"),
            (upcoming.Title, upcoming.ReleaseDate, upcoming.DatePrecision, upcoming.Type, upcoming.Source));
        Assert.Equal("10000000-0000-0000-0000-000000000001", upcoming.MusicBrainzReleaseGroupId);
    }

    [Fact]
    public async Task An_unanswered_musicbrainz_check_keeps_the_upcoming_list_it_had()
    {
        var down = false;
        var musicBrainz = new Mock<IMusicBrainzCatalogClient>();
        musicBrainz.Setup(item => item.SearchReleaseGroupsAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .Returns((string _, int _, CancellationToken _) => down
                ? throw new MusicBrainzLookupException("catalog_source_temporarily_unavailable", "Unavailable.", true)
                : Task.FromResult<MusicBrainzReleaseGroupSearchResponse?>(new() { Count = 1, ReleaseGroups = [Group("10000000-0000-0000-0000-000000000001", "Next Album", Mbid(1), "2026-12-01")] }));
        _service = new(_factory, _clock, _router.Object, _settings.Object, musicBrainz: musicBrainz.Object);
        await FollowWithMbid(_first, 1);
        await _service.RefreshUpcomingAsync(_first);
        down = true;
        _clock.UtcNow += TimeSpan.FromDays(1);
        await _service.RefreshUpcomingAsync(_first);
        Assert.Equal("Next Album", Assert.Single((await _service.ReadAsync(_first)).Upcoming).Title);
    }

    [Fact]
    public async Task A_service_release_with_a_future_date_is_upcoming_and_a_pre_add_adds_it_on_release_day()
    {
        _service = RuleService();
        await Follow(_first);
        _albums = [Titled("next", "Next Album", "album", "2026-11-05")];
        await Poll(_first);
        var inbox = await _service.ReadAsync(_first);
        Assert.Empty(inbox.Entries);
        var upcoming = Assert.Single(inbox.Upcoming);
        Assert.Equal(("deezer", "next", false), (upcoming.ProviderId!, upcoming.AlbumId!, upcoming.PreAdded));
        Assert.Null(await _service.PreAddAsync(_first, "unknown", true));
        Assert.True((await _service.PreAddAsync(_first, upcoming.Id, true))!.PreAdded);
        Assert.True(Assert.Single((await _service.ReadAsync(_first)).Upcoming).PreAdded);
        await using (var db = _factory.CreateDbContext()) Assert.Empty(await db.Jobs.Where(item => item.Type == ReleaseAdditionJob.Type).ToArrayAsync());

        _clock.UtcNow = new(2026, 11, 6, 12, 0, 0, TimeSpan.Zero);
        await Poll(_first);
        Assert.Empty((await _service.ReadAsync(_first)).Upcoming);
        await using (var db = _factory.CreateDbContext())
        {
            var job = Assert.Single(await db.Jobs.Where(item => item.Type == ReleaseAdditionJob.Type).ToArrayAsync());
            Assert.Equal("next", JsonSerializer.Deserialize<ReleaseNotice>(job.PayloadJson)!.AlbumId);
        }
        Assert.Null(await _service.PreAddAsync(_first, upcoming.Id, false));
    }

    [Fact]
    public async Task A_long_title_in_the_calendar_continues_on_the_next_line_without_cutting_a_character()
    {
        await Follow(_first);
        var title = string.Concat(Enumerable.Repeat("夜に駆ける🎧", 12));
        _albums = [Titled("long", title, "single", "2026-11-05")];
        await Poll(_first);

        var feed = await _service.CalendarAsync(await _service.CalendarTokenAsync(_first, false));

        Assert.All(feed!.Split("\r\n"), line => Assert.InRange(System.Text.Encoding.UTF8.GetByteCount(line), 0, 75));
        Assert.Contains("SUMMARY:Artist – " + title + "\r\n", feed.Replace("\r\n ", "", StringComparison.Ordinal));
    }

    [Fact]
    public async Task The_calendar_feed_lists_releases_with_a_known_day_at_a_private_address_that_can_be_reset()
    {
        await Follow(_first);
        _albums = [Titled("out", "Out Now, Finally", "album", "2026-10-20"), Titled("soon", "Soon", "single", "2026-11-05"),
            Titled("month", "Some Month", "album", "2026-12")];
        await Poll(_first);
        var token = await _service.CalendarTokenAsync(_first, false);
        Assert.Equal(token, await _service.CalendarTokenAsync(_first, false));
        Assert.True(token.Length >= 40);
        var feed = await _service.CalendarAsync(token);
        Assert.NotNull(feed);
        Assert.StartsWith("BEGIN:VCALENDAR\r\n", feed);
        Assert.Contains("SUMMARY:Artist – Out Now\\, Finally\r\n", feed);
        Assert.Contains("DTSTART;VALUE=DATE:20261105\r\n", feed);
        Assert.DoesNotContain("Some Month", feed);
        Assert.Equal(2, feed!.Split("BEGIN:VEVENT").Length - 1);
        Assert.Null(await _service.CalendarAsync(await _service.CalendarTokenAsync(_second, false) + "x"));

        var address = await _service.CalendarAddressAsync(_first, true, "https://music.example.test");
        Assert.Null(await _service.CalendarAsync(token));
        Assert.StartsWith("/allstarr/v1/calendar/", address.Path);
        Assert.Equal("https://music.example.test" + address.Path, address.Url);
        Assert.NotNull(await _service.CalendarAsync(address.Path["/allstarr/v1/calendar/".Length..^".ics".Length]));
        Assert.Null(await _service.CalendarAsync("not a token"));
    }
}
