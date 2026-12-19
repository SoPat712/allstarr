using System.Net;
using allstarr.Core.Matching;
using allstarr.Core.Protocols;
using allstarr.Models.Search;
using allstarr.Models.Subsonic;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    [Fact]
    public async Task ClientApiV2_OneServicesSlowLibraryCheckDoesNotHoldBackTheNextService()
    {
        // The first service's song waits in its library check until the second service's songs are being checked too.
        // Answers handled strictly one after another never get there: the second check starts only once the first gives up.
        var first = V2BatchSong("first");
        var second = V2BatchSong("second");
        second.Title = "Second song";
        var secondChecked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var overlapped = false;
        var gateway = SearchV2Gateway();
        gateway.Setup(item => item.StreamSearchAsync(It.IsAny<ProtocolExecutionContext>(), It.IsAny<string>(), It.IsAny<int>(),
                It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<bool>(),
                It.IsAny<Func<string, SearchResult, IReadOnlyList<ExternalPlaylist>, CancellationToken, Task>>(), It.IsAny<CancellationToken>()))
            .Returns(async (ProtocolExecutionContext _, string _, int _, bool _, bool _, bool _, bool _,
                Func<string, SearchResult, IReadOnlyList<ExternalPlaylist>, CancellationToken, Task> write, CancellationToken token) =>
            {
                await write("deezer", new() { Songs = [first] }, [], token);
                await write("qobuz", new() { Songs = [second] }, [], token);
                return (IReadOnlyList<string>)[];
            });
        var index = new Mock<ILibraryIndexService>();
        index.Setup(item => item.FindKnownRecordingTracksAsync(It.IsAny<ProtocolExecutionContext>(),
                It.IsAny<IReadOnlyList<LibraryRecordingLookup>>(), It.IsAny<CancellationToken>()))
            .Returns(async (ProtocolExecutionContext _, IReadOnlyList<LibraryRecordingLookup> lookups, CancellationToken _) =>
            {
                if (lookups.Any(lookup => lookup.PublicId == second.Id)) secondChecked.TrySetResult();
                // Search's own check (the one with the song's facts) waits less than the second search gives it, so it
                // still finishes when nothing else checks the second song meanwhile.
                if (lookups.Any(lookup => lookup.PublicId == first.Id && lookup.Facts != null))
                    overlapped = await Task.WhenAny(secondChecked.Task, Task.Delay(750, CancellationToken.None)) == secondChecked.Task;
                return (IReadOnlyDictionary<string, string>)new Dictionary<string, string>();
            });
        using var factory = SearchV2Factory(gateway, _ => Json(200, """{"Items":[]}"""), services =>
        {
            services.RemoveAll<ILibraryIndexService>();
            services.AddSingleton(index.Object);
        });
        using var icons = new ProviderIconFiles();
        using var client = CreateClientApiClient(factory);
        icons.Use(factory.Services);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");

        using var response = await client.GetAsync("/allstarr/v1/search?q=stored&limit=10&types=songs");
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.StatusCode == HttpStatusCode.OK, text);
        Assert.True(overlapped, "The second service's songs were checked only after the first service's check gave up.");
        var titles = SearchV2Lines(text)[^1]["sections"]!["songs"]!.AsArray()
            .Select(hit => hit!["track"]!["title"]!.GetValue<string>()).ToArray();
        Assert.Contains(first.Title, titles);
        Assert.Contains(second.Title, titles);
    }
}
