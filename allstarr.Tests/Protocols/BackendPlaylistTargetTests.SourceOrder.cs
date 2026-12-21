using allstarr.Core.Playlists.Targets;

namespace allstarr.Tests;

public sealed partial class BackendPlaylistTargetTests
{
    [Fact]
    public async Task Jellyfin_without_insert_positions_moves_a_new_top_song_to_the_top()
    {
        // A source that lists its newest song first: the new song belongs at the top, not where Jellyfin adds it.
        var backend = new JellyfinFakeBackend("p1", "Favorites", ["a", "b", "c"]) { AppendsEveryAdd = true };
        var target = new JellyfinPlaylistTarget(new HttpClient(backend), new Uri("https://jellyfin.test/"),
            new FakeAuthenticationResolver());

        var result = await target.WriteAsync(Context(), new BackendPlaylistWriteRequest(
            BackendPlaylistWriteMode.Reconcile, new("Favorites"), ["new", "a", "b", "c"], "sync-new-top", "p1",
            syncOwnedBackendItemIds: ["a"], removeStaleSyncOwnedItems: true), default);

        Assert.True(result.IsSuccess);
        Assert.Equal(["new", "a", "b", "c"], backend.Playlists["p1"].Members);
        Assert.Empty(result.Value!.UnsupportedMetadataFields);
        Assert.Contains(backend.Requests, item => item.Path == "Playlists/p1/Items/entry-new/Move/0");
    }

    [Fact]
    public async Task Jellyfin_song_the_server_no_longer_has_does_not_stop_the_others_being_put_in_order()
    {
        var backend = new JellyfinFakeBackend("p1", "Favorites", ["b", "a"]) { AppendsEveryAdd = true };
        backend.MissingItemIds.Add("gone");
        var target = new JellyfinPlaylistTarget(new HttpClient(backend), new Uri("https://jellyfin.test/"),
            new FakeAuthenticationResolver());

        var result = await target.WriteAsync(Context(), new BackendPlaylistWriteRequest(
            BackendPlaylistWriteMode.Reconcile, new("Favorites"), ["new", "a", "gone", "b"], "sync-gone", "p1"), default);

        Assert.True(result.IsSuccess);
        Assert.Equal(["new", "a", "b"], backend.Playlists["p1"].Members);
        Assert.Equal(["new", "a", "b"], result.Value!.Snapshot.Members.Select(member => member.BackendItemId));
    }
}
