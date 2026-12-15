using allstarr.Core.Capabilities;
using allstarr.Core.Enrichment;
using allstarr.Core.Matching;
using allstarr.Core.Providers;
using allstarr.Core.Providers.AppleMusicKit;
using allstarr.Services.Spotify;

namespace allstarr.Tests;

public sealed class ProviderIdsTests
{
    [Fact]
    public void ConstantsKeepTheirStoredValues()
    {
        Assert.Equal("apple-musickit", ProviderIds.AppleMusicKit);
        Assert.Equal("apple-download", ProviderIds.AppleDownload);
        Assert.Equal("applemusic", ProviderIds.AppleMusicLegacy);
        Assert.Equal("apple-music", ProviderIds.AppleMusicHyphenated);
        Assert.Equal("apple_music", ProviderIds.AppleMusicUnderscored);
        Assert.Equal("apple", ProviderIds.AppleShort);
        Assert.Equal(new[] { "apple-download", "applemusic", "apple-music" }, ProviderIds.AppleMusicKitAliases);
        Assert.Equal(new[] { "apple-download", "applemusic", "apple-music", "apple_music" }, ProviderIds.AppleMusicKitStoredSpellings);
    }

    [Theory]
    [InlineData("apple-musickit", "apple-musickit")]
    [InlineData("apple-download", "apple-musickit")]
    [InlineData("applemusic", "apple-musickit")]
    [InlineData("apple-music", "apple-musickit")]
    [InlineData("apple_music", "apple-musickit")]
    [InlineData(" Apple-Download ", "apple-musickit")]
    [InlineData("APPLEMUSIC", "apple-musickit")]
    [InlineData("apple", "apple")]
    [InlineData("spotiflac-apple-music", "spotiflac-apple-music")]
    [InlineData(" Deezer ", "deezer")]
    [InlineData("", "")]
    [InlineData("   ", "")]
    [InlineData(null, "")]
    public void CanonicalMapsEveryAppleSpellingToTheCatalogId(string? input, string expected)
    {
        Assert.Equal(expected, ProviderIds.Canonical(input));
        if (input != null)
        {
            Assert.Equal(expected, AppleMusicClient.NormalizeProviderId(input));
            Assert.Equal(expected, ProviderRuntimeStatusKey.CreateAccountFree(input, "Metadata").Provider);
        }
    }

    [Fact]
    public void RegistryAliasesAreExactlyTheValidSpellingsCanonicalMaps()
    {
        Assert.Equal(ProviderIds.AppleMusicKitAliases, AppleMusicClient.CompatibilityAliases);
        Assert.All(AppleMusicClient.CompatibilityAliases,
            alias => Assert.Equal(ProviderIds.AppleMusicKit, ProviderIds.Canonical(alias)));
        Assert.Equal(ProviderIds.AppleMusicKit, AppleMusicClient.ProviderId);
    }

    [Theory]
    [InlineData("apple-musickit", "appledownload")]
    [InlineData("apple-download", "appledownload")]
    [InlineData("applemusic", "appledownload")]
    [InlineData("apple_music", "appledownload")]
    [InlineData("Apple-Music", "appledownload")]
    [InlineData("apple", "apple")]
    [InlineData("spotiflac-apple-music", "spotiflacapplemusic")]
    [InlineData(" Qobuz_Web ", "qobuzweb")]
    [InlineData("", "")]
    [InlineData(null, "")]
    public void CompactKeyFoldsAppleCatalogSpellingsIntoTheDownloadKey(string? input, string expected)
    {
        Assert.Equal(expected, ProviderIds.CompactKey(input));
        Assert.Equal(expected, ExternalTrackPlaybackPolicy.Normalize(input));
        if (input != null) Assert.Equal(expected, TrackMatchDecisionEngine.NormalizeProvider(input));
    }

    [Theory]
    [InlineData("applemusic", true, false, true)]
    [InlineData("apple-download", true, true, true)]
    [InlineData("apple-musickit", false, true, true)]
    [InlineData("apple-music", false, false, false)]
    [InlineData("apple_music", false, false, false)]
    [InlineData("apple", false, false, false)]
    [InlineData("Apple-Download", false, false, false)]
    [InlineData("spotify", false, false, false)]
    [InlineData(null, false, false, false)]
    public void NarrowAppleChecksKeepTheirOwnReach(string? input, bool legacyFile, bool catalogOrDownload, bool songSource)
    {
        Assert.Equal(legacyFile, ProviderIds.IsLegacyAppleFileSpelling(input));
        Assert.Equal(catalogOrDownload, ProviderIds.IsAppleMusicKitOrDownload(input));
        Assert.Equal(songSource, ProviderIds.IsAppleSongSource(input));
    }

    [Theory]
    [InlineData("applemusic", "apple-musickit")]
    [InlineData("apple-music", "apple-musickit")]
    [InlineData("apple-download", "apple-musickit")]
    [InlineData("spotiflac-apple-music", "apple-musickit")]
    [InlineData("apple_music", "apple_music")]
    [InlineData("apple-musickit", "apple-musickit")]
    [InlineData("spotify-web", "spotify")]
    public void LinkServiceNamesMapOnlyTheirOwnAppleSpellings(string input, string expected)
    {
        Assert.Equal(expected, OdesliService.NormalizeProviderId(input));
    }

    [Theory]
    [InlineData("apple-musickit", "123", "ext-apple-download-artist-123")]
    [InlineData("apple", "123", "ext-apple-download-artist-123")]
    [InlineData("apple-download", "123", "ext-apple-download-artist-123")]
    [InlineData("deezer", "55", "ext-deezer-artist-55")]
    [InlineData("apple-musickit", "i.LibraryArtist", "")]
    public void SharedTagArtistKeysNameAppleCatalogArtistsByTheDownloadId(string provider, string id, string expected)
    {
        Assert.Equal(expected, SharedTagMetadata.ArtistIdentity(provider, id));
    }
}
