using Moq;
using System.Data.Common;
using allstarr.Core.ClientApiV2;
using allstarr.Core.Identity;
using allstarr.Core.Intelligence;
using allstarr.Core.Matching;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    [Fact]
    public async Task ClientApi_EmptyHistoryDoesNotResolveLibraryCopies()
    {
        var library = new Mock<ILibraryIndexService>(MockBehavior.Strict);
        using var factory = ClientDetailsFactory(_ => Json(200, """{"Id":"listener"}"""), services =>
        {
            services.RemoveAll<ILibraryIndexService>();
            services.AddSingleton(library.Object);
        });
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Add("X-Emby-Token", "listener-token");
        using var response = await client.GetAsync("/allstarr/v1/me/history");
        response.EnsureSuccessStatusCode();
        using var page = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Empty(page.RootElement.GetProperty("plays").EnumerateArray());
        Assert.Equal(System.Text.Json.JsonValueKind.Null, page.RootElement.GetProperty("next").ValueKind);
        library.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task ClientApi_ListeningStatsWarmReadUsesOneHistoryStampQuery()
    {
        var reads = new StatsStampReads();
        using var factory = ClientMeFactory(configure: services =>
        {
            services.RemoveAll<IDbContextFactory<AllstarrDbContext>>();
            services.AddSingleton<IDbContextFactory<AllstarrDbContext>>(provider => new AdminAuthTestDbContextFactory(
                new DbContextOptionsBuilder<AllstarrDbContext>(provider.GetRequiredService<DbContextOptions<AllstarrDbContext>>())
                    .AddInterceptors(reads).Options));
        });
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Add("X-Emby-Token", "listener-token");
        using var first = await client.GetAsync("/allstarr/v1/me/stats?period=30d&timeZoneId=UTC");
        first.EnsureSuccessStatusCode();
        reads.Count = 0;
        using var second = await client.GetAsync("/allstarr/v1/me/stats?period=30d&timeZoneId=UTC");
        second.EnsureSuccessStatusCode();
        Assert.Equal(await first.Content.ReadAsStringAsync(), await second.Content.ReadAsStringAsync());
        Assert.Equal(1, reads.Count);
    }

    [Fact]
    public async Task ClientApiV2_WarmStatsReadsStayBoundedBeforeAndAfterAPlay()
    {
        var reads = new DatabaseReads();
        var libraryReads = 0;
        using var factory = ClientDetailsFactory(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/Users/Me") return Json(200, """{"Id":"listener"}""");
            if (path != "/Users/listener/Items") return Json(200, """{"Items":[]}""");
            Interlocked.Increment(ref libraryReads);
            // Songs moved or removed since they were played are no longer returned.
            var ids = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(request.RequestUri.Query)["ids"].ToString()
                .Split(',', StringSplitOptions.RemoveEmptyEntries).Where(id => id.StartsWith("native", StringComparison.Ordinal));
            return Json(200, System.Text.Json.JsonSerializer.Serialize(new
            {
                Items = ids.Select(id => new
                {
                    Id = id,
                    Type = "Audio",
                    Name = "Library " + id,
                    Album = "Library album",
                    AlbumId = "album1",
                    ArtistItems = new[] { new { Name = "Library artist", Id = "artist1" } }
                })
            }));
        }, services =>
        {
            services.RemoveAll<IDbContextFactory<AllstarrDbContext>>();
            services.AddSingleton<IDbContextFactory<AllstarrDbContext>>(provider => new AdminAuthTestDbContextFactory(
                new DbContextOptionsBuilder<AllstarrDbContext>(provider.GetRequiredService<DbContextOptions<AllstarrDbContext>>())
                    .AddInterceptors(reads).Options));
        });
        using var client = CreateClientApiClient(factory);
        var owner = (await factory.Services.GetRequiredService<BackendIdentityResolver>().ResolveAsync(new("Jellyfin", "listener")))!.UserId;
        // 3,000 plays of 250 songs: the top 50 hold library songs, songs the media server no longer returns and
        // service songs that cannot be read.
        static string Reference(int song) => song < 5 ? "gone" + song : song < 10 ? "ext-deezer-song-" + song : "native" + song;
        var started = DateTimeOffset.UtcNow.AddDays(-20);
        var plays = 0;
        await using (var db = await factory.Services.GetRequiredService<IDbContextFactory<AllstarrDbContext>>().CreateDbContextAsync())
        {
            for (var song = 0; song < 250; song++)
                for (var play = 0; play < (song < 10 ? 60 : song < 50 ? 40 : 4); play++)
                    db.ListeningEvents.Add(SeededPlay(owner, Reference(song), song, started.AddMinutes(plays++ * 7)));
            await db.SaveChangesAsync();
        }
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        const string path = "/allstarr/v1/me/stats?period=all&timeZoneId=UTC";
        var cold = await ReadAsync(path);

        // A warm read checks the history has not changed, reads the listener's listening exclusions (private listening,
        // left-out playlists) that are part of the recap's key, and finds the top songs' remembered rows; it never works
        // the recap or its rows out again, so its reads stay at the few it needs however long the history is.
        const int warmReads = 4;
        var warm = await CountAsync(path);
        Assert.Equal(cold, warm.Body);
        Assert.True(warm.Reads <= warmReads, $"The warm read made {warm.Reads} database reads.");
        Assert.Equal(0, warm.LibraryReads);
        using (var body = System.Text.Json.JsonDocument.Parse(warm.Body))
        {
            var songs = body.RootElement.GetProperty("topSongs").EnumerateArray().ToArray();
            Assert.Equal(50, songs.Length);
            var library = songs.Single(song => song.GetProperty("title").GetString() == "Song 10");
            Assert.Equal("native10", library.GetProperty("libraryItemId").GetString());
            Assert.Equal("Library artist", Assert.Single(library.GetProperty("artists").EnumerateArray()).GetProperty("name").GetString());
            Assert.All(songs.Where(song => song.GetProperty("title").GetString() is "Song 0" or "Song 5"),
                song => Assert.Equal(System.Text.Json.JsonValueKind.Null, song.GetProperty("trackId").ValueKind));
        }

        // A new play makes a new recap; its rows come from what the last one worked out.
        await using (var db = await factory.Services.GetRequiredService<IDbContextFactory<AllstarrDbContext>>().CreateDbContextAsync())
        {
            db.ListeningEvents.Add(SeededPlay(owner, Reference(10), 10, DateTimeOffset.UtcNow.AddMinutes(-1)));
            await db.SaveChangesAsync();
        }
        for (var attempt = 0; attempt < 200 && !(await ReadAsync(path)).Contains("\"playCount\":3001,", StringComparison.Ordinal); attempt++)
            await Task.Delay(25);
        var played = await CountAsync(path);
        Assert.Contains("\"playCount\":3001,", played.Body, StringComparison.Ordinal);
        Assert.True(played.Reads <= warmReads, $"The warm read after a play made {played.Reads} database reads.");
        Assert.Equal(0, played.LibraryReads);
        using (var body = System.Text.Json.JsonDocument.Parse(played.Body))
        {
            var library = body.RootElement.GetProperty("topSongs").EnumerateArray().Single(song => song.GetProperty("title").GetString() == "Song 10");
            Assert.Equal(41, library.GetProperty("playCount").GetInt64());
            Assert.Equal("native10", library.GetProperty("libraryItemId").GetString());
        }

        async Task<(string Body, int Reads, int LibraryReads)> CountAsync(string path)
        {
            reads.Count = 0;
            Volatile.Write(ref libraryReads, 0);
            var body = await ReadAsync(path);
            return (body, Volatile.Read(ref reads.Count), Volatile.Read(ref libraryReads));
        }

        async Task<string> ReadAsync(string path)
        {
            using var response = await client.GetAsync(path);
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.IsSuccessStatusCode, text);
            return text;
        }
    }

    private static ListeningEventRecord SeededPlay(Guid owner, string reference, int song, DateTimeOffset at) => new()
    {
        Id = Guid.CreateVersion7(),
        OwnerUserId = owner,
        Protocol = "jellyfin",
        BackendInstanceId = "primary",
        OccurrenceKey = Guid.NewGuid().ToString("N"),
        State = ListeningEventState.Completed,
        ListenedAt = at,
        UpdatedAt = at,
        SourceKind = "protocol",
        TrackReference = reference,
        Title = "Song " + song,
        Artist = "Artist " + song % 20,
        Album = "Album " + song % 30,
        DurationMilliseconds = 180000
    };

    [Fact]
    public void ClientApiV2_RecapRowMemosServeOldIdsAndForgetMissingSongsSooner()
    {
        var clock = new RowMemoClock();
        var owner = Guid.NewGuid();
        var ids = new V2RowIdMemo(clock);
        ids.Set(owner, "native1", new(V2Ids.TrackSource("native1"), [], "native1"));
        Assert.NotNull(ids.Get(owner, "native1", out var due));
        Assert.False(due);
        clock.Now += TimeSpan.FromMinutes(31);
        Assert.NotNull(ids.Get(owner, "native1", out due));
        Assert.True(due);
        clock.Now += TimeSpan.FromHours(12);
        Assert.Null(ids.Get(owner, "native1", out _));

        var refs = new V2RowRefs(clock);
        refs.Set(owner, "gone1", V2RowRefs.Missing);
        Assert.Null(refs.Get(owner, "gone1"));
        Assert.Same(V2RowRefs.Missing, refs.Get(owner, "gone1", missing: true));
        clock.Now += TimeSpan.FromMinutes(11);
        Assert.Null(refs.Get(owner, "gone1", missing: true));
    }

    private sealed class RowMemoClock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.Parse("2026-01-01T00:00:00Z");
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class DatabaseReads : DbCommandInterceptor
    {
        internal int Count;
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase)) Interlocked.Increment(ref Count);
            return ValueTask.FromResult(result);
        }
    }

    private sealed class StatsStampReads : DbCommandInterceptor
    {
        internal int Count;
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("listening_events", StringComparison.Ordinal) &&
                command.CommandText.Contains("COUNT(", StringComparison.OrdinalIgnoreCase)) Interlocked.Increment(ref Count);
            return ValueTask.FromResult(result);
        }
    }
}
