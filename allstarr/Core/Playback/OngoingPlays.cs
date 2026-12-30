using allstarr.Core.ListeningHistory;

namespace allstarr.Core.Playback;

/// <summary>
/// Which play a report belongs to when it names no play session, as Feishin's never do. The time less the position
/// alone used to decide it, so a pause, a skip ahead or a wrong position made two listens of one play, and two scrobbles.
/// Reports of one song on one device are one play until it starts over, or stops and isn't heard of again.
/// </summary>
internal sealed class OngoingPlays
{
    private const int Kept = 1024;
    private static readonly TimeSpan SameStart = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan StartsAtTheStart = TimeSpan.FromSeconds(3);
    // A stop may be reported twice, and a progress report sent just before it may arrive just after.
    private static readonly TimeSpan LateStop = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan LateProgress = TimeSpan.FromSeconds(5);
    // A song left paused goes on as the same play the same day.
    private static readonly TimeSpan Forgotten = TimeSpan.FromHours(12);
    private readonly Dictionary<string, Play> plays = new(StringComparer.Ordinal);

    private sealed record Play(string Key, DateTimeOffset StartedAt, DateTimeOffset At, long Position, bool Stopped);

    /// <summary>The key this report is recorded under; <paramref name="ownKey"/> when it names its session or begins a play.</summary>
    public string KeyFor(IntelligenceScope scope, string? deviceId, PlaybackSignalRequest request, string ownKey)
    {
        if (string.IsNullOrWhiteSpace(deviceId) || request.Dated || request.Transition == PlaybackTransition.Submission) return ownKey;
        var place = $"{scope.OwnerUserId:N}|{scope.Protocol}|{scope.BackendInstanceId}|{deviceId}|{request.ItemId}";
        var position = Math.Max(0, request.PositionTicks ?? 0);
        var stops = request.Transition is PlaybackTransition.Stop or PlaybackTransition.InferredStop;
        lock (plays)
        {
            if (!plays.TryGetValue(place, out var play) ||
                (string.IsNullOrWhiteSpace(request.PlaySessionId) ? !Continues(play, request, position, stops) : play.Key != ownKey))
                play = new(ownKey, StartOf(request.ObservedAt, position), request.ObservedAt, stops ? 0 : position, false);
            plays[place] = play with
            {
                At = request.ObservedAt > play.At ? request.ObservedAt : play.At,
                Position = stops ? play.Position : position,
                Stopped = stops
            };
            if (plays.Count > Kept) plays.Remove(plays.MinBy(item => item.Value.At).Key);
            return play.Key;
        }
    }

    private static bool Continues(Play play, PlaybackSignalRequest request, long position, bool stops)
    {
        var since = request.ObservedAt - play.At;
        if (since > Forgotten) return false;
        // A stop worked out for an app that moved on is about the play it was last heard in.
        if (stops) return !play.Stopped || since <= LateStop || request.Transition == PlaybackTransition.InferredStop;
        if (request.Transition == PlaybackTransition.Progress)
            return play.Stopped
                // Feishin says a song stopped once it counts as heard, three quarters in, and then that it is still playing.
                ? since <= LateProgress && position >= play.Position || position >= SameStart.Ticks
                // Back at the beginning from further in, the song plays again: a repeat, or started over by hand.
                : position >= SameStart.Ticks || play.Position - position <= SameStart.Ticks;
        // An app that reloads a song on the way reports its start again, from where it is.
        return !play.Stopped && ((StartOf(request.ObservedAt, position) - play.StartedAt).Duration() <= SameStart ||
            position > StartsAtTheStart.Ticks && position >= play.Position);
    }

    private static DateTimeOffset StartOf(DateTimeOffset observedAt, long position) =>
        position < observedAt.UtcTicks ? observedAt - TimeSpan.FromTicks(position) : observedAt;
}
