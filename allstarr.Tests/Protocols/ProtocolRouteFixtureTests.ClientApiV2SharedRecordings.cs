using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using allstarr.Core.ClientApiV2;
using allstarr.Core.Identity;
using allstarr.Core.Music;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    // One recording in two library files: the single and the deluxe album that carries it. Both files have the same
    // track id, the recording's, so every route that names the song must name the same file, with its album and cover;
    // an app that opens a row must never see the cover change. The deluxe file is the better copy (the newer file).
    [Fact]
    public async Task ClientApiV2_OneRecordingInTwoLibraryFilesReadsAsTheSameCopyOnEveryRoute()
    {
        const string single = "saturn-single";
        const string deluxe = "saturn-deluxe";
        string Song(string id, string albumId, string album, string tag) =>
            $$"""{"Id":"{{id}}","Type":"Audio","Name":"Saturn","AlbumId":"{{albumId}}","Album":"{{album}}","AlbumPrimaryImageTag":"{{tag}}","ImageTags":{},"ArtistItems":[{"Id":"artist-one","Name":"Example Artist"}],"AlbumArtists":[{"Id":"artist-one","Name":"Example Artist"}],"RunTimeTicks":1860000000}""";
        var songs = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [single] = Song(single, "single-album", "Saturn", "single-art"),
            [deluxe] = Song(deluxe, "deluxe-album", "Example Album (Deluxe)", "deluxe-art")
        };
        using var factory = ClientDetailsFactory(request =>
        {
            var route = BackendRoute(request);
            if (route == "/Users/Me") return Json(200, """{"Id":"listener"}""");
            var query = QueryHelpers.ParseQuery(request.RequestUri!.Query);
            if (route is "/Users/listener/Items" or "/Items")
            {
                if (query.GetValueOrDefault("includeItemTypes") == "MusicAlbum")
                    return Json(200, """{"Items":[{"Id":"single-album","Name":"Saturn","Type":"MusicAlbum","AlbumArtists":[{"Id":"artist-one","Name":"Example Artist"}],"ProductionYear":2024}]}""");
                if (query.GetValueOrDefault("parentId") == "single-album") return Json(200, "{\"Items\":[" + songs[single] + "],\"TotalRecordCount\":1}");
                var ids = query.GetValueOrDefault("ids").ToString().Split(',', StringSplitOptions.RemoveEmptyEntries);
                var found = ids.Where(songs.ContainsKey).Select(id => songs[id]).ToArray();
                return Json(200, "{\"Items\":[" + string.Join(',', found) + "],\"TotalRecordCount\":" + found.Length + "}");
            }
            if (route.StartsWith("/Users/listener/Items/", StringComparison.Ordinal) && songs.TryGetValue(route["/Users/listener/Items/".Length..], out var item))
                return Json(200, item);
            return Json(200, """{"Items":[],"TotalRecordCount":0}""");
        }, services =>
        {
            services.RemoveAll<IBackendLibraryAccessResolver>();
            services.AddSingleton<IBackendLibraryAccessResolver>(provider => new TestBackendLibraryAccess(provider.GetRequiredService<IDbContextFactory<AllstarrDbContext>>(), "library"));
        });
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        var owner = (await factory.Services.GetRequiredService<BackendIdentityResolver>().ResolveAsync(new("Jellyfin", "listener")))!.UserId;
        var recording = Guid.NewGuid();
        var mixId = Guid.NewGuid();
        await using (var db = await factory.Services.GetRequiredService<IDbContextFactory<AllstarrDbContext>>().CreateDbContextAsync())
        {
            db.CanonicalRecordings.Add(new() { Id = recording, CreatedByUserId = owner, PublicId = CanonicalRecordingRecord.DefaultPublicId(recording), Title = "Saturn", Revision = 1 });
            var now = DateTimeOffset.UtcNow;
            foreach (var (id, albumName, modified) in new[] { (single, "Saturn", now.AddDays(-30)), (deluxe, "Example Album (Deluxe)", now.AddDays(-1)) })
                db.LibraryTracks.Add(new LibraryTrackRecord
                {
                    Id = Guid.NewGuid(),
                    OwnerUserId = owner,
                    CanonicalRecordingId = recording,
                    BackendLibraryId = "library",
                    Protocol = "jellyfin",
                    BackendInstanceId = "primary",
                    BackendItemId = id,
                    FilePath = $"/music/{albumName}/Saturn.flac",
                    Title = "Saturn",
                    Artist = "Example Artist",
                    Album = albumName,
                    DurationMilliseconds = 186_000,
                    SourceModifiedAt = modified,
                    UpdatedAt = now,
                    IndexedAt = now,
                    Revision = 1
                });
            // A mix that kept the single's file.
            var mix = new PersonalMix(mixId, "custom", "Saved favourites", "A saved mix", 2, now, new(true, "Ready"), true,
                [new(mixId, 2, new Song { Id = single, Title = "Saturn", Artist = "Example Artist", Album = "Saturn", AlbumId = "single-album", IsLocal = true, Duration = 186 },
                    "library", "An old favourite", 1)]);
            var scope = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{owner}:jellyfin:primary:listener")));
            var json = JsonSerializer.Serialize(new { AppsOptInVersion = 3, TimeZoneId = "UTC", Mixes = new Dictionary<string, PersonalMix> { ["custom"] = mix } });
            db.ExternalMetadataSnapshots.Add(new()
            {
                Id = Guid.NewGuid(),
                OwnerUserId = owner,
                Protocol = "jellyfin",
                BackendInstanceId = "primary",
                BackendPrincipalId = "listener",
                ProviderId = "allstarr",
                ResourceKind = "personal-mixes",
                ExternalIdHash = scope,
                SnapshotVersion = 1,
                ProviderRevision = "1",
                PayloadJson = json,
                PayloadSha256 = scope,
                RetrievedAt = now
            });
            await db.SaveChangesAsync();
        }
        var trackId = V2Ids.Track(recording);
        var album = V2Ids.Album("deluxe-album");
        var artwork = V2ArtworkUrls.For("deluxe-album", "deluxe-art")!.Url;

        async Task<JsonNode> Read(string path)
        {
            using var response = await client.GetAsync(path);
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.OK, path + "\n" + text);
            return JsonNode.Parse(text)!;
        }
        void Same(string route, JsonNode? track)
        {
            Assert.NotNull(track);
            Assert.True(trackId == track["id"]?.GetValue<string>(), route + ": " + track.ToJsonString());
            Assert.True(deluxe == track["libraryItemId"]?.GetValue<string>(), route + ": " + track.ToJsonString());
            Assert.True(album == track["album"]?["id"]?.GetValue<string>(), route + ": " + track.ToJsonString());
            Assert.True("Example Album (Deluxe)" == track["album"]?["name"]?.GetValue<string>(), route + ": " + track.ToJsonString());
            Assert.True(artwork == track["artwork"]?["url"]?.GetValue<string>(), route + ": " + track.ToJsonString());
        }

        // The rows that list the single's file: the mix that kept it, as rows and as tracks, and the single's own album.
        Same("mix rows", Assert.Single((await Read($"/allstarr/v1/mixes/{V2Ids.Mix(mixId)}/rows"))["rows"]!.AsArray()));
        Same("mix tracks", Assert.Single((await Read($"/allstarr/v1/mixes/{V2Ids.Mix(mixId)}/tracks"))["tracks"]!.AsArray()));
        Same("album tracks", Assert.Single((await Read($"/allstarr/v1/albums/{V2Ids.Album("single-album")}?include=tracks"))["tracks"]!.AsArray()));
        // The track the rows name, however it is read.
        Same("track", (await Read($"/allstarr/v1/tracks/{trackId}"))["track"]);
        Same("tracks", Assert.Single((await Read($"/allstarr/v1/tracks?ids={trackId}"))["tracks"]!.AsArray()));
        Same("tracks by file", Assert.Single((await Read($"/allstarr/v1/tracks?ids={single}"))["tracks"]!.AsArray()));
        Same("tracks by both files", Assert.Single((await Read($"/allstarr/v1/tracks?ids={single},{deluxe},{trackId}"))["tracks"]!.AsArray()));
        var batch = await ReadV2Batch(client, $"/allstarr/v1/tracks/{trackId}");
        Assert.Equal(200, batch["status"]!.GetValue<int>());
        Same("batch track", batch["body"]!["track"]);
        var batchList = await ReadV2Batch(client, $"/allstarr/v1/tracks?ids={single}");
        Same("batch tracks", Assert.Single(batchList["body"]!["tracks"]!.AsArray()));
        // Facts carry no album or cover, but name the same file.
        foreach (var id in new[] { trackId, single })
        {
            var fact = Assert.Single((await Read(TrackFactsPath(id)))["tracks"]!.AsArray())!;
            Assert.Equal(trackId, fact["id"]!.GetValue<string>());
            Assert.Equal(deluxe, fact["libraryItemId"]!.GetValue<string>());
        }
    }
}
