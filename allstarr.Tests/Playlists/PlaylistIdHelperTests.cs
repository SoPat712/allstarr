using allstarr.Core.Playlists;

namespace allstarr.Tests;

public class PlaylistIdHelperTests
{
    [Theory]
    [InlineData("ext-deezer-playlist-123456", true)]
    [InlineData("EXT-deezer-PLAYLIST-123456", true)]
    [InlineData("ext-deezer-album-123456", false)]
    [InlineData("random-string-123", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void IsExternalPlaylist_RecognizesOnlyPlaylistIds(string? id, bool expected) =>
        Assert.Equal(expected, PlaylistIdHelper.IsExternalPlaylist(id));

    [Theory]
    [InlineData("ext-deezer-playlist-123456", "deezer", "123456")]
    [InlineData("ext-deezer-playlist-abc-def-123", "deezer", "abc-def-123")]
    public void ParsePlaylistId_ReturnsProviderAndExternalId(string id, string provider, string externalId) =>
        Assert.Equal((provider, externalId), PlaylistIdHelper.ParsePlaylistId(id));

    [Theory]
    [InlineData("ext-playlist-123456")]
    [InlineData("ext-deezer-album-123456")]
    [InlineData("ext-")]
    [InlineData("")]
    [InlineData(null)]
    public void ParsePlaylistId_RefusesOtherIds(string? id) =>
        Assert.Throws<ArgumentException>(() => PlaylistIdHelper.ParsePlaylistId(id!));

    [Theory]
    [InlineData("deezer", "123456", "ext-deezer-playlist-123456")]
    [InlineData("DeEzEr", "123456", "ext-deezer-playlist-123456")]
    [InlineData("deezer", "abc-def-123", "ext-deezer-playlist-abc-def-123")]
    public void CreatePlaylistId_WritesTheProviderInLowerCaseAndKeepsTheExternalId(string provider, string externalId, string expected) =>
        Assert.Equal(expected, PlaylistIdHelper.CreatePlaylistId(provider, externalId));

    [Theory]
    [InlineData(null, "123456", "Provider")]
    [InlineData("", "123456", "Provider")]
    [InlineData("deezer", null, "External ID")]
    [InlineData("deezer", "", "External ID")]
    public void CreatePlaylistId_NeedsBothParts(string? provider, string? externalId, string missing)
    {
        var error = Assert.Throws<ArgumentException>(() => PlaylistIdHelper.CreatePlaylistId(provider!, externalId!));
        Assert.Contains(missing + " cannot be null or empty", error.Message);
    }
}
