using allstarr.Core.Playback;
using allstarr.Services.Subsonic;
using System.Globalization;
using System.Text.Json.Nodes;

namespace allstarr.Core.Protocols.Subsonic;

public sealed record SubsonicScrobbleSignal(
    string ItemId,
    PlaybackTransition Transition,
    DateTimeOffset ObservedAt,
    string EventKey,
    int Index,
    bool HasSuppliedTime = false);

public sealed class SubsonicScrobbleProtocolAdapter
{
    private const int MaximumPlays = 1_000;

    public IReadOnlyList<SubsonicScrobbleSignal> Parse(
        SubsonicRequestParameters parameters,
        DateTimeOffset receivedAt)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        var ids = parameters.GetAllValues("id");
        var times = parameters.GetAllValues("time");
        var submissions = parameters.GetAllValues("submission");
        var signals = new List<SubsonicScrobbleSignal>();
        for (var index = 0; index < Math.Min(ids.Count, MaximumPlays); index++)
        {
            var itemId = ids[index];
            if (string.IsNullOrWhiteSpace(itemId)) continue;

            var suppliedTime = ParseTime(times, index);
            var observedAt = suppliedTime ?? receivedAt;
            var eventKey = suppliedTime?.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture)
                ?? (receivedAt.ToUnixTimeSeconds() / 30).ToString(CultureInfo.InvariantCulture);
            signals.Add(new SubsonicScrobbleSignal(
                itemId,
                ParseSubmission(submissions, index)
                    ? PlaybackTransition.Submission
                    : PlaybackTransition.Start,
                observedAt,
                eventKey,
                index,
                suppliedTime.HasValue));
        }

        return signals;
    }

    // Subsonic scrobbles carry no play session, so each submitted item gets its own stable key.
    public PlaybackSignalRequest ToSignalRequest(ProtocolExecutionContext context, SubsonicScrobbleSignal signal) =>
        new(
            context,
            signal.Transition,
            signal.ItemId,
            context.Client.DeviceId ?? context.Client.ClientId,
            $"subsonic:{signal.EventKey}:{signal.Index}",
            null,
            signal.ObservedAt);

    /// <summary>The names and length in a getSong answer's song; null when it isn't the song asked for or has no title.</summary>
    public PlaybackTrackMetadata? ParseSong(string json, string itemId)
    {
        if (JsonNode.Parse(json) is not JsonObject row) return null;
        string? Known(string key) => CleanOnlyProtocolContent.Text(row, key) is { Length: > 0 } text ? text : null;
        var song = CleanOnlyProtocolContent.Song(row, ProtocolKind.Subsonic);
        if (song.Id != itemId || string.IsNullOrWhiteSpace(song.Title)) return null;
        return new(song.Title, song.Artist, Known("album"), null, song.Duration, Known("displayAlbumArtist"),
            Known("musicBrainzId"), row["track"] is JsonValue track && track.TryGetValue<int>(out var number) ? number : null);
    }

    private static DateTimeOffset? ParseTime(IReadOnlyList<string> values, int index)
    {
        if (index >= values.Count || !long.TryParse(values[index], out var milliseconds)) return null;
        try
        {
            return DateTimeOffset.FromUnixTimeMilliseconds(milliseconds);
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }

    private static bool ParseSubmission(IReadOnlyList<string> values, int index)
    {
        if (values.Count == 0) return true;
        var value = values.Count == 1 ? values[0] : index < values.Count ? values[index] : values[^1];
        return !bool.TryParse(value, out var submission) || submission;
    }
}
