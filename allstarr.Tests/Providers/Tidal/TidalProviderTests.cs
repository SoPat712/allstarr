using System.Buffers.Binary;
using System.Buffers.Text;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using allstarr.Core.Capabilities;
using allstarr.Core.Providers.Spotify;
using allstarr.Core.Providers.Tidal;
using allstarr.Core.Storage;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Extensions.Logging.Abstractions;

namespace allstarr.Tests;

public sealed class TidalProviderTests
{
    private const string Cover = "11111111-2222-3333-4444-555555555555";

    private const string TrackJson = $$$"""
        {"id":101,"title":"Walk","version":"Remastered","duration":215,"trackNumber":3,"volumeNumber":1,
         "explicit":true,"isrc":"usab12100001","copyright":"(P) 2021 Example Records","audioQuality":"LOSSLESS",
         "mediaMetadata":{"tags":["LOSSLESS","HIRES_LOSSLESS"]},"replayGain":-7.5,"peak":0.98,
         "artists":[{"id":7,"name":"Guest Singer","type":"FEATURED"},{"id":5,"name":"Example Artist","type":"MAIN"}],
         "album":{"id":9001,"title":"Example Album","cover":"{{{Cover}}}","releaseDate":"2021-05-04"}}
        """;

    [Fact]
    public async Task SearchTracks_ReadsTheListenersCatalogWithIsrcArtworkExplicitAndQuality()
    {
        var upstream = new Upstream();
        upstream.Map("/v1/search/tracks", _ => Json($$$"""{"items":[{{{TrackJson}}}],"totalNumberOfItems":1}"""));
        var (catalog, _) = Create(upstream);
        var context = Context();

        var outcome = await catalog.SearchTracksAsync(context, new("Example Artist Walk", new(10)));
        var second = await catalog.SearchTracksAsync(context, new("Walk", new(10)));

        Assert.True(second.IsSuccess);
        var track = Assert.Single(outcome.RequireValue().Items);
        Assert.Equal(new ProviderExternalResourceId("tidal", ProviderResourceKind.Track, "101"), track.Id);
        Assert.Equal("Walk (Remastered)", track.Title);
        Assert.Equal(["Example Artist", "Guest Singer"], track.Artists.Select(artist => artist.Name));
        Assert.Equal("5", track.Artists[0].ArtistId!.Value);
        Assert.Equal("USAB12100001", track.Isrc);
        Assert.True(track.IsExplicit);
        Assert.Equal("9001", track.AlbumId!.Value);
        Assert.Equal(TimeSpan.FromSeconds(215), track.Duration);
        Assert.Equal(new Uri($"https://resources.tidal.com/images/11111111/2222/3333/4444/555555555555/1280x1280.jpg"),
            track.Artwork!.PublicUri);
        Assert.Equal("flac", track.Media!.Codec);
        Assert.Equal(24, track.Media.BitDepth);

        // One sign-in renewal serves both searches; every catalog call carries the token and the account's country.
        Assert.Equal(1, upstream.Count("/v1/oauth2/token"));
        var search = upstream.Requests.Where(item => item.Path == "/v1/search/tracks").ToArray();
        Assert.Equal(2, search.Length);
        Assert.All(search, item => Assert.Equal("Bearer access-1", item.Authorization));
        var query = QueryHelpers.ParseQuery(search[0].Query);
        Assert.Equal("Example Artist Walk", query["query"].ToString());
        Assert.Equal("10", query["limit"].ToString());
        Assert.Equal("NO", query["countryCode"].ToString());
        var form = QueryHelpers.ParseQuery(upstream.Requests.Single(item => item.Path == "/v1/oauth2/token").Body);
        Assert.Equal("refresh_token", form["grant_type"].ToString());
        Assert.Equal("fixture-refresh", form["refresh_token"].ToString());
        Assert.Equal(TidalCredential.WebPlayerClientId, form["client_id"].ToString());
    }

