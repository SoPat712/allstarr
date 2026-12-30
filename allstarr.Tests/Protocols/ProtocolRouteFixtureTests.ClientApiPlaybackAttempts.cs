using System.Net;
using System.Text.Json;
using allstarr.Providers.Contracts;
using allstarr.Core.Playback;
using allstarr.Core.Protocols;
using Microsoft.Extensions.DependencyInjection;
using Moq;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    // A media-server stream no source could serve answers 503 with what each source answered and the soonest wait, and
    // the same play stays readable by its request id: by the listener's device only, without any service's own text.
    [Theory]
    [InlineData("/Audio/ext-deezer-song-42/stream")]
    [InlineData("/Audio/ext-deezer-song-42/stream.flac")]
    public async Task ClientApi_FailedPlaybackSaysWhatEachSourceAnsweredAndWhenToRetry(string path)
    {
        var gateway = DeliveryGateway("flac", "flac");
        gateway.Setup(service => service.OpenStreamAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "42",
            It.IsAny<ProviderAudioQuality>(), It.IsAny<string?>(), It.IsAny<bool>())).Returns(() =>
        {
            var timing = PlaybackStartTimings.Current!;
            timing.Attempt("deezer", PlaybackAttemptOutcome.RateLimited, 30);
            timing.Attempt("qobuz", PlaybackAttemptOutcome.Paused, 20);
            throw new HttpRequestException("upstream said: secret-token https://media.example.test/a", null, HttpStatusCode.TooManyRequests);
        });
        using var factory = ClientPlaybackFactory(gateway);
        using var client = CreateClientApiClient(factory);
        var registry = factory.Services.GetRequiredService<IProviderRegistry>();
        string Name(string provider) => registry.TryGet(provider, out var descriptor) ? descriptor!.DisplayName : provider;

        using var streamRequest = ClientPlaybackRequest(path);
        using var stream = await client.SendAsync(streamRequest);
        var failure = await stream.Content.ReadAsStringAsync();
        Assert.True(stream.StatusCode == HttpStatusCode.ServiceUnavailable, failure);
        var requestId = stream.Headers.GetValues("X-Allstarr-Playback-Request").Single();
        var retryAfter = stream.Headers.RetryAfter?.Delta?.TotalSeconds;
        Assert.InRange(retryAfter ?? 0, 18, 20);
        Assert.DoesNotContain("secret-token", failure);
        Assert.DoesNotContain("example.test", failure);
        AssertAttempts(failure, requestId, includesError: true);

        var text = await ReadFinishedPlaybackAsync(client, requestId);
        AssertAttempts(text, requestId, includesError: false);
        using (var json = JsonDocument.Parse(text))
        {
            // A play nothing served names no serving source.
            Assert.False(json.RootElement.TryGetProperty("provider", out _));
            Assert.Equal("ext-deezer-song-42", json.RootElement.GetProperty("trackId").GetString());
        }
        Assert.DoesNotContain("account", text, StringComparison.OrdinalIgnoreCase);

        foreach (var (user, device) in new[] { ("other", "phone"), ("listener", "tablet") })
        {
            using var request = ClientPlaybackRequest($"/allstarr/v1/playback/{requestId}", user, device);
            using var response = await client.SendAsync(request);
            await AssertClientApiError(response, 404, "not_found");
        }

        void AssertAttempts(string body, string id, bool includesError)
        {
            using var json = JsonDocument.Parse(body);
            var root = json.RootElement;
            Assert.Equal(id, root.GetProperty("playbackId").GetString());
            Assert.Equal("failed", root.GetProperty("outcome").GetString());
            Assert.InRange(root.GetProperty("retryAfterSeconds").GetInt32(), 18, 20);
            var attempts = root.GetProperty("attempts").EnumerateArray().ToArray();
            Assert.Equal([("deezer", Name("deezer"), "rate-limited", 30), ("qobuz", Name("qobuz"), "paused", 20)],
                attempts.Select(attempt => (attempt.GetProperty("providerId").GetString(), attempt.GetProperty("providerName").GetString(),
                    attempt.GetProperty("outcome").GetString(), attempt.GetProperty("retryAfterSeconds").GetInt32())));
            Assert.All(attempts, attempt => Assert.True(attempt.GetProperty("at").TryGetDateTimeOffset(out _)));
            Assert.Equal("Deezer", attempts[0].GetProperty("providerName").GetString());
            Assert.Equal(includesError, root.TryGetProperty("error", out _));
        }
    }

    [Fact]
    public async Task ClientApi_PlaybackServedAfterAFailedSourceSaysWhichFailed()
    {
        var gateway = DeliveryGateway("flac", "flac");
        gateway.Setup(service => service.OpenStreamAsync(It.IsAny<ProtocolExecutionContext>(), "deezer", "42",
            It.IsAny<ProviderAudioQuality>(), null, It.IsAny<bool>())).ReturnsAsync(() =>
        {
            var timing = PlaybackStartTimings.Current!;
            timing.Attempt("qobuz", PlaybackAttemptOutcome.TimedOut, null);
            timing.Select("deezer", false, null);
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(DeliveryBytes("flac")) };
            response.Content.Headers.ContentType = new("audio/flac");
            return new ProtocolProviderStream(response, new ProviderStreamLease("fixture",
                new Uri("https://fixture.invalid/audio"), DateTimeOffset.UtcNow.AddMinutes(1), true, true,
                DeliveryMedia("flac", "flac"), ProviderStreamRetryBehavior.DoNotRetry), "deezer", "42");
        });
        using var factory = ClientPlaybackFactory(gateway);
        using var client = CreateClientApiClient(factory);
        using var streamRequest = ClientPlaybackRequest("/Audio/ext-deezer-song-42/stream");
        using var stream = await client.SendAsync(streamRequest);
        Assert.Equal(HttpStatusCode.OK, stream.StatusCode);
        await stream.Content.ReadAsByteArrayAsync();
        var requestId = stream.Headers.GetValues("X-Allstarr-Playback-Request").Single();

        using var json = JsonDocument.Parse(await ReadFinishedPlaybackAsync(client, requestId));
        Assert.Equal("played", json.RootElement.GetProperty("outcome").GetString());
        Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("retryAfterSeconds").ValueKind);
        var attempt = Assert.Single(json.RootElement.GetProperty("attempts").EnumerateArray());
        Assert.Equal(("qobuz", "timed-out"), (attempt.GetProperty("providerId").GetString(), attempt.GetProperty("outcome").GetString()));
        Assert.False(attempt.TryGetProperty("retryAfterSeconds", out _));
        Assert.Equal("deezer", json.RootElement.GetProperty("provider").GetProperty("id").GetString());
    }

    // The play's last record is written as its response ends, so a read straight after may still see it opening.
    private static async Task<string> ReadFinishedPlaybackAsync(HttpClient client, string requestId)
    {
        for (var attempt = 0; ; attempt++)
        {
            using var request = ClientPlaybackRequest($"/allstarr/v1/playback/{requestId}");
            using var response = await client.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            Assert.True(response.StatusCode == HttpStatusCode.OK, text);
            using var json = JsonDocument.Parse(text);
            if (json.RootElement.TryGetProperty("outcome", out _) || attempt == 50) return text;
            await Task.Delay(50);
        }
    }
}
