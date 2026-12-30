using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using allstarr.Core.Enrichment;
using allstarr.Core.Identity;
using allstarr.Core.Jobs;
using allstarr.Core.Operations;
using allstarr.Core.Playlists.Targets;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Models.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace allstarr.Tests;

public sealed class MetadataEnrichmentTests
{
    [Fact]
    public async Task ManagedWriter_RecoversWhenApplicationTransitionFailsAfterOwnershipUpdate()
    {
        var root = Path.Combine(Path.GetTempPath(), "allstarr-enrichment-writer", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "track.flac");
            await File.WriteAllTextAsync(path, "original");
            var original = Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(path)));
            var mutator = new AppendingMutator();
            var operations = new allstarr.Core.ManagedFiles.PhysicalManagedFileOperations();
            Assert.True(operations.TryGetFileIdentity(path, out var originalIdentity));
            var writer = new TagLibManagedMetadataWriter(mutator, operations);
            var artifact = new ManagedMetadataArtifact(path, original)
            {
                TargetRootPath = root,
                FileSystemDeviceId = originalIdentity.DeviceId,
                FileSystemFileId = originalIdentity.FileId,
                OperationFingerprint = new string('b', 64)
            };

            var written = await writer.WriteAsync(artifact, new Dictionary<string, string> { ["title"] = "Tagged" }, default);

            Assert.False(written.Reused);
            Assert.NotEqual(original, written.ContentSha256);
            Assert.NotEqual(originalIdentity.FileId, written.FileSystemFileId);
            Assert.Equal("original\ntagged", await File.ReadAllTextAsync(path));
            Assert.NotEqual(path, mutator.LastAppliedPath);
            Assert.NotNull(written.Lease);
            await written.Lease!.DisposeAsync(); // Simulate a crash after the swap but before DB commit.

            var retryArtifact = artifact with
            {
                FileSystemDeviceId = written.FileSystemDeviceId,
                FileSystemFileId = written.FileSystemFileId
            };
            var recovered = await writer.WriteAsync(retryArtifact,
                new Dictionary<string, string> { ["title"] = "Tagged" }, default);
            Assert.True(recovered.Reused);
            Assert.Equal(written.ContentSha256, recovered.ContentSha256);
            Assert.Equal(1, mutator.ApplyCount);
            await recovered.Lease!.CommitAsync(default);
            Assert.DoesNotContain(Directory.EnumerateFiles(root), item => item != path);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public async Task ManagedWriter_RejectsAncestorSymlinkSwapWithoutTouchingOutsideFile()
    {
        if (OperatingSystem.IsWindows()) return;
        var root = Path.Combine(Path.GetTempPath(), "allstarr-enrichment-symlink", Guid.NewGuid().ToString("N"));
        var managed = Path.Combine(root, "managed");
        var outside = Path.Combine(root, "outside");
        Directory.CreateDirectory(managed);
        Directory.CreateDirectory(outside);
        try
        {
            var outsideFile = Path.Combine(outside, "track.flac");
            await File.WriteAllTextAsync(outsideFile, "outside-safe");
            Directory.CreateSymbolicLink(Path.Combine(managed, "Artist"), outside);
            var path = Path.Combine(managed, "Artist", "track.flac");
            var hash = Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(outsideFile)));
            var writer = new TagLibManagedMetadataWriter(new AppendingMutator(),
                new allstarr.Core.ManagedFiles.PhysicalManagedFileOperations());

            await Assert.ThrowsAsync<IOException>(() => writer.WriteAsync(new(path, hash)
            {
                TargetRootPath = managed,
                OperationFingerprint = new string('c', 64)
            }, new Dictionary<string, string> { ["title"] = "Tagged" }, default));

            Assert.Equal("outside-safe", await File.ReadAllTextAsync(outsideFile));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task ManagedWriter_DoesNotTreatExternalSameTagEditAsCompletedSwap()
    {
        var root = Path.Combine(Path.GetTempPath(), "allstarr-enrichment-external", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "track.flac");
            await File.WriteAllTextAsync(path, "original");
            var original = Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(path)));
            await File.AppendAllTextAsync(path, "\ntagged");
            var writer = new TagLibManagedMetadataWriter(new AppendingMutator(),
                new allstarr.Core.ManagedFiles.PhysicalManagedFileOperations());

            await Assert.ThrowsAsync<IOException>(() => writer.WriteAsync(new(path, original)
            {
                TargetRootPath = root,
                OperationFingerprint = new string('d', 64)
            }, new Dictionary<string, string> { ["title"] = "Tagged" }, default));

            Assert.Equal("original\ntagged", await File.ReadAllTextAsync(path));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public async Task ManagedWriter_DifferentOperationCannotAdoptOrOverwritePendingSwap()
    {
        var root = Path.Combine(Path.GetTempPath(), "allstarr-enrichment-conflict", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "track.flac");
            await File.WriteAllTextAsync(path, "original");
            var original = Convert.ToHexStringLower(SHA256.HashData(await File.ReadAllBytesAsync(path)));
            var operations = new allstarr.Core.ManagedFiles.PhysicalManagedFileOperations();
            Assert.True(operations.TryGetFileIdentity(path, out var identity));
            var writer = new TagLibManagedMetadataWriter(new AppendingMutator(), operations);
            var first = await writer.WriteAsync(new(path, original)
            {
                TargetRootPath = root,
                FileSystemDeviceId = identity.DeviceId,
                FileSystemFileId = identity.FileId,
                OperationFingerprint = new string('e', 64)
            }, new Dictionary<string, string> { ["title"] = "First" }, default);
            await first.Lease!.DisposeAsync();

            await Assert.ThrowsAsync<IOException>(() => writer.WriteAsync(new(path, original)
            {
                TargetRootPath = root,
                FileSystemDeviceId = identity.DeviceId,
                FileSystemFileId = identity.FileId,
                OperationFingerprint = new string('f', 64)
            }, new Dictionary<string, string> { ["title"] = "Second" }, default));

            Assert.Equal("original\ntagged", await File.ReadAllTextAsync(path));
        }
        finally { Directory.Delete(root, true); }
    }

    [Fact]
    public void TagMutator_WritesPicardCompatibleMusicBrainzFields()
    {
        var tag = new Mock<TagLib.Tag>();
        tag.SetupAllProperties();
        var values = new Dictionary<string, string>
        {
            ["musicbrainz_recordingid"] = "31e68c1d-31f9-432c-a3a4-13aef4a53833",
            ["musicbrainz_releaseid"] = "41e68c1d-31f9-432c-a3a4-13aef4a53833",
            ["musicbrainz_releasegroupid"] = "51e68c1d-31f9-432c-a3a4-13aef4a53833",
            ["musicbrainz_artistid"] = "61e68c1d-31f9-432c-a3a4-13aef4a53833"
        };

        TagLibManagedTagFileMutator.ApplyTags(tag.Object, values);

        Assert.Equal(values["musicbrainz_recordingid"], tag.Object.MusicBrainzTrackId);
        Assert.Equal(values["musicbrainz_releaseid"], tag.Object.MusicBrainzReleaseId);
        Assert.Equal(values["musicbrainz_releasegroupid"], tag.Object.MusicBrainzReleaseGroupId);
        Assert.Equal(values["musicbrainz_artistid"], tag.Object.MusicBrainzArtistId);
    }

    [Fact]
    public async Task JellyfinRefresh_ScansOnlyTheLibraryTheSongsWentInto()
    {
        var handler = new RecordingHandler("{}");
        var refresher = new JellyfinLibraryRefresher(new HttpClient(handler),
            new JellyfinSettings { Url = "https://jellyfin.test", ApiKey = "secret" });
        var result = await refresher.RefreshAsync(Context(ProtocolKind.Jellyfin), new("music"), default);
        Assert.True(result.Accepted);
        var request = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("/Items/music/Refresh", request.RequestUri!.AbsolutePath);
        var query = Microsoft.AspNetCore.WebUtilities.QueryHelpers.ParseQuery(request.RequestUri.Query);
        Assert.Equal(("true", "Default", "false", "false"),
            (query["Recursive"].ToString(), query["MetadataRefreshMode"].ToString(), query["ReplaceAllMetadata"].ToString(), query["ReplaceAllImages"].ToString()));
        Assert.Null(request.Content);
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound)]
    [InlineData(HttpStatusCode.BadRequest)]
    public async Task JellyfinRefresh_ScansEveryLibraryWhenTheServerDoesNotKnowTheLibrary(HttpStatusCode unknown)
    {
        var handler = new RecordingHandler("{}", request => request.RequestUri!.AbsolutePath.StartsWith("/Items/", StringComparison.Ordinal) ? unknown : HttpStatusCode.NoContent);
        var refresher = new JellyfinLibraryRefresher(new HttpClient(handler),
            new JellyfinSettings { Url = "https://jellyfin.test", ApiKey = "secret" });
        Assert.True((await refresher.RefreshAsync(Context(ProtocolKind.Jellyfin), new("music"), default)).Accepted);
        Assert.Equal(["/Items/music/Refresh", "/Library/Refresh"], handler.Requests.Select(request => request.RequestUri!.AbsolutePath));

        // A server that fails for another reason is asked again later, not scanned in full.
        var failing = new RecordingHandler("{}", _ => HttpStatusCode.ServiceUnavailable);
        await Assert.ThrowsAsync<HttpRequestException>(() => new JellyfinLibraryRefresher(new HttpClient(failing),
            new JellyfinSettings { Url = "https://jellyfin.test", ApiKey = "secret" }).RefreshAsync(Context(ProtocolKind.Jellyfin), new("music"), default));
        Assert.Single(failing.Requests);
    }

    [Fact]
    public async Task SubsonicRefresh_UsesEphemeralCredentialAndSurfacesBackendFailure()
    {
        var successHandler = new RecordingHandler("""{"subsonic-response":{"status":"ok","scanStatus":{"count":3}}}""");
        var refresher = new SubsonicLibraryRefresher(new HttpClient(successHandler),
            new SubsonicSettings { Url = "https://navidrome.test" }, new AuthenticationResolver());
        var result = await refresher.RefreshAsync(Context(ProtocolKind.Subsonic), new("music", Guid.CreateVersion7()), default);
        Assert.Equal("3", result.NativeScanId);
        Assert.DoesNotContain("password", successHandler.Request!.RequestUri!.ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("p=password", successHandler.Body, StringComparison.Ordinal);

        var failure = new SubsonicLibraryRefresher(new HttpClient(new RecordingHandler(
            """{"subsonic-response":{"status":"failed"}}""")), new SubsonicSettings { Url = "https://navidrome.test" }, new AuthenticationResolver());
        await Assert.ThrowsAsync<HttpRequestException>(() => failure.RefreshAsync(Context(ProtocolKind.Subsonic), new("music", Guid.CreateVersion7()), default));
    }

    [Fact]
    public void Resolver_UsesExactProtocolAndRejectsMissingAdapter()
    {
        var fake = new FakeRefresher();
        var resolver = new BackendLibraryRefresherResolver([fake]);
        Assert.Same(fake, resolver.Resolve(ProtocolKind.Jellyfin));
        Assert.Throws<NotSupportedException>(() => resolver.Resolve(ProtocolKind.Subsonic));
    }

    [Fact]
    public async Task RefreshJob_RejectsForeignBackendPrincipalWithoutCallingBackend()
    {
        var root = Path.Combine(Path.GetTempPath(), "allstarr-refresh-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            await using var database = await SqliteTestDatabase.CreateAsync();
            var factory = new DbFactory(database.Options);
            var user = Guid.CreateVersion7();
            await using (var db = await factory.CreateDbContextAsync())
            {
                db.Users.Add(new UserRecord
                {
                    Id = user,
                    DisplayName = "Foreign",
                    Enabled = true,
                    BackendType = "jellyfin",
                    BackendInstanceId = "backend",
                    BackendPrincipalId = "other-principal",
                    CreatedAt = DateTimeOffset.UtcNow,
                    UpdatedAt = DateTimeOffset.UtcNow
                });
                await db.SaveChangesAsync();
            }
            var fake = new FakeRefresher();
            var handler = new BackendLibraryRefreshJobHandler(factory, new([fake]), new Clock(), new TestBackendLibraryAccess(factory, "music"));
            var payload = JsonSerializer.SerializeToElement(new BackendLibraryRefreshJobPayload("music", "backend", "principal"));
            var claim = new DurableJobClaim(Guid.CreateVersion7(), 1, "library.refresh", payload,
                user, null, null, JsonSerializer.SerializeToElement(new { }), "correlation");

            var result = await handler.ExecuteAsync(new(claim,
                Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(
                    new Microsoft.Extensions.DependencyInjection.ServiceCollection())), default);

            Assert.Equal(DurableJobCompletionKind.Failed, result.Kind);
            Assert.Equal("library_refresh_identity_unavailable", result.ErrorCode);
            Assert.Equal(0, fake.Calls);
        }
        finally { Directory.Delete(root, true); }
    }

    private static ProtocolExecutionContext Context(ProtocolKind protocol) => new(protocol, "primary", "principal",
        new AllstarrPrincipal(Guid.CreateVersion7(), protocol == ProtocolKind.Jellyfin ? "jellyfin" : "subsonic",
            "primary", "principal", "Owner", false), "refresh-test", DateTimeOffset.UtcNow.AddMinutes(5), default);

    private sealed class AppendingMutator : IManagedTagFileMutator
    {
        public int ApplyCount { get; private set; }
        public string? LastAppliedPath { get; private set; }

        public void Apply(string path, IReadOnlyDictionary<string, string> tags, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ApplyCount++;
            LastAppliedPath = path;
            File.AppendAllText(path, "\ntagged");
        }

        public bool Matches(string path, IReadOnlyDictionary<string, string> tags) =>
            File.ReadAllText(path).EndsWith("\ntagged", StringComparison.Ordinal);
    }
    private sealed class AuthenticationResolver : IBackendPlaylistAuthenticationResolver
    {
        public ValueTask<BackendPlaylistAuthentication> ResolveAsync(BackendPlaylistTargetContext context, CancellationToken cancellationToken) =>
            ValueTask.FromResult(new BackendPlaylistAuthentication(new Dictionary<string, string>(), [new("u", "user"), new("p", "password")]));
    }
    private sealed class RecordingHandler(string response, Func<HttpRequestMessage, HttpStatusCode>? status = null) : HttpMessageHandler
    {
        public HttpRequestMessage? Request { get; private set; }
        public List<HttpRequestMessage> Requests { get; } = [];
        public string Body { get; private set; } = "";
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Request = request;
            Requests.Add(request);
            Body = request.Content == null ? "" : await request.Content.ReadAsStringAsync(cancellationToken);
            return new(status?.Invoke(request) ?? HttpStatusCode.OK) { Content = new StringContent(response, Encoding.UTF8, "application/json") };
        }
    }
    private sealed class FakeRefresher : IBackendLibraryRefresher
    {
        public int Calls { get; private set; }
        public ProtocolKind Protocol => ProtocolKind.Jellyfin;
        public Task<BackendLibraryRefreshResult> RefreshAsync(ProtocolExecutionContext context, BackendLibraryRefreshRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(Count());
        private BackendLibraryRefreshResult Count() { Calls++; return new(true); }
    }
    private sealed class Clock : IPlatformClock { public DateTimeOffset UtcNow => new(2026, 7, 12, 8, 0, 0, TimeSpan.Zero); }
    private sealed class DbFactory(DbContextOptions<AllstarrDbContext> options) : IDbContextFactory<AllstarrDbContext>
    {
        public AllstarrDbContext CreateDbContext() => new(options);
        public Task<AllstarrDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) => Task.FromResult(CreateDbContext());
    }
}
