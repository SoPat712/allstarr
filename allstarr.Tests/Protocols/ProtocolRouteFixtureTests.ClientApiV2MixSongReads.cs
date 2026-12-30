using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using allstarr.Core.Caching;
using allstarr.Providers.Contracts;
using allstarr.Core.ClientApiV2;
using allstarr.Core.Identity;
using allstarr.Core.Protocols;
using allstarr.Models.Domain;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    // A mix made by a background job keeps its service songs with the mix and nowhere else. Its service answers a few
    // songs and then stalls past what a read waits for, so a read that asked it would return only a few of them.
    [Theory]
    [InlineData("mix")]
    [InlineData("tracks")]
    [InlineData("facts")]
    public async Task ClientApiV2_MixSongsReadInFullOnTheFirstReadWhileTheirServiceStalls(string route)
    {
        const int count = 32;
        static Song Slow(int index) => new()
        {
            Id = $"ext-deezer-song-slow-{index}",
            Title = $"Slow song {index}",
            Artist = "Slow artist",
            Artists = ["Slow artist"],
            ArtistId = "ext-deezer-artist-slow",
            ArtistIds = ["ext-deezer-artist-slow"],
            Album = "Slow album",
            AlbumId = "ext-deezer-album-slow",
            Duration = 200 + index,
            ExternalProvider = "deezer",
            ExternalId = $"slow-{index}"
        };
        var asked = 0;
        async Task<Song?> AnswerAsync(ProtocolExecutionContext context, string _, string externalId)
        {
            if (Interlocked.Increment(ref asked) > 6) await Task.Delay(Timeout.Infinite, context.CancellationToken);
            return Slow(int.Parse(externalId["slow-".Length..], System.Globalization.CultureInfo.InvariantCulture));
        }
        var gateway = new Mock<IProtocolProviderGateway>();
        gateway.Setup(service => service.GetSongAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", It.IsAny<string>()))
            .Returns<ProtocolExecutionContext, string, string>(AnswerAsync);
        using var factory = ClientMixFactory(gateway);
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        // One song of the mix is also in the metadata cache, read the way songs were before: the others must read alike.
        var cached = Slow(0);
        cached.Id = "ext-deezer-song-slow-cached";
        cached.ExternalId = "slow-cached";
        var mix = await SeedClientMixAsync(factory, serviceSongs: [cached, .. Enumerable.Range(1, count).Select(Slow)]);
        var principal = (await factory.Services.GetRequiredService<BackendIdentityResolver>().ResolveAsync(new("Jellyfin", "listener")))!;
        var actor = new ProviderActorContext(ProviderActorKind.User, principal.UserId, new("jellyfin", "primary", "listener"));
        await factory.Services.GetRequiredService<IApplicationCache>().SetStringAsync(
            ProtocolProviderGateway.MetadataCacheKey(actor, "deezer", ProviderResourceKind.Track, "slow-cached"), JsonSerializer.Serialize(cached));

        var rows = (await ReadMixSongsJsonAsync(client, $"/allstarr/v1/mixes/{V2Ids.Mix(mix.Id)}/rows")).GetProperty("rows").EnumerateArray().ToArray();
        Assert.Equal(count + 1, rows.Length);
        var ids = rows.Select(row => row.GetProperty("id").GetString()!).ToArray();
        var path = route switch
        {
            "mix" => $"/allstarr/v1/mixes/{V2Ids.Mix(mix.Id)}/tracks",
            "tracks" => "/allstarr/v1/tracks?ids=" + string.Join(',', ids.Select(Uri.EscapeDataString)),
            _ => "/allstarr/v1/tracks/facts?ids=" + string.Join(',', ids.Select(Uri.EscapeDataString))
        };
        var body = await ReadMixSongsJsonAsync(client, path);
        Assert.Empty(body.GetProperty("missing").EnumerateArray());
        var tracks = body.GetProperty("tracks").EnumerateArray().ToArray();
        Assert.Equal(ids, tracks.Select(track => track.GetProperty("id").GetString()!));
        // Every song reads with the same fields the cached one does, in the route's own shape.
        static string[] Fields(JsonElement track) => track.EnumerateObject().Select(field => field.Name).Order(StringComparer.Ordinal).ToArray();
        var expected = Fields(tracks[0]);
        Assert.All(tracks, track => Assert.Equal(expected, Fields(track)));
        Assert.All(tracks, track => Assert.Equal("deezer", track.GetProperty("provider").GetProperty("id").GetString()));
        if (route == "facts")
        {
            Assert.All(tracks, track => Assert.StartsWith("slow-", track.GetProperty("externalIds").GetProperty("deezer").GetString()));
            Assert.Contains("saved", expected);
            Assert.Contains("lyrics", expected);
            Assert.DoesNotContain("title", expected);
        }
        else
        {
            Assert.Equal(["Slow song 0", .. Enumerable.Range(1, count).Select(index => $"Slow song {index}")],
                tracks.Select(track => track.GetProperty("title").GetString()));
            Assert.All(tracks, track => Assert.Equal("Slow artist", Assert.Single(track.GetProperty("artists").EnumerateArray()).GetProperty("name").GetString()));
            Assert.All(tracks, track => Assert.Equal("Slow album", track.GetProperty("album").GetProperty("name").GetString()));
            Assert.Equal(201_000, tracks[1].GetProperty("durationMs").GetInt64());
        }
        // The songs were read as the mix stored them, without asking their service at all.
        Assert.Equal(0, Volatile.Read(ref asked));
    }

    private static async Task<JsonElement> ReadMixSongsJsonAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }
}
