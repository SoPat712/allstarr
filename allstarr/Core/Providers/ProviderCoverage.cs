using allstarr.Core.ListeningHistory;
using System.Text.Json;
using allstarr.Providers.Contracts;
using allstarr.Core.Matching;
using allstarr.Core.Operations;
using allstarr.Core.Protocols;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Providers;

public sealed record ProviderCoverageResult(string Provider, string Capability, string Song, bool Found, DateTimeOffset At);

/// <summary>Asks each source for a rotating sample of the household's most-played songs, so its score can say whether it has them.</summary>
public sealed class ProviderCoverageRunner(
    IDbContextFactory<AllstarrDbContext> factory,
    TrackMatchPlayableSearch matches,
    IProtocolProviderGateway providers,
    TimeProvider time,
    IEffectiveProviderPolicyResolver? policies = null,
    ILogger<ProviderCoverageRunner>? logger = null)
{
    public const string Category = "provider-coverage";
    internal const int PoolSize = 200;
    internal const int SongsPerRun = 10;
    // A source short of a score is asked up to this many songs in one run.
    internal const int MostSongsPerRun = 2 * ProviderScoreService.MinimumSongs;
    private const int RunHours = 6;
    private static readonly TimeSpan RetainFor = TimeSpan.FromDays(30);
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(10);
    private static readonly string[] LocalLyricsSources = ["backend", "kept"];

    private sealed record PoolSong(string Title, string Artist, string? Album, int? DurationSeconds, string? Isrc);

    public async Task<DateTimeOffset?> LastRunAsync(CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        return await db.AuditEvents.AsNoTracking().Where(row => row.Category == Category)
            .OrderByDescending(row => row.CreatedAt).Select(row => (DateTimeOffset?)row.CreatedAt).FirstOrDefaultAsync(token);
    }

    /// <param name="onlyShort">Ask only the sources that have too few songs for a score yet.</param>
    public async Task RunAsync(CancellationToken token, bool onlyShort = false)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var user = await db.Users.AsNoTracking().Where(row => row.Enabled && row.IsAdmin && !row.IsSynthetic)
            .OrderBy(row => row.Id).FirstOrDefaultAsync(token);
        if (user == null) return;
        var pool = await db.ListeningEvents.AsNoTracking()
            .Where(play => play.Title != null && play.Artist != null &&
                (play.State == ListeningEventState.Completed || play.PositionTicks >= 30 * TimeSpan.TicksPerSecond) &&
                db.Users.Any(owner => owner.Id == play.OwnerUserId && !owner.IsSynthetic))
            .GroupBy(play => new { play.Title, play.Artist })
            .Select(group => new
            {
                group.Key.Title,
                group.Key.Artist,
                Album = group.Max(play => play.Album),
                Duration = group.Max(play => play.DurationMilliseconds),
                Isrc = group.Max(play => play.Isrc),
                Plays = group.Count()
            })
            .OrderByDescending(song => song.Plays).ThenBy(song => song.Title).ThenBy(song => song.Artist)
            .Take(PoolSize).ToArrayAsync(token);
        if (pool.Length == 0) return;
        ProtocolExecutionContext Context() => new(Enum.Parse<ProtocolKind>(user.BackendType, true), user.BackendInstanceId,
            user.BackendPrincipalId, new(user.Id, user.BackendType, user.BackendInstanceId, user.BackendPrincipalId, user.DisplayName, user.IsAdmin),
            Guid.CreateVersion7().ToString("N"), time.GetUtcNow().AddMinutes(10), token);
        var streaming = await matches.AutomaticStreamingSourcesAsync(Context(), token);
        var lyricsOrder = providers.GetProviderOrder(ProviderCapabilityKind.Lyrics);
        var lyrics = (policies == null ? lyricsOrder :
            (await policies.ResolveForUserAsync(user.Id, token)).ApplyAutomaticProviderAvailability(ProviderCapabilityKind.Lyrics, lyricsOrder))
            .Except(LocalLyricsSources, StringComparer.OrdinalIgnoreCase).ToArray();
        var scope = new TrackMatchScope(user.Id, user.BackendInstanceId, null, 2, 1, new HashSet<string>());
        var offset = (int)(time.GetUtcNow().ToUnixTimeSeconds() / (RunHours * 3600) * SongsPerRun % pool.Length);
        // A source with too few songs for a score (every source on a first run, later a new one or one that has only
        // now become able to answer) is asked for more songs in one run, until it has a score's worth.
        var window = time.GetUtcNow() - RetainFor;
        var measured = (await db.AuditEvents.AsNoTracking()
                .Where(row => row.Category == Category && row.CreatedAt >= window && row.SubjectId != null)
                .Select(row => new { row.SubjectId, row.CorrelationId }).Distinct().ToArrayAsync(token))
            .GroupBy(row => row.SubjectId!, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.Select(row => row.CorrelationId).ToHashSet(), StringComparer.OrdinalIgnoreCase);
        bool Short(string subject) => (measured.GetValueOrDefault(subject)?.Count ?? 0) < ProviderScoreService.MinimumSongs;
        var shortStreaming = streaming.Where(provider => Short($"{provider}/streaming")).ToArray();
        var shortLyrics = lyrics.Where(provider => Short($"{provider}/lyrics")).ToArray();
        if (onlyShort && shortStreaming.Length + shortLyrics.Length == 0) return;
        if (onlyShort) (streaming, lyrics) = (shortStreaming, shortLyrics);
        // The extra songs go only to a source that is answering: one that mostly can't answer now isn't asked more.
        var answers = new Dictionary<string, (int Asked, int Answered)>(StringComparer.OrdinalIgnoreCase);
        void Note(string subject, string song, bool answered)
        {
            var seen = answers.GetValueOrDefault(subject);
            answers[subject] = (seen.Asked + 1, seen.Answered + (answered ? 1 : 0));
            if (!answered) return;
            if (!measured.TryGetValue(subject, out var songs)) measured[subject] = songs = [];
            songs.Add(song);
        }
        bool Wanted(string subject) => Short(subject) &&
            answers.GetValueOrDefault(subject) is { Answered: > 0 } seen && seen.Answered * 2 >= seen.Asked;
        using var traffic = new HistoryRequestBudget();
        for (var index = 0; index < Math.Min(MostSongsPerRun, pool.Length); index++)
        {
            var extra = index >= SongsPerRun;
            string[] askStreaming = extra ? [.. shortStreaming.Where(item => Wanted($"{item}/streaming"))] : [.. streaming];
            string[] askLyrics = extra ? [.. shortLyrics.Where(item => Wanted($"{item}/lyrics"))] : lyrics;
            if (askStreaming.Length + askLyrics.Length == 0) break;
            var picked = pool[(offset + index) % pool.Length];
            var song = new PoolSong(picked.Title!, picked.Artist!, picked.Album,
                picked.Duration is > 0 ? (int)Math.Round(picked.Duration.Value / 1000d) : null, picked.Isrc);
            var key = ListeningHistoryImportService.Hash(FuzzyKey(song));
            var source = new ExternalTrackMatchSnapshot(key, "history", key, song.Title, song.Artist, song.Album, null, null, null, null, null);
            var results = new List<ProviderCoverageResult>();
            foreach (var provider in askStreaming)
            {
                var found = await matches.SourceHasSongAsync(Context(), provider, source, scope, token);
                Note($"{provider}/streaming", key, found != null);
                if (found is { } has) results.Add(new(provider, "streaming", key, has, time.GetUtcNow()));
            }
            var recording = await db.ListeningEvents.AsNoTracking()
                .Where(play => play.Title == song.Title && play.Artist == song.Artist && play.CanonicalRecordingId != null)
                .Select(play => play.CanonicalRecordingId).FirstOrDefaultAsync(token);
            // An imported play carries no length; the song's file in the library knows it.
            if (song.DurationSeconds is not > 0 && recording is { } known &&
                await db.LibraryTracks.AsNoTracking().Where(item => item.CanonicalRecordingId == known)
                    .MaxAsync(item => item.DurationMilliseconds, token) is > 0 and var length)
                song = song with { DurationSeconds = (int)Math.Round(length / 1000d) };
            // Several lyrics sources tell songs apart by their length and answer "no lyrics" at once without it, so a
            // song whose length isn't known says nothing about lyrics.
            if (song.DurationSeconds is > 0)
                foreach (var provider in askLyrics)
                {
                    var found = await HasLyricsAsync(Context(), provider, recording, key, song, token);
                    Note($"{provider}/lyrics", key, found != null);
                    if (found is { } has) results.Add(new(provider, "lyrics", key, has, time.GetUtcNow()));
                }
            await SaveAsync(results, token);
        }
        var cutoff = time.GetUtcNow() - RetainFor;
        await db.AuditEvents.Where(row => row.Category == Category && row.CreatedAt < cutoff).ExecuteDeleteAsync(token);
    }

    private static string FuzzyKey(PoolSong song) =>
        allstarr.Services.Common.FuzzyMatcher.NormalizeTitleForMatching(song.Title, song.Artist) + ":" + allstarr.Services.Common.FuzzyMatcher.NormalizeForMatching(song.Artist);

    // A source that can't answer says nothing about what it has, and its reliability score already reflects the failure.
    // Most lyrics sources find a song by its title and artist, and are asked that way, as a lyrics request asks them. One
    // that reads by its own id can only be asked about a song Allstarr has linked to it.
    private async Task<bool?> HasLyricsAsync(ProtocolExecutionContext context, string provider, Guid? recording, string key, PoolSong song,
        CancellationToken token)
    {
        try
        {
            if (ProtocolLyricsResolver.SearchLookupId(provider, key) is { } searched)
                return await providers.GetLyricsAsync(context, provider, searched, null, song.Title, [song.Artist], song.Album,
                    song.DurationSeconds, song.Isrc).WaitAsync(Patience, token) != null;
            if (recording is not { } known) return null;
            return await providers.GetRecordingLyricsAsync(context, provider, known, null, song.Title, [song.Artist], song.Album,
                song.DurationSeconds, isrc: song.Isrc).WaitAsync(Patience, token) != null;
        }
        catch (Exception error) when (!token.IsCancellationRequested)
        {
            // Only the kind of failure: a message could name an address or an account.
            logger?.LogDebug("Song check could not ask {Provider} for lyrics ({Failure})", provider, error.GetType().Name);
            return null;
        }
    }

    private async Task SaveAsync(IReadOnlyList<ProviderCoverageResult> results, CancellationToken token)
    {
        if (results.Count == 0) return;
        await using var db = await factory.CreateDbContextAsync(token);
        foreach (var result in results)
            db.AuditEvents.Add(new()
            {
                Id = Guid.CreateVersion7(),
                Category = Category,
                Action = "song-checked",
                Outcome = result.Found ? "found" : "missing",
                SubjectType = Category,
                SubjectId = $"{result.Provider}/{result.Capability}",
                CorrelationId = result.Song,
                DetailsJson = JsonSerializer.Serialize(result),
                CreatedAt = result.At
            });
        await db.SaveChangesAsync(token);
    }
}

