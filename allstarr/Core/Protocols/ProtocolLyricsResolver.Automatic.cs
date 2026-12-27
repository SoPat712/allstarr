using System.Collections.Concurrent;
using allstarr.Core.Providers.Lyrics;
using allstarr.Core.Music;
using allstarr.Core.ClientApi;
using allstarr.Models.Domain;
using allstarr.Models.Lyrics;

namespace allstarr.Core.Protocols;

public sealed partial class ProtocolLyricsResolver
{
    private sealed class AutomaticSource(string id, Func<AutomaticSource, CancellationToken, Task<PreparedLyricsRead?>>? prepare,
        Func<CancellationToken, Task<LyricsInfo?>>? local, bool automaticEligible)
    {
        internal string Id => id;
        internal bool AutomaticEligible => automaticEligible;
        internal Func<AutomaticSource, CancellationToken, Task<PreparedLyricsRead?>>? Prepare => prepare;
        internal Func<CancellationToken, Task<LyricsInfo?>>? Local => local;
        internal PreparedLyricsRead? Read { get; set; }
        internal LyricsInfo? Lyrics { get; set; }
        internal bool Known { get; set; }
        internal bool Finished { get; set; }
        internal bool Deferred { get; set; }
        // The source gave an answer for this song, lyrics or none; one that failed, timed out or was skipped while
        // cooling down has not.
        internal bool Answered { get; set; }
        // Past its turn and still being waited for, without a slot of its own.
        internal bool RunsOn { get; set; }
    }

