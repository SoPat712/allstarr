using allstarr.Core.Protocols.Jellyfin;

namespace allstarr.Tests;

public sealed class JellyfinFavoriteSortKeyTests
{
    [Theory]
    [InlineData("The Beatles", "BEATLES")]
    [InlineData("  the   zoo ", "ZOO")]
    [InlineData("A Yellow Day", "YELLOW DAY")]
    [InlineData("An Island", "ISLAND")]
    [InlineData("a-ha", "A-HA")]
    [InlineData("A", "A")]
    [InlineData("The", "THE")]
    [InlineData("Theory", "THEORY")]
    [InlineData("The The", "THE")]
    [InlineData("Track 10", "TRACK 10")]
    [InlineData("  ", "")]
    [InlineData(null, "")]
    public void FavoriteSortKeyIsTrimmedUpperCaseWithoutOneLeadingArticle(string? value, string expected) =>
        Assert.Equal(expected, JellyfinFavoriteProtocolAdapter.SortKey(value));

    [Fact]
    public void FavoriteSortKeyTreatsComposedAndDecomposedAccentsAlike() =>
        Assert.Equal(JellyfinFavoriteProtocolAdapter.SortKey("Café"), JellyfinFavoriteProtocolAdapter.SortKey("Café"));

    [Theory]
    [InlineData("SortName", FavoriteMergedSort.Title)]
    [InlineData("Name,Album", FavoriteMergedSort.Title)]
    [InlineData("AlbumArtist,Album,SortName", FavoriteMergedSort.Artist)]
    [InlineData("Artist", FavoriteMergedSort.Artist)]
    [InlineData("album", FavoriteMergedSort.Album)]
    [InlineData("DateCreated", null)]
    [InlineData("DatePlayed", null)]
    [InlineData("Random", null)]
    [InlineData("", null)]
    public void OnlyTitleArtistAndAlbumSortsAreMerged(string sortBy, FavoriteMergedSort? expected) =>
        Assert.Equal(expected, JellyfinFavoriteProtocolAdapter.MergedSortFor(sortBy));
}
