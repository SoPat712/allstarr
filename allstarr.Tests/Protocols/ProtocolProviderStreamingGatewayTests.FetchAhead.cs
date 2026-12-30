using System.Net;
using allstarr.Providers.Contracts;
using allstarr.Core.Downloads;
using allstarr.Core.Protocols;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace allstarr.Tests;

public sealed partial class ProtocolProviderStreamingGatewayTests
{
    [Theory]
    [InlineData(ProtocolKind.Jellyfin)]
    [InlineData(ProtocolKind.Subsonic)]
    public async Task AFetchAheadOfTheFirstBytesFillsTheCacheWithinTheSeekGraceAndTheRestComesFromIt(ProtocolKind dialect)
    {
        await using var fixture = await RetainedOriginalCacheFixture.CreateAsync();
        const int lastHeadByte = 16_383;
        var fullOpening = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var fullRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rangeOpens = 0;
        var fullOpens = 0;
        var deezer = Streaming(fixture.Track.ProviderId, async (request, token) =>
        {
            if (request.Headers.Range?.Ranges.Single() is { From: { } from } range)
            {
                Interlocked.Increment(ref rangeOpens);
                var to = range.To ?? fixture.Bytes.Length - 1;
                var partial = fixture.Response(fixture.Bytes[(int)from..((int)to + 1)]);
                partial.StatusCode = HttpStatusCode.PartialContent;
                partial.Content.Headers.ContentRange = new(from, to, fixture.Bytes.Length);
                return partial;
            }
            Interlocked.Increment(ref fullOpens);
            fullOpening.TrySetResult();
            // Held back so the app can hang up while the rest of the song is still on its way.
            await fullRelease.Task.WaitAsync(token);
            return fixture.Response();
        });
        var qobuz = Streaming("qobuz", (_, _) => throw new InvalidOperationException("Only one service has this song."));
        var (gateway, _) = FailoverGateway(deezer, qobuz, fixture.Activity, managedTrackCache: fixture.Cache, clock: fixture.Clock);
        // A listener's usual start path, for a song that only one service can play.
        var context = StartPreferenceContext("Balanced", fixture.Clock, nonAutomatic: ProviderUseMode.Off, protocol: dialect);
        // Stored copies are kept per account and quality; these sources have no account.
        var scope = new DownloadedSongMappingScope(null, AudioQualityPolicy.RequestedQuality(context.Policy!.AudioQuality));
        try
        {
            // The app fetches the first bytes ahead of time.
            var head = (await gateway.OpenStreamAsync(context, fixture.Track.ProviderId, fixture.Track.Value,
                ProviderAudioQuality.Any, $"bytes=0-{lastHeadByte}"))!;
            var first = head.Response;
            Assert.False(head.IsCached);
            Assert.Equal(HttpStatusCode.PartialContent, first.StatusCode);
            Assert.Equal($"bytes 0-{lastHeadByte}/{fixture.Bytes.Length}", first.Content.Headers.ContentRange!.ToString());
            var headBytes = await first.Content.ReadAsByteArrayAsync().WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Equal(fixture.Bytes[..(lastHeadByte + 1)], headBytes);

            // Reading the head starts one full download of the song in the background.
            await fullOpening.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var filling = fixture.Cache.TransferCompletionAsync(fixture.Track, scope, null);
            Assert.False(filling.IsCompleted);

            // The app has what it wanted and hangs up.
            first.Dispose();
            Assert.Null(await fixture.Library.GetLocalPathForExternalSongAsync(scope, fixture.Track.ProviderId, fixture.Track.Value));
            // With nobody reading, the cache stops a playback download ten seconds later unless the whole song
            // has arrived, so here it arrives inside that window.
            await fixture.Clock.WaitForTimersAsync(TimeSpan.FromSeconds(10));
            fixture.Clock.Advance(TimeSpan.FromSeconds(9));
            fullRelease.TrySetResult();
            await filling.WaitAsync(TimeSpan.FromSeconds(10));

            var stored = await fixture.Library.GetLocalPathForExternalSongAsync(scope, fixture.Track.ProviderId, fixture.Track.Value);
            Assert.NotNull(stored);
            Assert.Equal(fixture.Bytes, await File.ReadAllBytesAsync(stored));

            // Later the song plays, and the app asks for the rest.
            var rest = $"bytes={lastHeadByte + 1}-";
            var tail = (await gateway.OpenStreamAsync(context, fixture.Track.ProviderId, fixture.Track.Value,
                ProviderAudioQuality.Any, rest))!;
            using var second = tail.Response;
            Assert.True(tail.IsCached);
            Assert.Equal("replay:managed-cache", tail.SelectionReason);

            // The stored copy comes back whole; the response layer cuts it to the range the app asked for.
            using var services = new ServiceCollection().AddLogging().AddControllers().Services.BuildServiceProvider();
            var http = new DefaultHttpContext { RequestServices = services };
            http.Request.Method = HttpMethods.Get;
            http.Request.Headers.Range = rest;
            http.Response.Body = new MemoryStream();
            var result = await new ProtocolStreamingResponseAdapter().CreateAsync(http, second, default,
                enableRangeProcessing: true, providerStream: true);
            await result.ExecuteResultAsync(new ActionContext(http, new(), new()));
            Assert.Equal(StatusCodes.Status206PartialContent, http.Response.StatusCode);
            Assert.Equal($"bytes {lastHeadByte + 1}-{fixture.Bytes.Length - 1}/{fixture.Bytes.Length}",
                http.Response.Headers.ContentRange.ToString());
            var tailBytes = ((MemoryStream)http.Response.Body).ToArray();
            Assert.Equal(fixture.Bytes[(lastHeadByte + 1)..], tailBytes);
            Assert.Equal(fixture.Bytes, headBytes.Concat(tailBytes).ToArray());

            // The service saw the head and one full download, and nothing for the rest.
            Assert.Equal(1, Volatile.Read(ref rangeOpens));
            Assert.Equal(1, Volatile.Read(ref fullOpens));
            deezer.Verify(item => item.GetStreamLeaseAsync(It.IsAny<ProviderExecutionContext>(),
                It.IsAny<ProviderStreamLeaseRequest>()), Times.Exactly(2));
            qobuz.Verify(item => item.GetStreamLeaseAsync(It.IsAny<ProviderExecutionContext>(),
                It.IsAny<ProviderStreamLeaseRequest>()), Times.Never);
        }
        finally { fullRelease.TrySetResult(); }
    }
}
