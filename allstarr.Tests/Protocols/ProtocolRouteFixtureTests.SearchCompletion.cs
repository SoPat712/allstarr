using System.Net;
using System.Text.Json.Nodes;
using allstarr.Providers.Contracts;
using allstarr.Core.Matching;
using allstarr.Core.Protocols;
using allstarr.Models.Domain;
using allstarr.Models.Search;
using allstarr.Models.Subsonic;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    [Fact]
    public async Task ClientApiV2_SearchClosesTheBodyBeforeSavingArtistCandidates()
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var links = new Mock<ILibraryArtistLinks>();
        links.Setup(item => item.RecordCandidatesAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyCollection<string>>(),
                It.IsAny<IReadOnlyCollection<Artist>>(), It.IsAny<CancellationToken>()))
            .Returns(async () => { entered.TrySetResult(); await release.Task; });
        var gateway = V2BatchGateway();
        gateway.Setup(item => item.StreamSearchAsync(It.IsAny<ProtocolExecutionContext>(), "finish", 20,
                false, false, true, false,
                It.IsAny<Func<string, SearchResult, IReadOnlyList<ExternalPlaylist>, CancellationToken, Task>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((IReadOnlyList<string>)[]);
        using var factory = SearchV2Factory(gateway, _ => Json(200, """{"Items":[]}"""), services =>
        {
            services.RemoveAll<ILibraryArtistLinks>();
            services.AddSingleton(links.Object);
        });
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        try
        {
            using var response = await client.GetAsync("/allstarr/v1/search?q=finish&limit=20&types=artists",
                HttpCompletionOption.ResponseHeadersRead, guard.Token);
            await entered.Task.WaitAsync(guard.Token);
            using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(guard.Token));
            var final = JsonNode.Parse((await reader.ReadLineAsync(guard.Token))!)!;
            Assert.True(final["done"]!.GetValue<bool>());
            Assert.Null(await reader.ReadLineAsync(guard.Token));
            Assert.False(release.Task.IsCompleted);
        }
        finally { release.TrySetResult(); }
    }

    [Fact]
    public async Task ClientApiV2_SearchDeadlineStillFlushesDoneAndLateProviders()
    {
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateway = V2BatchGateway();
        gateway.Setup(item => item.StreamSearchAsync(It.IsAny<ProtocolExecutionContext>(), "deadline", 20,
                false, false, true, false,
                It.IsAny<Func<string, SearchResult, IReadOnlyList<ExternalPlaylist>, CancellationToken, Task>>(), It.IsAny<CancellationToken>()))
            .Returns(async (ProtocolExecutionContext _, string _, int _, bool _, bool _, bool _, bool _,
                Func<string, SearchResult, IReadOnlyList<ExternalPlaylist>, CancellationToken, Task> write, CancellationToken token) =>
            {
                await write("fast", new SearchResult(), [], token);
                entered.TrySetResult();
                try { await Task.Delay(Timeout.InfiniteTimeSpan, token); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { }
                return (IReadOnlyList<string>)["slow"];
            });
        using var factory = SearchV2Factory(gateway, _ => Json(200, """{"Items":[]}"""), services =>
        {
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(new RecommendationClock(clock));
        });
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var responseTask = client.GetAsync("/allstarr/v1/search?q=deadline&limit=20&types=artists",
            HttpCompletionOption.ResponseHeadersRead, guard.Token);
        await entered.Task.WaitAsync(guard.Token);
        clock.Advance(TimeSpan.FromMilliseconds(400));
        using var response = await responseTask.WaitAsync(guard.Token);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var reader = new StreamReader(await response.Content.ReadAsStreamAsync(guard.Token));
        // The fast answer is handled beside the services' search, so the deadline comes once a snapshot lists it.
        var line = JsonNode.Parse((await reader.ReadLineAsync(guard.Token))!)!;
        var elapsed = 400;
        while (line["providers"]!.AsArray().All(provider => provider!.GetValue<string>() != "fast"))
        {
            clock.Advance(TimeSpan.FromMilliseconds(250));
            elapsed += 250;
            line = JsonNode.Parse((await reader.ReadLineAsync(guard.Token))!)!;
        }
        clock.Advance(TimeSpan.FromMilliseconds(2750 - elapsed));
        var finalLine = await reader.ReadLineAsync(guard.Token);
        Assert.NotNull(finalLine);
        var final = JsonNode.Parse(finalLine)!;
        Assert.True(final["done"]!.GetValue<bool>());
        Assert.Equal("slow", Assert.Single(final["late"]!.AsArray())!.GetValue<string>());
        Assert.Equal("fast", Assert.Single(final["providers"]!.AsArray())!.GetValue<string>());
        Assert.Null(await reader.ReadLineAsync(guard.Token));
    }

    [Fact]
    public async Task ClientApiV2_SearchesWhoseFullReadsOutlastTheDeadlineStillEndWithOneWholeDoneLine()
    {
        // Weighing the stored song's match, which only its full read does, never finishes while the searches run, as a
        // read stuck behind a busy server would not. Several identical searches run at once.
        var clock = new ManualTimeProvider(DateTimeOffset.UtcNow);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gateway = SearchV2Gateway(new() { Songs = [V2BatchSong("known")] });
        gateway.Setup(item => item.GetPlayableProviderOrderAsync(It.IsAny<ProviderActorContext>(), It.IsAny<CancellationToken>()))
            .Returns(async (ProviderActorContext _, CancellationToken _) =>
            {
                await release.Task;
                return (IReadOnlyList<string>)["deezer"];
            });
        using var factory = SearchV2Factory(gateway, _ => Json(200, """{"Items":[]}"""), services =>
        {
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(new RecommendationClock(clock));
        });
        using var icons = new ProviderIconFiles();
        using var client = CreateClientApiClient(factory);
        icons.Use(factory.Services);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        await SeedClientDetailsAsync(factory, "listener", "known", personal: false);
        // Generous, as the whole suite runs beside it; the searches' own deadline is the test clock's.
        using var guard = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var responses = new List<HttpResponseMessage>();
        try
        {
            for (var index = 0; index < 4; index++)
                responses.Add(await client.GetAsync("/allstarr/v1/search?q=stored&limit=20&types=songs",
                    HttpCompletionOption.ResponseHeadersRead, guard.Token));
            var readers = new List<StreamReader>();
            var earlyTracks = new List<string>();
            foreach (var response in responses)
            {
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                var reader = new StreamReader(await response.Content.ReadAsStreamAsync(guard.Token));
                readers.Add(reader);
                // Each search lists the song from its first read and then waits for the full one.
                while (true)
                {
                    var line = JsonNode.Parse((await reader.ReadLineAsync(guard.Token))!)!;
                    Assert.False(line["done"]!.GetValue<bool>());
                    if (line["sections"]!["songs"]!.AsArray() is [{ } hit])
                    {
                        earlyTracks.Add(hit["track"]!["id"]!.GetValue<string>());
                        break;
                    }
                }
            }

            clock.Advance(TimeSpan.FromSeconds(3));
            for (var index = 0; index < readers.Count; index++)
            {
                // Lines between the first listing and the final one are earlier snapshots; the final one says done.
                JsonNode final;
                do
                {
                    var line = await readers[index].ReadLineAsync(guard.Token);
                    Assert.True(line != null, $"Search {index} ended without its final line.");
                    final = JsonNode.Parse(line)!;
                } while (!final["done"]!.GetValue<bool>());
                // The song goes out as its first read found it.
                var hit = Assert.Single(final["sections"]!["songs"]!.AsArray())!;
                Assert.Equal(earlyTracks[index], hit["track"]!["id"]!.GetValue<string>());
            }
            // Every final line came while the full reads were still held up. Once they let go, nothing follows them.
            Assert.False(release.Task.IsCompleted);
            release.TrySetResult();
            foreach (var reader in readers) Assert.Null(await reader.ReadLineAsync(guard.Token));
        }
        finally
        {
            release.TrySetResult();
            foreach (var response in responses) response.Dispose();
        }
    }
}
