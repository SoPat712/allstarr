using System.Net;
using System.Text;
using System.Text.Json;
using allstarr.Core.Capabilities;
using allstarr.Core.Providers.AppleMusicKit;
using allstarr.Core.Providers.Spotify;
using allstarr.Core.Storage;

namespace allstarr.Tests;

public sealed class AppleMusicClientTests
{
    [Fact]
    public async Task Shared_account_reads_use_the_selected_secret_for_each_listener()
    {
        var secrets = new SelectedSecrets();
        using var http = new HttpClient(new AppleProviderTestFactory.Handler(request =>
        {
            Assert.Equal("media-user-token=fixture-user", request.Headers.GetValues("Cookie").Single());
            return Json("{\"data\":[]}");
        }));
        var client = AppleProviderTestFactory.Client(http, secrets);
        var account = new ProviderAccountContext(Guid.NewGuid(), "apple-musickit", ProviderAccountScope.Shared,
            1, secretReferenceId: Guid.NewGuid());
        foreach (var listener in new[] { Guid.NewGuid(), Guid.NewGuid() })
        {
            var context = new ProviderExecutionContext(new(ProviderActorKind.User, listener, new("jellyfin", "backend", "fixture")), "apple-musickit", account,
                new(new(ProviderAudioQuality.Any, ProviderAudioQuality.HighResolution, true),
                    ProviderExplicitContentPolicy.Allow, true, true, true, ["apple-musickit"]),
                "account-read", "fixture", DateTimeOffset.UtcNow.AddMinutes(1), default);
            Assert.True((await new AppleMusicKitPlaylistCapabilityAdapter(client, http)
                .GetUserPlaylistsAsync(context, new(new()))).IsSuccess);
            Assert.Null(AppleMusicClient.Validate(context, personal: true));
        }
        Assert.Equal(2, secrets.Reads.Count);
    }

    [Fact]
    public async Task Public_catalog_and_playlist_never_resolve_or_send_personal_credentials()
    {
        var secrets = new SelectedSecrets();
        var calls = new List<string>();
        using var http = new HttpClient(new AppleProviderTestFactory.Handler(request =>
        {
            calls.Add(request.RequestUri!.AbsolutePath);
            Assert.False(request.Headers.Contains("Cookie"));
            Assert.False(request.Headers.Contains("Music-User-Token"));
            return Json(request.RequestUri.AbsolutePath.EndsWith("/tracks", StringComparison.Ordinal)
                ? """{"data":[{"id":"101","attributes":{"name":"Track","artistName":"Artist"}}]}"""
                : """{"data":[{"id":"pl.public","attributes":{"name":"Playlist","description":""}}]}""");
        }));
        var client = AppleProviderTestFactory.Client(http, secrets);
        var playlist = new AppleMusicKitPlaylistCapabilityAdapter(client, http);
        var result = await playlist.GetPlaylistTracksAsync(Public(), new(new("apple-musickit", ProviderResourceKind.Playlist, "pl.public"), new()));
        Assert.True(result.IsSuccess, result.Error?.Code);
        Assert.Single(result.RequireValue().Tracks.Items);
        Assert.Equal(2, calls.Count);
        Assert.Empty(secrets.Reads);
        var privateResult = await playlist.GetUserPlaylistsAsync(Public(), new(new()));
        Assert.Equal(ProviderErrorKind.Forbidden, privateResult.Error!.Kind);
        Assert.Equal(2, calls.Count);
    }

    [Fact]
    public async Task Concurrent_personal_reads_use_the_exact_accounts_and_never_reuse_a_token()
    {
        var first = Personal();
        var second = Personal();
        var secrets = new SelectedSecrets();
        secrets.Values[first.Account!.AccountId] = "first-selected-token";
        secrets.Values[second.Account!.AccountId] = "second-selected-token";
        var received = new System.Collections.Concurrent.ConcurrentBag<string>();
        using var http = new HttpClient(new AppleProviderTestFactory.Handler(request =>
        {
            received.Add(request.Headers.GetValues("Cookie").Single());
            Assert.Equal("https://music.apple.com", request.Headers.GetValues("Origin").Single());
            return Json("{\"data\":[]}");
        }));
        var client = AppleProviderTestFactory.Client(http, secrets);
        var playlist = new AppleMusicKitPlaylistCapabilityAdapter(client, http);
        var result = await Task.WhenAll(playlist.GetUserPlaylistsAsync(first, new(new())), playlist.GetUserPlaylistsAsync(second, new(new())));
        Assert.All(result, value => Assert.True(value.IsSuccess));
        Assert.Equal(new[] { "media-user-token=first-selected-token", "media-user-token=second-selected-token" }, received.Order());
        Assert.Equal(2, secrets.Reads.Count);
    }

