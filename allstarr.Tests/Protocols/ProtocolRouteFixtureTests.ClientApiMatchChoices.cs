using System.Collections.Immutable;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using allstarr.Providers.Contracts;
using allstarr.Core.ClientApiV2;
using allstarr.Core.Identity;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    private const string ListedMatch = "/allstarr/v1/tracks/ext-deezer-song-listed/match";

    [Fact]
    public async Task ClientApi_MatchChoices_ASongOnlyEverListedIsNamedAndItsOtherCopiesCanBeChosen()
    {
        var services = new ChoiceServices("deezer", "qobuz", "tidal");
        services.Named["ext-deezer-song-listed"] = services.Song("deezer", "listed", "Golden Brown", "The Stranglers", "La Folie");
        services.Found = [services.Song("tidal", "other", "Golden Hour", "Somebody Else", "Another"),
            services.Song("qobuz", "copy", "Golden Brown", "The Stranglers", "Greatest Hits"),
            services.Song("deezer", "listed", "Golden Brown", "The Stranglers", "La Folie")];
        using var factory = services.Factory();
        using var client = services.Client(factory);

        var match = await ReadClientLyricsJsonAsync(client, ListedMatch);

        Assert.Equal("accepted", match["state"]!.GetValue<string>());
        Assert.Equal("deezer", match["current"]!["provider"]!["id"]!.GetValue<string>());
        Assert.Equal(["deezer", "qobuz"], ServicesOf(match).Order());
        var copy = match["candidates"]!.AsArray().Single(item => item!["provider"]!["id"]!.GetValue<string>() == "qobuz")!;
        Assert.Equal("Greatest Hits", copy["album"]!.GetValue<string>());
        Assert.True(copy["confidence"]!.GetValue<double>() > .8);

        using var response = await client.PutAsJsonAsync(ListedMatch, Choice(copy, match));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var chosen = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        Assert.Equal("pinned", chosen["state"]!.GetValue<string>());
        Assert.Equal("personal", chosen["authority"]!.GetValue<string>());
        Assert.Equal("Greatest Hits", chosen["current"]!["album"]!.GetValue<string>());
        var again = await ReadClientLyricsJsonAsync(client, ListedMatch);
        Assert.True(JsonNode.DeepEquals(chosen, again));
        // The list was kept: choosing from it and reading it again asked nobody.
        Assert.Equal(1, services.Searches);
        await using var db = await factory.Services.GetRequiredService<IDbContextFactory<AllstarrDbContext>>().CreateDbContextAsync();
        var saved = await db.ManualTrackOverrides.SingleAsync();
        Assert.Equal(("qobuz", "copy"), (saved.TargetProviderId, saved.TargetExternalId));
    }

    [Fact]
    public async Task ClientApi_MatchChoices_AnExtensionNamedLikeAnotherServiceSaysSo()
    {
        const string extension = "house-qobuz";
        var services = new ChoiceServices("deezer", "qobuz", extension)
        {
            Configure = collection => collection.AddProviderDescriptor(new ProviderDescriptor(extension, "Qobuz", "Fixture provider", ProviderOrigin.Extension, "1", "1",
                [new(ProviderCapabilityKind.Metadata, ProviderCapabilitySupportState.ConfiguredOnly, ProviderAccountRequirement.None, "1")],
                new ProviderPermissionDescriptor(), entryPoint: "index.js"))
        };
        services.Named["ext-deezer-song-listed"] = services.Song("deezer", "listed", "Golden Brown", "The Stranglers", "La Folie");
        services.Found = [services.Song("qobuz", "copy", "Golden Brown", "The Stranglers", "Greatest Hits"),
            services.Song(extension, "own", "Golden Brown", "The Stranglers", "Greatest Hits")];
        using var factory = services.Factory();
        using var client = services.Client(factory);

        var match = await ReadClientLyricsJsonAsync(client, ListedMatch);
        Assert.Equal([("deezer", "Deezer"), (extension, "Qobuz (extension)"), ("qobuz", "Qobuz")], Names(match));

        var own = match["candidates"]!.AsArray().Single(item => item!["provider"]!["id"]!.GetValue<string>() == extension)!;
        using var response = await client.PutAsJsonAsync(ListedMatch, Choice(own, match));
        var chosen = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        Assert.Equal("Qobuz (extension)", chosen["current"]!["provider"]!["name"]!.GetValue<string>());

        static (string, string)[] Names(JsonNode match) => match["candidates"]!.AsArray()
            .Select(item => (item!["provider"]!["id"]!.GetValue<string>(), item["provider"]!["name"]!.GetValue<string>())).Order().ToArray();
    }

    [Fact]
    public async Task ClientApi_MatchChoices_APlayedSongOffersTheLibrarysCopyFirst()
    {
        var services = new ChoiceServices("deezer", "qobuz");
        services.Found = [services.Song("qobuz", "copy", "Golden Brown", "The Stranglers", "La Folie")];
        using var factory = services.Factory();
        using var client = services.Client(factory);
        await services.RememberAsync(factory, services.Song("deezer", "listed", "Golden Brown", "The Stranglers", "La Folie"));
        var track = Guid.NewGuid();
        await using (var db = await factory.Services.GetRequiredService<IDbContextFactory<AllstarrDbContext>>().CreateDbContextAsync())
        {
            db.LibraryTracks.Add(new()
            {
                Id = track,
                OwnerUserId = await services.ListenerAsync(factory),
                Protocol = "jellyfin",
                BackendInstanceId = "primary",
                BackendLibraryId = "library",
                BackendItemId = "own",
                Title = "Golden Brown",
                Artist = "The Stranglers",
                Album = "La Folie",
                DurationMilliseconds = 210_000,
                FileIsrc = "GBAYE8100012",
                IndexedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
                Revision = 1
            });
            await db.SaveChangesAsync();
        }

        var match = await ReadClientLyricsJsonAsync(client, ListedMatch);

        var candidates = match["candidates"]!.AsArray();
        Assert.False(candidates[0]!["isExternal"]!.GetValue<bool>());
        Assert.Equal("GBAYE8100012", candidates[0]!["isrc"]!.GetValue<string>());
        Assert.Equal(["deezer", "qobuz"], candidates.Skip(1).Select(item => item!["provider"]!["id"]!.GetValue<string>()).Order());
        Assert.Empty(services.NamesAsked);
        using var response = await client.PutAsJsonAsync(ListedMatch, Choice(candidates[0]!, match));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var chosen = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        Assert.False(chosen["current"]!["isExternal"]!.GetValue<bool>());
        await using var saved = await factory.Services.GetRequiredService<IDbContextFactory<AllstarrDbContext>>().CreateDbContextAsync();
        Assert.Equal(track, (await saved.ManualTrackOverrides.SingleAsync()).LibraryTrackId);
        Assert.Equal("own", (await saved.LibraryTracks.SingleAsync()).BackendItemId);

        // The library's copy turned out to be the wrong one: the song as its own service has it can be picked instead.
        var original = chosen["candidates"]!.AsArray().Single(item => item!["provider"]!["id"]!.GetValue<string>() == "deezer")!;
        using var second = await client.PutAsJsonAsync(ListedMatch, Choice(original, chosen));
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        var back = JsonNode.Parse(await second.Content.ReadAsStringAsync())!;
        Assert.Equal("deezer", back["current"]!["provider"]!["id"]!.GetValue<string>());
    }

    [Fact]
    public async Task ClientApi_MatchChoices_ARecordingOnSeveralAlbumsOfOneServiceIsOneChoice()
    {
        var services = new ChoiceServices("deezer", "qobuz", "tidal");
        Song Copy(string provider, string id, string album, string isrc)
        {
            var song = services.Song(provider, id, "Golden Brown", "The Stranglers", album);
            song.Isrc = isrc;
            return song;
        }
        services.Named["ext-deezer-song-listed"] = Copy("deezer", "listed", "La Folie", "GBAYE8100012");
        services.Found = [Copy("deezer", "single", "Golden Brown", "GBAYE8100012"), Copy("deezer", "live", "The Hits", "GBAYE9500034"),
            Copy("qobuz", "album", "La Folie", "GBAYE8100012"), Copy("qobuz", "compilation", "Greatest Hits", "gbaye8100012"),
            Copy("tidal", "album", "La Folie", "GBAYE8100012")];
        using var factory = services.Factory();
        using var client = services.Client(factory);

        var match = await ReadClientLyricsJsonAsync(client, ListedMatch);

        // The song that plays now stays, and so does one copy on each other service. Another recording of it comes last.
        Assert.Equal(["deezer", "deezer", "qobuz", "tidal"], ServicesOf(match).Order());
        var last = match["candidates"]!.AsArray()[^1]!;
        Assert.Equal(("deezer", "The Hits"), (last["provider"]!["id"]!.GetValue<string>(), last["album"]!.GetValue<string>()));
        Assert.InRange(last["confidence"]!.GetValue<double>(), .1, .5);
        Assert.Contains("isrc_conflict", last["reasons"]!.AsArray().Select(reason => reason!.GetValue<string>()));

        using var response = await client.PutAsJsonAsync(ListedMatch, Choice(last, match));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("The Hits", JsonNode.Parse(await response.Content.ReadAsStringAsync())!["current"]!["album"]!.GetValue<string>());
    }

    [Fact]
    public async Task ClientApi_MatchChoices_ASourceThatIsDownHidesOnlyWhatItAloneKnows()
    {
        var services = new ChoiceServices("deezer", "qobuz") { Down = true };
        using var factory = services.Factory();
        using var client = services.Client(factory);

        // Nothing names the song: its source is down and nothing is stored of it.
        using (var unnamed = await client.GetAsync(ListedMatch)) await AssertClientApiError(unnamed, 404, "not_found");
        await services.RememberAsync(factory, services.Song("deezer", "listed", "Golden Brown", "The Stranglers", "La Folie"));
        var match = await ReadClientLyricsJsonAsync(client, ListedMatch);

        Assert.Equal(["deezer"], ServicesOf(match));
        Assert.Equal("accepted", match["state"]!.GetValue<string>());
    }

    [Fact]
    public async Task ClientApi_MatchChoices_AListenerWithoutServicesIsNotSearchedFor()
    {
        var services = new ChoiceServices();
        using var factory = services.Factory();
        using var client = services.Client(factory);
        using (var unnamed = await client.GetAsync(ListedMatch)) await AssertClientApiError(unnamed, 404, "not_found");
        await services.RememberAsync(factory, services.Song("deezer", "listed", "Golden Brown", "The Stranglers", "La Folie"));

        var match = await ReadClientLyricsJsonAsync(client, ListedMatch);

        Assert.Empty(match["candidates"]!.AsArray());
        Assert.Null(match["current"]);
        Assert.Equal(0, services.Searches);
    }

    [Fact]
    public async Task ClientApi_MatchChoices_CleanOnlyOffersOnlyCopiesKnownToBeClean()
    {
        var services = new ChoiceServices("deezer", "qobuz", "tidal", "amazon") { Filter = "CleanOnly" };
        services.Named["ext-deezer-song-listed"] = services.Song("deezer", "listed", "Golden Brown", "The Stranglers", "La Folie", 0);
        services.Found = [services.Song("qobuz", "explicit", "Golden Brown", "The Stranglers", "La Folie", 1),
            services.Song("tidal", "unknown", "Golden Brown", "The Stranglers", "La Folie"),
            services.Song("amazon", "clean", "Golden Brown", "The Stranglers", "La Folie", 3)];
        using var factory = services.Factory();
        using var client = services.Client(factory);

        var match = await ReadClientLyricsJsonAsync(client, ListedMatch);

        Assert.DoesNotContain("qobuz", ServicesOf(match));
        Assert.DoesNotContain("tidal", ServicesOf(match));
        var clean = match["candidates"]!.AsArray().Single(item => item!["provider"]!["id"]!.GetValue<string>() == "amazon")!;
        using var response = await client.PutAsJsonAsync(ListedMatch, Choice(clean, match));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task ClientApi_MatchChoices_ABatchReadsOnlyWhatIsKnown()
    {
        var services = new ChoiceServices("deezer", "qobuz");
        services.Found = [services.Song("qobuz", "copy", "Golden Brown", "The Stranglers", "La Folie")];
        using var factory = services.Factory();
        using var client = services.Client(factory);
        await services.RememberAsync(factory, services.Song("deezer", "listed", "Golden Brown", "The Stranglers", "La Folie"));

        using var response = await client.PostAsJsonAsync("/allstarr/v1/batch", new { requests = new[] { new { id = "match", path = ListedMatch } } });

        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        var read = JsonNode.Parse(await response.Content.ReadAsStringAsync())!["responses"]!["match"]!;
        Assert.Equal(200, read["status"]!.GetValue<int>());
        Assert.Equal(["deezer"], ServicesOf(read["body"]!));
        Assert.Equal(0, services.Searches);
    }

    // Its sign-in ran out for a moment, say. An app would otherwise tick a copy that nobody picked.
    [Fact]
    public async Task ClientApi_MatchChoices_APickedCopyStaysTheChoiceWhileItsSourceCannotPlay()
    {
        var services = new ChoiceServices("deezer", "qobuz");
        services.Found = [services.Song("qobuz", "copy", "Golden Brown", "The Stranglers", "Greatest Hits")];
        using var factory = services.Factory();
        using var client = services.Client(factory);
        await services.RememberAsync(factory, services.Song("deezer", "listed", "Golden Brown", "The Stranglers", "La Folie"));
        var match = await ReadClientLyricsJsonAsync(client, ListedMatch);
        var copy = match["candidates"]!.AsArray().Single(item => item!["provider"]!["id"]!.GetValue<string>() == "qobuz")!;
        Assert.Equal(V2Ids.TrackSource("ext-qobuz-song-copy"), copy["trackId"]!.GetValue<string>());
        (await client.PutAsJsonAsync(ListedMatch, Choice(copy, match))).EnsureSuccessStatusCode();

        services.Playable = ["deezer"];
        var away = await ReadClientLyricsJsonAsync(client, ListedMatch);

        Assert.Equal("pinned", away["state"]!.GetValue<string>());
        Assert.Equal(copy["candidateId"]!.GetValue<string>(), away["current"]!["candidateId"]!.GetValue<string>());
        Assert.Equal(["deezer", "qobuz"], ServicesOf(away).Order());
    }

    [Fact]
    public async Task ClientApi_MatchChoices_TheCopyThatPlaysWithoutAChoiceStaysListed()
    {
        var services = new ChoiceServices("tidal", "deezer", "qobuz");
        services.Found = [services.Song("qobuz", "copy", "Golden Brown", "The Stranglers", "Greatest Hits")];
        using var factory = services.Factory();
        using var client = services.Client(factory);
        await services.RememberAsync(factory, services.Song("deezer", "listed", "Golden Brown", "The Stranglers", "La Folie"));
        await using (var db = await factory.Services.GetRequiredService<IDbContextFactory<AllstarrDbContext>>().CreateDbContextAsync())
        {
            var recording = Guid.NewGuid();
            db.CanonicalRecordings.Add(new()
            {
                Id = recording,
                CreatedByUserId = await services.ListenerAsync(factory),
                PublicId = CanonicalRecordingRecord.DefaultPublicId(recording),
                Title = "Golden Brown",
                Revision = 1
            });
            foreach (var (provider, id) in new[] { ("deezer", "listed"), ("tidal", "same") })
                db.ProviderTrackIdentities.Add(new()
                {
                    Id = Guid.NewGuid(),
                    CanonicalRecordingId = recording,
                    ProviderId = provider,
                    ResourceKind = ProviderResourceKind.Track,
                    CatalogNamespace = "default",
                    Scope = ProviderIdentityScope.Catalog,
                    ExternalId = id,
                    ExternalIdHash = ClientMatchPayloadHash(id),
                    Verification = ProviderIdentityVerification.Verified,
                    VerificationMethod = "fixture",
                    DecisionVersion = 1,
                    VerifiedAt = DateTimeOffset.UtcNow,
                    CreatedAt = DateTimeOffset.UtcNow,
                    UpdatedAt = DateTimeOffset.UtcNow
                });
            await db.SaveChangesAsync();
        }
        var match = await ReadClientLyricsJsonAsync(client, ListedMatch);
        Assert.Equal("tidal", match["current"]!["provider"]!["id"]!.GetValue<string>());
        var copy = match["candidates"]!.AsArray().Single(item => item!["provider"]!["id"]!.GetValue<string>() == "qobuz")!;

        using var response = await client.PutAsJsonAsync(ListedMatch, Choice(copy, match));

        var chosen = JsonNode.Parse(await response.Content.ReadAsStringAsync())!;
        Assert.Equal("qobuz", chosen["current"]!["provider"]!["id"]!.GetValue<string>());
        Assert.Equal(["deezer", "qobuz", "tidal"], ServicesOf(chosen).Order());
    }

    private static string[] ServicesOf(JsonNode match) =>
        match["candidates"]!.AsArray().Select(item => item!["provider"]!["id"]!.GetValue<string>()).ToArray();

    private static object Choice(JsonNode candidate, JsonNode match) =>
        new { candidateId = candidate["candidateId"]!.GetValue<string>(), expectedRevision = match["revision"]!.GetValue<string>() };

    // The listener's services, in their order: what they find, and what each song is called.
    private sealed class ChoiceServices(params string[] order)
    {
        public Dictionary<string, Song> Named { get; } = [];
        public List<string> NamesAsked { get; } = [];
        public List<Song> Found { get; set; } = [];
        public bool Down { get; init; }
        public string Filter { get; init; } = "All";
        public string[] Playable { get; set; } = order;
        public int Searches { get; private set; }
        public Action<IServiceCollection>? Configure { get; init; }

        public Song Song(string provider, string id, string title, string artist, string album, int? explicitness = null) => new()
        {
            Id = $"ext-{provider}-song-{id}",
            ExternalProvider = provider,
            ExternalId = id,
            Title = title,
            Artist = artist,
            Album = album,
            Duration = 210,
            ExplicitContentLyrics = explicitness
        };

        public ProtocolFactory Factory()
        {
            ProtocolFactory? factory = null;
            factory = ClientMatchFactory(false, order: Playable, filter: Filter, configure: Configure, gatewaySetup: gateway =>
            {
                gateway.Setup(item => item.GetPlayableProviderOrderAsync(It.IsAny<ProviderActorContext>(), It.IsAny<CancellationToken>())).ReturnsAsync(() => Playable);
                gateway.Setup(item => item.SearchPlayableSongsWithinAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<int>(), It.IsAny<TimeSpan>()))
                    .Returns(() =>
                    {
                        Searches++;
                        return Down ? throw new HttpRequestException("down") : Task.FromResult<IReadOnlyList<Song>>(Found);
                    });
                gateway.Setup(item => item.NameSongAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>()))
                    .Returns(async (ProtocolExecutionContext _, string id) =>
                    {
                        NamesAsked.Add(id);
                        if (Down || (Named.GetValueOrDefault(id) ?? Found.FirstOrDefault(song => song.Id == id)) is not { } song) return false;
                        await RememberAsync(factory!, song);
                        return true;
                    });
                gateway.Setup(item => item.GetStoredSongAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<string>()))
                    .ReturnsAsync((ProtocolExecutionContext _, string provider, string id) =>
                        Named.Values.Concat(Found).FirstOrDefault(song => song.ExternalProvider == provider && song.ExternalId == id));
            });
            return factory;
        }

        public HttpClient Client(ProtocolFactory factory)
        {
            var client = CreateClientApiClient(factory);
            client.DefaultRequestHeaders.Add("X-Emby-Token", "listener-token");
            return client;
        }

        public async Task<Guid> ListenerAsync(ProtocolFactory factory) =>
            (await factory.Services.GetRequiredService<BackendIdentityResolver>().ResolveAsync(new("Jellyfin", "listener")))!.UserId;

        public async Task RememberAsync(ProtocolFactory factory, Song song)
        {
            var payload = JsonSerializer.Serialize(new { song.Title, song.Artist, song.Album, DurationMilliseconds = song.Duration * 1000L, song.Isrc, song.ExplicitContentLyrics });
            var owner = await ListenerAsync(factory);
            await using var db = await factory.Services.GetRequiredService<IDbContextFactory<AllstarrDbContext>>().CreateDbContextAsync();
            db.ExternalMetadataSnapshots.Add(new()
            {
                Id = Guid.NewGuid(),
                OwnerUserId = owner,
                BackendInstanceId = "primary",
                BackendPrincipalId = "listener",
                Protocol = "jellyfin",
                ProviderId = song.ExternalProvider!,
                ResourceKind = "track",
                ExternalIdHash = ClientMatchPayloadHash(song.ExternalId!),
                SnapshotVersion = 1,
                RetrievedAt = DateTimeOffset.UtcNow,
                PayloadJson = payload,
                PayloadSha256 = ClientMatchPayloadHash(payload)
            });
            await db.SaveChangesAsync();
        }
    }
}
