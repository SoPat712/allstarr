using System.Net;
using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using allstarr.Core.Playlists.Targets;
using allstarr.Models.Settings;
using Microsoft.Extensions.Options;
using Moq;

namespace allstarr.Tests;

public sealed partial class BackendPlaylistTargetTests
{
    [Fact]
    public async Task Jellyfin_visible_playlist_summary_does_not_probe_write_permissions()
    {
        var backend = new JellyfinFakeBackend("p1", "Mix", []);
        var target = new JellyfinPlaylistTarget(new HttpClient(backend), new Uri("https://jellyfin.test/"), new FakeAuthenticationResolver());
        var result = await target.ListPageAsync(Context(), null, 0, 200, default, includeWriteAccess: false);
        Assert.Equal("p1", Assert.Single(result.Value!).BackendPlaylistId);
        Assert.Equal(0, backend.MutationCount);
        Assert.Single(backend.Requests);
    }

    [Fact]
    public async Task Playlist_artwork_only_repair_changes_the_same_list_and_detail_image_tag()
    {
        var backend = new JellyfinFakeBackend("p1", "Release Radar", [])
        {
            ExistingArtwork = [1, 2, 3],
            UseArtworkHashTag = true
        };
        var target = new JellyfinPlaylistTarget(new HttpClient(backend), new Uri("https://jellyfin.test/"), new FakeAuthenticationResolver());
        var before = await TagAsync();
        Assert.True((await target.WriteArtworkOnlyAsync(Context(), "p1", new([4, 5, 6], "image/png"), default)).IsSuccess);
        var after = await TagAsync();
        Assert.NotEqual(before, after);
        Assert.True((await target.WriteArtworkOnlyAsync(Context(), "p1", new([4, 5, 6], "image/png"), default)).IsSuccess);
        Assert.Equal(after, await TagAsync());
        Assert.Equal(1, backend.MutationCount);

        async Task<string> TagAsync()
        {
            var summary = Assert.Single((await target.ListPageAsync(Context(), null, 0, 10, default)).Value!);
            var detail = (await target.ReadAsync(Context(), "p1", default)).Value!;
            Assert.Equal("jellyfin:p1:" + detail.ArtworkReference, summary.ArtworkReference);
            return detail.ArtworkReference!;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Jellyfin_artwork_upload_repairs_empty_images_and_verifies_readback(bool discardUpload)
    {
        var backend = new JellyfinFakeBackend("p1", "Release Radar", [])
        {
            ExistingArtwork = [],
            DiscardArtworkUpload = discardUpload
        };
        var target = new JellyfinPlaylistTarget(new HttpClient(backend), new Uri("https://jellyfin.test/"), new FakeAuthenticationResolver());
        var result = await target.WriteArtworkOnlyAsync(Context(), "p1", new([255, 216, 255, 224], "image/jpeg"), default);
        Assert.Equal(!discardUpload, result.IsSuccess);
        Assert.Equal(1, backend.MutationCount);
        Assert.Equal("image/jpeg", backend.UploadContentType);
        Assert.Equal(3, backend.Requests.Count);
        if (discardUpload) Assert.Equal(BackendPlaylistTargetStatus.BackendFailure, result.Status);
        else Assert.Equal(new byte[] { 255, 216, 255, 224 }, backend.ExistingArtwork);
    }

    [Fact]
    public async Task Jellyfin_playlist_write_retries_when_uploaded_artwork_reads_back_empty()
    {
        var backend = new JellyfinFakeBackend("p1", "Mix", []) { DiscardArtworkUpload = true };
        var target = new JellyfinPlaylistTarget(new HttpClient(backend), new Uri("https://jellyfin.test/"), new FakeAuthenticationResolver());
        var result = await target.WriteAsync(Context(), new BackendPlaylistWriteRequest(
            BackendPlaylistWriteMode.Reconcile, new BackendPlaylistMetadata("Mix", Artwork: [1, 2, 3]), [], "empty-readback", "p1"), default);
        Assert.False(result.IsSuccess);
        Assert.Equal(HttpStatusCode.ServiceUnavailable, result.UpstreamStatus);
    }

    [Fact]
    public async Task Jellyfin_artwork_upload_rejects_empty_source_without_touching_backend()
    {
        var backend = new JellyfinFakeBackend("p1", "Mix", []) { ExistingArtwork = [] };
        var target = new JellyfinPlaylistTarget(new HttpClient(backend), new Uri("https://jellyfin.test/"), new FakeAuthenticationResolver());
        Assert.False((await target.WriteArtworkOnlyAsync(Context(), "p1", new([], "image/png"), default)).IsSuccess);
        Assert.Empty(backend.Requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Artwork_only_repair_never_writes_playlist_metadata_or_membership(bool unchanged)
    {
        var backend = new JellyfinFakeBackend("p1", "Listener name", ["manual"]) { ExistingArtwork = [1, 2, 3] };
        var target = new JellyfinPlaylistTarget(new HttpClient(backend), new Uri("https://jellyfin.test/"), new FakeAuthenticationResolver());
        var artwork = unchanged ? new byte[] { 1, 2, 3 } : new byte[] { 4, 5, 6 };

        var result = await target.WriteArtworkOnlyAsync(Context(), "p1", new(artwork, "image/jpeg"), default);

        Assert.True(result.IsSuccess);
        Assert.Equal(!unchanged, result.Value);
        Assert.Equal(unchanged ? 0 : 1, backend.MutationCount);
        Assert.All(backend.Requests, request => Assert.Equal("Items/p1/Images/Primary", request.Path));
        Assert.Equal("Listener name", backend.Playlists["p1"].Name);
        Assert.Equal(["manual"], backend.Playlists["p1"].Members);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Jellyfin_uploads_primary_artwork_only_when_bytes_change(bool unchanged)
    {
        var backend = new JellyfinFakeBackend("p1", "Mix", []) { ExistingArtwork = [1, 2, 3] };
        var target = new JellyfinPlaylistTarget(new HttpClient(backend), new Uri("https://jellyfin.test/"), new FakeAuthenticationResolver());
        var artwork = unchanged ? new byte[] { 1, 2, 3 } : new byte[] { 4, 5, 6 };

        var result = await target.WriteAsync(Context(), new BackendPlaylistWriteRequest(
            BackendPlaylistWriteMode.Reconcile, new BackendPlaylistMetadata("Mix", Artwork: artwork), [], "cover-sync", "p1"), default);

        Assert.True(result.IsSuccess);
        Assert.Equal(!unchanged, backend.ArtworkWritten);
        Assert.Contains(backend.Requests, request => request.Path == "Items/p1/Images/Primary");
    }

    [Fact]
    public async Task Jellyfin_preserves_existing_primary_artwork_when_source_artwork_is_absent()
    {
        var backend = new JellyfinFakeBackend("p1", "Mix", []) { ExistingArtwork = [1, 2, 3] };
        var target = new JellyfinPlaylistTarget(new HttpClient(backend), new Uri("https://jellyfin.test/"), new FakeAuthenticationResolver());

        var result = await target.WriteAsync(Context(), new BackendPlaylistWriteRequest(
            BackendPlaylistWriteMode.Reconcile, new BackendPlaylistMetadata("Mix"), [], "cover-absent", "p1"), default);

        Assert.True(result.IsSuccess);
        Assert.False(backend.ArtworkWritten);
        Assert.Equal([1, 2, 3], backend.ExistingArtwork);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MigrationNativeFavoriteWritesOnlyScopedMembership(bool subsonic)
    {
        using var handler = new FavoriteBackend();
        using var http = new HttpClient(handler);
        IBackendPlaylistTarget target = subsonic
            ? new SubsonicPlaylistTarget(http, new Uri("https://backend.test/"), new FakeAuthenticationResolver())
            : new JellyfinPlaylistTarget(http, new Uri("https://backend.test/"), new FakeAuthenticationResolver());
        Assert.True(await target.FavoriteAsync(Context(), "native-one", default));
        Assert.Equal(HttpMethod.Post, handler.Method);
        if (subsonic)
        {
            Assert.Equal("/rest/star.view", handler.Path);
            Assert.Contains("id=native-one", handler.Body);
        }
        else
        {
            Assert.Equal("/UserFavoriteItems/native-one?userId=user-1", handler.PathAndQuery);
            Assert.True(await target.UnfavoriteAsync(Context(), "native-one", default));
            Assert.Equal(HttpMethod.Delete, handler.Method);
            Assert.Equal("/UserFavoriteItems/native-one?userId=user-1", handler.PathAndQuery);
        }
    }

    private sealed class FavoriteBackend : HttpMessageHandler
    {
        public HttpMethod? Method { get; private set; }
        public string? Path { get; private set; }
        public string? PathAndQuery { get; private set; }
        public string Body { get; private set; } = "";
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Method = request.Method;
            Path = request.RequestUri!.AbsolutePath;
            PathAndQuery = request.RequestUri.PathAndQuery;
            Body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            return new(HttpStatusCode.OK) { Content = new StringContent("{\"subsonic-response\":{\"status\":\"ok\"}}") };
        }
    }

    // A media server that does not answer before the HTTP client gives up is a recoverable backend failure. It must
    // not escape as a cancellation, which would end a playlist sync as if someone had cancelled it.
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BackendTimeout_IsARecoverableTransportFailureNotACancellation(bool subsonic)
    {
        using var http = new HttpClient(new TimingOutBackend());
        IBackendPlaylistTarget target = subsonic
            ? new SubsonicPlaylistTarget(http, new Uri("https://backend.test/"), new FakeAuthenticationResolver())
            : new JellyfinPlaylistTarget(http, new Uri("https://backend.test/"), new FakeAuthenticationResolver());

        var result = await target.ListAsync(Context(), null, 20, CancellationToken.None);

        Assert.Equal(BackendPlaylistTargetStatus.BackendFailure, result.Status);
        Assert.Equal("transport-failure", result.ErrorCode);
    }

    private sealed class TimingOutBackend : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout.", new TimeoutException());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnconfiguredTargets_ReturnRecoverableFailureWithoutContactingABackend(bool subsonic)
    {
        var backend = new SubsonicFakeBackend("p1", "Fixture", []);
        var clients = new Mock<IHttpClientFactory>();
        clients.Setup(item => item.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(backend, false));
        IBackendPlaylistTarget target = subsonic
            ? new SubsonicPlaylistTarget(clients.Object, Options.Create(new SubsonicSettings { Url = "" }), new FakeAuthenticationResolver())
            : new JellyfinPlaylistTarget(clients.Object, Options.Create(new JellyfinSettings { Url = "" }));
        var result = await target.ListAsync(Context(), null, 20, default);
        Assert.Equal(BackendPlaylistTargetStatus.BackendFailure, result.Status);
        Assert.Equal("backend-not-configured", result.ErrorCode);
        Assert.Empty(backend.Requests);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task JellyfinMissingServiceAccess_FailsWithoutSendingAnEmptyToken(string key)
    {
        var backend = new JellyfinFakeBackend("p1", "Fixture", []);
        var clients = new Mock<IHttpClientFactory>();
        clients.Setup(item => item.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(backend, false));
        var target = new JellyfinPlaylistTarget(clients.Object,
            Options.Create(new JellyfinSettings { Url = "https://jellyfin.test", ApiKey = key }));
        var result = await target.ListAsync(Context(), null, 20, default);
        Assert.Equal("backend_access_missing", result.ErrorCode);
        Assert.Equal(BackendPlaylistTargetStatus.BackendFailure, result.Status);
        Assert.Empty(backend.Requests);
    }

    [Fact]
    public void Jellyfin_move_plan_is_minimal_and_handles_10000_items()
    {
        Verify(["b", "manual", "a", "c"], ["a", "b", "c", "manual"], 2);
        Verify(["d", "c", "b", "a"], ["a", "b", "c", "d"], 3);
        Verify(["c", "a", "b", "d"], ["a", "b", "c", "d"], 1);

        var desired = Enumerable.Range(0, 10_000).Select(index => $"track-{index}").ToArray();
        Verify(desired.Skip(1).Append(desired[0]).ToArray(), desired, 1);

        static void Verify(
            IReadOnlyList<string> currentIds,
            IReadOnlyList<string> desiredIds,
            int expectedMoves)
        {
            var current = currentIds
            .Select(id => new BackendPlaylistMember(id, $"entry-{id}"))
            .ToList();

            var moves = JellyfinPlaylistTarget.PlanMoves(current, desiredIds);
            Assert.Equal(expectedMoves, moves.Count);
            foreach (var move in moves)
            {
                var moved = current.Single(item => item.EntryId == move.EntryId);
                current.Remove(moved);
                current.Insert(move.TargetIndex, moved);
            }

            Assert.Equal(desiredIds, current.Select(item => item.BackendItemId));
            Assert.Empty(JellyfinPlaylistTarget.PlanMoves(current, desiredIds));
        }
    }

    [Fact]
    public void Durable_context_contains_only_stable_references_and_request_deduplicates_tracks()
    {
        var context = new BackendPlaylistTargetContext("backend-a", "principal-a", "secret-ref-a");
        var json = JsonSerializer.Serialize(context);

        Assert.Contains("secret-ref-a", json);
        Assert.DoesNotContain("Header", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Query", json, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Token", json, StringComparison.OrdinalIgnoreCase);

        var request = new BackendPlaylistWriteRequest(
            BackendPlaylistWriteMode.Reconcile,
            new BackendPlaylistMetadata("Mix"),
            ["one", "two", "one", "two"],
            "run-1",
            "playlist-1");
        Assert.Equal(["one", "two"], request.OrderedBackendItemIds);
    }

    [Fact]
    public async Task Jellyfin_reconcile_removes_adds_reorders_metadata_and_is_duplicate_safe()
    {
        var backend = new JellyfinFakeBackend("p1", "Old", ["b", "manual", "a", "stale"]);
        var target = new JellyfinPlaylistTarget(
            new HttpClient(backend),
            new Uri("https://jellyfin.test/"),
            new FakeAuthenticationResolver(headers: new Dictionary<string, string> { ["X-Emby-Token"] = "ephemeral" }));
        var context = Context();
        var before = (await target.ReadAsync(context, "p1", default)).Value!;
        var request = new BackendPlaylistWriteRequest(
            BackendPlaylistWriteMode.Reconcile,
            new BackendPlaylistMetadata("Road Mix", "Local matches", [1, 2, 3], "image/png"),
            ["a", "b", "c", "a"],
            "sync-1",
            "p1",
            expectedFingerprint: before.Fingerprint,
            syncOwnedBackendItemIds: ["a", "b", "stale"],
            removeStaleSyncOwnedItems: true);

        var result = await target.WriteAsync(context, request, default);

        Assert.True(result.IsSuccess);
        Assert.True(result.Value!.Changed);
        Assert.Equal(["a", "b", "c", "manual"], result.Value.Snapshot.Members.Select(member => member.BackendItemId));
        Assert.Equal(4, result.Value.Snapshot.ReportedTrackCount);
        Assert.Equal(720_000, result.Value.Snapshot.DurationMilliseconds);
        Assert.Equal("Road Mix", result.Value.Snapshot.Name);
        Assert.Equal("Local matches", result.Value.Snapshot.Description);
        Assert.True(backend.ArtworkWritten);
        Assert.All(backend.Requests, requestRecord => Assert.Equal("ephemeral", requestRecord.AuthToken));
        Assert.DoesNotContain(backend.Requests, requestRecord => requestRecord.Path.Contains("Audio", StringComparison.OrdinalIgnoreCase));

        var mutations = backend.MutationCount;
        var retryMetadata = request.Metadata with { Artwork = null, ArtworkContentType = null };
        var retry = await target.WriteAsync(context, new BackendPlaylistWriteRequest(
            BackendPlaylistWriteMode.Reconcile,
            retryMetadata,
            request.OrderedBackendItemIds,
            "sync-1",
            "p1",
            expectedFingerprint: result.Value.Snapshot.Fingerprint,
            syncOwnedBackendItemIds: ["a", "b", "c"],
            removeStaleSyncOwnedItems: true), default);
        Assert.True(retry.IsSuccess);
        Assert.False(retry.Value!.Changed);
        Assert.Equal(mutations, backend.MutationCount);
    }

    [Fact]
    public async Task Jellyfin_service_key_inserts_new_items_in_order_without_user_only_calls()
    {
        var backend = new JellyfinFakeBackend("p1", "Mix", ["b", "manual"]) { RejectUserOperations = true };
        var target = new JellyfinPlaylistTarget(
            new HttpClient(backend), new Uri("https://jellyfin.test/"), new FakeAuthenticationResolver(actsAsUser: false));

        var result = await target.WriteAsync(Context(), new BackendPlaylistWriteRequest(
            BackendPlaylistWriteMode.Reconcile,
            new BackendPlaylistMetadata("Mix", null),
            ["a", "b", "c"],
            "sync-1",
            "p1"), default);

        Assert.True(result.IsSuccess);
        Assert.Equal(["a", "b", "c", "manual"], result.Value!.Snapshot.Members.Select(member => member.BackendItemId));
        Assert.Empty(result.Value.UnsupportedMetadataFields);
        Assert.DoesNotContain(backend.Requests, item => item.Path.Contains("/Move/", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Jellyfin_service_key_reports_order_and_removal_it_cannot_change()
    {
        var backend = new JellyfinFakeBackend("p1", "Mix", ["b", "a", "stale"]) { RejectUserOperations = true };
        var target = new JellyfinPlaylistTarget(
            new HttpClient(backend), new Uri("https://jellyfin.test/"), new FakeAuthenticationResolver(actsAsUser: false));

        var result = await target.WriteAsync(Context(), new BackendPlaylistWriteRequest(
            BackendPlaylistWriteMode.Reconcile,
            new BackendPlaylistMetadata("Mix", null),
            ["a", "b"],
            "sync-1",
            "p1",
            syncOwnedBackendItemIds: ["a", "b", "stale"],
            removeStaleSyncOwnedItems: true), default);

        Assert.True(result.IsSuccess);
        Assert.Equal(["b", "a", "stale"], result.Value!.Snapshot.Members.Select(member => member.BackendItemId));
        Assert.Equal(["order", "removal"], result.Value.UnsupportedMetadataFields.Order(StringComparer.Ordinal));
        Assert.Equal(0, backend.MutationCount);
    }

    [Theory]
    [InlineData(BackendPlaylistWriteMode.Reconcile, HttpStatusCode.Forbidden)]
    [InlineData(BackendPlaylistWriteMode.Recreate, HttpStatusCode.Forbidden)]
    [InlineData(BackendPlaylistWriteMode.Reconcile, HttpStatusCode.NotFound)]
    [InlineData(BackendPlaylistWriteMode.Reconcile, HttpStatusCode.ServiceUnavailable)]
    public async Task Jellyfin_service_token_never_writes_without_current_viewer_edit_permission(
        BackendPlaylistWriteMode mode, HttpStatusCode deniedStatus)
    {
        var backend = new JellyfinFakeBackend("p1", "Shared", ["original"])
        {
            EditProbeStatus = deniedStatus
        };
        var target = new JellyfinPlaylistTarget(new HttpClient(backend), new Uri("https://jellyfin.test/"));
        var listed = await target.ListAsync(Context(), null, 25, default);
        Assert.False(Assert.Single(listed.Value!).Writable);
        backend.Requests.Clear();

        var denied = await target.WriteAsync(Context(), new BackendPlaylistWriteRequest(
            mode, new BackendPlaylistMetadata("Changed"), ["replacement"], "sync", "p1"), default);

        Assert.Equal(BackendPlaylistTargetStatus.Unauthorized, denied.Status);
        Assert.Equal(0, backend.MutationCount);
        Assert.Equal(["original"], backend.Playlists["p1"].Members);
        var probe = Assert.Single(backend.Requests);
        Assert.Equal("Playlists/p1/Items", probe.Path);
        Assert.Equal("user-1", Assert.Single(probe.Parameters["UserId"]));
        Assert.False(probe.Parameters.ContainsKey("Ids"));

        backend.EditProbeStatus = HttpStatusCode.NoContent;
        Assert.True(await target.CanWriteAsync(Context(), "p1", default));
        backend.EditProbeStatus = deniedStatus;
        Assert.False(await target.CanWriteAsync(Context(), "p1", default));
    }

    [Theory]
    [InlineData("user-1", true)]
    [InlineData("other-owner", false)]
    [InlineData("", false)]
    public async Task Subsonic_readable_playlist_is_writable_only_by_its_backend_owner(string owner, bool expected)
    {
        var backend = new SubsonicFakeBackend("p1", "Shared", []) { PlaylistOwner = owner };
        var target = new SubsonicPlaylistTarget(new HttpClient(backend), new Uri("https://subsonic.test/"));
        Assert.True((await target.ReadAsync(Context(), "p1", default)).IsSuccess);
        Assert.Equal(expected, await target.CanWriteAsync(Context(), "p1", default));
        Assert.Equal(0, backend.MutationCount);
        backend.ProtocolFailureCode = 50;
        Assert.False(await target.CanWriteAsync(Context(), "p1", default));
    }

    [Theory]
    [InlineData("other-owner", BackendPlaylistWriteMode.Reconcile)]
    [InlineData("other-owner", BackendPlaylistWriteMode.Recreate)]
    [InlineData(null, BackendPlaylistWriteMode.Reconcile)]
    [InlineData(null, BackendPlaylistWriteMode.Recreate)]
    public async Task Subsonic_existing_playlist_requires_confirmed_owner_before_any_write(
        string? owner, BackendPlaylistWriteMode mode)
    {
        var backend = new SubsonicFakeBackend("p1", "Shared", ["original"])
        {
            PlaylistOwner = owner
        };
        var target = new SubsonicPlaylistTarget(new HttpClient(backend), new Uri("https://subsonic.test/"));

        var result = await target.WriteAsync(Context(), new BackendPlaylistWriteRequest(
            mode,
            new BackendPlaylistMetadata("Changed"),
            ["replacement"],
            $"owner-check-{mode}",
            "p1"), default);

        Assert.Equal(BackendPlaylistTargetStatus.Unauthorized, result.Status);
        Assert.Equal(0, backend.MutationCount);
        Assert.DoesNotContain(backend.Requests,
            request => request.Path is "updatePlaylist" or "createPlaylist");
        Assert.Equal(["original"], backend.Playlists["p1"].Members);
    }

    [Fact]
    public async Task Jellyfin_configured_service_authentication_uses_the_standard_authorization_header()
    {
        var backend = new JellyfinFakeBackend("p1", "Mix", []);
        var clients = new Mock<IHttpClientFactory>();
        clients.Setup(item => item.CreateClient("JellyfinBackend")).Returns(new HttpClient(backend));
        var target = new JellyfinPlaylistTarget(clients.Object, Options.Create(new JellyfinSettings
        {
            Url = "https://jellyfin.test/",
            ApiKey = "fixture-service-token"
        }));

        var result = await target.ListAsync(Context(), null, 25, default);

        Assert.True(Assert.Single(result.Value!).Writable);
        Assert.Equal(2, backend.Requests.Count);
        Assert.All(backend.Requests, request =>
        {
            Assert.StartsWith("MediaBrowser ", request.Authorization, StringComparison.Ordinal);
            Assert.Contains("Token=\"fixture-service-token\"", request.Authorization, StringComparison.Ordinal);
        });
    }

    [Theory]
    [InlineData(null)]
    [InlineData("api-key")]
    public async Task Jellyfin_configured_server_key_retains_user_operation_limits(string? kind)
    {
        var backend = new JellyfinFakeBackend("p1", "Mix", ["b", "a", "stale"]) { RejectUserOperations = true };
        var clients = new Mock<IHttpClientFactory>();
        clients.Setup(item => item.CreateClient("JellyfinBackend")).Returns(new HttpClient(backend));
        var target = new JellyfinPlaylistTarget(clients.Object, Options.Create(new JellyfinSettings
        {
            Url = "https://jellyfin.test/",
            ApiKey = "fixture-server-key",
            ServiceCredentialKind = kind,
            UserId = "user-1"
        }));
        var result = await target.WriteAsync(Context(), new BackendPlaylistWriteRequest(
            BackendPlaylistWriteMode.Reconcile, new BackendPlaylistMetadata("Mix"), ["a", "b"], "sync-1", "p1",
            syncOwnedBackendItemIds: ["a", "b", "stale"], removeStaleSyncOwnedItems: true), default);
        Assert.True(result.IsSuccess);
        Assert.Contains("removal", result.Value!.UnsupportedMetadataFields);
        Assert.Contains("order", result.Value.UnsupportedMetadataFields);
        Assert.Equal(["b", "a", "stale"], result.Value.Snapshot.Members.Select(member => member.BackendItemId));
    }

    [Fact]
    public async Task Jellyfin_configured_administrator_token_reconciles_order_and_removal()
    {
        var backend = new JellyfinFakeBackend("p1", "Mix", ["b", "a", "stale"]);
        var clients = new Mock<IHttpClientFactory>();
        clients.Setup(item => item.CreateClient("JellyfinBackend")).Returns(new HttpClient(backend));
        var target = new JellyfinPlaylistTarget(clients.Object, Options.Create(new JellyfinSettings
        {
            Url = "https://jellyfin.test/",
            ApiKey = "fixture-administrator-token",
            ServiceCredentialKind = "user-token",
            UserId = "user-1"
        }));

        var result = await target.WriteAsync(Context(), new BackendPlaylistWriteRequest(
            BackendPlaylistWriteMode.Reconcile,
            new BackendPlaylistMetadata("Mix", null),
            ["a", "b"],
            "sync-1",
            "p1",
            syncOwnedBackendItemIds: ["a", "b", "stale"],
            removeStaleSyncOwnedItems: true), default);

        Assert.True(result.IsSuccess);
        Assert.Empty(result.Value!.UnsupportedMetadataFields);
        Assert.Equal(["a", "b"], result.Value.Snapshot.Members.Select(member => member.BackendItemId));
        Assert.All(backend.Requests, request =>
        {
            Assert.StartsWith("MediaBrowser ", request.Authorization, StringComparison.Ordinal);
            Assert.Contains("Token=\"fixture-administrator-token\"", request.Authorization, StringComparison.Ordinal);
            Assert.Null(request.AuthToken);
        });
    }

    [Fact]
    public async Task JellyfinPlaylistSnapshotReadsEveryPageAndPreservesRepeatedSongs()
    {
        var ids = Enumerable.Range(0, 430).Select(index => $"song-{index % 123}").ToArray();
        var backend = new JellyfinFakeBackend("p1", "My playlist", ids);
        var target = new JellyfinPlaylistTarget(new HttpClient(backend), new Uri("https://jellyfin.test/"));
        var result = await target.ReadAsync(Context(), "p1", default);
        Assert.True(result.IsSuccess);
        Assert.Equal(ids, result.Value!.Members.Select(item => item.BackendItemId));
        Assert.Equal(3, backend.Requests.Count(item => item.Path == "Playlists/p1/Items"));
    }

    [Fact]
    public async Task JellyfinPlaylistItemChecksSkipMissingSongsAcrossBatches()
    {
        var ids = Enumerable.Range(0, 205).Select(index => $"song-{index}").ToArray();
        var backend = new JellyfinFakeBackend("p1", "Mix", []);
        backend.MissingItemIds.Add("song-101");
        var target = new JellyfinPlaylistTarget(new HttpClient(backend), new Uri("https://jellyfin.test/"));
        var result = await target.ReadItemsAsync(Context(), ids, default);
        Assert.True(result.IsSuccess);
        Assert.Equal(ids.Where(id => id != "song-101"), result.Value!.Select(item => item.BackendItemId));
        Assert.Equal(3, backend.Requests.Count);
    }

    [Fact]
    public async Task JellyfinPlaylistItemChecksKeepEveryExistingEntryKind()
    {
        var backend = new JellyfinFakeBackend("p1", "Mix", []);
        backend.ItemTypes["video"] = "MusicVideo";
        var target = new JellyfinPlaylistTarget(new HttpClient(backend), new Uri("https://jellyfin.test/"));
        var result = await target.ReadItemsAsync(Context(), ["song", "video"], default);
        Assert.True(result.IsSuccess);
        Assert.Equal(["song", "video"], result.Value!.Select(item => item.BackendItemId));
    }

    [Fact]
    public async Task Jellyfin_playlist_list_uses_standard_primary_image_tag()
    {
        var backend = new JellyfinFakeBackend("p1", "Mix", []) { ListArtwork = true };
        var target = new JellyfinPlaylistTarget(new HttpClient(backend), new Uri("https://jellyfin.test/"));

        var result = await target.ListAsync(Context(), null, 25, default);

        Assert.Equal("jellyfin:p1:art", Assert.Single(result.Value!).ArtworkReference);
    }

    [Fact]
    public async Task Jellyfin_conflict_does_not_mutate_and_recreate_returns_staged_recovery_id()
    {
        var backend = new JellyfinFakeBackend("p1", "Mix", ["a"]);
        var target = new JellyfinPlaylistTarget(new HttpClient(backend), new Uri("https://jellyfin.test/"));
        var conflict = await target.WriteAsync(Context(), new BackendPlaylistWriteRequest(
            BackendPlaylistWriteMode.Reconcile,
            new BackendPlaylistMetadata("Mix"), ["b"], "sync-2", "p1",
            expectedFingerprint: "stale"), default);
        Assert.Equal(BackendPlaylistTargetStatus.Conflict, conflict.Status);
        Assert.Equal(0, backend.MutationCount);

        var recreated = await target.WriteAsync(Context(), new BackendPlaylistWriteRequest(
            BackendPlaylistWriteMode.Recreate,
            new BackendPlaylistMetadata("Mix"), ["b", "b", "a"], "sync-3", "p1"), default);
        Assert.True(recreated.IsSuccess);
        Assert.True(recreated.Value!.ReplacementRequiresCleanup);
        Assert.Equal("p1", recreated.Value.ReplacedPlaylistId);
        Assert.Equal(recreated.Value.Snapshot.BackendPlaylistId, recreated.RecoveryPlaylistId);
        Assert.Equal(["b", "a"], recreated.Value.Snapshot.Members.Select(member => member.BackendItemId));
        Assert.Equal(["a"], backend.Playlists["p1"].Members);
    }

    [Fact]
    public async Task Jellyfin_preserves_upstream_auth_failure_and_cancellation()
    {
        var unauthorized = new JellyfinFakeBackend("p1", "Mix", []) { ForcedStatus = HttpStatusCode.Forbidden };
        var target = new JellyfinPlaylistTarget(new HttpClient(unauthorized), new Uri("https://jellyfin.test/"));
        var result = await target.ReadAsync(Context(), "p1", default);
        Assert.Equal(BackendPlaylistTargetStatus.Unauthorized, result.Status);
        Assert.Equal(HttpStatusCode.Forbidden, result.UpstreamStatus);

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var cancelled = await target.WriteAsync(Context(), new BackendPlaylistWriteRequest(
            BackendPlaylistWriteMode.Reconcile, new BackendPlaylistMetadata("Mix"), [], "sync-4", "p1"), cancellation.Token);
        Assert.Equal(BackendPlaylistTargetStatus.Cancelled, cancelled.Status);
        Assert.Equal("p1", cancelled.RecoveryPlaylistId);
    }

    [Fact]
    public async Task Jellyfin_recreate_can_resume_its_staged_target_without_creating_a_duplicate()
    {
        var backend = new JellyfinFakeBackend("p1", "Mix", ["a"]) { FailNextMetadata = true };
        var target = new JellyfinPlaylistTarget(new HttpClient(backend), new Uri("https://jellyfin.test/"));
        var request = new BackendPlaylistWriteRequest(
            BackendPlaylistWriteMode.Recreate, new BackendPlaylistMetadata("Fresh"),
            ["b", "a"], "same-run", "p1");

        var interrupted = await target.WriteAsync(Context(), request, default);
        Assert.Equal(BackendPlaylistTargetStatus.BackendFailure, interrupted.Status);
        Assert.NotNull(interrupted.RecoveryPlaylistId);
        var playlistCount = backend.Playlists.Count;

        var resumed = await target.WriteAsync(Context(), new BackendPlaylistWriteRequest(
            BackendPlaylistWriteMode.Recreate, request.Metadata, request.OrderedBackendItemIds,
            request.IdempotencyKey, request.BackendPlaylistId,
            recoveryPlaylistId: interrupted.RecoveryPlaylistId), default);
        Assert.True(resumed.IsSuccess);
        Assert.Equal(playlistCount, backend.Playlists.Count);
        Assert.Equal(interrupted.RecoveryPlaylistId, resumed.Value!.Snapshot.BackendPlaylistId);
        Assert.Equal(["b", "a"], resumed.Value.Snapshot.Members.Select(member => member.BackendItemId));
        Assert.Equal("user-1", backend.Requests.Single(item => item.Path == "Playlists" && item.Parameters.ContainsKey("Name")).Parameters["UserId"].Single());
    }

    [Fact]
    public async Task SubsonicNewDestinationUsesTheCreatedIdAndNeverAdoptsAnOlderSameNamedPlaylist()
    {
        var backend = new SubsonicFakeBackend("p1", "Source name", ["manual"]);
        backend.Playlists["p1"].Description = "Manual description";
        var target = new SubsonicPlaylistTarget(new HttpClient(backend), new Uri("https://subsonic.test/"));
        var result = await target.WriteAsync(Context(), new BackendPlaylistWriteRequest(
            BackendPlaylistWriteMode.Reconcile, new("Source name", "Imported description"),
            ["a"], "new-destination"), default);
        Assert.True(result.IsSuccess);
        Assert.Equal("p2", result.Value!.Snapshot.BackendPlaylistId);
        Assert.Equal(["a"], result.Value.Snapshot.Members.Select(item => item.BackendItemId));
        Assert.Equal("Manual description", backend.Playlists["p1"].Description);
        Assert.Equal(["manual"], backend.Playlists["p1"].Members);
        Assert.DoesNotContain(backend.Requests, item => item.Path == "getPlaylists");
    }

    [Fact]
    public async Task SubsonicMissingCreatedIdFailsWithoutAdoptingOrEditingAnExistingPlaylist()
    {
        var backend = new SubsonicFakeBackend("p1", "Source name", ["manual"]) { ReturnCreatedId = false };
        backend.Playlists["p1"].Description = "Manual description";
        var target = new SubsonicPlaylistTarget(new HttpClient(backend), new Uri("https://subsonic.test/"));
        var result = await target.WriteAsync(Context(), new BackendPlaylistWriteRequest(
            BackendPlaylistWriteMode.Reconcile, new("Source name", "Imported description"), ["a"], "missing-id"), default);
        Assert.Equal(BackendPlaylistTargetStatus.Unsupported, result.Status);
        Assert.Equal("created-playlist-id-missing", result.ErrorCode);
        Assert.Equal("Manual description", backend.Playlists["p1"].Description);
        Assert.Equal(["manual"], backend.Playlists["p1"].Members);
        Assert.DoesNotContain(backend.Requests, item => item.Path is "getPlaylists" or "updatePlaylist");
    }

    [Fact]
    public async Task SubsonicMetadataFailureStopsBeforeMembershipReplacement()
    {
        var backend = new SubsonicFakeBackend("p1", "Manual name", ["manual"]) { UpdateFailureCode = 50 };
        var target = new SubsonicPlaylistTarget(new HttpClient(backend), new Uri("https://subsonic.test/"));
        var before = (await target.ReadAsync(Context(), "p1", default)).Value!;
        var result = await target.WriteAsync(Context(), new BackendPlaylistWriteRequest(
            BackendPlaylistWriteMode.Reconcile, new("Source name", "Source description"), ["a"], "metadata-denied",
            "p1", expectedFingerprint: before.Fingerprint), default);
        Assert.False(result.IsSuccess);
        Assert.Equal("subsonic-50", result.ErrorCode);
        Assert.Equal("Manual name", backend.Playlists["p1"].Name);
        Assert.Equal(["manual"], backend.Playlists["p1"].Members);
        Assert.DoesNotContain(backend.Requests, item => item.Path == "createPlaylist");
    }

    [Fact]
    public async Task SubsonicClearsDescriptionOnceAndThenReconcilesWithoutAnotherWrite()
    {
        var backend = new SubsonicFakeBackend("p1", "Mix", ["manual"]);
        backend.Playlists["p1"].Description = "Old description";
        var target = new SubsonicPlaylistTarget(new HttpClient(backend), new Uri("https://subsonic.test/"));
        var before = (await target.ReadAsync(Context(), "p1", default)).Value!;
        var request = new BackendPlaylistWriteRequest(BackendPlaylistWriteMode.Reconcile,
            new("Mix"), ["manual"], "clear-description", "p1", expectedFingerprint: before.Fingerprint);
        var cleared = await target.WriteAsync(Context(), request, default);
        Assert.True(cleared.IsSuccess);
        Assert.Equal(string.Empty, cleared.Value!.Snapshot.Description ?? string.Empty);
        var mutations = backend.MutationCount;
        var retry = await target.WriteAsync(Context(), new BackendPlaylistWriteRequest(
            BackendPlaylistWriteMode.Reconcile, request.Metadata, request.OrderedBackendItemIds,
            "clear-retry", "p1", expectedFingerprint: cleared.Value.Snapshot.Fingerprint), default);
        Assert.True(retry.IsSuccess);
        Assert.False(retry.Value!.Changed);
        Assert.Equal(mutations, backend.MutationCount);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SubsonicWritesNameAndDescriptionWithoutChangingManualMembers(bool newPlaylist)
    {
        var backend = new SubsonicFakeBackend("p1", "Manual name", ["manual"]);
        var target = new SubsonicPlaylistTarget(new HttpClient(backend), new Uri("https://subsonic.test/"));
        var before = newPlaylist ? null : (await target.ReadAsync(Context(), "p1", default)).Value!;
        var result = await target.WriteAsync(Context(), new BackendPlaylistWriteRequest(
            BackendPlaylistWriteMode.Reconcile, new("Source name", "Source description"),
            newPlaylist ? [] : ["manual"], "metadata-write", newPlaylist ? null : "p1",
            expectedFingerprint: before?.Fingerprint), default);
        Assert.True(result.IsSuccess);
        Assert.Equal("Source name", result.Value!.Snapshot.Name);
        Assert.Equal("Source description", result.Value.Snapshot.Description);
        Assert.Empty(result.Value.UnsupportedMetadataFields);
        Assert.Equal(newPlaylist ? [] : new[] { "manual" }, result.Value.Snapshot.Members.Select(item => item.BackendItemId));
        Assert.Contains(backend.Requests, request => request.Path == "updatePlaylist" &&
            request.Parameters["name"].Single() == "Source name" && request.Parameters["comment"].Single() == "Source description");
        var mutations = backend.MutationCount;
        var retry = await target.WriteAsync(Context(), new BackendPlaylistWriteRequest(
            BackendPlaylistWriteMode.Reconcile, new("Source name", "Source description"),
            result.Value.Snapshot.Members.Select(item => item.BackendItemId).ToArray(), "metadata-retry",
            result.Value.Snapshot.BackendPlaylistId, expectedFingerprint: result.Value.Snapshot.Fingerprint), default);
        Assert.True(retry.IsSuccess);
        Assert.False(retry.Value!.Changed);
        Assert.Equal(mutations, backend.MutationCount);
    }

    [Fact]
    public async Task Subsonic_reconcile_preserves_order_auth_and_reports_metadata_capabilities()
    {
        var backend = new SubsonicFakeBackend("p1", "Mix", ["b", "manual", "a", "stale"]);
        var target = new SubsonicPlaylistTarget(
            new HttpClient(backend),
            new Uri("https://navidrome.test/"),
            new FakeAuthenticationResolver(form: [Pair("u", "alice"), Pair("t", "hash"), Pair("s", "salt"), Pair("v", "1.16.1"), Pair("c", "allstarr")]));
        var context = Context();
        var before = (await target.ReadAsync(context, "p1", default)).Value!;
        var request = new BackendPlaylistWriteRequest(
            BackendPlaylistWriteMode.Reconcile,
            new BackendPlaylistMetadata("Mix", "Local matches", [4, 5], "image/jpeg"),
            ["a", "b", "c", "a"], "sub-sync-1", "p1", expectedRevision: before.NativeRevision,
            syncOwnedBackendItemIds: ["a", "b", "stale"], removeStaleSyncOwnedItems: true);

        var result = await target.WriteAsync(context, request, default);

        Assert.True(result.IsSuccess);
        Assert.Equal(["a", "b", "c", "manual"], result.Value!.Snapshot.Members.Select(member => member.BackendItemId));
        Assert.Equal(4, result.Value.Snapshot.ReportedTrackCount);
        Assert.Equal(720_000, result.Value.Snapshot.DurationMilliseconds);
        Assert.Equal(["artwork"], result.Value.UnsupportedMetadataFields);
        Assert.Equal("Local matches", result.Value.Snapshot.Description);
        Assert.All(backend.Requests, requestRecord =>
        {
            Assert.Equal("alice", requestRecord.Parameters["u"].Single());
            Assert.Equal("hash", requestRecord.Parameters["t"].Single());
            Assert.Equal("json", requestRecord.Parameters["f"].Single());
        });
        Assert.DoesNotContain(backend.Requests, requestRecord => requestRecord.Path.Contains("stream", StringComparison.OrdinalIgnoreCase));

        var mutations = backend.MutationCount;
        var retry = await target.WriteAsync(context, new BackendPlaylistWriteRequest(
            BackendPlaylistWriteMode.Reconcile, request.Metadata, request.OrderedBackendItemIds,
            "sub-sync-1", "p1", expectedRevision: result.Value.Snapshot.NativeRevision,
            syncOwnedBackendItemIds: ["a", "b", "c"], removeStaleSyncOwnedItems: true), default);
        Assert.True(retry.IsSuccess);
        Assert.False(retry.Value!.Changed);
        Assert.Equal(mutations, backend.MutationCount);
    }

    [Fact]
    public async Task Subsonic_read_retains_native_entry_json()
    {
        var backend = new SubsonicFakeBackend("p1", "Mix", ["a"]);
        var target = new SubsonicPlaylistTarget(new HttpClient(backend), new Uri("https://subsonic.test/"));

        var result = await target.ReadAsync(Context(), "p1", default);

        var raw = Assert.Single(result.Value!.Members).NativeEntryJson;
        Assert.NotNull(raw);
        using var entry = JsonDocument.Parse(raw);
        Assert.Equal("artist-a", entry.RootElement.GetProperty("artistId").GetString());
        Assert.Equal("album-a", entry.RootElement.GetProperty("albumId").GetString());
        Assert.Equal("cover-a", entry.RootElement.GetProperty("coverArt").GetString());
        Assert.Equal("native", entry.RootElement.GetProperty("provider").GetString());
        Assert.Equal("unknown-a", entry.RootElement.GetProperty("unknownField").GetString());
    }

    [Fact]
    public async Task Subsonic_read_items_preserves_requested_order_native_fields_auth_and_failures()
    {
        var backend = new SubsonicFakeBackend("p1", "Mix", ["a", "b"]);
        var target = new SubsonicPlaylistTarget(
            new HttpClient(backend),
            new Uri("https://subsonic.test/"),
            new FakeAuthenticationResolver(form:
            [
                Pair("u", "alice"), Pair("t", "hash"), Pair("s", "salt"),
                Pair("v", "1.16.1"), Pair("c", "allstarr")
            ]));

        var result = await target.ReadItemsAsync(Context(), ["b", "a", "b"], default);

        Assert.True(result.IsSuccess);
        var members = result.Value!;
        Assert.Equal(["b", "a"], members.Select(item => item.BackendItemId));
        Assert.Equal([180_000L, 180_000L], members.Select(item => item.DurationMilliseconds));
        using var raw = JsonDocument.Parse(members[0].NativeEntryJson!);
        Assert.Equal("artist-b", raw.RootElement.GetProperty("artistId").GetString());
        Assert.Equal("album-b", raw.RootElement.GetProperty("albumId").GetString());
        Assert.Equal("cover-b", raw.RootElement.GetProperty("coverArt").GetString());
        Assert.Equal("native", raw.RootElement.GetProperty("provider").GetString());
        Assert.Equal("unknown-b", raw.RootElement.GetProperty("unknownField").GetString());
        Assert.All(backend.Requests.Where(item => item.Path == "getSong"), request =>
        {
            Assert.Equal("alice", request.Parameters["u"].Single());
            Assert.Equal("hash", request.Parameters["t"].Single());
            Assert.Equal("salt", request.Parameters["s"].Single());
            Assert.Equal("json", request.Parameters["f"].Single());
        });

        backend.ForcedStatus = HttpStatusCode.Forbidden;
        var unauthorized = await target.ReadItemsAsync(Context(), ["a"], default);
        Assert.Equal(BackendPlaylistTargetStatus.Unauthorized, unauthorized.Status);

        backend.ForcedStatus = null;
        backend.ProtocolFailureCode = 40;
        var failed = await target.ReadItemsAsync(Context(), ["a"], default);
        Assert.Equal(BackendPlaylistTargetStatus.BackendFailure, failed.Status);
        Assert.Equal("subsonic-40", failed.ErrorCode);

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var cancelled = await target.ReadItemsAsync(Context(), ["a"], cancellation.Token);
        Assert.Equal(BackendPlaylistTargetStatus.Cancelled, cancelled.Status);
    }

    [Fact]
    public async Task Subsonic_recreate_is_staged_duplicate_safe_and_protocol_failure_is_preserved()
    {
        var backend = new SubsonicFakeBackend("p1", "Mix", ["a"]);
        var target = new SubsonicPlaylistTarget(new HttpClient(backend), new Uri("https://subsonic.test/"));
        var recreated = await target.WriteAsync(Context(), new BackendPlaylistWriteRequest(
            BackendPlaylistWriteMode.Recreate, new BackendPlaylistMetadata("Fresh"),
            ["b", "b", "a"], "sub-sync-2", "p1"), default);
        Assert.True(recreated.IsSuccess);
        Assert.True(recreated.Value!.ReplacementRequiresCleanup);
        Assert.Equal(["b", "a"], recreated.Value.Snapshot.Members.Select(member => member.BackendItemId));
        Assert.Equal(["a"], backend.Playlists["p1"].Members);

        backend.ProtocolFailureCode = 40;
        var failed = await target.ReadAsync(Context(), "p1", default);
        Assert.Equal(BackendPlaylistTargetStatus.BackendFailure, failed.Status);
        Assert.Equal(HttpStatusCode.OK, failed.UpstreamStatus);
        Assert.Equal("subsonic-40", failed.ErrorCode);

        backend.ProtocolFailureCode = null;
        backend.ForcedStatus = HttpStatusCode.Unauthorized;
        var unauthorized = await target.ReadAsync(Context(), "p1", default);
        Assert.Equal(BackendPlaylistTargetStatus.Unauthorized, unauthorized.Status);
        Assert.Equal(HttpStatusCode.Unauthorized, unauthorized.UpstreamStatus);
    }

    [Fact]
    public async Task Subsonic_revision_conflict_and_cancellation_never_mutate()
    {
        var backend = new SubsonicFakeBackend("p1", "Mix", ["a"]);
        var target = new SubsonicPlaylistTarget(new HttpClient(backend), new Uri("https://subsonic.test/"));
        var conflict = await target.WriteAsync(Context(), new BackendPlaylistWriteRequest(
            BackendPlaylistWriteMode.Reconcile, new BackendPlaylistMetadata("Mix"),
            ["b"], "sub-sync-conflict", "p1", expectedRevision: "old"), default);
        Assert.Equal(BackendPlaylistTargetStatus.Conflict, conflict.Status);
        Assert.Equal(0, backend.MutationCount);

        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();
        var cancelled = await target.WriteAsync(Context(), new BackendPlaylistWriteRequest(
            BackendPlaylistWriteMode.Reconcile, new BackendPlaylistMetadata("Mix"),
            ["b"], "sub-sync-cancel", "p1"), cancellation.Token);
        Assert.Equal(BackendPlaylistTargetStatus.Cancelled, cancelled.Status);
        Assert.Equal(0, backend.MutationCount);
    }

    private static BackendPlaylistTargetContext Context() => new("backend-1", "user-1", "credential-ref-1");
    private static KeyValuePair<string, string> Pair(string key, string value) => new(key, value);

    private sealed class FakeAuthenticationResolver(
        IReadOnlyDictionary<string, string>? headers = null,
        IReadOnlyList<KeyValuePair<string, string>>? form = null,
        bool actsAsUser = true) : IBackendPlaylistAuthenticationResolver
    {
        public ValueTask<BackendPlaylistAuthentication> ResolveAsync(BackendPlaylistTargetContext context, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new BackendPlaylistAuthentication(headers ?? new Dictionary<string, string>(), form ?? [])
            {
                ActsAsUser = actsAsUser
            });
    }

    internal sealed record RequestRecord(string Path, string? AuthToken, IReadOnlyDictionary<string, string[]> Parameters, string? Authorization = null);

    internal sealed class JellyfinFakeBackend : HttpMessageHandler
    {
        public JellyfinFakeBackend(string id, string name, IReadOnlyList<string> members)
        {
            _initialId = id;
            Playlists[id] = new PlaylistState(name, members.ToList());
        }

        private readonly string _initialId;
        public bool EmptyNewPlaylistArtwork { get; set; }
        public HashSet<string> MissingItemIds { get; } = [];
        // Jellyfin 10.11 has no insert position: every add lands at the end and only a move puts it in place.
        public bool AppendsEveryAdd { get; set; }
        public Dictionary<string, string> ItemTypes { get; } = [];

        public Dictionary<string, PlaylistState> Playlists { get; } = [];
        public ConcurrentQueue<RequestRecord> Requests { get; } = new();
        public HttpStatusCode? ForcedStatus { get; set; }
        public int MutationCount { get; private set; }
        public bool ArtworkWritten { get; private set; }
        public byte[]? ExistingArtwork { get; set; }
        public bool DiscardArtworkUpload { get; set; }
        public string? UploadContentType { get; private set; }
        public bool UseArtworkHashTag { get; set; }
        private string? ArtworkTag => UseArtworkHashTag && ExistingArtwork != null
            ? Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(ExistingArtwork)) : null;
        public bool ListArtwork { get; set; }
        public bool FailNextMetadata { get; set; }
        public bool TimeoutNextMetadata { get; set; }
        public HttpStatusCode EditProbeStatus { get; set; } = HttpStatusCode.NoContent;
        public bool RejectUserOperations { get; set; }
        public HttpStatusCode? RejectSavedToken { get; set; }
        public bool RejectTokenAfterCreate { get; set; }
        public string? FailDeleteId { get; set; }
        private int _nextId = 2;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var path = request.RequestUri!.AbsolutePath.Trim('/');
            var query = ParseQuery(request.RequestUri.Query);
            Requests.Enqueue(new(path, request.Headers.TryGetValues("X-Emby-Token", out var values) ? values.Single() : null, query, request.Headers.Authorization?.ToString()));
            if (RejectSavedToken != null && request.Headers.Authorization?.ToString().Contains("fixture-token", StringComparison.Ordinal) == true)
                return new(RejectSavedToken.Value);
            if (ForcedStatus != null) return new(ForcedStatus.Value);

            if (request.Method == HttpMethod.Get && path.EndsWith("/Images/Primary", StringComparison.Ordinal))
                return ExistingArtwork == null || EmptyNewPlaylistArtwork && path.Split('/')[1] != _initialId &&
                    !Playlists[path.Split('/')[1]].Artwork ? new(HttpStatusCode.NotFound) :
                    new(HttpStatusCode.OK) { Content = new ByteArrayContent(ExistingArtwork) };

            // The listener's own reads: Items?userId= and Items/{id}?userId=. The older Users/{id}/Items routes are not
            // answered, as on Jellyfin 12.
            if (request.Method == HttpMethod.Get && path.Split('/') is ["Items"] or ["Items", _] && query.ContainsKey("userId"))
            {
                var parts = path.Split('/');
                if (parts.Length == 2)
                {
                    var id = parts[1];
                    return Json(new { Id = id, Name = Playlists[id].Name, Overview = Playlists[id].Description, ImageTags = new { Primary = UseArtworkHashTag ? ArtworkTag : Playlists[id].Artwork ? "art" : null } });
                }
                if (query.ContainsKey("Ids"))
                    return Json(new
                    {
                        Items = SplitCsv(query, "Ids").Where(id => !MissingItemIds.Contains(id) &&
                                (!query.TryGetValue("IncludeItemTypes", out var types) || types.Contains(ItemTypes.GetValueOrDefault(id, "Audio"))))
                            .Select(id => new { Id = id, Name = $"Song {id}", Type = ItemTypes.GetValueOrDefault(id, "Audio") }).ToArray()
                    });
                return Json(new
                {
                    Items = Playlists.Select(pair => new
                    {
                        Id = pair.Key,
                        Name = pair.Value.Name,
                        ChildCount = pair.Value.Members.Count,
                        ImageTags = new { Primary = UseArtworkHashTag ? ArtworkTag : ListArtwork ? "art" : null }
                    }).ToArray()
                });
            }
            if (request.Method == HttpMethod.Get && path.StartsWith("Playlists/", StringComparison.Ordinal) && path.EndsWith("/Items", StringComparison.Ordinal))
            {
                var id = path.Split('/')[1];
                var playlistMembers = Playlists[id].Members.Skip(query.TryGetValue("StartIndex", out var start) ? int.Parse(start.Single()) : 0)
                    .Take(query.TryGetValue("Limit", out var limit) ? int.Parse(limit.Single()) : int.MaxValue);
                return Json(new
                {
                    Items = playlistMembers.Select(item => new
                    {
                        Id = item,
                        Name = $"Song {item}",
                        Artists = new[] { "Artist" },
                        PlaylistItemId = $"entry-{item}",
                        RunTimeTicks = 180_000L * TimeSpan.TicksPerMillisecond
                    }).ToArray(),
                    TotalRecordCount = Playlists[id].Members.Count
                });
            }
            if (request.Method == HttpMethod.Delete && path.StartsWith("Items/", StringComparison.Ordinal))
            {
                var id = path.Split('/')[1];
                if (id == FailDeleteId) return new(HttpStatusCode.ServiceUnavailable);
                Playlists.Remove(id);
                return new(HttpStatusCode.NoContent);
            }
            if (request.Method == HttpMethod.Post && path == "Playlists")
            {
                MutationCount++;
                var id = $"p{_nextId++}";
                Playlists[id] = new(query["Name"].Single(), SplitCsv(query, "Ids"));
                if (RejectTokenAfterCreate) RejectSavedToken = HttpStatusCode.Unauthorized;
                return Json(new { Id = id });
            }
            if (RejectUserOperations && (request.Method == HttpMethod.Delete || path.Contains("/Move/", StringComparison.Ordinal)))
                return new(HttpStatusCode.BadRequest);
            if (request.Method == HttpMethod.Delete && path.EndsWith("/Items", StringComparison.Ordinal))
            {
                MutationCount++;
                var state = Playlists[path.Split('/')[1]];
                var ids = SplitCsv(query, "EntryIds").Select(value => value.Replace("entry-", "", StringComparison.Ordinal)).ToHashSet();
                state.Members.RemoveAll(ids.Contains);
                return new(HttpStatusCode.NoContent);
            }
            if (request.Method == HttpMethod.Post && path.EndsWith("/Items", StringComparison.Ordinal))
            {
                if (!query.ContainsKey("Ids")) return new(EditProbeStatus);
                MutationCount++;
                var members = Playlists[path.Split('/')[1]].Members;
                var position = !AppendsEveryAdd && query.TryGetValue("position", out var positions)
                    ? Math.Clamp(int.Parse(positions.Single()), 0, members.Count)
                    : members.Count;
                // Jellyfin leaves out, without an error, a song it does not have.
                members.InsertRange(position, SplitCsv(query, "Ids").Where(id => !MissingItemIds.Contains(id)));
                return new(HttpStatusCode.NoContent);
            }
            if (request.Method == HttpMethod.Post && path.Contains("/Move/", StringComparison.Ordinal))
            {
                MutationCount++;
                var parts = path.Split('/');
                var state = Playlists[parts[1]];
                var item = parts[3].Replace("entry-", "", StringComparison.Ordinal);
                state.Members.Remove(item);
                state.Members.Insert(int.Parse(parts[5]), item);
                return new(HttpStatusCode.NoContent);
            }
            if (request.Method == HttpMethod.Post && path.StartsWith("Items/", StringComparison.Ordinal) && path.EndsWith("/Images/Primary", StringComparison.Ordinal))
            {
                MutationCount++;
                Playlists[path.Split('/')[1]].Artwork = ArtworkWritten = true;
                UploadContentType = request.Content!.Headers.ContentType?.MediaType;
                byte[] decoded;
                try { decoded = Convert.FromBase64String(await request.Content.ReadAsStringAsync(cancellationToken)); }
                catch (FormatException) { return new(HttpStatusCode.InternalServerError); }
                ExistingArtwork = DiscardArtworkUpload ? [] : decoded;
                return new(HttpStatusCode.NoContent);
            }
            if (request.Method == HttpMethod.Post && path.StartsWith("Items/", StringComparison.Ordinal))
            {
                MutationCount++;
                if (TimeoutNextMetadata)
                {
                    TimeoutNextMetadata = false;
                    throw new TaskCanceledException("Fixture metadata timeout");
                }
                if (FailNextMetadata)
                {
                    FailNextMetadata = false;
                    return new(HttpStatusCode.ServiceUnavailable);
                }
                var state = Playlists[path.Split('/')[1]];
                using var document = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
                state.Name = document.RootElement.GetProperty("name").GetString()!;
                state.Description = document.RootElement.GetProperty("overview").GetString();
                return new(HttpStatusCode.NoContent);
            }
            return new(HttpStatusCode.NotFound);
        }

        private static HttpResponseMessage Json(object body) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
        };

        private static List<string> SplitCsv(IReadOnlyDictionary<string, string[]> query, string key) =>
            query.TryGetValue(key, out var values) ? values.Single().Split(',', StringSplitOptions.RemoveEmptyEntries).ToList() : [];
    }

    private sealed class SubsonicFakeBackend : HttpMessageHandler
    {
        public SubsonicFakeBackend(string id, string name, IReadOnlyList<string> members) =>
            Playlists[id] = new PlaylistState(name, members.ToList());

        public Dictionary<string, PlaylistState> Playlists { get; } = [];
        public ConcurrentQueue<RequestRecord> Requests { get; } = new();
        public int MutationCount { get; private set; }
        public int? ProtocolFailureCode { get; set; }
        public string? PlaylistOwner { get; set; } = "user-1";
        public bool ReturnCreatedId { get; set; } = true;
        public int? UpdateFailureCode { get; set; }
        public HttpStatusCode? ForcedStatus { get; set; }
        private int _nextId = 2;
        private int _revision = 1;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (ForcedStatus != null) return new(ForcedStatus.Value);
            var parameters = ParseQuery(await request.Content!.ReadAsStringAsync(cancellationToken));
            var endpoint = Path.GetFileNameWithoutExtension(request.RequestUri!.AbsolutePath);
            Requests.Enqueue(new(endpoint, null, parameters));
            if (ProtocolFailureCode != null) return Json(new { status = "failed", error = new { code = ProtocolFailureCode, message = "denied" } });
            if (endpoint == "getPlaylists")
                return Json(new { status = "ok", playlists = new { playlist = Playlists.Select(pair => Summary(pair.Key, pair.Value)).ToArray() } });
            if (endpoint == "getPlaylist")
            {
                var id = parameters["id"].Single();
                var state = Playlists[id];
                return Json(new
                {
                    status = "ok",
                    playlist = new
                    {
                        id,
                        name = state.Name,
                        comment = state.Description,
                        changed = $"r{state.Revision}",
                        owner = PlaylistOwner,
                        songCount = state.Members.Count,
                        duration = state.Members.Count * 180,
                        entry = state.Members.Select(item => new
                        {
                            id = item,
                            duration = 180,
                            artistId = $"artist-{item}",
                            albumId = $"album-{item}",
                            coverArt = $"cover-{item}",
                            provider = "native",
                            unknownField = $"unknown-{item}"
                        }).ToArray()
                    }
                });
            }
            if (endpoint == "getSong")
            {
                var id = parameters["id"].Single();
                return Json(new
                {
                    status = "ok",
                    song = new
                    {
                        id,
                        title = $"Song {id}",
                        duration = 180,
                        artistId = $"artist-{id}",
                        albumId = $"album-{id}",
                        coverArt = $"cover-{id}",
                        provider = "native",
                        unknownField = $"unknown-{id}"
                    }
                });
            }
            if (endpoint == "updatePlaylist")
            {
                if (UpdateFailureCode != null) return Json(new { status = "failed", error = new { code = UpdateFailureCode } });
                MutationCount++;
                var state = Playlists[parameters["playlistId"].Single()];
                if (parameters.TryGetValue("name", out var names)) state.Name = names.Single();
                if (parameters.TryGetValue("comment", out var comments)) state.Description = comments.Single();
                state.Revision = ++_revision;
                return Json(new { status = "ok" });
            }
            if (endpoint == "createPlaylist")
            {
                MutationCount++;
                var members = parameters.TryGetValue("songId", out var songs) ? songs.ToList() : [];
                if (parameters.TryGetValue("playlistId", out var ids))
                {
                    var state = Playlists[ids.Single()];
                    state.Members = members;
                    state.Revision = ++_revision;
                }
                else
                {
                    var id = $"p{_nextId++}";
                    Playlists[id] = new(parameters["name"].Single(), members) { Revision = ++_revision };
                    return ReturnCreatedId ? Json(new { status = "ok", playlist = Summary(id, Playlists[id]) }) : Json(new { status = "ok" });
                }
                return Json(new { status = "ok" });
            }
            return new(HttpStatusCode.NotFound);
        }

        private static object Summary(string id, PlaylistState state) => new
        {
            id,
            name = state.Name,
            changed = $"r{state.Revision}",
            songCount = state.Members.Count,
            duration = state.Members.Count * 180
        };
        private static HttpResponseMessage Json(object response) => new(HttpStatusCode.OK)
        {
            Content = new StringContent(JsonSerializer.Serialize(new Dictionary<string, object> { ["subsonic-response"] = response }), Encoding.UTF8, "application/json")
        };
    }

    internal sealed class PlaylistState(string name, List<string> members)
    {
        public string Name { get; set; } = name;
        public string? Description { get; set; }
        public bool Artwork { get; set; }
        public List<string> Members { get; set; } = members;
        public int Revision { get; set; } = 1;
    }

    private static Dictionary<string, string[]> ParseQuery(string query)
    {
        return query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries)
            .Select(part => part.Split('=', 2))
            .Select(part => new KeyValuePair<string, string>(
                Uri.UnescapeDataString(part[0].Replace('+', ' ')),
                Uri.UnescapeDataString((part.Length == 2 ? part[1] : "").Replace('+', ' '))))
            .GroupBy(pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Select(pair => pair.Value).ToArray(), StringComparer.OrdinalIgnoreCase);
    }
}
