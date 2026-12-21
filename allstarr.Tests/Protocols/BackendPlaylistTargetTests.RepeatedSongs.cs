using allstarr.Core.Playlists.Targets;

namespace allstarr.Tests;

public sealed partial class BackendPlaylistTargetTests
{
    [Fact]
    public void FinalOrderKeepsTheListenersOtherCopiesOfASong()
    {
        var request = new BackendPlaylistWriteRequest(BackendPlaylistWriteMode.Reconcile, new BackendPlaylistMetadata("Mix"),
            ["b", "a"], "repeat-1", "p1", syncOwnedBackendItemIds: ["a", "stale"], removeStaleSyncOwnedItems: true);

        Assert.Equal(["b", "a", "manual", "a", "stale"],
            request.FinalOrder(["a", "manual", "a", "stale", "stale"]));
        Assert.Equal(["b", "a", "manual", "a", "stale", "stale"],
            new BackendPlaylistWriteRequest(BackendPlaylistWriteMode.Reconcile, new BackendPlaylistMetadata("Mix"),
                ["b", "a"], "repeat-2", "p1", syncOwnedBackendItemIds: ["a", "stale"])
                .FinalOrder(["a", "manual", "a", "stale", "stale"]));
    }

    [Fact]
    public async Task SubsonicReconcileKeepsAManualSecondCopyOfASyncedSong()
    {
        var backend = new SubsonicFakeBackend("p1", "Mix", ["manual", "a", "a", "stale"]);
        var target = new SubsonicPlaylistTarget(
            new HttpClient(backend),
            new Uri("https://navidrome.test/"),
            new FakeAuthenticationResolver(form: [Pair("u", "alice"), Pair("t", "hash"), Pair("s", "salt"), Pair("v", "1.16.1"), Pair("c", "allstarr")]));
        var context = Context();
        var before = (await target.ReadAsync(context, "p1", default)).Value!;

        var result = await target.WriteAsync(context, new BackendPlaylistWriteRequest(
            BackendPlaylistWriteMode.Reconcile, new BackendPlaylistMetadata("Mix"), ["a"], "repeat-sub", "p1",
            expectedRevision: before.NativeRevision, syncOwnedBackendItemIds: ["a", "stale"], removeStaleSyncOwnedItems: true), default);

        Assert.True(result.IsSuccess);
        Assert.Equal(["a", "manual", "a"], result.Value!.Snapshot.Members.Select(member => member.BackendItemId));
    }
}
