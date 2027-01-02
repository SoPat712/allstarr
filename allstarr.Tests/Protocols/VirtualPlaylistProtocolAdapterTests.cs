using Microsoft.AspNetCore.Http;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using allstarr.Controllers;
using allstarr.Core.Matching;
using allstarr.Core.Playlists;
using allstarr.Core.Protocols;
using allstarr.Core.Protocols.Jellyfin;
using allstarr.Core.Protocols.Subsonic;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using allstarr.Services.Jellyfin;
using allstarr.Services.Subsonic;
using Microsoft.AspNetCore.Mvc;
using Moq;

namespace allstarr.Tests;

public sealed partial class VirtualPlaylistProtocolAdapterTests
{
    private static readonly Guid LinkId = Guid.Parse("0198a537-719c-7ea8-9e5a-17e1f2f963f0");
    private static readonly string ProtocolId = PlaylistVirtualizationService.CreateProtocolId(LinkId);

    [Theory]
    [InlineData(ProtocolKind.Jellyfin, "json", false)]
    [InlineData(ProtocolKind.Jellyfin, "json", true)]
    [InlineData(ProtocolKind.Subsonic, "json", false)]
    [InlineData(ProtocolKind.Subsonic, "xml", false)]
    public async Task ResolvedPlaylistSourceProvenancePreservesUnrestrictedResponses(ProtocolKind protocol, string format, bool fullExternal)
    {
        var local = new LibraryTrackRecord { BackendItemId = "native", Title = "Local", Artist = "Artist", Album = "Album" };
        var library = new Dictionary<string, LibraryTrackRecord> { [local.BackendItemId] = local };
        var tracks = new[] { "local", "external" }.Select(route => PlaylistVirtualizationService.ToResolvedVirtualTrack(
            new DurablePlaylistEntryProjection(route == "local" ? 0 : 1, Guid.NewGuid(), "selected", "External", ["Artist"], "Album",
                null, 180_000, null, null, TrackMatchState.Accepted, route == "local" ? local.BackendItemId : null,
                route, route == "local" ? null : "deezer", [new("deezer", "selected")]),
            library, "spotify", sourceMetadata: new(IsExplicit: false), sourceExternalId: "source")).ToArray();
        var model = Model() with { ProjectionMode = PlaylistProjectionMode.Resolved, Tracks = tracks };
        var legacy = tracks.Select(track => track with
        {
            SourceProviderId = track.RouteKind == TrackRouteKind.Local ? "spotify" : track.RouteProviderId,
            SourceExternalId = track.RouteKind == TrackRouteKind.Local ? null : track.RouteExternalId
        }).ToArray();

        async Task<string> Response(VirtualPlaylistTrack[] entries)
        {
            var service = new StubVirtualizationService(model with { Tracks = entries });
            if (protocol == ProtocolKind.Jellyfin)
            {
                var adapter = new JellyfinVirtualPlaylistProtocolAdapter(service, new StubMutationResolver(null),
                    responseBuilder: fullExternal ? new JellyfinResponseBuilder() : null);
                return JsonSerializer.Serialize(Assert.IsType<JsonResult>(await adapter.ReadItemsAsync(Context(protocol), ProtocolId, default)).Value);
            }
            var subsonic = new SubsonicVirtualPlaylistProtocolAdapter(service, new StubMutationResolver(null));
            var response = await subsonic.ReadAsync(Context(protocol), ProtocolId, format, default);
            return format == "json" ? JsonSerializer.Serialize(Assert.IsType<JsonResult>(response).Value)
                : Assert.IsType<ContentResult>(response).Content!;
        }

        Assert.Equal(await Response(legacy), await Response(tracks));
    }

