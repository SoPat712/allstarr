using System.Collections.Concurrent;
using allstarr.Core.ClientApiV2;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    [Fact]
    public async Task ClientApiV2_ALibraryTrackCarriesItsFilesUnreadablePartsUntilTheyAreGone()
    {
        using var factory = LibraryAccessFactory(new ConcurrentBag<string>());
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        await SeedLibraryAccessSongsAsync(factory);
        var open = V2Ids.TrackSource(OpenLibrarySong);
        var closed = V2Ids.TrackSource(ClosedLibrarySong);
        var before = await TagAsync();
        Assert.Null((await ReadClientLyricsJsonAsync(client, "/allstarr/v1/tracks/" + open))["track"]!["fileDamage"]);
        var contexts = factory.Services.GetRequiredService<IDbContextFactory<AllstarrDbContext>>();
        await using (var db = await contexts.CreateDbContextAsync())
        {
            foreach (var song in new[] { OpenLibrarySong, ClosedLibrarySong })
                db.LibraryFileChecks.Add(new()
                {
                    Id = Guid.CreateVersion7(),
                    Protocol = "jellyfin",
                    BackendInstanceId = "primary",
                    BackendItemId = song,
                    FileVersion = "1000:m:1",
                    State = LibraryFileCheckRecord.Damaged,
                    RangesJson = """[{"startMs":21180,"endMs":29910}]""",
                    CheckedAt = new(2026, 12, 20, 18, 4, 11, TimeSpan.Zero),
                    Revision = 1
                });
            await db.LibraryTracks.ExecuteUpdateAsync(update => update.SetProperty(item => item.FilePath, "/media/music/Song.flac"));
            await db.SaveChangesAsync();
        }

        var marked = await TagAsync();
        Assert.NotEqual(before, marked);
        var single = await ReadClientLyricsJsonAsync(client, "/allstarr/v1/tracks/" + open);
        Assert.DoesNotContain("/media/music", single.ToJsonString(), StringComparison.Ordinal);
        foreach (var track in new[]
        {
            single["track"]!,
            (await ReadClientLyricsJsonAsync(client, "/allstarr/v1/tracks?ids=" + open))["tracks"]![0]!,
            (await ReadClientLyricsJsonAsync(client, "/allstarr/v1/tracks/facts?ids=" + open))["tracks"]![0]!
        })
        {
            var damage = track["fileDamage"]!;
            Assert.Equal(new DateTimeOffset(2026, 12, 20, 18, 4, 11, TimeSpan.Zero), damage["checkedAt"]!.GetValue<DateTimeOffset>());
            Assert.Equal("""[{"startMs":21180,"endMs":29910}]""", damage["ranges"]!.ToJsonString());
        }
        // A song in a library closed to the listener stays unknown to them, damaged or not.
        foreach (var path in new[] { "/allstarr/v1/tracks?ids=", "/allstarr/v1/tracks/facts?ids=" })
        {
            var hidden = await ReadClientLyricsJsonAsync(client, path + closed);
            Assert.Empty(hidden["tracks"]!.AsArray());
            Assert.DoesNotContain("fileDamage", hidden.ToJsonString(), StringComparison.Ordinal);
        }

        await using (var db = await contexts.CreateDbContextAsync())
            await db.LibraryFileChecks.ExecuteUpdateAsync(update => update.SetProperty(item => item.State, LibraryFileCheckRecord.Ok)
                .SetProperty(item => item.RangesJson, "[]"));
        Assert.Equal(before, await TagAsync());

        async Task<string> TagAsync()
        {
            using var response = await client.GetAsync("/allstarr/v1/tracks/" + open);
            return response.Headers.ETag!.Tag;
        }
    }
}
