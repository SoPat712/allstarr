using System.Data.Common;
using System.Net;
using System.Text.Json;
using allstarr.Core.Favorites;
using allstarr.Core.Identity;
using allstarr.Core.Jobs;
using allstarr.Core.Operations;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Moq;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    private sealed record SortedFavorite(string Id, string Title, string? AlbumArtist, string Artist, string? Album);

    private static readonly SortedFavorite[] LibraryFavorites =
    [
        new("lib-01", "The Zoo", "The Beatles", "The Beatles", "Abbey Road"),
        new("lib-02", "yellow", "Coldplay", "Coldplay", "Parachutes"),
        new("lib-03", "Alpha", "ABBA", "ABBA", "Gold"),
        new("lib-04", "Echo", null, "Zed", "Zulu"),
        new("lib-05", "Track 10", "Mono", "Mono", "Numbers"),
        new("lib-06", "Track 2", "Mono", "Mono", "Numbers"),
        new("lib-07", "Same", "Beatles", "Beatles", "Help"),
        new("lib-08", "An Island", "Bjork", "Bjork", "Debut"),
        new("lib-09", "  spaced  ", "Coldplay", "Coldplay", "X&Y"),
        new("lib-10", "Mango", "a-ha", "a-ha", "Hunting"),
        new("lib-11", "Bravo", "The Beatles", "The Beatles", "Help"),
        new("lib-12", "Delta", "Abba", "Abba", "Arrival"),
        new("lib-13", "Kilo", "Muse", "Muse", "Origin"),
        new("lib-14", "Oscar", "Muse", "Muse", "Absolution"),
        new("lib-15", "Quebec", "Zed", "Zed", null)
    ];

    private static readonly SortedFavorite[] StreamedFavorites =
    [
        new("ext-deezer-song-saved", "Same", null, "Beatles", "Help"),
        new("ext-deezer-song-s01", "A Yellow Day", null, "Coldplay", "Parachutes"),
        new("ext-deezer-song-s02", "Charlie", "The Beatles", "Ringo", "Abbey Road"),
        new("ext-deezer-song-s03", "the zoo", null, "ABBA", "Gold"),
        new("ext-deezer-song-s04", "Foxtrot", null, "Zed", "Zulu"),
        new("ext-deezer-song-s05", "Golf", null, "Muse", "Origin"),
        new("ext-deezer-song-s06", "Hotel", null, "Bjork", null),
        new("ext-deezer-song-s07", "India", null, "a-ha", "Hunting"),
        new("ext-deezer-song-s08", "Juliet", null, "Mono", "Numbers"),
        new("ext-deezer-song-s09", "Lima", "Various Artists", "Muse", "Compilation")
    ];

    [Theory]
    [Trait("Lane", "ReleaseCritical")]
    [InlineData("SortName", "Ascending")]
    [InlineData("SortName", "Descending")]
    [InlineData("Name", "Ascending")]
    [InlineData("AlbumArtist,Album,SortName", "Ascending")]
    [InlineData("AlbumArtist,Album,SortName", "Descending")]
    [InlineData("Artist", "Ascending")]
    [InlineData("Album", "Ascending")]
    [InlineData("Album", "Descending")]
    public async Task JellyfinFavoriteMergedSortsWalkEveryItemOnceInKeyOrder(string sortBy, string sortOrder)
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        var storage = new FavoriteViewFactory(database.Options);
        await SeedSortedFavoritesAsync(storage);
        var observed = new List<Dictionary<string, string>>();
        using var factory = new ProtocolFactory("Jellyfin", request =>
        {
            if (request.RequestUri!.AbsolutePath == "/Users/Me")
                return Json(200, """{"Id":"user-1","Name":"Fixture user","Policy":{"IsAdministrator":false}}""");
            var query = QueryHelpers.ParseQuery(request.RequestUri.Query).ToDictionary(pair => pair.Key, pair => pair.Value.ToString());
            if (request.RequestUri.AbsolutePath == "/Items") observed.Add(query);
            // The media server's own order differs from the key on purpose.
            var skip = int.Parse(query.GetValueOrDefault("StartIndex") ?? "0");
            var take = int.Parse(query.GetValueOrDefault("Limit") ?? "100");
            var rows = Enumerable.Reverse(LibraryFavorites).Skip(skip).Take(take).Select(LibraryRow);
            return Json(200, JsonSerializer.Serialize(new { Items = rows, TotalRecordCount = LibraryFavorites.Length, StartIndex = skip }));
        }, services => ConfigureFavoriteViews(services, storage, new Mock<IProtocolProviderGateway>(MockBehavior.Strict).Object));
        using var client = factory.CreateClient();

        var walked = new List<string>();
        for (var start = 0; start < 25; start += 7)
        {
            using var response = await client.GetAsync(
                $"/Items?ApiKey=fixture&IsFavorite=true&IncludeItemTypes=Audio&Recursive=true&SortBy={sortBy}&SortOrder={sortOrder}&StartIndex={start}&Limit=7");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.Equal(25, document.RootElement.GetProperty("TotalRecordCount").GetInt32());
            Assert.Equal(start, document.RootElement.GetProperty("StartIndex").GetInt32());
            var page = document.RootElement.GetProperty("Items").EnumerateArray().Select(item => item.GetProperty("Id").GetString()!).ToArray();
            Assert.Equal(Math.Min(7, 25 - start), page.Length);
            walked.AddRange(page);
        }

        Assert.Equal(25, walked.Distinct(StringComparer.Ordinal).Count());
        Assert.Equal(ExpectedFavoriteOrder(sortBy.Split(',')[0], sortOrder == "Descending"), walked);
        Assert.All(observed, query =>
        {
            Assert.Equal("0", query["StartIndex"]);
            Assert.Equal(allstarr.Controllers.JellyfinController.MergedFavoriteSortLimit.ToString(System.Globalization.CultureInfo.InvariantCulture), query["Limit"]);
        });
    }

    [Fact]
    [Trait("Lane", "ReleaseCritical")]
    public async Task JellyfinFavoriteTitleSortFilesLeadingArticlesTogetherForBothKinds()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        var storage = new FavoriteViewFactory(database.Options);
        await SeedSortedFavoritesAsync(storage);
        using var factory = SortedFavoriteBackend(storage);
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/Items?ApiKey=fixture&IsFavorite=true&IncludeItemTypes=Audio&SortBy=SortName&SortOrder=Ascending&StartIndex=0&Limit=25");

        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var ids = document.RootElement.GetProperty("Items").EnumerateArray().Select(item => item.GetProperty("Id").GetString()).ToList();
        // "A Yellow Day" files under Y right after the library's "yellow"; "The Zoo" and "the zoo" sit together at the end.
        Assert.Equal(ids.IndexOf("lib-02") + 1, ids.IndexOf("ext-deezer-song-s01"));
        Assert.Equal(new[] { "ext-deezer-song-s03", "lib-01" }, ids.TakeLast(2));
        // Equal keys break by id, the same on every request.
        Assert.Equal(ids.IndexOf("ext-deezer-song-saved") + 1, ids.IndexOf("lib-07"));
    }

    [Fact]
    [Trait("Lane", "ReleaseCritical")]
    public async Task JellyfinFavoriteReadsWithoutStreamedHeartsPassTheMediaServerPageThroughUntouched()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        var storage = new FavoriteViewFactory(database.Options);
        await SeedFavoriteListenerAsync(storage);
        const string native = """{"Items":[{"Id":"lib-09","Name":"Zed","Type":"Audio","SortName":"0001 - zed","future":7},{"Id":"lib-04","Name":"Alpha","Type":"Audio"}],"TotalRecordCount":40,"StartIndex":7,"future":9}""";
        var observed = new List<Dictionary<string, string>>();
        using var factory = new ProtocolFactory("Jellyfin", request =>
        {
            if (request.RequestUri!.AbsolutePath == "/Users/Me")
                return Json(200, """{"Id":"user-1","Name":"Fixture user","Policy":{"IsAdministrator":false}}""");
            if (request.RequestUri.AbsolutePath == "/Items")
                observed.Add(QueryHelpers.ParseQuery(request.RequestUri.Query).ToDictionary(pair => pair.Key, pair => pair.Value.ToString()));
            return Json(200, native);
        }, services => ConfigureFavoriteViews(services, storage, new Mock<IProtocolProviderGateway>(MockBehavior.Strict).Object));
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(
            "/Items?ApiKey=fixture&IsFavorite=true&IncludeItemTypes=Audio&Recursive=true&SortBy=AlbumArtist,Album,SortName&SortOrder=Descending&StartIndex=7&Limit=7&Fields=SortName");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(native, await response.Content.ReadAsStringAsync());
        var query = Assert.Single(observed);
        Assert.Equal("AlbumArtist,Album,SortName", query["SortBy"]);
        Assert.Equal("Descending", query["SortOrder"]);
        Assert.Equal("7", query["StartIndex"]);
        Assert.Equal("7", query["Limit"]);
        Assert.Equal("SortName", query["Fields"]);
    }

    [Fact]
    [Trait("Lane", "ReleaseCritical")]
    public async Task JellyfinFavoriteRowsCarryTheRecordedHeartTimeOrNone()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        var storage = new FavoriteViewFactory(database.Options);
        await SeedSortedFavoritesAsync(storage);
        var streamedAt = new DateTimeOffset(2026, 3, 4, 5, 6, 7, TimeSpan.FromHours(2));
        var libraryAt = new DateTimeOffset(2026, 1, 2, 3, 4, 5, TimeSpan.Zero);
        await RecordSortedHeartAsync(storage, "lib-02", libraryAt);
        await using (var db = storage.CreateDbContext())
            await db.Set<FavoriteEventRecord>().Where(item => item.ItemId == "ext-deezer-song-s01")
                .ExecuteUpdateAsync(update => update.SetProperty(item => item.CreatedAt, streamedAt));
        using var factory = SortedFavoriteBackend(storage);
        using var client = factory.CreateClient();

        foreach (var sort in new[] { "&SortBy=SortName", "&SortBy=DateCreated", "" })
        {
            using var response = await client.GetAsync($"/Items?ApiKey=fixture&IsFavorite=true&IncludeItemTypes=Audio{sort}&StartIndex=0&Limit=25");
            using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var items = document.RootElement.GetProperty("Items").EnumerateArray()
                .ToDictionary(item => item.GetProperty("Id").GetString()!, item => item);
            Assert.Equal(25, items.Count);
            Assert.Equal("2026-03-04T03:06:07.0000000Z", items["ext-deezer-song-s01"].GetProperty("AllstarrFavoritedAt").GetString());
            Assert.Equal("2026-01-02T03:04:05.0000000Z", items["lib-02"].GetProperty("AllstarrFavoritedAt").GetString());
            Assert.False(items["lib-03"].TryGetProperty("AllstarrFavoritedAt", out _));
            Assert.All(StreamedFavorites, item => Assert.True(items[item.Id].TryGetProperty("AllstarrFavoritedAt", out _)));
        }
    }

    [Fact]
    [Trait("Lane", "ReleaseCritical")]
    public async Task JellyfinFavoriteReadsWithoutStreamedHeartsStillShowLibraryHeartTimes()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        var storage = new FavoriteViewFactory(database.Options);
        await SeedFavoriteListenerAsync(storage);
        await RecordSortedHeartAsync(storage, "lib-04", new DateTimeOffset(2026, 5, 6, 7, 8, 9, TimeSpan.Zero));
        const string native = """{"Items":[{"Id":"lib-09","Name":"Zed","Type":"Audio","future":7},{"Id":"lib-04","Name":"Alpha","Type":"Audio"}],"TotalRecordCount":40,"StartIndex":7}""";
        using var factory = new ProtocolFactory("Jellyfin", request => request.RequestUri!.AbsolutePath == "/Users/Me"
            ? Json(200, """{"Id":"user-1","Name":"Fixture user","Policy":{"IsAdministrator":false}}""") : Json(200, native),
            services => ConfigureFavoriteViews(services, storage, new Mock<IProtocolProviderGateway>(MockBehavior.Strict).Object));
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/Items?ApiKey=fixture&IsFavorite=true&IncludeItemTypes=Audio&SortBy=SortName&StartIndex=7&Limit=7");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("""{"Items":[{"Id":"lib-09","Name":"Zed","Type":"Audio","future":7},{"Id":"lib-04","Name":"Alpha","Type":"Audio","AllstarrFavoritedAt":"2026-05-06T07:08:09.0000000Z"}],"TotalRecordCount":40,"StartIndex":7}""",
            await response.Content.ReadAsStringAsync());
    }

    [Fact]
    [Trait("Lane", "ReleaseCritical")]
    public async Task FavoriteHeartTimesAreReadInOneQueryForAllRows()
    {
        await using var database = await SqliteTestDatabase.CreateAsync();
        var storage = new FavoriteViewFactory(database.Options);
        await SeedFavoriteListenerAsync(storage);
        var at = new DateTimeOffset(2026, 2, 3, 4, 5, 6, TimeSpan.Zero);
        foreach (var id in new[] { "lib-01", "lib-02", "lib-03" }) await RecordSortedHeartAsync(storage, id, at);
        await RecordSortedHeartAsync(storage, "lib-04", at);
        await RecordSortedHeartAsync(storage, "lib-04", at.AddDays(1), FavoriteOperation.Unfavorite);
        var counter = new CommandCounter();
        var counted = new FavoriteViewFactory(new DbContextOptionsBuilder<AllstarrDbContext>(database.Options).AddInterceptors(counter).Options);
        var execution = new ProtocolExecutionContext(ProtocolKind.Jellyfin, "primary", "user-1",
            new AllstarrPrincipal(FavoriteViewer, "jellyfin", "primary", "user-1", "Favorite viewer", false),
            "favorite-times", DateTimeOffset.UtcNow.AddMinutes(1), default);

        var times = await new FavoriteViewReader(counted).ReadHeartTimesAsync(execution,
            ["lib-01", "lib-02", "lib-03", "lib-04", "lib-05", "lib-01"]);

        Assert.Equal(1, counter.Count);
        Assert.Equal(new[] { "lib-01", "lib-02", "lib-03" }, times.Keys.Order(StringComparer.Ordinal));
        Assert.All(times.Values, value => Assert.Equal(at, value));
    }

    private sealed class CommandCounter : DbCommandInterceptor
    {
        public int Count;

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Interlocked.Increment(ref Count);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    private static string[] ExpectedFavoriteOrder(string firstKey, bool descending)
    {
        // Written independently of the server: trim, drop one leading English article, compare upper-case text by code point.
        static string Key(string? value)
        {
            var text = (value ?? string.Empty).Trim();
            foreach (var article in new[] { "the ", "an ", "a " })
                if (text.Length > article.Length && text.StartsWith(article, StringComparison.OrdinalIgnoreCase))
                {
                    text = text[article.Length..].TrimStart();
                    break;
                }
            return text.ToUpperInvariant();
        }
        string[] Keys(SortedFavorite item) => firstKey switch
        {
            "SortName" or "Name" => [Key(item.Title)],
            "Album" => [Key(item.Album), Key(item.Title)],
            _ => [Key(item.AlbumArtist ?? item.Artist), Key(item.Album), Key(item.Title)]
        };
        var ordered = LibraryFavorites.Concat(StreamedFavorites)
            .Select(item => (item.Id, Keys: string.Join('\u0001', Keys(item))))
            .OrderBy(item => item.Keys, StringComparer.Ordinal).ThenBy(item => item.Id, StringComparer.Ordinal)
            .Select(item => item.Id).ToArray();
        return descending ? Enumerable.Reverse(ordered).ToArray() : ordered;
    }

    private static object LibraryRow(SortedFavorite item) =>
        new { item.Id, Name = item.Title, Type = "Audio", item.AlbumArtist, Artists = new[] { item.Artist }, item.Album };

    private static ProtocolFactory SortedFavoriteBackend(FavoriteViewFactory storage) => new("Jellyfin", request =>
    {
        if (request.RequestUri!.AbsolutePath == "/Users/Me")
            return Json(200, """{"Id":"user-1","Name":"Fixture user","Policy":{"IsAdministrator":false}}""");
        var query = QueryHelpers.ParseQuery(request.RequestUri.Query);
        var skip = int.Parse(query.GetValueOrDefault("StartIndex").ToString() is { Length: > 0 } s ? s : "0");
        var take = int.Parse(query.GetValueOrDefault("Limit").ToString() is { Length: > 0 } l ? l : "100");
        var rows = LibraryFavorites.Skip(skip).Take(take).Select(LibraryRow);
        return Json(200, JsonSerializer.Serialize(new { Items = rows, TotalRecordCount = LibraryFavorites.Length, StartIndex = skip }));
    }, services => ConfigureFavoriteViews(services, storage, new Mock<IProtocolProviderGateway>(MockBehavior.Strict).Object));

    private static async Task SeedSortedFavoritesAsync(FavoriteViewFactory storage)
    {
        await SeedFavoriteViewsAsync(storage, "jellyfin");
        foreach (var item in StreamedFavorites.Skip(1))
            await RecordSortedHeartAsync(storage, item.Id, DateTimeOffset.UtcNow);
        await using var db = storage.CreateDbContext();
        foreach (var item in StreamedFavorites)
        {
            var display = JsonSerializer.Serialize(new
            {
                version = 1,
                itemId = item.Id,
                kind = "song",
                title = item.Title,
                artists = new[] { item.Artist },
                album = item.Album,
                albumArtists = item.AlbumArtist == null ? Array.Empty<string>() : [item.AlbumArtist]
            });
            await db.Set<FavoriteStateRecord>().Where(state => state.ItemId == item.Id)
                .ExecuteUpdateAsync(update => update.SetProperty(state => state.DisplayMetadataJson, display));
        }
    }

    private static async Task SeedFavoriteListenerAsync(FavoriteViewFactory storage)
    {
        var now = DateTimeOffset.UtcNow;
        await using var db = storage.CreateDbContext();
        db.Users.Add(new()
        {
            Id = FavoriteViewer,
            BackendType = "jellyfin",
            BackendInstanceId = "primary",
            BackendPrincipalId = "user-1",
            DisplayName = "Favorite viewer",
            Enabled = true,
            CreatedAt = now,
            UpdatedAt = now
        });
        await db.SaveChangesAsync();
    }

    private static async Task RecordSortedHeartAsync(FavoriteViewFactory storage, string itemId, DateTimeOffset at,
        FavoriteOperation operation = FavoriteOperation.Favorite)
    {
        var options = new DurableJobOptions();
        var clock = new SystemPlatformClock();
        var pipeline = new FavoriteActionPipeline(storage, new DurableJobQueue(storage, options, new JobPayloadPolicy(options), clock), clock);
        var execution = new ProtocolExecutionContext(ProtocolKind.Jellyfin, "primary", "user-1",
            new AllstarrPrincipal(FavoriteViewer, "jellyfin", "primary", "user-1", "Favorite viewer", false),
            "sorted-favorites", DateTimeOffset.UtcNow.AddMinutes(5), default);
        var receipt = await pipeline.RecordAsync(new(execution, itemId, operation, $"{operation}-{at:O}"));
        await using var db = storage.CreateDbContext();
        await db.Set<FavoriteEventRecord>().Where(item => item.Id == receipt.EventId)
            .ExecuteUpdateAsync(update => update.SetProperty(item => item.CreatedAt, at));
    }
}
