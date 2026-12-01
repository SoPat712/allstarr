using System.Text.Json;
using allstarr.Models.Settings;
using allstarr.Services.Common;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Primitives;

namespace allstarr.Tests;

public class SpotifyPlaylistMergeHelperTests
{
    private const string JellyfinPlaylistId = "4383a46d8bcac3be2ef9385053ea18df";

    [Fact]
    public void ConfiguredPlaylist_UsesItsConfiguredName_WithoutAskingJellyfin()
    {
        var settings = new SpotifyImportSettings
        {
            Playlists =
            {
                new SpotifyPlaylistConfig { Name = "Discover Weekly", Id = "sp1", JellyfinId = JellyfinPlaylistId }
            }
        };

        Assert.Equal("Discover Weekly",
            SpotifyPlaylistMergeHelper.GetConfiguredPlaylistName(settings, JellyfinPlaylistId.ToUpperInvariant()));
    }

    [Fact]
    public void ConfiguredPlaylist_WithoutName_FallsBackToTheJellyfinLookup()
    {
        var settings = new SpotifyImportSettings
        {
            Playlists = { new SpotifyPlaylistConfig { Name = " ", Id = "sp1", JellyfinId = JellyfinPlaylistId } }
        };

        Assert.Null(SpotifyPlaylistMergeHelper.GetConfiguredPlaylistName(settings, JellyfinPlaylistId));
        Assert.Null(SpotifyPlaylistMergeHelper.GetConfiguredPlaylistName(new SpotifyImportSettings(), JellyfinPlaylistId));
    }

    [Fact]
    public void PlaylistLookup_CarriesTheUserIdAndTheClientsQueryToken()
    {
        var clientQuery = new QueryCollection(new Dictionary<string, StringValues>
        {
            ["api_key"] = "client-token",
            ["Fields"] = "Genres"
        });

        var query = SpotifyPlaylistMergeHelper.BuildPlaylistLookupQuery("user-1", clientQuery);

        Assert.Equal("user-1", query["userId"]);
        Assert.Equal("client-token", query["api_key"]);
        Assert.False(query.ContainsKey("Fields"));
    }

    [Fact]
    public void PlaylistLookup_CarriesTheApiKeySpellingOfTheClientsToken()
    {
        var clientQuery = new QueryCollection(new Dictionary<string, StringValues> { ["ApiKey"] = "client-token" });

        var query = SpotifyPlaylistMergeHelper.BuildPlaylistLookupQuery(null, clientQuery);

        Assert.Equal("client-token", query["ApiKey"]);
        Assert.False(query.ContainsKey("userId"));
    }

    [Theory]
    [InlineData(null, null)]
    [InlineData("", "")]
    [InlineData("", null)]
    [InlineData(null, "ABC")]
    [InlineData("", "ABC")]
    public void UnreadableSignature_NeverMatchesTheCachedOne(string? current, string? cached)
    {
        Assert.False(SpotifyPlaylistMergeHelper.IsCachedSignatureCurrent(current, cached));
    }

    [Fact]
    public void ReadableSignature_MatchesOnlyAnEqualCachedOne()
    {
        Assert.True(SpotifyPlaylistMergeHelper.IsCachedSignatureCurrent("ABC", "ABC"));
        Assert.False(SpotifyPlaylistMergeHelper.IsCachedSignatureCurrent("ABC", "DEF"));
        Assert.False(SpotifyPlaylistMergeHelper.IsCachedSignatureCurrent("ABC", null));
    }

    [Fact]
    public void LocalSongsMatchingNoSpotifyEntry_AreKeptAtTheFront_InJellyfinOrder()
    {
        var jellyfinItems = ParseItems(
            Local("local-a", "Song A"),
            Local("local-b", "Song B"),
            Local("local-c", "Song C"));
        var finalItems = new List<Dictionary<string, object?>>
        {
            Dict("local-b"),
            Dict("ext-squidwtf-song-1"),
        };

        var added = SpotifyPlaylistMergeHelper.AddUnplacedLocalItems(
            finalItems, jellyfinItems, LocalTracksPosition.First, ToDictionary);

        Assert.Equal(2, added);
        Assert.Equal(["local-a", "local-c", "local-b", "ext-squidwtf-song-1"], Ids(finalItems));
        Assert.Equal("Song A", finalItems[0]["Name"]?.ToString());
    }

