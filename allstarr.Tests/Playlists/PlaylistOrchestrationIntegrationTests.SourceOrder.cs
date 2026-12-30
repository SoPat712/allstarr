using allstarr.Providers.Contracts;
using allstarr.Core.Playlists;
using allstarr.Core.Secrets;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Tests;

public sealed partial class PlaylistOrchestrationIntegrationTests
{
    [Fact]
    public async Task ANewSongAtTheTopOfTheSourceGoesToTheTopEvenWhenTheArtworkIsRateLimited()
    {
        var (backend, service) = await ExistingJellyfinPlaylistAsync(["local-1", "local-2"]);
        _source.Artwork = ProviderOutcome<ProviderPlaylistArtwork>.Failure(new ProviderError(ProviderErrorKind.RateLimited, TimeSpan.FromMinutes(1)));
        _source.Snapshot = Snapshot("newest-first",
            Entry(0, "three", "source-3", "Three"), Entry(1, "one", "source-1", "One"), Entry(2, "two", "source-2", "Two"));

        var first = await service.RunAsync(Context(), new(_link, 9101));

        Assert.Equal(["local-3", "local-1", "local-2"], backend.Playlists["existing"].Members);
        Assert.Equal(PlaylistSyncState.PartiallySucceeded, first.State);
        Assert.Equal("artwork_ratelimited", first.ErrorCode);

        _source.Snapshot = Snapshot("newer-first", Entry(0, "four", "source-4", "Four"),
            Entry(1, "three", "source-3", "Three"), Entry(2, "one", "source-1", "One"), Entry(3, "two", "source-2", "Two"));
        await service.RunAsync(Context(), new(_link, 9102));

        Assert.Equal(["local-4", "local-3", "local-1", "local-2"], backend.Playlists["existing"].Members);
        await using var db = await _factory.CreateDbContextAsync();
        // The two songs already in the playlist are the source's own, so the sync owns them too.
        Assert.Equal(["local-1", "local-2", "local-3", "local-4"], await db.PlaylistTargetMemberships.Where(item => item.Active)
            .OrderBy(item => item.TargetEntryId).Select(item => item.TargetEntryId).ToListAsync());
    }

    [Fact]
    public async Task ARematchedSongReplacesTheLibraryCopyTheSyncAddedButKeepsTheListenersOwnSong()
    {
        var (backend, service) = await ExistingJellyfinPlaylistAsync(["manual"]);
        _source.Snapshot = Snapshot("before-rematch", Entry(0, "one", "source-1", "One"), Entry(1, "two", "source-2", "Two"));
        await service.RunAsync(Context(), new(_link, 9201));
        Assert.Equal(["local-1", "local-2", "manual"], backend.Playlists["existing"].Members);

        await using (var db = await _factory.CreateDbContextAsync())
        {
            var second = await db.ExternalMetadataSnapshots.SingleAsync(item => item.ExternalIdHash == Hash("source-2"));
            db.ManualTrackOverrides.Add(Override(second.Id, ManualOverrideDecision.Pin, await TrackAsync("local-3")));
            await db.SaveChangesAsync();
        }
        await service.RunAsync(Context(), new(_link, 9202));

        Assert.Equal(["local-1", "local-3", "manual"], backend.Playlists["existing"].Members);
        await using var verify = await _factory.CreateDbContextAsync();
        var replaced = await verify.PlaylistTargetMemberships.SingleAsync(item => item.TargetEntryId == "local-2");
        Assert.False(replaced.Active);
        Assert.NotNull(replaced.RemovalConfirmedAt);
    }

    // An existing Jellyfin playlist the owner may edit with their saved sign-in, and two more library songs.
    private async Task<(BackendPlaylistTargetTests.JellyfinFakeBackend Backend, PlaylistOrchestrationService Service)>
        ExistingJellyfinPlaylistAsync(IReadOnlyList<string> members)
    {
        await using (var db = await _factory.CreateDbContextAsync())
        {
            var link = await db.PlaylistLinks.SingleAsync();
            link.Mode = PlaylistLinkMode.Hybrid;
            link.TargetPlaylistId = "existing";
            link.DestinationMode = PlaylistDestinationMode.Existing;
            link.MirrorStaleEntries = true;
            db.LibraryTracks.AddRange(Local(Guid.CreateVersion7(), "local-3", "source-3", "Three"),
                Local(Guid.CreateVersion7(), "local-4", "source-4", "Four"));
            await db.SaveChangesAsync();
        }
        var options = new SecretStoreOptions { KeyRingPath = Path.Combine(_database.StorageOptions.DataDirectory, "order-keys.json") };
        var ring = new FileSecretKeyRingProvider(options);
        await ring.CreateIfMissingAsync(false);
        var secrets = new EncryptedSecretStore(_factory, ring, options, new TestClock(_now));
        await secrets.StoreJellyfinPlaylistGrantAsync(Context().Principal!, "owner-fixture-token");
        var backend = new BackendPlaylistTargetTests.JellyfinFakeBackend("existing", "Favorite Songs", members)
        { AppendsEveryAdd = true };
        return (backend, JellyfinService(backend, secrets));
    }

    private async Task<Guid> TrackAsync(string backendItemId)
    {
        await using var db = await _factory.CreateDbContextAsync();
        return await db.LibraryTracks.Where(item => item.BackendItemId == backendItemId).Select(item => item.Id).SingleAsync();
    }
}