public sealed class ProviderCoverageService(
    ProviderCoverageRunner runner,
    BackgroundTaskActivity activity,
    IConfiguration configuration,
    TimeProvider time,
    ILogger<ProviderCoverageService> logger) : BackgroundService
{
    private readonly TimeSpan interval = TimeSpan.FromHours(Math.Clamp(configuration.GetValue("ProviderCoverage:IntervalHours", 6d), 1, 168));
    private readonly TimeSpan initialDelay = TimeSpan.FromSeconds(Math.Clamp(configuration.GetValue("ProviderCoverage:InitialDelaySeconds", 600), 0, 86400));

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        activity.Register("provider-coverage", "Source song checks", interval, initialDelay: initialDelay);
        await base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            await Task.Delay(initialDelay, time, stoppingToken);
            // A restart shouldn't repeat a run that only just finished. A source still short of a score doesn't wait
            // for the next run, though: it alone is asked now.
            if (await runner.LastRunAsync(stoppingToken) is { } last && time.GetUtcNow() - last < interval)
            {
                await RunAsync(onlyShort: true, stoppingToken);
                var rest = interval - (time.GetUtcNow() - last);
                if (rest > TimeSpan.Zero) await Task.Delay(rest, time, stoppingToken);
            }
            while (!stoppingToken.IsCancellationRequested)
            {
                await RunAsync(onlyShort: false, stoppingToken);
                await Task.Delay(interval, time, stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    private async Task RunAsync(bool onlyShort, CancellationToken stoppingToken)
    {
        activity.Started("provider-coverage");
        var success = false;
        try
        {
            await runner.RunAsync(stoppingToken, onlyShort);
            success = true;
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { throw; }
        catch (Exception) { logger.LogWarning("Source song checks could not complete; they will resume at the next run"); }
        await activity.CompletedAsync("provider-coverage", success, stoppingToken);
    }
}
