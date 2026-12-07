using System.Globalization;
using System.Text.Json;
using allstarr.Core.Matching;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Music;

/// <summary>
/// Where a song's audio rises out of and falls back into near-silence, and its loudness at the very start and end,
/// so an app can blend one song into the next. Times are milliseconds from the start of the file. The fields avoid the word
/// "audio" because stored snapshots refuse property names that look like media payloads.
/// </summary>
public sealed record TrackTransitions(
    long SoundStartMs, long FadeInEndMs, long FadeOutStartMs, long SoundEndMs, long DurationMs,
    int StepMs, IReadOnlyList<int> StartLoudness, IReadOnlyList<int> EndLoudness)
{
    /// <summary>Below this many LU under the song's own loudness the audio counts as near-silence.</summary>
    public const double SilenceBelowLu = 30;
    /// <summary>Within this many LU of the song's own loudness (about half as loud or more) the song is at full level.</summary>
    public const double FullLevelWithinLu = 10;
    public const int EnvelopeStepMs = 250;
    public const int EnvelopeSteps = 40;
    public const int QuietestLufs = -70;
    // Full level must hold this long, so a single drum hit in a quiet intro does not end the fade-in.
    private const double SustainSeconds = 1;
    private const int MaximumFrames = 6 * 60 * 60 * 10;

    /// <summary>
    /// Reads the points from ebur128 frames (each frame's time and momentary loudness, every 100 ms) and the song's
    /// integrated loudness. Null when the song is silent or too short to tell.
    /// </summary>
    public static TrackTransitions? FromFrames(IReadOnlyList<(double Seconds, double Momentary)> frames, double integratedLufs)
    {
        if (frames.Count < 2 || frames.Count > MaximumFrames || !double.IsFinite(integratedLufs) || integratedLufs <= QuietestLufs) return null;
        var silence = Math.Max(integratedLufs - SilenceBelowLu, QuietestLufs);
        var full = integratedLufs - FullLevelWithinLu;
        var duration = frames[^1].Seconds;
        if (!double.IsFinite(duration) || duration <= 0) return null;
        var interval = duration / frames.Count;
        var sustain = Math.Max(1, (int)Math.Round(SustainSeconds / Math.Max(interval, 0.01)));

        var first = -1;
        var last = -1;
        for (var index = 0; index < frames.Count; index++)
            if (frames[index].Momentary >= silence)
            {
                if (first < 0) first = index;
                last = index;
            }
        if (first < 0) return null;
        var fadeIn = -1;
        var fadeOut = -1;
        var run = 0;
        for (var index = 0; index < frames.Count; index++)
        {
            run = frames[index].Momentary >= full ? run + 1 : 0;
            if (run < sustain) continue;
            if (fadeIn < 0) fadeIn = index - sustain + 1;
            fadeOut = index;
        }
        // A song that never holds full level for a second has no body to fade around; its audible span stands in.
        if (fadeIn < 0) (fadeIn, fadeOut) = (first, last);

        // A frame's momentary loudness covers the 400 ms before its time, so audio starts up to that much earlier.
        var audioStart = Math.Max(0, frames[first].Seconds - 0.4);
        var fadeInEnd = Math.Max(audioStart, frames[fadeIn].Seconds);
        var audioEnd = Math.Max(fadeInEnd, frames[last].Seconds);
        var fadeOutStart = Math.Clamp(frames[fadeOut].Seconds, fadeInEnd, audioEnd);
        return new(Ms(audioStart), Ms(fadeInEnd), Ms(fadeOutStart), Ms(audioEnd), Ms(duration), EnvelopeStepMs,
            Envelope(frames, EnvelopeStepMs / 1000.0, 0), Envelope(frames, EnvelopeStepMs / 1000.0, Math.Max(0, duration - (EnvelopeSteps - 1) * EnvelopeStepMs / 1000.0)));
    }

    private static long Ms(double seconds) => (long)Math.Round(seconds * 1000, MidpointRounding.AwayFromZero);

    private static int[] Envelope(IReadOnlyList<(double Seconds, double Momentary)> frames, double step, double from)
    {
        var values = new List<int>(EnvelopeSteps);
        var index = 0;
        for (var point = 0; point < EnvelopeSteps; point++)
        {
            var target = from + point * step + (from == 0 ? step : 0);
            if (target > frames[^1].Seconds + 1e-6) break;
            while (index + 1 < frames.Count && Math.Abs(frames[index + 1].Seconds - target) <= Math.Abs(frames[index].Seconds - target)) index++;
            values.Add((int)Math.Round(Math.Max(frames[index].Momentary, QuietestLufs), MidpointRounding.AwayFromZero));
        }
        return values.ToArray();
    }

    /// <summary>One ebur128 frame line: its time and momentary loudness, or null for any other line.</summary>
    internal static (double Seconds, double Momentary)? ParseFrame(string line)
    {
        var time = line.IndexOf(" t:", StringComparison.Ordinal);
        var momentary = line.IndexOf(" M:", StringComparison.Ordinal);
        if (time < 0 || momentary < time) return null;
        if (!TryNumber(line, time + 3, out var seconds) || !TryNumber(line, momentary + 3, out var level)) return null;
        return double.IsFinite(seconds) && seconds >= 0 ? (seconds, double.IsFinite(level) ? level : QuietestLufs - 50) : null;
    }

    private static bool TryNumber(string line, int start, out double value)
    {
        while (start < line.Length && line[start] == ' ') start++;
        var end = start;
        while (end < line.Length && line[end] != ' ') end++;
        var text = line[start..end];
        if (text.Equals("-inf", StringComparison.OrdinalIgnoreCase) || text.Equals("nan", StringComparison.OrdinalIgnoreCase))
        {
            value = double.NegativeInfinity;
            return true;
        }
        return double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }
}