    [Fact]
    public async Task Catalog_RequiresAnAccountAndSendsNothingWithoutOne()
    {
        var upstream = new Upstream();
        var (catalog, streaming) = Create(upstream);

        var search = await catalog.SearchTracksAsync(Context(account: false), new("Walk", new(10)));
        var stream = await streaming.GetStreamLeaseAsync(Context(account: false), new(TrackId("101")));

        Assert.Equal(ProviderErrorKind.AccountNeedsConfiguration, search.Error?.Kind);
        Assert.Equal(ProviderErrorKind.AccountNeedsConfiguration, stream.Error?.Kind);
        Assert.Empty(upstream.Requests);
        Assert.Empty(await catalog.SearchSongsAsync("Walk"));
        Assert.Empty(upstream.Requests);
    }

    [Fact]
    public async Task Catalog_RenewsOnceWhenTidalRejectsTheAccessToken()
    {
        var upstream = new Upstream();
        var calls = 0;
        upstream.Map("/v1/tracks/101", request => ++calls == 1
            ? new HttpResponseMessage(HttpStatusCode.Unauthorized)
            : Json(TrackJson));
        var (catalog, _) = Create(upstream);

        var outcome = await catalog.GetTrackAsync(Context(), new(TrackId("101")));

        Assert.True(outcome.IsSuccess);
        Assert.Equal(2, upstream.Count("/v1/oauth2/token"));
        Assert.Equal(["Bearer access-1", "Bearer access-2"],
            upstream.Requests.Where(item => item.Path == "/v1/tracks/101").Select(item => item.Authorization!));
    }

    [Fact]
    public async Task Catalog_ReportsARevokedSignInAsUnauthorized()
    {
        var upstream = new Upstream { TokenStatus = HttpStatusCode.BadRequest };
        var (catalog, streaming) = Create(upstream);

        var outcome = await catalog.SearchTracksAsync(Context(), new("Walk", new(5)));
        var stream = await streaming.GetStreamLeaseAsync(Context(), new(TrackId("101")));

        Assert.Equal(ProviderErrorKind.Unauthorized, outcome.Error?.Kind);
        Assert.Equal(ProviderErrorKind.Unauthorized, stream.Error?.Kind);
        Assert.DoesNotContain(upstream.Requests, item => item.Path.StartsWith("/v1/search", StringComparison.Ordinal));
    }

    [Fact]
    public async Task AlbumAndIsrcLookups_PageTracksAndKeepOnlyExactIsrcMatches()
    {
        var upstream = new Upstream();
        upstream.Map("/v1/albums/9001", _ => Json($$$"""
            {"id":9001,"title":"Example Album","cover":"{{{Cover}}}","numberOfTracks":2,"releaseDate":"2021-05-04",
             "explicit":false,"type":"EP","upc":"0123456789012","artists":[{"id":5,"name":"Example Artist","type":"MAIN"}]}
            """));
        upstream.Map("/v1/albums/9001/tracks", request =>
        {
            var offset = QueryHelpers.ParseQuery(request.RequestUri!.Query)["offset"].ToString();
            return Json(offset == "0"
                ? """{"items":[{"id":102,"title":"Second","trackNumber":2,"artist":{"id":5,"name":"Example Artist"}},{"id":101,"title":"First","trackNumber":1,"artist":{"id":5,"name":"Example Artist"}}],"totalNumberOfItems":2}"""
                : """{"items":[],"totalNumberOfItems":2}""");
        });
        upstream.Map("/v1/tracks", _ => Json($$$"""
            {"items":[{"id":300,"title":"Walk","isrc":"USAB12100002","artist":{"id":5,"name":"Example Artist"}},{{{TrackJson}}}]}
            """));
        var (catalog, _) = Create(upstream);

        var album = (await catalog.GetAlbumAsync(Context(), new(new("tidal", ProviderResourceKind.Album, "9001")))).RequireValue();
        var isrc = await catalog.LookupByIsrcAsync(Context(), new("USAB12100001"));

        Assert.Equal("Example Album", album.Title);
        Assert.Equal("ep", album.ReleaseType);
        Assert.False(album.IsExplicit);
        Assert.Equal("0123456789012", album.Upc);
        Assert.Equal(["First", "Second"], album.Tracks.Select(track => track.Title));
        Assert.Equal(1, upstream.Count("/v1/albums/9001/tracks"));
        Assert.Equal("101", isrc.RequireValue().Id.Value);
        Assert.Equal("USAB12100001",
            QueryHelpers.ParseQuery(upstream.Requests.Single(item => item.Path == "/v1/tracks").Query)["isrc"].ToString());
    }