    [Theory]
    [InlineData(ProtocolKind.Jellyfin)]
    [InlineData(ProtocolKind.Subsonic)]
    public async Task CleanOnlyPlaylistDoesNotCertifyAnExplicitSelectedRouteFromCleanSourceMetadata(ProtocolKind protocol)
    {
        var track = Model().Tracks[2] with
        {
            RouteKind = TrackRouteKind.External,
            RouteProviderId = "deezer",
            RouteExternalId = "explicit",
            SourceProviderId = "spotify",
            SourceExternalId = "clean",
            SourceMetadata = new(IsExplicit: false)
        };
        var service = new StubVirtualizationService(Model() with { Tracks = [track] });
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        gateway.Setup(item => item.GetStoredSongAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "explicit"))
            .ReturnsAsync(new Song { Id = "explicit", ExplicitContentLyrics = 1 });
        var context = Context(protocol) with
        {
            Policy = new allstarr.Core.Settings.EffectiveProviderPolicySnapshot(
                System.Collections.Immutable.ImmutableDictionary<allstarr.Providers.Contracts.ProviderCapabilityKind,
                    System.Collections.Immutable.ImmutableArray<string>>.Empty,
                System.Collections.Immutable.ImmutableHashSet<string>.Empty, "Lossless", 0.07)
            { Preferences = new("CleanOnly") }
        };
        if (protocol == ProtocolKind.Jellyfin)
        {
            var adapter = new JellyfinVirtualPlaylistProtocolAdapter(service, new StubMutationResolver(null), providerGateway: gateway.Object);
            using var json = JsonDocument.Parse(JsonSerializer.Serialize(Assert.IsType<JsonResult>(await adapter.ReadItemsAsync(context, ProtocolId, default)).Value));
            Assert.Empty(json.RootElement.GetProperty("Items").EnumerateArray());
        }
        else
        {
            var adapter = new SubsonicVirtualPlaylistProtocolAdapter(service, new StubMutationResolver(null), providerGateway: gateway.Object);
            using var json = JsonDocument.Parse(JsonSerializer.Serialize(Assert.IsType<JsonResult>(await adapter.ReadAsync(context, ProtocolId, "json", default)).Value));
            Assert.Empty(json.RootElement.GetProperty("subsonic-response").GetProperty("playlist").GetProperty("entry").EnumerateArray());
        }
        gateway.Verify(item => item.GetStoredSongAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "explicit"), Times.Once);
        gateway.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(ProtocolKind.Jellyfin, "json", false)]
    [InlineData(ProtocolKind.Jellyfin, "json", true)]
    [InlineData(ProtocolKind.Subsonic, "json", false)]
    [InlineData(ProtocolKind.Subsonic, "json", true)]
    [InlineData(ProtocolKind.Subsonic, "xml", false)]
    [InlineData(ProtocolKind.Subsonic, "xml", true)]
    public async Task CleanOnlyPlaylistSubstitutesCleanRecordingAndPreservesSourceIdentity(ProtocolKind protocol, string format, bool local)
    {
        var original = Model().Tracks[2] with
        {
            BackendItemId = "explicit",
            Title = "Track",
            Artist = "Artist",
            Album = "Album",
            DurationMilliseconds = 180000,
            RouteKind = local ? TrackRouteKind.Local : TrackRouteKind.External,
            SourceMetadata = new(IsExplicit: true)
        };
        var model = Model() with { Tracks = [original, original with { BackendItemId = "unknown", SourceMetadata = new(IsExplicit: null) }] };
        var service = new StubVirtualizationService(model);
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        gateway.Setup(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), "Track Artist", 20, 0, 0, null))
            .ReturnsAsync(new allstarr.Models.Search.SearchResult
            {
                Songs = [new Song { Id = "ext-deezer-song-clean", Title = "Track (Clean)", Artist = "Artist", Album = "Album",
                    Duration = 180, ExplicitContentLyrics = 3, ExternalProvider = "deezer", ExternalId = "clean" }]
            });
        var context = Context(protocol) with
        {
            Policy = new allstarr.Core.Settings.EffectiveProviderPolicySnapshot(
                System.Collections.Immutable.ImmutableDictionary<allstarr.Providers.Contracts.ProviderCapabilityKind,
                    System.Collections.Immutable.ImmutableArray<string>>.Empty,
                System.Collections.Immutable.ImmutableHashSet<string>.Empty, "Lossless", 0.07)
            { Preferences = new("CleanOnly", false, false) }
        };
        if (protocol == ProtocolKind.Jellyfin)
        {
            var adapter = new JellyfinVirtualPlaylistProtocolAdapter(service, new StubMutationResolver(null), providerGateway: gateway.Object);
            var result = Assert.IsType<JsonResult>(await adapter.ReadItemsAsync(context, ProtocolId, default));
            using var json = JsonDocument.Parse(JsonSerializer.Serialize(result.Value));
            var row = Assert.Single(json.RootElement.GetProperty("Items").EnumerateArray());
            Assert.Equal("ext-deezer-song-clean", row.GetProperty("Id").GetString());
            Assert.Equal("explicit", row.GetProperty("OriginalItemId").GetString());
            Assert.Equal("Clean", row.GetProperty("OfficialRating").GetString());
        }
        else
        {
            var adapter = new SubsonicVirtualPlaylistProtocolAdapter(service, new StubMutationResolver(null), providerGateway: gateway.Object);
            var result = await adapter.ReadAsync(context, ProtocolId, format, default);
            if (format == "json")
            {
                using var json = JsonDocument.Parse(JsonSerializer.Serialize(Assert.IsType<JsonResult>(result).Value));
                var row = Assert.Single(json.RootElement.GetProperty("subsonic-response").GetProperty("playlist").GetProperty("entry").EnumerateArray());
                Assert.Equal("ext-deezer-song-clean", row.GetProperty("id").GetString());
                Assert.Equal("explicit", row.GetProperty("originalItemId").GetString());
            }
            else
            {
                var row = Assert.Single(XDocument.Parse(Assert.IsType<ContentResult>(result).Content!).Descendants(), item => item.Name.LocalName == "entry");
                Assert.Equal("ext-deezer-song-clean", row.Attribute("id")!.Value);
                Assert.Equal("explicit", row.Attribute("originalItemId")!.Value);
            }
        }
        Assert.Equal("explicit", model.Tracks[0].BackendItemId);
        Assert.True(model.Tracks[0].SourceMetadata!.IsExplicit);
        gateway.Verify(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), "Track Artist", 20, 0, 0, null), Times.Once);
        gateway.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task JellyfinPlaylistEntries_IncludeOccurrenceIdentityAndFullFields(bool includeFields)
    {
        var model = Model() with
        {
            ProjectionMode = PlaylistProjectionMode.Resolved,
            Tracks =
            [
                new(0, "ext-deezer-song-1", "Track", "Artist", "Album", null, 180_000, null,
                    TrackMatchState.Accepted, RouteKind: TrackRouteKind.External,
                    RouteProviderId: "deezer", RouteExternalId: "1", NativePlaylistEntryId: "entry-7")
            ]
        };
        var adapter = new JellyfinVirtualPlaylistProtocolAdapter(new StubVirtualizationService(model),
            new StubMutationResolver(null), responseBuilder: new JellyfinResponseBuilder());
        var result = Assert.IsType<JsonResult>(await adapter.ReadItemsAsync(Context(ProtocolKind.Jellyfin),
            ProtocolId, null, includeFields ? FullQuery() : null, default));
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(result.Value));
        var item = Assert.Single(json.RootElement.GetProperty("Items").EnumerateArray());
        Assert.Equal("entry-7", item.GetProperty("PlaylistItemId").GetString());
        foreach (var field in new[] { "ParentId", "MediaSources", "MediaStreams", "ProviderIds", "Genres", "GenreItems" })
            Assert.True(item.TryGetProperty(field, out _));
        foreach (var field in new[] { "AudioInfo", "SupportsSync", "ParentLogoItemId", "ParentBackdropItemId" })
            Assert.False(item.TryGetProperty(field, out _));
    }

    [Fact]
    public void JellyfinVirtualPlaylist_HasTheSameKeysAsNativeSummary()
    {
        var http = new DefaultHttpContext();
        http.Request.Path = "/Items";
        http.Request.QueryString = new QueryString("?Fields=DateCreated,Etag,ParentId,Path,SortName,ProviderIds,ChildCount,Overview");
        var adapter = new JellyfinVirtualPlaylistProtocolAdapter(new StubVirtualizationService(Model()),
            new StubMutationResolver(null), httpContexts: new HttpContextAccessor { HttpContext = http });
        var created = DateTimeOffset.Parse("2026-10-01T00:00:00Z");
        var model = Model() with { CreatedAt = created };
        var item = adapter.ToItem(model, serverId: "fixture-server");
        using var native = JsonDocument.Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "Jellyfin", "native-playlist-summary.json")));
        Assert.Equal(native.RootElement.EnumerateObject().Select(property => property.Name).Order(), item.Keys.Order());
        Assert.IsType<Dictionary<string, object>>(item["ImageBlurHashes"]);
        Assert.Equal(created.UtcDateTime.ToString("O"), item["DateCreated"]);
        Assert.NotEqual(item["Etag"], adapter.ToItem(model with { SnapshotId = Guid.NewGuid() })["Etag"]);
    }

    [Fact]
    public async Task JellyfinMixPlaylists_CarryMixFieldsAndSongReasons()
    {
        var model = Model() with
        {
            PlaylistKind = "Mix",
            Mix = new("daily-2", "madeForYou", null, DateTimeOffset.Parse("2026-11-08T12:00:00Z")),
            Tracks = [Model().Tracks[0] with { Reason = "Played 12 times lately" }, Model().Tracks[1]]
        };
        var adapter = new JellyfinVirtualPlaylistProtocolAdapter(new StubVirtualizationService(model), new StubMutationResolver(null));
        var item = adapter.ToItem(model);
        Assert.Equal("Mix", item["AllstarrPlaylistKind"]);
        Assert.Equal("daily-2", item["AllstarrMixKind"]);
        Assert.Equal("madeForYou", item["AllstarrMixSection"]);
        Assert.Equal("ready", item["AllstarrMixState"]);
        Assert.Equal("2026-11-08T12:00:00.0000000Z", item["DateLastContentAdded"]);
        Assert.False(item.ContainsKey("AllstarrMixSource"));
        Assert.Equal("listenbrainz", adapter.ToItem(model with { Mix = new("external", "yourServices", "listenbrainz", null) })["AllstarrMixSource"]);
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(Assert.IsType<JsonResult>(
            await adapter.ReadItemsAsync(Context(ProtocolKind.Jellyfin), ProtocolId, default)).Value));
        var rows = json.RootElement.GetProperty("Items").EnumerateArray().ToArray();
        Assert.Contains(rows, row => row.TryGetProperty("AllstarrReason", out var reason) && reason.GetString() == "Played 12 times lately");
        Assert.Single(rows, row => row.TryGetProperty("AllstarrReason", out _));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Yours")]
    [InlineData("Feed")]
    [InlineData("Followed")]
    public void JellyfinPlaylistItem_CarriesWhoseThePlaylistIs(string? kind)
    {
        var adapter = new JellyfinVirtualPlaylistProtocolAdapter(new StubVirtualizationService(Model()), new StubMutationResolver(null));
        var item = adapter.ToItem(Model() with { PlaylistKind = kind });
        Assert.Equal(kind, item.GetValueOrDefault("AllstarrPlaylistKind"));
        Assert.Equal(kind != null, item.ContainsKey("AllstarrPlaylistKind"));
    }

    [Theory]
    [InlineData("The Classics", "classics")]
    [InlineData("For the Fam", "for fam")]
    [InlineData("The B-Side 2", "bside 0000000002")]
    public void JellyfinPlaylistSortName_UsesNativeDefaultNormalization(string name, string expected)
    {
        var adapter = new JellyfinVirtualPlaylistProtocolAdapter(new StubVirtualizationService(Model()), new StubMutationResolver(null));
        Assert.Equal(expected, adapter.ToItem(Model() with { Name = name })["SortName"]);
    }

    [Theory]
    [InlineData("Weekly Jams for avery_listens, week of 2026-10-12 Mon", "Weekly Jams")]
    [InlineData("Weekly Exploration for avery_listens, week of 2026-10-12 Mon", "Weekly Exploration")]
    [InlineData("Other playlist", "Other playlist")]
    public void JellyfinPlaylistDisplayName_PreservesRawTitle(string raw, string expected)
    {
        var adapter = new JellyfinVirtualPlaylistProtocolAdapter(new StubVirtualizationService(Model()), new StubMutationResolver(null));
        var model = Model() with { SourceProviderId = "listenbrainz", Name = raw };
        Assert.Equal(expected, adapter.ToItem(model)["Name"]);
        Assert.Equal(raw, model.Name);
    }

    [Fact]
    public async Task JellyfinRead_PreservesEverySourceRowWithoutInventingPlayback()
    {
        var adapter = new JellyfinVirtualPlaylistProtocolAdapter(
            new StubVirtualizationService(Model()),
            new StubMutationResolver(null));
        var result = Assert.IsType<JsonResult>(await adapter.ReadItemsAsync(
            Context(ProtocolKind.Jellyfin), ProtocolId, null, FullQuery(), CancellationToken.None));
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(result.Value));
        var items = json.RootElement.GetProperty("Items");

        Assert.Equal(3, items.GetArrayLength());
        Assert.Equal("jellyfin-local-b", items[0].GetProperty("Id").GetString());
        Assert.Equal(3, items[0].GetProperty("IndexNumber").GetInt32());
        Assert.Equal("jellyfin-local-a", items[1].GetProperty("Id").GetString());
        var unresolved = items[2];
        Assert.Equal("Missing [A]", unresolved.GetProperty("Name").GetString());
        Assert.Equal("allstarr-unresolved-source-hash", unresolved.GetProperty("Id").GetString());
        Assert.Equal("None", unresolved.GetProperty("PlayAccess").GetString());
        Assert.False(unresolved.GetProperty("CanDownload").GetBoolean());
        Assert.Empty(unresolved.GetProperty("MediaSources").EnumerateArray());
        Assert.Equal("apple-music",
            unresolved.GetProperty("ProviderIds").GetProperty("AllstarrSource").GetString());
        Assert.All(items.EnumerateArray(), item =>
            Assert.Equal(ProtocolId, item.GetProperty("ParentId").GetString()));
        Assert.All(items.EnumerateArray(), item =>
        {
            var id = item.GetProperty("Id").GetString();
            var userData = item.GetProperty("UserData");
            Assert.Equal(id, userData.GetProperty("ItemId").GetString());
            Assert.Equal(id, userData.GetProperty("Key").GetString());
        });
        Assert.All(items.EnumerateArray(), item =>
        {
            Assert.Empty(item.GetProperty("ArtistItems").EnumerateArray());
            Assert.Empty(item.GetProperty("AlbumArtists").EnumerateArray());
        });
    }

    [Fact]
    public async Task JellyfinList_PublishesCompleteDiscoverablePlaylistSummaries()
    {
        var adapter = new JellyfinVirtualPlaylistProtocolAdapter(
            new StubVirtualizationService(Model()),
            new StubMutationResolver(null));

        var item = Assert.Single(await adapter.ListItemsAsync(
            Context(ProtocolKind.Jellyfin), CancellationToken.None));

        Assert.Equal(ProtocolId, item["Id"]);
        Assert.Equal("Road Trip", item["Name"]);
        Assert.Equal("Playlist", item["Type"]);
        Assert.Equal("Audio", item["MediaType"]);
        Assert.Equal(3, item["ChildCount"]);
        Assert.True((long)item["RunTimeTicks"]! > 0);
        var userData = Assert.IsType<Dictionary<string, object>>(item["UserData"]);
        Assert.Equal(ProtocolId, userData["ItemId"]);
        Assert.Equal(ProtocolId, userData["Key"]);
        Assert.True(item.ContainsKey("ProviderIds"));
        var definitionResult = Assert.IsType<JsonResult>(await adapter.ReadDefinitionAsync(
            Context(ProtocolKind.Jellyfin), ProtocolId, CancellationToken.None));
        using var definition = JsonDocument.Parse(JsonSerializer.Serialize(definitionResult.Value));
        Assert.False(definition.RootElement.GetProperty("OpenAccess").GetBoolean());
        Assert.Empty(definition.RootElement.GetProperty("Shares").EnumerateArray());
        Assert.Equal(
            ["jellyfin-local-b", "jellyfin-local-a", "allstarr-unresolved-source-hash"],
            definition.RootElement.GetProperty("ItemIds").EnumerateArray()
                .Select(value => value.GetString()!).ToArray());
        Assert.Equal(
            "ext-apple-music-playlist-source-playlist",
            await adapter.GetImageSourceIdAsync(
                Context(ProtocolKind.Jellyfin), ProtocolId, CancellationToken.None));
        Assert.Null(await adapter.GetImageSourceIdAsync(null, ProtocolId, CancellationToken.None));
    }

    [Theory]
    [InlineData("")]
    [InlineData("?Fields=Genres")]
    public async Task JellyfinPlaylistDetail_IgnoresListingFieldSelection(string query)
    {
        var http = new DefaultHttpContext();
        http.Request.Path = $"/Items/{ProtocolId}";
        http.Request.QueryString = new QueryString(query);
        var adapter = new JellyfinVirtualPlaylistProtocolAdapter(
            new StubVirtualizationService(Model()), new StubMutationResolver(null),
            httpContexts: new HttpContextAccessor { HttpContext = http });
        var result = Assert.IsType<JsonResult>(await adapter.ReadItemAsync(
            Context(ProtocolKind.Jellyfin), ProtocolId, CancellationToken.None));
        var item = Assert.IsType<Dictionary<string, object?>>(result.Value);
        Assert.Equal(3, item["ChildCount"]);
        Assert.True(item.ContainsKey("ProviderIds"));
        Assert.True(item.ContainsKey("Overview"));
        Assert.False(item.ContainsKey("PlaylistItemId"));
    }

    [Fact]
    public async Task JellyfinList_PublishesWritableHybridProjection()
    {
        var adapter = new JellyfinVirtualPlaylistProtocolAdapter(
            new StubVirtualizationService(Model()),
            new StubMutationResolver(
                new PlaylistMutationRoute(true, "backend-playlist")));

        Assert.Equal(
            ProtocolId,
            Assert.Single(await adapter.ListItemsAsync(
                Context(ProtocolKind.Jellyfin), CancellationToken.None))["Id"]);
    }

    [Fact]
    public async Task JellyfinSourceRead_KeepsSourceMetadataWithoutNativeMediaFacts()
    {
        var source = Model() with
        {
            ProjectionMode = PlaylistProjectionMode.Source,
            Tracks =
            [
                new(0, "jellyfin-local-a", "Source title", "Source artist", "Source album",
                    null, 1_000, "ext-spotify-song-source-a", TrackMatchState.Accepted,
                    "spotify", "source-a", TrackRouteKind.Local,
                    SourceIdentity: new("spotify", Guid.NewGuid(), "source-hash", "revision-7", 7, "source-a"),
                    SourceMetadata: new("Source title", ["Source artist", "Second artist"],
                        "Source album", 1_000, "spotify", "USRC17607839"))
            ]
        };
        var adapter = new JellyfinVirtualPlaylistProtocolAdapter(
            new StubVirtualizationService(source),
            new StubMutationResolver(null));

        var result = Assert.IsType<JsonResult>(await adapter.ReadItemsAsync(
            Context(ProtocolKind.Jellyfin), ProtocolId, null, FullQuery(), CancellationToken.None));
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(result.Value));
        var item = json.RootElement.GetProperty("Items")[0];

        Assert.Equal("Source title [A]", item.GetProperty("Name").GetString());
        Assert.Contains("Source artist", item.GetProperty("Artists")[0].GetString(), StringComparison.Ordinal);
        Assert.Contains("Second artist", item.GetProperty("Artists")[1].GetString(), StringComparison.Ordinal);
        Assert.Equal("Virtual", item.GetProperty("LocationType").GetString());
        Assert.Empty(item.GetProperty("MediaSources").EnumerateArray());
        Assert.Equal("spotify", item.GetProperty("ProviderIds").GetProperty("AllstarrSource").GetString());
        Assert.Equal("source-a", item.GetProperty("ProviderIds").GetProperty("spotify").GetString());
        Assert.Equal("source-hash", item.GetProperty("ProviderIds").GetProperty("AllstarrSourceHash").GetString());
        Assert.Equal("revision-7", item.GetProperty("ProviderIds").GetProperty("AllstarrSourceRevision").GetString());
        Assert.Equal("USRC17607839", item.GetProperty("ProviderIds").GetProperty("ISRC").GetString());
    }

    [Fact]
    public async Task JellyfinResolvedRead_HydratesExternalArtistRelationships()
    {
        var model = Model() with
        {
            ProjectionMode = PlaylistProjectionMode.Resolved,
            Tracks =
            [
                new(0, "ext-apple-download-song-101", "Source title", "Source artist", null,
                    null, 1_000, null, TrackMatchState.Accepted,
                    RouteKind: TrackRouteKind.External, RouteProviderId: "apple-download",
                    RouteExternalId: "101")
            ]
        };
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        gateway.Setup(item => item.GetSongAsync(
                It.IsAny<ProtocolExecutionContext>(), "apple-download", "101"))
            .ReturnsAsync(new Song
            {
                Id = "ext-apple-download-song-101",
                Title = "Provider title",
                Artist = "Provider artist",
                Artists = ["Provider artist"],
                ArtistId = "ext-apple-download-artist-201",
                ArtistIds = ["ext-apple-download-artist-201"],
                Album = "Provider album",
                AlbumId = "ext-apple-download-album-301",
                ExternalProvider = "apple-download",
                ExternalId = "101",
                IsLocal = false
            });
        var adapter = new JellyfinVirtualPlaylistProtocolAdapter(
            new StubVirtualizationService(model),
            new StubMutationResolver(null),
            responseBuilder: new JellyfinResponseBuilder(),
            providerGateway: gateway.Object);

        var result = Assert.IsType<JsonResult>(await adapter.ReadItemsAsync(
            Context(ProtocolKind.Jellyfin), ProtocolId, null, FullQuery(), CancellationToken.None));
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(result.Value));
        var item = json.RootElement.GetProperty("Items")[0];

        Assert.Equal("Provider artist [A]", item.GetProperty("Artists")[0].GetString());
        Assert.Equal("ext-apple-download-artist-201",
            item.GetProperty("ArtistItems")[0].GetProperty("Id").GetString());
        Assert.Equal("ext-apple-download-artist-201",
            item.GetProperty("AlbumArtists")[0].GetProperty("Id").GetString());
        Assert.Equal("ext-apple-download-album-301", item.GetProperty("AlbumId").GetString());
        gateway.VerifyAll();
    }

    [Theory]
    [InlineData(PlaylistProjectionMode.Resolved, TrackRouteKind.Unresolved, false)]
    [InlineData(PlaylistProjectionMode.Resolved, TrackRouteKind.Unresolved, true)]
    [InlineData(PlaylistProjectionMode.Resolved, TrackRouteKind.External, false)]
    [InlineData(PlaylistProjectionMode.Resolved, TrackRouteKind.External, true)]
    [InlineData(PlaylistProjectionMode.Source, TrackRouteKind.Local, false)]
    [InlineData(PlaylistProjectionMode.Source, TrackRouteKind.Local, true)]
    [InlineData(PlaylistProjectionMode.Source, TrackRouteKind.External, false)]
    [InlineData(PlaylistProjectionMode.Source, TrackRouteKind.External, true)]
    public async Task JellyfinPlaylistTitles_UseNeutralLabelsWithoutChangingIdentity(
        PlaylistProjectionMode projection, TrackRouteKind route, bool isExplicit)
    {
        var model = Model() with
        {
            ProjectionMode = projection,
            Tracks =
            [
                new(0, "fixture-item", "Track", "Artist", "Album", null, 1_000, null,
                    TrackMatchState.Accepted, "spotify", "source-item", route,
                    RouteProviderId: "deezer", RouteExternalId: "route-item",
                    SourceMetadata: new(IsExplicit: isExplicit))
            ]
        };
        var adapter = new JellyfinVirtualPlaylistProtocolAdapter(
            new StubVirtualizationService(model), new StubMutationResolver(null),
            responseBuilder: new JellyfinResponseBuilder());
        var result = Assert.IsType<JsonResult>(await adapter.ReadItemsAsync(
            Context(ProtocolKind.Jellyfin), ProtocolId, null, FullQuery(), CancellationToken.None));
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(result.Value));
        var item = Assert.Single(json.RootElement.GetProperty("Items").EnumerateArray());

        Assert.Equal(isExplicit ? "Track [A]/[E]" : "Track [A]", item.GetProperty("Name").GetString());
        Assert.Equal("fixture-item", item.GetProperty("Id").GetString());
        Assert.Equal("Album [A]",
            item.GetProperty("Album").GetString());
        Assert.Equal("Track", model.Tracks[0].Title);
        if (route == TrackRouteKind.Unresolved)
        {
            Assert.Equal("None", item.GetProperty("PlayAccess").GetString());
            Assert.Empty(item.GetProperty("MediaSources").EnumerateArray());
        }
    }

    [Theory]
    [InlineData(PlaylistProjectionMode.Source, false)]
    [InlineData(PlaylistProjectionMode.Source, true)]
    [InlineData(PlaylistProjectionMode.Resolved, false)]
    [InlineData(PlaylistProjectionMode.Resolved, true)]
    public async Task JellyfinUnresolvedPlaylistNames_HonorExternalLabelPreferenceWithoutChangingSourceIdentity(
        PlaylistProjectionMode projection, bool showLabel)
    {
        var model = Model() with
        {
            ProjectionMode = projection,
            Tracks =
            [
                new(0, "fixture-item", "Track", "Primary", "Album", "Host", 1_000, null,
                    TrackMatchState.Unresolved, "spotify", "source-item", TrackRouteKind.Unresolved,
                    RouteProviderId: "deezer", RouteExternalId: "route-item",
                    SourceMetadata: new(Artists: ["Primary", "Guest"], IsExplicit: true))
            ]
        };
        var policy = new allstarr.Core.Settings.EffectiveProviderPolicySnapshot(
            System.Collections.Immutable.ImmutableDictionary<allstarr.Providers.Contracts.ProviderCapabilityKind,
                System.Collections.Immutable.ImmutableArray<string>>.Empty,
            System.Collections.Immutable.ImmutableHashSet<string>.Empty, "lossless", 0.07)
        { Preferences = new("All", showLabel, true) };
        var adapter = new JellyfinVirtualPlaylistProtocolAdapter(new StubVirtualizationService(model),
            new StubMutationResolver(null), responseBuilder: new JellyfinResponseBuilder());

        var result = Assert.IsType<JsonResult>(await adapter.ReadItemsAsync(
            Context(ProtocolKind.Jellyfin) with { Policy = policy }, ProtocolId, null, FullQuery(), CancellationToken.None));
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(result.Value));
        var item = Assert.Single(json.RootElement.GetProperty("Items").EnumerateArray());
        var suffix = showLabel ? " [A]" : "";
        Assert.Equal("Track" + (showLabel ? " [A]/[E]" : " [E]"), item.GetProperty("Name").GetString());
        Assert.Equal("Album" + suffix, item.GetProperty("Album").GetString());
        Assert.Equal("Host" + suffix, item.GetProperty("AlbumArtist").GetString());
        Assert.Equal(["Primary" + suffix, "Guest" + suffix], item.GetProperty("Artists").EnumerateArray().Select(value => value.GetString()));
        Assert.Equal("fixture-item", item.GetProperty("Id").GetString());
        Assert.Equal(projection == PlaylistProjectionMode.Source ? "spotify" : "deezer",
            item.GetProperty("ProviderIds").GetProperty("AllstarrSource").GetString());
        Assert.Empty(item.GetProperty("MediaSources").EnumerateArray());
        Assert.Equal("Track", model.Tracks[0].Title);
        Assert.Equal("Album", model.Tracks[0].Album);
    }

    [Fact]
    public async Task SubsonicRead_PreservesJsonAndXmlOrderIncludingUnresolvedRows()
    {
        var adapter = new SubsonicVirtualPlaylistProtocolAdapter(
            new StubVirtualizationService(Model()),
            new StubMutationResolver(null));
        var jsonResult = Assert.IsType<JsonResult>(await adapter.ReadAsync(
            Context(ProtocolKind.Subsonic), ProtocolId, "json", CancellationToken.None));
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(jsonResult.Value));
        var subsonicPlaylist = json.RootElement.GetProperty("subsonic-response").GetProperty("playlist");
        var entries = subsonicPlaylist.GetProperty("entry");
        Assert.Equal(3, subsonicPlaylist.GetProperty("songCount").GetInt32());
        Assert.Equal(3, entries.GetArrayLength());
        Assert.Equal("jellyfin-local-b", entries[0].GetProperty("id").GetString());
        Assert.Equal("allstarr-unresolved-source-hash", entries[2].GetProperty("id").GetString());
        Assert.Equal("apple-music", entries[2].GetProperty("allstarrSource").GetString());
        Assert.Equal("source-hash", entries[2].GetProperty("allstarrSourceHash").GetString());
        Assert.DoesNotContain("ext-", JsonSerializer.Serialize(jsonResult.Value), StringComparison.Ordinal);

        var xmlResult = Assert.IsType<ContentResult>(await adapter.ReadAsync(
            Context(ProtocolKind.Subsonic), ProtocolId, "xml", CancellationToken.None));
        var document = XDocument.Parse(xmlResult.Content!);
        var ns = document.Root!.Name.Namespace;
        Assert.Equal(new[] { "jellyfin-local-b", "jellyfin-local-a", "allstarr-unresolved-source-hash" },
            document.Descendants(ns + "entry").Select(item => item.Attribute("id")!.Value));
    }

    [Fact]
    public async Task SubsonicPlaylistSaysWhenItWasMadeAndLastChanged()
    {
        var model = Model() with { CreatedAt = DateTimeOffset.Parse("2026-11-08T12:00:00Z"), UpdatedAt = DateTimeOffset.Parse("2026-12-24T08:30:00Z") };
        var adapter = new SubsonicVirtualPlaylistProtocolAdapter(new StubVirtualizationService(model), new StubMutationResolver(null));
        var json = JsonSerializer.SerializeToElement(Assert.IsType<JsonResult>(
            await adapter.ReadAsync(Context(ProtocolKind.Subsonic), ProtocolId, "json", default)).Value).GetProperty("subsonic-response").GetProperty("playlist");
        var xml = XDocument.Parse(Assert.IsType<ContentResult>(
            await adapter.ReadAsync(Context(ProtocolKind.Subsonic), ProtocolId, "xml", default)).Content!).Root!.Elements().Single();

        foreach (var read in new Func<string, string?>[] { name => json.GetProperty(name).GetString(), name => (string?)xml.Attribute(name) })
            Assert.Equal(("2026-11-08T12:00:00.000Z", "2026-12-24T08:30:00.000Z"), (read("created"), read("changed")));
    }

    [Fact]
    public async Task SubsonicRead_OmitsUnknownDurationAndArtworkFacts()
    {
        var model = Model() with
        {
            ArtworkReferenceKey = null,
            Tracks =
            [
                new(0, "unresolved", "Unknown", "Artist", null, null, null, null,
                    TrackMatchState.Unresolved, RouteKind: TrackRouteKind.Unresolved)
            ]
        };
        var adapter = new SubsonicVirtualPlaylistProtocolAdapter(
            new StubVirtualizationService(model),
            new StubMutationResolver(null));

        var result = Assert.IsType<JsonResult>(await adapter.ReadAsync(
            Context(ProtocolKind.Subsonic), ProtocolId, "json", CancellationToken.None));
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(result.Value));
        var playlist = json.RootElement.GetProperty("subsonic-response").GetProperty("playlist");
        var entry = playlist.GetProperty("entry")[0];

        Assert.False(playlist.TryGetProperty("duration", out _));
        Assert.False(playlist.TryGetProperty("coverArt", out _));
        Assert.False(entry.TryGetProperty("duration", out _));
        Assert.False(entry.TryGetProperty("album", out _));
        Assert.False(entry.TryGetProperty("coverArt", out _));
    }

    [Fact]
    public async Task SubsonicPlaylistList_HasNoTwentyItemCap()
    {
        var models = Enumerable.Range(0, 4).Select(_ => Model() with { ProtocolId = PlaylistVirtualizationService.CreateProtocolId(Guid.NewGuid()) }).ToArray();
        var service = new Mock<IPlaylistVirtualizationService>();
        service.Setup(item => item.ListAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<CancellationToken>())).ReturnsAsync(models);
        var adapter = new SubsonicVirtualPlaylistProtocolAdapter(service.Object, new StubMutationResolver(null));
        var payload = new Dictionary<string, object>
        {
            ["subsonic-response"] = new { status = "ok", playlists = new { playlist = Enumerable.Range(0, 20).Select(index => new { id = $"native-{index}", name = $"Native {index}" }) } }
        };
        var native = new SubsonicProxyResponse(JsonSerializer.SerializeToUtf8Bytes(payload), "application/json", System.Net.HttpStatusCode.OK, new Dictionary<string, string[]>());
        var merged = await adapter.ListAsync(Context(ProtocolKind.Subsonic), "json", native, default);
        using var json = JsonDocument.Parse(merged.Body);
        Assert.Equal(24, json.RootElement.GetProperty("subsonic-response").GetProperty("playlists").GetProperty("playlist").GetArrayLength());
    }

    [Fact]
    public async Task SubsonicList_AppendsVirtualSummariesAfterNativePlaylists()
    {
        var model = Model() with
        {
            Name = "Virtual Mix",
            Description = "Virtual comment",
            ArtworkReferenceKey = "virtual-cover"
        };
        var adapter = new SubsonicVirtualPlaylistProtocolAdapter(
            new StubVirtualizationService(model),
            new StubMutationResolver(null));
        var native = new SubsonicProxyResponse(
            Encoding.UTF8.GetBytes("""{"subsonic-response":{"status":"ok","version":"1.16.1","playlists":{"playlist":{"id":"native-playlist","name":"Native","owner":"backend","public":true,"songCount":1,"unknownField":"preserved"}}}}"""),
            "application/json; charset=utf-8",
            System.Net.HttpStatusCode.OK,
            new Dictionary<string, string[]> { ["X-Native"] = ["kept"] });

        var merged = await adapter.ListAsync(
            Context(ProtocolKind.Subsonic), "json", native, CancellationToken.None);

        Assert.Equal(native.StatusCode, merged.StatusCode);
        Assert.Equal(native.Headers, merged.Headers);
        using var json = JsonDocument.Parse(merged.Body);
        var response = json.RootElement.GetProperty("subsonic-response");
        var playlists = response.GetProperty("playlists").GetProperty("playlist");
        Assert.Equal(["native-playlist", ProtocolId],
            playlists.EnumerateArray().Select(item => item.GetProperty("id").GetString()));
        Assert.Equal("preserved", playlists[0].GetProperty("unknownField").GetString());
        Assert.Equal("Virtual Mix", playlists[1].GetProperty("name").GetString());
        Assert.Equal("Virtual comment", playlists[1].GetProperty("comment").GetString());
        Assert.Equal("allstarr", playlists[1].GetProperty("owner").GetString());
        Assert.False(playlists[1].GetProperty("public").GetBoolean());
        Assert.Equal(3, playlists[1].GetProperty("songCount").GetInt32());
        Assert.Equal(9, playlists[1].GetProperty("duration").GetInt64());
        Assert.Equal("virtual-cover", playlists[1].GetProperty("coverArt").GetString());

        var passthrough = await new SubsonicVirtualPlaylistProtocolAdapter(
            new StubVirtualizationService(null), new StubMutationResolver(null)).ListAsync(
                Context(ProtocolKind.Subsonic), "json", native, CancellationToken.None);
        Assert.Same(native, passthrough);

        var malformed = native with
        {
            Body = Encoding.UTF8.GetBytes(
                """{"subsonic-response":{"status":"ok","playlists":{"playlist":42}}}""")
        };
        Assert.Same(malformed, await adapter.ListAsync(
            Context(ProtocolKind.Subsonic), "json", malformed, CancellationToken.None));
    }

    [Fact]
    public async Task SubsonicTargetRead_PreservesNativeJsonAndXmlEntries()
    {
        var target = Model() with
        {
            ProjectionMode = PlaylistProjectionMode.Target,
            TargetPlaylistId = "backend-target",
            Tracks =
            [
                new(0, "native-b", "ignored", "ignored", null, null, 2_000, null,
                    TrackMatchState.Unresolved, RouteKind: TrackRouteKind.Local,
                    NativeEntryJson: "{\"id\":\"native-b\",\"title\":\"Native B\",\"artistId\":\"artist-b\",\"albumId\":\"album-b\",\"coverArt\":\"cover-b\",\"provider\":\"navidrome\",\"unknownField\":\"kept-b\"}"),
                new(1, "native-a", "ignored", "ignored", null, null, 1_000, null,
                    TrackMatchState.Unresolved, RouteKind: TrackRouteKind.Local,
                    NativeEntryJson: "{\"id\":\"native-a\",\"title\":\"Native A\",\"artistId\":\"artist-a\",\"albumId\":\"album-a\",\"coverArt\":\"cover-a\",\"provider\":\"navidrome\",\"unknownField\":\"kept-a\"}")
            ]
        };
        typeof(VirtualPlaylistReadModel).GetProperty("BackendOwner")?.SetValue(target, "owner");
        typeof(VirtualPlaylistReadModel).GetProperty("BackendPublic")?.SetValue(target, true);
        var adapter = new SubsonicVirtualPlaylistProtocolAdapter(
            new StubVirtualizationService(target),
            new StubMutationResolver(null));

        var jellyfin = new JellyfinVirtualPlaylistProtocolAdapter(
            new StubVirtualizationService(target),
            new StubMutationResolver(null));
        Assert.Equal("backend-target", await jellyfin.GetImageSourceIdAsync(
            Context(ProtocolKind.Jellyfin), ProtocolId, CancellationToken.None));
        Assert.Null(await jellyfin.GetImageSourceIdAsync(null, ProtocolId, CancellationToken.None));

        var jsonResult = Assert.IsType<JsonResult>(await adapter.ReadAsync(
            Context(ProtocolKind.Subsonic), ProtocolId, "json", CancellationToken.None));
        using var json = JsonDocument.Parse(JsonSerializer.Serialize(jsonResult.Value));
        var playlist = json.RootElement.GetProperty("subsonic-response").GetProperty("playlist");
        Assert.Equal("owner", playlist.GetProperty("owner").GetString());
        Assert.True(playlist.GetProperty("public").GetBoolean());
        var entries = playlist.GetProperty("entry");
        Assert.Equal(["native-b", "native-a"], entries.EnumerateArray().Select(item => item.GetProperty("id").GetString()));
        Assert.Equal("artist-b", entries[0].GetProperty("artistId").GetString());
        Assert.Equal("album-b", entries[0].GetProperty("albumId").GetString());
        Assert.Equal("cover-b", entries[0].GetProperty("coverArt").GetString());
        Assert.Equal("navidrome", entries[0].GetProperty("provider").GetString());
        Assert.Equal("kept-b", entries[0].GetProperty("unknownField").GetString());

        var xmlResult = Assert.IsType<ContentResult>(await adapter.ReadAsync(
            Context(ProtocolKind.Subsonic), ProtocolId, "xml", CancellationToken.None));
        var document = XDocument.Parse(xmlResult.Content!);
        var ns = document.Root!.Name.Namespace;
        var xmlPlaylist = Assert.Single(document.Descendants(ns + "playlist"));
        Assert.Equal("owner", xmlPlaylist.Attribute("owner")!.Value);
        Assert.Equal("true", xmlPlaylist.Attribute("public")!.Value);
        var xmlEntries = document.Descendants(ns + "entry").ToArray();
        Assert.Equal(["native-b", "native-a"], xmlEntries.Select(item => item.Attribute("id")!.Value));
        Assert.Equal("artist-b", xmlEntries[0].Attribute("artistId")!.Value);
        Assert.Equal("album-b", xmlEntries[0].Attribute("albumId")!.Value);
        Assert.Equal("cover-b", xmlEntries[0].Attribute("coverArt")!.Value);
        Assert.Equal("navidrome", xmlEntries[0].Attribute("provider")!.Value);
        Assert.Equal("kept-b", xmlEntries[0].Attribute("unknownField")!.Value);

        var resolvedAdapter = new SubsonicVirtualPlaylistProtocolAdapter(
            new StubVirtualizationService(target with { ProjectionMode = PlaylistProjectionMode.Resolved }),
            new StubMutationResolver(null));
        var resolvedJsonResult = Assert.IsType<JsonResult>(await resolvedAdapter.ReadAsync(
            Context(ProtocolKind.Subsonic), ProtocolId, "json", CancellationToken.None));
        using var resolvedJson = JsonDocument.Parse(JsonSerializer.Serialize(resolvedJsonResult.Value));
        var resolvedEntries = resolvedJson.RootElement.GetProperty("subsonic-response")
            .GetProperty("playlist").GetProperty("entry");
        Assert.Equal(["native-b", "native-a"],
            resolvedEntries.EnumerateArray().Select(item => item.GetProperty("id").GetString()));
        Assert.Equal("kept-b", resolvedEntries[0].GetProperty("unknownField").GetString());

        var resolvedXmlResult = Assert.IsType<ContentResult>(await resolvedAdapter.ReadAsync(
            Context(ProtocolKind.Subsonic), ProtocolId, "xml", CancellationToken.None));
        var resolvedDocument = XDocument.Parse(resolvedXmlResult.Content!);
        var resolvedNs = resolvedDocument.Root!.Name.Namespace;
        Assert.Equal("kept-b", resolvedDocument.Descendants(resolvedNs + "entry")
            .First().Attribute("unknownField")!.Value);
    }

    [Theory]
    [InlineData(PlaylistProjectionMode.Source)]
    [InlineData(PlaylistProjectionMode.Target)]
    public async Task AdminAndProtocols_PreserveProjectionCountAndOrder(PlaylistProjectionMode mode)
    {
        var model = Model() with { ProjectionMode = mode };
        using var admin = JsonDocument.Parse(JsonSerializer.Serialize(
            PlaylistLinksController.ToClientProjectionDto(model)));
        var adminIds = admin.RootElement.GetProperty("tracks").EnumerateArray()
            .Select(item => item.GetProperty("itemId").GetString()).ToArray();

        var service = new StubVirtualizationService(model);
        var subsonicResult = Assert.IsType<JsonResult>(await new SubsonicVirtualPlaylistProtocolAdapter(
            service, new StubMutationResolver(null)).ReadAsync(
                Context(ProtocolKind.Subsonic), ProtocolId, "json", CancellationToken.None));
        using var subsonic = JsonDocument.Parse(JsonSerializer.Serialize(subsonicResult.Value));
        var subsonicIds = subsonic.RootElement.GetProperty("subsonic-response")
            .GetProperty("playlist").GetProperty("entry").EnumerateArray()
            .Select(item => item.GetProperty("id").GetString()).ToArray();
        var jellyfinResult = Assert.IsType<JsonResult>(await new JellyfinVirtualPlaylistProtocolAdapter(
            service, new StubMutationResolver(null)).ReadItemsAsync(
                Context(ProtocolKind.Jellyfin), ProtocolId, null, FullQuery(), CancellationToken.None));
        using var jellyfin = JsonDocument.Parse(JsonSerializer.Serialize(jellyfinResult.Value));
        var jellyfinIds = jellyfin.RootElement.GetProperty("Items").EnumerateArray()
            .Select(item => item.GetProperty("Id").GetString()).ToArray();

        Assert.Equal(mode.ToString().ToLowerInvariant(),
            admin.RootElement.GetProperty("projectionMode").GetString());
        Assert.Equal(adminIds.Length, admin.RootElement.GetProperty("trackCount").GetInt32());
        Assert.Equal(adminIds, subsonicIds);
        Assert.Equal(adminIds, jellyfinIds);
    }

    [Fact]
    public async Task Adapters_ReturnNullForUnlinkedOrUnknownVirtualPlaylist()
    {
        var service = new StubVirtualizationService(null);
        Assert.Null(await new JellyfinVirtualPlaylistProtocolAdapter(
            service,
            new StubMutationResolver(null)).ReadItemAsync(
            Context(ProtocolKind.Jellyfin), ProtocolId, CancellationToken.None));
        Assert.Null(await new SubsonicVirtualPlaylistProtocolAdapter(service, new StubMutationResolver(null)).ReadAsync(
            Context(ProtocolKind.Subsonic), ProtocolId, "json", CancellationToken.None));
        Assert.False(PlaylistVirtualizationService.TryParseProtocolId("ext-spotify-playlist-123", out _));
    }

    [Theory]
    [InlineData(ProtocolKind.Jellyfin, "json")]
    [InlineData(ProtocolKind.Subsonic, "json")]
    [InlineData(ProtocolKind.Subsonic, "xml")]
    public async Task PersonalFilterAndLabelsDoNotMutateSharedPlaylistOrNativeTracks(ProtocolKind protocol, string format)
    {
        var source = Model().Tracks[2];
        var model = Model() with
        {
            Tracks = [
                Model().Tracks[0] with { SourceMetadata = new(IsExplicit: true) },
                source with { BackendItemId = "clean", Title = "Clean", SourceMetadata = new(IsExplicit: false) },
                source with { BackendItemId = "explicit", Title = "Explicit", SourceMetadata = new(IsExplicit: true) },
                source with { BackendItemId = "unknown", Title = "Unknown", SourceMetadata = new(IsExplicit: null) }
            ]
        };
        var service = new StubVirtualizationService(model);
        var http = new DefaultHttpContext();
        http.Request.QueryString = new QueryString("?Fields=ChildCount");
        var jellyfin = new JellyfinVirtualPlaylistProtocolAdapter(service, new StubMutationResolver(null),
            httpContexts: new HttpContextAccessor { HttpContext = http });
        var subsonic = new SubsonicVirtualPlaylistProtocolAdapter(service, new StubMutationResolver(null));
        foreach (var filter in new[] { "CleanOnly", "All", "ExplicitOnly" })
        {
            var policy = new allstarr.Core.Settings.EffectiveProviderPolicySnapshot(
                System.Collections.Immutable.ImmutableDictionary<allstarr.Providers.Contracts.ProviderCapabilityKind,
                    System.Collections.Immutable.ImmutableArray<string>>.Empty,
                System.Collections.Immutable.ImmutableHashSet<string>.Empty, "lossless", 0.07)
            { Preferences = new(filter, false, false) };
            var context = Context(protocol) with { Policy = policy };
            var expected = filter == "CleanOnly" ? 1 : 4;
            string[] titles;
            if (protocol == ProtocolKind.Jellyfin)
            {
                var result = Assert.IsType<JsonResult>(await jellyfin.ReadItemsAsync(context, ProtocolId, default));
                using var json = JsonDocument.Parse(JsonSerializer.Serialize(result.Value));
                Assert.Equal(expected, json.RootElement.GetProperty("TotalRecordCount").GetInt32());
                titles = json.RootElement.GetProperty("Items").EnumerateArray().Select(item => item.GetProperty("Name").GetString()!).ToArray();
                Assert.Equal(expected, Assert.Single(await jellyfin.ListItemsAsync(context, default))["ChildCount"]);
            }
            else if (format == "json")
            {
                var result = Assert.IsType<JsonResult>(await subsonic.ReadAsync(context, ProtocolId, format, default));
                using var json = JsonDocument.Parse(JsonSerializer.Serialize(result.Value));
                var playlist = json.RootElement.GetProperty("subsonic-response").GetProperty("playlist");
                Assert.Equal(expected, playlist.GetProperty("songCount").GetInt32());
                titles = playlist.GetProperty("entry").EnumerateArray().Select(item => item.GetProperty("title").GetString()!).ToArray();
            }
            else
            {
                var result = Assert.IsType<ContentResult>(await subsonic.ReadAsync(context, ProtocolId, format, default));
                var xml = XDocument.Parse(result.Content!);
                var playlist = xml.Descendants().Single(item => item.Name.LocalName == "playlist");
                Assert.Equal(expected.ToString(), playlist.Attribute("songCount")!.Value);
                titles = playlist.Elements().Select(item => item.Attribute("title")!.Value).ToArray();
            }
            Assert.Equal(filter != "CleanOnly", titles.Contains("Second"));
            Assert.Equal(filter != "CleanOnly", titles.Contains("Unknown"));
            Assert.Equal(filter != "CleanOnly", titles.Contains("Explicit"));
            Assert.Contains("Clean", titles);
            Assert.DoesNotContain(titles, title => title.Contains("[A]", StringComparison.Ordinal) || title.Contains("[E]", StringComparison.Ordinal));
        }
        Assert.Equal(4, model.Tracks.Count);
    }

    private static VirtualPlaylistReadModel Model() => new(
        ProtocolId, LinkId, Guid.CreateVersion7(), "Road Trip", "Source description", "artwork-key",
        "apple-music", "source-playlist", "revision-7", PlaylistLinkMode.Hybrid,
        [
            new(2, "jellyfin-local-b", "Second", "Artist B", "Album B", null, 2000, "cover-b", TrackMatchState.Accepted),
            new(8, "jellyfin-local-a", "Ninth", "Artist A", "Album A", "Artist A", 3000, null, TrackMatchState.Pinned),
            new(12, "allstarr-unresolved-source-hash", "Missing", "Artist C", "Album C", null,
                4000, null, TrackMatchState.Unresolved, "apple-music", null, TrackRouteKind.Unresolved,
                SourceIdentity: new("apple-music", Guid.NewGuid(), "source-hash", "revision-7", 7),
                SourceMetadata: new("Missing", ["Artist C"], "Album C", 4_000))
        ]);

    private static IQueryCollection FullQuery() => new QueryCollection(
        new Dictionary<string, Microsoft.Extensions.Primitives.StringValues>
        {
            ["Fields"] = JellyfinAudioShapeTests.RequestedFields + ",CanDownload,CanDelete"
        });

    private static ProtocolExecutionContext Context(ProtocolKind protocol) => new(
        protocol, "backend", "principal", null, "correlation", DateTimeOffset.UtcNow.AddMinutes(1),
        CancellationToken.None);

    private sealed class StubVirtualizationService(VirtualPlaylistReadModel? model) : IPlaylistVirtualizationService
    {
        public Task<IReadOnlyList<VirtualPlaylistReadModel>> ListAsync(
            ProtocolExecutionContext context, CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<VirtualPlaylistReadModel>>(model == null ? [] : [model]);

        public Task<VirtualPlaylistReadModel?> ReadAsync(
            ProtocolExecutionContext context, string protocolId, CancellationToken cancellationToken = default) =>
            Task.FromResult(model);

        public Task<VirtualPlaylistReadModel?> ReadAsync(
            ProtocolExecutionContext context,
            string protocolId,
            PlaylistProjectionMode projectionMode,
            CancellationToken cancellationToken = default) => Task.FromResult(
                model == null ? null : model with { ProjectionMode = projectionMode });

        public Task<VirtualPlaylistReadModel?> ReadBySourceAsync(
            ProtocolExecutionContext context,
            string sourceProviderId,
            string sourcePlaylistId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(model);


    }

    private sealed class StubMutationResolver(PlaylistMutationRoute? route)
        : IPlaylistMutationResolver
    {
        public Task<PlaylistMutationRoute?> ResolveAsync(
            ProtocolExecutionContext context,
            string protocolId,
            CancellationToken cancellationToken = default) => Task.FromResult(route);
    }
}