    private sealed class AutomaticLookup(string key, DateTimeOffset deadline, CancellationTokenSource timer,
        CancellationTokenSource cancellation, ProtocolExecutionContext protocol, Song song, bool householdOnly,
        string? preferred, long? recordingDurationMs, IReadOnlyList<AutomaticSource> sources, bool cacheOnly)
    {
        internal string Key => key;
        internal DateTimeOffset Deadline => deadline;
        internal ProtocolExecutionContext Protocol => protocol;
        internal Song Song => song;
        internal bool HouseholdOnly => householdOnly;
        internal string? Preferred => preferred;
        internal long? RecordingDurationMs => recordingDurationMs;
        internal bool CacheOnly => cacheOnly;
        internal IReadOnlyList<AutomaticSource> Sources => sources;
        internal CancellationToken Token => cancellation.Token;
        internal object Gate { get; } = new();
        internal TaskCompletionSource Changed { get; set; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Completion { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal string? MissKey { get; init; }
        internal bool RecordsMiss { get; init; }
        internal LyricsPickShares Picks { get; init; } = LyricsPickShares.None;
        internal bool MissCleared { get; set; }
        internal bool Observed { get; set; }
        internal bool VersionsAnnounced { get; set; }
        // Only sources that ran past their turn are left, so the lookup no longer stands in another song's way.
        internal bool OnlyRunsOn => Volatile.Read(ref _onlyRunsOn);
        private bool _onlyRunsOn;
        internal void Settle() => Volatile.Write(ref _onlyRunsOn,
            sources.Any(source => source.RunsOn && !source.Finished) && sources.All(source => source.RunsOn || source.Finished));
        internal void Pulse()
        {
            var changed = Changed;
            Changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
            changed.TrySetResult();
        }
        internal void Dispose() { cancellation.Dispose(); timer.Dispose(); }
    }

    private readonly ConcurrentDictionary<(string Lookup, string Source), DateTimeOffset> _localMisses = new();
    // A song no source has lyrics for is not asked about again for a day; asking on every play found nothing new.
    // It is kept with the stored lyrics so it holds across a restart.
    internal static readonly TimeSpan MissRememberedFor = TimeSpan.FromHours(24);
    private readonly object _automaticGate = new();
    private readonly Dictionary<string, AutomaticLookup> _automatic = new(StringComparer.Ordinal);
    // How many sources may run on past their turn at once, over all lookups; the next slow one is stopped at its turn's end.
    internal const int RunOnPlaces = 8;
    private readonly SemaphoreSlim _runningOn = new(RunOnPlaces, RunOnPlaces);
    private readonly CancellationTokenSource _automaticShutdown = CancellationTokenSource.CreateLinkedTokenSource(lifetime?.ApplicationStopping ?? default);
    private TimeProvider LyricsClock => timeProvider ?? TimeProvider.System;
    private LyricsLookupOptions LookupOptions { get; } = lookupOptions ?? new();

    internal static ProtocolExecutionContext WithLyricsToken(ProtocolExecutionContext context, CancellationToken token, DateTimeOffset deadline) =>
        new(context.Protocol, context.BackendInstanceId, context.VerifiedBackendPrincipalId, context.Principal,
            context.CorrelationId, deadline, token, context.Client)
        {
            Policy = context.Policy,
            RequestedItemId = context.RequestedItemId,
            IsPreparation = context.IsPreparation,
            RefreshLyrics = context.RefreshLyrics,
            IsReadOnly = context.IsReadOnly
        };

    private AutomaticLookup? EnterAutomatic(string key, ProtocolExecutionContext protocol, Song song, bool householdOnly,
        string? preferred, long? recordingDurationMs, Func<ProtocolExecutionContext, DateTimeOffset, IReadOnlyList<AutomaticSource>> build,
        bool cacheOnlyRequested = false, string? missKey = null, bool recordsMiss = false, LyricsPickShares? picks = null)
    {
        AutomaticLookup lookup;
        lock (_automaticGate)
        {
            if (_automatic.TryGetValue(key, out var existing)) return existing;
            if (_automaticShutdown.IsCancellationRequested) return null;
            var cacheOnly = cacheOnlyRequested || _automatic.Values.Count(current => !current.OnlyRunsOn) >= 4;
            var now = LyricsClock.GetUtcNow();
            var deadline = now.Add(cacheOnly ? LookupOptions.ResponseBudget : LookupOptions.BackgroundTimeout);
            if (protocol.Deadline < deadline) deadline = protocol.Deadline;
            if (deadline <= now) return null;
            var timer = new CancellationTokenSource(deadline - now, LyricsClock);
            var cancellation = CancellationTokenSource.CreateLinkedTokenSource(timer.Token, _automaticShutdown.Token);
            var owned = WithLyricsToken(protocol, cancellation.Token, deadline);
            lookup = new AutomaticLookup(key, deadline, timer, cancellation, owned, song, householdOnly,
                preferred, recordingDurationMs, build(owned, deadline), cacheOnly)
            { MissKey = missKey, RecordsMiss = recordsMiss, Picks = picks ?? LyricsPickShares.None };
            if (!cacheOnly) _automatic.Add(key, lookup);
        }
        // Started outside the gate: sources that answer from what is stored run to their end at once, and under the gate
        // every other song's lookup waited for them.
        _ = PopulateAutomaticAsync(lookup);
        return lookup;
    }

    private async Task PopulateAutomaticAsync(AutomaticLookup lookup)
    {
        using var preparation = new SemaphoreSlim(LookupOptions.Parallelism);
        using var remote = new SemaphoreSlim(LookupOptions.Parallelism);
        var bindings = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            await Task.WhenAll(lookup.Sources.Select(ReadAsync));
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            logger.LogWarning("Lyrics lookup ended before all sources completed ({ErrorType})", exception.GetType().Name);
        }
        finally
        {
            bool missed;
            lock (lookup.Gate)
            {
                missed = lookup.RecordsMiss && !lookup.CacheOnly && lookup.Sources.Count > 0 &&
                    lookup.Sources.All(source => source.Answered) && BestAutomatic(lookup) == null;
                foreach (var source in lookup.Sources) source.Finished = true;
                lookup.Pulse();
            }
            if (missed && applicationCache?.IsEnabled == true)
            {
                try { await applicationCache.SetStringAsync(lookup.MissKey!, "1", MissRememberedFor); }
                catch (Exception exception) { logger.LogWarning("A song without lyrics was not remembered ({ErrorType})", exception.GetType().Name); }
            }
            if (!lookup.CacheOnly)
                lock (_automaticGate) _automatic.Remove(lookup.Key);
            lookup.Completion.TrySetResult();
            lookup.Dispose();
        }

        async Task ReadAsync(AutomaticSource source)
        {
            try
            {
                if (source.Local != null)
                {
                    var key = (lookup.Key, source.Id);
                    if (!lookup.Protocol.RefreshLyrics && _localMisses.TryGetValue(key, out var expires) && expires > LyricsClock.GetUtcNow())
                    { source.Answered = true; return; }
                    using var timer = new CancellationTokenSource(LookupOptions.SourceTimeout, LyricsClock);
                    using var attempt = CancellationTokenSource.CreateLinkedTokenSource(lookup.Token, timer.Token);
                    var local = await source.Local(attempt.Token).WaitAsync(attempt.Token);
                    source.Answered = true;
                    if (local != null) { local.Source = source.Id; _localMisses.TryRemove(key, out _); }
                    else if (source.Id != "kept")
                    {
                        if (_localMisses.Count >= 512) _localMisses.Clear();
                        _localMisses[key] = LyricsClock.GetUtcNow().AddHours(6);
                    }
                    await AcceptAsync(source, local, true);
                    return;
                }
                if (providers is not IProtocolLyricsExecutionGateway gateway) return;
                source.Deferred = lookup.CacheOnly;
                using (allstarr.Core.Operations.RequestTiming.Current?.Stage("lock")) await preparation.WaitAsync(lookup.Token);
                try
                {
                    using var timer = new CancellationTokenSource(LookupOptions.SourceTimeout, LyricsClock);
                    using var attempt = CancellationTokenSource.CreateLinkedTokenSource(lookup.Token, timer.Token);
                    using (allstarr.Core.Operations.RequestTiming.Current?.Stage("resolve"))
                        source.Read = source.Prepare == null ? null : await source.Prepare(source, attempt.Token).WaitAsync(attempt.Token);
                    if (source.Read == null) { source.Deferred = false; return; }
                    // Another source already asks this service for the song and answers for both.
                    lock (bindings)
                        if (!bindings.Add(source.Read.Binding.ProviderId)) { source.Answered = true; return; }
                    allstarr.Core.Capabilities.ProviderLyricsResult? cached;
                    using (allstarr.Core.Operations.RequestTiming.Current?.Stage("fetch"))
                        cached = await gateway.ExecuteAsync(source.Read, LyricsCompletionMode.CacheOnly, attempt.Token).WaitAsync(attempt.Token);
                    if (HasLyrics(cached))
                    {
                        source.Answered = true;
                        source.Deferred = false;
                        await AcceptAsync(source, Map(cached!, source), true);
                        return;
                    }
                }
                finally { preparation.Release(); }
                if (lookup.CacheOnly) return;
                using (allstarr.Core.Operations.RequestTiming.Current?.Stage("lock")) await remote.WaitAsync(lookup.Token);
                // A slow source gives its slot to the next one in line and runs on, so it neither holds up the sources
                // queued behind it nor loses lyrics that are a second away.
                var held = remote;
                try
                {
                    using var limit = new CancellationTokenSource(LookupOptions.RunOnTimeout, LyricsClock);
                    using var attempt = CancellationTokenSource.CreateLinkedTokenSource(lookup.Token, limit.Token);
                    using var turn = new CancellationTokenSource(LookupOptions.SourceTimeout, LyricsClock);
                    var reading = gateway.ExecuteAsync(source.Read!, LyricsCompletionMode.OwnedAutomatic, attempt.Token);
                    if (!await EndsWithinItsTurnAsync(reading, turn.Token, attempt.Token))
                    {
                        if (_runningOn.Wait(0))
                        {
                            lock (lookup.Gate) { source.RunsOn = true; lookup.Settle(); }
                            held = _runningOn;
                            remote.Release();
                        }
                        else attempt.Cancel();
                    }
                    var result = await reading.WaitAsync(attempt.Token);
                    source.Answered = result != null && !attempt.IsCancellationRequested;
                    if (HasLyrics(result) && !attempt.IsCancellationRequested)
                        await AcceptAsync(source, Map(result!, source), false);
                }
                finally { held.Release(); }
            }
            catch (OperationCanceledException) { }
            catch (Exception exception)
            {
                logger.LogWarning("Lyrics source {Provider} failed ({ErrorType})", source.Id, exception.GetType().Name);
            }
            finally
            {
                lock (lookup.Gate) { source.Finished = true; lookup.Settle(); lookup.Pulse(); }
            }
        }

        async Task<bool> EndsWithinItsTurnAsync(Task reading, CancellationToken turn, CancellationToken attempt)
        {
            using var waiting = CancellationTokenSource.CreateLinkedTokenSource(attempt, turn);
            // How the read ended is the caller's to look at; here only whether it did.
            await reading.WaitAsync(waiting.Token).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            return reading.IsCompleted || attempt.IsCancellationRequested;
        }

        LyricsInfo Map(allstarr.Core.Capabilities.ProviderLyricsResult result, AutomaticSource source) =>
            LyricsVersions.Map(result, source.Id, lookup.Song.Duration,
                LyricsSearchIndex.AccountProvenance(source.Read!.Binding.AccountId, source.Read.Binding.AccountRevision));

        async Task AcceptAsync(AutomaticSource source, LyricsInfo? lyrics, bool known)
        {
            lookup.Token.ThrowIfCancellationRequested();
            lock (lookup.Gate)
            {
                source.Lyrics = lyrics;
                source.Known = known;
                if (lookup.Observed) ObserveAutomatic(lookup, BestAutomatic(lookup));
                lookup.Pulse();
            }
            if (lyrics != null && !lookup.RecordsMiss && !lookup.MissCleared && lookup.MissKey != null)
            {
                lookup.MissCleared = true;
                await ForgetMissAsync(lookup.MissKey);
            }
            if (lyrics != null && !lookup.HouseholdOnly && !lookup.Protocol.IsReadOnly)
            {
                if (lyrics.Versions == null) await IndexAsync(lookup.Protocol, lookup.Song, lyrics);
                else
                {
                    var versions = LyricsVersions.Candidates(source.Id, lyrics);
                    foreach (var version in versions)
                    {
                        version.Source = LyricsVersions.SourceId(source.Id, version.Metadata);
                        await IndexAsync(lookup.Protocol, lookup.Song, version);
                    }
                    if (searchIndex != null)
                        await searchIndex.ReconcileVersionsAsync(lookup.Protocol, lookup.Song, source.Id,
                            versions.Select(version => version.Source!).ToHashSet(StringComparer.Ordinal));
                }
            }
        }
    }

    private async Task ForgetMissAsync(string key)
    {
        if (applicationCache?.IsEnabled != true) return;
        try { await applicationCache.DeleteAsync(key); }
        catch (Exception exception) { logger.LogWarning("A remembered lyrics miss was not cleared ({ErrorType})", exception.GetType().Name); }
    }

    private static bool HasLyrics(allstarr.Core.Capabilities.ProviderLyricsResult? result) =>
        result?.Availability == allstarr.Core.Capabilities.ProviderLyricsAvailabilityState.Available &&
        (!string.IsNullOrWhiteSpace(result.Content) || result.Versions?.Any(version => !string.IsNullOrWhiteSpace(version.Content)) == true);

    private static IEnumerable<ProtocolLyricsCandidate> AutomaticCandidates(AutomaticLookup lookup) =>
        lookup.Sources.SelectMany(source => source.Lyrics == null
            ? new[] { new ProtocolLyricsCandidate(source.Id, null) { State = source.Deferred ? "pending" : source.Finished ? "unavailable" : "pending" } }
            : LyricsVersions.Candidates(source.Id, source.Lyrics).Select(version =>
                new ProtocolLyricsCandidate(source.Lyrics.Versions == null ? source.Id : LyricsVersions.SourceId(source.Id, version.Metadata), version)
                {
                    AutomaticEligible = source.AutomaticEligible,
                    IsDefaultVersion = RichLyricsMapper.Map(source.Lyrics) != null && (source.Lyrics.Versions == null ||
                        LyricsVersions.SourceId(source.Id, version.Metadata) == LyricsVersions.SourceId(source.Id, source.Lyrics.Metadata))
                })).Take(20);

    private static ProtocolLyricsCandidate? BestAutomatic(AutomaticLookup lookup)
    {
        var candidates = Assess(AutomaticCandidates(lookup), lookup.Song, lookup.RecordingDurationMs, lookup.Picks);
        var ready = candidates.Where(candidate => candidate.Assessment != null || RichLyricsMapper.Map(candidate.Lyrics) != null).ToArray();
        if (lookup.Preferred is { } preferred)
        {
            var pinned = ready.FirstOrDefault(candidate => candidate.SourceId == preferred) ??
                ready.FirstOrDefault(candidate => candidate.IsDefaultVersion && LyricsVersions.ProviderId(candidate.SourceId) == LyricsVersions.ProviderId(preferred)) ??
                ready.FirstOrDefault(candidate => LyricsVersions.ProviderId(candidate.SourceId) == LyricsVersions.ProviderId(preferred));
            if (pinned != null) return pinned;
        }
        return ready.Where(candidate => candidate.Assessment != null).OrderByDescending(candidate => candidate.Assessment!.Ranked)
            .ThenByDescending(candidate => candidate.Assessment!.LineCount).FirstOrDefault();
    }

    private static ProtocolLyricsCandidate? BestVersion(string provider, LyricsInfo? lyrics, Song song, long? recordingDurationMs,
        LyricsPickShares picks)
    {
        return LyricsVersions.Candidates(provider, lyrics).Select(version =>
        {
            var id = lyrics?.Versions == null ? provider : LyricsVersions.SourceId(provider, version.Metadata);
            return new ProtocolLyricsCandidate(id, version) { Assessment = picks.Apply(LyricsQuality.Evaluate(version, song, recordingDurationMs), id) };
        }).Where(candidate => candidate.Assessment != null).OrderByDescending(candidate => candidate.Assessment!.Ranked)
            .ThenByDescending(candidate => candidate.Assessment!.LineCount).FirstOrDefault();
    }

    // Lyrics already stored for another source must not answer for a source the listener chose that is still being asked.
    private static bool ChosenStillAnswering(AutomaticLookup lookup, ProtocolLyricsCandidate best) =>
        lookup.Preferred is { } preferred && LyricsVersions.ProviderId(preferred) != LyricsVersions.ProviderId(best.SourceId) &&
        lookup.Sources.Any(source => !source.Finished && source.Id == LyricsVersions.ProviderId(preferred));

    private static bool IsBestPossible(AutomaticLookup lookup, ProtocolLyricsCandidate best)
    {
        if (lookup.Preferred != null && LyricsVersions.ProviderId(best.SourceId) == LyricsVersions.ProviderId(lookup.Preferred)) return true;
        var score = best.Assessment?.Ranked ?? -1;
        var bestRank = lookup.Sources.ToList().FindIndex(source => source.Id == LyricsVersions.ProviderId(best.SourceId));
        return !lookup.Sources.Where((source, rank) => !source.Finished &&
            (source.Id == LyricsVersions.ProviderId(lookup.Preferred ?? "") || LyricsQuality.CanImprove(source.Id, rank, score, bestRank, lookup.Song,
                lookup.RecordingDurationMs, lookup.Picks.Bonus(source.Id)))).Any();
    }

    private bool Announces(AutomaticLookup lookup) =>
        clientUpdates != null && lookup.Protocol.Actor?.EffectiveUserId != null && !lookup.Protocol.IsPreparation &&
        !lookup.Protocol.IsReadOnly && !lookup.HouseholdOnly;

    private void ObserveAutomatic(AutomaticLookup lookup, ProtocolLyricsCandidate? best)
    {
        var context = lookup.Protocol;
        if (Announces(lookup) && context.Actor?.EffectiveUserId is { } owner)
            clientUpdates?.Observe(owner, string.IsNullOrWhiteSpace(context.RequestedItemId) ? lookup.Song.Id : context.RequestedItemId, best?.Lyrics);
    }

    private async Task<IReadOnlyList<ProtocolLyricsCandidate>> WaitAutomaticAsync(AutomaticLookup lookup,
        bool all, CancellationToken caller, DateTimeOffset responseDeadline, bool untilChosen = false,
        DateTimeOffset? firstLyricsDeadline = null, bool anyLyrics = false)
    {
        var now = LyricsClock.GetUtcNow();
        var budget = responseDeadline - now;
        if (lookup.Deadline - now < budget) budget = lookup.Deadline - now;
        if (budget < TimeSpan.Zero) budget = TimeSpan.Zero;
        using var timer = new CancellationTokenSource(budget, LyricsClock);
        using var waiting = CancellationTokenSource.CreateLinkedTokenSource(timer.Token, caller, _automaticShutdown.Token);
        while (true)
        {
            caller.ThrowIfCancellationRequested();
            if (providers is IProtocolLyricsExecutionGateway gateway)
            {
                AutomaticSource[] completed;
                lock (lookup.Gate) completed = lookup.Sources.Where(source => source.Lyrics != null && source.Read != null).ToArray();
                try { await Task.WhenAll(completed.Select(ValidateAsync)).WaitAsync(waiting.Token); }
                catch (OperationCanceledException) when (!caller.IsCancellationRequested) { }

                async Task ValidateAsync(AutomaticSource source)
                {
                    using var validationTimer = new CancellationTokenSource(LookupOptions.SourceTimeout, LyricsClock);
                    using var validation = CancellationTokenSource.CreateLinkedTokenSource(validationTimer.Token, caller, _automaticShutdown.Token);
                    try
                    {
                        if (!await gateway.IsCurrentAsync(source.Read!, validation.Token))
                            lock (lookup.Gate) source.Lyrics = null;
                    }
                    catch (OperationCanceledException) when (!caller.IsCancellationRequested) { }
                }
            }
            Task? changed;
            lock (lookup.Gate)
            {
                var best = BestAutomatic(lookup);
                // Nothing at all was found in time and sources are still answering: the first lyrics to arrive are the answer.
                var waitsOn = best == null && firstLyricsDeadline > LyricsClock.GetUtcNow() && timer.IsCancellationRequested &&
                    lookup.Deadline > LyricsClock.GetUtcNow() && !_automaticShutdown.IsCancellationRequested &&
                    lookup.Sources.Any(source => !source.Finished);
                // A version list asked for until the choice is settled stops where a single read would, so the choice it
                // reports is the one the lyrics read serves; services still answering are listed as pending.
                // Once the listener has an answer, later lyrics reach them as an update, so a repeat read does not wait again.
                if (!waitsOn && (timer.IsCancellationRequested || anyLyrics && best != null || _automaticShutdown.IsCancellationRequested || lookup.Sources.All(source => source.Finished) ||
                    (!all || untilChosen) && best != null && (lookup.Sources.Any(source => source.Known && source.Id == LyricsVersions.ProviderId(best.SourceId)) &&
                        !ChosenStillAnswering(lookup, best) || IsBestPossible(lookup, best) || lookup.Observed && Announces(lookup))))
                {
                    lookup.Observed = true;
                    ObserveAutomatic(lookup, best);
                    if (!all)
                    {
                        if (best?.Lyrics != null) best.Lyrics.Source = best.SourceId;
                        return best == null ? [] : [best];
                    }
                    var candidates = AutomaticCandidates(lookup).ToArray();
                    if (untilChosen && !lookup.CacheOnly && !lookup.VersionsAnnounced && lookup.Sources.Any(source => !source.Finished))
                    {
                        lookup.VersionsAnnounced = true;
                        _ = AnnounceSettledVersionsAsync(lookup, Versions(candidates));
                    }
                    return candidates;
                }
                changed = waitsOn ? null : lookup.Changed.Task;
            }
            if (changed == null) return await WaitAutomaticAsync(lookup, all, caller, firstLyricsDeadline!.Value, untilChosen, anyLyrics: true);
            try
            {
                using (allstarr.Core.Operations.RequestTiming.Current?.Stage("queue")) await changed.WaitAsync(waiting.Token);
            }
            catch (OperationCanceledException) when (!caller.IsCancellationRequested) { }
        }
    }

    // A version list answered while services were still looking is announced once they settle, if it changed.
    private async Task AnnounceSettledVersionsAsync(AutomaticLookup lookup, string answered)
    {
        await lookup.Completion.Task;
        var context = lookup.Protocol;
        if (context.Actor?.EffectiveUserId is not { } owner || context.IsPreparation || context.IsReadOnly || lookup.HouseholdOnly) return;
        string settled;
        lock (lookup.Gate) settled = Versions(AutomaticCandidates(lookup));
        if (settled != answered)
            clientUpdates?.VersionsChanged(owner, string.IsNullOrWhiteSpace(context.RequestedItemId) ? lookup.Song.Id : context.RequestedItemId, settled);
    }

    private static string Versions(IEnumerable<ProtocolLyricsCandidate> candidates) =>
        string.Join('\n', candidates.Select(candidate => candidate.SourceId + " " + (candidate.Lyrics != null ? "ready" : candidate.State)));

    public Task StartAsync(CancellationToken token) => Task.CompletedTask;
    public async Task StopAsync(CancellationToken token)
    {
        _automaticShutdown.Cancel();
        AutomaticLookup[] lookups;
        lock (_automaticGate) lookups = _automatic.Values.ToArray();
        await Task.WhenAll(lookups.Select(item => item.Completion.Task)).WaitAsync(token);
    }
}