    [Theory]
    [InlineData(ProviderAudioQuality.Any, "HI_RES_LOSSLESS")]
    [InlineData(ProviderAudioQuality.HighResolution, "HI_RES_LOSSLESS")]
    [InlineData(ProviderAudioQuality.Lossless, "LOSSLESS")]
    [InlineData(ProviderAudioQuality.Lossy, "HIGH")]
    [InlineData(ProviderAudioQuality.DataSaver, "LOW")]
    public void StreamTier_FollowsTheRequestWithinTheHouseholdCeiling(ProviderAudioQuality requested, string expected)
    {
        Assert.Equal(expected, TidalStreamingCapabilityAdapter.Tier(requested,
            new(ProviderAudioQuality.Any, ProviderAudioQuality.HighResolution, false)));
        Assert.Equal(requested is ProviderAudioQuality.Lossy or ProviderAudioQuality.DataSaver ? expected : "LOSSLESS",
            TidalStreamingCapabilityAdapter.Tier(requested, new(ProviderAudioQuality.Any, ProviderAudioQuality.Lossless, false)));
    }

    [Fact]
    public async Task StreamLease_LosslessFileKeepsRealByteRanges()
    {
        var upstream = new Upstream();
        upstream.Map("/v1/tracks/101/playbackinfopostpaywall", _ => Json(Playback("LOSSLESS", "application/vnd.tidal.bts",
            """{"mimeType":"audio/flac","codecs":"flac","encryptionType":"NONE","urls":["https://media.example.test/track.flac?token=signed"]}""",
            16, 44100)));
        upstream.Map("/track.flac", request =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent) { Content = new ByteArrayContent([1, 2, 3, 4]) };
            response.Content.Headers.ContentType = new("audio/flac");
            response.Content.Headers.ContentRange = new(100, 103, 9000);
            return response;
        });
        var (_, streaming) = Create(upstream);

        var outcome = await streaming.GetStreamLeaseAsync(Context(), new(TrackId("101"), ProviderAudioQuality.Lossless));

        var lease = outcome.RequireValue();
        Assert.True(lease.SupportsByteRanges);
        Assert.True(lease.SupportsSeeking);
        Assert.Equal("audio/flac", lease.Media.MimeType);
        Assert.Equal(16, lease.Media.BitDepth);
        Assert.Equal(44100, lease.Media.SampleRate);
        Assert.Null(lease.QualityDowngradeReason);
        Assert.DoesNotContain("signed", lease.ToString(), StringComparison.Ordinal);
        var info = QueryHelpers.ParseQuery(upstream.Requests.Single(item => item.Path.EndsWith("playbackinfopostpaywall", StringComparison.Ordinal)).Query);
        Assert.Equal("LOSSLESS", info["audioquality"].ToString());
        Assert.Equal("FULL", info["assetpresentation"].ToString());

        using var request = new HttpRequestMessage(HttpMethod.Get, lease.ProtectedSourceUri);
        request.Headers.Range = new RangeHeaderValue(100, 103);
        using var response = await lease.ProtectedResponseFactory!(request, CancellationToken.None);
        Assert.Equal(HttpStatusCode.PartialContent, response.StatusCode);
        Assert.Equal("bytes=100-103", upstream.Requests.Single(item => item.Path == "/track.flac").Range);
        Assert.Null(upstream.Requests.Single(item => item.Path == "/track.flac").Authorization);
    }

    [Fact]
    public async Task StreamLease_HiResDashIsRelayedAsOneFragmentedMp4WithItsLengthFilledIn()
    {
        var upstream = new Upstream();
        upstream.Map("/v1/tracks/101/playbackinfopostpaywall", _ => Json(Playback("HI_RES_LOSSLESS", "application/dash+xml", """
            <?xml version="1.0" encoding="UTF-8"?>
            <MPD xmlns="urn:mpeg:dash:schema:mpd:2011" mediaPresentationDuration="PT2.0S">
              <Period><AdaptationSet mimeType="audio/mp4" contentType="audio">
                <Representation id="FLAC,96000,24" codecs="flac" bandwidth="3000000" audioSamplingRate="96000">
                  <SegmentTemplate timescale="96000" initialization="https://media.example.test/hires/0.mp4?token=signed"
                      media="https://media.example.test/hires/$Number$.mp4?token=signed" startNumber="1">
                    <SegmentTimeline><S d="96000" r="1"/></SegmentTimeline>
                  </SegmentTemplate>
                </Representation>
              </AdaptationSet></Period>
            </MPD>
            """, 24, 96000)));
        var initialization = Initialization();
        upstream.Map("/hires/0.mp4", _ => Bytes(initialization));
        upstream.Map("/hires/1.mp4", _ => Bytes([10, 11, 12]));
        upstream.Map("/hires/2.mp4", _ => Bytes([20, 21]));
        var (_, streaming) = Create(upstream);

        var lease = (await streaming.GetStreamLeaseAsync(Context(), new(TrackId("101")))).RequireValue();

        Assert.False(lease.SupportsByteRanges);
        Assert.Equal(("audio/mp4", "mp4", "flac", (int?)24, (int?)96000),
            (lease.Media.MimeType, lease.Media.Container, lease.Media.Codec, lease.Media.BitDepth, lease.Media.SampleRate));
        Assert.DoesNotContain(upstream.Requests, item => item.Path.StartsWith("/hires/", StringComparison.Ordinal));

        using var request = new HttpRequestMessage(HttpMethod.Get, lease.ProtectedSourceUri);
        using var response = await lease.ProtectedResponseFactory!(request, CancellationToken.None);
        var body = await response.Content.ReadAsByteArrayAsync();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("audio/mp4", response.Content.Headers.ContentType?.MediaType);
        Assert.Equal(initialization.Length + 5, body.Length);
        Assert.Equal(new byte[] { 10, 11, 12, 20, 21 }, body[initialization.Length..]);
        Assert.Equal(2000u, BinaryPrimitives.ReadUInt32BigEndian(body.AsSpan(32, 4)));
        Assert.Equal(["/hires/0.mp4", "/hires/1.mp4", "/hires/2.mp4"],
            upstream.Requests.Where(item => item.Path.StartsWith("/hires/", StringComparison.Ordinal)).Select(item => item.Path));
    }

    [Theory]
    [InlineData("PREVIEW", "NONE")]
    [InlineData("FULL", "OLD_AES")]
    public async Task StreamLease_RefusesPreviewsAndEncryptedFiles(string presentation, string encryption)
    {
        var upstream = new Upstream();
        upstream.Map("/v1/tracks/101/playbackinfopostpaywall", _ => Json(Playback("LOSSLESS", "application/vnd.tidal.bts",
            $$$"""{"mimeType":"audio/flac","codecs":"flac","encryptionType":"{{{encryption}}}","urls":["https://media.example.test/a.flac"]}""",
            16, 44100, presentation)));
        var (_, streaming) = Create(upstream);

        var outcome = await streaming.GetStreamLeaseAsync(Context(), new(TrackId("101")));

        Assert.Equal(ProviderErrorKind.IncompatibleMedia, outcome.Error?.Kind);
    }

    [Fact]
    public async Task StreamLease_ExplainsAHiResRequestAnsweredInCdQuality()
    {
        var upstream = new Upstream();
        upstream.Map("/v1/tracks/101/playbackinfopostpaywall", _ => Json(Playback("LOSSLESS", "application/vnd.tidal.bts",
            """{"mimeType":"audio/flac","codecs":"flac","encryptionType":"NONE","urls":["https://media.example.test/a.flac"]}""", 16, 44100)));
        var (_, streaming) = Create(upstream);

        var lease = (await streaming.GetStreamLeaseAsync(Context(), new(TrackId("101"), ProviderAudioQuality.HighResolution))).RequireValue();

        Assert.Equal("Tidal has this recording in CD quality only.", lease.QualityDowngradeReason);
    }

    [Fact]
    public async Task SignIn_ExchangesTheRedirectWithThisUsersVerifierAndStoresOnlyTheRefreshToken()
    {
        var upstream = new Upstream();
        var auth = new TidalAuthClient(upstream.Client());
        var signIn = new TidalSignIn(auth);
        var user = Guid.CreateVersion7();

        var address = new Uri(signIn.Start(user, null));
        var authorize = QueryHelpers.ParseQuery(address.Query);
        var stranger = await signIn.CompleteAsync(Guid.CreateVersion7(), Secret("https://tidal.com/login/auth?code=fixture-code"), CancellationToken.None);
        var result = await signIn.CompleteAsync(user, Secret("https://tidal.com/login/auth?code=fixture-code&lang=en"), CancellationToken.None);
        var replay = await signIn.CompleteAsync(user, Secret("https://tidal.com/login/auth?code=fixture-code"), CancellationToken.None);

        Assert.Equal("login.tidal.com", address.Host);
        Assert.Equal(TidalCredential.WebPlayerClientId, authorize["client_id"].ToString());
        Assert.Equal("S256", authorize["code_challenge_method"].ToString());
        Assert.NotNull(stranger.Error);
        Assert.Null(result.Error);
        Assert.NotNull(replay.Error);
        var exchange = QueryHelpers.ParseQuery(Assert.Single(upstream.Requests, item => item.Path == "/v1/oauth2/token").Body);
        Assert.Equal("authorization_code", exchange["grant_type"].ToString());
        Assert.Equal("fixture-code", exchange["code"].ToString());
        Assert.Equal(authorize["code_challenge"].ToString(),
            Base64Url.EncodeToString(SHA256.HashData(Encoding.ASCII.GetBytes(exchange["code_verifier"].ToString()))));
        using var stored = JsonDocument.Parse(result.Secret!);
        Assert.Equal("issued-refresh", stored.RootElement.GetProperty("refreshToken").GetString());
        Assert.Equal("NO", stored.RootElement.GetProperty("countryCode").GetString());
        Assert.False(stored.RootElement.TryGetProperty("clientId", out _));
        Assert.DoesNotContain("access-", Encoding.UTF8.GetString(result.Secret!), StringComparison.Ordinal);
    }

    [Fact]
    public async Task SignIn_ChecksAPastedRefreshTokenAndRejectsOneTidalRefuses()
    {
        var accepted = new Upstream();
        var refused = new Upstream { TokenStatus = HttpStatusCode.Unauthorized };

        var ok = await new TidalSignIn(new TidalAuthClient(accepted.Client()))
            .CompleteAsync(Guid.CreateVersion7(), Secret("fixture-refresh", "OtherClient123"), CancellationToken.None);
        var bad = await new TidalSignIn(new TidalAuthClient(refused.Client()))
            .CompleteAsync(Guid.CreateVersion7(), Secret("fixture-refresh"), CancellationToken.None);
        var error = await new TidalSignIn(new TidalAuthClient(accepted.Client()))
            .CompleteAsync(Guid.CreateVersion7(), Secret("https://tidal.com/login/auth?error=access_denied"), CancellationToken.None);

        using var stored = JsonDocument.Parse(ok.Secret!);
        // A renewal that returns a new refresh token replaces the pasted one.
        Assert.Equal("issued-refresh", stored.RootElement.GetProperty("refreshToken").GetString());
        Assert.Equal("OtherClient123", stored.RootElement.GetProperty("clientId").GetString());
        Assert.Equal("OtherClient123", QueryHelpers.ParseQuery(accepted.Requests[0].Body)["client_id"].ToString());
        Assert.Null(bad.Secret);
        Assert.Contains("did not accept", bad.Error, StringComparison.Ordinal);
        Assert.DoesNotContain("fixture-refresh", bad.Error, StringComparison.Ordinal);
        Assert.Equal("Tidal refused the sign-in. Start it again from the sign-in link.", error.Error);
    }

    [Fact]
    public void DashManifest_ExpandsPaddedTemplatesAndRefusesDocumentTypes()
    {
        var manifest = TidalDashManifest.Parse("""
            <MPD xmlns="urn:mpeg:dash:schema:mpd:2011" mediaPresentationDuration="PT1M0.5S">
              <Period><AdaptationSet mimeType="audio/mp4"><Representation codecs="flac">
                <SegmentTemplate timescale="44100" initialization="https://media.example.test/i.mp4"
                    media="https://media.example.test/$Number%03d$.mp4" startNumber="0">
                  <SegmentTimeline><S d="88200"/><S d="44100" r="2"/></SegmentTimeline>
                </SegmentTemplate>
              </Representation></AdaptationSet></Period>
            </MPD>
            """);

        Assert.Equal("flac", manifest.Codecs);
        Assert.Equal(5.0, manifest.DurationSeconds);
        Assert.Equal(["https://media.example.test/i.mp4", "https://media.example.test/000.mp4", "https://media.example.test/001.mp4",
            "https://media.example.test/002.mp4", "https://media.example.test/003.mp4"], manifest.Urls);
        Assert.ThrowsAny<Exception>(() => TidalDashManifest.Parse(
            """<?xml version="1.0"?><!DOCTYPE MPD [<!ENTITY x "y">]><MPD><Period/></MPD>"""));
    }

    [Fact]
    public void Registration_IsAValidBuiltInWithOneEncryptedSignInSetting()
    {
        var upstream = new Upstream();
        var (catalog, streaming) = Create(upstream);
        var registry = new ProviderRegistry([TidalProviderRegistration.CreateRegistration(catalog, streaming)]);

        var descriptor = registry.GetRequired("tidal");
        Assert.Equal(ProviderOrigin.BuiltIn, descriptor.Origin);
        Assert.All(descriptor.Capabilities, capability => Assert.Equal(ProviderAccountRequirement.Required, capability.AccountRequirement));
        Assert.Equal([ProviderCapabilityKind.Metadata, ProviderCapabilityKind.Streaming],
            descriptor.Capabilities.Select(capability => capability.Capability).Order());
        Assert.Equal(["refreshToken"], descriptor.Permissions.SecretSettingKeys);
        Assert.Same(streaming, registry.GetRequiredCapability<IProviderStreamingCapability>("tidal", ProviderCapabilityKind.Streaming));
        Assert.Equal("{}", ProviderAccountSettings.Project(descriptor, Encoding.UTF8.GetBytes("""{"refreshToken":"x","userId":"1"}""")));
    }

    private static (TidalProvider Catalog, TidalStreamingCapabilityAdapter Streaming) Create(Upstream upstream)
    {
        var http = upstream.Client();
        var auth = new TidalAuthClient(http);
        var secrets = new Secrets();
        return (new TidalProvider(http, auth, secrets, NullLogger<TidalProvider>.Instance),
            new TidalStreamingCapabilityAdapter(http, http, auth, secrets));
    }

    private static readonly Guid FixtureUser = Guid.Parse("00000000-0000-7000-8000-000000000001");
    private static readonly Guid FixtureAccount = Guid.Parse("00000000-0000-7000-8000-000000000002");

    private static ProviderExecutionContext Context(bool account = true) =>
        new(new(ProviderActorKind.User, FixtureUser, new("jellyfin", "primary", "fixture")), "tidal",
            account ? new ProviderAccountContext(FixtureAccount, "tidal", ProviderAccountScope.Personal, 1,
                ownerUserId: FixtureUser, secretReferenceId: Guid.CreateVersion7()) : null,
            new(new(ProviderAudioQuality.Any, ProviderAudioQuality.HighResolution, false), ProviderExplicitContentPolicy.Allow,
                false, false, false, ["tidal"]), "search", "fixture", DateTimeOffset.UtcNow.AddMinutes(1), CancellationToken.None);

    private static ProviderExternalResourceId TrackId(string value) => new("tidal", ProviderResourceKind.Track, value);

    private static byte[] Secret(string value, string? clientId = null) =>
        JsonSerializer.SerializeToUtf8Bytes(clientId == null
            ? new Dictionary<string, string> { ["refreshToken"] = value }
            : new Dictionary<string, string> { ["refreshToken"] = value, ["clientId"] = clientId });

    private static string Playback(string quality, string manifestType, string manifest, int bitDepth, int sampleRate,
        string presentation = "FULL") => JsonSerializer.Serialize(new
        {
            trackId = 101,
            assetPresentation = presentation,
            audioMode = "STEREO",
            audioQuality = quality,
            manifestMimeType = manifestType,
            manifest = Convert.ToBase64String(Encoding.UTF8.GetBytes(manifest)),
            bitDepth,
            sampleRate
        });

    // moov > mvhd (timescale 1000), trak > tkhd, mdia > mdhd (timescale 96000), all with zero durations.
    private static byte[] Initialization() => Box("moov",
        FullBox("mvhd", 1000, 100),
        Box("trak", FullBox("tkhd", null, 84), Box("mdia", FullBox("mdhd", 96000, 24))));

    private static byte[] Box(string type, params byte[][] children)
    {
        var body = children.SelectMany(child => child).ToArray();
        var box = new byte[8 + body.Length];
        BinaryPrimitives.WriteUInt32BigEndian(box, (uint)box.Length);
        Encoding.ASCII.GetBytes(type).CopyTo(box, 4);
        body.CopyTo(box, 8);
        return box;
    }

    private static byte[] FullBox(string type, uint? timescale, int length)
    {
        var content = new byte[length];
        if (timescale is { } scale) BinaryPrimitives.WriteUInt32BigEndian(content.AsSpan(12, 4), scale);
        return Box(type, content);
    }

    private static HttpResponseMessage Json(string body) =>
        new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Bytes(byte[] body)
    {
        var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };
        response.Content.Headers.ContentType = new("audio/mp4");
        return response;
    }

    private sealed record Seen(string Path, string Query, string? Authorization, string? Range, string Body);

    private sealed class Upstream : HttpMessageHandler
    {
        private readonly Dictionary<string, Func<HttpRequestMessage, HttpResponseMessage>> _routes = new(StringComparer.Ordinal);
        private int _tokens;
        public List<Seen> Requests { get; } = [];
        public HttpStatusCode TokenStatus { get; init; } = HttpStatusCode.OK;

        public void Map(string path, Func<HttpRequestMessage, HttpResponseMessage> respond) => _routes[path] = respond;
        public int Count(string path) => Requests.Count(item => item.Path == path);
        public HttpClient Client() => new(this, disposeHandler: false);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var body = request.Content == null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            lock (Requests)
                Requests.Add(new(request.RequestUri!.AbsolutePath, request.RequestUri.Query,
                    request.Headers.Authorization?.ToString(), request.Headers.Range?.ToString(), body));
            if (request.RequestUri.AbsolutePath == "/v1/oauth2/token")
            {
                if (TokenStatus != HttpStatusCode.OK)
                    return new HttpResponseMessage(TokenStatus) { Content = new StringContent("""{"error":"invalid_grant"}""") };
                var number = Interlocked.Increment(ref _tokens);
                return Json($$$"""
                    {"access_token":"access-{{{number}}}","refresh_token":"issued-refresh","expires_in":86400,
                     "user":{"userId":424242,"countryCode":"NO"}}
                    """);
            }
            return _routes.TryGetValue(request.RequestUri.AbsolutePath, out var respond)
                ? respond(request)
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        }
    }

    private sealed class Secrets : IProviderAccountSecretAccessor
    {
        public Task<T> UseAsync<T>(ProviderAccountContext account, Func<ReadOnlyMemory<byte>, Task<T>> operation,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return operation(JsonSerializer.SerializeToUtf8Bytes(new { refreshToken = "fixture-refresh" }));
        }
    }
}
