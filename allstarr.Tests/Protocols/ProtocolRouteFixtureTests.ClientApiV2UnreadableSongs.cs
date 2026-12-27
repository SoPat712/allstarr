using System.Net;
using System.Text.Json;
using allstarr.Core.Protocols;
using allstarr.Models.Search;
using allstarr.Models.Subsonic;
using Microsoft.AspNetCore.WebUtilities;
using Moq;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    [Fact]
    public async Task ClientApiV2_ASongWithAnOddLengthOrTitleDoesNotTakeTheSearchWithIt()
    {
        // An upload of a stream that ran for a month, one with a negative length, and a title with a line break.
        var days = V2BatchSong("known");
        (days.Title, days.Duration, days.PreciseDuration) = ("Utopia radio", 30 * 86_400, null);
        var negative = V2BatchSong("negative");
        (negative.Title, negative.Duration, negative.PreciseDuration) = ("Utopia live", -1, null);
        var broken = V2BatchSong("broken");
        broken.Title = "Utopia\nfull album";
        var usual = V2BatchSong("usual");
        usual.Title = "Utopia";
        var gateway = SearchV2Gateway();
        gateway.Setup(item => item.StreamSearchAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<int>(),
                It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(),
                It.IsAny<Func<string, SearchResult, IReadOnlyList<ExternalPlaylist>, CancellationToken, Task>>(), It.IsAny<CancellationToken>()))
            .Returns(async (ProtocolExecutionContext _, string _, int _, bool _, bool _, bool _, bool _,
                Func<string, SearchResult, IReadOnlyList<ExternalPlaylist>, CancellationToken, Task> write, CancellationToken token) =>
            {
                await write("deezer", new() { Songs = [days, negative, broken, usual] }, [], token);
                return (IReadOnlyList<string>)[];
            });
        using var factory = SearchV2Factory(gateway, _ => Json(200, """{"Items":[]}"""));
        using var icons = new ProviderIconFiles();
        using var client = CreateClientApiClient(factory);
        icons.Use(factory.Services);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        await SeedClientDetailsAsync(factory, "listener", "known", personal: false);

        using var response = await client.GetAsync("/allstarr/v1/search?q=utopia&limit=10&types=songs");
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, text);
        var songs = SearchV2Lines(text)[^1]["sections"]!["songs"]!.AsArray();
        Assert.Equal(4, songs.Count);
    }

    [Fact]
    public async Task ClientApiV2_ALibrarySongThatCannotBeReadIsLeftOutAlone()
    {
        string[] ids = ["song1", "song2", "song3", "song4", "song5"];
        using var factory = SearchV2Factory(SearchV2Gateway(), request =>
        {
            var query = QueryHelpers.ParseQuery(request.RequestUri!.Query);
            if (query.ContainsKey("SearchTerm"))
                return Json(200, JsonSerializer.Serialize(new
                {
                    Items = ids.Select(id => new { Id = id, Name = "Copper sky " + id, Type = "Audio", Artists = new[] { "Band " + id }, Album = "Album " + id, RunTimeTicks = 2000000000 })
                }));
            var asked = (query.GetValueOrDefault("ids").ToString() + "," + query.GetValueOrDefault("Ids").ToString())
                .Split(',', StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.Ordinal).ToArray();
            if (asked.Contains("song3")) throw new FormatException("This song's stored details are unreadable.");
            return Json(200, JsonSerializer.Serialize(new
            {
                Items = asked.Select(id => new { Id = id, Type = "Audio", Name = "Copper sky " + id, Artists = new[] { "Band " + id }, Album = "Album " + id, RunTimeTicks = 2000000000, UserData = new { IsFavorite = false } })
            }));
        });
        using var icons = new ProviderIconFiles();
        using var client = CreateClientApiClient(factory);
        icons.Use(factory.Services);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");

        using var response = await client.GetAsync("/allstarr/v1/search?q=copper%20sky&limit=10&types=songs");
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, text);
        var found = SearchV2Lines(text)[^1]["sections"]!["songs"]!.AsArray().Select(hit => hit!["track"]?["libraryItemId"]?.GetValue<string>()).ToArray();
        Assert.Equal(["song1", "song2", "song4", "song5"], found.Where(id => id != null).Order());
    }
}
