using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Serialization;
using allstarr.Core.Enrichment;
using allstarr.Core.Operations;
using allstarr.Core.Playback;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using allstarr.Services.Common;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Music;

public sealed record TasteNudgeRequest(string Kind, string Name, string Mode, bool TodayOnly = false, string? TimeZoneId = null);
public sealed record TasteNudge(string Kind, string Name, string Mode, DateTimeOffset? ExpiresAt);
public sealed record TasteStrength(string Name, int Strength, double Value);
public sealed record TasteLayer(IReadOnlyList<TasteStrength> Tags, IReadOnlyList<TasteStrength> Artists);
public sealed record TasteProfile(TasteLayer Lately, TasteLayer Usually, double LatelyWeight, IReadOnlyList<TasteNudge> Nudges, bool Paused, bool UseImportedHistory = true)
{
    /// <summary>Playlists whose songs don't count toward mixes, taste and Recap.</summary>
    public IReadOnlyList<TasteUncountedPlaylistSummary> UncountedPlaylists { get; init; } = [];
    /// <summary>Songs this listener marked as seasonal (true) or as ordinary all year (false).</summary>
    public IReadOnlyDictionary<string, bool> SeasonalMarks { get; init; } = new Dictionary<string, bool>();
}
public sealed record TasteUncountedPlaylistSummary(string Id, string Name, int Songs);
public sealed record TasteScore(double Score, IReadOnlyList<string> Reasons, bool Blocked = false);
internal sealed record TasteAffinity(string Name, double Lately, double Usually, DateTimeOffset At);
internal sealed record TasteOccurrence(DateTimeOffset At, double Position, double Listened, bool Done = false, bool Interrupted = false);
internal sealed record TastePlaybackLearning(DateTimeOffset At, double Value, IReadOnlyDictionary<string, string> Features, bool Legacy = false);
// How far values reach before they stop adding much. It grows with the listener's strongest value, so someone with years
// of history still has a difference between what they love and what they merely play.
internal sealed record TasteScales(double LatelyTag = 3, double LatelyArtist = 3, double UsuallyTag = 3, double UsuallyArtist = 3);
internal sealed class TasteDocument
{
    [JsonIgnore] public TasteScales Scales { get; set; } = new();
    public bool Paused { get; set; }
    public bool UseImportedHistory { get; set; } = true;
    public DateTimeOffset LearnAfter { get; set; }
    public Dictionary<string, TasteAffinity> Learned { get; set; } = [];
    public List<DateTimeOffset> Recent { get; set; } = [];
    public List<TasteNudge> Nudges { get; set; } = [];
    public Dictionary<string, DateTimeOffset> Receipts { get; set; } = [];
    public Dictionary<Guid, DateTimeOffset> Plays { get; set; } = [];
    public Dictionary<string, TastePlaybackLearning> PlaybackLearning { get; set; } = [];
    public Dictionary<string, TasteOccurrence> Occurrences { get; set; } = [];
    public List<TastePause> Pauses { get; set; } = [];
    public Dictionary<string, TasteUncountedPlaylist> Uncounted { get; set; } = [];
    public Dictionary<string, bool> Seasonal { get; set; } = [];
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public TasteProfileSnapshot? Snapshot { get; set; }
}

