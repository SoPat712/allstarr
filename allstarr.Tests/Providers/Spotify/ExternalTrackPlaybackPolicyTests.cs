using allstarr.Providers.Spotify;
using allstarr.Models.Domain;

namespace allstarr.Tests;

public class ExternalTrackPlaybackPolicyTests
{
    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(null)]
    public void MissingProvidersCannotBecomePlaybackMappings(string? provider)
    {
        Assert.False(ExternalTrackPlaybackPolicy.CanUseForPlayback(provider, "ext-tidal-song-25"));
    }

    [Theory]
    [InlineData("tidal")]
    [InlineData("deezer")]
    [InlineData("qobuz")]
    [InlineData("applemusic")]
    [InlineData("custom-extension")]
    public void AudioProvidersCanBecomePlaybackMappings(string provider)
    {
        Assert.True(ExternalTrackPlaybackPolicy.CanUseForPlayback(provider));
    }

    [Theory]
    [InlineData("apple-musickit")]
    [InlineData("applemusic")]
    [InlineData("Apple_Download")]
    public void AppleCatalogAndPlaybackNamesAreOneProvider(string provider)
    {
        Assert.Equal(
            ExternalTrackPlaybackPolicy.Normalize("apple-download"),
            ExternalTrackPlaybackPolicy.Normalize(provider));
    }

    [Fact]
    public void LocalSongsRemainPlayableRegardlessOfExternalProviderMetadata()
    {
        var song = new Song
        {
            Id = "local-track-id",
            IsLocal = true,
            ExternalProvider = "tidal"
        };

        Assert.True(ExternalTrackPlaybackPolicy.CanUseForPlayback(song));
    }

    [Fact]
    public void TidalSongsArePlayableNowThatTidalStreams()
    {
        var song = new Song
        {
            Id = "ext-tidal-song-25",
            IsLocal = false,
            ExternalProvider = "tidal",
            ExternalId = "25"
        };

        Assert.True(ExternalTrackPlaybackPolicy.CanUseForPlayback(song));
    }
}
