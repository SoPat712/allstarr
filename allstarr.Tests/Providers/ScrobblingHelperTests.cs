using allstarr.Services.Scrobbling;
using allstarr.Models.Scrobbling;

namespace allstarr.Tests;

public class ScrobblingHelperTests
{
    [Fact]
    public void BestVersionPrefixIsRemovedFromScrobbleTitles()
    {
        var helper = new ScrobblingHelper(null!, Microsoft.Extensions.Logging.Abstractions.NullLogger<ScrobblingHelper>.Instance);
        using var item = System.Text.Json.JsonDocument.Parse("""{"Name":"⭐ Song","Artists":["Artist"]}""");
        Assert.Equal("Song", helper.ExtractScrobbleTrackFromJson(item)!.Title);
        var track = new ScrobbleTrack { Title = "⭐Song", Artist = "Artist" };
        Assert.Equal("Song", track.Title);
        Assert.Equal("Song", (track with { Title = "⭐ Song" }).Title);
    }

    [Theory]
    [InlineData("""{"MusicBrainzTrack":"place-on-a-release","MusicBrainzRecording":"recording"}""", "recording")]
    [InlineData("""{"MusicBrainzTrack":"recording"}""", "recording")]
    [InlineData("{}", null)]
    public void AScrobbleNamesTheRecordingRatherThanItsPlaceOnARelease(string providerIds, string? expected)
    {
        var helper = new ScrobblingHelper(null!, Microsoft.Extensions.Logging.Abstractions.NullLogger<ScrobblingHelper>.Instance);
        using var item = System.Text.Json.JsonDocument.Parse($$"""{"Name":"Song","Artists":["Artist"],"ProviderIds":{{providerIds}}}""");
        Assert.Equal(expected, helper.ExtractScrobbleTrackFromJson(item)!.MusicBrainzId);
    }

    [Theory]
    [InlineData("Track & Artist", "Track & Artist")]
    [InlineData("Track (feat. Someone)", "Track (feat. Someone)")]
    [InlineData("Track - Remix", "Track - Remix")]
    [InlineData("Track [Radio Edit]", "Track [Radio Edit]")]
    public void TrackName_SpecialCharacters_PreservesCorrectly(string input, string expected)
    {
        // Track names with special characters should be preserved as-is
        var track = new ScrobbleTrack
        {
            Title = input,
            Artist = "Artist",
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
        };

        Assert.Equal(expected, track.Title);
    }
}
