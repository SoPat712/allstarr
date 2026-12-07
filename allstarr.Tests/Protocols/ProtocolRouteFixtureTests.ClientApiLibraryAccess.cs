using System.Collections.Concurrent;
using System.Text.Json;
using allstarr.Core.ClientApi;
using allstarr.Core.ClientApiV2;
using allstarr.Core.Identity;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    private const string OpenLibrarySong = "0a0a0a0a0a0a0a0a0a0a0a0a0a0a0a01";
    private const string ClosedLibrarySong = "0b0b0b0b0b0b0b0b0b0b0b0b0b0b0b02";
    private const string OpenLibraryAlbum = "0c0c0c0c0c0c0c0c0c0c0c0c0c0c0c03";
    private const string ClosedLibraryAlbum = "0d0d0d0d0d0d0d0d0d0d0d0d0d0d0d04";

    [Fact]
    public async Task ClientApiV2_LibrarySongsInALibraryClosedToTheListenerReadAsMissing()
    {
        var asked = new ConcurrentBag<string>();
        using var factory = LibraryAccessFactory(asked);
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        await SeedLibraryAccessSongsAsync(factory);
        var open = V2Ids.TrackSource(OpenLibrarySong);
        var closed = V2Ids.TrackSource(ClosedLibrarySong);
        var unknown = V2Ids.TrackSource("0e0e0e0e0e0e0e0e0e0e0e0e0e0e0e05");

        // The media server reads any library's song by id; only the song in the listener's own library comes back.
        foreach (var path in new[] { "/allstarr/v1/tracks?ids=", "/allstarr/v1/tracks/facts?ids=" })
        {
            var read = await ReadClientLyricsJsonAsync(client, path + string.Join(',', open, closed, unknown));
            var track = Assert.Single(read["tracks"]!.AsArray())!;
            Assert.Equal(OpenLibrarySong, track["libraryItemId"]!.GetValue<string>());
            Assert.Equal(new[] { closed, unknown }, read["missing"]!.AsArray().Select(item => item!.GetValue<string>()).ToArray());
        }
        // A closed song answers exactly as an id that names nothing.
        foreach (var id in new[] { closed, unknown })
        {
            using var single = await client.GetAsync("/allstarr/v1/tracks/" + id);
            await AssertClientApiError(single, 404, "not_found");
            foreach (var resource in new[] { "lyrics", "match", "appearances" })
            {
                using var response = await client.GetAsync($"/allstarr/v1/tracks/{id}/{resource}");
                Assert.Equal(404, (int)response.StatusCode);
            }
        }
        Assert.DoesNotContain(asked, ids => ids.Contains(ClosedLibrarySong, StringComparison.Ordinal));
    }

    [Fact]
    public async Task ClientApiV2_AnAlbumInALibraryClosedToTheListenerReadsAsMissing()
    {
        using var factory = LibraryAccessFactory(new ConcurrentBag<string>());
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        await SeedLibraryAccessSongsAsync(factory);

        var read = await ReadClientLyricsJsonAsync(client, "/allstarr/v1/albums/" + V2Ids.Album(OpenLibraryAlbum));
        Assert.Equal("Open album", read["album"]!["title"]!.GetValue<string>());
        foreach (var include in new[] { "", "?include=tracks" })
        {
            using var closed = await client.GetAsync("/allstarr/v1/albums/" + V2Ids.Album(ClosedLibraryAlbum) + include);
            await AssertClientApiError(closed, 404, "not_found");
        }
    }

    private static void OpenLibraryItems(IServiceCollection services)
    {
        services.RemoveAll<ILibraryItemAccess>();
        services.AddSingleton<ILibraryItemAccess, EveryLibrarySongReadable>();
    }

    private sealed class EveryLibrarySongReadable : ILibraryItemAccess
    {
        public Task<IReadOnlySet<string>> ReadableSongsAsync(ProtocolExecutionContext execution, IEnumerable<string> ids) =>
            Task.FromResult<IReadOnlySet<string>>(ids.ToHashSet(StringComparer.Ordinal));
    }

    // A media server that, like Jellyfin, reads an item of any library by id; the listener's own views list one library.
    private static ProtocolFactory LibraryAccessFactory(ConcurrentBag<string> asked) => ClientDetailsFactory(request =>
    {
        var path = request.RequestUri!.AbsolutePath;
        var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(request.RequestUri.Query);
        if (path == "/Users/Me") return Json(200, """{"Id":"listener"}""");
        if (path == "/UserViews")
            return Json(200, """{"Items":[{"Id":"library-open","Name":"Music","Type":"CollectionFolder","CollectionType":"music"}]}""");
        if (path != "/Users/listener/Items") return Json(404, "{}");
        if (query.TryGetValue("parentId", out var parent))
        {
            var song = parent.ToString() == OpenLibraryAlbum ? OpenLibrarySong : ClosedLibrarySong;
            return Json(200, JsonSerializer.Serialize(new { Items = new[] { new { Id = song, Type = "Audio", Name = "Library song" } } }));
        }
        var ids = query["ids"].ToString();
        asked.Add(ids);
        return Json(200, JsonSerializer.Serialize(new
        {
            Items = ids.Split(',').Select(id => id is OpenLibraryAlbum or ClosedLibraryAlbum
                ? (object)new { Id = id, Type = "MusicAlbum", Name = id == OpenLibraryAlbum ? "Open album" : "Closed album" }
                : new { Id = id, Type = "Audio", Name = "Library song" })
        }));
    }, services =>
    {
        services.RemoveAll<ILibraryItemAccess>();
        services.AddScoped<ILibraryItemAccess, LibraryItemAccess>();
    });

    private static async Task SeedLibraryAccessSongsAsync(ProtocolFactory factory)
    {
        var owner = (await factory.Services.GetRequiredService<BackendIdentityResolver>().ResolveAsync(new("Jellyfin", "listener")))!.UserId;
        await using var db = await factory.Services.GetRequiredService<IDbContextFactory<AllstarrDbContext>>().CreateDbContextAsync();
        foreach (var (item, library) in new[] { (OpenLibrarySong, "library-open"), (ClosedLibrarySong, "library-closed") })
            db.LibraryTracks.Add(new()
            {
                Id = Guid.NewGuid(),
                OwnerUserId = owner,
                Protocol = "jellyfin",
                BackendInstanceId = "primary",
                BackendLibraryId = library,
                BackendItemId = item,
                Title = "Library song",
                Artist = "Library artist",
                IndexedAt = DateTimeOffset.UtcNow,
                SourceModifiedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
                Revision = 1
            });
        await db.SaveChangesAsync();
    }
}
