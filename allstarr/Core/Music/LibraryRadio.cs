using allstarr.Core.Protocols;
using allstarr.Core.Settings;

namespace allstarr.Core.Music;

/// <summary>
/// A radio that starts from a song in the library: the media server's own mix with new songs from the services in between.
/// The new songs are the radio of the service song that stands for the library song.
/// </summary>
public sealed class LibraryRadio(AutoplaySeedRoutes routes, MusicMixService mixes, IEffectiveProviderPolicyResolver policies,
    TimeProvider clock, ILogger<LibraryRadio> logger)
{
    // Ends early enough for a Jellyfin mix, which has 2.7 seconds in all, to be written out and kept.
    private static readonly TimeSpan Budget = TimeSpan.FromSeconds(2.2);
    // A radio hands over the songs it has when its budget ends, which takes a moment.
    private static readonly TimeSpan HandOver = TimeSpan.FromMilliseconds(200);

    /// <summary>
    /// New songs for up to half of a mix of <paramref name="size"/>. Null when there is nothing to ask for: the id isn't a
    /// library song, or the listener has no service. Slow or failing services give an incomplete radio, never an error.
    /// </summary>
    public async Task<MusicRadio<TPayload>?> NewSongsAsync<TPayload>(ProtocolExecutionContext context, string songId, int size,
        INativeMusicSearch<TPayload> native, CancellationToken cancellationToken)
    {
        if (size < 2 || context.Actor?.EffectiveUserId is not { } user) return null;
        using var timeout = new CancellationTokenSource(Budget + HandOver, clock);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken, cancellationToken, timeout.Token);
        var token = stop.Token;
        var bounded = context.Within(clock.GetUtcNow() + Budget, token);
        try
        {
            // SQLite reads block their thread, so they run on another one: the time limit has to hold for them too.
            return await Task.Run(FindAsync, token).WaitAsync(token);
        }
        catch (Exception error)
        {
            if (!cancellationToken.IsCancellationRequested)
                logger.LogInformation("Radio from a library song has no new music this time ({ErrorType})", error.GetType().Name);
            return new([], false);
        }

        async Task<MusicRadio<TPayload>?> FindAsync()
        {
            if (await routes.SeedAsync(bounded, songId, token) is not { } seed) return null;
            var allowed = bounded with { Policy = bounded.Policy ?? await policies.ResolveForUserAsync(user, token) };
            if (!routes.HasAutomaticService(allowed)) return null;
            var found = await routes.FindAsync(allowed, [seed], search: true, token);
            // Without a copy at a service, the suggestions for its artist and title still make a radio.
            var copy = found.GetValueOrDefault(seed.Source);
            var id = copy?.Id ?? seed.Source;
            return await mixes.RadioAsync(allowed, copy?.Provider ?? "", "song", copy?.ExternalId ?? "", id, size / 2, native, token,
                continuation: true, known: seed.AsSong(id));
        }
    }

    /// <summary>
    /// The media server's songs in their order, the first one first, with a new song after each until the new ones run out.
    /// A recording comes once, as the library's copy when there is one.
    /// </summary>
    public static IReadOnlyList<MusicSearchEntry<TPayload>> Blend<TPayload>(IReadOnlyList<NativeMusicItem<TPayload>> own,
        IReadOnlyList<MusicSearchEntry<TPayload>> added, int size)
    {
        var library = new List<(string Id, MusicSearchEntry<TPayload> Row, Models.Domain.Song Song)>();
        foreach (var item in own)
        {
            var song = AsSong(item);
            if (!library.Exists(other => other.Id == item.Id || MusicMixService.SameRadioSong(other.Song, song)))
                library.Add((item.Id, new() { Native = item }, song));
        }
        var fresh = added.Where(row => !library.Exists(other => other.Id == row.Native?.Id ||
            MusicMixService.SameRadioSong(other.Song, row.Song ?? row.Origin ?? AsSong(row.Native!)))).ToArray();

        var kept = library.Take(Math.Max(0, size - fresh.Length)).Select(item => item.Row).ToArray();
        var result = new List<MusicSearchEntry<TPayload>>(kept.Length + fresh.Length);
        for (var index = 0; index < Math.Max(kept.Length, fresh.Length); index++)
        {
            if (index < kept.Length) result.Add(kept[index]);
            if (index < fresh.Length) result.Add(fresh[index]);
        }
        return result;
    }

    private static Models.Domain.Song AsSong<TPayload>(NativeMusicItem<TPayload> item) => new()
    {
        Id = item.Id,
        Title = item.Name,
        Artist = item.ArtistText ?? "",
        Album = item.AlbumText ?? "",
        Duration = item.DurationSeconds is { } seconds ? (int)Math.Round(seconds) : null,
        IsLocal = true
    };
}
