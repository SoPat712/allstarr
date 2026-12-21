using System.Diagnostics;
using System.Globalization;
using System.Text;
using allstarr.Core.Playback;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace allstarr.Tests;

public sealed partial class ProtocolRouteFixtureTests
{
    /// <summary>
    /// A cached song's first byte waits only on the source itself: the bookkeeping around it (who is asking, their policy,
    /// the play's trace, the timing records) adds no more than a few milliseconds before the first byte, on both stream
    /// routes, also while something else is writing to the database.
    /// </summary>
    [Theory]
    [InlineData("v2", false)]
    [InlineData("v2", true)]
    [InlineData("jellyfin", false)]
    [InlineData("jellyfin", true)]
    public async Task PlaybackStart_ACachedSongsFirstByteWaitsOnNoBookkeeping(string route, bool busy)
    {
        using var factory = V2PlaybackFactory(configure: services =>
        {
            // The listener's policy is read from settings as a deployment reads it; the fixture's answer is kept, so the
            // fixture's service stays playable.
            var fixture = services.Last(item => item.ServiceType == typeof(IEffectiveProviderPolicyResolver)).ImplementationInstance!;
            services.RemoveAll<IEffectiveProviderPolicyResolver>();
            services.AddSingleton<EffectiveProviderPolicyResolver>();
            services.AddSingleton<IEffectiveProviderPolicyResolver>(provider =>
                new PolicyReadAsDeployed(provider.GetRequiredService<EffectiveProviderPolicyResolver>(), (IEffectiveProviderPolicyResolver)fixture));
        });
        using var client = CreateClientApiClient(factory);
        client.DefaultRequestHeaders.Authorization = new("Bearer", "listener-token");
        await SeedV2DetailsAsync(factory, "listener", "known", personal: true);
        var url = route == "v2" ? (await ResolveV2Playback(client, "ext-deezer-song-known", "original", diagnostics: factory))["url"]!.GetValue<string>()
            : "/Audio/ext-deezer-song-known/stream?static=true";
        client.DefaultRequestHeaders.Authorization = null;
        var store = factory.Services.GetRequiredService<PlaybackStartTimingStore>();
        using var stop = new CancellationTokenSource();
        // Another writer, as a busy server has: a scrobble, a heart, a job's lease, each holding the write lock a moment.
        var writer = busy ? Task.Run(() => HoldWritesAsync(factory, stop.Token)) : Task.CompletedTask;
        var samples = new List<(double Client, PlaybackStartSample Sample)>();
        try
        {
            for (var attempt = 0; attempt < 25; attempt++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                if (route == "jellyfin") request.Headers.TryAddWithoutValidation("Authorization", "MediaBrowser Client=\"Fixture\", DeviceId=\"phone\", Token=\"listener-token\"");
                var started = Stopwatch.GetTimestamp();
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
                var stream = await response.Content.ReadAsStreamAsync();
                var first = new byte[1];
                Assert.Equal(1, await stream.ReadAsync(first));
                var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                await stream.CopyToAsync(Stream.Null);
                Assert.True(response.IsSuccessStatusCode, route + " " + response.StatusCode);
                var id = Guid.Parse(response.Headers.GetValues("X-Allstarr-Playback-Request").Single());
                PlaybackStartSample? sample = null;
                for (var wait = 0; wait < 100 && sample == null; wait++)
                {
                    sample = (await store.ReadAsync(100, CancellationToken.None)).FirstOrDefault(item => item.Id == id && item.Outcome == "completed");
                    if (sample == null) await Task.Delay(20);
                }
                Assert.NotNull(sample);
                // The first few starts warm up the server's own caches and code paths.
                if (attempt >= 5) samples.Add((elapsed, sample));
            }
        }
        finally
        {
            await stop.CancelAsync();
            await writer;
        }
        static double Median(IEnumerable<double> values)
        {
            var sorted = values.Order().ToArray();
            return sorted.Length == 0 ? 0 : sorted[sorted.Length / 2];
        }
        double Phase(PlaybackStartSample sample, PlaybackStartPhase phase) => sample.Phases.Where(item => item.Phase == phase).Sum(item => item.ElapsedMs);
        var table = new StringBuilder($"{route} {(busy ? "busy" : "idle")} median of {samples.Count} (ms):");
        foreach (var phase in new[] { PlaybackStartPhase.Request, PlaybackStartPhase.Opening, PlaybackStartPhase.Resolution, PlaybackStartPhase.Delivery, PlaybackStartPhase.Send })
            table.Append(CultureInfo.InvariantCulture, $" {phase}={Median(samples.Select(item => Phase(item.Sample, phase))):0.0}");
        table.Append(CultureInfo.InvariantCulture, $" firstByte={Median(samples.Select(item => item.Sample.FirstByteMs ?? 0)):0.0}");
        table.Append(CultureInfo.InvariantCulture, $" client={Median(samples.Select(item => item.Client)):0.0}");
        // Bookkeeping that waits on the database's write lock (a write before the first byte gives up only after 100 ms)
        // shows as starts of 100 ms and more; a fixture start without it takes a few milliseconds.
        var firstByte = Median(samples.Select(item => item.Sample.FirstByteMs ?? double.MaxValue));
        Assert.True(firstByte < 60, table.ToString());
    }

    private sealed class PolicyReadAsDeployed(IEffectiveProviderPolicyResolver deployed, IEffectiveProviderPolicyResolver fixture)
        : IEffectiveProviderPolicyResolver
    {
        public async Task<EffectiveProviderPolicySnapshot> ResolveAsync(CancellationToken cancellationToken = default)
        {
            await deployed.ResolveAsync(cancellationToken);
            return await fixture.ResolveAsync(cancellationToken);
        }

        public async Task<EffectiveProviderPolicySnapshot> ResolveForUserAsync(Guid userId, CancellationToken cancellationToken = default)
        {
            await deployed.ResolveForUserAsync(userId, cancellationToken);
            return await fixture.ResolveForUserAsync(userId, cancellationToken);
        }
    }

    private static async Task HoldWritesAsync(ProtocolFactory factory, CancellationToken token)
    {
        var contexts = factory.Services.GetRequiredService<IDbContextFactory<AllstarrDbContext>>();
        try
        {
            while (!token.IsCancellationRequested)
            {
                await using (var db = await contexts.CreateDbContextAsync(token))
                {
                    await db.Database.OpenConnectionAsync(token);
                    await db.Database.ExecuteSqlRawAsync("BEGIN IMMEDIATE;", token);
                    await Task.Delay(40, CancellationToken.None);
                    await db.Database.ExecuteSqlRawAsync("COMMIT;", CancellationToken.None);
                }
                await Task.Delay(15, token);
            }
        }
        catch (OperationCanceledException) { }
    }
}
