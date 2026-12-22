using System.Collections;

namespace allstarr.Core.Music;

/// <summary>
/// A radio's songs and whether the radio is all it could be. One that ran out of time or whose service failed is not
/// complete: the songs it found are a good answer now, but nothing may keep them as the radio for later.
/// </summary>
public sealed class MusicRadio<TPayload>(IReadOnlyList<MusicSearchEntry<TPayload>> songs, bool complete) : IReadOnlyList<MusicSearchEntry<TPayload>>
{
    public bool Complete => complete;

    public int Count => songs.Count;

    public MusicSearchEntry<TPayload> this[int index] => songs[index];

    public IEnumerator<MusicSearchEntry<TPayload>> GetEnumerator() => songs.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
