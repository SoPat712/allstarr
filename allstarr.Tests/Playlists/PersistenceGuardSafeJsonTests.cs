using allstarr.Core.Playlists;

namespace allstarr.Tests;

public sealed class PersistenceGuardSafeJsonTests
{
    // Names that describe audio, page through results or count things carry no secret and no media.
    [Theory]
    [InlineData("audioQuality")]
    [InlineData("hasAudio")]
    [InlineData("audio_codec")]
    [InlineData("mediaType")]
    [InlineData("Media")]
    [InlineData("nextPageToken")]
    [InlineData("pageToken")]
    [InlineData("next_page_token")]
    [InlineData("continuationToken")]
    [InlineData("tokenCount")]
    [InlineData("artworkReferenceKey")]
    [InlineData("title")]
    public void HarmlessNamesArePersisted(string name) =>
        PersistenceGuard.ValidateSafeJson($$"""{"items":[{"{{name}}":"fixture"}]}""", "payload");

    [Theory]
    [InlineData("accessToken")]
    [InlineData("refresh_token")]
    [InlineData("authToken")]
    [InlineData("APIToken")]
    [InlineData("bearerToken")]
    [InlineData("session-token")]
    [InlineData("idToken")]
    [InlineData("token")]
    [InlineData("authtoken")]
    [InlineData("password")]
    [InlineData("userPassword")]
    [InlineData("clientSecret")]
    [InlineData("setCookie")]
    [InlineData("cookies")]
    [InlineData("Authorization")]
    [InlineData("credentials")]
    [InlineData("apiKey")]
    [InlineData("audio")]
    [InlineData("rawAudio")]
    [InlineData("audioBytes")]
    [InlineData("audio_data")]
    [InlineData("mediaBytes")]
    [InlineData("coverBase64")]
    public void SecretsAndMediaPayloadsAreRefusedAtAnyDepth(string name) =>
        Assert.Throws<ArgumentException>(() =>
            PersistenceGuard.ValidateSafeJson($$"""{"items":[{"{{name}}":"fixture"}]}""", "payload"));

    [Theory]
    [InlineData("data:audio/flac;base64,AAAA")]
    [InlineData("https://media.example.com/a.flac?X-Amz-Signature=abc")]
    [InlineData("https://media.example.com/a.flac?Expires=1&Key-Pair-Id=abc")]
    public void SignedUrlsAndMediaValuesAreRefusedWhateverTheName(string value) =>
        Assert.Throws<ArgumentException>(() =>
            PersistenceGuard.ValidateSafeJson($$"""{"note":"{{value}}"}""", "payload"));

    [Fact]
    public void ALongBase64RunIsRefusedWhateverTheName() =>
        Assert.Throws<ArgumentException>(() =>
            PersistenceGuard.ValidateSafeJson($$"""{"note":"{{new string('A', 8192)}}"}""", "payload"));
}