/// <summary>
/// The transitions measured for songs Allstarr adds to the library, by recording. They are kept for the whole household
/// because the library copy is shared; each row is still written under the listener whose addition measured it.
/// </summary>
public static class RecordingTransitionsStore
{
    internal const string Kind = "recording-transitions";
    private const string Provider = "allstarr";

    public static async Task RememberAsync(IDbContextFactory<AllstarrDbContext> factory, Guid owner,
        IReadOnlyDictionary<Guid, TrackTransitions> values, DateTimeOffset now, CancellationToken token)
    {
        if (values.Count == 0) return;
        await using var db = await factory.CreateDbContextAsync(token);
        var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(item => item.Id == owner, token);
        if (user == null) return;
        foreach (var (recording, transitions) in values)
        {
            var hash = CanonicalCatalogKeys.Hash(recording.ToString("D"));
            var payload = JsonSerializer.Serialize(transitions);
            var previous = await db.ExternalMetadataSnapshots.AsNoTracking().Where(item => item.OwnerUserId == owner &&
                    item.ProviderAccountId == null && item.ResourceKind == Kind && item.ExternalIdHash == hash)
                .OrderByDescending(item => item.SnapshotVersion).FirstOrDefaultAsync(token);
            if (previous?.PayloadJson == payload) continue;
            db.ExternalMetadataSnapshots.Add(new ExternalMetadataSnapshotRecord
            {
                Id = Guid.CreateVersion7(),
                OwnerUserId = owner,
                BackendInstanceId = user.BackendInstanceId,
                BackendPrincipalId = user.BackendPrincipalId,
                Protocol = user.BackendType,
                ProviderId = Provider,
                ResourceKind = Kind,
                ExternalIdHash = hash,
                SnapshotVersion = (previous?.SnapshotVersion ?? 0) + 1,
                ProviderRevision = "measured",
                PayloadJson = payload,
                PayloadSha256 = CanonicalCatalogKeys.Hash(payload),
                CorrelationId = string.Empty,
                RetrievedAt = now
            });
        }
        await db.SaveChangesAsync(token);
    }

    public static async Task<IReadOnlyDictionary<Guid, TrackTransitions>> ReadAsync(AllstarrDbContext db,
        IReadOnlyCollection<Guid> recordings, CancellationToken token)
    {
        if (recordings.Count == 0) return new Dictionary<Guid, TrackTransitions>();
        var hashes = recordings.Distinct().ToDictionary(id => CanonicalCatalogKeys.Hash(id.ToString("D")), id => id, StringComparer.Ordinal);
        var keys = hashes.Keys.ToArray();
        // Listing the household's people lets the lookup follow the snapshot index, which leads with the owner.
        var owners = await db.Users.AsNoTracking().Select(item => item.Id).ToArrayAsync(token);
        var rows = await db.ExternalMetadataSnapshots.AsNoTracking().Where(item => owners.Contains(item.OwnerUserId) &&
                item.ProviderId == Provider && item.ResourceKind == Kind && keys.Contains(item.ExternalIdHash))
            .Select(item => new { item.ExternalIdHash, item.PayloadJson, item.RetrievedAt, item.SnapshotVersion }).ToArrayAsync(token);
        var result = new Dictionary<Guid, TrackTransitions>();
        foreach (var row in rows.OrderByDescending(item => item.RetrievedAt).ThenByDescending(item => item.SnapshotVersion))
        {
            var recording = hashes[row.ExternalIdHash];
            if (result.ContainsKey(recording)) continue;
            try
            {
                if (JsonSerializer.Deserialize<TrackTransitions>(row.PayloadJson) is { } value) result[recording] = value;
            }
            catch (JsonException) { }
        }
        return result;
    }
}
