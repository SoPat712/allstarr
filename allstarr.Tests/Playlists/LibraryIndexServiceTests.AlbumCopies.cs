using allstarr.Core.Matching;

namespace allstarr.Tests;

public sealed partial class LibraryIndexServiceTests
{
    [Fact]
    public async Task AnAlbumsServiceSongsReadAsTheLibraryCopiesTheirIsrcNames()
    {
        var viewer = Context(_userA, "principal-a");
        await _service.UpsertAsync(viewer, Input());
        // Never played or saved, so no recording names it; its ISRC still names the library song.
        LibraryRecordingLookup owned = new("ext-deezer-song-owned", null, "USRC17607839", "deezer", "owned");
        LibraryRecordingLookup other = new("ext-deezer-song-other", null, "USAAA2600009", "deezer", "other");
        LibraryRecordingLookup bare = new("ext-deezer-song-bare", null, null, "deezer", "bare");

        var copies = await _service.ResolveKnownTracksAsync(viewer, [owned, other, bare, owned]);

        Assert.Equal("local-item", Assert.Single(copies, pair => pair.Key == owned.PublicId).Value);
        Assert.Single(copies);
        Assert.Empty(await _service.ResolveKnownTracksAsync(Context(_userB, "principal-b"), [owned]));
    }
}
