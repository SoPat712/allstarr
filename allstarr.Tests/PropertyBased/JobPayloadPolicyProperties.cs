using System.Text.Json;
using System.Text.RegularExpressions;
using allstarr.Core.Jobs;
using CsCheck;

namespace allstarr.Tests.PropertyBased;

public sealed class JobPayloadPolicyProperties
{
    private static readonly JobPayloadPolicy Policy = new(new DurableJobOptions());

    // Field names real payloads use, including ordinary words that contain a short cookie name ("earliest" holds
    // "arl") and secret reference fields, which hold an id rather than the secret.
    private static readonly string[] OrdinaryFieldNames =
    [
        "title", "artist", "album", "albumArtist", "path", "filePath", "relativePath", "sourcePath", "destination",
        "trackId", "externalId", "providerId", "isrc", "year", "trackNumber", "discNumber", "genre", "label",
        "comment", "url", "earliestRetryAt", "yearlyRecap", "clearlyNamed", "similarlyNamed", "keyboardShortcut",
        "monkeyIsland", "libraryItemId", "secretReferenceId", "credentialReferenceKey", "tracks", "items", "names"
    ];

    private static readonly string[] SensitiveFieldNames =
    [
        "password", "userPassword", "accessToken", "refresh_token", "clientSecret", "apiKey", "api_key", "sessionCookie",
        "authorization", "bearerToken", "deezerArl", "arl", "ARL", "sp_dc", "spDc", "privateKey", "passphrase",
        "credentials", "cookie"
    ];

    private static readonly Gen<string> Text = Gen.Frequency<string>(
        (6, MusicText.Name),
        (3, MusicText.FilePath),
        (1, MusicText.Metadata));

    private static readonly Gen<object?> Leaf = Gen.Frequency<object?>(
        (8, Text.Select(value => (object?)value)),
        (2, Gen.Int[0, 10_000].Select(value => (object?)value)),
        (1, Gen.Bool.Select(value => (object?)value)),
        (1, Gen.Const((object?)null)));

    private static readonly Gen<object?> Value = Gen.Recursive<object?>((depth, self) => depth >= 2
        ? Leaf
        : Gen.Frequency<object?>(
            (6, Leaf),
            (2, self.Array[0, 4].Select(items => (object?)items)),
            (2, Fields(self).Select(fields => (object?)fields))));

    private static readonly Gen<Dictionary<string, object?>> Payload = Fields(Value);

    private static Gen<Dictionary<string, object?>> Fields(Gen<object?> values) =>
        Gen.Select(Gen.OneOf(OrdinaryFieldNames), values).Array[1, 6].Select(pairs => pairs
            .DistinctBy(pair => pair.Item1, StringComparer.Ordinal)
            .ToDictionary(pair => pair.Item1, pair => pair.Item2, StringComparer.Ordinal));

    [Fact]
    public void TitlesNamesAndPathsAreAccepted()
    {
        // One value at a time, so a failure shrinks to the shortest text the policy refuses.
        Text.Where(value => !IsBareBearerHeader(value))
            .Sample(value => { Policy.SerializeAndValidate(new Dictionary<string, object?> { ["title"] = value }); },
                iter: MusicText.Iterations, threads: MusicText.Threads, print: Escaped);
    }

    [Fact]
    public void PayloadsOfTitlesNamesAndPathsAreAccepted()
    {
        Payload.Where(payload => !Strings(payload).Any(IsBareBearerHeader))
            .Sample(payload => { Policy.SerializeAndValidate(payload); },
                iter: MusicText.Iterations, threads: MusicText.Threads, print: payload => JsonSerializer.Serialize(payload));
    }

    private static string Escaped(string value) => JsonSerializer.Serialize(value);

    [Fact]
    public void ARealSecretAnywhereInTheTextIsRejected()
    {
        Gen.Select(Payload, Secret, Gen.Int[0, 2], Text).Sample((payload, secret, placement, text) =>
        {
            var value = placement switch
            {
                0 => secret,
                1 => $"{text} {secret}",
                _ => $"{text} {secret} {text}"
            };
            payload[OrdinaryFieldNames[0]] = new object?[] { text, value };
            Assert.Throws<InvalidOperationException>(() => Policy.SerializeAndValidate(payload));
        }, iter: MusicText.Iterations, threads: MusicText.Threads);
    }

    [Fact]
    public void ASecretFieldNameIsRejectedWhateverItHolds()
    {
        Gen.Select(Payload, Gen.OneOf(SensitiveFieldNames), Text, Gen.Bool).Sample((payload, name, text, nested) =>
        {
            if (nested) payload["items"] = new Dictionary<string, object?> { [name] = text };
            else payload[name] = text;
            Assert.Throws<InvalidOperationException>(() => Policy.SerializeAndValidate(payload));
        }, iter: MusicText.Iterations, threads: MusicText.Threads);
    }