    [Fact]
    public void LocalSongsMatchingNoSpotifyEntry_AreKeptAtTheBack_WhenThePlaylistSaysLast()
    {
        var jellyfinItems = ParseItems(Local("local-a", "Song A"), Local("local-c", "Song C"));
        var finalItems = new List<Dictionary<string, object?>> { Dict("ext-squidwtf-song-1") };

        SpotifyPlaylistMergeHelper.AddUnplacedLocalItems(
            finalItems, jellyfinItems, LocalTracksPosition.Last, ToDictionary);

        Assert.Equal(["ext-squidwtf-song-1", "local-a", "local-c"], Ids(finalItems));
    }

    [Fact]
    public void AllLocalSongsAreServed_WhenNoneMatchSpotify()
    {
        // 25 local songs and 4 injected ones: the list must hold all 29, as the header count says
        var jellyfinItems = ParseItems(Enumerable.Range(1, 25).Select(i => Local($"local-{i}", $"Song {i}")).ToArray());
        var finalItems = Enumerable.Range(1, 4).Select(i => Dict($"ext-squidwtf-song-{i}")).ToList();

        SpotifyPlaylistMergeHelper.AddUnplacedLocalItems(
            finalItems, jellyfinItems, LocalTracksPosition.First, ToDictionary);

        Assert.Equal(29, finalItems.Count);
        Assert.Equal(25, finalItems.Count(item => Id(item).StartsWith("local-", StringComparison.Ordinal)));
    }

    [Fact]
    public void UnplacedLocalSongs_AreNotDuplicated_AndAllstarrStubsAreNotTreatedAsLocal()
    {
        var jellyfinItems = ParseItems(
            Local("local-a", "Song A"),
            Local("local-a", "Song A"),
            Local("LOCAL-B", "Song B"),
            """{"Id":"stub-1","Name":"Stub","ServerId":"allstarr"}""",
            """{"Name":"No id"}""");
        var finalItems = new List<Dictionary<string, object?>>
        {
            // Cached lists come back with JsonElement values
            new() { ["Id"] = JsonDocument.Parse("\"local-b\"").RootElement }
        };

        var added = SpotifyPlaylistMergeHelper.AddUnplacedLocalItems(
            finalItems, jellyfinItems, LocalTracksPosition.Last, ToDictionary);

        Assert.Equal(1, added);
        Assert.Equal(["local-b", "local-a"], Ids(finalItems));
    }

    [Fact]
    public void PlaylistWithEverySongPlaced_IsLeftUnchanged()
    {
        var jellyfinItems = ParseItems(Local("local-a", "Song A"));
        var finalItems = new List<Dictionary<string, object?>> { Dict("local-a") };

        var added = SpotifyPlaylistMergeHelper.AddUnplacedLocalItems(
            finalItems, jellyfinItems, LocalTracksPosition.First, ToDictionary);

        Assert.Equal(0, added);
        Assert.Equal(["local-a"], Ids(finalItems));
    }

    private static string Local(string id, string name) =>
        $$"""{"Id":"{{id}}","Name":"{{name}}","ServerId":"jellyfin-server","Type":"Audio"}""";

    private static List<JsonElement> ParseItems(params string[] items) =>
        items.Select(json => JsonDocument.Parse(json).RootElement.Clone()).ToList();

    private static Dictionary<string, object?> Dict(string id) => new() { ["Id"] = id };

    private static Dictionary<string, object?> ToDictionary(JsonElement item) =>
        JsonSerializer.Deserialize<Dictionary<string, object?>>(item.GetRawText())!;

    private static string Id(Dictionary<string, object?> item) => item["Id"]?.ToString() ?? "";

    private static List<string> Ids(List<Dictionary<string, object?>> items) => items.Select(Id).ToList();
}
