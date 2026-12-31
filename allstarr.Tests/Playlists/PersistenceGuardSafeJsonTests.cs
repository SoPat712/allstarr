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

    // A name is judged once and its answer kept, which must be the answer for that exact name: "Media" is fine and "audio"
    // isn't, however often either comes by.
    [Fact]
    public void ANameKeepsItsOwnAnswerWhenItComesByAgain()
    {
        for (var round = 0; round < 3; round++)
        {
            Assert.False(PersistenceGuard.IsForbiddenName("Media"));
            Assert.False(PersistenceGuard.IsForbiddenName("tokenCount"));
            Assert.False(PersistenceGuard.IsForbiddenName("tokencount"));
            Assert.True(PersistenceGuard.IsForbiddenName("accessToken"));
            Assert.True(PersistenceGuard.IsForbiddenName("audio"));
            Assert.True(PersistenceGuard.IsForbiddenName("cover_base64"));
        }
    }

    [Theory]
    [InlineData("data:audio/flac;base64,AAAA")]
    [InlineData("https://media.example.com/a.flac?X-Amz-Signature=abc")]
    [InlineData("https://media.example.com/a.flac?Expires=1&Key-Pair-Id=abc")]
    public void SignedUrlsAndMediaValuesAreRefusedWhateverTheName(string value) =>
        Assert.Throws<ArgumentException>(() =>
            PersistenceGuard.ValidateSafeJson($$"""{"note":"{{value}}"}""", "payload"));

    [Theory]
    [InlineData("""{"access\u0054oken":"fixture"}""")]
    [InlineData("""{"note":"\u0064ata:audio/flac;base64,AAAA"}""")]
    [InlineData("""{"note":"https://media.example.com/a.flac?X-Amz-Signature\u003Dabc"}""")]
    public void EscapingANameOrValueDoesNotHideIt(string json) =>
        Assert.Throws<ArgumentException>(() => PersistenceGuard.ValidateSafeJson(json, "payload"));

    [Fact]
    public void ALongBase64RunIsRefusedWhateverTheName() =>
        Assert.Throws<ArgumentException>(() =>
            PersistenceGuard.ValidateSafeJson($$"""{"note":"{{new string('A', 8192)}}"}""", "payload"));
}
