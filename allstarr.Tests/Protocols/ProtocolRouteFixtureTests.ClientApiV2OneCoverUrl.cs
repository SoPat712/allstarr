using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using allstarr.Core.Capabilities;
using allstarr.Core.ClientApiV2;
using allstarr.Core.Identity;
using allstarr.Core.Intelligence;
using allstarr.Core.Music;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using allstarr.Models.Search;
using allstarr.Models.Subsonic;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    /// <summary>
    /// An app keeps one decoded cover per address, so a song must reach it at one address on every route: a library song,
    /// a service song and a song in two library files each name one artwork url in mix rows and tracks, autoplay, single,
    /// listed and batched track reads, search, album tracks and history.
    /// </summary>
    [Fact]
    public async Task ClientApiV2_EveryRouteNamesOneCoverPerSong()
    {
        const string lodestar = "lodestar-song";
        const string single = "saturn-single";
        const string deluxe = "saturn-deluxe";
        const string seed = "seed-song";
        // The two files and the seed have no picture of their own and show their album's, as most library songs do.
        static string Song(string id, string name, string albumId, string album, string? ownTag, string albumTag)
        {
            var tags = ownTag == null ? "{}" : "{\"Primary\":\"" + ownTag + "\"}";
            return $$"""{"Id":"{{id}}","Type":"Audio","Name":"{{name}}","AlbumId":"{{albumId}}","Album":"{{album}}","AlbumPrimaryImageTag":"{{albumTag}}","ImageTags":{{tags}},"ArtistItems":[{"Id":"artist-one","Name":"Example Artist"}],"AlbumArtists":[{"Id":"artist-one","Name":"Example Artist"}],"RunTimeTicks":1860000000}""";
        }
        var songs = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [lodestar] = Song(lodestar, "Lodestar", "lodestar-album", "Lodestar Album", "lodestar-art", "lodestar-album-art"),
            [single] = Song(single, "Saturn", "single-album", "Saturn (Single)", null, "single-art"),
            [deluxe] = Song(deluxe, "Saturn", "deluxe-album", "Example Album (Deluxe)", null, "deluxe-art"),
            [seed] = Song(seed, "Seed song", "seed-album", "Seed Album", null, "seed-album-art")
        };
        static string Album(string id, string name, string tag) =>
            $$"""{"Id":"{{id}}","Name":"{{name}}","Type":"MusicAlbum","ImageTags":{"Primary":"{{tag}}"},"AlbumArtists":[{"Id":"artist-one","Name":"Example Artist"}],"ProductionYear":2024}""";
        var albums = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["lodestar-album"] = Album("lodestar-album", "Lodestar Album", "lodestar-album-art"),
            ["single-album"] = Album("single-album", "Saturn (Single)", "single-art"),
            ["deluxe-album"] = Album("deluxe-album", "Example Album (Deluxe)", "deluxe-art")
        };
        string Items(IEnumerable<string> values)
        {
            var found = values.ToArray();
            return "{\"Items\":[" + string.Join(',', found) + "],\"TotalRecordCount\":" + found.Length + "}";
        }

        var gateway = V2BatchGateway();
        gateway.Setup(item => item.GetProviderOrder(It.IsAny<ProviderCapabilityKind>())).Returns(["deezer"]);
        gateway.Setup(item => item.GetStreamingProviderAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<string>())).ReturnsAsync("deezer");
        gateway.Setup(item => item.GetStoredAlbumAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "7")).ReturnsAsync(new Album
        {
            Id = "ext-deezer-album-7",
            Title = "Stored album",
            Artist = "Stored artist",
            ArtistId = "ext-deezer-artist-9",
            Songs = [V2BatchSong("known")]
        });
        var serviceSeed = new Song
        {
            Id = "ext-deezer-song-seedsvc",
            Title = "Service seed",
            Artist = "Seed artist",
            ArtistId = "ext-deezer-artist-seed",
            Album = "Seed album",
            AlbumId = "ext-deezer-album-seed",
            Duration = 180,
            Isrc = "USABC1299999",
            ExternalProvider = "deezer",
            ExternalId = "seedsvc"
        };
        gateway.Setup(item => item.GetSongAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "seedsvc")).ReturnsAsync(serviceSeed);
        gateway.Setup(item => item.GetStoredSongAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "seedsvc")).ReturnsAsync(serviceSeed);
        gateway.Setup(item => item.GetSimilarSongsAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "seedsvc", It.IsAny<int>()))
            .ReturnsAsync([V2BatchSong("known")]);
        gateway.Setup(item => item.CanPlaySongAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<Song>())).ReturnsAsync(true);
        gateway.Setup(item => item.GetArtistTracksAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", It.IsAny<string>())).ReturnsAsync([]);
        gateway.Setup(item => item.StreamSearchAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<int>(),
                It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(),
                It.IsAny<Func<string, SearchResult, IReadOnlyList<ExternalPlaylist>, CancellationToken, Task>>(), It.IsAny<CancellationToken>()))
            .Returns(async (ProtocolExecutionContext _, string _, int _, bool _, bool _, bool _, bool _,
                Func<string, SearchResult, IReadOnlyList<ExternalPlaylist>, CancellationToken, Task> write, CancellationToken token) =>
            {
                await write("deezer", new() { Songs = [V2BatchSong("known")] }, [], token);
                return (IReadOnlyList<string>)[];
            });

        using var factory = ClientDetailsFactory(request =>
        {
            var route = BackendRoute(request);
            if (route == "/Users/Me") return Json(200, """{"Id":"listener"}""");
            if (route == "/UserViews") return Json(200, """{"Items":[]}""");
            var query = QueryHelpers.ParseQuery(request.RequestUri!.Query);
            if (route.EndsWith("/InstantMix", StringComparison.Ordinal)) return Json(200, Items([songs[lodestar], songs[single]]));
            if (route.EndsWith("/Similar", StringComparison.Ordinal) || query.ContainsKey("artistIds")) return Json(200, Items([]));
            if (query.ContainsKey("SearchTerm") || query.ContainsKey("searchTerm")) return Json(200, Items([songs[lodestar], songs[single]]));
            if (route is "/Users/listener/Items" or "/Items")
            {
                var ids = query.GetValueOrDefault("ids").ToString().Split(',', StringSplitOptions.RemoveEmptyEntries);
                if (query.GetValueOrDefault("includeItemTypes") == "MusicAlbum")
                    return Json(200, Items(ids.Length == 0 ? albums.Values : ids.Where(albums.ContainsKey).Select(id => albums[id])));
                if (query.GetValueOrDefault("parentId").ToString() is { Length: > 0 } parent)
                    return Json(200, Items(songs.Values.Where(song => song.Contains($"\"AlbumId\":\"{parent}\"", StringComparison.Ordinal))));
                return Json(200, Items(ids.Where(songs.ContainsKey).Select(id => songs[id]).Concat(ids.Where(albums.ContainsKey).Select(id => albums[id]))));
            }
            if (route.StartsWith("/Users/listener/Items/", StringComparison.Ordinal))
            {
                var id = route["/Users/listener/Items/".Length..];
                if (songs.TryGetValue(id, out var song)) return Json(200, song);
                if (albums.TryGetValue(id, out var album)) return Json(200, album);
            }
            return Json(200, Items([]));
        }, services =>
        {
            services.RemoveAll<IProtocolProviderGateway>();
            services.AddSingleton(gateway.Object);
            services.RemoveAll<IBackendLibraryAccessResolver>();
            services.AddSingleton<IBackendLibraryAccessResolver>(provider => new TestBackendLibraryAccess(provider.GetRequiredService<IDbContextFactory<AllstarrDbContext>>(), "library"));
        });
        using var icons = new ProviderIconFiles();
        using var client = CreateClientApiClient(factory);
        icons.Use(factory.Services);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        var owner = (await factory.Services.GetRequiredService<BackendIdentityResolver>().ResolveAsync(new("Jellyfin", "listener")))!.UserId;
        var serviceRecording = await SeedV2DetailsAsync(factory, "listener", "known", personal: true);
        var shared = Guid.NewGuid();
        var mixId = Guid.NewGuid();
        await using (var db = await factory.Services.GetRequiredService<IDbContextFactory<AllstarrDbContext>>().CreateDbContextAsync())
        {
            db.CanonicalRecordings.Add(new() { Id = shared, CreatedByUserId = owner, PublicId = CanonicalRecordingRecord.DefaultPublicId(shared), Title = "Saturn", Revision = 1 });
            var now = DateTimeOffset.UtcNow;
            foreach (var (id, title, album, recording, modified) in new[]
            {
                (lodestar, "Lodestar", "Lodestar Album", (Guid?)null, now.AddDays(-10)),
                (seed, "Seed song", "Seed Album", (Guid?)null, now.AddDays(-10)),
                (single, "Saturn", "Saturn (Single)", (Guid?)shared, now.AddDays(-30)),
                (deluxe, "Saturn", "Example Album (Deluxe)", (Guid?)shared, now.AddDays(-1))
            })
                db.LibraryTracks.Add(new LibraryTrackRecord
                {
                    Id = Guid.NewGuid(),
                    OwnerUserId = owner,
                    CanonicalRecordingId = recording,
                    BackendLibraryId = "library",
                    Protocol = "jellyfin",
                    BackendInstanceId = "primary",
                    BackendItemId = id,
                    FilePath = $"/music/{album}/{title}.flac",
                    Title = title,
                    Artist = "Example Artist",
                    Album = album,
                    DurationMilliseconds = 186_000,
                    SourceModifiedAt = modified,
                    UpdatedAt = now,
                    IndexedAt = now,
                    Revision = 1
                });
            // A saved mix that holds the library song, the single's file and the service song.
            var mix = new PersonalMix(mixId, "custom", "Saved favourites", "A saved mix", 2, now, new(true, "Ready"), true,
            [
                new(mixId, 2, new Song { Id = lodestar, Title = "Lodestar", Artist = "Example Artist", Album = "Lodestar Album", AlbumId = "lodestar-album", IsLocal = true, Duration = 186 }, "library", "A favourite", 3),
                new(mixId, 2, new Song { Id = single, Title = "Saturn", Artist = "Example Artist", Album = "Saturn (Single)", AlbumId = "single-album", IsLocal = true, Duration = 186 }, "library", "An old favourite", 2),
                new(mixId, 2, V2BatchSong("known"), "deezer", "From a service", 1)
            ]);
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
            // One play of each.
            var minutes = 0;
            foreach (var (reference, title, recording) in new[] { (lodestar, "Lodestar", (Guid?)null), (single, "Saturn", (Guid?)shared), ("ext-deezer-song-known", "Stored song", (Guid?)serviceRecording) })
                db.ListeningEvents.Add(new()
                {
                    Id = Guid.CreateVersion7(),
                    OwnerUserId = owner,
                    Protocol = "jellyfin",
                    BackendInstanceId = "primary",
                    OccurrenceKey = Guid.NewGuid().ToString("N"),
                    State = ListeningEventState.Completed,
                    ListenedAt = now.AddMinutes(-++minutes),
                    UpdatedAt = now,
                    SourceKind = "protocol",
                    TrackReference = reference,
                    CanonicalRecordingId = recording,
                    ProviderId = reference.StartsWith("ext-", StringComparison.Ordinal) ? "deezer" : null,
                    Title = title,
                    Artist = "Example Artist",
                    DurationMilliseconds = 186_000
                });
            await db.SaveChangesAsync();
        }

        var titles = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Lodestar"] = "library song",
            ["Stored song"] = "service song",
            ["Saturn"] = "song in two files"
        };
        var seen = new List<(string Kind, string Route, string? Url)>();
        async Task<JsonNode> Read(string path)
        {
            using var response = await client.GetAsync(path);
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.OK, path + "\n" + text);
            return path.StartsWith("/allstarr/v1/search?", StringComparison.Ordinal) ? SearchV2Lines(text)[^1] : JsonNode.Parse(text)!;
        }
        // Every song a response names, wherever it sits (a row, a track, a play and its track, a search hit's track).
        void Collect(string route, JsonNode? node)
        {
            if (node is JsonObject map)
            {
                if (map["title"] is JsonValue title && title.TryGetValue<string>(out var name) && titles.TryGetValue(name, out var kind) &&
                    (map.ContainsKey("artwork") || map.ContainsKey("durationMs")))
                    seen.Add((kind, route, map["artwork"]?["url"]?.GetValue<string>()));
                foreach (var pair in map) Collect(route, pair.Value);
            }
            else if (node is JsonArray list)
                foreach (var value in list) Collect(route, value);
        }
        async Task Route(string label, string path) => Collect(label, await Read(path));

        var listed = (await Read($"/allstarr/v1/tracks?ids={lodestar},{single},ext-deezer-song-known"))["tracks"]!.AsArray();
        var ids = listed.ToDictionary(track => titles[track!["title"]!.GetValue<string>()], track => track!["id"]!.GetValue<string>());
        Collect("tracks?ids", listed);
        await Route("mixes/{id}/rows", $"/allstarr/v1/mixes/{V2Ids.Mix(mixId)}/rows");
        await Route("mixes/{id}/tracks", $"/allstarr/v1/mixes/{V2Ids.Mix(mixId)}/tracks");
        await Route("tracks/{id}/autoplay", $"/allstarr/v1/tracks/{seed}/autoplay");
        await Route("tracks/{id}/autoplay", "/allstarr/v1/tracks/ext-deezer-song-seedsvc/autoplay");
        foreach (var id in ids.Values)
        {
            await Route("tracks/{id}", $"/allstarr/v1/tracks/{id}?include=album");
            Collect("batch tracks/{id}", (await ReadV2Batch(client, $"/allstarr/v1/tracks/{id}"))["body"]);
        }
        Collect("batch tracks?ids", (await ReadV2Batch(client, $"/allstarr/v1/tracks?ids={string.Join(',', ids.Values)}"))["body"]);
        await Route("tracks/facts", TrackFactsPath([.. ids.Values]));
        await Route("search", "/allstarr/v1/search?q=example&types=songs");
        foreach (var album in new[] { "lodestar-album", "single-album", "ext-deezer-album-7" })
            await Route("albums/{id}?include=tracks", $"/allstarr/v1/albums/{V2Ids.Album(album)}?include=tracks");
        await Route("me/history", "/allstarr/v1/me/history");
        await Route("me/history/rows", "/allstarr/v1/me/history/rows");

        var table = new StringBuilder();
        foreach (var group in seen.GroupBy(item => item.Kind))
        {
            table.AppendLine(group.Key + ":");
            foreach (var route in group.GroupBy(item => item.Route))
                table.AppendLine($"  {route.Key,-28} {string.Join(" | ", route.Select(item => item.Url ?? "(none)").Distinct())}");
        }
        foreach (var kind in titles.Values)
        {
            var urls = seen.Where(item => item.Kind == kind).Select(item => item.Url).Distinct().ToArray();
            Assert.True(urls.Length == 1 && urls[0] != null, table.ToString());
        }
        foreach (var route in new[] { "mixes/{id}/rows", "mixes/{id}/tracks", "tracks/{id}/autoplay", "tracks/{id}", "batch tracks/{id}", "batch tracks?ids", "search",
            "albums/{id}?include=tracks", "me/history", "me/history/rows" })
            Assert.True(titles.Values.All(kind => seen.Any(item => item.Kind == kind && item.Route == route)), route + "\n" + table);
    }
}
