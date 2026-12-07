namespace allstarr.Core.Music;

/// <summary>A keyless public source refused or could not answer; <see cref="State"/> is the dashboard state.</summary>
public sealed class PublicSourceException(string state, string message) : Exception(message)
{
    public string State { get; } = state;
}

public sealed record SimilarSourceState(string Id, string Name, string State, DateTimeOffset? CheckedAt, string? Detail);

/// <summary>
/// The last answer each similar-song and tag-chart source gave, so the dashboard can say which one is working,
/// which one refuses and which one is resting. Kept in memory: a restart starts every source fresh.
/// </summary>
public sealed class SimilarSourceStatus(TimeProvider? time = null)
{
    public const string LastFm = "lastfm", ListenBrainz = "listenbrainz", Deezer = "deezer";
    private static readonly (string Id, string Name)[] Sources = [(LastFm, "Last.fm"), (ListenBrainz, "ListenBrainz"), (Deezer, "Deezer")];
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly Dictionary<string, SimilarSourceState> _states = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    /// <summary>States: ok, empty, refused, token-required, rate-limited, unavailable, timeout, disabled, not-set-up.</summary>
    public void Record(string source, string state, string? detail = null)
    {
        var name = Sources.FirstOrDefault(item => item.Id == source).Name ?? source;
        lock (_gate) _states[source] = new(source, name, state, _time.GetUtcNow(), detail);
    }

    public IReadOnlyList<SimilarSourceState> Snapshot()
    {
        lock (_gate)
            return Sources.Select(source => _states.GetValueOrDefault(source.Id) ?? new(source.Id, source.Name, "not-used-yet", null, null)).ToArray();
    }
}