public sealed partial class TasteService(IDbContextFactory<AllstarrDbContext> factory, SharedTagStore tags, IPlatformClock clock,
    allstarr.Core.Jobs.DurableJobQueue? jobs = null, ILogger<TasteService>? logger = null)
{
    public static readonly TimeSpan LatelyHalfLife = TimeSpan.FromHours(6);
    // Live preferences halve over 30 days as listening changes.
    public static readonly TimeSpan UsuallyHalfLife = TimeSpan.FromDays(30);
    // Imported preferences halve over 180 days to preserve the long-term baseline.
    public static readonly TimeSpan ImportedHistoryHalfLife = TimeSpan.FromDays(180);
    // This much listening within the last hours makes them count in full; less counts for its share, so no single play or
    // skip turns the order of a mix around.
    private const double RecentFull = 8;
    private const double RecentBlend = .8;
    private static readonly TimeSpan RecentFor = 4 * LatelyHalfLife;
    private static readonly TimeSpan LoadedFor = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan RankingPatience = TimeSpan.FromSeconds(1);
    // Reading the taste again goes through every play there is, and one more play or tag hardly moves it.
    private static readonly TimeSpan RefreshSpacing = TimeSpan.FromMinutes(5);
    private sealed record LoadedTaste(long Revision, int Plays, long Learned, long Tags, DateTimeOffset At, TasteDocument Document);
    private readonly ConcurrentDictionary<Guid, LoadedTaste> loaded = new();
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> loading = new();
    private readonly SemaphoreSlim writes = new(1, 1);
    // How many live plays taught something since the start, per listener.
    private readonly ConcurrentDictionary<Guid, long> learnedPlays = new();

    public static double Decay(double value, TimeSpan age, TimeSpan halfLife) =>
        value * Math.Pow(.5, Math.Max(0, age.TotalSeconds) / halfLife.TotalSeconds);
    private static string Key(string kind, string name) => kind + ":" + name.Trim().ToLowerInvariant();
    private double Blend(TasteDocument document) =>
        RecentBlend * Math.Min(1, document.Recent.Sum(at => Decay(1, clock.UtcNow - at, LatelyHalfLife)) / RecentFull);
    private static double Bounded(double value, double scale) => value / (scale + Math.Abs(value));
    private static TasteDocument Read(TasteProfileRecord? row) => row == null ? new() : JsonSerializer.Deserialize<TasteDocument>(row.PayloadJson) ?? new();

    private void Prune(TasteDocument document)
    {
        var now = clock.UtcNow;
        document.Nudges.RemoveAll(item => item.ExpiresAt <= now);
        document.Recent.RemoveAll(at => at < now - RecentFor);
        foreach (var key in document.Receipts.Where(item => item.Value < now.AddDays(-8)).Select(item => item.Key).ToArray()) document.Receipts.Remove(key);
        foreach (var key in document.Plays.Where(item => item.Value < now.AddDays(-7)).Select(item => item.Key).ToArray()) document.Plays.Remove(key);
        foreach (var key in document.Occurrences.Where(item => item.Value.At < now.AddDays(-8)).Select(item => item.Key).ToArray()) document.Occurrences.Remove(key);
    }

    /// <summary>
    /// Keeps a taste ready for the next ranking. New plays and tags don't matter here: tags come in all day, and whatever ranks
    /// by the taste has it read again for them.
    /// </summary>
    internal async Task WarmAsync(Guid user, CancellationToken token) => await LoadAsync(user, token, background: true);

    private async Task<TasteDocument> LoadAsync(Guid user, CancellationToken token, IReadOnlyList<ListeningEventRecord>? history = null, bool background = false)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        await RequireUser(db, user, token);
        // This reads every play the listener has, so the result is kept until something it depends on changes.
        var row = await db.TasteProfiles.AsNoTracking().SingleOrDefaultAsync(item => item.OwnerUserId == user, token);
        var plays = await db.ListeningEvents.AsNoTracking().CountAsync(item => item.OwnerUserId == user &&
            (item.State == ListeningEventState.Completed || item.State == ListeningEventState.Skipped), token);
        var revision = row?.Revision ?? 0;
        TasteDocument? Known()
        {
            var now = clock.UtcNow;
            return loaded.TryGetValue(user, out var known) && known.Revision == revision && now - known.At < LoadedFor &&
                (background || known.Plays == plays && known.Learned == learnedPlays.GetValueOrDefault(user) && known.Tags == tags.Changes) &&
                !known.Document.Nudges.Any(item => item.ExpiresAt <= now) ? known.Document : null;
        }
        if (Known() is { } current) { RequestTiming.Current?.NoteCache(true); return current; }
        RequestTiming.Current?.NoteCache(false);
        // Background reads do not own the gate that foreground readers wait on.
        var gate = background ? null : loading.GetOrAdd(user, _ => new(1, 1));
        if (gate != null) await gate.WaitAsync(token);
        try
        {
            if (Known() is { } finished) return finished;
            var tagChanges = tags.Changes;
            var learned = learnedPlays.GetValueOrDefault(user);
            var document = Read(row);
            await RememberPlaybackAsync(db, user, document, token);
            Prune(document);
            if (!document.Paused)
                await AddListeningHistoryAsync(db, user, document, token,
                    history?.Count(item => item.State is ListeningEventState.Completed or ListeningEventState.Skipped) == plays ? history : null);
            document.Scales = Scales(document);
            var result = new LoadedTaste(revision, plays, learned, tagChanges, clock.UtcNow, document);
            await StoreProfileAsync(user, result, token);
            loaded[user] = result;
            return document;
        }
        finally { gate?.Release(); }
    }

    /// <summary>
    /// The taste a ranking reorders by. A long history takes seconds to read, so the taste last read is used while a newer one
    /// is read in the background, unless the listener changed it or a nudge has run out. With none read yet, the read is
    /// waited for briefly; past that, the listener's saved choices rank this answer.
    /// </summary>
    private async Task<TasteDocument> LoadForRankingAsync(Guid user, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        await RequireUser(db, user, token);
        var row = await db.TasteProfiles.AsNoTracking().SingleOrDefaultAsync(item => item.OwnerUserId == user, token);
        var revision = row?.Revision ?? 0;
        TasteDocument? Usable()
        {
            var now = clock.UtcNow;
            return loaded.TryGetValue(user, out var known) && known.Revision == revision &&
                !known.Document.Nudges.Any(item => item.ExpiresAt <= now) ? known.Document : null;
        }
        if (Usable() is { } known)
        {
            var plays = await db.ListeningEvents.AsNoTracking().CountAsync(item => item.OwnerUserId == user &&
                (item.State == ListeningEventState.Completed || item.State == ListeningEventState.Skipped), token);
            if (loaded.TryGetValue(user, out var current) && !refreshingProfiles.ContainsKey(user) &&
                Outdated(current.At, current.Plays != plays || current.Tags != tags.Changes))
                _ = RefreshProfileAsync(user, CancellationToken.None);
            RequestTiming.Current?.NoteCache(true);
            return known;
        }
        try { await RefreshProfileAsync(user, CancellationToken.None).WaitAsync(RankingPatience, token); }
        catch (TimeoutException) { }
        if (Usable() is { } read) return read;
        RequestTiming.Current?.NoteCache(false);
        var saved = Read(row);
        Prune(saved);
        saved.Scales = Scales(saved);
        return saved;
    }

    private bool Outdated(DateTimeOffset at, bool changed) => clock.UtcNow - at >= (changed ? RefreshSpacing : LoadedFor);

    private TasteScales Scales(TasteDocument document)
    {
        double Scale(string kind, bool lately) => Math.Max(3, document.Learned.Where(item => item.Key.StartsWith(kind + ":", StringComparison.Ordinal))
            .Select(item => Math.Abs(Decay(lately ? item.Value.Lately : item.Value.Usually, clock.UtcNow - item.Value.At, lately ? LatelyHalfLife : UsuallyHalfLife)))
            .DefaultIfEmpty(0).Max() / 4);
        return new(Scale("tag", true), Scale("artist", true), Scale("tag", false), Scale("artist", false));
    }

    private static async Task RequireUser(AllstarrDbContext db, Guid user, CancellationToken token)
    {
        if (!await db.Users.AnyAsync(item => item.Id == user && item.Enabled, token)) throw new UnauthorizedAccessException();
    }

    /// <summary>
    /// Saves a change to a listener's taste. A choice they made has the profile read again at once; a playback report
    /// comes several times per song and mostly moves the position, so it isn't a <paramref name="choice"/>.
    /// </summary>
    private async Task ChangeAsync(Guid user, Action<TasteDocument> change, CancellationToken token, bool choice = true)
    {
        var refresh = false;
        await writes.WaitAsync(token);
        try
        {
            await using var db = await factory.CreateDbContextAsync(token);
            await RequireUser(db, user, token);
            var row = await db.TasteProfiles.SingleOrDefaultAsync(item => item.OwnerUserId == user, token);
            var document = Read(row);
            refresh = choice && document.Snapshot != null;
            await RememberPlaybackAsync(db, user, document, token);
            Prune(document);
            var receipts = document.Receipts.Count;
            change(document);
            var learned = document.Receipts.Count > receipts;
            if (row == null) db.TasteProfiles.Add(row = new() { OwnerUserId = user });
            row.PayloadJson = JsonSerializer.Serialize(document);
            if (choice) row.Revision++;
            await db.SaveChangesAsync(token);
            if (learned) learnedPlays.AddOrUpdate(user, 1, (_, count) => count + 1);
        }
        finally { writes.Release(); }
        if (refresh) _ = RefreshProfileAsync(user, CancellationToken.None);
    }

    public async Task<TasteProfile> GetAsync(Guid user, CancellationToken token = default) => Profile(await LoadAsync(user, token));

    private TasteProfile Profile(TasteDocument document)
    {
        TasteLayer Layer(bool lately)
        {
            TasteStrength[] Top(string kind)
            {
                var scale = kind == "tag" ? lately ? document.Scales.LatelyTag : document.Scales.UsuallyTag
                    : lately ? document.Scales.LatelyArtist : document.Scales.UsuallyArtist;
                var rows = document.Learned.Where(item => item.Key.StartsWith(kind + ":", StringComparison.Ordinal))
                    .Select(item =>
                    {
                        var value = Decay(lately ? item.Value.Lately : item.Value.Usually, clock.UtcNow - item.Value.At, lately ? LatelyHalfLife : UsuallyHalfLife);
                        return new TasteStrength(item.Value.Name, (int)Math.Round(100 * Math.Abs(Bounded(value, scale))), value);
                    }).Where(item => item.Strength > 0).ToArray();
                // Plays credited to several artists together only say something about the artists themselves.
                var names = rows.Select(item => item.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
                return rows.Where(item => kind != "artist" || FuzzyMatcher.SplitCredits(item.Name) is not { Count: > 1 } credits || !credits.Any(names.Contains))
                    .OrderByDescending(item => item.Value > 0).ThenByDescending(item => Math.Abs(item.Value)).ThenBy(item => item.Name, StringComparer.Ordinal).Take(20).ToArray();
            }
            return new(Top("tag"), Top("artist"));
        }
        return new(Layer(true), Layer(false), Blend(document), document.Nudges, document.Paused, document.UseImportedHistory)
        {
            UncountedPlaylists = document.Uncounted.Values.OrderBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
                .Select(item => new TasteUncountedPlaylistSummary(item.Id, item.Name, item.Items.Count)).ToArray(),
            SeasonalMarks = document.Seasonal
        };
    }

    public Task PutNudgeAsync(Guid user, TasteNudgeRequest request, CancellationToken token = default)
    {
        var name = NormalizeName(request.Kind, request.Name);
        if (request.Mode is not ("more" or "less" or "never")) throw new ArgumentException("Invalid nudge.");
        DateTimeOffset? expires = null;
        if (request.TodayOnly)
        {
            if (string.IsNullOrWhiteSpace(request.TimeZoneId)) throw new ArgumentException("A local time zone is required.");
            TimeZoneInfo zone;
            try { zone = TimeZoneInfo.FindSystemTimeZoneById(request.TimeZoneId); }
            catch (Exception error) when (error is TimeZoneNotFoundException or InvalidTimeZoneException) { throw new ArgumentException("Invalid time zone."); }
            var midnight = TimeZoneInfo.ConvertTime(clock.UtcNow, zone).Date.AddDays(1);
            while (zone.IsInvalidTime(midnight)) midnight = midnight.AddMinutes(1);
            expires = new DateTimeOffset(TimeZoneInfo.ConvertTimeToUtc(midnight, zone));
        }
        return ChangeAsync(user, document =>
        {
            document.Nudges.RemoveAll(item => Key(item.Kind, item.Name) == Key(request.Kind, name));
            document.Nudges.Add(new(request.Kind, name, request.Mode, expires));
        }, token);
    }

    private static string NormalizeName(string kind, string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 200 || name.Any(char.IsControl)) throw new ArgumentException("Invalid name.");
        return kind switch
        {
            "tag" => SharedTagNormalization.Canonical(name, []) ?? throw new ArgumentException("Unknown canonical tag."),
            "artist" => name.Trim(),
            "song" => name.Trim(),
            _ => throw new ArgumentException("Invalid nudge kind.")
        };
    }

    public Task DeleteNudgeAsync(Guid user, string kind, string name, CancellationToken token = default)
    {
        name = NormalizeName(kind, name);
        return ChangeAsync(user, document => document.Nudges.RemoveAll(item => Key(item.Kind, item.Name) == Key(kind, name)), token);
    }

    internal async Task InterruptPendingAsync(CancellationToken token)
    {
        await writes.WaitAsync(token);
        try
        {
            await using var db = await factory.CreateDbContextAsync(token);
            await foreach (var row in db.TasteProfiles.AsAsyncEnumerable().WithCancellation(token))
            {
                var document = Read(row);
                var pending = document.Occurrences.Where(item => !item.Value.Done).Select(item => item.Key).ToArray();
                if (pending.Length == 0) continue;
                foreach (var key in pending)
                    document.Occurrences[key] = document.Occurrences[key] with { Done = true };
                row.PayloadJson = JsonSerializer.Serialize(document);
                row.Revision++;
            }
            await db.SaveChangesAsync(token);
        }
        finally { writes.Release(); }
    }

    public Task SetPausedAsync(Guid user, bool paused, CancellationToken token = default) => ChangeAsync(user, document =>
    {
        if (document.Paused == paused) return;
        document.Paused = paused;
        Pause(document, paused);
        document.LearnAfter = clock.UtcNow;
        document.Occurrences.Clear();
    }, token);

    public Task ResetAsync(Guid user, bool clearNudges, CancellationToken token = default) => ChangeAsync(user, document =>
    {
        document.Learned.Clear();
        document.Recent.Clear();
        document.Plays.Clear();
        document.Occurrences.Clear();
        document.PlaybackLearning.Clear();
        document.LearnAfter = clock.UtcNow;
        if (clearNudges) document.Nudges.Clear();
    }, token);

    private async Task<bool> ExcludedAsync(Guid user, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        return !await db.Users.AnyAsync(row => row.Id == user && row.Enabled && !row.IsSynthetic, token);
    }

    public async Task ObservePlaybackAsync(PlaybackSignalPayload payload, PlaybackTrackSnapshot? track, CancellationToken token)
    {
        if (payload.SourceKind != "protocol" || track?.CanonicalRecordingId == null ||
            await ExcludedAsync(payload.Scope.OwnerUserId, token)) return;
        if ((await ExclusionsAsync(payload.Scope.OwnerUserId, token)).Items.Contains(payload.ItemId)) return;
        var song = new Song { CanonicalRecordingId = track.CanonicalRecordingId, Artist = track.Artist };
        var features = await FeaturesAsync([song], token);
        var occurrence = payload.OccurrenceKey ?? payload.SignalKey;
        await ChangeAsync(payload.Scope.OwnerUserId, document =>
        {
            if (document.Paused || payload.ObservedAt < document.LearnAfter || payload.ObservedAt > clock.UtcNow || payload.ObservedAt < clock.UtcNow.AddDays(-8)) return;
            if (payload.Failed || payload.StreamSource?.RejectionReason != null || payload.Transition == PlaybackTransition.InferredStop)
            {
                document.Occurrences[payload.OccurrenceKey ?? payload.SignalKey] = new(payload.ObservedAt, 0, 0, true);
                return;
            }
            // A dated play arrives whole: what was heard teaches as a live play's stop would, without a start to measure from.
            if (payload.Dated)
            {
                var heard = TimeSpan.FromTicks(payload.PositionTicks ?? 0);
                if (ScopedPlaybackScrobbleDelivery.EligibleForCompletedScrobble(track.DurationMilliseconds, heard.Ticks))
                    Learn(document, occurrence, song, features[song], 1, payload.ObservedAt, true, history: true);
                else if (track.DurationMilliseconds is > 0)
                    Learn(document, occurrence, song, features[song], heard.TotalMilliseconds < track.DurationMilliseconds * .25 ? -1 : -.3, payload.ObservedAt, false, history: true);
                return;
            }
            if (payload.Transition == PlaybackTransition.Submission)
            {
                if (!payload.Paused) Learn(document, occurrence, song, features[song], 1, payload.ObservedAt, true, history: true);
                return;
            }
            var seconds = TimeSpan.FromTicks(payload.ReportedPositionTicks ?? payload.PositionTicks ?? 0).TotalSeconds;
            var previous = document.Occurrences.GetValueOrDefault(occurrence);
            if (previous?.Done == true || previous?.At > payload.ObservedAt) return;
            if (payload.Transition is PlaybackTransition.Start or PlaybackTransition.InferredStart)
            {
                document.Occurrences.TryAdd(occurrence, new(payload.ObservedAt, seconds, 0, Interrupted: seconds > 0));
                return;
            }
            if (previous == null) return;
            if (payload.Paused)
            {
                document.Occurrences[occurrence] = previous with { At = payload.ObservedAt, Position = seconds };
                return;
            }
            var elapsed = (payload.ObservedAt - previous.At).TotalSeconds;
            var delta = seconds - previous.Position;
            // Position jumps and long reporting gaps do not establish listening time.
            var listened = previous.Listened + (delta > 0 && delta <= elapsed + 2 && elapsed <= 300 ? Math.Min(delta, elapsed) : 0);
            var stopped = payload.Transition == PlaybackTransition.Stop;
            var qualified = ScopedPlaybackScrobbleDelivery.EligibleForCompletedScrobble(track.DurationMilliseconds, TimeSpan.FromSeconds(listened).Ticks) ||
                stopped && track.DurationMilliseconds is > 0 && listened * 1000 >= track.DurationMilliseconds;
            var interrupted = previous.Interrupted || delta < 0 || delta > elapsed + 2 || elapsed > 300;
            document.Occurrences[occurrence] = new(payload.ObservedAt, seconds, listened, stopped || qualified, interrupted);
            if (qualified) Learn(document, occurrence, song, features[song], 1, payload.ObservedAt, true, history: true);
            else if (PlaybackSignalJobHandler.Classify(payload, track, started: true) == ListeningEventState.Skipped &&
                !interrupted)
                Learn(document, occurrence, song, features[song], listened < 30 || listened * 1000 < track.DurationMilliseconds * .25 ? -1 : -.3, payload.ObservedAt, false, history: true);
        }, token, choice: false);
    }

    public async Task ObserveHeartAsync(Guid user, string receipt, Song song, DateTimeOffset at, CancellationToken token)
    {
        if (await ExcludedAsync(user, token)) return;
        var features = await FeaturesAsync([song], token);
        await ChangeAsync(user, document => Learn(document, "heart:" + receipt, song, features[song], 2, at, false), token);
    }

    private bool CanLearn(TasteDocument document, DateTimeOffset at) => !document.Paused && at > document.LearnAfter && at <= clock.UtcNow && at >= clock.UtcNow.AddDays(-8);

    private void Learn(TasteDocument document, string receipt, Song song, IReadOnlyDictionary<string, string> features, double value, DateTimeOffset at, bool play, bool history = false)
    {
        if (!CanLearn(document, at) || !document.Receipts.TryAdd(receipt, at)) return;
        if (play && song.CanonicalRecordingId is { } id)
        {
            if (document.Plays.TryGetValue(id, out var previous) && previous <= at && at - previous <= TimeSpan.FromDays(7)) value += .5;
            if (previous <= at) document.Plays[id] = at;
        }
        if (history) document.PlaybackLearning[receipt] = new(at, value, features);
        if (at >= clock.UtcNow - RecentFor) document.Recent.Add(at);
        foreach (var feature in features)
        {
            if (feature.Key.StartsWith("song:", StringComparison.Ordinal)) continue;
            var prior = document.Learned.GetValueOrDefault(feature.Key) ?? new(feature.Value, 0, 0, clock.UtcNow);
            document.Learned[feature.Key] = new(feature.Value,
                Decay(prior.Lately, clock.UtcNow - prior.At, LatelyHalfLife) + Decay(value, clock.UtcNow - at, LatelyHalfLife),
                Decay(prior.Usually, clock.UtcNow - prior.At, UsuallyHalfLife) + Decay(value, clock.UtcNow - at, UsuallyHalfLife), clock.UtcNow);
        }
    }

    private async Task<Dictionary<Song, IReadOnlyDictionary<string, string>>> FeaturesAsync(IReadOnlyList<Song> songs, CancellationToken token)
    {
        var profiles = await tags.GetTags(songs.Select(song => song.CanonicalRecordingId).OfType<Guid>().Distinct().ToArray(), token);
        return Features(songs, profiles);
    }

    private static Dictionary<Song, IReadOnlyDictionary<string, string>> Features(IReadOnlyList<Song> songs,
        IReadOnlyDictionary<Guid, SharedSongTags> profiles) => songs.Distinct().ToDictionary(song => song, song =>
        {
            var features = new Dictionary<string, string>();
            features[Key("song", PersonalMixRules.Key(song))] = song.Title;
            if (song.CanonicalRecordingId is { } id && profiles.TryGetValue(id, out var profile))
                foreach (var tag in profile.Tags) features[Key("tag", tag.Tag)] = tag.Tag;
            foreach (var artist in song.Artists.Append(song.Artist).Where(artist => !string.IsNullOrWhiteSpace(artist)).Distinct(StringComparer.OrdinalIgnoreCase))
                features[Key("artist", artist)] = artist.Trim();
            return (IReadOnlyDictionary<string, string>)features;
        });

    private TasteScore Score(TasteDocument document, IReadOnlyDictionary<string, string> features, string? seed, bool followed, bool artistAlone = false)
    {
        var matching = document.Nudges.Where(item => features.ContainsKey(Key(item.Kind, item.Name))).ToArray();
        if (matching.FirstOrDefault(item => item.Mode == "never") is { } blocked) return new(0, [$"You blocked {blocked.Name}"], true);
        var tagged = features.Keys.Any(key => key.StartsWith("tag:", StringComparison.Ordinal));
        if (!tagged && matching.Length == 0 && !artistAlone) return new(0, []);
        var reasons = new List<(double Weight, string Reason)>();
        var blend = Blend(document);
        var score = 0d;
        foreach (var feature in features)
        {
            if (!document.Learned.TryGetValue(feature.Key, out var affinity)) continue;
            var lately = Decay(affinity.Lately, clock.UtcNow - affinity.At, LatelyHalfLife);
            var usually = Decay(affinity.Usually, clock.UtcNow - affinity.At, UsuallyHalfLife);
            var tag = feature.Key.StartsWith("tag:", StringComparison.Ordinal);
            var today = blend * Bounded(lately, tag ? document.Scales.LatelyTag : document.Scales.LatelyArtist);
            var habit = (1 - blend) * Bounded(usually, tag ? document.Scales.UsuallyTag : document.Scales.UsuallyArtist);
            var contribution = today + habit;
            score += contribution / Math.Max(1, features.Keys.Count(key => !key.StartsWith("song:", StringComparison.Ordinal)));
            if (Math.Abs(contribution) < .01) continue;
            var name = affinity.Name;
            reasons.Add((Math.Abs(contribution), Math.Abs(today) > Math.Abs(habit)
                ? lately > 0 ? $"You've been playing {name} today" : $"You've been skipping {name} today"
                : usually > 0 ? $"You usually enjoy {name}" : $"You usually skip {name}"));
        }
        // The artist alone says less about a song than its artist and styles together.
        if (!tagged && artistAlone) score /= 2;
        foreach (var nudge in matching)
        {
            score += nudge.Mode == "more" ? 2 : -2;
            reasons.Add((2, $"You asked for {nudge.Mode} {nudge.Name}"));
        }
        var explanation = reasons.OrderByDescending(item => item.Weight).Select(item => item.Reason).Take(3).ToList();
        if (!string.IsNullOrWhiteSpace(seed)) explanation.Add($"Similar to {seed}");
        if (followed) explanation.Add("New from an artist you follow");
        return new(score, explanation);
    }

    public async Task<TasteScore> ScoreAsync(Guid user, Song song, string? seed = null, bool followed = false, CancellationToken token = default)
    {
        var document = await LoadAsync(user, token);
        return Score(document, (await FeaturesAsync([song], token))[song], seed, followed);
    }

    internal async Task<IReadOnlyDictionary<Song, TasteScore>> ScoreManyAsync(Guid user, IReadOnlyList<Song> songs, CancellationToken token)
    {
        var document = await LoadAsync(user, token);
        var features = await FeaturesAsync(songs, token);
        return features.ToDictionary(item => item.Key, item => Score(document, item.Value, null, false));
    }

    internal async Task<(IReadOnlyDictionary<Song, TasteScore> Scores, IReadOnlyList<TasteNudge> Nudges)> ScoreManyAsync(
        Guid user, IReadOnlyList<Song> songs, IReadOnlyDictionary<Guid, SharedSongTags> profiles, CancellationToken token,
        IReadOnlyList<ListeningEventRecord>? history = null)
    {
        var document = await LoadAsync(user, token, history);
        var features = Features(songs, profiles);
        return (features.ToDictionary(item => item.Key, item => Score(document, item.Value, null, false)), document.Nudges.ToArray());
    }

    internal async Task<IReadOnlySet<Song>> BlockedSongsAsync(Guid user, IReadOnlyList<Song> songs, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        await RequireUser(db, user, token);
        var document = Read(await db.TasteProfiles.AsNoTracking().SingleOrDefaultAsync(item => item.OwnerUserId == user, token));
        Prune(document);
        var features = await FeaturesAsync(songs, token);
        return features.Where(item => Score(document, item.Value, null, false).Blocked).Select(item => item.Key).ToHashSet();
    }

    // How far the first song of a source's list is ahead of its last. Learned taste moves a song about as much; a choice
    // the listener made (More or Less) always counts for more.
    private const double SourceOrderWeight = .5;
    private const int ShortList = 25;

    /// <summary>
    /// The songs in the order of the list they came in, moved up or down by taste, without the blocked ones. A song
    /// nobody tagged goes by what is known about its artist.
    /// </summary>
    public async Task<IReadOnlyList<Song>> RankAsync(Guid user, IReadOnlyList<Song> songs, string? seed = null, CancellationToken token = default)
    {
        var document = await LoadForRankingAsync(user, token);
        var features = await FeaturesAsync(songs, token);
        // Places in a short list lie close together: second of three says little about how similar a song is.
        var step = SourceOrderWeight / Math.Max(ShortList, songs.Count);
        return songs.Select((song, place) => (Song: song, Place: place, Taste: Score(document, features[song], seed, false, artistAlone: true)))
            .Where(item => !item.Taste.Blocked).OrderByDescending(item => item.Taste.Score - item.Place * step)
            .Select(item => item.Song.WithTasteReason(item.Taste.Reasons.FirstOrDefault())).ToArray();
    }
}
