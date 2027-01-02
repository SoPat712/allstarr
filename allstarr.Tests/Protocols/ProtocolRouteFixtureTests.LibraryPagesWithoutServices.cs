using System.Collections.Immutable;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using allstarr.Providers.Contracts;
using allstarr.Core.ClientApiV2;
using allstarr.Core.Protocols;
using allstarr.Core.Settings;
using allstarr.Middleware;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Moq;

namespace allstarr.Tests;

/// <summary>
/// A page of the listener's own library answers while every streaming service hangs or fails. The service clock never
/// moves, so no service wait can run out on its own: a page that waited for a service would never answer.
/// </summary>
public sealed partial class ProtocolRouteFixtureTests
{
    private const string StalledSourceId = "stalled-source";
    private const string BrokenSourceId = "broken-source";

    [Theory]
    [InlineData("Jellyfin", "album")]
    [InlineData("Jellyfin", "artist")]
    [InlineData("Subsonic", "album")]
    [InlineData("Subsonic", "artist")]
    public async Task LibraryPagesAnswerWhileEveryServiceHangsOrFails(string backend, string page)
    {
        using var release = new CancellationTokenSource();
        var stalled = new UnansweringSource(StalledSourceId, false, release.Token);
        var broken = new UnansweringSource(BrokenSourceId, true, release.Token);
        using var factory = new ProtocolFactory(backend, LibraryPagesNative, services =>
        {
            services.AddSingleton<IStartupFilter, SonicPrincipalStartupFilter>();
            UseUnansweringSources(services, stalled, broken);
        });
        using var client = factory.CreateClient();
        // Every endless call ends with the test, passed or failed, before the host goes away.
        using var ending = new Releaser(release);
        // Only a failure guard: with the service clock stopped, a page that waited for a service would never answer.
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        string body;
        if (backend == "Jellyfin")
        {
            if (page == "album")
            {
                using var album = await client.GetAsync("/Users/user-1/Items/library-album?api_key=fixture-key", guard.Token);
                Assert.Equal(HttpStatusCode.OK, album.StatusCode);
                using var item = JsonDocument.Parse(await album.Content.ReadAsStringAsync(guard.Token));
                Assert.Equal("Visions", item.RootElement.GetProperty("Name").GetString());
            }
            var filter = page == "album" ? "ParentId=library-album" : "ArtistIds=library-artist&IncludeItemTypes=MusicAlbum";
            using var response = await client.GetAsync($"/Users/user-1/Items?{filter}&api_key=fixture-key", guard.Token);
            body = await response.Content.ReadAsStringAsync(guard.Token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var json = JsonDocument.Parse(body);
            Assert.Equal([page == "album" ? "library-song" : "library-album"],
                json.RootElement.GetProperty("Items").EnumerateArray().Select(item => item.GetProperty("Id").GetString()));
        }
        else
        {
            var method = page == "album" ? "getAlbum" : "getArtist";
            using var response = await client.GetAsync(
                $"/rest/{method}.view?u=fixture&p=secret&v=1.16.1&c=fixture&f=json&id=library-{page}", guard.Token);
            body = await response.Content.ReadAsStringAsync(guard.Token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            var rows = ReadMergedCatalogRows(body, "json", page, page == "album" ? "song" : "album");
            Assert.Equal([page == "album" ? "library-song" : "library-album"], rows.Select(row => row["id"]));
        }

        // The services were asked, and the page answered while the stalled one still has not.
        await stalled.Asked.WaitAsync(guard.Token);
        await broken.Asked.WaitAsync(guard.Token);
        Assert.Equal(0, stalled.Finished);
        Assert.DoesNotContain("ext-", body, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("album")]
    [InlineData("artist")]
    public async Task ClientApiV2_LibraryPagesAnswerWithoutAskingAnyService(string page)
    {
        using var release = new CancellationTokenSource();
        var stalled = new UnansweringSource(StalledSourceId, false, release.Token);
        var broken = new UnansweringSource(BrokenSourceId, true, release.Token);
        using var factory = ClientApiFactory(request =>
        {
            if (BackendRoute(request) == "/Users/Me") return Json(200, """{"Id":"listener"}""");
            if (BackendRoute(request) == "/UserViews") return Json(200, """{"Items":[]}""");
            Assert.Equal("/Users/listener/Items", BackendRoute(request));
            var query = QueryHelpers.ParseQuery(request.RequestUri!.Query);
            if (query.GetValueOrDefault("ids") == "artist1")
                return Json(200, """{"Items":[{"Id":"artist1","Name":"Library artist","Type":"MusicArtist"}]}""");
            if (query.GetValueOrDefault("includeItemTypes") == "MusicAlbum")
                return Json(200, """{"Items":[{"Id":"album1","Name":"Library album","Type":"MusicAlbum","AlbumArtists":[{"Id":"artist1","Name":"Library artist"}],"ProductionYear":2020}]}""");
            return Json(200, V2LibrarySong);
        }, services =>
        {
            UseUnansweringSources(services, stalled, broken);
            services.AddSingleton<V2PlaybackErrors>();
            services.AddSingleton<ILogger<ClientApiMiddleware>>(provider => provider.GetRequiredService<V2PlaybackErrors>());
        });
        using var icons = new ProviderIconFiles();
        using var client = CreateClientApiClient(factory);
        icons.Use(factory.Services);
        // Every endless call ends with the test, passed or failed, before the host goes away.
        using var ending = new Releaser(release);
        // Only a failure guard: with the service clock stopped, a page that waited for a service would never answer.
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");

        var path = page == "album"
            ? $"/allstarr/v1/albums/{V2Ids.Album("album1")}?include=tracks"
            : $"/allstarr/v1/artists/{V2Ids.Artist("artist1")}?include=albums";
        using var response = await client.GetAsync(path, guard.Token);
        var text = await response.Content.ReadAsStringAsync(guard.Token);

        Assert.True(response.StatusCode == HttpStatusCode.OK, text + "\n" + factory.Services.GetRequiredService<V2PlaybackErrors>().Last);
        var body = JsonNode.Parse(text)!;
        if (page == "album")
        {
            Assert.Equal(V2Ids.Album("album1"), body["album"]!["id"]!.GetValue<string>());
            Assert.Equal("Library song", Assert.Single(body["tracks"]!.AsArray())!["title"]!.GetValue<string>());
        }
        else
        {
            Assert.Equal("Library artist", body["artist"]!["name"]!.GetValue<string>());
            Assert.Equal([V2Ids.Album("album1")], body["albums"]!.AsArray().Select(album => album!["id"]!.GetValue<string>()));
        }
        Assert.Equal(0, stalled.Calls);
        Assert.Equal(0, broken.Calls);
    }

    private static void UseUnansweringSources(IServiceCollection services, UnansweringSource stalled, UnansweringSource broken)
    {
        var orders = ImmutableDictionary<ProviderCapabilityKind, ImmutableArray<string>>.Empty
            .Add(ProviderCapabilityKind.Metadata, [StalledSourceId, BrokenSourceId]);
        var policies = new Mock<IEffectiveProviderPolicyResolver>();
        policies.Setup(item => item.ResolveForUserAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Guid user, CancellationToken _) => new EffectiveProviderPolicySnapshot(orders,
                ImmutableHashSet<string>.Empty, AudioQualityPolicy.DefaultStep, 0.07)
            { UserId = user });
        policies.Setup(item => item.ResolveAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EffectiveProviderPolicySnapshot(orders, ImmutableHashSet<string>.Empty, AudioQualityPolicy.DefaultStep, 0.07));
        var registry = new ProviderRegistry([UnansweringRegistration(stalled), UnansweringRegistration(broken)]);
        var gateway = new ProtocolProviderGateway(ArtistGridAliasRouter(registry, policies.Object), registry,
            Mock.Of<IHttpClientFactory>(MockBehavior.Strict), applicationCache: new TestMemoryApplicationCache(),
            effectivePolicies: policies.Object, timeProvider: new ManualTimeProvider(DateTimeOffset.UtcNow),
            audioVerifier: FixtureAudioVerifier.Instance);
        services.RemoveAll<IEffectiveProviderPolicyResolver>();
        services.AddSingleton(policies.Object);
        services.RemoveAll<IProtocolProviderGateway>();
        services.AddSingleton<IProtocolProviderGateway>(gateway);
    }

    private static ProviderRegistration UnansweringRegistration(UnansweringSource source) => new(
        new(source.ProviderId, "Unanswering source", "Fixture metadata", ProviderOrigin.BuiltIn, "1", "1",
            [new(ProviderCapabilityKind.Metadata, ProviderCapabilitySupportState.Supported, ProviderAccountRequirement.None, "1",
                ["searchTracks", "getTrack", "lookupByIsrc", "searchAlbums", "getAlbum", "searchArtists", "getArtist",
                    "getArtistAlbums", "getArtistTracks"])], new()),
        [source]);

    private static HttpResponseMessage LibraryPagesNative(HttpRequestMessage request)
    {
        var path = BackendRoute(request);
        if (path == "/Users/Me") return Json(200, """{"Id":"user-1"}""");
        if (path.Contains("ping", StringComparison.Ordinal))
            return Json(200, """{"subsonic-response":{"status":"ok","version":"1.16.1"}}""");
        if (path.Contains("getAlbum", StringComparison.Ordinal))
            return Json(200, """{"subsonic-response":{"status":"ok","version":"1.16.1","album":{"id":"library-album","name":"Visions","artist":"Grimes","songCount":1,"song":[{"id":"library-song","title":"Oblivion","artist":"Grimes","album":"Visions","track":1}]}}}""");
        if (path.Contains("getArtist", StringComparison.Ordinal))
            return Json(200, """{"subsonic-response":{"status":"ok","version":"1.16.1","artist":{"id":"library-artist","name":"Grimes","albumCount":1,"album":[{"id":"library-album","name":"Visions","artist":"Grimes"}]}}}""");
        const string album = """{"Id":"library-album","Type":"MusicAlbum","Name":"Visions","AlbumArtist":"Grimes"}""";
        if (request.RequestUri!.Query.Contains("ids=library-album", StringComparison.Ordinal))
            return Json(200, $$"""{"Items":[{{album}}],"TotalRecordCount":1}""");
        return path switch
        {
            "/Users/user-1/Items/library-album" => Json(200, album),
            "/Users/user-1/Items/library-artist" => Json(200, """{"Id":"library-artist","Type":"MusicArtist","Name":"Grimes"}"""),
            "/Items" or "/Users/user-1/Items" => Json(200, QueryHelpers.ParseQuery(request.RequestUri.Query).ContainsKey("ArtistIds")
                ? """{"Items":[{"Id":"library-album","Name":"Visions","Type":"MusicAlbum","AlbumArtist":"Grimes"}],"TotalRecordCount":1,"StartIndex":0}"""
                : """{"Items":[{"Id":"library-song","Name":"Oblivion","Type":"Audio","AlbumId":"library-album"}],"TotalRecordCount":1,"StartIndex":0}"""),
            _ => throw new InvalidOperationException($"Unexpected library request: {path}")
        };
    }

    private sealed class Releaser(CancellationTokenSource source) : IDisposable
    {
        public void Dispose() => source.Cancel();
    }

    /// <summary>A service whose every metadata call hangs until its caller gives up, or that fails every call at once.</summary>
    private sealed class UnansweringSource(string providerId, bool fails, CancellationToken released) : IProviderMetadataCapability
    {
        private readonly TaskCompletionSource asked = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int calls;
        private int finished;

        public string ProviderId => providerId;
        public ProviderCapabilityKind Capability => ProviderCapabilityKind.Metadata;
        public Task Asked => asked.Task;
        public int Calls => Volatile.Read(ref calls);
        public int Finished => Volatile.Read(ref finished);

        private async Task<ProviderOutcome<T>> AnswerAsync<T>(ProviderExecutionContext context)
        {
            Interlocked.Increment(ref calls);
            asked.TrySetResult();
            if (fails) throw new HttpRequestException("The service is down.");
            try
            {
                using var stop = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken, released);
                await Task.Delay(Timeout.Infinite, stop.Token);
                throw new InvalidOperationException("An endless wait ended.");
            }
            finally
            {
                Interlocked.Increment(ref finished);
            }
        }

        public Task<ProviderOutcome<ProviderArtworkReference>> GetPlaylistArtworkAsync(ProviderExecutionContext context,
            ProviderExternalResourceId playlistId) => AnswerAsync<ProviderArtworkReference>(context);

        public Task<ProviderOutcome<ProviderPage<ProviderTrackMetadata>>> SearchTracksAsync(ProviderExecutionContext context,
            ProviderMetadataSearchRequest request) => AnswerAsync<ProviderPage<ProviderTrackMetadata>>(context);

        public Task<ProviderOutcome<ProviderTrackMetadata>> GetTrackAsync(ProviderExecutionContext context,
            ProviderTrackLookupRequest request) => AnswerAsync<ProviderTrackMetadata>(context);

        public Task<ProviderOutcome<ProviderTrackMetadata>> LookupByIsrcAsync(ProviderExecutionContext context,
            ProviderIsrcLookupRequest request) => AnswerAsync<ProviderTrackMetadata>(context);

        public Task<ProviderOutcome<ProviderPage<ProviderAlbumMetadata>>> SearchAlbumsAsync(ProviderExecutionContext context,
            ProviderMetadataSearchRequest request) => AnswerAsync<ProviderPage<ProviderAlbumMetadata>>(context);

        public Task<ProviderOutcome<ProviderAlbumMetadata>> GetAlbumAsync(ProviderExecutionContext context,
            ProviderAlbumLookupRequest request) => AnswerAsync<ProviderAlbumMetadata>(context);

        public Task<ProviderOutcome<ProviderPage<ProviderArtistMetadata>>> SearchArtistsAsync(ProviderExecutionContext context,
            ProviderMetadataSearchRequest request) => AnswerAsync<ProviderPage<ProviderArtistMetadata>>(context);

        public Task<ProviderOutcome<ProviderArtistMetadata>> GetArtistAsync(ProviderExecutionContext context,
            ProviderArtistLookupRequest request) => AnswerAsync<ProviderArtistMetadata>(context);

        public Task<ProviderOutcome<ProviderPage<ProviderAlbumMetadata>>> GetArtistAlbumsAsync(ProviderExecutionContext context,
            ProviderArtistItemsRequest request) => AnswerAsync<ProviderPage<ProviderAlbumMetadata>>(context);

        public Task<ProviderOutcome<ProviderPage<ProviderTrackMetadata>>> GetArtistTracksAsync(ProviderExecutionContext context,
            ProviderArtistItemsRequest request) => AnswerAsync<ProviderPage<ProviderTrackMetadata>>(context);

        public Task<ProviderOutcome<ProviderPage<ProviderTrackMetadata>>> GetSimilarTracksAsync(ProviderExecutionContext context,
            ProviderSimilarTracksRequest request) => AnswerAsync<ProviderPage<ProviderTrackMetadata>>(context);

        public Task<ProviderOutcome<ProviderPage<ProviderArtistMetadata>>> GetSimilarArtistsAsync(ProviderExecutionContext context,
            ProviderSimilarArtistsRequest request) => AnswerAsync<ProviderPage<ProviderArtistMetadata>>(context);
    }
}