    [Fact]
    public async Task Unauthorized_refreshes_the_public_bearer_once_without_switching_personal_accounts()
    {
        var scripts = 0;
        var first = AppleProviderTestFactory.Bearer;
        var next = first[..first.LastIndexOf('.')] + ".bmV3";
        using var web = new HttpClient(new AppleProviderTestFactory.Handler(request => JsonText(request.RequestUri!.AbsolutePath == "/"
            ? "<script src=\"/assets/index-test.js\"></script>"
            : $"\"{(Interlocked.Increment(ref scripts) == 1 ? first : next)}\"")));
        var authorizations = new List<string>();
        using var http = new HttpClient(new AppleProviderTestFactory.Handler(request =>
        {
            authorizations.Add(request.Headers.Authorization!.Parameter!);
            Assert.Equal("media-user-token=fixture-user", request.Headers.GetValues("Cookie").Single());
            return authorizations.Count == 1 ? new(HttpStatusCode.Unauthorized) : Json("{\"data\":[]}");
        }));
        var secrets = new SelectedSecrets();
        var client = new AppleMusicClient(http, new(web), secrets);
        var playlist = new AppleMusicKitPlaylistCapabilityAdapter(client, http);
        Assert.True((await playlist.GetUserPlaylistsAsync(Personal(), new(new()))).IsSuccess);
        Assert.Equal(new[] { first, next }, authorizations);
        Assert.Equal(2, scripts);
        Assert.Single(secrets.Reads);
    }

    [Fact]
    public async Task Http_client_timeout_is_a_transient_failure_not_a_cancellation()
    {
        using var http = new HttpClient(new AppleProviderTestFactory.Handler(_ =>
            throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout.", new TimeoutException())));
        var client = AppleProviderTestFactory.Client(http, new SelectedSecrets());
        var playlist = new AppleMusicKitPlaylistCapabilityAdapter(client, http);

        var result = await playlist.GetPlaylistTracksAsync(Public(), new(new("apple-musickit", ProviderResourceKind.Playlist, "pl.public"), new()));

        Assert.False(result.IsSuccess);
        Assert.Equal(ProviderErrorKind.TransientFailure, result.Error!.Kind);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"DeveloperToken\":\"obsolete\"}")]
    [InlineData("{\"MusicUserToken\":\"injected;cookie\",\"Storefront\":\"us\"}")]
    [InlineData("{\"MusicUserToken\":\"valid\",\"Storefront\":\"usa\"}")]
    public async Task Missing_or_invalid_selected_credentials_fail_before_network(string value)
    {
        var secrets = new SelectedSecrets { Raw = value };
        var client = AppleProviderTestFactory.Client(secrets: secrets);
        var result = await client.ResolveCatalogTrackAsync(Personal(), "101");
        Assert.Equal(ProviderErrorKind.AccountNeedsConfiguration, result.Error!.Kind);
    }

    [Fact]
    public async Task Sidecar_transport_scopes_revision_and_rechecks_revocation_without_retaining_headers()
    {
        var secrets = new SelectedSecrets();
        var client = AppleProviderTestFactory.Client(secrets: secrets);
        var context = Personal();
        var receivedScopes = new List<string>();
        using var transport = new HttpClient(new AppleProviderTestFactory.Handler(request =>
        {
            Assert.Equal("fixture-user", request.Headers.GetValues("Music-User-Token").Single());
            Assert.Equal("us", request.Headers.GetValues("X-Apple-Storefront").Single());
            receivedScopes.Add(request.Headers.GetValues("X-Allstarr-Account-Context").Single());
            return new(HttpStatusCode.OK);
        }));
        using var first = new HttpRequestMessage(HttpMethod.Get, "https://gateway.test/api/download/101");
        using var response = await client.SendSidecarAsync(context, transport, first, default);
        Assert.False(first.Headers.Contains("Music-User-Token"));
        Assert.False(first.Headers.Contains("X-Allstarr-Account-Context"));
        var revision = Personal(context.Account!.AccountId, context.Actor.UserId, 2);
        using var second = new HttpRequestMessage(HttpMethod.Get, first.RequestUri);
        using var response2 = await client.SendSidecarAsync(revision, transport, second, default);
        Assert.NotEqual(receivedScopes[0], receivedScopes[1]);
        Assert.All(receivedScopes, value => Assert.Matches("^[0-9a-f]{64}$", value));
        secrets.Revoked = true;
        using var revoked = new HttpRequestMessage(HttpMethod.Get, first.RequestUri);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => client.SendSidecarAsync(context, transport, revoked, default));
        Assert.Equal(2, receivedScopes.Count);
    }

