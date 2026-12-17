using allstarr.Core.Caching;
using allstarr.Services.Jellyfin;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using allstarr.Services;
using allstarr.Models.Search;
using allstarr.Models.Domain;
using allstarr.Models.Subsonic;
using allstarr.Core.Capabilities;
using allstarr.Core.Protocols.Subsonic;
using allstarr.Core.Protocols;
using allstarr.Core.Protocols.Jellyfin;
using allstarr.Core.Matching;
using allstarr.Core.Playlists;
using allstarr.Core.Storage;
using allstarr.Core.Intelligence;
using allstarr.Core.Identity;
using allstarr.Core.Settings;
using System.Collections.Immutable;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Moq;
using SkiaSharp;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    [Fact]
    public async Task JellyfinSearch_RechecksNativeAccessForEachViewerAndAfterRevocation()
    {
        var nativeRequests = new List<string>();
        var revoked = false;
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        gateway.Setup(service => service.SearchAsync(
                It.IsAny<ProtocolExecutionContext>(), "fixture", It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>()))
            .ReturnsAsync(new SearchResult
            {
                Songs = [new Song
                {
                    Id = "ext-deezer-song-42", ExternalId = "42", ExternalProvider = "deezer",
                    Title = "External fixture", Artist = "Fixture Artist"
                }]
            });
        using var factory = new ProtocolFactory("Jellyfin", request =>
        {
            var viewer = QueryHelpers.ParseQuery(request.RequestUri!.Query)["ApiKey"].ToString();
            if (request.RequestUri!.AbsolutePath == "/Users/Me")
                return Json(200, JsonSerializer.Serialize(new { Id = viewer }));
            Assert.Equal("/Items", request.RequestUri.AbsolutePath);
            nativeRequests.Add(viewer);
            return revoked
                ? Json(403, """{"error":"Library access revoked"}""")
                : Json(200, JsonSerializer.Serialize(new
                {
                    Items = new[] { new { Id = $"native-{viewer}", Type = "Audio", Name = "Native fixture",
                        UnknownFutureField = new { Keep = viewer } } },
                    TotalRecordCount = 1,
                    StartIndex = 0
                }));
        }, services =>
        {
            services.RemoveAll<IProtocolProviderGateway>();
            services.AddSingleton(gateway.Object);
        }, new Dictionary<string, string?> { ["Jellyfin:EnableExternalPlaylists"] = "false" });
        using var client = factory.CreateClient();

        foreach (var viewer in new[] { "listener-a", "listener-b", "listener-a" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get,
                $"/Items?SearchTerm=fixture&IncludeItemTypes=Audio&api_key={viewer}");
            using var response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            var items = payload.RootElement.GetProperty("Items").EnumerateArray().ToArray();
            var native = items.Where(item => item.GetProperty("Id").GetString()!.StartsWith("native-", StringComparison.Ordinal)).ToArray();
            if (revoked)
                Assert.Empty(native);
            else
            {
                var item = Assert.Single(native);
                Assert.Equal($"native-{viewer}", item.GetProperty("Id").GetString());
                Assert.Equal(viewer, item.GetProperty("UnknownFutureField").GetProperty("Keep").GetString());
            }
            Assert.Contains(items, item => item.GetProperty("Id").GetString() == "ext-deezer-song-42");
            if (viewer == "listener-b") revoked = true;
        }

        Assert.Equal(new[] { "listener-a", "listener-b", "listener-a" }, nativeRequests);
        gateway.Verify(service => service.SearchAsync(It.IsAny<ProtocolExecutionContext>(), "fixture",
            It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>()), Times.Exactly(3));
    }

    [Fact]
    public void JellyfinExternalStream_ExplainsMissingAppleSessionWithoutExposingUpstreamText()
    {
        var (status, message) = allstarr.Controllers.JellyfinController.MapExternalStreamException(
            new ProtocolProviderUnavailableException(allstarr.Core.Capabilities.ProviderError.AppleDownloadSignInRequired()));
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, status);
        Assert.Equal("Apple download needs sign-in.", message);
        var subsonic = allstarr.Filters.SubsonicExceptionFilter.Map(
            new ProtocolProviderUnavailableException(allstarr.Core.Capabilities.ProviderError.AppleDownloadSignInRequired()));
        Assert.Equal(StatusCodes.Status503ServiceUnavailable, subsonic.StatusCode);
        Assert.Equal(message, subsonic.Message);
    }

    [Fact]
    public void ExternalStream_RangeFailuresExplainTheUnavailablePositionWithoutLeakingProviderText()
    {
        var error = new HttpRequestException("raw signed secret", null, HttpStatusCode.RequestedRangeNotSatisfiable);
        var jellyfin = allstarr.Controllers.JellyfinController.MapExternalStreamException(error);
        var subsonic = allstarr.Filters.SubsonicExceptionFilter.Map(error);
        Assert.Equal(StatusCodes.Status416RangeNotSatisfiable, jellyfin.statusCode);
        Assert.Equal(StatusCodes.Status416RangeNotSatisfiable, subsonic.StatusCode);
        Assert.Contains("outside the available audio file", jellyfin.errorMessage);
        Assert.Contains("outside the available audio file", subsonic.Message);
        Assert.DoesNotContain("secret", jellyfin.errorMessage);
        Assert.DoesNotContain("secret", subsonic.Message);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, 400)]
    [InlineData(HttpStatusCode.Conflict, 409)]
    public void ExternalStream_InvalidRequestsAndMissingSelectionsDoNotClaimAnUnsatisfiableArtifact(
        HttpStatusCode upstream, int expected)
    {
        var error = new HttpRequestException("raw secret", null, upstream);
        var jellyfin = allstarr.Controllers.JellyfinController.MapExternalStreamException(error);
        var subsonic = allstarr.Filters.SubsonicExceptionFilter.Map(error);
        Assert.Equal(expected, jellyfin.statusCode);
        Assert.Equal(expected, subsonic.StatusCode);
        Assert.DoesNotContain("secret", jellyfin.errorMessage);
        Assert.DoesNotContain("secret", subsonic.Message);
    }

    [Fact]
    public void JellyfinExternalStream_ReportsUnavailableAccountAsForbidden()
    {
        var (status, message) = allstarr.Controllers.JellyfinController.MapExternalStreamException(
            new UnauthorizedAccessException("do not expose provider details"));

        Assert.Equal(StatusCodes.Status403Forbidden, status);
        Assert.Equal("External provider account is unavailable", message);
    }

    [Theory]
    [InlineData("Jellyfin", "/Audio/ext-deezer-song-42/stream?api_key=fixture-key", "user-1")]
    [InlineData("Subsonic", "/rest/stream.view?u=fixture&p=secret&v=1.16.1&c=fixture&id=ext-deezer-song-42", "fixture")]
    public async Task ExternalStream_WithoutProviderActorAndTypedSource_ReturnsUnavailable(
        string backend,
        string path,
        string principalId)
    {
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        gateway.Setup(service => service.OpenStreamAsync(
                It.Is<ProtocolExecutionContext>(context => context.Protocol.ToString() == backend &&
                    context.VerifiedBackendPrincipalId == principalId && context.Actor == null),
                "deezer", "42", ProviderAudioQuality.Any, "bytes=4-7", false))
            .ReturnsAsync((ProtocolProviderStream?)null);
        using var factory = new ProtocolFactory(backend, request => request.RequestUri!.AbsolutePath switch
        {
            "/Users/Me" => Json(StatusCodes.Status200OK, """{"Id":"user-1"}"""),
            "/rest/ping.view" => Json(StatusCodes.Status200OK,
                """{"subsonic-response":{"status":"ok","version":"1.16.1"}}"""),
            _ => throw new InvalidOperationException($"Unexpected upstream request: {request.RequestUri}")
        }, services =>
        {
            services.RemoveAll<IProtocolProviderGateway>();
            services.AddSingleton(gateway.Object);
        });
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.TryAddWithoutValidation("Range", "bytes=4-7");

        using var response = await client.SendAsync(request);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("No verified playback source is available.", body.RootElement.GetProperty("error").GetString());
        gateway.VerifyAll();
        gateway.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("u=fixture&t=hash&s=salt&v=1.16.1&c=fixture&f=json", "application/json")]
    [InlineData("u=fixture&p=secret&v=1.16.1&c=fixture&f=xml", "application/xml")]
    public async Task SubsonicPing_PostFormCredentialsReachBackend(
        string body,
        string responseContentType)
    {
        ObservedRequest? observed = null;
        using var factory = new ProtocolFactory("Subsonic", request =>
        {
            observed = Observe(request);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("response", Encoding.UTF8, responseContentType)
            };
        });
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/rest/ping.view")
        {
            Content = new StringContent(body, Encoding.UTF8, "application/x-www-form-urlencoded")
        };

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotNull(observed);
        Assert.Equal("POST", observed.Method);
        Assert.Equal("/rest/ping.view", observed.PathAndQuery);
        Assert.Equal(body, observed.Body);
    }

    [Fact]
    public async Task JellyfinAuthentication_PreservesEveryFixtureStatusAndBody()
    {
        using var fixtures = ReadFixture("jellyfin-authentication.json");
        foreach (var fixture in fixtures.RootElement.EnumerateArray())
        {
            var upstreamStatus = fixture.GetProperty("upstreamStatus").GetInt32();
            var upstreamBody = fixture.GetProperty("upstreamBody").GetRawText();
            var observedRequests = new List<string>();
            using var factory = new ProtocolFactory("Jellyfin", request =>
            {
                observedRequests.Add(request.RequestUri!.AbsolutePath);
                return Json(upstreamStatus, upstreamBody);
            });
            using var client = factory.CreateClient();
            using var request = new HttpRequestMessage(HttpMethod.Post, "/Users/AuthenticateByName")
            {
                Content = new StringContent(
                    """{"Username":"fixture","Pw":"wrong"}""",
                    Encoding.UTF8,
                    "application/json")
            };

            using var response = await client.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();

            Assert.Equal(fixture.GetProperty("expectedStatus").GetInt32(), (int)response.StatusCode);
            Assert.Equal(
                JsonDocument.Parse(upstreamBody).RootElement.GetRawText(),
                JsonDocument.Parse(body).RootElement.GetRawText());
            Assert.Equal(["/Users/AuthenticateByName"], observedRequests);
        }
    }

    [Fact]
    public async Task JellyfinAuthBoundary_MissingCredentialsStopsBeforeBackendAndAction()
    {
        var observedRequests = new List<string>();
        using var factory = new ProtocolFactory("Jellyfin", request =>
        {
            observedRequests.Add(request.RequestUri!.PathAndQuery);
            return Json(StatusCodes.Status200OK, """{"Id":"unexpected"}""");
        });
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/Items?SearchTerm=fixture&IncludeItemTypes=Audio");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty(observedRequests);
    }

    [Fact]
    public async Task JellyfinPublicSystemInfo_BypassesCurrentUserVerification()
    {
        const string upstream = """
            {
              "LocalAddress":"http://jellyfin:8096",
              "Id":"fixture-server-id",
              "ServerName":"Fixture Server",
              "Version":"12.0.0",
              "ProductName":"Jellyfin Server",
              "OperatingSystem":"Linux",
              "StartupWizardCompleted":true,
              "UnknownFutureField":{"Keep":[1,2,3]}
            }
            """;
        var observedRequests = new List<string>();
        using var factory = new ProtocolFactory("Jellyfin", request =>
        {
            observedRequests.Add(request.RequestUri!.AbsolutePath);
            return Json(StatusCodes.Status200OK, upstream);
        });
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/System/Info/Public");
        using var payload = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        using var expected = JsonDocument.Parse(upstream);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("http://localhost", payload.RootElement.GetProperty("LocalAddress").GetString());
        foreach (var property in expected.RootElement.EnumerateObject().Where(property =>
                     property.Name != "LocalAddress"))
        {
            Assert.True(payload.RootElement.TryGetProperty(property.Name, out var actual), property.Name);
            Assert.Equal(property.Value.GetRawText(), actual.GetRawText());
        }
        Assert.Equal(expected.RootElement.EnumerateObject().Count(),
            payload.RootElement.EnumerateObject().Count());
        Assert.Equal(["/System/Info/Public"], observedRequests);
    }

    [Theory]
    [InlineData("/Items/00112233445566778899aabbccddeeff?api_key=fixture-key")]
    [InlineData("/Users/user-1/Items/00112233445566778899aabbccddeeff?api_key=fixture-key")]
    public async Task JellyfinNativeAudioDetail_PreservesEveryUpstreamField(string path)
    {
        const string audio = """
            {
              "Id":"00112233445566778899aabbccddeeff",
              "Name":"Fixture Track",
              "Type":"Audio",
              "MediaType":"Audio",
              "AlbumId":"ffeeddccbbaa99887766554433221100",
              "Artists":["Fixture Artist"],
              "ProviderIds":{"MusicBrainzTrack":"recording-1"},
              "UserData":{"IsFavorite":true,"PlayCount":7},
              "MediaSources":[{"Id":"source-1","Container":"flac"}],
              "UnknownFutureField":{"Keep":[1,2,3]}
            }
            """;
        var observedRequests = new List<string>();
        using var factory = new ProtocolFactory("Jellyfin", request =>
        {
            observedRequests.Add(request.RequestUri!.PathAndQuery);
            return request.RequestUri.AbsolutePath switch
            {
                "/Items" => ItemLookup(audio),
                "/Users/Me" => Json(StatusCodes.Status200OK, """{"Id":"user-1"}"""),
                _ => Json(StatusCodes.Status200OK, audio)
            };
        });
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(path);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(audio), JsonNode.Parse(body)));
        Assert.Equal(3, observedRequests.Count);
        Assert.Equal("/Items?ids=00112233445566778899aabbccddeeff&limit=1", observedRequests[0]);
        Assert.Equal("/Users/Me?ApiKey=fixture-key", observedRequests[1]);
        Assert.Equal(ModernJellyfinPath(path), observedRequests[2]);
    }

    [Fact]
    public async Task JellyfinAuthenticatedSystemInfo_VerifiesAndRelaysWithoutReshaping()
    {
        const string systemInfo = """{"Id":"server-1","ServerName":"Fixture Server","Version":"12.0.0"}""";
        var observedRequests = new List<string>();
        using var factory = new ProtocolFactory("Jellyfin", request =>
        {
            observedRequests.Add(request.RequestUri!.PathAndQuery);
            return request.RequestUri.AbsolutePath == "/Users/Me"
                ? Json(StatusCodes.Status200OK, """{"Id":"user-1","Name":"Fixture User"}""")
                : Json(StatusCodes.Status200OK, systemInfo);
        });
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/System/Info?api_key=fixture-key");
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(
            ["/Users/Me?ApiKey=fixture-key", "/System/Info?ApiKey=fixture-key"],
            observedRequests);
        Assert.Equal(
            JsonDocument.Parse(systemInfo).RootElement.GetRawText(),
            JsonDocument.Parse(body).RootElement.GetRawText());
    }

    [Fact]
    public async Task JellyfinLocalArtistDetail_PreservesTheEntireUpstreamObject()
    {
        const string artistId = "00112233445566778899aabbccddeeff";
        const string artist = """
            {
              "Id":"00112233445566778899aabbccddeeff",
              "Name":"Fixture Artist",
              "Type":"MusicArtist",
              "ProviderIds":{"MusicBrainzArtist":"artist-1"},
              "UserData":{"IsFavorite":true,"PlayCount":7},
              "ImageBlurHashes":{"Primary":{"tag":"hash"}},
              "UnknownFutureField":{"Keep":[1,2,3]}
            }
            """;
        var observedRequests = new List<string>();
        using var factory = new ProtocolFactory("Jellyfin", request =>
        {
            observedRequests.Add(request.RequestUri!.PathAndQuery);
            return request.RequestUri.AbsolutePath == "/Users/Me"
                ? Json(StatusCodes.Status200OK, """{"Id":"user-1"}""")
                : Json(StatusCodes.Status200OK, artist);
        });
        using var client = factory.CreateClient();

        using var response = await client.GetAsync($"/Artists/{artistId}?api_key=fixture-key");
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(artist), JsonNode.Parse(body)));
        Assert.Equal(2, observedRequests.Count);
        Assert.Equal("/Users/Me?ApiKey=fixture-key", observedRequests[0]);
        Assert.Equal($"/Items/{artistId}", observedRequests[1]);
    }

    [Fact]
    public async Task JellyfinArtistSearch_PreservesTheEntireLocalArtistObject()
    {
        const string artist = """
            {
              "Id":"00112233445566778899aabbccddeeff",
              "Name":"Fixture Artist",
              "Type":"MusicArtist",
              "ProviderIds":{"MusicBrainzArtist":"artist-1"},
              "UserData":{"IsFavorite":true,"PlayCount":7},
              "UnknownFutureField":{"Keep":[1,2,3]}
            }
            """;
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        gateway.Setup(service => service.SearchAsync(
                It.Is<ProtocolExecutionContext>(context => context.Protocol == ProtocolKind.Jellyfin &&
                    context.VerifiedBackendPrincipalId == "user-1"),
                "Fixture Artist", 0, 0, 200, null))
            .ReturnsAsync(new SearchResult
            {
                Artists = [new Artist
                {
                    Id = "ext-deezer-artist-42",
                    ExternalProvider = "deezer",
                    ExternalId = "42",
                    Name = "Fixture Artist External"
                }]
            });
        var observedRequests = new List<string>();
        using var factory = new ProtocolFactory("Jellyfin", request =>
        {
            observedRequests.Add(request.RequestUri!.PathAndQuery);
            return request.RequestUri.AbsolutePath == "/Users/Me"
                ? Json(StatusCodes.Status200OK, """{"Id":"user-1"}""")
                : Json(StatusCodes.Status200OK, $$"""{"Items":[{{artist}}],"TotalRecordCount":1,"StartIndex":0}""");
        }, services =>
        {
            services.RemoveAll<IProtocolProviderGateway>();
            services.AddSingleton(gateway.Object);
        });
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(
            "/Artists?SearchTerm=Fixture%20Artist&Limit=10&StartIndex=0&Fields=ProviderIds&api_key=fixture-key");
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(JsonNode.DeepEquals(
            JsonNode.Parse(artist),
            JsonNode.Parse(body.RootElement.GetProperty("Items")[0].GetRawText())));
        Assert.Equal(2, body.RootElement.GetProperty("Items").GetArrayLength());
        Assert.Equal("ext-deezer-artist-42", body.RootElement.GetProperty("Items")[1].GetProperty("Id").GetString());
        Assert.Equal(2, body.RootElement.GetProperty("TotalRecordCount").GetInt32());
        Assert.Equal(0, body.RootElement.GetProperty("StartIndex").GetInt32());
        var nativeQuery = QueryHelpers.ParseQuery(new Uri("http://fixture" + observedRequests[1]).Query);
        Assert.Equal("Fixture Artist", nativeQuery["SearchTerm"]);
        Assert.Equal(int.MaxValue.ToString(), nativeQuery["Limit"]);
        Assert.Equal("0", nativeQuery["StartIndex"]);
        Assert.Equal("ProviderIds", nativeQuery["Fields"]);
        gateway.VerifyAll();
    }

    [Fact]
    public async Task JellyfinCuratorAlbums_UsesTypedPlaylistSearchAndPreservesCuratorFiltering()
    {
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        gateway.Setup(service => service.SearchPlaylistsAsync(
                It.Is<ProtocolExecutionContext>(context => context.Protocol == ProtocolKind.Jellyfin &&
                    context.VerifiedBackendPrincipalId == "user-1"),
                "fixture", 50))
            .ReturnsAsync([
                new ExternalPlaylist
                {
                    Id = "ext-deezer-playlist-first", Provider = "deezer", ExternalId = "first",
                    Name = "First", CuratorName = "fixture", TrackCount = 2
                },
                new ExternalPlaylist
                {
                    Id = "ext-spotify-playlist-second", Provider = "spotify", ExternalId = "second",
                    Name = "Second", CuratorName = "FIXTURE", TrackCount = 3
                },
                new ExternalPlaylist
                {
                    Id = "ext-deezer-playlist-other", Provider = "deezer", ExternalId = "other",
                    Name = "Other", CuratorName = "other"
                }
            ]);
        using var factory = new ProtocolFactory("Jellyfin", request =>
            request.RequestUri!.AbsolutePath == "/Users/Me"
                ? Json(StatusCodes.Status200OK, """{"Id":"user-1"}""")
                : throw new InvalidOperationException($"Unexpected upstream request: {request.RequestUri}"),
            services =>
            {
                services.RemoveAll<IProtocolProviderGateway>();
                services.AddSingleton(gateway.Object);
            });
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(
            "/Items?ArtistIds=ext-deezer-curator-fixture&IncludeItemTypes=MusicAlbum&Fields=ChildCount&api_key=fixture-key");
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var items = body.RootElement.GetProperty("Items").EnumerateArray().ToArray();
        Assert.Equal(new[] { "ext-deezer-playlist-first", "ext-spotify-playlist-second" },
            items.Select(item => item.GetProperty("Id").GetString()));
        Assert.All(items, item => Assert.Equal("MusicAlbum", item.GetProperty("Type").GetString()));
        Assert.Equal(new[] { 2, 3 }, items.Select(item => item.GetProperty("ChildCount").GetInt32()));
        Assert.Equal(2, body.RootElement.GetProperty("TotalRecordCount").GetInt32());
        Assert.Equal(0, body.RootElement.GetProperty("StartIndex").GetInt32());
        gateway.VerifyAll();
    }

    [Fact]
    public async Task JellyfinAuthenticatedSystemInfo_FallsBackForUnboundApiKeyOnPreTwelveServers()
    {
        var observedRequests = new List<string>();
        using var factory = new ProtocolFactory("Jellyfin", request =>
        {
            observedRequests.Add(request.RequestUri!.PathAndQuery);
            return request.RequestUri.AbsolutePath switch
            {
                "/Users/Me" => Json(StatusCodes.Status400BadRequest, """{"error":"API key has no current user"}"""),
                "/Users/user-1" => Json(StatusCodes.Status200OK, """{"Id":"user-1","Name":"Fixture User"}"""),
                _ => Json(StatusCodes.Status200OK, """{"Id":"server-1","Version":"10.11.11"}""")
            };
        });
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, "/System/Info");
        request.Headers.TryAddWithoutValidation(
            "X-Emby-Authorization",
            """MediaBrowser Client="Fixture", Device="Tests", DeviceId="test-1", Version="1", UserId="user-1", Token="fixture-token" """);

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(["/Users/Me", "/Users/user-1", "/System/Info"], observedRequests);
    }

    [Fact]
    public async Task JellyfinApiKeyFallback_DoesNotBindDeclaredUserToProviderActor()
    {
        var interaction = new RecordingInteractionAdapter();
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        using var factory = new ProtocolFactory(
            "Jellyfin",
            request => request.RequestUri!.AbsolutePath switch
            {
                "/Users/Me" => Json(StatusCodes.Status400BadRequest, """{"error":"API key has no current user"}"""),
                "/Users/user-1" => Json(StatusCodes.Status200OK, """{"Id":"user-1","Name":"Fixture User"}"""),
                _ => throw new InvalidOperationException($"Unexpected upstream request: {request.RequestUri}")
            },
            services =>
            {
                services.RemoveAll<IProtocolProviderGateway>();
                services.AddSingleton(gateway.Object);
                services.RemoveAll<IJellyfinInteractionProtocolAdapter>();
                services.AddSingleton<IJellyfinInteractionProtocolAdapter>(interaction);
            });
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            "/Items/ext-deezer-song-1/InstantMix");
        request.Headers.TryAddWithoutValidation(
            "X-Emby-Authorization",
            """MediaBrowser Client="Fixture", Device="Tests", DeviceId="test-1", Version="1", UserId="user-1", Token="fixture-token" """);

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.NotNull(interaction.LastContext);
        Assert.Equal("user-1", interaction.LastContext!.VerifiedBackendPrincipalId);
        Assert.Null(interaction.LastContext.Actor);
        gateway.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task JellyfinAuthorizationHeader_UsesUsersMeInsteadOfDeclaredVictim()
    {
        var interaction = new RecordingInteractionAdapter();
        using var factory = new ProtocolFactory(
            "Jellyfin",
            request => request.RequestUri!.AbsolutePath == "/Users/Me"
                ? Json(StatusCodes.Status200OK, """{"Id":"attacker","Name":"Current User"}""")
                : throw new InvalidOperationException($"Unexpected upstream request: {request.RequestUri}"),
            services =>
            {
                services.RemoveAll<IJellyfinInteractionProtocolAdapter>();
                services.AddSingleton<IJellyfinInteractionProtocolAdapter>(interaction);
            });
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            "/Items/ext-deezer-song-1/InstantMix");
        request.Headers.TryAddWithoutValidation(
            "X-Emby-Authorization",
            """MediaBrowser Client="Fixture", Device="Tests", DeviceId="test-1", Version="1", UserId="victim", Token="fixture-token" """);

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("attacker", interaction.LastContext?.VerifiedBackendPrincipalId);
        Assert.NotEqual("victim", interaction.LastContext?.VerifiedBackendPrincipalId);
    }

    [Theory]
    [InlineData("/Search/Hints?SearchTerm=fixture&Limit=2&api_key=fixture-key", false)]
    [InlineData("/Users/user-1/Search/Hints?SearchTerm=fixture&Limit=2&api_key=fixture-key", true)]
    public async Task JellyfinSearchHints_AppliesOneGlobalLimitAfterMerging(string path, bool userScoped)
    {
        var observedRequests = new List<string>();
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        gateway.Setup(service => service.SearchAsync(
                It.Is<ProtocolExecutionContext>(context => context.Protocol == ProtocolKind.Jellyfin &&
                    context.VerifiedBackendPrincipalId == "user-1"),
                "fixture", 2, 2, 2, null))
            .ReturnsAsync(new SearchResult
            {
                Songs = [new Song { Id = "external-song", Title = "Song", Artist = "Artist" }],
                Albums = [new Album { Id = "external-album", Title = "Album", Artist = "Artist" }],
                Artists = [new Artist { Id = "external-artist", Name = "Artist" }]
            });
        using var factory = new ProtocolFactory(
            "Jellyfin",
            request =>
            {
                observedRequests.Add(request.RequestUri!.PathAndQuery);
                return request.RequestUri.AbsolutePath == "/Users/Me"
                    ? Json(StatusCodes.Status200OK, """{"Id":"user-1"}""")
                    : Json(StatusCodes.Status200OK,
                        """{"SearchHints":[{"Id":"native-1","Type":"Audio"},{"Id":"native-2","Type":"Audio"}],"TotalRecordCount":2}""");
            },
            services =>
            {
                services.RemoveAll<IProtocolProviderGateway>();
                services.AddSingleton(gateway.Object);
            });
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(path);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, body.RootElement.GetProperty("SearchHints").GetArrayLength());
        Assert.Equal(2, body.RootElement.GetProperty("TotalRecordCount").GetInt32());
        Assert.Contains(observedRequests, request =>
            request.StartsWith("/Search/Hints?", StringComparison.Ordinal) &&
            (!userScoped || request.Contains("UserId=user-1", StringComparison.Ordinal)));
        Assert.DoesNotContain(observedRequests, request =>
            request.StartsWith("/Users/user-1/Search/Hints", StringComparison.Ordinal));
        gateway.VerifyAll();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task JellyfinSearchHints_RanksAllKindsTogetherWithNativeTiesFirst(bool userScoped)
    {
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        gateway.Setup(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), "Oblivion", 2, 2, 2, null))
            .ReturnsAsync(new SearchResult
            {
                Songs = [new Song { Id = "provider-song", Title = "Oblivion", Artist = "Grimes" }],
                Albums = [new Album { Id = "provider-album", Title = "Other album", Artist = "Other artist" }],
                Artists = [new Artist { Id = "provider-artist", Name = "Unrelated artist" }]
            });
        using var factory = new ProtocolFactory("Jellyfin", request =>
            request.RequestUri!.AbsolutePath == "/Users/Me"
                ? Json(200, """{"Id":"user-1"}""")
                : Json(200, """{"SearchHints":[{"ItemId":"native-song","Name":"Oblivion","Type":"Audio","Future":{"kept":true}}],"TotalRecordCount":1}"""),
            services =>
            {
                services.RemoveAll<IProtocolProviderGateway>();
                services.AddSingleton(gateway.Object);
            });
        using var client = factory.CreateClient();
        var prefix = userScoped ? "/Users/user-1" : "";

        using var response = await client.GetAsync($"{prefix}/Search/Hints?SearchTerm=Oblivion&Limit=2&api_key=fixture-key");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var hints = body.RootElement.GetProperty("SearchHints").EnumerateArray().ToArray();
        Assert.Equal(["native-song", "provider-song"], hints.Select(item => item.GetProperty("Id").GetString()));
        Assert.True(hints[0].GetProperty("Future").GetProperty("kept").GetBoolean());
        Assert.Equal("native-song", hints[0].GetProperty("ItemId").GetString());
        Assert.Equal(2, body.RootElement.GetProperty("TotalRecordCount").GetInt32());
        gateway.VerifyAll();
    }

    [Theory]
    [InlineData("Items")]
    [InlineData("Search/Hints")]
    public async Task JellyfinSearch_HidesOnlyTheProviderArtistThatSongsLinkToTheLibraryArtist(string endpoint)
    {
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        gateway.Setup(item => item.SearchAsync(It.IsAny<ProtocolExecutionContext>(), "Grimes", 0, 0, It.IsAny<int>(), null))
            .ReturnsAsync(new SearchResult
            {
                Artists =
                [
                    new Artist { Id = "provider-linked", Name = "grimes", ExternalProvider = "deezer", ExternalId = "linked" },
                    new Artist { Id = "provider-namesake", Name = "Grimes", ExternalProvider = "applemusic", ExternalId = "namesake" },
                    new Artist { Id = "provider-other", Name = "Other Artist", ExternalProvider = "deezer", ExternalId = "other" }
                ]
            });
        var links = new Mock<ILibraryArtistLinks>();
        links.Setup(item => item.ReadSavedAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, IReadOnlyList<LibraryArtistLink>> { ["Grimes"] = [new("deezer", "linked")] });
        var key = endpoint == "Items" ? "Items" : "SearchHints";
        using var factory = new ProtocolFactory("Jellyfin", request =>
            request.RequestUri!.AbsolutePath == "/Users/Me"
                ? Json(200, """{"Id":"user-1"}""")
                : Json(200, $$"""{"{{key}}":[{"Id":"native-artist","Name":"Grimes","Type":"MusicArtist","Future":true}],"TotalRecordCount":1}"""),
            services =>
            {
                services.RemoveAll<IProtocolProviderGateway>();
                services.AddSingleton(gateway.Object);
                services.RemoveAll<ILibraryArtistLinks>();
                services.AddSingleton(links.Object);
                services.AddSingleton<Microsoft.AspNetCore.Hosting.IStartupFilter, SonicPrincipalStartupFilter>();
                var policies = new Mock<IEffectiveProviderPolicyResolver>();
                policies.Setup(item => item.ResolveForUserAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
                    .ReturnsAsync((Guid user, CancellationToken _) => new EffectiveProviderPolicySnapshot(
                        ImmutableDictionary<ProviderCapabilityKind, ImmutableArray<string>>.Empty,
                        ImmutableHashSet<string>.Empty, AudioQualityPolicy.DefaultStep, 0.07)
                    { UserId = user, Preferences = new ListeningPreferences() });
                services.RemoveAll<IEffectiveProviderPolicyResolver>();
                services.AddSingleton(policies.Object);
            });
        using var client = factory.CreateClient();
        using var response = await client.GetAsync($"/{endpoint}?SearchTerm=Grimes&IncludeItemTypes=MusicArtist&Limit=10&api_key=fixture-key");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var rows = body.RootElement.GetProperty(key).EnumerateArray().ToArray();
        // Apple's Grimes shares only the name, so it stays; Deezer's is proven by songs to be the library's Grimes.
        Assert.Equal(["native-artist", "provider-namesake", "provider-other"], rows.Select(row => row.GetProperty("Id").GetString()).Order());
        Assert.True(rows.Single(row => row.GetProperty("Id").GetString() == "native-artist").GetProperty("Future").GetBoolean());
        gateway.VerifyAll();
    }

    [Fact]
    public async Task JellyfinAuthBoundary_RejectsBeforeSearchCacheProviderOrExternalActions()
    {
        using var fixtures = ReadFixture("jellyfin-auth-boundary.json");
        foreach (var fixture in fixtures.RootElement.EnumerateArray())
        {
            var verification = fixture.GetProperty("verification");
            var expected = fixture.GetProperty("expected");
            var observedRequests = new List<string>();
            var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);

            using var factory = new ProtocolFactory(
                "Jellyfin",
                request =>
                {
                    observedRequests.Add(request.RequestUri!.PathAndQuery);
                    return Json(
                        verification.GetProperty("status").GetInt32(),
                        verification.GetProperty("body").GetRawText());
                },
                services =>
                {
                    services.RemoveAll<IProtocolProviderGateway>();
                    services.AddSingleton(gateway.Object);
                });
            using var client = factory.CreateClient();
            var requestFixture = fixture.GetProperty("request");
            using var request = new HttpRequestMessage(
                new HttpMethod(requestFixture.GetProperty("method").GetString()!),
                requestFixture.GetProperty("path").GetString());
            if (requestFixture.TryGetProperty("header", out var header))
            {
                request.Headers.TryAddWithoutValidation(
                    header.GetString()!,
                    requestFixture.GetProperty("credential").GetString());
            }

            using var response = await client.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();

            Assert.Equal(expected.GetProperty("status").GetInt32(), (int)response.StatusCode);
            Assert.Equal(
                expected.GetProperty("body").GetRawText(),
                JsonDocument.Parse(body).RootElement.GetRawText());
            Assert.Equal(
                [ModernJellyfinPath(verification.GetProperty("pathAndQuery").GetString()!)],
                observedRequests);
            gateway.VerifyNoOtherCalls();
        }
    }

    [Fact]
    public async Task JellyfinAuthBoundary_AllowsVerifiedClientAndForwardsOnlyCredentialQuery()
    {
        var observedRequests = new List<string>();
        using var factory = new ProtocolFactory("Jellyfin", request =>
        {
            observedRequests.Add(request.RequestUri!.PathAndQuery);
            return request.RequestUri.AbsolutePath.Equals("/Users/Me", StringComparison.Ordinal)
                ? Json(StatusCodes.Status200OK, """{"Id":"user-1","Name":"Fixture User"}""")
                : Json(StatusCodes.Status200OK, """{"Items":[],"TotalRecordCount":0,"StartIndex":0}""");
        });
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            "/Items?IncludeItemTypes=Audio&api_key=fixture-valid-key");

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(
            [
                "/Users/Me?ApiKey=fixture-valid-key",
                "/Items?IncludeItemTypes=Audio&ApiKey=fixture-valid-key"
            ],
            observedRequests);
    }

    [Fact]
    public async Task JellyfinSongBrowse_AsksTheMediaServerOnlyForTheFieldsTheClientAsked()
    {
        var observedRequests = new List<string>();
        using var factory = new ProtocolFactory("Jellyfin", request =>
        {
            observedRequests.Add(request.RequestUri!.PathAndQuery);
            return request.RequestUri.AbsolutePath.Equals("/Users/Me", StringComparison.Ordinal)
                ? Json(StatusCodes.Status200OK, """{"Id":"user-1","Name":"Fixture User"}""")
                : Json(StatusCodes.Status200OK, """{"Items":[{"Id":"song-1","Type":"Audio","Genres":["Rock"]}],"TotalRecordCount":1,"StartIndex":0}""");
        });
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(
            "/Items?Recursive=true&IncludeItemTypes=Audio&Fields=Genres&api_key=fixture-valid-key");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var relayed = observedRequests.Where(path => path.StartsWith("/Items?", StringComparison.Ordinal)).ToArray();
        Assert.NotEmpty(relayed);
        Assert.All(relayed, path => Assert.DoesNotContain("MediaSources", path, StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain("MediaSources", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task JellyfinApiKey_UserPathFallsBackBeforeNativeRelay()
    {
        var observedRequests = new List<string>();
        using var factory = new ProtocolFactory("Jellyfin", request =>
        {
            observedRequests.Add(request.RequestUri!.PathAndQuery);
            return request.RequestUri!.AbsolutePath == "/Users/Me"
                ? Json(StatusCodes.Status400BadRequest, """{"error":"API key has no current user"}""")
                : Json(StatusCodes.Status200OK, """{"Id":"user-1","Name":"Fixture User","Policy":{"IsDisabled":false}}""");
        });
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/Users/user-1?api_key=fixture-key");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(
            [
                "/Users/Me?ApiKey=fixture-key",
                "/Users/user-1?ApiKey=fixture-key",
                "/Users/user-1?ApiKey=fixture-key"
            ],
            observedRequests);
    }

    [Fact]
    public async Task JellyfinStaticMusicRoute_BeatsParameterizedItemRoute()
    {
        var observedRequests = new List<string>();
        using var factory = new ProtocolFactory("Jellyfin", request =>
        {
            observedRequests.Add(request.RequestUri!.PathAndQuery);
            return request.RequestUri.AbsolutePath == "/Users/Me"
                ? Json(StatusCodes.Status200OK, """{"Id":"user-1","Name":"Fixture User"}""")
                : Json(StatusCodes.Status200OK, """[{"Id":"album-1","Type":"MusicAlbum"}]""");
        });
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/Items/Latest?api_key=fixture-key&Limit=1");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, observedRequests.Count);
        Assert.StartsWith("/Items/Latest?", observedRequests[1], StringComparison.Ordinal);
        Assert.Contains("IncludeItemTypes=", observedRequests[1], StringComparison.Ordinal);
    }

    [Fact]
    public async Task JellyfinMusicRoot_UsesFullItemRouteAndCallerAuthentication()
    {
        var observedRequests = new List<string>();
        using var factory = new ProtocolFactory(
            "Jellyfin",
            request =>
            {
                observedRequests.Add(request.RequestUri!.PathAndQuery);
                return request.RequestUri.AbsolutePath switch
                {
                    "/Users/Me" => Json(StatusCodes.Status200OK, """{"Id":"user-1","Name":"Fixture User"}"""),
                    "/UserViews" => Json(StatusCodes.Status200OK, """{"Items":[{"Id":"music-1","CollectionType":"music"}]}"""),
                    _ => Json(StatusCodes.Status200OK,
                        """{"Id":"music-1","Type":"CollectionFolder","CollectionType":"music","Etag":"full-object"}""")
                };
            },
            configuration: new Dictionary<string, string?>
            {
                ["Jellyfin:LibraryId"] = "music-1",
                ["Jellyfin:UserId"] = "user-1"
            });
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/Items/Root?api_key=fixture-key&UserId=user-1");
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("full-object", body.RootElement.GetProperty("Etag").GetString());
        Assert.Equal(
            [
                "/Users/Me?ApiKey=fixture-key",
                "/UserViews?ApiKey=fixture-key&UserId=user-1",
                "/Items/music-1?ApiKey=fixture-key&UserId=user-1"
            ],
            observedRequests);
    }

    [Fact]
    public async Task JellyfinMusicRoot_UsesLibraryVisibleToCaller()
    {
        var observedRequests = new List<string>();
        using var factory = new ProtocolFactory(
            "Jellyfin",
            request =>
            {
                observedRequests.Add(request.RequestUri!.PathAndQuery);
                return request.RequestUri.AbsolutePath switch
                {
                    "/Users/Me" => Json(StatusCodes.Status200OK, """{"Id":"user-1"}"""),
                    "/UserViews" => Json(StatusCodes.Status200OK,
                        """{"Items":[{"Id":"visible-music","CollectionType":"music"}]}"""),
                    "/Items/visible-music" => Json(StatusCodes.Status200OK,
                        """{"Id":"visible-music","Type":"CollectionFolder","CollectionType":"music"}"""),
                    _ => throw new InvalidOperationException($"Unexpected upstream request: {request.RequestUri}")
                };
            },
            configuration: new Dictionary<string, string?>
            {
                ["Jellyfin:LibraryId"] = "global-music",
                ["Jellyfin:UserId"] = "admin-user"
            });
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/Items/Root?api_key=fixture-key&UserId=user-1");
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("visible-music", body.RootElement.GetProperty("Id").GetString());
        Assert.Contains("/UserViews?ApiKey=fixture-key&UserId=user-1", observedRequests);
        Assert.Contains("/Items/visible-music?ApiKey=fixture-key&UserId=user-1", observedRequests);
        Assert.DoesNotContain(observedRequests, request => request.Contains("global-music", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(403, "{}")]
    [InlineData(200, "{\"Items\":[]}")]
    [InlineData(200, "{}")]
    public async Task JellyfinMusicRoot_DoesNotFallBackToConfiguredAdministratorLibrary(int status, string views)
    {
        var observed = new List<string>();
        using var factory = new ProtocolFactory("Jellyfin", request =>
        {
            observed.Add(request.RequestUri!.AbsolutePath);
            return request.RequestUri.AbsolutePath switch
            {
                "/Users/Me" => Json(200, """{"Id":"listener"}"""),
                "/UserViews" => Json(status, views),
                _ => throw new InvalidOperationException("Unexpected administrator library lookup")
            };
        }, configuration: new Dictionary<string, string?> { ["Jellyfin:LibraryId"] = "admin-library" });
        using var client = factory.CreateClient();
        using var response = await client.GetAsync("/Items/Root?api_key=fixture-key");
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal(["/Users/Me", "/UserViews"], observed);
    }

    [Fact]
    public async Task JellyfinMusicRoot_PreservesNativeRootForMultipleVisibleMusicLibraries()
    {
        var observed = new List<string>();
        using var factory = new ProtocolFactory("Jellyfin", request =>
        {
            observed.Add(request.RequestUri!.AbsolutePath);
            return request.RequestUri.AbsolutePath switch
            {
                "/Users/Me" => Json(200, """{"Id":"listener"}"""),
                "/UserViews" => Json(200, """{"Items":[{"Id":"music-a","CollectionType":"music"},{"Id":"music-b","CollectionType":"music"}]}"""),
                "/Items/Root" => Json(200, """{"Id":"native-root","Type":"UserRootFolder","Etag":"unchanged"}"""),
                _ => throw new InvalidOperationException("Unexpected single-library selection")
            };
        });
        using var client = factory.CreateClient();
        using var response = await client.GetAsync("/Items/Root?api_key=fixture-key");
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("native-root", body.RootElement.GetProperty("Id").GetString());
        Assert.Equal("unchanged", body.RootElement.GetProperty("Etag").GetString());
        Assert.Equal(["/Users/Me", "/UserViews", "/Items/Root"], observed);
    }

    [Theory]
    [InlineData("Download")]
    [InlineData("File")]
    public async Task JellyfinNativeFileHead_PreservesMethodAndStatus(string route)
    {
        HttpMethod? observedMethod = null;
        using var factory = new ProtocolFactory("Jellyfin", request =>
        {
            if (request.RequestUri!.AbsolutePath == "/Users/Me")
                return Json(StatusCodes.Status200OK, """{"Id":"user-1","Name":"Fixture User"}""");
            if (request.RequestUri.AbsolutePath == "/Items")
                return ItemLookup("""{"Id":"0123456789abcdef0123456789abcdef","Type":"Audio"}""");
            observedMethod = request.Method;
            return new HttpResponseMessage(HttpStatusCode.MethodNotAllowed);
        });
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(
            HttpMethod.Head,
            $"/Items/0123456789abcdef0123456789abcdef/{route}?api_key=fixture-key");

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
        Assert.Equal(HttpMethod.Head, observedMethod);
    }

    [Fact]
    public async Task JellyfinNativePlaylistItems_PreserveUpstreamTotalWhenEveryRowIsAudio()
    {
        const string playlistId = "0123456789abcdef0123456789abcdef";
        using var factory = new ProtocolFactory("Jellyfin", request =>
        {
            if (request.RequestUri!.AbsolutePath == "/Users/Me")
                return Json(StatusCodes.Status200OK, """{"Id":"user-1","Name":"Fixture User"}""");
            if (request.RequestUri.AbsolutePath == "/Items")
                return ItemLookup($$"""{"Id":"{{playlistId}}","Type":"Playlist"}""");
            return Json(StatusCodes.Status200OK,
                """{"Items":[{"Id":"song-1","Type":"Audio","Sentinel":"complete"}],"TotalRecordCount":903,"StartIndex":0}""");
        });
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(
            $"/Playlists/{playlistId}/Items?Limit=100&api_key=fixture-key");
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(903, body.RootElement.GetProperty("TotalRecordCount").GetInt32());
        Assert.Equal("complete",
            body.RootElement.GetProperty("Items")[0].GetProperty("Sentinel").GetString());
    }

    [Fact]
    public async Task JellyfinSearchAdapter_PreservesFixtureStatusBodyAndPaging()
    {
        using var fixture = ReadFixture("jellyfin-search-shaping.json");
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        gateway
            .Setup(service => service.SearchAsync(
                It.Is<ProtocolExecutionContext>(context => context.Protocol == ProtocolKind.Jellyfin &&
                    context.VerifiedBackendPrincipalId == "user-1"),
                "fixture",
                20,
                0,
                0, null))
            .ReturnsAsync(new SearchResult());
        gateway
            .Setup(service => service.SearchPlaylistsAsync(
                It.Is<ProtocolExecutionContext>(context => context.Protocol == ProtocolKind.Jellyfin &&
                    context.VerifiedBackendPrincipalId == "user-1"),
                "fixture",
                20))
            .ReturnsAsync([]);

        using var factory = new ProtocolFactory(
            "Jellyfin",
            request => request.RequestUri!.AbsolutePath.Equals("/Users/Me", StringComparison.Ordinal)
                ? Json(StatusCodes.Status200OK, """{"Id":"user-1","Name":"Fixture User"}""")
                : Json(StatusCodes.Status200OK, fixture.RootElement.GetProperty("upstream").GetProperty("body").GetRawText()),
            services =>
            {
                services.RemoveAll<IProtocolProviderGateway>();
                services.AddSingleton(gateway.Object);
            });
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(
            fixture.RootElement.GetProperty("request").GetProperty("path").GetString());
        var body = await response.Content.ReadAsStringAsync();
        var expected = fixture.RootElement.GetProperty("expected");

        Assert.Equal(expected.GetProperty("status").GetInt32(), (int)response.StatusCode);
        Assert.Equal(
            expected.GetProperty("contentType").GetString(),
            response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(
            CanonicalJson(expected.GetProperty("body")),
            CanonicalJson(JsonDocument.Parse(body).RootElement));
        gateway.Verify(service => service.SearchAsync(
            It.Is<ProtocolExecutionContext>(context => context.Protocol == ProtocolKind.Jellyfin &&
                context.VerifiedBackendPrincipalId == "user-1"),
            "fixture", 20, 0, 0, null), Times.Once);
    }

    [Fact]
    public async Task JellyfinItemAndImageAdapters_PreserveExternalShapingProviderCoverAndConditionalResponse()
    {
        using var fixture = ReadFixture("jellyfin-item-image-shaping.json");
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        gateway.Setup(service => service.GetStoredSongArtworkAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", It.IsAny<string>()))
            .ReturnsAsync((string?)null);
        gateway.Setup(service => service.GetSongAsync(
                It.Is<ProtocolExecutionContext>(context => context.Protocol == ProtocolKind.Jellyfin &&
                    context.VerifiedBackendPrincipalId == "user-1" && context.Actor != null),
                "deezer", "42"))
            .ReturnsAsync(new Song
            {
                Id = "ext-deezer-song-42",
                ExternalId = "42",
                ExternalProvider = "deezer",
                IsLocal = false,
                Title = "Fixture Song",
                Artist = "Fixture Artist",
                Album = "Fixture Album",
                Duration = 123
            });
        gateway.Setup(service => service.GetSongAsync(
                It.Is<ProtocolExecutionContext>(context => context.Protocol == ProtocolKind.Jellyfin &&
                    context.VerifiedBackendPrincipalId == "user-1" && context.Actor != null),
                "deezer", "no-art"))
            .ReturnsAsync(new Song
            {
                Id = "ext-deezer-song-no-art",
                ExternalId = "no-art",
                ExternalProvider = "deezer",
                IsLocal = false,
                Title = "No Art"
            });

        using var factory = new ProtocolFactory(
            "Jellyfin",
            request => request.RequestUri!.AbsolutePath.Equals("/Users/Me", StringComparison.Ordinal)
                ? Json(StatusCodes.Status200OK, """{"Id":"user-1","Name":"Fixture User"}""")
                : throw new InvalidOperationException($"Unexpected upstream request: {request.RequestUri}"),
            services =>
            {
                AddArtworkPrincipal(services, "user-1");
                services.RemoveAll<ILibraryIndexService>();
                services.AddSingleton(Mock.Of<ILibraryIndexService>());
                services.RemoveAll<IProtocolProviderGateway>();
                services.AddSingleton(gateway.Object);
            });
        using var client = factory.CreateClient();

        var itemFixture = fixture.RootElement.GetProperty("item");
        using var itemResponse = await client.GetAsync(itemFixture.GetProperty("requestPath").GetString());
        using var itemBody = JsonDocument.Parse(await itemResponse.Content.ReadAsStringAsync());
        var expectedItem = itemFixture.GetProperty("expected");
        Assert.Equal(expectedItem.GetProperty("status").GetInt32(), (int)itemResponse.StatusCode);
        Assert.Equal(expectedItem.GetProperty("contentType").GetString(), itemResponse.Content.Headers.ContentType?.MediaType);
        Assert.Equal(expectedItem.GetProperty("id").GetString(), itemBody.RootElement.GetProperty("Id").GetString());
        Assert.Equal(expectedItem.GetProperty("name").GetString(), itemBody.RootElement.GetProperty("Name").GetString());
        Assert.Equal(expectedItem.GetProperty("type").GetString(), itemBody.RootElement.GetProperty("Type").GetString());
        Assert.Equal(expectedItem.GetProperty("providerId").GetString(),
            itemBody.RootElement.GetProperty("ProviderIds").GetProperty("deezer").GetString());

        var imageFixture = fixture.RootElement.GetProperty("image");
        using var imageResponse = await client.GetAsync(imageFixture.GetProperty("requestPath").GetString());
        var imageBytes = await imageResponse.Content.ReadAsByteArrayAsync();
        var expectedImage = imageFixture.GetProperty("expected");
        Assert.Equal(expectedImage.GetProperty("status").GetInt32(), (int)imageResponse.StatusCode);
        Assert.Equal(expectedImage.GetProperty("contentType").GetString(), imageResponse.Content.Headers.ContentType?.MediaType);
        using var coverBitmap = SKBitmap.Decode(imageBytes);
        Assert.Equal(expectedImage.GetProperty("width").GetInt32(), coverBitmap.Width);
        Assert.Equal(expectedImage.GetProperty("height").GetInt32(), coverBitmap.Height);
        Assert.NotNull(imageResponse.Headers.ETag);

        using var conditionalRequest = new HttpRequestMessage(HttpMethod.Get, imageFixture.GetProperty("requestPath").GetString());
        conditionalRequest.Headers.IfNoneMatch.Add(imageResponse.Headers.ETag);
        using var conditionalResponse = await client.SendAsync(conditionalRequest);
        Assert.Equal(expectedImage.GetProperty("conditionalStatus").GetInt32(), (int)conditionalResponse.StatusCode);
        Assert.Empty(await conditionalResponse.Content.ReadAsByteArrayAsync());

        using var headRequest = new HttpRequestMessage(
            HttpMethod.Head,
            imageFixture.GetProperty("requestPath").GetString());
        using var headResponse = await client.SendAsync(headRequest);
        Assert.Equal(HttpStatusCode.OK, headResponse.StatusCode);
        Assert.Equal(expectedImage.GetProperty("contentType").GetString(),
            headResponse.Content.Headers.ContentType?.MediaType);
        Assert.Empty(await headResponse.Content.ReadAsByteArrayAsync());

        using var pathImageResponse = await client.GetAsync(
            "/Items/ext-deezer-song-no-art/Images/Primary/0/no-art/png/300/300/0/0?api_key=fixture-key");
        Assert.Equal(HttpStatusCode.OK, pathImageResponse.StatusCode);
        using var pathBitmap = SKBitmap.Decode(await pathImageResponse.Content.ReadAsByteArrayAsync());
        Assert.Equal(300, pathBitmap.Width);
        Assert.Equal(300, pathBitmap.Height);

        // An app that draws its own placeholder says so on this route with standin=0 and gets no picture, at whatever
        // width; an app that does not say so still gets the mark.
        using var optedOut = await client.GetAsync("/Items/ext-deezer-song-no-art/Images/Primary?fillWidth=300&quality=90&standin=0&api_key=fixture-key");
        Assert.Equal(HttpStatusCode.NotFound, optedOut.StatusCode);
        using var marked = await client.GetAsync("/Items/ext-deezer-song-no-art/Images/Primary?fillWidth=300&quality=90&api_key=fixture-key");
        Assert.Equal(HttpStatusCode.OK, marked.StatusCode);

        // An app on the native API draws its own placeholder, so the same song has no picture there, while a song
        // with a cover of its own still has one.
        factory.Services.GetRequiredService<DurableStorageState>().Set(DurableStorageReadiness.Ready);
        await SetClientApiEnabledAsync(factory, true);
        static string Native(string item) => "/allstarr/v1/artwork/" + Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(item + "\nno-art"))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        using var nativeRequest = new HttpRequestMessage(HttpMethod.Get, Native("ext-deezer-song-no-art"));
        nativeRequest.Headers.Authorization = new("Bearer", "fixture-key");
        using var nativeResponse = await client.SendAsync(nativeRequest);
        Assert.Equal(HttpStatusCode.NotFound, nativeResponse.StatusCode);
        gateway.VerifyAll();
    }

    [Fact]
    public async Task JellyfinExternalAlbumImage_ParsesHyphenatedProviderAndReturnsPositiveArtwork()
    {
        var artworkBytes = new byte[] { 10, 20, 30, 40 };
        var observedPaths = new List<string>();
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        gateway.Setup(service => service.GetAlbumAsync(
                It.Is<ProtocolExecutionContext>(context => context.Protocol == ProtocolKind.Jellyfin &&
                    context.VerifiedBackendPrincipalId == "verified-user" && context.Actor != null),
                "apple-musickit",
                "i.album"))
            .ReturnsAsync(new Album
            {
                Id = "ext-apple-musickit-album-i.album",
                ExternalProvider = "apple-musickit",
                ExternalId = "i.album",
                Title = "Library Album",
                Artist = "Library Artist",
                CoverArtUrl = "https://is1-ssl.mzstatic.com/image/thumb/library/1024x1024bb.jpg",
                IsLocal = false
            });
        using var factory = new ProtocolFactory(
            "Jellyfin",
            request =>
            {
                observedPaths.Add(request.RequestUri!.PathAndQuery);
                if (request.RequestUri.AbsolutePath == "/Users/Me")
                    return Json(StatusCodes.Status200OK, """{"Id":"verified-user"}""");
                if (request.RequestUri.Host == "is1-ssl.mzstatic.com")
                {
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new ByteArrayContent(artworkBytes)
                        {
                            Headers = { ContentType = new("image/jpeg") }
                        }
                    };
                }
                throw new InvalidOperationException($"Unexpected upstream request: {request.RequestUri}");
            },
            services =>
            {
                AddArtworkPrincipal(services, "verified-user");
                services.RemoveAll<IProtocolProviderGateway>();
                services.AddSingleton(gateway.Object);
            });
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(
            "/Items/ext-apple-musickit-album-i.album/Images/Primary?api_key=fixture-key&tag=revision-1");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("image/jpeg", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(artworkBytes, await response.Content.ReadAsByteArrayAsync());
        Assert.NotNull(response.Headers.ETag);
        Assert.Contains(observedPaths, path => path == "/Users/Me?ApiKey=fixture-key");
        Assert.Contains(observedPaths, path => path == "/image/thumb/library/1024x1024bb.jpg");
        gateway.VerifyAll();
    }

    [Fact]
    public async Task JellyfinSpotifyPlaylistImage_UsesAccountScopedTypedArtwork()
    {
        var artworkBytes = new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 };
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        gateway.Setup(service => service.ResolvePlaylistArtworkAsync(
                It.Is<ProtocolExecutionContext>(context => context.Protocol == ProtocolKind.Jellyfin &&
                    context.VerifiedBackendPrincipalId == "verified-user" && context.Actor != null),
                "spotify",
                "playlist-1",
                10 * 1024 * 1024))
            .ReturnsAsync(new ProviderPlaylistArtwork(artworkBytes, "image/jpeg"));
        using var factory = new ProtocolFactory(
            "Jellyfin",
            request => request.RequestUri!.AbsolutePath == "/Users/Me"
                ? Json(StatusCodes.Status200OK, """{"Id":"verified-user"}""")
                : throw new InvalidOperationException($"Unexpected upstream request: {request.RequestUri}"),
            services =>
            {
                AddArtworkPrincipal(services, "verified-user");
                services.RemoveAll<IProtocolProviderGateway>();
                services.AddSingleton(gateway.Object);
            });
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(
            "/Items/ext-spotify-playlist-playlist-1/Images/Primary?api_key=fixture-key");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("image/jpeg", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(artworkBytes, await response.Content.ReadAsByteArrayAsync());
        gateway.VerifyAll();
    }

    [Fact]
    public async Task JellyfinSynthesizedLongImageRoute_HonorsSizeAndFormat()
    {
        using var bitmap = new SKBitmap(new SKImageInfo(
            8, 4, SKColorType.Rgba8888, SKAlphaType.Opaque));
        bitmap.Erase(SKColors.Red);
        using var sourceImage = SKImage.FromBitmap(bitmap);
        using var sourceData = sourceImage.Encode(SKEncodedImageFormat.Png, 100);
        var sourceBytes = sourceData.ToArray();
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        gateway.Setup(service => service.GetAlbumAsync(
                It.Is<ProtocolExecutionContext>(context => context.Protocol == ProtocolKind.Jellyfin &&
                    context.VerifiedBackendPrincipalId == "user-1" && context.Actor != null),
                "deezer", "42"))
            .ReturnsAsync(new Album
            {
                Id = "ext-deezer-album-42",
                ExternalProvider = "deezer",
                ExternalId = "42",
                Title = "Fixture Album",
                CoverArtUrl = "https://images.example.test/cover.png"
            });
        using var factory = new ProtocolFactory(
            "Jellyfin",
            request => request.RequestUri!.AbsolutePath switch
            {
                "/Users/Me" => Json(StatusCodes.Status200OK, """{"Id":"user-1"}"""),
                "/cover.png" => new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(sourceBytes)
                    {
                        Headers = { ContentType = new("image/png") }
                    }
                },
                _ => throw new InvalidOperationException($"Unexpected upstream request: {request.RequestUri}")
            },
            services =>
            {
                AddArtworkPrincipal(services, "user-1");
                services.RemoveAll<IProtocolProviderGateway>();
                services.AddSingleton(gateway.Object);
            });
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(
            "/Items/ext-deezer-album-42/Images/Primary/0/revision/jpg/2/2/0/0?api_key=fixture-key");
        var resultBytes = await response.Content.ReadAsByteArrayAsync();
        using var resultBitmap = SKBitmap.Decode(resultBytes);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("image/jpeg", response.Content.Headers.ContentType?.MediaType);
        Assert.NotNull(resultBitmap);
        Assert.Equal(2, resultBitmap.Width);
        Assert.Equal(1, resultBitmap.Height);
        gateway.VerifyAll();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task JellyfinExternalSongImage_WithoutProviderActor_UsesPublicTypedArtwork(bool hasPlayerToken)
    {
        var artworkBytes = new byte[] { 0xFF, 0xD8, 0x01, 0x02, 0xFF, 0xD9 };
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        gateway.Setup(service => service.GetPublicArtworkUriAsync(
                "applemusic",
                ProviderResourceKind.Track,
                "6768469976",
                It.IsAny<CancellationToken>(), false))
            .ReturnsAsync(new Uri("https://is1-ssl.mzstatic.com/image/thumb/song/1024x1024bb.jpg"));
        using var factory = new ProtocolFactory(
            "Jellyfin",
            request => request.RequestUri!.AbsolutePath == "/Users/Me"
                ? Json(StatusCodes.Status200OK, """{"Id":"user-1"}""")
                : request.RequestUri.Host == "is1-ssl.mzstatic.com"
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(artworkBytes)
                    {
                        Headers = { ContentType = new("image/jpeg") }
                    }
                }
                : throw new InvalidOperationException($"Unexpected upstream request: {request.RequestUri}"),
            services =>
            {
                services.RemoveAll<IProtocolProviderGateway>();
                services.AddSingleton(gateway.Object);
            });
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(
            "/Items/ext-applemusic-song-6768469976/Images/Primary?fillHeight=600&fillWidth=600" +
            (hasPlayerToken ? "&api_key=fixture-key" : ""));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("image/jpeg", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(artworkBytes, await response.Content.ReadAsByteArrayAsync());
        gateway.VerifyAll();
        gateway.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task JellyfinVirtualPlaylistImage_WithoutStoredCover_ReturnsNotFound()
    {
        const string virtualId = "allstarr-vpl-0198a537719c7ea89e5a17e1f2f963f0";
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        var virtualization = new Mock<IPlaylistVirtualizationService>(MockBehavior.Strict);
        using var factory = new ProtocolFactory(
            "Jellyfin",
            _ => throw new InvalidOperationException("Anonymous playlist artwork must not reach the backend."),
            services =>
            {
                services.RemoveAll<IProtocolProviderGateway>();
                services.AddSingleton(gateway.Object);
                services.RemoveAll<IPlaylistVirtualizationService>();
                services.AddSingleton(virtualization.Object);
            });
        using var client = factory.CreateClient();

        using var response = await client.GetAsync($"/Items/{virtualId}/Images/Primary");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Empty(await response.Content.ReadAsByteArrayAsync());
        virtualization.VerifyNoOtherCalls();
        gateway.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(false, "GET", "")]
    [InlineData(true, "GET", "")]
    [InlineData(false, "POST", "&Fields=Genres")]
    [InlineData(true, "POST", "&Fields=Genres")]
    public async Task JellyfinApplePlaybackInfo_AdvertisesInspectedSourceWithoutTranscoding(bool knownRecording, string method, string fields)
    {
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        gateway.Setup(service => service.GetSongAsync(
                It.Is<ProtocolExecutionContext>(context => context.Protocol == ProtocolKind.Jellyfin &&
                    context.VerifiedBackendPrincipalId == "verified-user"),
                "applemusic",
                "6768469976"))
            .ReturnsAsync(new Song
            {
                Id = knownRecording ? "ext-deezer-first" : "ext-applemusic-song-6768469976",
                CanonicalRecordingId = knownRecording ? Guid.CreateVersion7() : null,
                ExternalProvider = "applemusic",
                ExternalId = "6768469976",
                Title = "Playback Track",
                Artist = "Fixture Artist",
                Album = "Fixture Album",
                Duration = 180,
                IsLocal = false
            });
        gateway.Setup(service => service.OpenStreamAsync(It.IsAny<ProtocolExecutionContext>(), "applemusic", "6768469976",
                ProviderAudioQuality.Any, null, true))
            .ReturnsAsync(() => new ProtocolProviderStream(new HttpResponseMessage(HttpStatusCode.OK),
                new ProviderStreamLease("fixture", new Uri("https://fixture.invalid/audio"), DateTimeOffset.UtcNow.AddMinutes(1),
                    true, true, new("audio/flac", "flac", "flac"), ProviderStreamRetryBehavior.DoNotRetry), "applemusic", "6768469976"));
        using var factory = new ProtocolFactory(
            "Jellyfin",
            request => request.RequestUri!.AbsolutePath == "/Users/Me"
                ? Json(StatusCodes.Status200OK, """{"Id":"verified-user"}""")
                : throw new InvalidOperationException($"Unexpected upstream request: {request.RequestUri}"),
            services =>
            {
                services.RemoveAll<IProtocolProviderGateway>();
                services.AddSingleton(gateway.Object);
            });
        using var client = factory.CreateClient();

        using var request = new HttpRequestMessage(new HttpMethod(method),
            "/Items/ext-applemusic-song-6768469976/PlaybackInfo?api_key=fixture-key" + fields);
        using var response = await client.SendAsync(request);
        var responseBody = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, responseBody);
        using var document = JsonDocument.Parse(responseBody);
        var source = document.RootElement.GetProperty("MediaSources")[0];

        Assert.Equal("flac", source.GetProperty("Container").GetString());
        Assert.Equal(
            knownRecording ? "/Audio/ext-deezer-first/stream.flac?static=true&AudioCodec=flac" : "/Audio/ext-applemusic-song-6768469976/stream.flac?static=true&AudioCodec=flac",
            source.GetProperty("DirectStreamUrl").GetString());
        Assert.False(source.TryGetProperty("TranscodingUrl", out _));
        Assert.False(source.GetProperty("SupportsTranscoding").GetBoolean());
        Assert.False(source.GetProperty("RequiresOpening").GetBoolean());
        Assert.True(source.GetProperty("SupportsDirectStream").GetBoolean());
        gateway.VerifyAll();
    }

    [Fact]
    public async Task JellyfinLocalImage_ForwardsPlayerTokenAndReturnsArtwork()
    {
        var artworkBytes = new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 };
        var playerTokenReachedVerification = false;
        var playerTokenReachedArtwork = false;
        using var factory = new ProtocolFactory("Jellyfin", request =>
        {
            var hasPlayerToken = request.Headers.TryGetValues("Authorization", out var values) &&
                                 values.Any(value => value.Contains(
                                     "Token=\"fixture-player-token\"", StringComparison.Ordinal));
            if (request.RequestUri!.AbsolutePath == "/Users/Me")
            {
                playerTokenReachedVerification = hasPlayerToken;
                return Json(StatusCodes.Status200OK, """{"Id":"verified-user"}""");
            }

            if (request.RequestUri.AbsolutePath == "/Items/local-song/Images/Primary")
            {
                playerTokenReachedArtwork = hasPlayerToken;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent(artworkBytes)
                    {
                        Headers = { ContentType = new("image/jpeg") }
                    }
                };
            }

            if (IsItemLookup(request, "local-song"))
            {
                return ItemLookup("""{"Id":"local-song","Type":"Audio"}""");
            }

            throw new InvalidOperationException($"Unexpected upstream request: {request.RequestUri}");
        });
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            "/Items/local-song/Images/Primary?maxWidth=300&maxHeight=300&tag=art-v1");
        request.Headers.TryAddWithoutValidation("X-Emby-Token", "fixture-player-token");

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("image/jpeg", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(artworkBytes, await response.Content.ReadAsByteArrayAsync());
        Assert.True(playerTokenReachedVerification);
        Assert.True(playerTokenReachedArtwork);
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("HEAD")]
    public async Task JellyfinNativeLongImageRelay_PreservesRangeValidatorsAndDecimalPath(string method)
    {
        const string imagePath =
            "/Items/local-song/Images/Primary/0/art-v1/jpg/300/300/12.5/0?quality=90";
        var observed = new List<(string Method, string PathAndQuery, string? Range, string? IfRange)>();
        using var factory = new ProtocolFactory("Jellyfin", request =>
        {
            observed.Add((
                request.Method.Method,
                request.RequestUri!.PathAndQuery,
                request.Headers.TryGetValues("Range", out var ranges) ? ranges.Single() : null,
                request.Headers.TryGetValues("If-Range", out var validators) ? validators.Single() : null));
            if (IsItemLookup(request, "local-song"))
                return ItemLookup("""{"Id":"local-song","Type":"Audio"}""");
            if (request.RequestUri.AbsolutePath == "/Users/Me")
                return Json(StatusCodes.Status400BadRequest, """{"error":"API key has no current user"}""");
            if (request.RequestUri.AbsolutePath == "/Users/user-1")
                return Json(StatusCodes.Status200OK, """{"Id":"user-1"}""");

            Assert.Equal(imagePath, request.RequestUri.PathAndQuery);
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
            {
                Content = new ByteArrayContent([8, 9, 10, 11])
            };
            response.Content.Headers.ContentType = new("image/jpeg");
            response.Content.Headers.ContentRange = new(8, 11, 32);
            response.Headers.AcceptRanges.Add("bytes");
            response.Headers.ETag = new("\"art-v1\"");
            return response;
        });
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(new HttpMethod(method), imagePath);
        request.Headers.TryAddWithoutValidation(
            "X-Emby-Authorization",
            """MediaBrowser Client="Fixture", Device="Tests", DeviceId="test-1", Version="1", UserId="user-1", Token="fixture-token" """);
        request.Headers.TryAddWithoutValidation("Range", "bytes=8-11");
        request.Headers.TryAddWithoutValidation("If-Range", "\"art-v1\"");

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode);
        Assert.Equal("image/jpeg", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal("bytes 8-11/32", response.Content.Headers.ContentRange?.ToString());
        Assert.Equal("\"art-v1\"", response.Headers.ETag?.Tag);
        Assert.Equal("bytes", response.Headers.AcceptRanges.Single());
        Assert.Equal(method == "HEAD" ? Array.Empty<byte>() : new byte[] { 8, 9, 10, 11 },
            await response.Content.ReadAsByteArrayAsync());
        Assert.Equal(["/Items?ids=local-song&limit=1", "/Users/Me", "/Users/user-1", imagePath],
            observed.Select(item => item.PathAndQuery));
        Assert.Equal(method, observed[^1].Method);
        Assert.Equal("bytes=8-11", observed[^1].Range);
        Assert.Equal("\"art-v1\"", observed[^1].IfRange);
    }

    [Theory]
    [InlineData("backend,lrclib", true, true, true)]
    [InlineData("lrclib,backend", true, true, false)]
    [InlineData("backend,lrclib", false, true, false)]
    [InlineData("backend,lrclib", false, false, true)]
    public async Task JellyfinNativeLyricsFollowSavedOrderAndPreserveTheSelectedBackendBody(
        string order, bool backendTimed, bool providerTimed, bool expectBackend)
    {
        var calls = new List<string>();
        var native = """{"Metadata":{"Title":"Native fixture","IsSynced":BACKEND_TIMED,"Offset":-1250000,"Custom":"preserve"},"Lyrics":[{"Text":"Native line","Start":12340000,"Cues":[{"Text":"Native","Start":12340000}]}]}""".Replace("BACKEND_TIMED", backendTimed.ToString().ToLowerInvariant(), StringComparison.Ordinal);
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        gateway.Setup(item => item.GetProviderOrder(ProviderCapabilityKind.Lyrics)).Returns(order.Split(','));
        gateway.Setup(item => item.GetLyricsAsync(It.IsAny<ProtocolExecutionContext>(), "lrclib", It.IsAny<string>(),
                ProviderLyricsFormat.LineTimed, "Fixture Song", It.IsAny<IReadOnlyList<string>>(), "Fixture Album", 123, null))
            .Callback(() => calls.Add("lrclib"))
            .ReturnsAsync(new ProviderLyricsResult(ProviderLyricsAvailabilityState.Available, "lrclib",
                providerTimed ? ProviderLyricsFormat.LineTimed : ProviderLyricsFormat.PlainText,
                providerTimed ? "[00:01.234]Provider line" : "Provider line"));
        using var factory = new ProtocolFactory("Jellyfin", request =>
        {
            if (request.RequestUri!.AbsolutePath == "/Users/Me")
                return Json(200, """{"Id":"user-1","Name":"Fixture User"}""");
            if (request.RequestUri.AbsolutePath == "/Items")
                return ItemLookup("""{"Id":"native-song","Type":"Audio","Name":"Fixture Song","AlbumArtist":"Fixture Artist","Album":"Fixture Album","RunTimeTicks":1230000000}""");
            if (request.RequestUri.AbsolutePath == "/Audio/native-song/Lyrics")
            {
                calls.Add("backend");
                return Json(200, native);
            }
            throw new InvalidOperationException("Unexpected fixture backend request");
        }, services =>
        {
            services.RemoveAll<IProtocolProviderGateway>();
            services.AddSingleton(gateway.Object);
        }, new Dictionary<string, string?> { ["MULTI_PROVIDER_LYRICS_ORDER"] = order });
        using var client = factory.CreateClient();
        using var response = await client.GetAsync("/Audio/native-song/Lyrics?api_key=fixture-key");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        if (expectBackend)
            Assert.Equal(CanonicalJson(JsonDocument.Parse(native).RootElement), CanonicalJson(JsonDocument.Parse(body).RootElement));
        else Assert.Contains("Provider line", body, StringComparison.Ordinal);
        Assert.Equal(new[] { "backend", "lrclib" }, calls);
    }

    [Theory]
    [InlineData("different-song")]
    [InlineData(null)]
    public async Task NativeLyricsNeverUseMetadataForADifferentOrUnidentifiedItem(string? returnedId)
    {
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        gateway.Setup(item => item.GetProviderOrder(ProviderCapabilityKind.Lyrics)).Returns(["lrclib"]);
        gateway.Setup(item => item.GetLyricsAsync(It.IsAny<ProtocolExecutionContext>(), "lrclib", It.IsAny<string>(),
                It.IsAny<ProviderLyricsFormat?>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<string>(), It.IsAny<int?>(), null))
            .ReturnsAsync(new ProviderLyricsResult(ProviderLyricsAvailabilityState.Available, "lrclib",
                ProviderLyricsFormat.LineTimed, "[00:01.000]Unverified metadata was used"));
        using var factory = new ProtocolFactory("Jellyfin", request => request.RequestUri!.AbsolutePath switch
        {
            "/Users/Me" => Json(200, """{"Id":"user-1","Name":"Fixture User"}"""),
            "/Items" => ItemLookup(JsonSerializer.Serialize(new { Id = returnedId, Type = "Audio", Name = "Unverified fixture", AlbumArtist = "Artist" })),
            "/Audio/requested-song/Lyrics" => Json(404, "{}"),
            _ => throw new InvalidOperationException("Unexpected fixture request")
        }, services =>
        {
            services.RemoveAll<IProtocolProviderGateway>();
            services.AddSingleton(gateway.Object);
        });
        using var client = factory.CreateClient();
        using var response = await client.GetAsync("/Audio/requested-song/Lyrics?api_key=fixture-key");
        Assert.NotEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.DoesNotContain("Unverified", await response.Content.ReadAsStringAsync(), StringComparison.Ordinal);
        gateway.Verify(item => item.GetLyricsAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<ProviderLyricsFormat?>(), It.IsAny<string>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<string>(), It.IsAny<int?>(), null), Times.Never);
    }

    [Fact]
    public async Task JellyfinLyrics_PreservesLocalFirstFallbackAndNotFoundFixtures()
    {
        using var fixtures = ReadFixture("jellyfin-lyrics.json");
        foreach (var fixture in fixtures.RootElement.EnumerateArray())
        {
            var observedPaths = new List<string>();
            var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
            if (fixture.TryGetProperty("external", out var external) && external.GetBoolean())
            {
                gateway.Setup(service => service.GetSongAsync(
                        It.Is<ProtocolExecutionContext>(context => context.Protocol == ProtocolKind.Jellyfin &&
                            context.VerifiedBackendPrincipalId == "user-1"),
                        "deezer", "missing"))
                    .ReturnsAsync((Song?)null);
            }

            if (!(fixture.TryGetProperty("external", out var externalItem) && externalItem.GetBoolean()) &&
                (!fixture.TryGetProperty("itemBody", out var item) || item.GetProperty("Type").GetString() == "Audio"))
            {
                gateway.Setup(service => service.GetProviderOrder(ProviderCapabilityKind.Lyrics))
                    .Returns(Array.Empty<string>());
            }

            using var factory = new ProtocolFactory(
                "Jellyfin",
                request =>
                {
                    observedPaths.Add(request.RequestUri!.AbsolutePath);
                    if (request.RequestUri.AbsolutePath.Equals("/Users/Me", StringComparison.Ordinal))
                    {
                        return Json(StatusCodes.Status200OK, """{"Id":"user-1","Name":"Fixture User"}""");
                    }

                    if (request.RequestUri.AbsolutePath.StartsWith("/Audio/", StringComparison.Ordinal) &&
                        request.RequestUri.AbsolutePath.EndsWith("/Lyrics", StringComparison.Ordinal))
                    {
                        return Json(
                            fixture.GetProperty("upstreamLyricsStatus").GetInt32(),
                            fixture.GetProperty("upstreamLyricsBody").GetRawText());
                    }

                    if (request.RequestUri.AbsolutePath == "/Items" &&
                        fixture.TryGetProperty("itemBody", out var itemBody))
                    {
                        return ItemLookup(itemBody.GetRawText());
                    }

                    if (request.RequestUri.AbsolutePath == "/Items")
                    {
                        var id = QueryHelpers.ParseQuery(request.RequestUri.Query)["ids"].ToString();
                        return ItemLookup($$"""{"Id":"{{id}}","Type":"Audio"}""");
                    }

                    throw new InvalidOperationException($"Unexpected upstream request: {request.RequestUri}");
                },
                services =>
                {
                    services.RemoveAll<IProtocolProviderGateway>();
                    services.AddSingleton(gateway.Object);
                });
            using var client = factory.CreateClient();

            using var response = await client.GetAsync(fixture.GetProperty("requestPath").GetString());
            var body = await response.Content.ReadAsStringAsync();

            Assert.Equal(fixture.GetProperty("expectedStatus").GetInt32(), (int)response.StatusCode);
            if (fixture.TryGetProperty("expectedBodyKind", out var expectedBodyKind) &&
                expectedBodyKind.GetString() == "upstream")
            {
                Assert.Equal(
                    CanonicalJson(fixture.GetProperty("upstreamLyricsBody")),
                    CanonicalJson(JsonDocument.Parse(body).RootElement));
                Assert.Equal(
                    ["/Items", "/Users/Me", "/Items", "/Audio/local-song/Lyrics"],
                    observedPaths);
            }
            else
            {
                Assert.Equal(
                    CanonicalJson(fixture.GetProperty("expectedBody")),
                    CanonicalJson(JsonDocument.Parse(body).RootElement));
            }

            gateway.VerifyAll();
        }
    }

    [Fact]
    public async Task JellyfinFavorite_PreservesBackendResultAndRejectsRouteUserAuthorizationForOptionalWork()
    {
        using var fixture = ReadFixture("jellyfin-favorite-playback.json");
        var observedPaths = new List<string>();
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        // A heart on a service song first checks that the song exists.
        gateway.Setup(service => service.GetSongAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "42"))
            .ReturnsAsync(new Song { Id = "ext-deezer-song-42", ExternalProvider = "deezer", ExternalId = "42", Title = "Fixture song", Artist = "Fixture artist" });
        var interaction = new RecordingInteractionAdapter();
        var local = fixture.RootElement.GetProperty("favorite").GetProperty("local");
        var upstream = local.GetProperty("upstream");

        using var factory = new ProtocolFactory(
            "Jellyfin",
            request =>
            {
                observedPaths.Add(request.RequestUri!.PathAndQuery);
                if (request.RequestUri.AbsolutePath.StartsWith("/Users/", StringComparison.Ordinal))
                {
                    return Json(StatusCodes.Status200OK, """{"Id":"verified-user","Name":"Fixture User"}""");
                }

                if (IsItemLookup(request, "local-song"))
                {
                    return ItemLookup("""{"Id":"local-song","Type":"Audio"}""");
                }

                Assert.Equal(upstream.GetProperty("pathAndQuery").GetString(), request.RequestUri.PathAndQuery);
                return Json(upstream.GetProperty("status").GetInt32(), upstream.GetProperty("body").GetRawText());
            },
            services =>
            {
                services.RemoveAll<IProtocolProviderGateway>();
                services.AddSingleton(gateway.Object);
                services.RemoveAll<IJellyfinInteractionProtocolAdapter>();
                services.AddSingleton<IJellyfinInteractionProtocolAdapter>(interaction);
            });
        using var client = factory.CreateClient();

        using var localRequest = new HttpRequestMessage(
            HttpMethod.Post,
            local.GetProperty("request").GetProperty("path").GetString());
        using var localResponse = await client.SendAsync(localRequest);
        Assert.Equal(upstream.GetProperty("status").GetInt32(), (int)localResponse.StatusCode);
        Assert.Equal(
            CanonicalJson(upstream.GetProperty("body")),
            CanonicalJson(JsonDocument.Parse(await localResponse.Content.ReadAsStringAsync()).RootElement));

        var external = fixture.RootElement.GetProperty("favorite").GetProperty("external");
        using var externalRequest = new HttpRequestMessage(
            HttpMethod.Post,
            external.GetProperty("request").GetProperty("path").GetString());
        using var externalResponse = await client.SendAsync(externalRequest);
        var expected = external.GetProperty("expected");
        Assert.Equal(expected.GetProperty("status").GetInt32(), (int)externalResponse.StatusCode);
        Assert.Equal(expected.GetProperty("contentType").GetString(), externalResponse.Content.Headers.ContentType?.MediaType);
        Assert.Equal(
            CanonicalJson(expected.GetProperty("body")),
            CanonicalJson(JsonDocument.Parse(await externalResponse.Content.ReadAsStringAsync()).RootElement));
        Assert.NotNull(interaction.LastContext);
        Assert.Equal("verified-user", interaction.LastContext!.VerifiedBackendPrincipalId);
        Assert.Null(interaction.LastContext.Actor);
        gateway.Verify(service => service.GetSongAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "42"), Times.Once);
        gateway.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task JellyfinPlayback_PreservesCapabilitiesAndProgressCompatibilityFixtures()
    {
        using var fixture = ReadFixture("jellyfin-favorite-playback.json");
        foreach (var capability in fixture.RootElement.GetProperty("capabilities").EnumerateArray())
        {
            var observedPaths = new List<string>();
            using var factory = new ProtocolFactory("Jellyfin", request =>
            {
                observedPaths.Add(request.RequestUri!.AbsolutePath);
                return request.RequestUri.AbsolutePath.Equals("/Users/Me", StringComparison.Ordinal)
                    ? Json(StatusCodes.Status200OK, """{"Id":"verified-user"}""")
                    : Json(capability.GetProperty("upstreamStatus").GetInt32(), "{}");
            });
            using var client = factory.CreateClient();
            using var response = await client.PostAsync(
                "/Sessions/Capabilities?api_key=fixture-key",
                new StringContent("{}", Encoding.UTF8, "application/json"));

            Assert.Equal(capability.GetProperty("expectedStatus").GetInt32(), (int)response.StatusCode);
            Assert.Equal(["/Users/Me", "/Sessions/Capabilities"], observedPaths);
        }

        var progress = fixture.RootElement.GetProperty("progress");
        using var progressFactory = new ProtocolFactory("Jellyfin", request =>
            request.RequestUri!.AbsolutePath.Equals("/Users/Me", StringComparison.Ordinal)
                ? Json(StatusCodes.Status200OK, """{"Id":"verified-user"}""")
                : Json(progress.GetProperty("upstreamStatus").GetInt32(), "{}"));
        using var progressClient = progressFactory.CreateClient();
        using var progressResponse = await progressClient.PostAsync(
            "/Sessions/Playing/Progress?api_key=fixture-key",
            new StringContent(progress.GetProperty("requestBody").GetRawText(), Encoding.UTF8, "application/json"));
        Assert.Equal(progress.GetProperty("expectedStatus").GetInt32(), (int)progressResponse.StatusCode);
    }

    [Fact]
    public async Task JellyfinPlayback_SameDeviceCannotReadOrClearAnotherListenersCurrentItem()
    {
        using var factory = new ProtocolFactory("Jellyfin", request =>
        {
            if (request.RequestUri!.AbsolutePath == "/Users/Me")
            {
                var authorization = string.Join(" ", request.Headers.GetValues("Authorization"));
                return Json(200, authorization.Contains("listener-b", StringComparison.Ordinal)
                    ? """{"Id":"listener-b","Name":"B"}""" : """{"Id":"listener-a","Name":"A"}""");
            }
            return Json(204, "{}");
        });
        using var client = factory.CreateClient();
        var manager = factory.Services.GetRequiredService<allstarr.Services.Jellyfin.JellyfinSessionManager>();
        var backend = factory.Services.GetRequiredService<IdentityOptions>().BackendInstanceId;
        var a = new allstarr.Services.Jellyfin.JellyfinSessionKey(backend, "listener-a", "same-device");
        var b = new allstarr.Services.Jellyfin.JellyfinSessionKey(backend, "listener-b", "same-device");
        foreach (var owner in new[] { a, b })
        {
            await manager.RegisterProxiedWebSocketAsync(owner);
            using var request = new HttpRequestMessage(HttpMethod.Post, "/Sessions/Playing")
            {
                Content = new StringContent(JsonSerializer.Serialize(new { ItemId = owner.BackendPrincipalId + "-track", PositionTicks = 0 }),
                    Encoding.UTF8, "application/json")
            };
            request.Headers.TryAddWithoutValidation("Authorization",
                $"MediaBrowser Client=\"Fixture\", Device=\"Fixture\", DeviceId=\"same-device\", Version=\"1\", Token=\"{owner.BackendPrincipalId}\"");
            using var response = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        }
        Assert.Equal("listener-a-track", manager.GetLastPlayingItemId(a));
        Assert.Equal("listener-b-track", manager.GetLastPlayingItemId(b));
        using var stop = new HttpRequestMessage(HttpMethod.Post, "/Sessions/Playing/Stopped")
        {
            Content = new StringContent("{}", Encoding.UTF8, "application/json")
        };
        stop.Headers.TryAddWithoutValidation("Authorization",
            "MediaBrowser Client=\"Fixture\", Device=\"Fixture\", DeviceId=\"same-device\", Version=\"1\", Token=\"listener-b\"");
        using var stopped = await client.SendAsync(stop);
        Assert.Equal(HttpStatusCode.NoContent, stopped.StatusCode);
        Assert.Null(manager.GetLastPlayingItemId(b));
        Assert.Equal("listener-a-track", manager.GetLastPlayingItemId(a));
    }

    [Fact]
    public async Task JellyfinInstantMix_PreservesPinnedRouteClassesAcrossSupportedVersions()
    {
        using var fixtures = ReadFixture("jellyfin-instant-mix-paths.json");
        foreach (var fixture in fixtures.RootElement.EnumerateArray())
        {
            var observedPaths = new List<string>();
            using var factory = new ProtocolFactory("Jellyfin", request =>
            {
                observedPaths.Add(request.RequestUri!.PathAndQuery);
                if (IsItemLookup(request, "item-1"))
                {
                    return ItemLookup("""{"Id":"item-1","Type":"Audio"}""");
                }
                return request.RequestUri.AbsolutePath.Equals("/Users/Me", StringComparison.Ordinal)
                    ? Json(StatusCodes.Status200OK, """{"Id":"verified-user"}""")
                    : Json(fixture.GetProperty("status").GetInt32(), fixture.GetProperty("body").GetRawText());
            });
            using var client = factory.CreateClient();
            var path = fixture.GetProperty("path").GetString()!;
            var query = fixture.TryGetProperty("query", out var fixtureQuery)
                ? fixtureQuery.GetString() + "&"
                : string.Empty;
            var requestPath = $"{path}?{query}api_key=fixture-key&Limit=2";

            using var response = await client.GetAsync(requestPath);
            var body = await response.Content.ReadAsStringAsync();

            Assert.Equal(fixture.GetProperty("status").GetInt32(), (int)response.StatusCode);
            Assert.Equal(
                CanonicalJson(fixture.GetProperty("body")),
                CanonicalJson(JsonDocument.Parse(body).RootElement));
            var expectedPaths = path.Equals("/Items/item-1/InstantMix", StringComparison.Ordinal)
                ? new[] { "/Items?ids=item-1&limit=1", "/Users/Me?ApiKey=fixture-key", ModernJellyfinPath(requestPath) }
                : new[] { "/Users/Me?ApiKey=fixture-key", ModernJellyfinPath(requestPath) };
            Assert.Equal(expectedPaths, observedPaths);
        }

        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        using var unresolvedFactory = new ProtocolFactory(
            "Jellyfin",
            request => request.RequestUri!.AbsolutePath.StartsWith("/Users/", StringComparison.Ordinal)
                ? Json(StatusCodes.Status200OK, """{"Id":"verified-user"}""")
                : throw new InvalidOperationException($"Unexpected upstream request: {request.RequestUri}"),
            services =>
            {
                services.RemoveAll<IProtocolProviderGateway>();
                services.AddSingleton(gateway.Object);
            });
        using var unresolvedClient = unresolvedFactory.CreateClient();
        using var unresolvedResponse = await unresolvedClient.GetAsync(
            "/Songs/ext-deezer-song-42/InstantMix?api_key=fixture-key&userId=spoofed-route-user");
        Assert.Equal(HttpStatusCode.OK, unresolvedResponse.StatusCode);
        Assert.Equal(
            "{\"Items\":[],\"TotalRecordCount\":0,\"StartIndex\":0}",
            await unresolvedResponse.Content.ReadAsStringAsync());
        gateway.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task JellyfinExternalSimilarAndInstantMix_StayOnTheTypedProvider()
    {
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        // Similar keeps its catalog fallback; radio returns the playable seed without catalog filler.
        gateway.Setup(service => service.GetSimilarSongsAsync(
                It.IsAny<ProtocolExecutionContext>(), "deezer", "42", 2))
            .ReturnsAsync([]);
        gateway.Setup(service => service.GetSongAsync(
                It.IsAny<ProtocolExecutionContext>(), "deezer", "42"))
            .ReturnsAsync(new Song
            {
                Id = "ext-deezer-song-42",
                ExternalProvider = "deezer",
                ExternalId = "42",
                Title = "Seed",
                Artist = "Fixture Artist"
            });
        gateway.Setup(service => service.CanPlaySongAsync(
                It.IsAny<ProtocolExecutionContext>(), It.IsAny<Song>()))
            .ReturnsAsync(true);
        gateway.Setup(service => service.SearchAsync(
                It.IsAny<ProtocolExecutionContext>(), "Fixture Artist", 2, 0, 0, "deezer"))
            .ReturnsAsync(new SearchResult
            {
                Songs =
                [
                    new Song
                    {
                        Id = "ext-deezer-song-42",
                        ExternalProvider = "deezer",
                        ExternalId = "42",
                        Title = "Seed",
                        Artist = "Fixture Artist"
                    },
                    new Song
                    {
                        Id = "ext-deezer-song-43",
                        ExternalProvider = "deezer",
                        ExternalId = "43",
                        Title = "Related",
                        Artist = "Fixture Artist"
                    }
                ]
            });
        var interaction = new Mock<IJellyfinInteractionProtocolAdapter>(MockBehavior.Strict);
        var shaper = new JellyfinInteractionProtocolAdapter();
        interaction.Setup(adapter => adapter.CanRunOptionalUserWork(
                It.IsAny<ProtocolExecutionContext?>()))
            .Returns(true);
        interaction.Setup(adapter => adapter.ShapeInstantMix(
                It.IsAny<IReadOnlyList<Dictionary<string, object?>>>()))
            .Returns((IReadOnlyList<Dictionary<string, object?>> items) =>
                shaper.ShapeInstantMix(items));
        using var factory = new ProtocolFactory(
            "Jellyfin",
            request => request.RequestUri!.AbsolutePath == "/Users/Me"
                ? Json(StatusCodes.Status200OK, """{"Id":"user-1"}""")
                : throw new InvalidOperationException($"Unexpected upstream request: {request.RequestUri}"),
            services =>
            {
                services.RemoveAll<IProtocolProviderGateway>();
                services.AddSingleton(gateway.Object);
                services.RemoveAll<IJellyfinInteractionProtocolAdapter>();
                services.AddSingleton(interaction.Object);
            });
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(
            "/Items/ext-deezer-song-42/Similar?Limit=2&api_key=fixture-key");
        using var mixResponse = await client.GetAsync(
            "/Items/ext-deezer-song-42/InstantMix?Limit=2&api_key=fixture-key");
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        using var mixBody = JsonDocument.Parse(await mixResponse.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(HttpStatusCode.OK, mixResponse.StatusCode);
        Assert.Equal(0, body.RootElement.GetProperty("StartIndex").GetInt32());
        Assert.Equal(1, body.RootElement.GetProperty("TotalRecordCount").GetInt32());
        Assert.Equal(
            "ext-deezer-song-43",
            body.RootElement.GetProperty("Items")[0].GetProperty("Id").GetString());
        Assert.Equal(1, mixBody.RootElement.GetProperty("TotalRecordCount").GetInt32());
        Assert.Equal(
            "ext-deezer-song-42",
            mixBody.RootElement.GetProperty("Items")[0].GetProperty("Id").GetString());
        gateway.Verify(service => service.SearchAsync(
            It.IsAny<ProtocolExecutionContext>(), "Fixture Artist", 2, 0, 0, "deezer"),
            Times.Once);
        gateway.VerifyAll();
        interaction.VerifyAll();
    }

    [Fact]
    public async Task JellyfinExternalInstantMix_ProviderFailureKeepsTheStandardEnvelope()
    {
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        gateway.Setup(service => service.GetSongAsync(
                It.IsAny<ProtocolExecutionContext>(), "deezer", "42"))
            .ThrowsAsync(new HttpRequestException("provider unavailable"));
        var interaction = new Mock<IJellyfinInteractionProtocolAdapter>(MockBehavior.Strict);
        interaction.Setup(adapter => adapter.CanRunOptionalUserWork(
                It.IsAny<ProtocolExecutionContext?>()))
            .Returns(true);
        interaction.Setup(adapter => adapter.ShapeInstantMix(
                It.Is<IReadOnlyList<Dictionary<string, object?>>>(items => items.Count == 0)))
            .Returns(new JellyfinInteractionProtocolAdapter().ShapeInstantMix([]));
        using var factory = new ProtocolFactory(
            "Jellyfin",
            request => request.RequestUri!.AbsolutePath == "/Users/Me"
                ? Json(StatusCodes.Status200OK, """{"Id":"user-1"}""")
                : throw new InvalidOperationException($"Unexpected upstream request: {request.RequestUri}"),
            services =>
            {
                services.RemoveAll<IProtocolProviderGateway>();
                services.AddSingleton(gateway.Object);
                services.RemoveAll<IJellyfinInteractionProtocolAdapter>();
                services.AddSingleton(interaction.Object);
            });
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(
            "/Items/ext-deezer-song-42/InstantMix?Limit=2&api_key=fixture-key");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(
            "{\"Items\":[],\"TotalRecordCount\":0,\"StartIndex\":0}",
            await response.Content.ReadAsStringAsync());
        gateway.VerifyAll();
        interaction.VerifyAll();
    }

    [Theory]
    [InlineData("/Albums/ext-deezer-album-42/InstantMix?Limit=2&api_key=fixture-key", "album")]
    [InlineData("/Artists/ext-deezer-artist-42/InstantMix?Limit=2&api_key=fixture-key", "artist")]
    [InlineData("/Artists/InstantMix?id=ext-deezer-artist-42&Limit=2&api_key=fixture-key", "artist")]
    public async Task JellyfinExternalInstantMix_UsesTheTypedProviderResource(
        string path,
        string resourceType)
    {
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        var songs = new List<Song>
        {
            new() { Id = "mix-1", ExternalProvider = "deezer", ExternalId = "mix-1", Title = "First", Artist = "Fixture Artist" },
            new() { Id = "mix-2", ExternalProvider = "deezer", ExternalId = "mix-2", Title = "Second", Artist = "Fixture Artist" }
        };
        if (resourceType == "album")
        {
            gateway.Setup(service => service.GetAlbumAsync(
                    It.Is<ProtocolExecutionContext>(context => context.Protocol == ProtocolKind.Jellyfin &&
                        context.VerifiedBackendPrincipalId == "user-1"),
                    "deezer", "42"))
                .ReturnsAsync(new Album
                {
                    Id = "ext-deezer-album-42",
                    ExternalProvider = "deezer",
                    ExternalId = "42",
                    Title = "Fixture Album",
                    Artist = "Fixture Artist",
                    Songs = songs
                });
        }
        else
        {
            gateway.Setup(service => service.GetArtistAsync(
                    It.Is<ProtocolExecutionContext>(context => context.Protocol == ProtocolKind.Jellyfin &&
                        context.VerifiedBackendPrincipalId == "user-1"),
                    "deezer", "42"))
                .ReturnsAsync(new Artist
                {
                    Id = "ext-deezer-artist-42",
                    ExternalProvider = "deezer",
                    ExternalId = "42",
                    Name = "Fixture Artist"
                });
            gateway.Setup(service => service.GetArtistTracksAsync(
                    It.Is<ProtocolExecutionContext>(context => context.Protocol == ProtocolKind.Jellyfin &&
                        context.VerifiedBackendPrincipalId == "user-1"),
                    "deezer", "42"))
                .ReturnsAsync([songs[0]]);
            gateway.Setup(service => service.GetSimilarArtistsAsync(
                    It.Is<ProtocolExecutionContext>(context => context.Protocol == ProtocolKind.Jellyfin &&
                        context.VerifiedBackendPrincipalId == "user-1"),
                    "deezer", "42", 5))
                .ReturnsAsync([new Artist
                {
                    Id = "ext-deezer-artist-43", ExternalProvider = "deezer", ExternalId = "43", Name = "Related Artist"
                }]);
            gateway.Setup(service => service.GetArtistTracksAsync(
                    It.IsAny<ProtocolExecutionContext>(), "deezer", "43"))
                .ReturnsAsync([songs[1]]);
            gateway.Setup(service => service.CanPlaySongAsync(
                    It.IsAny<ProtocolExecutionContext>(), It.IsAny<Song>()))
                .ReturnsAsync(true);
        }

        var interaction = new Mock<IJellyfinInteractionProtocolAdapter>(MockBehavior.Strict);
        var shaper = new JellyfinInteractionProtocolAdapter();
        interaction.Setup(adapter => adapter.CanRunOptionalUserWork(
                It.IsAny<ProtocolExecutionContext?>()))
            .Returns(true);
        interaction.Setup(adapter => adapter.ShapeInstantMix(
                It.IsAny<IReadOnlyList<Dictionary<string, object?>>>()))
            .Returns((IReadOnlyList<Dictionary<string, object?>> items) =>
                shaper.ShapeInstantMix(items));
        using var factory = new ProtocolFactory(
            "Jellyfin",
            request => request.RequestUri!.AbsolutePath == "/Users/Me"
                ? Json(StatusCodes.Status200OK, """{"Id":"user-1"}""")
                : throw new InvalidOperationException($"Unexpected upstream request: {request.RequestUri}"),
            services =>
            {
                services.RemoveAll<IProtocolProviderGateway>();
                services.AddSingleton(gateway.Object);
                services.RemoveAll<IJellyfinInteractionProtocolAdapter>();
                services.AddSingleton(interaction.Object);
            });
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(path);
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(0, body.RootElement.GetProperty("StartIndex").GetInt32());
        Assert.Equal(2, body.RootElement.GetProperty("Items").GetArrayLength());
        Assert.Equal(
            ["mix-1", "mix-2"],
            body.RootElement.GetProperty("Items").EnumerateArray()
                .Select(item => item.GetProperty("Id").GetString()!).Order().ToArray());
        gateway.VerifyAll();
        interaction.VerifyAll();
    }

    [Fact]
    public async Task JellyfinLocalInstantMix_UsesSelectedAudioMuseAndPreservesNativeItemOrder()
    {
        var audioMuse = new Mock<IAudioMuseRecommendationClient>(MockBehavior.Strict);
        audioMuse.SetupGet(client => client.IsAvailable).Returns(true);
        audioMuse.Setup(client => client.FindSimilarAsync(
                It.Is<IntelligenceScope>(scope => scope.Protocol == "jellyfin" && scope.BackendInstanceId == "primary" && scope.OwnerUserId == Guid.Parse("018f1f6e-8e9c-77f5-9a79-3d8a494d60cd")),
                It.Is<IReadOnlyList<string>>(ids => ids.SequenceEqual(new[] { "seed" })),
                2,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                SonicTrack("mix-2", .9, "Second"),
                SonicTrack("mix-1", .8, "First")
            ]);
        using var factory = new ProtocolFactory(
            "Jellyfin",
            request =>
            {
                if (request.RequestUri!.AbsolutePath == "/Users/Me")
                    return Json(StatusCodes.Status200OK, """{"Id":"user-1","Name":"Fixture User"}""");
                if (request.RequestUri.AbsolutePath == "/Items" &&
                    QueryHelpers.ParseQuery(request.RequestUri.Query)["Ids"] == "mix-2,mix-1")
                    return Json(StatusCodes.Status200OK,
                        """{"Items":[{"Id":"mix-1","Name":"First","RunTimeTicks":100},{"Id":"mix-2","Name":"Second","RunTimeTicks":200}]}""");
                throw new InvalidOperationException($"Unexpected upstream request: {request.RequestUri}");
            },
            SonicServices(audioMuse.Object));
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(
            "/Songs/seed/InstantMix?Limit=2&api_key=fixture-key");
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var items = body.RootElement.GetProperty("Items");
        Assert.Equal(["mix-2", "mix-1"], items.EnumerateArray()
            .Select(item => item.GetProperty("Id").GetString()!).ToArray());
        Assert.Equal(200, items[0].GetProperty("RunTimeTicks").GetInt64());
        audioMuse.VerifyAll();
    }

    [Fact]
    public async Task JellyfinLocalInstantMix_StaysNativeWhenAudioMuseIsNotSelected()
    {
        var audioMuse = new Mock<IAudioMuseRecommendationClient>(MockBehavior.Strict);
        audioMuse.SetupGet(client => client.IsAvailable).Returns(true);
        using var factory = new ProtocolFactory(
            "Jellyfin",
            request => request.RequestUri!.AbsolutePath switch
            {
                "/Users/Me" => Json(StatusCodes.Status200OK, """{"Id":"user-1","Name":"Fixture User"}"""),
                "/Songs/seed/InstantMix" => Json(StatusCodes.Status200OK,
                    """{"Items":[{"Id":"native-1","Name":"Native mix"}],"TotalRecordCount":1}"""),
                _ => throw new InvalidOperationException($"Unexpected upstream request: {request.RequestUri}")
            },
            SonicServices(audioMuse.Object, selected: false));
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(
            "/Songs/seed/InstantMix?Limit=2&api_key=fixture-key");
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("native-1", body.RootElement.GetProperty("Items")[0].GetProperty("Id").GetString());
        audioMuse.Verify(client => client.FindSimilarAsync(
            It.IsAny<IntelligenceScope>(),
            It.IsAny<IReadOnlyList<string>>(),
            It.IsAny<int>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task OpenSubsonicSonicSimilarTracks_PreserveNativeJsonAndScope()
    {
        var audioMuse = new Mock<IAudioMuseRecommendationClient>(MockBehavior.Strict);
        audioMuse.SetupGet(client => client.IsAvailable).Returns(true);
        audioMuse.Setup(client => client.FindSimilarAsync(
                It.Is<IntelligenceScope>(scope => scope.Protocol == "subsonic" && scope.BackendInstanceId == "primary" && scope.OwnerUserId == Guid.Parse("018f1f6e-8e9c-77f5-9a79-3d8a494d60cd")),
                It.Is<IReadOnlyList<string>>(ids => ids.SequenceEqual(new[] { "seed" })),
                2,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([
                SonicTrack("song-2", .9, "Second"),
                SonicTrack("song-1", .8, "First")
            ]);
        using var factory = new ProtocolFactory(
            "Subsonic",
            request => SubsonicSonicBackend(request),
            SonicServices(audioMuse.Object));
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(
            "/rest/getSonicSimilarTracks.view?u=fixture&p=fixture-password&v=1.16.1&c=fixture&f=json&id=seed&count=2");
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var matches = body.RootElement.GetProperty("subsonic-response").GetProperty("sonicMatch");
        Assert.Equal(["song-2", "song-1"], matches.EnumerateArray()
            .Select(item => item.GetProperty("entry").GetProperty("id").GetString()!).ToArray());
        Assert.Equal(202, matches[0].GetProperty("entry").GetProperty("duration").GetInt32());
        Assert.Equal(.9, matches[0].GetProperty("similarity").GetDouble(), 5);
        audioMuse.VerifyAll();
    }

    [Fact]
    public async Task OpenSubsonicSonicPath_PreservesNativeXmlEndpointOrder()
    {
        var audioMuse = new Mock<IAudioMuseRecommendationClient>(MockBehavior.Strict);
        audioMuse.SetupGet(client => client.IsAvailable).Returns(true);
        audioMuse.Setup(client => client.FindPathAsync(
                It.Is<IntelligenceScope>(scope => scope.Protocol == "subsonic" && scope.BackendInstanceId == "primary" && scope.OwnerUserId == Guid.Parse("018f1f6e-8e9c-77f5-9a79-3d8a494d60cd")),
                "start", "end", 3, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AudioMusePathResult([
                SonicTrack("start", .7, "Start"),
                SonicTrack("bridge", .6, "Bridge"),
                SonicTrack("end", .5, "End")
            ], 1.2));
        using var factory = new ProtocolFactory(
            "Subsonic",
            request => SubsonicSonicBackend(request),
            SonicServices(audioMuse.Object));
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(
            "/rest/findSonicPath.view?u=fixture&p=fixture-password&v=1.16.1&c=fixture&startSongId=start&endSongId=end&count=3");
        var document = XDocument.Parse(await response.Content.ReadAsStringAsync());
        XNamespace ns = "http://subsonic.org/restapi";
        var matches = document.Root!.Elements(ns + "sonicMatch").ToArray();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(["start", "bridge", "end"], matches
            .Select(item => item.Element(ns + "entry")!.Attribute("id")!.Value).ToArray());
        Assert.Equal("1", matches[0].Attribute("similarity")!.Value);
        Assert.All(matches, item => Assert.NotNull(item.Element(ns + "entry")!.Attribute("duration")));
        audioMuse.VerifyAll();
    }

    [Fact]
    public async Task OpenSubsonicSonicPath_RejectsAnInaccessibleNativeEndpoint()
    {
        var audioMuse = new Mock<IAudioMuseRecommendationClient>(MockBehavior.Strict);
        audioMuse.SetupGet(client => client.IsAvailable).Returns(true);
        audioMuse.Setup(client => client.FindPathAsync(
                It.IsAny<IntelligenceScope>(), "start", "end", 3, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AudioMusePathResult(
                [SonicTrack("start", 1, "Start"), SonicTrack("end", .5, "End")], 1.2));
        using var factory = new ProtocolFactory(
            "Subsonic",
            request => request.RequestUri!.AbsolutePath == "/rest/getSong.view" &&
                       QueryHelpers.ParseQuery(request.RequestUri.Query)["id"] == "end"
                ? Json(StatusCodes.Status200OK,
                    """{"subsonic-response":{"status":"failed","version":"1.16.1","error":{"code":70,"message":"Unavailable"}}}""")
                : SubsonicSonicBackend(request),
            SonicServices(audioMuse.Object));
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(
            "/rest/findSonicPath.view?u=fixture&p=fixture-password&v=1.16.1&c=fixture&f=json&startSongId=start&endSongId=end&count=3");
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(70, body.RootElement.GetProperty("subsonic-response")
            .GetProperty("error").GetProperty("code").GetInt32());
        audioMuse.Verify(client => client.FindPathAsync(
            It.IsAny<IntelligenceScope>(),
            It.IsAny<string>(),
            It.IsAny<string>(),
            It.IsAny<int>(),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task OpenSubsonicExtensionDiscovery_IsPublicAndMergesSonicCapability()
    {
        var audioMuse = new Mock<IAudioMuseRecommendationClient>(MockBehavior.Strict);
        audioMuse.SetupGet(client => client.IsAvailable).Returns(true);
        using var factory = new ProtocolFactory(
            "Subsonic",
            request => request.RequestUri!.AbsolutePath == "/rest/getOpenSubsonicExtensions.view"
                ? Json(StatusCodes.Status200OK,
                    """{"subsonic-response":{"status":"ok","version":"1.16.1","openSubsonicExtensions":[{"name":"songLyrics","versions":[1]}]}}""")
                : throw new InvalidOperationException($"Unexpected upstream request: {request.RequestUri}"),
            SonicServices(audioMuse.Object));
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/rest/getOpenSubsonicExtensions.view?f=json");
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(["songLyrics", "transcodeOffset", "sonicSimilarity", "indexBasedQueue"], body.RootElement
            .GetProperty("subsonic-response").GetProperty("openSubsonicExtensions")
            .EnumerateArray().Select(item => item.GetProperty("name").GetString()!).ToArray());
        audioMuse.VerifyAll();
    }

    [Fact]
    public async Task OpenSubsonicExtensionDiscovery_AdvertisesSonicWhenBackendDiscoveryIsDown()
    {
        var audioMuse = new Mock<IAudioMuseRecommendationClient>(MockBehavior.Strict);
        audioMuse.SetupGet(client => client.IsAvailable).Returns(true);
        using var factory = new ProtocolFactory(
            "Subsonic",
            _ => throw new HttpRequestException("Backend discovery unavailable"),
            SonicServices(audioMuse.Object));
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/rest/getOpenSubsonicExtensions.view?f=json");
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Contains(body.RootElement.GetProperty("subsonic-response").GetProperty("openSubsonicExtensions")
            .EnumerateArray(), extension => extension.GetProperty("name").GetString() == "sonicSimilarity");
        audioMuse.VerifyAll();
    }

    [Theory]
    [InlineData("/Artists/InstantMix?id=ext-deezer-album-42&api_key=fixture-key")]
    [InlineData("/MusicGenres/InstantMix?id=ext-deezer-song-42&api_key=fixture-key")]
    [InlineData("/Artists/InstantMix?id=allstarr-vpl-0198a537719c7ea89e5a17e1f2f963f0&api_key=fixture-key")]
    [InlineData("/MusicGenres/InstantMix?id=allstarr-vpl-0198a537719c7ea89e5a17e1f2f963f0&api_key=fixture-key")]
    public async Task JellyfinQueryInstantMix_RejectsMismatchedSynthesizedResourceTypes(string path)
    {
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        using var factory = new ProtocolFactory(
            "Jellyfin",
            request => request.RequestUri!.AbsolutePath == "/Users/Me"
                ? Json(StatusCodes.Status200OK, """{"Id":"user-1"}""")
                : throw new InvalidOperationException($"Unexpected upstream request: {request.RequestUri}"),
            services =>
            {
                services.RemoveAll<IProtocolProviderGateway>();
                services.AddSingleton(gateway.Object);
            });
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(path);
        var responseBody = await response.Content.ReadAsStringAsync();

        Assert.True(
            response.StatusCode == HttpStatusCode.Forbidden,
            $"Expected 403, got {(int)response.StatusCode}: {responseBody}");
        gateway.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task JellyfinExternalPlaylist_PreservesSourceOrderAndAlbumParentIdentity()
    {
        using var fixture = ReadFixture("jellyfin-playlist-order.json");
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        var tracks = fixture.RootElement.GetProperty("sourceTrackIds")
            .EnumerateArray()
            .Select((id, index) => new allstarr.Models.Domain.Song
            {
                Id = $"ext-deezer-{id.GetString()}",
                ExternalProvider = "deezer",
                ExternalId = id.GetString(),
                Title = $"Fixture {index}",
                Artist = "Fixture Artist",
                Album = "Fixture Album",
                AlbumId = fixture.RootElement.GetProperty("expectedParentId").GetString()
            })
            .ToList();
        gateway.Setup(service => service.GetPlaylistTracksAsync(
                It.IsAny<ProtocolExecutionContext>(),
                fixture.RootElement.GetProperty("provider").GetString()!,
                fixture.RootElement.GetProperty("externalPlaylistId").GetString()!))
            .ReturnsAsync(tracks);
        using var factory = new ProtocolFactory(
            "Jellyfin",
            request => request.RequestUri!.AbsolutePath == "/Users/Me"
                ? Json(StatusCodes.Status200OK, """{"Id":"verified-user"}""")
                : throw new InvalidOperationException($"Unexpected upstream request: {request.RequestUri}"),
            services =>
            {
                services.RemoveAll<IProtocolProviderGateway>();
                services.AddSingleton(gateway.Object);
            });
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(
            fixture.RootElement.GetProperty("requestPath").GetString() + "&Fields=ParentId");
        var rawBody = await response.Content.ReadAsStringAsync();
        Assert.True(
            response.StatusCode == HttpStatusCode.OK,
            $"Playlist fixture returned {(int)response.StatusCode}: {rawBody}");
        using var body = JsonDocument.Parse(rawBody);
        var items = body.RootElement.GetProperty("Items").EnumerateArray().ToList();

        Assert.Equal(
            fixture.RootElement.GetProperty("expectedItemIds").EnumerateArray().Select(id => id.GetString()),
            items.Select(item => item.GetProperty("Id").GetString()));
        Assert.All(items, item => Assert.Equal(
            fixture.RootElement.GetProperty("expectedParentId").GetString(),
            item.GetProperty("ParentId").GetString()));
        Assert.Equal(items.Count, body.RootElement.GetProperty("TotalRecordCount").GetInt32());

        using var definitionResponse = await client.GetAsync(
            "/Playlists/ext-deezer-playlist-list-7?api_key=fixture-key");
        using var definition = JsonDocument.Parse(await definitionResponse.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.OK, definitionResponse.StatusCode);
        Assert.Empty(definition.RootElement.GetProperty("Shares").EnumerateArray());
        Assert.Equal(
            fixture.RootElement.GetProperty("expectedItemIds").EnumerateArray().Select(id => id.GetString()),
            definition.RootElement.GetProperty("ItemIds").EnumerateArray().Select(id => id.GetString()));
        gateway.VerifyAll();
    }

    [Fact]
    public async Task JellyfinExternalArtist_NasAmazonLabelRoutesToProviderAlbumsAndTracks()
    {
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        gateway.Setup(service => service.GetArtistAlbumsAsync(
                It.IsAny<ProtocolExecutionContext>(), "spotiflac-amazon", "artist-1"))
            .ReturnsAsync([
                new Album
                {
                    Id = "ext-spotiflac-amazon-album-album-1",
                    ExternalProvider = "spotiflac-amazon",
                    ExternalId = "album-1",
                    Title = "Illmatic",
                    Artist = "NAS",
                    ArtistId = "ext-spotiflac-amazon-artist-artist-1",
                    IsLocal = false
                }
            ]);
        gateway.Setup(service => service.GetArtistTracksAsync(
                It.IsAny<ProtocolExecutionContext>(), "spotiflac-amazon", "artist-1"))
            .ReturnsAsync([
                new Song
                {
                    Id = "ext-spotiflac-amazon-song-track-1",
                    ExternalProvider = "spotiflac-amazon",
                    ExternalId = "track-1",
                    Title = "N.Y. State of Mind",
                    Artist = "NAS",
                    Artists = ["NAS"],
                    ArtistId = "ext-spotiflac-amazon-artist-artist-1",
                    ArtistIds = ["ext-spotiflac-amazon-artist-artist-1"],
                    Album = "Illmatic",
                    AlbumId = "ext-spotiflac-amazon-album-album-1",
                    Duration = 210,
                    IsLocal = false
                },
                new Song
                {
                    Id = "ext-spotiflac-amazon-song-guest-track",
                    ExternalProvider = "spotiflac-amazon",
                    ExternalId = "guest-track",
                    Title = "Guest Track",
                    Artist = "NAS",
                    Artists = ["NAS"],
                    ArtistId = "ext-spotiflac-amazon-artist-artist-1",
                    ArtistIds = ["ext-spotiflac-amazon-artist-artist-1"],
                    Album = "Guest Appearance",
                    AlbumId = "ext-spotiflac-amazon-album-appearance",
                    IsLocal = false
                }
            ]);
        gateway.Setup(service => service.GetArtistAsync(
                It.IsAny<ProtocolExecutionContext>(), "spotiflac-amazon", "artist-1"))
            .ReturnsAsync(new Artist
            {
                Id = "ext-spotiflac-amazon-artist-artist-1",
                ExternalProvider = "spotiflac-amazon",
                ExternalId = "artist-1",
                Name = "NAS",
                IsLocal = false
            });
        gateway.Setup(service => service.GetAlbumAsync(
                It.IsAny<ProtocolExecutionContext>(), "spotiflac-amazon", "appearance"))
            .ReturnsAsync(new Album
            {
                Id = "ext-spotiflac-amazon-album-appearance",
                ExternalProvider = "spotiflac-amazon",
                ExternalId = "appearance",
                Title = "Guest Appearance",
                Artist = "Other Album Artist",
                ArtistId = "ext-spotiflac-amazon-artist-other",
                IsLocal = false
            });
        using var factory = new ProtocolFactory(
            "Jellyfin",
            request => request.RequestUri!.AbsolutePath == "/Users/Me"
                ? Json(StatusCodes.Status200OK, """{"Id":"verified-user"}""")
                : throw new InvalidOperationException($"Unexpected upstream request: {request.RequestUri}"),
            services =>
            {
                services.RemoveAll<IProtocolProviderGateway>();
                services.AddSingleton(gateway.Object);
            });
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(
            "/Items?ParentId=ext-spotiflac-amazon-artist-artist-1&IncludeItemTypes=MusicAlbum,Audio&Limit=10&api_key=fixture-key");
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var items = body.RootElement.GetProperty("Items").EnumerateArray().ToArray();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(3, body.RootElement.GetProperty("TotalRecordCount").GetInt32());
        var album = Assert.Single(items, item => item.GetProperty("Type").GetString() == "MusicAlbum");
        Assert.Equal("NAS [A]", album.GetProperty("AlbumArtist").GetString());
        var track = Assert.Single(items, item =>
            item.GetProperty("Id").GetString() == "ext-spotiflac-amazon-song-track-1");
        Assert.Equal(210 * TimeSpan.TicksPerSecond, track.GetProperty("RunTimeTicks").GetInt64());
        Assert.Equal("NAS [A]", track.GetProperty("Artists")[0].GetString());
        Assert.Equal("ext-spotiflac-amazon-artist-artist-1", track.GetProperty("ArtistItems")[0].GetProperty("Id").GetString());
        using var albumsResponse = await client.GetAsync(
            "/Items?AlbumArtistIds=ext-spotiflac-amazon-artist-artist-1&IncludeItemTypes=MusicAlbum&Fields=AlbumArtist,ArtistItems&api_key=fixture-key");
        using var albumsBody = JsonDocument.Parse(await albumsResponse.Content.ReadAsStringAsync());
        var primaryAlbum = Assert.Single(albumsBody.RootElement.GetProperty("Items").EnumerateArray());

        using var appearancesResponse = await client.GetAsync(
            "/Items?ContributingArtistIds=ext-spotiflac-amazon-artist-artist-1&IncludeItemTypes=MusicAlbum&Fields=AlbumArtist,ArtistItems&api_key=fixture-key");
        using var appearancesBody = JsonDocument.Parse(await appearancesResponse.Content.ReadAsStringAsync());
        var appearance = Assert.Single(appearancesBody.RootElement.GetProperty("Items").EnumerateArray());

        Assert.Equal(HttpStatusCode.OK, albumsResponse.StatusCode);
        Assert.Equal("ext-spotiflac-amazon-album-album-1", primaryAlbum.GetProperty("Id").GetString());
        Assert.Equal(HttpStatusCode.OK, appearancesResponse.StatusCode);
        Assert.Equal("ext-spotiflac-amazon-album-appearance", appearance.GetProperty("Id").GetString());
        Assert.Equal("Other Album Artist [A]", appearance.GetProperty("AlbumArtist").GetString());
        gateway.VerifyAll();
    }

    [Fact]
    public async Task SubsonicEmptySearch_PreservesCurrentFormAndResponseFixture()
    {
        using var fixture = ReadFixture("subsonic-empty-search.json");
        var currentRelay = fixture.RootElement.GetProperty("currentRelay");
        var expected = fixture.RootElement.GetProperty("expected");
        var observedMethod = string.Empty;
        using var factory = new ProtocolFactory("Subsonic", request =>
        {
            observedMethod = request.Method.Method;
            return Json(StatusCodes.Status200OK, currentRelay.GetProperty("body").GetRawText());
        });
        using var client = factory.CreateClient();
        var requestFixture = fixture.RootElement.GetProperty("request");
        var uri = $"{requestFixture.GetProperty("path").GetString()}?{requestFixture.GetProperty("query").GetString()}";
        using var content = new StringContent(
            requestFixture.GetProperty("body").GetString()!,
            Encoding.UTF8,
            requestFixture.GetProperty("contentType").GetString());

        using var response = await client.PostAsync(uri, content);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(expected.GetProperty("status").GetInt32(), (int)response.StatusCode);
        Assert.StartsWith(expected.GetProperty("contentType").GetString(), response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(currentRelay.GetProperty("upstreamMethod").GetString(), observedMethod);
        Assert.Equal(
            currentRelay.GetProperty("body").GetRawText(),
            JsonDocument.Parse(body).RootElement.GetRawText());
    }

    // getSong never consults providers, and neither does getArtist for a library artist without albums (without
    // matched songs there is nothing to link it by); getAlbum asks them for missing children. The native body stays
    // byte for byte when none are found.
    [Theory]
    [InlineData("getSong", "song", "local-song", false)]
    [InlineData("getArtist", "artist", "local-artist", false)]
    [InlineData("getAlbum", "album", "local-album", true)]
    public async Task SubsonicNativeMusicDetail_IsRelayedUnchangedWithoutProviderAdditions(
        string endpoint,
        string itemType,
        string itemId,
        bool consultsProviders)
    {
        var itemBody = JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["subsonic-response"] = new Dictionary<string, object>
            {
                ["status"] = "ok",
                ["version"] = "1.16.1",
                [itemType] = new Dictionary<string, string>
                {
                    ["id"] = itemId,
                    ["name"] = "Native Item",
                    ["artist"] = "Native Artist",
                    ["unknownNativeField"] = "preserved"
                }
            }
        });
        var observed = new List<ObservedRequest>();
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        if (consultsProviders)
        {
            gateway.Setup(service => service.SearchAsync(
                    It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(),
                    It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>(), null))
                .ReturnsAsync(new SearchResult());
        }
        using var factory = new ProtocolFactory(
            "Subsonic",
            request =>
            {
                observed.Add(Observe(request));
                return request.RequestUri!.AbsolutePath == "/rest/ping.view"
                    ? Json(StatusCodes.Status200OK, """{"subsonic-response":{"status":"ok","version":"1.16.1"}}""")
                    : Json(StatusCodes.Status200OK, itemBody);
            },
            services =>
            {
                services.RemoveAll<IProtocolProviderGateway>();
                services.AddSingleton(gateway.Object);
            });
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(
            $"/rest/{endpoint}.view?u=fixture&p=secret&v=1.16.1&c=fixture&f=json&id={itemId}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(itemBody, await response.Content.ReadAsStringAsync());
        Assert.Equal(2, observed.Count);
        Assert.Equal(
            $"/rest/{endpoint}.view?u=fixture&p=secret&v=1.16.1&c=fixture&f=json&id={itemId}",
            observed[1].PathAndQuery);
        gateway.Verify(service => service.SearchAsync(
                It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<int>(), null),
            consultsProviders ? Times.Once() : Times.Never());
        gateway.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("rest/getVideos.view", "json")]
    [InlineData("rest/getPodcasts.view", "xml")]
    [InlineData("rest/createUser", "json")]
    [InlineData("rest/GETSHARES.view", "json")]
    [InlineData("app/index.html", "json")]
    public async Task SubsonicCatchAll_RefusesMethodsOutsideTheMusicAllowlist(string endpoint, string format)
    {
        var observed = new List<ObservedRequest>();
        using var factory = new ProtocolFactory(
            "Subsonic",
            request =>
            {
                observed.Add(Observe(request));
                return Json(StatusCodes.Status200OK, """{"subsonic-response":{"status":"ok","version":"1.16.1"}}""");
            });
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(
            $"/{endpoint}?u=fixture&p=secret&v=1.16.1&c=fixture&f={format}");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        Assert.Contains("70", body, StringComparison.Ordinal);
        Assert.Contains("not available through Allstarr", body, StringComparison.Ordinal);
        Assert.DoesNotContain(observed, request => !request.PathAndQuery.StartsWith("/rest/ping.view", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SubsonicCatchAll_RelaysAllowlistedMusicMethodsUnchanged()
    {
        const string body = """{"subsonic-response":{"status":"ok","version":"1.16.1","artists":{"index":[],"unknownNativeField":"kept"}}}""";
        var observed = new List<ObservedRequest>();
        using var factory = new ProtocolFactory(
            "Subsonic",
            request =>
            {
                observed.Add(Observe(request));
                return request.RequestUri!.AbsolutePath == "/rest/ping.view"
                    ? Json(StatusCodes.Status200OK, """{"subsonic-response":{"status":"ok","version":"1.16.1"}}""")
                    : Json(StatusCodes.Status200OK, body);
            });
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/rest/getArtists.view?u=fixture&p=secret&v=1.16.1&c=fixture&f=json");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(body, await response.Content.ReadAsStringAsync());
        Assert.Equal("/rest/getArtists.view?u=fixture&p=secret&v=1.16.1&c=fixture&f=json", observed[^1].PathAndQuery);
    }

    [Fact]
    public async Task SubsonicExternalArtist_UsesTheSharedProviderGateway()
    {
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        gateway.Setup(service => service.GetArtistAsync(
                It.IsAny<ProtocolExecutionContext>(), "spotiflac-amazon", "artist-1"))
            .ReturnsAsync(new Artist
            {
                Id = "ext-spotiflac-amazon-artist-artist-1",
                ExternalProvider = "spotiflac-amazon",
                ExternalId = "artist-1",
                Name = "NAS",
                IsLocal = false
            });
        gateway.Setup(service => service.GetArtistAlbumsAsync(
                It.IsAny<ProtocolExecutionContext>(), "spotiflac-amazon", "artist-1"))
            .ReturnsAsync([
                new Album
                {
                    Id = "ext-spotiflac-amazon-album-album-1",
                    ExternalProvider = "spotiflac-amazon",
                    ExternalId = "album-1",
                    Title = "Illmatic",
                    Artist = "NAS",
                    ArtistId = "ext-spotiflac-amazon-artist-artist-1",
                    IsLocal = false
                }
            ]);
        using var factory = new ProtocolFactory(
            "Subsonic",
            request => request.RequestUri!.AbsolutePath == "/rest/ping.view"
                ? Json(StatusCodes.Status200OK, """{"subsonic-response":{"status":"ok","version":"1.16.1"}}""")
                : throw new InvalidOperationException($"Unexpected upstream request: {request.RequestUri}"),
            services =>
            {
                services.RemoveAll<IProtocolProviderGateway>();
                services.AddSingleton(gateway.Object);
            });
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(
            "/rest/getArtist.view?u=fixture&p=secret&v=1.16.1&c=fixture&f=json&id=ext-spotiflac-amazon-artist-artist-1");
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var artist = body.RootElement.GetProperty("subsonic-response").GetProperty("artist");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("ext-spotiflac-amazon-artist-artist-1", artist.GetProperty("id").GetString());
        Assert.Equal("ext-spotiflac-amazon-album-album-1", artist.GetProperty("album")[0].GetProperty("id").GetString());
        gateway.VerifyAll();
    }

    [Fact]
    public async Task SubsonicSpotifyPlaylistCover_UsesAccountScopedTypedArtwork()
    {
        var artworkBytes = new byte[] { 0xFF, 0xD8, 0xFF, 0xD9 };
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        gateway.Setup(service => service.GetPlaylistAsync(
                It.Is<ProtocolExecutionContext>(context => context.Protocol == ProtocolKind.Subsonic),
                "spotify",
                "playlist-1"))
            .ReturnsAsync(new ExternalPlaylist
            {
                Id = "ext-spotify-playlist-playlist-1",
                Provider = "spotify",
                ExternalId = "playlist-1",
                Name = "Road mix"
            });
        gateway.Setup(service => service.ResolvePlaylistArtworkAsync(
                It.Is<ProtocolExecutionContext>(context => context.Protocol == ProtocolKind.Subsonic),
                "spotify",
                "playlist-1",
                10 * 1024 * 1024))
            .ReturnsAsync(new ProviderPlaylistArtwork(artworkBytes, "image/jpeg"));
        using var factory = new ProtocolFactory(
            "Subsonic",
            request => request.RequestUri!.AbsolutePath == "/rest/ping.view"
                ? Json(StatusCodes.Status200OK, """{"subsonic-response":{"status":"ok","version":"1.16.1"}}""")
                : throw new InvalidOperationException($"Unexpected upstream request: {request.RequestUri}"),
            services =>
            {
                services.RemoveAll<IProtocolProviderGateway>();
                services.AddSingleton(gateway.Object);
            });
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(
            "/rest/getCoverArt.view?u=fixture&p=secret&v=1.16.1&c=fixture&id=ext-spotify-playlist-playlist-1");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("image/jpeg", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(artworkBytes, await response.Content.ReadAsByteArrayAsync());
        gateway.VerifyAll();
    }

    [Fact]
    public async Task SubsonicAuthBoundary_RejectsBeforeBackendActionsAndPreservesVerificationResponse()
    {
        using var fixtures = ReadFixture("subsonic-auth-boundary.json");
        foreach (var fixture in fixtures.RootElement.EnumerateArray())
        {
            var observedRequests = new List<ObservedRequest>();
            var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);

            var verification = fixture.GetProperty("verification");

            using var factory = new ProtocolFactory(
                "Subsonic",
                request =>
                {
                    observedRequests.Add(Observe(request));
                    Assert.NotEqual(JsonValueKind.Null, verification.ValueKind);
                    return FixtureResponse(verification);
                },
                services =>
                {
                    services.RemoveAll<IProtocolProviderGateway>();
                    services.AddSingleton(gateway.Object);
                });
            using var client = factory.CreateClient();
            using var request = CreateFixtureRequest(fixture.GetProperty("request"));

            using var response = await client.SendAsync(request);
            var responseBody = await response.Content.ReadAsStringAsync();
            var expected = fixture.GetProperty("expected");

            Assert.Equal(expected.GetProperty("status").GetInt32(), (int)response.StatusCode);
            Assert.StartsWith(
                expected.GetProperty("contentType").GetString(),
                response.Content.Headers.ContentType?.MediaType,
                StringComparison.OrdinalIgnoreCase);

            if (expected.TryGetProperty("body", out var expectedJson))
            {
                Assert.Equal(
                    CanonicalJson(expectedJson),
                    CanonicalJson(JsonDocument.Parse(responseBody).RootElement));
            }
            else
            {
                Assert.Equal(expected.GetProperty("rawBody").GetString(), responseBody);
            }

            if (verification.ValueKind == JsonValueKind.Null)
            {
                Assert.Empty(observedRequests);
            }
            else
            {
                var observed = Assert.Single(observedRequests);
                Assert.Equal(verification.GetProperty("method").GetString(), observed.Method);
                Assert.Equal(verification.GetProperty("pathAndQuery").GetString(), observed.PathAndQuery);
                Assert.Equal(
                    verification.TryGetProperty("requestBody", out var verificationBody)
                        ? verificationBody.GetString()
                        : null,
                    observed.Body);
            }

            gateway.VerifyNoOtherCalls();
        }
    }

    [Fact]
    public async Task SubsonicRelay_PreservesMethodSourcesOrderingRepetitionStatusAndBody()
    {
        using var fixtures = ReadFixture("subsonic-relay-fidelity.json");
        foreach (var fixture in fixtures.RootElement.EnumerateArray())
        {
            var observedRequests = new List<ObservedRequest>();
            var relay = fixture.GetProperty("relay");
            using var factory = new ProtocolFactory("Subsonic", request =>
            {
                observedRequests.Add(Observe(request));
                if (observedRequests.Count == 1)
                {
                    return Json(
                        StatusCodes.Status200OK,
                        """{"subsonic-response":{"status":"ok","version":"1.16.1"}}""");
                }

                return new HttpResponseMessage((HttpStatusCode)relay.GetProperty("status").GetInt32())
                {
                    Content = new StringContent(
                        relay.GetProperty("responseBody").GetRawText(),
                        Encoding.UTF8,
                        relay.GetProperty("contentType").GetString()!)
                };
            });
            using var client = factory.CreateClient();
            using var request = CreateFixtureRequest(fixture.GetProperty("request"));

            using var response = await client.SendAsync(request);
            var responseBody = await response.Content.ReadAsStringAsync();

            Assert.True(
                relay.GetProperty("status").GetInt32() == (int)response.StatusCode,
                $"{fixture.GetProperty("name").GetString()} returned {(int)response.StatusCode}: {responseBody}; " +
                $"observed={string.Join(" | ", observedRequests)}");
            Assert.StartsWith(
                relay.GetProperty("contentType").GetString(),
                response.Content.Headers.ContentType?.MediaType,
                StringComparison.OrdinalIgnoreCase);
            Assert.Equal(
                CanonicalJson(relay.GetProperty("responseBody")),
                CanonicalJson(JsonDocument.Parse(responseBody).RootElement));

            Assert.Equal(2, observedRequests.Count);
            AssertObservedRequest(fixture.GetProperty("verification"), observedRequests[0]);
            AssertObservedRequest(relay, observedRequests[1]);
        }
    }

    [Theory]
    [InlineData(
        "GET",
        "/rest/updatePlaylist.view?u=fixture&p=secret&v=1.16.1&c=fixture&f=json&playlistId=allstarr-vpl-0198a537719c7ea89e5a17e1f2f963f0&songIdToAdd=song-a&songIdToAdd=song-b&songIndexToRemove=2&songIndexToRemove=0",
        null,
        null,
        "/rest/updatePlaylist.view?u=fixture&p=secret&v=1.16.1&c=fixture&f=json&playlistId=backend-target&songIdToAdd=song-a&songIdToAdd=song-b&songIndexToRemove=2&songIndexToRemove=0",
        null)]
    [InlineData(
        "POST",
        "/rest/updatePlaylist.view?v=1.16.1&c=fixture&f=json",
        "application/x-www-form-urlencoded",
        "u=fixture&p=secret&playlistId=allstarr-vpl-0198a537719c7ea89e5a17e1f2f963f0&songIdToAdd=song-a&songIdToAdd=song-b&songIndexToRemove=1&songIndexToRemove=0",
        "/rest/updatePlaylist.view?v=1.16.1&c=fixture&f=json",
        "u=fixture&p=secret&playlistId=backend-target&songIdToAdd=song-a&songIdToAdd=song-b&songIndexToRemove=1&songIndexToRemove=0")]
    public async Task SubsonicUpdatePlaylist_RewritesOnlyScopedVirtualTargetAndPreservesRelayFidelity(
        string method,
        string path,
        string? contentType,
        string? body,
        string expectedPath,
        string? expectedBody)
    {
        var observedRequests = new List<ObservedRequest>();
        var resolver = new FixedPlaylistMutationResolver(
            new SubsonicPlaylistMutationRoute(true, "backend-target"));
        using var factory = new ProtocolFactory(
            "Subsonic",
            request =>
            {
                observedRequests.Add(Observe(request));
                return Json(
                    observedRequests.Count == 1 ? StatusCodes.Status200OK : StatusCodes.Status202Accepted,
                    """{"subsonic-response":{"status":"ok","version":"1.16.1"}}""");
            },
            services =>
            {
                services.RemoveAll<ISubsonicPlaylistMutationResolver>();
                services.AddSingleton<ISubsonicPlaylistMutationResolver>(resolver);
            });
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (body != null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, contentType!);
        }

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(2, observedRequests.Count);
        Assert.Equal(expectedPath, observedRequests[1].PathAndQuery);
        Assert.Equal(expectedBody, observedRequests[1].Body);
    }

    [Fact]
    public async Task SubsonicUpdatePlaylist_ReadOnlyVirtualLinkReturnsProtocolErrorWithoutMutation()
    {
        var observedRequests = new List<ObservedRequest>();
        using var factory = new ProtocolFactory(
            "Subsonic",
            request =>
            {
                observedRequests.Add(Observe(request));
                return Json(
                    StatusCodes.Status200OK,
                    """{"subsonic-response":{"status":"ok","version":"1.16.1"}}""");
            },
            services =>
            {
                services.RemoveAll<ISubsonicPlaylistMutationResolver>();
                services.AddSingleton<ISubsonicPlaylistMutationResolver>(
                    new FixedPlaylistMutationResolver(
                        new SubsonicPlaylistMutationRoute(false, null)));
            });
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(
            "/rest/updatePlaylist.view?u=fixture&p=secret&v=1.16.1&c=fixture&f=json&playlistId=allstarr-vpl-0198a537719c7ea89e5a17e1f2f963f0&songIdToAdd=song-a");
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var error = document.RootElement.GetProperty("subsonic-response").GetProperty("error");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(50, error.GetProperty("code").GetInt32());
        Assert.Equal("Playlist is read-only", error.GetProperty("message").GetString());
        Assert.Single(observedRequests);
        Assert.Equal("/rest/ping.view?u=fixture&p=secret&v=1.16.1&c=fixture&f=json", observedRequests[0].PathAndQuery);
    }

    [Fact]
    public async Task JellyfinConfiguredNativePlaylist_UsesCompleteDurableProjection()
    {
        const string nativeId = "ddc3db277be524ad6f54e4b276cc619a";
        const string sourceId = "37i9dQZEVXbLRQDuF5jeBp";
        const string virtualId = "allstarr-vpl-019fa3ec414873ec9239a8114469c608";
        var tracks = Enumerable.Range(0, 50)
            .Select(index => index == 0
                ? new VirtualPlaylistTrack(
                    index, "local-song-a", "Babydoll", "Dominic Fike", "Don't Forget About Me, Demos",
                    "Dominic Fike", 102_000, "cover-a", allstarr.Core.Storage.TrackMatchState.Accepted,
                    SourceProviderId: "spotify")
                : new VirtualPlaylistTrack(
                    index, $"allstarr-unresolved-source-{index}", $"Source Track {index + 1}",
                    $"Source Artist {index + 1}", $"Source Album {index + 1}", null, 180_000, null,
                    allstarr.Core.Storage.TrackMatchState.Unresolved,
                    SourceProviderId: "spotify", RouteKind: TrackRouteKind.Unresolved))
            .ToArray();
        var model = new VirtualPlaylistReadModel(
            virtualId,
            Guid.Parse("019fa3ec-4148-73ec-9239-a8114469c608"),
            Guid.CreateVersion7(),
            "Top 50 - USA",
            "Spotify chart",
            "artwork-key",
            "spotify",
            sourceId,
            "revision-24",
            allstarr.Core.Storage.PlaylistLinkMode.Virtual,
            tracks);
        var virtualization = new Mock<IPlaylistVirtualizationService>(MockBehavior.Strict);
        virtualization.Setup(service => service.ReadAsync(
                It.IsAny<ProtocolExecutionContext>(), nativeId, It.IsAny<CancellationToken>()))
            .ReturnsAsync((VirtualPlaylistReadModel?)null);
        virtualization.Setup(service => service.ListAsync(
                It.IsAny<ProtocolExecutionContext>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([model]);
        virtualization.Setup(service => service.ReadBySourceAsync(
                It.IsAny<ProtocolExecutionContext>(),
                "spotify",
                sourceId,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(model);
        var observed = new List<string>();
        using var factory = new ProtocolFactory(
            "Jellyfin",
            request =>
            {
                observed.Add(request.RequestUri!.PathAndQuery);
                return request.RequestUri.AbsolutePath switch
                {
                    "/Users/Me" => Json(
                        StatusCodes.Status200OK,
                        """{"Id":"user-1","Name":"Fixture User"}"""),
                    // The app's /Users/user-1/Items playlist browse reaches Jellyfin as Items?userId=user-1.
                    "/Items" when BackendRoute(request) == "/Users/user-1/Items" && request.RequestUri.Query.Contains("includeItemTypes=Playlist", StringComparison.OrdinalIgnoreCase) => Json(
                        StatusCodes.Status200OK,
                        $$"""
                          {
                            "Items":[{
                              "Id":"{{nativeId}}",
                              "Name":"Top 50 - USA",
                              "Type":"Playlist",
                              "MediaType":"Audio",
                              "ChildCount":5,
                              "CanDelete":true,
                              "DateCreated":"2026-07-31T02:11:00Z",
                              "ImageTags":{"Primary":"native-artwork"},
                              "ExtraBrowseData":{"Sentinel":"keep-native-fields"}
                            }],
                            "TotalRecordCount":1,
                            "StartIndex":0
                          }
                          """),
                    $"/Items/{nativeId}" => Json(
                        StatusCodes.Status200OK,
                        $$"""{"Id":"{{nativeId}}","Name":"Top 50 - USA","Type":"Playlist","ChildCount":5}"""),
                    "/Items" => Json(
                        StatusCodes.Status200OK,
                        """
                        {
                          "Items":[{
                            "Id":"local-song-a",
                            "Name":"Babydoll",
                            "ServerId":"server-1",
                            "Type":"Audio",
                            "MediaType":"Audio",
                            "AlbumId":"album-a",
                            "MediaSources":[{"Id":"source-a","Path":"/music/babydoll.flac"}],
                            "ExtraNestedData":{"Sentinel":[{"Keep":"every-field"}]}
                          }],
                          "TotalRecordCount":1,
                          "StartIndex":0
                        }
                        """),
                    _ => throw new InvalidOperationException(
                        $"Unexpected upstream request: {request.RequestUri}")
                };
            },
            services =>
            {
                services.RemoveAll<IPlaylistVirtualizationService>();
                services.AddSingleton(virtualization.Object);
            },
            new Dictionary<string, string?>
            {
                ["SpotifyImport:Enabled"] = "true",
                ["SpotifyImport:Playlists:0:Name"] = "Top 50 - USA",
                ["SpotifyImport:Playlists:0:Id"] = sourceId,
                ["SpotifyImport:Playlists:0:JellyfinId"] = nativeId,
                ["SpotifyImport:Playlists:0:UserId"] = "user-1"
            });
        using var client = factory.CreateClient();

        using var browseResponse = await client.GetAsync(
            "/Users/user-1/Items?includeItemTypes=Playlist&recursive=true&startIndex=0&limit=200&Fields=ChildCount,ProviderIds,CanDelete&api_key=fixture-key");
        using var browse = JsonDocument.Parse(await browseResponse.Content.ReadAsStringAsync());
        using var tracksResponse = await client.GetAsync(
            $"/Playlists/{nativeId}/Items?fields=SortName%2CCanDelete%2CMediaSources%2CDateCreated%2CParentId&userId=user-1&startIndex=0&limit=200&api_key=fixture-key");
        using var playlist = JsonDocument.Parse(await tracksResponse.Content.ReadAsStringAsync());
        using var parentResponse = await client.GetAsync(
            $"/Users/user-1/Items?parentId={nativeId}&includeItemTypes=Audio&startIndex=0&limit=200&api_key=fixture-key");
        using var parentItems = JsonDocument.Parse(await parentResponse.Content.ReadAsStringAsync());
        using var detailResponse = await client.GetAsync(
            $"/Items/{nativeId}?userId=user-1&api_key=fixture-key");
        using var detail = JsonDocument.Parse(await detailResponse.Content.ReadAsStringAsync());
        using var definitionResponse = await client.GetAsync(
            $"/Playlists/{nativeId}?userId=user-1&api_key=fixture-key");
        using var definition = JsonDocument.Parse(await definitionResponse.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, browseResponse.StatusCode);
        Assert.Equal(1, browse.RootElement.GetProperty("TotalRecordCount").GetInt32());
        var browseItem = Assert.Single(browse.RootElement.GetProperty("Items").EnumerateArray());
        Assert.Equal(nativeId, browseItem.GetProperty("Id").GetString());
        Assert.Equal(50, browseItem.GetProperty("ChildCount").GetInt32());
        Assert.Equal("spotify",
            browseItem.GetProperty("ProviderIds").GetProperty("AllstarrSource").GetString());
        Assert.True(browseItem.GetProperty("CanDelete").GetBoolean());
        Assert.Equal(
            "keep-native-fields",
            browseItem.GetProperty("ExtraBrowseData").GetProperty("Sentinel").GetString());
        Assert.Equal(HttpStatusCode.OK, tracksResponse.StatusCode);
        Assert.Equal(50, playlist.RootElement.GetProperty("TotalRecordCount").GetInt32());
        Assert.Equal(50, playlist.RootElement.GetProperty("Items").GetArrayLength());
        Assert.Equal(HttpStatusCode.OK, parentResponse.StatusCode);
        Assert.Equal(50, parentItems.RootElement.GetProperty("TotalRecordCount").GetInt32());
        Assert.Equal(50, parentItems.RootElement.GetProperty("Items").GetArrayLength());
        Assert.Equal(HttpStatusCode.OK, detailResponse.StatusCode);
        Assert.Equal(nativeId, detail.RootElement.GetProperty("Id").GetString());
        Assert.Equal(50, detail.RootElement.GetProperty("ChildCount").GetInt32());
        Assert.Equal(HttpStatusCode.OK, definitionResponse.StatusCode);
        Assert.Equal(50, definition.RootElement.GetProperty("ItemIds").GetArrayLength());
        Assert.All(playlist.RootElement.GetProperty("Items").EnumerateArray(),
            item => Assert.False(string.IsNullOrWhiteSpace(item.GetProperty("Id").GetString())));
        var first = playlist.RootElement.GetProperty("Items")[0];
        Assert.Equal("Babydoll", first.GetProperty("Name").GetString());
        foreach (var response in new[] { playlist.RootElement, parentItems.RootElement })
            Assert.All(response.GetProperty("Items").EnumerateArray().Skip(1), item =>
                Assert.EndsWith(" [A]", item.GetProperty("Name").GetString(), StringComparison.Ordinal));
        Assert.False(first.TryGetProperty("ParentId", out _));
        Assert.Equal("source-a", first.GetProperty("MediaSources")[0].GetProperty("Id").GetString());
        Assert.Equal(
            "every-field",
            first.GetProperty("ExtraNestedData").GetProperty("Sentinel")[0].GetProperty("Keep").GetString());
        Assert.DoesNotContain(
            observed,
            path => path.StartsWith($"/Playlists/{nativeId}/Items", StringComparison.Ordinal));
        virtualization.VerifyAll();
    }

    [Fact]
    public async Task JellyfinWritableHybrid_ReadsInjectedProjectionInsteadOfNativeTarget()
    {
        const string virtualId = "allstarr-vpl-0198a537719c7ea89e5a17e1f2f963f0";
        const string originalItem = """
            {
              "Name": "Original Track",
              "ServerId": "original-server",
              "Id": "local-song-a",
              "ParentId": "original-parent",
              "AlbumId": "album-original",
              "Album": "Original Album",
              "AlbumArtist": "Original Artist",
              "Artists": ["Original Artist"],
              "ArtistItems": [{"Name": "Original Artist", "Id": "artist-original"}],
              "AlbumArtists": [{"Name": "Original Artist", "Id": "artist-original"}],
              "RunTimeTicks": 1800000000,
              "IndexNumber": 7,
              "Type": "Audio",
              "MediaType": "Audio",
              "CanDelete": true,
              "CanDownload": true,
              "MediaSources": [{
                "Id": "media-original",
                "Path": "/music/original.flac",
                "MediaStreams": [{"Index": 0, "Codec": "flac"}]
              }],
              "ImageTags": {"Primary": "image-original"},
              "ProviderIds": {"MusicBrainzTrack": "mb-original"},
              "UserData": {
                "ItemId": "local-song-a",
                "Key": "Audio-local-song-a",
                "IsFavorite": true
              },
              "ExtraNestedData": {"Sentinel": [{"Keep": "every-field"}]}
            }
            """;
        var model = new VirtualPlaylistReadModel(
            virtualId,
            Guid.Parse("0198a537-719c-7ea8-9e5a-17e1f2f963f0"),
            Guid.CreateVersion7(),
            "Injected Mix",
            "Projected playlist",
            "artwork-key",
            "spotify",
            "source-list",
            "revision-1",
            allstarr.Core.Storage.PlaylistLinkMode.Hybrid,
            [
                new VirtualPlaylistTrack(
                    0,
                    "local-song-a",
                    "Injected Track",
                    "Injected Artist",
                    "Injected Album",
                    "Injected Artist",
                    180_000,
                    "cover-a",
                    allstarr.Core.Storage.TrackMatchState.Accepted,
                    SourceProviderId: "spotify"),
                new VirtualPlaylistTrack(
                    1,
                    "allstarr-unresolved-source-hash",
                    "Unmatched Track",
                    "Unmatched Artist",
                    "Unmatched Album",
                    null,
                    200_000,
                    null,
                    allstarr.Core.Storage.TrackMatchState.Unresolved,
                    SourceProviderId: "spotify",
                    RouteKind: TrackRouteKind.Unresolved),
                new VirtualPlaylistTrack(
                    2,
                    "stale-local-song",
                    "Stale Track",
                    "Stale Artist",
                    "Stale Album",
                    null,
                    210_000,
                    null,
                    allstarr.Core.Storage.TrackMatchState.Accepted,
                    SourceProviderId: "spotify")
            ]);
        var virtualization = new Mock<IPlaylistVirtualizationService>(MockBehavior.Strict);
        virtualization.Setup(service => service.ReadAsync(
                It.IsAny<ProtocolExecutionContext>(),
                virtualId,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(model);
        var observed = new List<string>();
        using var factory = new ProtocolFactory(
            "Jellyfin",
            request =>
            {
                observed.Add(request.RequestUri!.PathAndQuery);
                return request.RequestUri.AbsolutePath switch
                {
                    "/Users/Me" => Json(
                        StatusCodes.Status200OK,
                        """{"Id":"user-1","Name":"Fixture User"}"""),
                    "/Items" when request.RequestUri.Query.Contains("IncludeItemTypes=Playlist", StringComparison.Ordinal) => Json(200, """{"Items":[{"Id":"backend-target","Type":"Playlist","ParentId":"playlists-folder"}],"TotalRecordCount":1}"""),
                    "/Items" => Json(
                        StatusCodes.Status200OK,
                        $$"""{"Items":[{{originalItem}}],"TotalRecordCount":1,"StartIndex":0}"""),
                    _ => throw new InvalidOperationException(
                        $"Unexpected upstream request: {request.RequestUri}")
                };
            },
            services =>
            {
                services.RemoveAll<IPlaylistVirtualizationService>();
                services.AddSingleton(virtualization.Object);
                services.RemoveAll<IJellyfinPlaylistMutationResolver>();
                services.AddSingleton<IJellyfinPlaylistMutationResolver>(
                    new FixedJellyfinPlaylistMutationResolver(
                        new JellyfinPlaylistMutationRoute(true, "backend-target")));
            });
        using var client = factory.CreateClient();

        using var itemResponse = await client.GetAsync($"/Items/{virtualId}?api_key=fixture-key");
        using var definitionResponse = await client.GetAsync($"/Playlists/{virtualId}?api_key=fixture-key");
        using var tracksResponse = await client.GetAsync($"/Playlists/{virtualId}/Items?Fields=CanDownload,MediaSources&api_key=fixture-key");
        using var unresolvedFile = await client.GetAsync(
            "/Items/allstarr-unresolved-source-hash/File?api_key=fixture-key");
        using var unresolvedStream = await client.GetAsync(
            "/Audio/allstarr-unresolved-source-hash/stream?api_key=fixture-key");
        using var unresolvedUniversal = await client.GetAsync(
            "/Audio/allstarr-unresolved-source-hash/universal?api_key=fixture-key");
        using var unresolvedPlayback = await client.GetAsync(
            "/Items/allstarr-unresolved-source-hash/PlaybackInfo?api_key=fixture-key");
        using var item = JsonDocument.Parse(await itemResponse.Content.ReadAsStringAsync());
        using var definition = JsonDocument.Parse(await definitionResponse.Content.ReadAsStringAsync());
        using var tracks = JsonDocument.Parse(await tracksResponse.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, itemResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, definitionResponse.StatusCode);
        Assert.Equal(HttpStatusCode.OK, tracksResponse.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unresolvedFile.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unresolvedStream.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unresolvedUniversal.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unresolvedPlayback.StatusCode);
        Assert.Equal(virtualId, item.RootElement.GetProperty("Id").GetString());
        Assert.Equal("local-song-a", definition.RootElement.GetProperty("ItemIds")[0].GetString());
        var actual = JsonNode.Parse(
            tracks.RootElement.GetProperty("Items")[0].GetRawText())!.AsObject();
        var expected = JsonNode.Parse(originalItem)!.AsObject();
        expected["PlaylistItemId"] = $"{virtualId}-entry-0";

        Assert.True(
            JsonNode.DeepEquals(expected, actual),
            $"Expected full source DTO with playlist overlays.\nExpected: {expected}\nActual: {actual}");
        Assert.Equal("Original Track", actual["Name"]!.GetValue<string>());
        Assert.Equal("original-parent", actual["ParentId"]!.GetValue<string>());
        Assert.False(actual["ProviderIds"]!.AsObject().ContainsKey("AllstarrSource"));
        Assert.Equal("local-song-a", actual["Id"]!.GetValue<string>());
        Assert.Equal($"{virtualId}-entry-0", actual["PlaylistItemId"]!.GetValue<string>());
        Assert.Equal("album-original", actual["AlbumId"]!.GetValue<string>());
        Assert.Equal("media-original", actual["MediaSources"]![0]!["Id"]!.GetValue<string>());
        Assert.Equal("artist-original", actual["ArtistItems"]![0]!["Id"]!.GetValue<string>());
        Assert.Equal("artist-original", actual["AlbumArtists"]![0]!["Id"]!.GetValue<string>());
        var unresolved = tracks.RootElement.GetProperty("Items")[1];
        Assert.Equal("allstarr-unresolved-source-hash",
            unresolved.GetProperty("Id").GetString());
        Assert.Equal("None", unresolved.GetProperty("PlayAccess").GetString());
        Assert.False(unresolved.GetProperty("CanDownload").GetBoolean());
        Assert.Empty(unresolved.GetProperty("MediaSources").EnumerateArray());
        var stale = tracks.RootElement.GetProperty("Items")[2];
        Assert.Equal("allstarr-unresolved-stale-local-song", stale.GetProperty("Id").GetString());
        Assert.Equal("Stale Track [A]", stale.GetProperty("Name").GetString());
        Assert.Equal("None", stale.GetProperty("PlayAccess").GetString());
        Assert.False(stale.GetProperty("CanDownload").GetBoolean());
        Assert.Empty(stale.GetProperty("MediaSources").EnumerateArray());
        Assert.Equal(1, observed.Count(path => path == "/Users/Me?ApiKey=fixture-key"));
        var hydration = Assert.Single(observed, path =>
            path.StartsWith("/Items?Ids=", StringComparison.Ordinal));
        Assert.Contains("Ids=local-song-a", hydration, StringComparison.Ordinal);
        Assert.Contains("stale-local-song", hydration, StringComparison.Ordinal);
        Assert.Contains("UserId=user-1", hydration, StringComparison.Ordinal);
        Assert.Contains("ApiKey=fixture-key", hydration, StringComparison.Ordinal);
        Assert.Contains("MediaSources", Uri.UnescapeDataString(hydration), StringComparison.Ordinal);
        virtualization.VerifyAll();
    }

    [Theory]
    [InlineData("POST", "/Playlists/allstarr-vpl-0198a537719c7ea89e5a17e1f2f963f0?api_key=fixture-key",
        """{"Name":"Renamed"}""", "/Playlists/backend-target?api_key=fixture-key")]
    [InlineData("POST", "/Playlists/allstarr-vpl-0198a537719c7ea89e5a17e1f2f963f0/Items?ids=song-a&ids=song-b&api_key=fixture-key",
        null, "/Playlists/backend-target/Items?ids=song-a&ids=song-b&api_key=fixture-key")]
    [InlineData("DELETE", "/Playlists/allstarr-vpl-0198a537719c7ea89e5a17e1f2f963f0/Items?entryIds=entry-a&api_key=fixture-key",
        null, "/Playlists/backend-target/Items?entryIds=entry-a&api_key=fixture-key")]
    [InlineData("POST", "/Playlists/allstarr-vpl-0198a537719c7ea89e5a17e1f2f963f0/Items/entry-a/Move/2?api_key=fixture-key",
        null, "/Playlists/backend-target/Items/entry-a/Move/2?api_key=fixture-key")]
    [InlineData("GET", "/Playlists/allstarr-vpl-0198a537719c7ea89e5a17e1f2f963f0/Users?api_key=fixture-key",
        null, "/Playlists/backend-target/Users?api_key=fixture-key")]
    [InlineData("POST", "/Playlists/allstarr-vpl-0198a537719c7ea89e5a17e1f2f963f0/Users/user-2?api_key=fixture-key",
        """{"CanEdit":true}""", "/Playlists/backend-target/Users/user-2?api_key=fixture-key")]
    [InlineData("DELETE", "/Playlists/allstarr-vpl-0198a537719c7ea89e5a17e1f2f963f0/Users/user-2?api_key=fixture-key",
        null, "/Playlists/backend-target/Users/user-2?api_key=fixture-key")]
    [InlineData("GET", "/Playlists/allstarr-vpl-0198a537719c7ea89e5a17e1f2f963f0/InstantMix?Limit=12&api_key=fixture-key",
        null, "/Playlists/backend-target/InstantMix?Limit=12&api_key=fixture-key")]
    public async Task JellyfinLinkedPlaylistOperations_RewriteOnlyTheScopedTargetAndPreserveRelay(
        string method,
        string path,
        string? body,
        string expectedPath)
    {
        var observed = new List<ObservedRequest>();
        using var factory = new ProtocolFactory(
            "Jellyfin",
            request =>
            {
                observed.Add(Observe(request));
                return request.RequestUri!.AbsolutePath == "/Users/Me"
                    ? Json(StatusCodes.Status200OK, """{"Id":"user-1","Name":"Fixture User"}""")
                    : Json(StatusCodes.Status202Accepted, """{"accepted":true}""");
            },
            services =>
            {
                var virtualization = new Mock<IPlaylistVirtualizationService>();
                virtualization.Setup(service => service.ReadAsync(It.IsAny<ProtocolExecutionContext>(),
                        "allstarr-vpl-0198a537719c7ea89e5a17e1f2f963f0", It.IsAny<CancellationToken>()))
                    .ReturnsAsync(new VirtualPlaylistReadModel("allstarr-vpl-0198a537719c7ea89e5a17e1f2f963f0",
                        Guid.NewGuid(), Guid.NewGuid(), "Playlist", null, null, "spotify", "source", "revision",
                        PlaylistLinkMode.Materialized, [], TargetPlaylistId: "backend-target"));
                services.RemoveAll<IPlaylistVirtualizationService>();
                services.AddSingleton(virtualization.Object);
                services.RemoveAll<IJellyfinPlaylistMutationResolver>();
                services.AddSingleton<IJellyfinPlaylistMutationResolver>(
                    new FixedJellyfinPlaylistMutationResolver(
                        new JellyfinPlaylistMutationRoute(true, "backend-target")));
            });
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(new HttpMethod(method), path);
        if (body != null)
        {
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        }

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        Assert.Equal(2, observed.Count);
        Assert.Equal(method, observed[1].Method);
        Assert.Equal(ModernJellyfinPath(expectedPath), observed[1].PathAndQuery);
        Assert.Equal(body ?? (method is "GET" or "HEAD" ? null : string.Empty), observed[1].Body);
    }

    [Theory]
    [InlineData("allstarr-vpl-0198a537719c7ea89e5a17e1f2f963f0")]
    [InlineData("ext-spotify-playlist-source-1")]
    public async Task JellyfinReadOnlyPlaylistMutation_ReturnsConflictWithoutBackendMutation(
        string playlistId)
    {
        var observed = new List<ObservedRequest>();
        using var factory = new ProtocolFactory(
            "Jellyfin",
            request =>
            {
                observed.Add(Observe(request));
                return Json(StatusCodes.Status200OK, """{"Id":"user-1","Name":"Fixture User"}""");
            },
            services =>
            {
                services.RemoveAll<IJellyfinPlaylistMutationResolver>();
                services.AddSingleton<IJellyfinPlaylistMutationResolver>(
                    new FixedJellyfinPlaylistMutationResolver(
                        new JellyfinPlaylistMutationRoute(false, null)));
            });
        using var client = factory.CreateClient();

        using var response = await client.PostAsync(
            $"/Playlists/{playlistId}/Items?ids=song-a&api_key=fixture-key",
            content: null);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Single(observed);
        Assert.Equal("/Users/Me?ApiKey=fixture-key", observed[0].PathAndQuery);
    }

    [Theory]
    [InlineData("DELETE", "Playlist", HttpStatusCode.NoContent, 3)]
    [InlineData("DELETE", "Audio", HttpStatusCode.Forbidden, 1)]
    [InlineData("DELETE", "Movie", HttpStatusCode.Forbidden, 1)]
    [InlineData("POST", "Playlist", HttpStatusCode.NoContent, 3)]
    [InlineData("POST", "Audio", HttpStatusCode.Forbidden, 1)]
    [InlineData("POST", "Movie", HttpStatusCode.Forbidden, 1)]
    public async Task JellyfinItemMutation_RelaysOnlyNativePlaylists(
        string method,
        string itemType,
        HttpStatusCode expectedStatus,
        int expectedRequestCount)
    {
        var observed = new List<ObservedRequest>();
        using var factory = new ProtocolFactory("Jellyfin", request =>
        {
            observed.Add(Observe(request));
            if (request.RequestUri!.AbsolutePath == "/Users/Me")
                return Json(StatusCodes.Status200OK, """{"Id":"user-1","Name":"Fixture User"}""");
            if (request.Method == HttpMethod.Get)
                return Json(StatusCodes.Status200OK,
                    $$"""{"Items":[{"Id":"item-1","Type":"{{itemType}}"}],"TotalRecordCount":1,"StartIndex":0}""");
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        using var client = factory.CreateClient();
        var itemId = $"{itemType.ToLowerInvariant()}-item";
        using var request = new HttpRequestMessage(
            new HttpMethod(method),
            $"/Items/{itemId}?api_key=fixture-key")
        {
            Content = method == "POST"
                ? new StringContent(
                    $$"""{"Id":"{{itemId}}","Name":"Playlist","Type":"Playlist"}""",
                    Encoding.UTF8,
                    "application/json")
                : null
        };

        using var response = await client.SendAsync(request);

        Assert.Equal(expectedStatus, response.StatusCode);
        Assert.Equal(expectedRequestCount, observed.Count);
        Assert.Equal($"/Items?ids={itemId}&limit=1", observed[0].PathAndQuery);
        if (itemType == "Playlist")
        {
            Assert.Equal("/Users/Me?ApiKey=fixture-key", observed[1].PathAndQuery);
            Assert.Equal(method, observed[2].Method);
            Assert.Equal($"/Items/{itemId}?ApiKey=fixture-key", observed[2].PathAndQuery);
            if (method == "POST")
                Assert.Equal(
                    $$"""{"Id":"{{itemId}}","Name":"Playlist","Type":"Playlist"}""",
                    observed[2].Body);
        }
    }

    [Fact]
    public async Task JellyfinPlaylistMutation_ClassifiesWithTheLoggedInUserToken()
    {
        var observed = new List<ObservedRequest>();
        using var factory = new ProtocolFactory("Jellyfin", request =>
        {
            observed.Add(Observe(request));
            if (request.RequestUri!.AbsolutePath == "/Items")
            {
                var hasClientToken = request.Headers.TryGetValues(
                        "Authorization", out var values) &&
                    values.Any(value => value.Contains("caller-token", StringComparison.Ordinal));
                return Json(StatusCodes.Status200OK, hasClientToken
                    ? """{"Items":[{"Id":"user-playlist","Type":"Playlist"}],"TotalRecordCount":1}"""
                    : """{"Items":[],"TotalRecordCount":0}""");
            }
            if (request.RequestUri.AbsolutePath == "/Users/Me")
                return Json(StatusCodes.Status200OK, """{"Id":"user-1","Name":"Fixture User"}""");
            return new HttpResponseMessage(HttpStatusCode.NoContent);
        });
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/Items/user-playlist")
        {
            Content = new StringContent(
                """{"Id":"user-playlist","Name":"Renamed","Type":"Playlist"}""",
                Encoding.UTF8,
                "application/json")
        };
        request.Headers.TryAddWithoutValidation(
            "X-Emby-Authorization",
            "MediaBrowser Client=\"Fixture\", Device=\"Tests\", DeviceId=\"test-1\", Version=\"1\", UserId=\"user-1\", Token=\"caller-token\"");

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        Assert.Equal(3, observed.Count);
        Assert.Equal("/Items?ids=user-playlist&limit=1&userId=user-1", observed[0].PathAndQuery);
        Assert.Equal("/Users/Me", observed[1].PathAndQuery);
        Assert.Equal("POST", observed[2].Method);
        Assert.Equal("/Items/user-playlist", observed[2].PathAndQuery);
    }

    [Fact]
    public async Task JellyfinMediaFolders_FallsBackToNonAdminUserViews()
    {
        var observed = new List<ObservedRequest>();
        using var factory = new ProtocolFactory("Jellyfin", request =>
        {
            observed.Add(Observe(request));
            return request.RequestUri!.AbsolutePath switch
            {
                "/Users/Me" => Json(
                    StatusCodes.Status200OK,
                    """{"Id":"user-1","Name":"Fixture User"}"""),
                "/Library/MediaFolders" => Json(
                    StatusCodes.Status403Forbidden,
                    """{"error":"administrator access required"}"""),
                "/UserViews" => Json(
                    StatusCodes.Status200OK,
                    """{"Items":[{"Id":"music","CollectionType":"music"},{"Id":"movies","CollectionType":"movies"}],"TotalRecordCount":2}"""),
                _ => throw new InvalidOperationException($"Unexpected upstream request: {request.RequestUri}")
            };
        });
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            "/Library/MediaFolders?UserId=user-1");
        request.Headers.TryAddWithoutValidation("X-Emby-Token", "caller-token");

        using var response = await client.SendAsync(request);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var item = Assert.Single(document.RootElement.GetProperty("Items").EnumerateArray());
        Assert.Equal("music", item.GetProperty("CollectionType").GetString());
        Assert.Equal(1, document.RootElement.GetProperty("TotalRecordCount").GetInt32());
        Assert.Contains(observed, candidate => candidate.PathAndQuery == "/Library/MediaFolders?UserId=user-1");
        Assert.Contains(observed, candidate => candidate.PathAndQuery == "/UserViews?UserId=user-1");
    }

    [Fact]
    public async Task SubsonicApiKey_ResolvesPrincipalBeforeRelaying()
    {
        var observedRequests = new List<ObservedRequest>();
        using var factory = new ProtocolFactory("Subsonic", request =>
        {
            observedRequests.Add(Observe(request));
            return request.RequestUri!.AbsolutePath switch
            {
                "/rest/ping.view" => Json(
                    StatusCodes.Status200OK,
                    """{"subsonic-response":{"status":"ok","version":"1.16.1"}}"""),
                "/rest/tokenInfo.view" => Json(
                    StatusCodes.Status200OK,
                    """{"subsonic-response":{"status":"ok","version":"1.16.1","tokenInfo":{"username":"fixture-user"}}}"""),
                _ => Json(
                    StatusCodes.Status200OK,
                    """{"subsonic-response":{"status":"ok","version":"1.16.1","license":{"valid":true}}}""")
            };
        });
        using var client = factory.CreateClient();

        using var response = await client.GetAsync(
            "/rest/getLicense.view?apiKey=valid-key&v=1.16.1&c=fixture&f=json");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(
            [
                "/rest/ping.view?apiKey=valid-key&v=1.16.1&c=fixture&f=json",
                "/rest/tokenInfo.view?apiKey=valid-key&v=1.16.1&c=fixture&f=json",
                "/rest/getLicense.view?apiKey=valid-key&v=1.16.1&c=fixture&f=json"
            ],
            observedRequests.Select(request => request.PathAndQuery).ToList());
    }

    [Theory]
    [InlineData(
        "GET",
        "/rest/getPlaylist?u=password-user&p=secret-pass&v=1.16.1&c=fixture&f=json&id=allstarr-vpl-0198a537719c7ea89e5a17e1f2f963f0",
        null,
        "password-user",
        "json",
        1)]
    [InlineData(
        "POST",
        "/rest/getPlaylist.view?v=1.16.1&c=fixture",
        "u=token-user&t=token-hash&s=token-salt&f=xml&id=allstarr-vpl-0198a537719c7ea89e5a17e1f2f963f0",
        "token-user",
        "xml",
        1)]
    [InlineData(
        "GET",
        "/rest/getPlaylist.view?apiKey=valid-key&v=1.16.1&c=fixture&f=json&id=allstarr-vpl-0198a537719c7ea89e5a17e1f2f963f0",
        null,
        "api-user",
        "json",
        2)]
    public async Task SubsonicGetPlaylist_CoversSuccessfulAuthAliasesMethodsFormatsAndNativeFields(
        string method,
        string path,
        string? formBody,
        string expectedPrincipal,
        string format,
        int expectedAuthCalls)
    {
        const string virtualId = "allstarr-vpl-0198a537719c7ea89e5a17e1f2f963f0";
        var model = new VirtualPlaylistReadModel(
            virtualId,
            Guid.Parse("0198a537-719c-7ea8-9e5a-17e1f2f963f0"),
            Guid.CreateVersion7(),
            "Native Target",
            "Target description",
            "playlist-cover",
            "spotify",
            "source-list",
            "revision-1",
            allstarr.Core.Storage.PlaylistLinkMode.Hybrid,
            [
                new(0, "native-b", "ignored", "ignored", null, null, 2_000, null,
                    allstarr.Core.Storage.TrackMatchState.Unresolved,
                    RouteKind: TrackRouteKind.Local,
                    NativeEntryJson: "{\"id\":\"native-b\",\"title\":\"Native B\",\"duration\":2,\"artistId\":\"artist-b\",\"albumId\":\"album-b\",\"coverArt\":\"cover-b\",\"provider\":\"navidrome\"}"),
                new(1, "native-a", "ignored", "ignored", null, null, 1_000, null,
                    allstarr.Core.Storage.TrackMatchState.Unresolved,
                    RouteKind: TrackRouteKind.Local,
                    NativeEntryJson: "{\"id\":\"native-a\",\"title\":\"Native A\",\"duration\":1,\"artistId\":\"artist-a\",\"albumId\":\"album-a\",\"coverArt\":\"cover-a\",\"provider\":\"navidrome\"}")
            ],
            allstarr.Core.Storage.PlaylistProjectionMode.Target,
            "backend-target");
        ProtocolExecutionContext? observedContext = null;
        var virtualization = new Mock<IPlaylistVirtualizationService>(MockBehavior.Strict);
        virtualization.Setup(service => service.ReadAsync(
                It.IsAny<ProtocolExecutionContext>(),
                virtualId,
                It.IsAny<CancellationToken>()))
            .Callback<ProtocolExecutionContext, string, CancellationToken>((context, _, _) =>
                observedContext = context)
            .ReturnsAsync(model);
        var observedRequests = new List<ObservedRequest>();
        using var factory = new ProtocolFactory(
            "Subsonic",
            request =>
            {
                observedRequests.Add(Observe(request));
                return request.RequestUri!.AbsolutePath switch
                {
                    "/rest/ping.view" => Json(
                        StatusCodes.Status200OK,
                        """{"subsonic-response":{"status":"ok","version":"1.16.1"}}"""),
                    "/rest/tokenInfo.view" => Json(
                        StatusCodes.Status200OK,
                        """{"subsonic-response":{"status":"ok","version":"1.16.1","tokenInfo":{"username":"api-user"}}}"""),
                    _ => throw new InvalidOperationException($"Unexpected upstream request: {request.RequestUri}")
                };
            },
            services =>
            {
                services.RemoveAll<IPlaylistVirtualizationService>();
                services.AddSingleton(virtualization.Object);
            });
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(new HttpMethod(method), path)
        {
            Content = formBody == null
                ? null
                : new StringContent(formBody, Encoding.UTF8, "application/x-www-form-urlencoded")
        };

        using var response = await client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(expectedPrincipal, observedContext?.VerifiedBackendPrincipalId);
        Assert.Equal(expectedAuthCalls, observedRequests.Count);
        Assert.All(observedRequests, item => Assert.True(
            item.PathAndQuery.StartsWith("/rest/ping.view?", StringComparison.Ordinal) ||
            item.PathAndQuery.StartsWith("/rest/tokenInfo.view?", StringComparison.Ordinal),
            item.PathAndQuery));
        Assert.DoesNotContain("secret-pass", body, StringComparison.Ordinal);
        Assert.DoesNotContain("token-hash", body, StringComparison.Ordinal);
        Assert.DoesNotContain("valid-key", body, StringComparison.Ordinal);
        if (format == "json")
        {
            using var document = JsonDocument.Parse(body);
            var playlist = document.RootElement.GetProperty("subsonic-response").GetProperty("playlist");
            var entries = playlist.GetProperty("entry");
            Assert.Equal(2, playlist.GetProperty("songCount").GetInt32());
            Assert.Equal(3, playlist.GetProperty("duration").GetInt64());
            Assert.Equal(["native-b", "native-a"],
                entries.EnumerateArray().Select(item => item.GetProperty("id").GetString()));
            Assert.Equal("artist-b", entries[0].GetProperty("artistId").GetString());
            Assert.Equal("album-b", entries[0].GetProperty("albumId").GetString());
            Assert.Equal("cover-b", entries[0].GetProperty("coverArt").GetString());
            Assert.Equal("navidrome", entries[0].GetProperty("provider").GetString());
        }
        else
        {
            var document = System.Xml.Linq.XDocument.Parse(body);
            var ns = document.Root!.Name.Namespace;
            var playlist = document.Descendants(ns + "playlist").Single();
            var entries = playlist.Elements(ns + "entry").ToArray();
            Assert.Equal("2", playlist.Attribute("songCount")!.Value);
            Assert.Equal("3", playlist.Attribute("duration")!.Value);
            Assert.Equal(["native-b", "native-a"], entries.Select(item => item.Attribute("id")!.Value));
            Assert.Equal("artist-b", entries[0].Attribute("artistId")!.Value);
            Assert.Equal("album-b", entries[0].Attribute("albumId")!.Value);
            Assert.Equal("cover-b", entries[0].Attribute("coverArt")!.Value);
            Assert.Equal("navidrome", entries[0].Attribute("provider")!.Value);
        }
        virtualization.VerifyAll();
    }

    [Theory]
    [InlineData(
        "GET",
        "/rest/getPlaylists?u=password-user&p=secret-pass&v=1.16.1&c=fixture&f=json",
        null,
        "json",
        "/rest/getPlaylists")]
    [InlineData(
        "POST",
        "/rest/getPlaylists.view?v=1.16.1&c=fixture",
        "u=token-user&t=token-hash&s=token-salt&v=1.16.1&c=fixture&f=xml",
        "xml",
        "/rest/getPlaylists.view")]
    public async Task SubsonicGetPlaylists_MergesNativeAndVirtualSummariesWithoutCredentialEcho(
        string method,
        string path,
        string? formBody,
        string format,
        string expectedRelayPath)
    {
        const string virtualId = "allstarr-vpl-0198a537719c7ea89e5a17e1f2f963f0";
        var model = new VirtualPlaylistReadModel(
            virtualId,
            Guid.Parse("0198a537-719c-7ea8-9e5a-17e1f2f963f0"),
            Guid.CreateVersion7(),
            "Virtual Mix",
            "Virtual comment",
            "virtual-cover",
            "spotify",
            "source-list",
            "revision-1",
            PlaylistLinkMode.Virtual,
            [new(0, "song-1", "Song", "Artist", "Album", null, 4_000, null, TrackMatchState.Accepted)]);
        var virtualization = new Mock<IPlaylistVirtualizationService>(MockBehavior.Strict);
        virtualization.Setup(service => service.ListAsync(
                It.IsAny<ProtocolExecutionContext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([model]);
        var observedRequests = new List<ObservedRequest>();
        using var factory = new ProtocolFactory(
            "Subsonic",
            request =>
            {
                var observed = Observe(request);
                observedRequests.Add(observed);
                if (request.RequestUri!.AbsolutePath == "/rest/ping.view")
                    return Json(StatusCodes.Status200OK,
                        """{"subsonic-response":{"status":"ok","version":"1.16.1"}}""");
                if (request.RequestUri.AbsolutePath != expectedRelayPath)
                    throw new InvalidOperationException($"Unexpected upstream request: {request.RequestUri}");
                return format == "json"
                    ? Json(StatusCodes.Status200OK,
                        """{"subsonic-response":{"status":"ok","version":"1.16.1","playlists":{"playlist":[{"id":"native-id","name":"Native","owner":"backend","public":true,"songCount":1,"duration":2,"coverArt":"native-cover","unknownField":"preserved"}]}}}""")
                    : new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            """<subsonic-response status="ok" version="1.16.1"><playlists><playlist id="native-id" name="Native" owner="backend" public="true" songCount="1" duration="2" coverArt="native-cover" unknownField="preserved" /></playlists></subsonic-response>""",
                            Encoding.UTF8,
                            "application/xml")
                    };
            },
            services =>
            {
                services.RemoveAll<IPlaylistVirtualizationService>();
                services.AddSingleton(virtualization.Object);
            });
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(new HttpMethod(method), path)
        {
            Content = formBody == null
                ? null
                : new StringContent(formBody, Encoding.UTF8, "application/x-www-form-urlencoded")
        };

        using var response = await client.SendAsync(request);
        var body = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, observedRequests.Count);
        Assert.Equal(expectedRelayPath, observedRequests[1].PathAndQuery.Split('?')[0]);
        Assert.DoesNotContain("secret-pass", body, StringComparison.Ordinal);
        Assert.DoesNotContain("token-hash", body, StringComparison.Ordinal);
        if (format == "json")
        {
            using var document = JsonDocument.Parse(body);
            var playlists = document.RootElement.GetProperty("subsonic-response")
                .GetProperty("playlists").GetProperty("playlist");
            Assert.Equal(["native-id", virtualId],
                playlists.EnumerateArray().Select(item => item.GetProperty("id").GetString()));
            Assert.Equal("preserved", playlists[0].GetProperty("unknownField").GetString());
            Assert.Equal(1, playlists[1].GetProperty("songCount").GetInt32());
            Assert.Equal(4, playlists[1].GetProperty("duration").GetInt64());
            Assert.Equal("Virtual comment", playlists[1].GetProperty("comment").GetString());
            Assert.Equal("allstarr", playlists[1].GetProperty("owner").GetString());
            Assert.False(playlists[1].GetProperty("public").GetBoolean());
            Assert.Equal("virtual-cover", playlists[1].GetProperty("coverArt").GetString());
        }
        else
        {
            var document = XDocument.Parse(body);
            var ns = document.Root!.Name.Namespace;
            var playlists = document.Descendants(ns + "playlist").ToArray();
            Assert.Equal(["native-id", virtualId], playlists.Select(item => item.Attribute("id")!.Value));
            Assert.Equal("preserved", playlists[0].Attribute("unknownField")!.Value);
            Assert.Equal("1", playlists[1].Attribute("songCount")!.Value);
            Assert.Equal("4", playlists[1].Attribute("duration")!.Value);
            Assert.Equal("Virtual comment", playlists[1].Attribute("comment")!.Value);
            Assert.Equal("allstarr", playlists[1].Attribute("owner")!.Value);
            Assert.Equal("false", playlists[1].Attribute("public")!.Value);
            Assert.Equal("virtual-cover", playlists[1].Attribute("coverArt")!.Value);
        }
        virtualization.VerifyAll();
    }

    [Theory]
    [InlineData("default", "backend,lrclib", true, true, true)]
    [InlineData("json", "backend,lrclib", true, true, true)]
    [InlineData("xml", "backend,lrclib", true, true, true)]
    [InlineData("json", "lrclib,backend", true, true, false)]
    [InlineData("xml", "lrclib,backend", true, true, false)]
    [InlineData("json", "backend,lrclib", false, true, false)]
    [InlineData("xml", "backend,lrclib", false, true, false)]
    [InlineData("json", "backend,lrclib", false, false, true)]
    [InlineData("xml", "backend,lrclib", false, false, true)]
    public async Task SubsonicNativeLyricsFollowSavedOrderAndPreserveTheSelectedBackendBody(
        string format, string order, bool backendTimed, bool providerTimed, bool expectBackend)
    {
        var calls = new List<string>();
        var native = format == "json"
            ? """{"subsonic-response":{"status":"ok","version":"1.16.1","lyricsList":{"structuredLyrics":[{"lang":"en","synced":BACKEND_TIMED,"offset":-125,"line":[{"start":1234,"value":"Native line"}]}]}}}""".Replace("BACKEND_TIMED", backendTimed.ToString().ToLowerInvariant(), StringComparison.Ordinal)
            : """<subsonic-response xmlns="http://subsonic.org/restapi" status="ok" version="1.16.1"><lyricsList><structuredLyrics lang="en" synced="BACKEND_TIMED" offset="-125"><line start="1234">Native line</line></structuredLyrics></lyricsList></subsonic-response>""".Replace("BACKEND_TIMED", backendTimed.ToString().ToLowerInvariant(), StringComparison.Ordinal);
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        gateway.Setup(item => item.GetProviderOrder(ProviderCapabilityKind.Lyrics)).Returns(order.Split(','));
        gateway.Setup(item => item.GetLyricsAsync(It.IsAny<ProtocolExecutionContext>(), "lrclib", It.IsAny<string>(),
                ProviderLyricsFormat.LineTimed, "Fixture Song", It.IsAny<IReadOnlyList<string>>(), "Fixture Album", 123, null))
            .Callback(() => calls.Add("lrclib"))
            .ReturnsAsync(new ProviderLyricsResult(ProviderLyricsAvailabilityState.Available, "lrclib",
                providerTimed ? ProviderLyricsFormat.LineTimed : ProviderLyricsFormat.PlainText,
                providerTimed ? "[00:01.234]Provider line" : "Provider line"));
        using var factory = new ProtocolFactory("Subsonic", request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.Contains("ping", StringComparison.Ordinal)) return Json(200, """{"subsonic-response":{"status":"ok","version":"1.16.1"}}""");
            if (path.Contains("getSong", StringComparison.Ordinal))
            {
                Assert.Equal("json", QueryHelpers.ParseQuery(request.RequestUri.Query)["f"]);
                return Json(200, """{"subsonic-response":{"status":"ok","song":{"id":"native-song","title":"Fixture Song","artist":"Fixture Artist","album":"Fixture Album","duration":123}}}""");
            }
            if (path.Contains("getLyricsBySongId", StringComparison.Ordinal))
            {
                calls.Add("backend");
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(native, Encoding.UTF8,
                    format == "json" ? "application/json" : "application/xml")
                };
            }
            throw new InvalidOperationException("Unexpected fixture backend request");
        }, services =>
        {
            services.RemoveAll<IProtocolProviderGateway>();
            services.AddSingleton(gateway.Object);
        }, new Dictionary<string, string?> { ["MULTI_PROVIDER_LYRICS_ORDER"] = order });
        using var client = factory.CreateClient();
        using var response = await client.GetAsync($"/rest/getLyricsBySongId.view?id=native-song&u=listener&p=fixture&v=1.16.1&c=fixture{(format == "default" ? "" : "&f=" + format)}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadAsStringAsync();
        if (expectBackend) Assert.Equal(native, body);
        else Assert.Contains("Provider line", body, StringComparison.Ordinal);
        Assert.Equal(new[] { "backend", "lrclib" }, calls);
    }

    [Theory]
    [InlineData(200, "wrong-song", false)]
    [InlineData(200, "native-song", true)]
    [InlineData(401, "native-song", false)]
    public async Task SubsonicNativeLyricsDoNotQuerySourcesForDeniedOrUnverifiedSongs(int status, string returnedId, bool video)
    {
        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
        using var factory = new ProtocolFactory("Subsonic", request =>
        {
            if (request.RequestUri!.AbsolutePath.Contains("ping", StringComparison.Ordinal))
                return Json(200, """{"subsonic-response":{"status":"ok","version":"1.16.1"}}""");
            if (!request.RequestUri.AbsolutePath.Contains("getSong", StringComparison.Ordinal))
                throw new InvalidOperationException("Denied metadata must not reach a lyrics source");
            return status == 401 ? Json(401, """{"subsonic-response":{"status":"failed","error":{"code":40,"message":"Denied"}}}""")
                : Json(200, """{"subsonic-response":{"status":"ok","song":SONG}}""".Replace("SONG",
                    JsonSerializer.Serialize(new { id = returnedId, title = "Fixture", artist = "Artist", isVideo = video }), StringComparison.Ordinal));
        }, services =>
        {
            services.RemoveAll<IProtocolProviderGateway>();
            services.AddSingleton(gateway.Object);
        });
        using var client = factory.CreateClient();
        using var response = await client.GetAsync("/rest/getLyricsBySongId.view?id=native-song&u=listener&p=fixture&v=1.16.1&c=fixture&f=json");
        Assert.Equal(status == 401 ? HttpStatusCode.Unauthorized : HttpStatusCode.OK, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal("failed", document.RootElement.GetProperty("subsonic-response").GetProperty("status").GetString());
        gateway.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task SubsonicStructuredLyrics_CoversExternalAndRelayGetPostXmlJsonFixtures()
    {
        using var fixtures = ReadFixture("subsonic-structured-lyrics.json");
        foreach (var fixture in fixtures.RootElement.EnumerateArray())
        {
            var observedRequests = new List<ObservedRequest>();
            var external = fixture.GetProperty("external").GetBoolean();
            var lookup = new Mock<ISubsonicLyricsLookup>(MockBehavior.Strict);
            if (external)
            {
                var expectedLookup = fixture.GetProperty("lookup");
                lookup.Setup(service => service.FindAsync(
                        It.IsAny<ProtocolExecutionContext>(),
                        expectedLookup.GetProperty("provider").GetString()!,
                        expectedLookup.GetProperty("externalId").GetString()!,
                        It.IsAny<CancellationToken>()))
                    .ReturnsAsync(new SubsonicStructuredLyrics(
                        "Fixture Artist",
                        "Fixture Title",
                        "eng",
                        0,
                        true,
                        [
                            new SubsonicLyricLine(1_000, "first"),
                            new SubsonicLyricLine(2_000, "second")
                        ]));
            }

            using var factory = new ProtocolFactory(
                "Subsonic",
                request =>
                {
                    observedRequests.Add(Observe(request));
                    if (observedRequests.Count == 1)
                    {
                        return Json(
                            StatusCodes.Status200OK,
                            """{"subsonic-response":{"status":"ok","version":"1.16.1"}}""");
                    }

                    if (request.RequestUri!.AbsolutePath.Contains("getSong", StringComparison.Ordinal))
                        return Json(200, """{"subsonic-response":{"status":"ok","song":{"id":"local-song","title":"Fixture Song","artist":"Fixture Artist","album":"Fixture Album","duration":123}}}""");
                    var relay = fixture.GetProperty("relay");
                    return new HttpResponseMessage((HttpStatusCode)relay.GetProperty("status").GetInt32())
                    {
                        Content = new StringContent(
                            relay.GetProperty("responseBody").GetString()!,
                            Encoding.UTF8,
                            relay.GetProperty("contentType").GetString()!)
                    };
                },
                services =>
                {
                    services.RemoveAll<ISubsonicLyricsLookup>();
                    services.AddSingleton(lookup.Object);
                    if (!external)
                    {
                        var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
                        gateway.Setup(item => item.GetProviderOrder(ProviderCapabilityKind.Lyrics)).Returns(["backend"]);
                        services.RemoveAll<IProtocolProviderGateway>();
                        services.AddSingleton(gateway.Object);
                    }
                });
            using var client = factory.CreateClient();
            using var request = CreateFixtureRequest(fixture.GetProperty("request"));

            using var response = await client.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();

            AssertObservedRequest(fixture.GetProperty("verification"), observedRequests[0]);
            if (external)
            {
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                Assert.Single(observedRequests);
                AssertStructuredLyrics(body, fixture.GetProperty("format").GetString()!);
                lookup.VerifyAll();
            }
            else
            {
                var relay = fixture.GetProperty("relay");
                Assert.Equal(relay.GetProperty("status").GetInt32(), (int)response.StatusCode);
                Assert.Equal(relay.GetProperty("responseBody").GetString(), body);
                Assert.Equal(3, observedRequests.Count);
                Assert.Equal(relay.GetProperty("method").GetString(), observedRequests[1].Method);
                Assert.Contains("getSong", observedRequests[1].PathAndQuery, StringComparison.Ordinal);
                AssertObservedRequest(relay, observedRequests[2]);
                lookup.VerifyNoOtherCalls();
            }
        }
    }

    [Fact]
    public async Task SubsonicSearch3_AppliesIndependentExternalWindowsForGetPostJsonXml()
    {
        using var fixtures = ReadFixture("subsonic-search-windows.json");
        foreach (var fixture in fixtures.RootElement.EnumerateArray())
        {
            var observedRequests = new List<ObservedRequest>();
            var gateway = new Mock<IProtocolProviderGateway>(MockBehavior.Strict);
            gateway.Setup(service => service.SearchAsync(
                    It.IsAny<ProtocolExecutionContext>(),
                    "window",
                    2,
                    2,
                    2))
                .ReturnsAsync(new SearchResult
                {
                    Songs = [
                        new() { Id = "song-1", Title = "one", ExternalProvider = "deezer" },
                        new() { Id = "song-2", Title = "two", ExternalProvider = "deezer" }
                    ],
                    Albums = [
                        new() { Id = "album-1", Title = "one", ExternalProvider = "deezer" },
                        new() { Id = "album-2", Title = "two", ExternalProvider = "deezer" }
                    ],
                    Artists = [
                        new() { Id = "artist-1", Name = "one", ExternalProvider = "deezer" },
                        new() { Id = "artist-2", Name = "two", ExternalProvider = "deezer" }
                    ]
                });
            using var factory = new ProtocolFactory(
                "Subsonic",
                request =>
                {
                    observedRequests.Add(Observe(request));
                    if (request.RequestUri!.AbsolutePath is "/rest/ping.view")
                    {
                        return Json(
                            StatusCodes.Status200OK,
                            """{"subsonic-response":{"status":"ok","version":"1.16.1"}}""");
                    }

                    var xml = fixture.GetProperty("format").GetString() == "xml";
                    return new HttpResponseMessage(HttpStatusCode.OK)
                    {
                        Content = new StringContent(
                            xml
                                ? """<subsonic-response xmlns="http://subsonic.org/restapi" status="ok" version="1.16.1"><searchResult3 /></subsonic-response>"""
                                : """{"subsonic-response":{"status":"ok","version":"1.16.1","searchResult3":{}}}""",
                            Encoding.UTF8,
                            xml ? "application/xml" : "application/json")
                    };
                },
                services =>
                {
                    services.RemoveAll<IProtocolProviderGateway>();
                    services.AddSingleton(gateway.Object);
                });
            using var client = factory.CreateClient();
            using var request = CreateFixtureRequest(fixture.GetProperty("request"));

            using var response = await client.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();

            Assert.True(
                response.StatusCode == HttpStatusCode.OK,
                $"{fixture.GetProperty("name").GetString()} returned {(int)response.StatusCode}: {body}");
            Assert.Equal(2, observedRequests.Count);
            Assert.Equal(fixture.GetProperty("expectedMethod").GetString(), observedRequests[1].Method);
            if (fixture.GetProperty("format").GetString() == "json")
            {
                using var document = JsonDocument.Parse(body);
                var search = document.RootElement.GetProperty("subsonic-response").GetProperty("searchResult3");
                Assert.Equal(fixture.GetProperty("expectedSong").GetString(), search.GetProperty("song")[0].GetProperty("id").GetString());
                Assert.Equal(fixture.GetProperty("expectedAlbum").GetString(), search.GetProperty("album")[0].GetProperty("id").GetString());
                Assert.Equal(fixture.GetProperty("expectedArtist").GetString(), search.GetProperty("artist")[0].GetProperty("id").GetString());
            }
            else
            {
                var document = System.Xml.Linq.XDocument.Parse(body);
                var search = document.Root!.Elements().Single();
                Assert.Equal(fixture.GetProperty("expectedSong").GetString(), search.Elements().Single(element => element.Name.LocalName == "song").Attribute("id")?.Value);
                Assert.Equal(fixture.GetProperty("expectedAlbum").GetString(), search.Elements().Single(element => element.Name.LocalName == "album").Attribute("id")?.Value);
                Assert.Equal(fixture.GetProperty("expectedArtist").GetString(), search.Elements().Single(element => element.Name.LocalName == "artist").Attribute("id")?.Value);
            }

            gateway.VerifyAll();
        }
    }

    [Fact]
    public async Task SubsonicRelay_PreservesConditionalRequestsResponseHeadersAndErrors()
    {
        using var fixtures = ReadFixture("subsonic-item-relay.json");
        foreach (var fixture in fixtures.RootElement.EnumerateArray())
        {
            var observed = new List<ObservedRequest>();
            string? conditional = null;
            using var factory = new ProtocolFactory("Subsonic", request =>
            {
                observed.Add(Observe(request));
                if (request.RequestUri!.AbsolutePath is "/rest/ping.view")
                {
                    return Json(
                        StatusCodes.Status200OK,
                        """{"subsonic-response":{"status":"ok","version":"1.16.1"}}""");
                }

                conditional = request.Headers.TryGetValues("If-None-Match", out var values)
                    ? values.Single()
                    : null;
                var status = fixture.GetProperty("status").GetInt32();
                var response = new HttpResponseMessage((HttpStatusCode)status)
                {
                    Content = status == StatusCodes.Status304NotModified
                        ? new ByteArrayContent([])
                        : new StringContent(
                            fixture.GetProperty("body").GetString()!,
                            Encoding.UTF8,
                            fixture.GetProperty("contentType").GetString()!)
                };
                response.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"cover-v2\"");
                response.Headers.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true };
                response.Headers.TryAddWithoutValidation("X-Subsonic-Revision", "fixture-r2");
                return response;
            });
            using var client = factory.CreateClient();
            using var request = new HttpRequestMessage(
                HttpMethod.Get,
                fixture.GetProperty("requestPath").GetString());
            request.Headers.IfNoneMatch.Add(new System.Net.Http.Headers.EntityTagHeaderValue("\"cover-v1\""));

            using var response = await client.SendAsync(request);
            var responseBody = await response.Content.ReadAsStringAsync();

            Assert.Equal(fixture.GetProperty("status").GetInt32(), (int)response.StatusCode);
            Assert.Equal(fixture.GetProperty("body").GetString(), responseBody);
            Assert.Equal("\"cover-v1\"", conditional);
            Assert.Equal("\"cover-v2\"", response.Headers.ETag?.Tag);
            Assert.True(response.Headers.CacheControl?.NoCache);
            Assert.Equal("fixture-r2", response.Headers.GetValues("X-Subsonic-Revision").Single());
            Assert.Equal(2, observed.Count);
            Assert.Equal(fixture.GetProperty("upstreamPath").GetString(), observed[1].PathAndQuery);
        }
    }

    [Fact]
    public async Task StreamingAdapters_PreserveGetHeadRangeValidatorsStatusAndHeaders()
    {
        using var fixtures = ReadFixture("protocol-streaming-ranges.json");
        foreach (var fixture in fixtures.RootElement.EnumerateArray())
        {
            var observedRequests = new List<(string Method, string PathAndQuery, string? Range, string? IfRange)>();
            using var factory = new ProtocolFactory(
                fixture.GetProperty("protocol").GetString()!,
                request =>
                {
                    observedRequests.Add((
                        request.Method.Method,
                        request.RequestUri!.PathAndQuery,
                        request.Headers.TryGetValues("Range", out var ranges) ? ranges.Single() : null,
                        request.Headers.TryGetValues("If-Range", out var validators) ? validators.Single() : null));

                    if (request.RequestUri.AbsolutePath is "/Users/Me")
                    {
                        if (fixture.TryGetProperty("verificationFallbackPath", out _))
                        {
                            return Json(
                                StatusCodes.Status400BadRequest,
                                """{"error":"API key has no current user"}""");
                        }
                        return Json(StatusCodes.Status200OK, """{"Id":"user-1","Name":"Fixture User"}""");
                    }

                    if (request.RequestUri.AbsolutePath is "/System/Info")
                    {
                        return Json(StatusCodes.Status200OK, """{"Id":"server-1","Version":"10.11.11"}""");
                    }

                    if (IsItemLookup(request, "local-song"))
                    {
                        return ItemLookup("""{"Id":"local-song","Type":"Audio"}""");
                    }

                    if (request.RequestUri.AbsolutePath is "/rest/ping.view")
                    {
                        return Json(
                            StatusCodes.Status200OK,
                            """{"subsonic-response":{"status":"ok","version":"1.16.1"}}""");
                    }

                    var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
                    {
                        Content = new ByteArrayContent([8, 9, 10, 11, 12, 13, 14, 15])
                    };
                    response.Content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("audio/flac");
                    response.Content.Headers.ContentRange = new System.Net.Http.Headers.ContentRangeHeaderValue(8, 15, 32);
                    response.Headers.AcceptRanges.Add("bytes");
                    response.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"fixture-etag\"");
                    return response;
                });
            using var client = factory.CreateClient();
            using var request = new HttpRequestMessage(
                new HttpMethod(fixture.GetProperty("method").GetString()!),
                fixture.GetProperty("path").GetString());
            request.Headers.TryAddWithoutValidation("Range", fixture.GetProperty("range").GetString());
            request.Headers.TryAddWithoutValidation("If-Range", fixture.GetProperty("ifRange").GetString());

            using var response = await client.SendAsync(request);

            Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode);
            Assert.Equal("audio/flac", response.Content.Headers.ContentType?.MediaType);
            Assert.Equal("bytes", response.Headers.AcceptRanges.Single());
            Assert.Equal("\"fixture-etag\"", response.Headers.ETag?.Tag);
            Assert.Equal("bytes 8-15/32", response.Content.Headers.ContentRange?.ToString());
            var streamIndex = fixture.TryGetProperty("verificationFallbackPath", out _)
                ? 3
                : fixture.GetProperty("protocol").GetString() == "jellyfin" ? 2 : 1;
            Assert.Equal(streamIndex + 1, observedRequests.Count);
            if (streamIndex == 2)
                Assert.Equal("/Items?ids=local-song&limit=1", observedRequests[0].PathAndQuery);
            if (streamIndex == 3)
            {
                Assert.Equal("/Items?ids=local-song&limit=1", observedRequests[0].PathAndQuery);
                Assert.Equal(ModernJellyfinPath(fixture.GetProperty("verificationPath").GetString()!), observedRequests[1].PathAndQuery);
                Assert.Equal(
                    ModernJellyfinPath(fixture.GetProperty("verificationFallbackPath").GetString()!),
                    observedRequests[2].PathAndQuery);
            }
            else
            {
                Assert.Equal(
                    ModernJellyfinPath(fixture.GetProperty("verificationPath").GetString()!),
                    observedRequests[streamIndex - 1].PathAndQuery);
            }
            Assert.Equal(
                fixture.TryGetProperty("upstreamMethod", out var upstreamMethod)
                    ? upstreamMethod.GetString()
                    : fixture.GetProperty("method").GetString(),
                observedRequests[streamIndex].Method);
            Assert.Equal(ModernJellyfinPath(fixture.GetProperty("streamPath").GetString()!), observedRequests[streamIndex].PathAndQuery);
            Assert.Equal(fixture.GetProperty("range").GetString(), observedRequests[streamIndex].Range);
            Assert.Equal(fixture.GetProperty("ifRange").GetString(), observedRequests[streamIndex].IfRange);
        }
    }

    [Fact]
    public async Task JellyfinUnboundFileApiKeyFallback_RejectsInvalidCredentialBeforeRelay()
    {
        var observed = new List<string>();
        using var factory = new ProtocolFactory("Jellyfin", request =>
        {
            observed.Add(request.RequestUri!.PathAndQuery);
            return request.RequestUri.AbsolutePath switch
            {
                "/Items" when IsItemLookup(request, "local-song") =>
                    ItemLookup("""{"Id":"local-song","Type":"Audio"}"""),
                "/Users/Me" => Json(StatusCodes.Status400BadRequest, """{"error":"API key has no current user"}"""),
                "/System/Info" => Json(StatusCodes.Status401Unauthorized, """{"error":"invalid token"}"""),
                _ => throw new InvalidOperationException($"Unexpected upstream request: {request.RequestUri}")
            };
        });
        using var client = factory.CreateClient();

        using var response = await client.GetAsync("/Items/local-song/File?ApiKey=invalid-key");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(
            [
                "/Items?ids=local-song&limit=1",
                "/Users/Me?ApiKey=invalid-key",
                "/System/Info?ApiKey=invalid-key"
            ],
            observed);
    }

    [Fact]
    public async Task JellyfinGenericRelay_PreservesMethodQueryBodyStatusHeadersAndMediaType()
    {
        using var fixtures = ReadFixture("jellyfin-generic-relay.json");
        foreach (var fixture in fixtures.RootElement.EnumerateArray())
        {
            var observed = new List<ObservedRequest>();
            using var factory = new ProtocolFactory("Jellyfin", request =>
            {
                observed.Add(Observe(request));
                if (request.RequestUri!.AbsolutePath == "/Users/Me")
                {
                    return Json(StatusCodes.Status200OK, """{"Id":"user-1","Name":"Fixture User"}""");
                }

                var upstream = fixture.GetProperty("upstream");
                var response = new HttpResponseMessage(
                    (HttpStatusCode)upstream.GetProperty("status").GetInt32())
                {
                    Content = new StringContent(
                        upstream.GetProperty("body").GetString()!,
                        Encoding.UTF8,
                        upstream.GetProperty("contentType").GetString()!)
                };
                if (upstream.TryGetProperty("etag", out var etag))
                {
                    response.Headers.ETag =
                        new System.Net.Http.Headers.EntityTagHeaderValue(etag.GetString()!);
                }

                if (upstream.TryGetProperty("location", out var location))
                {
                    response.Headers.Location = new Uri(location.GetString()!, UriKind.Relative);
                }

                return response;
            });
            using var client = factory.CreateClient();
            using var request = CreateFixtureRequest(fixture.GetProperty("request"));

            using var response = await client.SendAsync(request);
            var body = await response.Content.ReadAsStringAsync();
            var upstreamFixture = fixture.GetProperty("upstream");

            if (fixture.TryGetProperty("blocked", out var blocked) && blocked.GetBoolean())
            {
                Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
                Assert.Empty(observed);
                continue;
            }

            Assert.Equal(upstreamFixture.GetProperty("status").GetInt32(), (int)response.StatusCode);
            Assert.Equal(
                upstreamFixture.GetProperty("contentType").GetString(),
                response.Content.Headers.ContentType?.MediaType);
            Assert.Equal(fixture.GetProperty("expectedBody").GetString(), body);
            Assert.Equal(2, observed.Count);
            Assert.Equal(ModernJellyfinPath(fixture.GetProperty("verificationPath").GetString()!), observed[0].PathAndQuery);
            Assert.Equal(
                fixture.GetProperty("request").GetProperty("method").GetString(),
                observed[1].Method);
            Assert.Equal(ModernJellyfinPath(fixture.GetProperty("upstreamPath").GetString()!), observed[1].PathAndQuery);
            var requestFixture = fixture.GetProperty("request");
            var requestMethod = requestFixture.GetProperty("method").GetString();
            Assert.Equal(
                requestFixture.TryGetProperty("body", out var expectedRequestBody)
                    ? expectedRequestBody.GetString()
                    : requestMethod is "GET" or "HEAD" ? null : string.Empty,
                observed[1].Body);
            if (upstreamFixture.TryGetProperty("etag", out var expectedEtag))
            {
                Assert.Equal(expectedEtag.GetString(), response.Headers.ETag?.Tag);
            }

            if (upstreamFixture.TryGetProperty("location", out var expectedLocation))
            {
                Assert.Equal(expectedLocation.GetString(), response.Headers.Location?.ToString());
            }
        }
    }

    [Fact]
    public async Task JellyfinSessionControlRelay_PreservesFullResponseAndCommandBody()
    {
        const string sessionsBody = """
            [ { "Id": "session-1", "UserId": "user-1", "UnknownFutureField": { "Keep": true } } ]
            """;
        const string commandBody = """{ "Name": "DisplayMessage", "Arguments": { "Text": "hello" } }""";
        var observed = new List<ObservedRequest>();
        using var factory = new ProtocolFactory("Jellyfin", request =>
        {
            observed.Add(Observe(request));
            if (request.RequestUri!.AbsolutePath == "/Users/Me")
            {
                return Json(StatusCodes.Status200OK, """{"Id":"user-1"}""");
            }

            if (request.RequestUri.AbsolutePath == "/Sessions")
            {
                var content = new ByteArrayContent(Encoding.UTF8.GetBytes(sessionsBody));
                content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(
                    "application/json; charset=utf-8");
                var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
                response.Headers.ETag = new System.Net.Http.Headers.EntityTagHeaderValue("\"sessions-1\"");
                return response;
            }

            if (request.RequestUri.AbsolutePath == "/Sessions/session-1/Command")
            {
                return new HttpResponseMessage(HttpStatusCode.NoContent);
            }

            throw new InvalidOperationException($"Unexpected upstream request: {request.RequestUri}");
        });
        using var client = factory.CreateClient();

        using var sessionsRequest = new HttpRequestMessage(
            HttpMethod.Get,
            "/Sessions?ControllableByUserId=user-1");
        sessionsRequest.Headers.TryAddWithoutValidation(
            "X-Emby-Authorization",
            "MediaBrowser Client=\"Fixture\", Device=\"Tests\", DeviceId=\"test-1\", Version=\"1\", UserId=\"user-1\", Token=\"fixture-token\"");
        using var sessionsResponse = await client.SendAsync(sessionsRequest);

        Assert.Equal(HttpStatusCode.OK, sessionsResponse.StatusCode);
        Assert.Equal(sessionsBody, await sessionsResponse.Content.ReadAsStringAsync());
        Assert.Equal("application/json", sessionsResponse.Content.Headers.ContentType?.MediaType);
        Assert.Equal("\"sessions-1\"", sessionsResponse.Headers.ETag?.Tag);

        using var commandRequest = new HttpRequestMessage(HttpMethod.Post, "/Sessions/session-1/Command")
        {
            Content = new StringContent(commandBody, Encoding.UTF8, "application/json")
        };
        commandRequest.Headers.TryAddWithoutValidation(
            "X-Emby-Authorization",
            "MediaBrowser Client=\"Fixture\", Device=\"Tests\", DeviceId=\"test-1\", Version=\"1\", UserId=\"user-1\", Token=\"fixture-token\"");
        using var commandResponse = await client.SendAsync(commandRequest);

        Assert.Equal(HttpStatusCode.NoContent, commandResponse.StatusCode);
        Assert.Equal(
            ["/Users/Me", "/Sessions?ControllableByUserId=user-1", "/Sessions/session-1/Command"],
            observed.Select(item => item.PathAndQuery));
        Assert.Equal(commandBody, observed[^1].Body);
        Assert.Equal("application/json; charset=utf-8", observed[^1].ContentType);
    }

    [Theory]
    [InlineData("Jellyfin", "/Audio/local-song/stream?api_key=fixture-key")]
    [InlineData("Subsonic", "/rest/stream.view?u=fixture&p=fixture-password&v=1.16.1&c=fixture&id=local-song")]
    public async Task StreamingAdapters_PreserveUpstreamRangeErrors(
        string protocol,
        string path)
    {
        using var factory = new ProtocolFactory(protocol, request =>
        {
            if (request.RequestUri!.AbsolutePath is "/Users/Me")
            {
                return Json(StatusCodes.Status200OK, """{"Id":"user-1"}""");
            }

            if (IsItemLookup(request, "local-song"))
            {
                return ItemLookup("""{"Id":"local-song","Type":"Audio"}""");
            }

            if (request.RequestUri.AbsolutePath is "/rest/ping.view")
            {
                return Json(
                    StatusCodes.Status200OK,
                    """{"subsonic-response":{"status":"ok","version":"1.16.1"}}""");
            }

            return new HttpResponseMessage(HttpStatusCode.RequestedRangeNotSatisfiable);
        });
        using var client = factory.CreateClient();
        using var request = new HttpRequestMessage(HttpMethod.Get, path);
        request.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(99, 100);

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.RequestedRangeNotSatisfiable, response.StatusCode);
    }

    private static void AssertStructuredLyrics(string body, string format)
    {
        if (format == "json")
        {
            using var document = JsonDocument.Parse(body);
            var structured = document.RootElement.GetProperty("subsonic-response")
                .GetProperty("lyricsList").GetProperty("structuredLyrics")[0];
            Assert.Equal("Fixture Artist", structured.GetProperty("displayArtist").GetString());
            Assert.Equal(1_000, structured.GetProperty("line")[0].GetProperty("start").GetInt64());
            return;
        }

        var documentXml = System.Xml.Linq.XDocument.Parse(body);
        System.Xml.Linq.XNamespace ns = "http://subsonic.org/restapi";
        var structuredXml = documentXml.Root!.Element(ns + "lyricsList")!
            .Element(ns + "structuredLyrics")!;
        Assert.Equal("Fixture Artist", structuredXml.Attribute("displayArtist")?.Value);
        Assert.Equal("1000", structuredXml.Elements(ns + "line").First().Attribute("start")?.Value);
    }

    private static HttpRequestMessage CreateFixtureRequest(JsonElement fixture)
    {
        var request = new HttpRequestMessage(
            new HttpMethod(fixture.GetProperty("method").GetString()!),
            fixture.GetProperty("path").GetString());
        if (fixture.TryGetProperty("body", out var body))
        {
            request.Content = new StringContent(
                body.GetString()!,
                Encoding.UTF8,
                fixture.GetProperty("contentType").GetString());
        }

        return request;
    }

    private static ObservedRequest Observe(HttpRequestMessage request) => new(
        request.Method.Method,
        request.RequestUri!.PathAndQuery,
        request.Content?.ReadAsStringAsync().GetAwaiter().GetResult(),
        request.Content?.Headers.ContentType?.ToString());

    private static void AssertObservedRequest(JsonElement expected, ObservedRequest actual)
    {
        Assert.Equal(expected.GetProperty("method").GetString(), actual.Method);
        Assert.Equal(ModernJellyfinPath(expected.GetProperty("pathAndQuery").GetString()!), actual.PathAndQuery);
        Assert.Equal(
            expected.TryGetProperty("body", out var body)
                ? body.GetString()
                : expected.TryGetProperty("requestBody", out var requestBody)
                    ? requestBody.GetString()
                    : null,
            actual.Body);
    }

    // What Allstarr sends Jellyfin for an app's request: the current credential name and, for an older user-scoped
    // route, the Jellyfin 12 shape (Users/u/Items/x becomes Items/x?userId=u).
    private static string ModernJellyfinPath(string path) =>
        "/" + JellyfinItemRoutes.Current(path.TrimStart('/').Replace("api_key=", "ApiKey=", StringComparison.Ordinal)
            .Replace("access_token=", "ApiKey=", StringComparison.Ordinal));

    private static HttpResponseMessage FixtureResponse(JsonElement fixture)
    {
        var content = fixture.TryGetProperty("responseBody", out var body)
            ? body.GetRawText()
            : fixture.GetProperty("rawBody").GetString()!;
        return new HttpResponseMessage((HttpStatusCode)fixture.GetProperty("status").GetInt32())
        {
            Content = new StringContent(
                content,
                Encoding.UTF8,
                fixture.GetProperty("contentType").GetString()!)
        };
    }

    private static string CanonicalJson(JsonElement value) =>
        JsonSerializer.Serialize(JsonSerializer.Deserialize<object>(value.GetRawText()));

    private sealed record ObservedRequest(
        string Method,
        string PathAndQuery,
        string? Body,
        string? ContentType = null);

    private sealed class FixedPlaylistMutationResolver(SubsonicPlaylistMutationRoute? route)
        : ISubsonicPlaylistMutationResolver
    {
        public Task<SubsonicPlaylistMutationRoute?> ResolveAsync(
            ProtocolExecutionContext context,
            string protocolId,
            CancellationToken cancellationToken = default)
        {
            return Task.FromResult(route);
        }
    }

    private sealed class FixedJellyfinPlaylistMutationResolver(JellyfinPlaylistMutationRoute? route)
        : IJellyfinPlaylistMutationResolver
    {
        public Task<JellyfinPlaylistMutationRoute?> ResolveAsync(
            ProtocolExecutionContext context,
            string protocolId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(route);
    }

    private sealed class RecordingInteractionAdapter : IJellyfinInteractionProtocolAdapter
    {
        private readonly JellyfinInteractionProtocolAdapter _inner = new();

        public ProtocolExecutionContext? LastContext { get; private set; }

        public bool CanRunOptionalUserWork(ProtocolExecutionContext? context)
        {
            LastContext = context;
            return _inner.CanRunOptionalUserWork(context);
        }

        public JellyfinProtocolResponse ShapeFavorite(string itemId, bool isFavorite) =>
            _inner.ShapeFavorite(itemId, isFavorite);

        public int ShapeCapabilitiesStatus(int upstreamStatusCode) =>
            _inner.ShapeCapabilitiesStatus(upstreamStatusCode);

        public JellyfinProtocolResponse ShapeInstantMix(IReadOnlyList<Dictionary<string, object?>> items) =>
            _inner.ShapeInstantMix(items);
    }

    private static HttpResponseMessage Json(int status, string body) => new((HttpStatusCode)status)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json")
    };

    // Allstarr asks Jellyfin for a listener's library as Items?userId=u and Items/{id}?userId=u, the shapes Jellyfin 10.11
    // and 12 both answer, whether the read is its own or a relay of an app's older /Users/u/Items request. Stubs written
    // for the older path match through this: it gives /Users/u/Items[/id] for the newer shape and the path unchanged
    // otherwise.
    private static string BackendRoute(HttpRequestMessage request) => BackendRoute(request.RequestUri!);

    private static string BackendRoute(Uri uri)
    {
        var path = uri.AbsolutePath;
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length is not (1 or 2) || segments[0] != "Items") return path;
        var query = QueryHelpers.ParseQuery(uri.Query);
        var user = query.FirstOrDefault(pair => pair.Key.Equals("userId", StringComparison.OrdinalIgnoreCase)).Value.ToString();
        if (string.IsNullOrEmpty(user)) return path;
        return segments.Length == 1 ? $"/Users/{user}/Items" : $"/Users/{user}/Items/{segments[1]}";
    }

    // The older user-scoped routes (Users/{id}/Items..., Views, FavoriteItems, PlayedItems and the like), which the
    // Jellyfin 12 API no longer has.
    private static bool IsLegacyUserRoute(string path)
    {
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Length >= 3 && segments[0].Equals("Users", StringComparison.OrdinalIgnoreCase) &&
               new[] { "Items", "Views", "GroupingOptions", "Suggestions", "Search", "FavoriteItems", "PlayedItems", "PlayingItems", "Images" }
                   .Contains(segments[2], StringComparer.OrdinalIgnoreCase);
    }

    private static bool IsItemLookup(HttpRequestMessage request, string itemId) =>
        request.RequestUri!.AbsolutePath == "/Items" &&
        QueryHelpers.ParseQuery(request.RequestUri.Query)["ids"] == itemId;

    private static HttpResponseMessage ItemLookup(string item) =>
        Json(
            StatusCodes.Status200OK,
            $$"""{"Items":[{{item}}],"TotalRecordCount":1,"StartIndex":0}""");

    private static RecommendationSourceItem SonicTrack(string id, double score, string title) => new(
        id,
        score,
        [new RecommendationSignal("sonic", score, "Similar sound")],
        new RecommendationTrackIdentity(Title: title, Artist: "Fixture Artist", BackendItemId: id));

    private static Action<IServiceCollection> SonicServices(
        IAudioMuseRecommendationClient audioMuse,
        bool selected = true)
    {
        var policies = new Mock<IIntelligencePolicyService>(MockBehavior.Strict);
        policies.Setup(service => service.GetAsync(
                It.IsAny<IntelligenceScope>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new IntelligencePolicyRecord
            {
                Enabled = true,
                EnabledProvidersJson = selected ? "[\"audiomuse-ai\"]" : "[]"
            });
        return services =>
        {
            services.AddSingleton<IStartupFilter, SonicPrincipalStartupFilter>();
            var providerPolicies = new Mock<IEffectiveProviderPolicyResolver>(MockBehavior.Strict);
            providerPolicies.Setup(item => item.ResolveForUserAsync(
                    Guid.Parse("018f1f6e-8e9c-77f5-9a79-3d8a494d60cd"), It.IsAny<CancellationToken>()))
                .ReturnsAsync((Guid user, CancellationToken _) => new EffectiveProviderPolicySnapshot(ImmutableDictionary<ProviderCapabilityKind, ImmutableArray<string>>.Empty,
                    ImmutableHashSet<string>.Empty, AudioQualityPolicy.DefaultStep, 0.07)
                { UserId = user });
            services.RemoveAll<IEffectiveProviderPolicyResolver>();
            services.AddSingleton(providerPolicies.Object);
            services.RemoveAll<IAudioMuseRecommendationClient>();
            services.AddSingleton(audioMuse);
            services.RemoveAll<IIntelligencePolicyService>();
            services.AddSingleton(policies.Object);
        };
    }

    private static void AddArtworkPrincipal(IServiceCollection services, string backendPrincipalId)
    {
        var userId = Guid.Parse("018f1f6e-8e9c-77f5-9a79-3d8a494d60cd");
        services.AddSingleton<IStartupFilter>(new ArtworkPrincipalStartupFilter(
            new AllstarrPrincipal(userId, "jellyfin", "primary", backendPrincipalId, "Fixture User", false)));
        var policies = new Mock<IEffectiveProviderPolicyResolver>(MockBehavior.Strict);
        policies.Setup(service => service.ResolveForUserAsync(userId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new EffectiveProviderPolicySnapshot(
                ImmutableDictionary<ProviderCapabilityKind, ImmutableArray<string>>.Empty,
                ImmutableHashSet<string>.Empty, AudioQualityPolicy.DefaultStep, 0.07)
            { UserId = userId });
        services.RemoveAll<IEffectiveProviderPolicyResolver>();
        services.AddSingleton(policies.Object);
    }

    private sealed class ArtworkPrincipalStartupFilter(AllstarrPrincipal principal) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, continuePipeline) =>
            {
                context.Items[BackendIdentityResolver.HttpContextPrincipalItemKey] = principal;
                await continuePipeline();
            });
            next(app);
        };
    }

    private sealed class SonicPrincipalStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use(async (context, continuePipeline) =>
            {
                var subsonic = context.Request.Path.StartsWithSegments("/rest");
                context.Items[BackendIdentityResolver.HttpContextPrincipalItemKey] = new AllstarrPrincipal(
                    Guid.Parse("018f1f6e-8e9c-77f5-9a79-3d8a494d60cd"),
                    subsonic ? "subsonic" : "jellyfin",
                    "primary",
                    subsonic ? "fixture" : "user-1",
                    "Fixture User",
                    false);
                await continuePipeline();
            });
            next(app);
        };
    }

    private static HttpResponseMessage SubsonicSonicBackend(HttpRequestMessage request)
    {
        if (request.RequestUri!.AbsolutePath == "/rest/ping.view")
            return Json(StatusCodes.Status200OK,
                """{"subsonic-response":{"status":"ok","version":"1.16.1"}}""");
        if (request.RequestUri.AbsolutePath != "/rest/getSong.view")
            throw new InvalidOperationException($"Unexpected upstream request: {request.RequestUri}");

        var query = QueryHelpers.ParseQuery(request.RequestUri.Query);
        var id = query["id"].ToString();
        var duration = id switch { "song-2" => 202, "song-1" => 101, "bridge" => 150, _ => 100 };
        if (query["f"] == "json")
            return Json(StatusCodes.Status200OK,
                JsonSerializer.Serialize(new Dictionary<string, object>
                {
                    ["subsonic-response"] = new
                    {
                        status = "ok",
                        version = "1.16.1",
                        song = new { id, title = id, artist = "Fixture Artist", isDir = false, type = "music", duration }
                    }
                }));

        XNamespace ns = "http://subsonic.org/restapi";
        var xml = new XDocument(new XElement(ns + "subsonic-response",
            new XAttribute("status", "ok"),
            new XAttribute("version", "1.16.1"),
            new XElement(ns + "song",
                new XAttribute("id", id),
                new XAttribute("title", id),
                new XAttribute("artist", "Fixture Artist"),
                new XAttribute("isDir", "false"),
                new XAttribute("type", "music"),
                new XAttribute("duration", duration))));
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(xml.ToString(), Encoding.UTF8, "application/xml")
        };
    }

    private static JsonDocument ReadFixture(string fileName)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "Fixtures", "Protocols", fileName);
        return JsonDocument.Parse(File.ReadAllText(path));
    }

    private sealed class ProtocolFactory : WebApplicationFactory<Program>
    {
        private readonly string _backend;
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;
        private readonly Action<IServiceCollection>? _configureServices;
        private readonly IReadOnlyDictionary<string, string?>? _configuration;
        private readonly SqliteTestDatabase _database;
        private readonly string _stateRoot;

        public ProtocolFactory(
            string backend,
            Func<HttpRequestMessage, HttpResponseMessage> responder,
            Action<IServiceCollection>? configureServices = null,
            IReadOnlyDictionary<string, string?>? configuration = null)
        {
            _database = Task.Run(() => SqliteTestDatabase.CreateConfiguredBackendAsync(backend)).GetAwaiter().GetResult();
            _stateRoot = _database.StorageOptions.DataDirectory;
            _backend = backend;
            _responder = responder;
            _configureServices = configureServices;
            _configuration = configuration;
        }

        protected override IHost CreateHost(IHostBuilder builder)
        {
            var host = base.CreateHost(builder);
            if (_backend == "Jellyfin")
                host.Services.GetRequiredService<JellyfinProxyService>().RememberServerId(
                    _configuration?.GetValueOrDefault("Identity:BackendInstanceId") ?? "primary", "fixture-server");
            return host;
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.UseSetting("Storage:DataDirectory", _stateRoot);
            builder.UseSetting("Backend:Type", _backend);
            builder.ConfigureAppConfiguration((_, configuration) =>
            {
                configuration.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["Backend:Type"] = _backend,
                    ["SpotifyApi:Enabled"] = "false",
                    ["SpotifyImport:Enabled"] = "false",
                    ["Extensions:Directory"] = Path.Combine(_stateRoot, "extensions"),
                    ["Cache:GenreDirectory"] = Path.Combine(_stateRoot, "genres"),
                    ["MULTI_PROVIDER_DISABLED_PROVIDERS"] = "applemusic,deezer,qobuz,spotify"
                });
                if (_configuration != null) configuration.AddInMemoryCollection(_configuration);
            });
            builder.ConfigureServices(services =>
            {
                services.AddSingleton<IStartupFilter, TestRateLimiterCleanup>();
                services.RemoveAll<allstarr.Core.Music.IProviderAudioVerifier>();
                services.AddSingleton<allstarr.Core.Music.IProviderAudioVerifier>(FixtureAudioVerifier.Instance);
                services.RemoveAll<IHostedService>();
                // Relay fixtures keep their unlinked storage state; linked cases supply explicit principals.
                services.RemoveAll<DurableStorageState>();
                services.AddSingleton(new DurableStorageState(_database.StorageOptions));
                services.RemoveAll<IHttpClientFactory>();
                services.RemoveAll<IApplicationCache>();
                services.AddSingleton<IApplicationCache, TestMemoryApplicationCache>();
                services.AddSingleton<IHttpClientFactory>(
                    new StubHttpClientFactory(new StubHttpMessageHandler(GuardOwnLibraryReads)));
                _configureServices?.Invoke(services);
            });
        }

        // Every request Allstarr sends Jellyfin, its own reads and relays of an app's request alike, must use the routes
        // the Jellyfin 12 API has. An app may still ask Allstarr for /Users/{id}/Items; the relay asks Jellyfin for
        // Items?userId= instead.
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _legacyOwnReads = new();

        private HttpResponseMessage GuardOwnLibraryReads(HttpRequestMessage request)
        {
            if (IsLegacyUserRoute(request.RequestUri!.AbsolutePath))
            {
                var incoming = new HttpContextAccessor().HttpContext?.Request.Path.Value ?? "";
                _legacyOwnReads.Enqueue($"{incoming} asked the media server for {request.RequestUri.AbsolutePath}");
                throw new InvalidOperationException(
                    $"Allstarr asked for {request.RequestUri.AbsolutePath}; use the Jellyfin 12 route (Items?userId=, UserViews?userId=, ...).");
            }
            return _responder(request);
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing && Directory.Exists(_database.StorageOptions.DataDirectory))
            {
                _database.ClearHostPool();
                _database.DisposeAsync().GetAwaiter().GetResult();
            }
            if (disposing && !_legacyOwnReads.IsEmpty)
            {
                var reads = string.Join("; ", _legacyOwnReads);
                _legacyOwnReads.Clear();
                throw new InvalidOperationException("Allstarr used the older user-scoped item routes: " + reads);
            }
        }
    }

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class StubHttpMessageHandler(
        Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken) => Task.FromResult(responder(request));
    }
}
