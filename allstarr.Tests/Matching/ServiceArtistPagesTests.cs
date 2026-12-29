using allstarr.Core.Matching;

namespace allstarr.Tests;

public sealed class ServiceArtistPagesTests
{
    [Theory]
    [InlineData("https://music.apple.com/us/artist/73705833", "applemusic:73705833")]
    [InlineData("https://music.apple.com/fr/artist/j-cole/73705833", "applemusic:73705833")]
    [InlineData("https://itunes.apple.com/be/artist/id73705833", "applemusic:73705833")]
    [InlineData("https://open.spotify.com/artist/6l3HvQ5sa6mXTsMTB19rO5", "spotify:6l3HvQ5sa6mXTsMTB19rO5")]
    [InlineData("https://www.deezer.com/artist/339209", "deezer:339209")]
    [InlineData("https://tidal.com/artist/3652822", "tidal:3652822")]
    [InlineData("https://open.qobuz.com/artist/236973", "qobuz:236973")]
    [InlineData("https://www.qobuz.com/us-en/interpreter/j-cole/236973", "qobuz:236973")]
    [InlineData("https://www.beatport.com/artist/j-cole/29136", "beatport:29136")]
    [InlineData("https://music.amazon.co.uk/artists/B000QK622O", "amazonmusic:B000QK622O")]
    [InlineData("https://music.youtube.com/channel/UC0ajkOzj8xE3Gs3LHCE243A", "youtubemusic:UC0ajkOzj8xE3Gs3LHCE243A")]
    // A video channel is another id than the artist's page, and these name no artist by an id a source here knows.
    [InlineData("https://www.youtube.com/channel/UCnc6db-y3IU7CkT_yeVXdVg", null)]
    [InlineData("https://soundcloud.com/j-cole", null)]
    [InlineData("https://www.amazon.co.uk/-/e/B000APTK6K", null)]
    [InlineData("https://www.deezer.com/album/339209", null)]
    [InlineData("https://www.deezer.com/artist/top", null)]
    [InlineData("https://music.apple.com/us/artist", null)]
    [InlineData("https://www.discogs.com/artist/2265982", null)]
    [InlineData("not an address", null)]
    public void Key_ReadsTheArtistOfAServicePage(string address, string? expected) =>
        Assert.Equal(expected, ServiceArtistPages.Key(address));

    [Theory]
    [InlineData("deezer", "339209")]
    [InlineData("spotiflac-deezer", "deezer:339209")]
    [InlineData("spotiflac-tidal-web", "tidal:3652822")]
    [InlineData("qobuz", "236973")]
    [InlineData("spotiflac-apple-music", "73705833")]
    [InlineData("spotiflac-spotify-web", "6l3HvQ5sa6mXTsMTB19rO5")]
    [InlineData("spotiflac-amazon", "B000QK622O")]
    [InlineData("spotiflac-ytmusic-spotiflac", "UC0ajkOzj8xE3Gs3LHCE243A")]
    public void Addresses_LeadBackToTheSameArtist(string provider, string id)
    {
        var addresses = ServiceArtistPages.Addresses(provider, id);
        Assert.NotEmpty(addresses);
        Assert.All(addresses, address => Assert.Equal(ServiceCatalog.Key(provider, id), ServiceArtistPages.Key(address)));
    }

    [Theory]
    // An address there needs the artist's name as well.
    [InlineData("spotiflac-beatport", "beatport:29136")]
    [InlineData("spotiflac-soundcloud", "958563")]
    [InlineData("deezer", "1&inc=releases")]
    public void Addresses_AreEmptyWhereTheIdIsNotEnough(string provider, string id) =>
        Assert.Empty(ServiceArtistPages.Addresses(provider, id));
}