    [Fact]
    public async Task Web_token_failure_is_safe_and_exposed_for_account_status()
    {
        using var web = new HttpClient(new AppleProviderTestFactory.Handler(_ => new(HttpStatusCode.ServiceUnavailable)
        { Content = new StringContent("private-upstream-body") }));
        var tokens = new AppleWebTokenProvider(web);
        var client = new AppleMusicClient(new HttpClient(), tokens, new SelectedSecrets());
        var outcome = await new AppleMusicKitPlaylistCapabilityAdapter(client, new HttpClient()).GetUserPlaylistsAsync(Personal(), new(new()));
        Assert.Equal("apple-web-token-unavailable", outcome.Error!.Code);
        Assert.Equal(outcome.Error.Code, tokens.FailureCode);
        Assert.Contains("Retry", outcome.Error.SafeMessage);
        Assert.DoesNotContain("private-upstream-body", outcome.Error.ToString());
    }

    [Fact]
    public async Task Catalog_reads_use_the_account_storefront_without_leasing_the_secret()
    {
        var secrets = new SelectedSecrets();
        var paths = new System.Collections.Concurrent.ConcurrentBag<string>();
        using var http = new HttpClient(new AppleProviderTestFactory.Handler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            paths.Add(path);
            Assert.False(request.Headers.Contains("Cookie"));
            return Json(path.EndsWith("/search", StringComparison.Ordinal)
                ? """{"results":{"songs":{"data":[]},"playlists":{"data":[]}}}"""
                : path.EndsWith("/tracks", StringComparison.Ordinal)
                    ? """{"data":[]}"""
                    : path.Contains("/playlists/", StringComparison.Ordinal)
                        ? """{"data":[{"id":"pl.public","attributes":{"name":"Playlist","description":""}}]}"""
                        : """{"data":[{"id":"101","attributes":{"name":"Track","artistName":"Artist"}}]}""");
        }));
        var client = AppleProviderTestFactory.Client(http, secrets, new Storefronts(" GB "));
        var metadata = new AppleMusicKitMetadataCapabilityAdapter(client);
        var playlist = new AppleMusicKitPlaylistCapabilityAdapter(client, http);
        var account = Personal();

        Assert.True((await metadata.SearchTracksAsync(account, new("query", new(5)))).IsSuccess);
        Assert.True((await metadata.LookupByIsrcAsync(account, new("USAT21234567"))).IsSuccess);
        Assert.True((await metadata.GetTrackAsync(account, new(new("apple-musickit", ProviderResourceKind.Track, "101")))).IsSuccess);
        Assert.True((await playlist.GetPlaylistTracksAsync(account,
            new(new("apple-musickit", ProviderResourceKind.Playlist, "pl.public"), new()))).IsSuccess);
        Assert.True((await playlist.SearchPlaylistsAsync(Public(), new("query", new(5)))).IsSuccess);

        Assert.Empty(secrets.Reads);
        Assert.Equal(5, paths.Count(path => path.StartsWith("/v1/catalog/gb/", StringComparison.Ordinal)));
        Assert.Equal(["/v1/catalog/us/search"], paths.Where(path => !path.StartsWith("/v1/catalog/gb/", StringComparison.Ordinal)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("usa")]
    [InlineData("g1")]
    public async Task Missing_or_invalid_storefront_setting_uses_the_default(string? storefront)
    {
        var paths = new List<string>();
        using var http = new HttpClient(new AppleProviderTestFactory.Handler(request =>
        {
            paths.Add(request.RequestUri!.AbsolutePath);
            return Json("""{"results":{"songs":{"data":[]}}}""");
        }));
        var metadata = new AppleMusicKitMetadataCapabilityAdapter(
            AppleProviderTestFactory.Client(http, new SelectedSecrets(), new Storefronts(storefront)));
        Assert.True((await metadata.SearchTracksAsync(Personal(), new("query", new(5)))).IsSuccess);
        Assert.Equal(["/v1/catalog/us/search"], paths);
    }

    [Fact]
    public async Task Catalog_and_personal_unauthorized_keep_their_own_failure()
    {
        var secrets = new SelectedSecrets();
        using var http = new HttpClient(new AppleProviderTestFactory.Handler(_ => new(HttpStatusCode.Unauthorized)));
        var client = AppleProviderTestFactory.Client(http, secrets, new Storefronts("gb"));
        var account = Personal();

        var catalog = await new AppleMusicKitMetadataCapabilityAdapter(client).SearchTracksAsync(account, new("query", new(5)));
        Assert.Equal("apple-web-token-unavailable", catalog.Error!.Code);
        Assert.Empty(secrets.Reads);

        var personal = await new AppleMusicKitPlaylistCapabilityAdapter(client, http).GetUserPlaylistsAsync(account, new(new()));
        Assert.Equal(ProviderErrorKind.AccountNeedsReauthentication, personal.Error!.Kind);
        Assert.Single(secrets.Reads);
    }

    [Theory]
    [InlineData(20, 20)]
    [InlineData(null, 30)]
    public async Task Rate_limit_holds_every_request_back_until_apples_wait_has_passed(int? retryAfterSeconds, int expectedSeconds)
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var limited = true;
        var calls = 0;
        using var http = new HttpClient(new AppleProviderTestFactory.Handler(_ =>
        {
            calls++;
            if (!limited) return Json("""{"results":{"songs":{"data":[]}}}""");
            var response = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            if (retryAfterSeconds is { } seconds) response.Headers.RetryAfter = new(TimeSpan.FromSeconds(seconds));
            return response;
        }));
        var metadata = new AppleMusicKitMetadataCapabilityAdapter(AppleProviderTestFactory.Client(http, time: clock));

        var first = await metadata.SearchTracksAsync(Public(), new("Song", new(5)));
        Assert.Equal(ProviderErrorKind.RateLimited, first.Error!.Kind);
        Assert.Equal(TimeSpan.FromSeconds(expectedSeconds), first.Error.RetryAfter);

        limited = false;
        clock.Advance(TimeSpan.FromSeconds(expectedSeconds - 5));
        var held = await metadata.SearchAlbumsAsync(Public(), new("Song", new(5)));
        Assert.Equal(ProviderErrorKind.RateLimited, held.Error!.Kind);
        Assert.Equal(TimeSpan.FromSeconds(5), held.Error.RetryAfter);
        Assert.Equal(1, calls);

        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.True((await metadata.SearchTracksAsync(Public(), new("Song", new(5)))).IsSuccess);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task Repeated_refusals_without_a_retry_after_double_the_pause_until_a_request_succeeds()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var limited = true;
        var calls = 0;
        using var http = new HttpClient(new AppleProviderTestFactory.Handler(_ =>
        {
            calls++;
            return limited ? new HttpResponseMessage(HttpStatusCode.TooManyRequests) : Json("""{"results":{"songs":{"data":[]}}}""");
        }));
        var metadata = new AppleMusicKitMetadataCapabilityAdapter(AppleProviderTestFactory.Client(http, time: clock));

        // Apple's refusals come without a Retry-After; asking again every 30 seconds only keeps them coming.
        foreach (var expected in new[] { 30, 60, 120, 240 })
        {
            var refused = await metadata.SearchTracksAsync(Public(), new("Song", new(5)));
            Assert.Equal(TimeSpan.FromSeconds(expected), refused.Error!.RetryAfter);
            clock.Advance(TimeSpan.FromSeconds(expected));
        }
        Assert.Equal(4, calls);

        limited = false;
        Assert.True((await metadata.SearchTracksAsync(Public(), new("Song", new(5)))).IsSuccess);
        limited = true;
        var afterSuccess = await metadata.SearchTracksAsync(Public(), new("Song", new(5)));
        Assert.Equal(TimeSpan.FromSeconds(30), afterSuccess.Error!.RetryAfter);
    }

    // Apple's catalog search refuses anonymous requests for hours while lookups by ISRC or id still answer; a search
    // refusal must not keep playback from finding Apple's copy of a song by its ISRC.
    [Fact]
    public async Task A_refused_search_does_not_hold_back_lookups_by_isrc_or_id()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var paths = new List<string>();
        using var http = new HttpClient(new AppleProviderTestFactory.Handler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            paths.Add(path);
            if (path.EndsWith("/search", StringComparison.Ordinal)) return new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            return Json("""{"data":[{"id":"101","attributes":{"name":"Hold Each Other","artistName":"A Great Big World","isrc":"USSM11900001"}}]}""");
        }));
        var metadata = new AppleMusicKitMetadataCapabilityAdapter(AppleProviderTestFactory.Client(http, time: clock));

        var refused = await metadata.SearchTracksAsync(Public(), new("Hold Each Other", new(5)));
        Assert.Equal(ProviderErrorKind.RateLimited, refused.Error!.Kind);
        var byIsrc = await metadata.LookupByIsrcAsync(Public(), new("USSM11900001"));
        Assert.True(byIsrc.IsSuccess, byIsrc.Error?.Code);
        Assert.Equal("101", byIsrc.RequireValue().Id.Value);
        Assert.True((await metadata.GetTrackAsync(Public(), new(new("apple-musickit", ProviderResourceKind.Track, "101")))).IsSuccess);
        // Searches themselves still wait out Apple's pause without asking again.
        Assert.Equal(ProviderErrorKind.RateLimited, (await metadata.SearchAlbumsAsync(Public(), new("Hold Each Other", new(5)))).Error!.Kind);
        Assert.Equal(1, paths.Count(path => path.EndsWith("/search", StringComparison.Ordinal)));
        Assert.Equal(3, paths.Count);
    }

    // Apple's web player publishes more than one bearer, and its catalog search can refuse the first for hours while it
    // accepts the next. Search moves to the accepted one and keeps using it; lookups stay on the first.
    [Fact]
    public async Task Search_refused_for_one_published_bearer_uses_the_next_and_keeps_it()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var sent = new List<(string Path, string Bearer)>();
        using var http = new HttpClient(new AppleProviderTestFactory.Handler(request =>
        {
            var path = request.RequestUri!.AbsolutePath;
            var bearer = request.Headers.Authorization!.Parameter!;
            sent.Add((path, bearer == AppleProviderTestFactory.Bearer ? "first" : "second"));
            if (path.EndsWith("/search", StringComparison.Ordinal))
                return bearer == AppleProviderTestFactory.Bearer
                    ? new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                    : Json("""{"results":{"songs":{"data":[{"id":"101","attributes":{"name":"Hold Each Other","artistName":"A Great Big World"}}]}}}""");
            return Json("""{"data":[{"id":"101","attributes":{"name":"Hold Each Other","artistName":"A Great Big World"}}]}""");
        }));
        var metadata = new AppleMusicKitMetadataCapabilityAdapter(AppleProviderTestFactory.Client(http, time: clock,
            bearers: [AppleProviderTestFactory.Bearer, AppleProviderTestFactory.SecondBearer]));

        var found = await metadata.SearchTracksAsync(Public(), new("Hold Each Other", new(5)));
        Assert.True(found.IsSuccess, found.Error?.Code);
        Assert.Equal("101", Assert.Single(found.RequireValue().Items).Id.Value);
        Assert.True((await metadata.SearchTracksAsync(Public(), new("Hold Each Other", new(5)))).IsSuccess);
        Assert.True((await metadata.GetTrackAsync(Public(), new(new("apple-musickit", ProviderResourceKind.Track, "101")))).IsSuccess);

        Assert.Equal([("search", "first"), ("search", "second"), ("search", "second"), ("songs", "first")],
            sent.Select(item => (item.Path.EndsWith("/search", StringComparison.Ordinal) ? "search" : "songs", item.Bearer)));
    }

    [Fact]
    public async Task Search_refused_for_every_published_bearer_pauses_once()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var calls = 0;
        using var http = new HttpClient(new AppleProviderTestFactory.Handler(_ =>
        {
            calls++;
            return new HttpResponseMessage(HttpStatusCode.TooManyRequests);
        }));
        var metadata = new AppleMusicKitMetadataCapabilityAdapter(AppleProviderTestFactory.Client(http, time: clock,
            bearers: [AppleProviderTestFactory.Bearer, AppleProviderTestFactory.SecondBearer]));

        var refused = await metadata.SearchTracksAsync(Public(), new("Song", new(5)));
        Assert.Equal(ProviderErrorKind.RateLimited, refused.Error!.Kind);
        Assert.Equal(TimeSpan.FromSeconds(30), refused.Error.RetryAfter);
        Assert.Equal(2, calls);
        Assert.Equal(ProviderErrorKind.RateLimited, (await metadata.SearchTracksAsync(Public(), new("Song", new(5)))).Error!.Kind);
        Assert.Equal(2, calls);
    }

    [Fact]
    public void Account_settings_projection_keeps_only_non_secret_values()
    {
        var descriptor = AppleMusicKitPlaylistCapabilityAdapter.Descriptor([AppleMusicKitPlaylistCapabilityAdapter.MetadataDescriptor]);
        var json = ProviderAccountSettings.Project(descriptor,
            Encoding.UTF8.GetBytes("""{"MusicUserToken":"private-token","Storefront":"gb","extra":"ignored"}"""));
        Assert.Equal("""{"storefront":"gb"}""", json);
        Assert.Equal("gb", ProviderAccountSettings.ReadText(json, "storefront"));
        Assert.Equal(ProviderAccountSettings.Empty, ProviderAccountSettings.Project(descriptor, Encoding.UTF8.GetBytes("not json")));
    }

    internal static ProviderExecutionContext Public() => new(new(ProviderActorKind.PublicRead, null), "apple-musickit", null,
        Policy(), "catalog-read", "fixture", DateTimeOffset.UtcNow.AddMinutes(1), default);
    internal static ProviderExecutionContext Personal(Guid? accountId = null, Guid? userId = null, long revision = 1)
    {
        var user = userId ?? Guid.NewGuid();
        return new(new(ProviderActorKind.User, user, new("jellyfin", "backend", "fixture")), "apple-musickit",
            new(accountId ?? Guid.NewGuid(), "apple-musickit", ProviderAccountScope.Personal, revision,
                ownerUserId: user, secretReferenceId: Guid.NewGuid()), Policy(), "account-read", "fixture", DateTimeOffset.UtcNow.AddMinutes(1), default);
    }
    private static ProviderExecutionPolicy Policy() => new(new(ProviderAudioQuality.Any, ProviderAudioQuality.HighResolution, true),
        ProviderExplicitContentPolicy.Allow, true, false, true, ["apple-musickit"]);
    private static HttpResponseMessage Json(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/json") };
    private static HttpResponseMessage JsonText(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };
    private sealed class Storefronts(string? value) : IProviderAccountSettingsReader
    {
        public Task<string?> GetTextAsync(ProviderAccountContext? account, string key, CancellationToken cancellationToken) =>
            Task.FromResult(account != null && key == "storefront" ? value : null);
    }
    private sealed class SelectedSecrets : IProviderAccountSecretAccessor
    {
        public Dictionary<Guid, string> Values { get; } = [];
        public System.Collections.Concurrent.ConcurrentBag<Guid> Reads { get; } = [];
        public string? Raw { get; init; }
        public bool Revoked { get; set; }
        public Task<T> UseAsync<T>(ProviderAccountContext account, Func<ReadOnlyMemory<byte>, Task<T>> operation, CancellationToken cancellationToken)
        {
            if (Revoked) throw new UnauthorizedAccessException("The account revision is no longer authorized.");
            Reads.Add(account.AccountId);
            return operation(Raw != null ? Encoding.UTF8.GetBytes(Raw) : JsonSerializer.SerializeToUtf8Bytes(
                new { MusicUserToken = Values.GetValueOrDefault(account.AccountId, "fixture-user"), Storefront = "us" }));
        }
    }
}