    [Theory]
    [InlineData("https://music.example.com/us/album/secret-garden/123?i=456")]
    [InlineData("https://music.example.com/us/album/cookie-jar/1440?i=1441")]
    [InlineData("Bob Marley=Legend")]
    [InlineData("Love Secret = Garden")]
    [InlineData("/music/Example Artist/Example Album/02 - Ring Bearer Waltz.flac")]
    [InlineData("Ring Bearer Brightside.")]
    [InlineData("/music/LPT9, Early api key Bearer Bohemian.47.Authorization/Secret, CON.flac 1246-II/70 - Song.opus")]
    [InlineData("/music/Now trailing (trailing  Bearer Cookie/Authorization/29 - Vol. with Session.flac")]
    [InlineData("/music/session key/Ring Bearer Credential-Passphrase_1502/27 - of Paranoid.mp3")]
    public void ShrunkFalsePositivesAreAccepted(string value)
    {
        Policy.SerializeAndValidate(new Dictionary<string, object?> { ["title"] = value, ["earliestRetryAt"] = 1 });
    }

    [Theory]
    [InlineData("Bearer opaque-value")]
    [InlineData("see Bearer eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxIn0.c2lnbmF0dXJl here")]
    [InlineData("Host=db.example.test;Password=hunter2")]
    [InlineData("https://api.example.com/v1/tracks?access_token=opaque123")]
    [InlineData("Cookie: arl=0123456789abcdef; sp_dc=AQB123")]
    [InlineData("mirror at https://listener:pa55@example.com/stream today")]
    [InlineData("53 Bearer Bearer Xk7Zou8iLw1Zpi8u648T5tfhINUbnJM3")]
    [InlineData("see Bearer 550e8400-e29b-41d4-a716-446655440000 here")]
    [InlineData("see Bearer Xk-Zou_iLw-Zpi_u-T_tfh-INUbn_7 here")]
    public void ShrunkSecretsAreStillRejected(string value)
    {
        Assert.Throws<InvalidOperationException>(() =>
            Policy.SerializeAndValidate(new Dictionary<string, object?> { ["title"] = value }));
    }

    private static readonly Gen<string> TokenText = Gen.Char["ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_"]
        .Array[19, 80].Select(characters => new string(characters));

    // A generated token has a digit; one is placed at a random position.
    private static readonly Gen<string> Token = Gen.Select(TokenText, Gen.Char['0', '9'], Gen.Int[0, 19],
        (text, digit, position) => text.Insert(position, digit.ToString()));

    private static readonly Gen<string> SecretValue = Gen.Char["ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_"]
        .Array[1, 40].Select(characters => new string(characters));

    private static readonly Gen<string> SecretKey = Gen.OneOf(
        "password", "Password", "passwd_password", "access_token", "refresh_token", "api_key", "apiKey", "API-KEY",
        "client_secret", "session_cookie", "sessionToken", "x-auth-token", "db.password", "arl", "deezer_arl", "sp_dc",
        "spdc", "private_key", "passphrase", "cookie");

    private static readonly Gen<string> Secret = Gen.OneOf(
        Token.Select(token => $"Bearer {token}"),
        Token.Select(token => $"Authorization: Bearer {token}"),
        Token.Select(token => $"bearer {token}."),
        Gen.Select(SecretKey, SecretValue, (key, value) => $"{key}={value}"),
        Gen.Select(SecretKey, SecretValue, (key, value) => $"https://api.example.com/v1/tracks?id=1&{key}={value}"),
        SecretValue.Select(value => $"Host=db.example.test;Password={value}"),
        Gen.Select(SecretValue, SecretValue, (user, password) => $"https://{user}:{password}@example.com/stream"),
        SecretValue.Select(user => $"ftp://{user}@example.test/music"));

    private static bool IsBareBearerHeader(string value) => BareBearerHeader.IsMatch(value);

    // A value that is nothing but "Bearer <word>" reads as an Authorization header, so it is not ordinary text.
    private static readonly Regex BareBearerHeader = new(@"(?i)^\s*bearer\s+\S+\s*$", RegexOptions.CultureInvariant);

    private static IEnumerable<string> Strings(object? value) => value switch
    {
        string text => [text],
        IDictionary<string, object?> fields => fields.Values.SelectMany(Strings),
        object?[] items => items.SelectMany(Strings),
        _ => []
    };
}
