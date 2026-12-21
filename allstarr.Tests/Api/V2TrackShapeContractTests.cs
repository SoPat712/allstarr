using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using allstarr.Core.ClientApi;
using allstarr.Core.ClientApiV2;
using allstarr.Models.Domain;

namespace allstarr.Tests.Api;

/// <summary>
/// Clients decode every track strictly, so one track missing a promised field drops the whole list. Each fixture is
/// built the way a read builds it, from the incomplete metadata services and stored copies really send, and its JSON
/// is checked against the contract: every field the type promises is present and not null, with its JSON type.
/// </summary>
public sealed class V2TrackShapeContractTests
{
    private const string LibrarySong = "0f8d2a1c9b7e4d6f8a2b3c4d5e6f7a8b";
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web) { PropertyNamingPolicy = null, DictionaryKeyPolicy = null };
    private static readonly Regex Timestamp = new(@"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}(\.\d{1,7})?(Z|[+-]\d{2}:\d{2})$", RegexOptions.CultureInvariant);

    public static TheoryData<string> Fixtures => new(Cases.Keys);

    private static readonly Dictionary<string, Func<V2Track?>> Cases = new(StringComparer.Ordinal)
    {
        // An Allstarr catalog song read from a stored copy that kept only a title and one artist.
        ["catalog song with minimal metadata"] = () => V2TrackReader.FromSong("ext-allstarr-song-" + Guid.NewGuid().ToString("N"),
            new Song { Title = "Midnight City", Artist = "M83", Artists = null!, ArtistIds = null!, AlternateTitles = null!, Album = null! },
            Facts(keep: null, lyrics: null), null),
        // A service that names some artists by id alone, and a provider without a display name.
        ["artists with ids only"] = () => V2TrackReader.FromSong("ext-spotiflac-song-abc",
            new Song
            {
                Title = "Windowlicker",
                Artist = "",
                Artists = [null!, " ", "Aphex Twin"],
                ArtistIds = ["ext-spotiflac-artist-1", "ext-spotiflac-artist-2", "ext-spotiflac-artist-3"],
                ExternalProvider = "spotiflac",
                ExternalId = "abc"
            },
            Facts(provider: new("spotiflac", "", "/icon"), match: new(null!, 0.5, null!)), null),
        ["no track artists, only an album artist"] = () => V2TrackReader.FromSong("ext-deezer-song-1",
            new Song { Title = "Teardrop", Artist = null!, Artists = [], AlbumArtist = "Massive Attack" },
            Facts(match: new("accepted", double.NaN, null!)), null),
        ["no artists at all"] = () => V2TrackReader.FromSong("ext-deezer-song-2",
            new Song { Title = "Untitled", Artist = "", Artists = [], AlbumArtist = null },
            Facts(provider: new(null!, null!, null), lastPlayed: DateTimeOffset.MinValue), null),
        ["title only among alternate titles"] = () => V2TrackReader.FromSong("ext-tidal-song-3",
            new Song { Title = null!, AlternateTitles = ["", "Hyperballad"], Artist = "Björk" },
            Facts(lastPlayed: new DateTimeOffset(2025, 3, 1, 12, 0, 0, TimeSpan.FromHours(5.5))), null),
        // A library song whose artist credit carries no name and whose album has none either.
        ["library song with sparse metadata"] = () => V2TrackReader.FromLibrary(LibrarySong, Library("""
            {"Id":"0f8d2a1c9b7e4d6f8a2b3c4d5e6f7a8b","Type":"Audio","Name":"Song 2",
             "ArtistItems":[{"Id":"1a2b3c4d5e6f7a8b9c0d1e2f3a4b5c6d"},{"Name":"Blur","Id":"2a2b3c4d5e6f7a8b9c0d1e2f3a4b5c6d"}],
             "AlbumArtists":[{"Name":null}],"Album":"","AlbumId":"3a2b3c4d5e6f7a8b9c0d1e2f3a4b5c6d"}
            """), Facts(id: LibrarySong, external: false, keep: null, lyrics: null,
            lastPlayed: new DateTimeOffset(2024, 7, 9, 21, 15, 30, 123, TimeSpan.FromHours(-4)))),
    };

    [Theory]
    [MemberData(nameof(Fixtures))]
    public void EveryTrackHasEveryPromisedField(string fixture)
    {
        var track = Cases[fixture]();
        Assert.NotNull(track);
        var json = JsonSerializer.SerializeToNode(track, Wire)!.AsObject();

        // What a strict client requires of every track, spelled out.
        Assert.Equal(JsonValueKind.String, Kind(json, "id"));
        Assert.Equal(JsonValueKind.Array, Kind(json, "aliases"));
        Assert.Contains(Kind(json, "isExternal"), new[] { JsonValueKind.True, JsonValueKind.False });
        Assert.Equal(JsonValueKind.Object, Kind(json, "externalIds"));
        Assert.False(string.IsNullOrWhiteSpace(json["title"]!.GetValue<string>()));
        Assert.All(json["artists"]!.AsArray(), artist => Assert.False(string.IsNullOrWhiteSpace(artist!["name"]!.GetValue<string>())));
        Assert.Contains(Kind(json, "saved"), new[] { JsonValueKind.True, JsonValueKind.False });
        Assert.Equal(JsonValueKind.String, Kind(json["keep"]!.AsObject(), "state"));
        Assert.Contains(Kind(json["lyrics"]!.AsObject(), "available"), new[] { JsonValueKind.True, JsonValueKind.False });
        if (json["provider"] is JsonObject provider) Assert.False(string.IsNullOrWhiteSpace(provider["name"]?.GetValue<string>()));
        if (json["match"] is JsonObject match)
        {
            Assert.Equal(JsonValueKind.String, Kind(match, "state"));
            Assert.Equal(JsonValueKind.String, Kind(match, "authority"));
        }
        if (json["lastPlayedAt"] is JsonValue lastPlayed)
        {
            var text = lastPlayed.GetValue<string>();
            Assert.Matches(Timestamp, text);
            Assert.True(DateTimeOffset.Parse(text, System.Globalization.CultureInfo.InvariantCulture) > DateTimeOffset.UnixEpoch);
        }

        // And, for every field the contract types now or later, what its type promises.
        AssertShape(typeof(V2Track), json, "track");
    }

    [Fact]
    public void SongsWithoutATitleAreNotTracks()
    {
        Assert.Null(V2TrackReader.FromSong("ext-deezer-song-4", new Song { Title = null!, AlternateTitles = null!, Artist = "Someone" }, Facts(), null));
        Assert.Null(V2TrackReader.FromSong("ext-deezer-song-5", new Song { Title = "  ", Artist = "Someone" }, Facts(), null));
        Assert.Null(V2TrackReader.FromLibrary(LibrarySong, Library("""{"Id":"0f8d2a1c9b7e4d6f8a2b3c4d5e6f7a8b","Type":"Audio"}"""),
            Facts(id: LibrarySong, external: false)));
    }

    [Fact]
    public void IncompleteNestedFactsAreCompletedOrLeftOut()
    {
        var spotiflac = Cases["artists with ids only"]()!;
        Assert.Equal(["Aphex Twin"], spotiflac.Artists.Select(artist => artist.Name));
        Assert.Equal(V2Ids.ArtistRef("ext-spotiflac-artist-3"), spotiflac.Artists[0].Id);
        Assert.Equal("spotiflac", spotiflac.Provider!.Name);
        Assert.Null(spotiflac.Match);

        var albumArtistOnly = Cases["no track artists, only an album artist"]()!;
        Assert.Equal(["Massive Attack"], albumArtistOnly.Artists.Select(artist => artist.Name));
        Assert.Equal(new V2Match("accepted", null, "automatic"), albumArtistOnly.Match);

        var bare = Cases["no artists at all"]()!;
        Assert.Empty(bare.Artists);
        Assert.Null(bare.Provider);
        Assert.Null(bare.LastPlayedAt);

        var catalog = Cases["catalog song with minimal metadata"]()!;
        Assert.Equal(["M83"], catalog.Artists.Select(artist => artist.Name));
        Assert.Equal(new V2Keep("none", null), catalog.Keep);
        Assert.Equal(new V2LyricsAvailability(false, null, null), catalog.Lyrics);

        Assert.Equal("Hyperballad", Cases["title only among alternate titles"]()!.Title);
        Assert.Equal(TimeSpan.Zero, Cases["title only among alternate titles"]()!.LastPlayedAt!.Value.Offset);

        var library = Cases["library song with sparse metadata"]()!;
        Assert.Equal(["Blur"], library.Artists.Select(artist => artist.Name));
        Assert.Empty(library.AlbumArtists);
        Assert.Null(library.Album);
        Assert.Equal(new DateTimeOffset(2024, 7, 10, 1, 15, 30, 123, TimeSpan.Zero), library.LastPlayedAt);
    }

    private static ItemDetails Facts(string id = "ext-deezer-song-1", bool external = true, ItemDetailsProvider? provider = null,
        ItemDetailsKeep? keep = null, ItemDetailsMatch? match = null, ItemDetailsLyrics? lyrics = null, DateTimeOffset? lastPlayed = null) =>
        new(id, external, null, null, provider, null, null, false, keep!, match, lyrics!) { PlayCount = 3, LastPlayedAt = lastPlayed };

    private static JsonElement Library(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private static JsonValueKind Kind(JsonObject json, string name)
    {
        Assert.True(json.ContainsKey(name), $"'{name}' is missing");
        return json[name]?.GetValueKind() ?? JsonValueKind.Null;
    }

    /// <summary>
    /// Every serialized property of a contract type is present; one whose type isn't nullable is never null, and each
    /// value has the JSON type its CLR type promises, all the way down.
    /// </summary>
    private static void AssertShape(Type type, JsonNode? node, string path)
    {
        Assert.True(node is JsonObject, $"{path} is not an object");
        var json = node!.AsObject();
        var nullability = new NullabilityInfoContext();
        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            var ignore = property.GetCustomAttribute<JsonIgnoreAttribute>();
            if (ignore?.Condition == JsonIgnoreCondition.Always) continue;
            var name = property.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name ?? property.Name;
            var at = $"{path}.{name}";
            var info = nullability.Create(property);
            var optional = ignore?.Condition is JsonIgnoreCondition.WhenWritingNull or JsonIgnoreCondition.WhenWritingDefault;
            if (!json.TryGetPropertyValue(name, out var value))
            {
                Assert.True(optional, $"{at} is missing");
                continue;
            }
            AssertValue(info, value, at);
        }
    }

    private static void AssertValue(NullabilityInfo info, JsonNode? value, string at)
    {
        var type = Nullable.GetUnderlyingType(info.Type) ?? info.Type;
        var nullable = info.ReadState != NullabilityState.NotNull || Nullable.GetUnderlyingType(info.Type) != null;
        if (value == null)
        {
            Assert.True(nullable, $"{at} is null but its type is not nullable");
            return;
        }
        var kind = value.GetValueKind();
        if (type == typeof(string)) Assert.True(kind == JsonValueKind.String, $"{at} is {kind}, not a string");
        else if (type == typeof(bool)) Assert.True(kind is JsonValueKind.True or JsonValueKind.False, $"{at} is {kind}, not a boolean");
        else if (type == typeof(int) || type == typeof(long) || type == typeof(double)) Assert.True(kind == JsonValueKind.Number, $"{at} is {kind}, not a number");
        else if (type == typeof(DateTimeOffset)) Assert.Matches(Timestamp, value.GetValue<string>());
        else if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IReadOnlyDictionary<,>))
        {
            Assert.True(kind == JsonValueKind.Object, $"{at} is {kind}, not an object");
            foreach (var (key, entry) in value.AsObject()) AssertValue(info.GenericTypeArguments[1], entry, $"{at}.{key}");
        }
        else if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(IReadOnlyList<>))
        {
            Assert.True(kind == JsonValueKind.Array, $"{at} is {kind}, not an array");
            var index = 0;
            foreach (var entry in value.AsArray()) AssertValue(info.GenericTypeArguments[0], entry, $"{at}[{index++}]");
        }
        else if (type.Namespace == typeof(V2Track).Namespace) AssertShape(type, value, at);
        else Assert.Fail($"{at} has type {type.Name}, which this contract check does not know yet: add it here.");
    }
}
