using System.Text.Json;
using allstarr.Core.Intelligence;
using allstarr.Core.Playlists;
using allstarr.Core.Playlists.Targets;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Music;

/// <summary>A stretch of private listening; open while it is still on.</summary>
public sealed record TastePause(DateTimeOffset From, DateTimeOffset? To);
/// <summary>A playlist whose songs don't count, with the songs it held when it was last read.</summary>
public sealed record TasteUncountedPlaylist(string Id, string Name, IReadOnlyList<string> Items, DateTimeOffset ReadAt);

/// <summary>
/// Plays that stay in history but don't shape mixes, taste or Recap: those heard during private listening, and plays
/// of songs in a playlist the listener said not to count (sleep, children's or party music).
/// </summary>
public sealed record ListeningExclusions(IReadOnlyList<TastePause> Pauses, IReadOnlySet<string> Items)
{
    public static readonly ListeningExclusions None = new([], new HashSet<string>());
    public bool IsEmpty => Pauses.Count == 0 && Items.Count == 0;
    /// <summary>Changes whenever what is left out changes, so kept answers built without it are read again.</summary>
    public string Stamp => IsEmpty ? "" : string.Join("|", Pauses.Select(pause => $"{pause.From.UtcTicks}-{pause.To?.UtcTicks}")
        .Concat(Items.Order(StringComparer.Ordinal)));

    // Private listening covers the plays this server heard; imported history was heard elsewhere and keeps counting.
    public bool Excludes(ListeningEventRecord play) => Items.Contains(play.TrackReference) || play.SourceKind == "protocol" &&
        (play.ListenedAt ?? play.StartedAt ?? play.UpdatedAt) is var at && Pauses.Any(pause => at >= pause.From && (pause.To == null || at < pause.To));

    public IQueryable<ListeningEventRecord> Apply(IQueryable<ListeningEventRecord> plays)
    {
        foreach (var pause in Pauses)
        {
            var from = pause.From;
            var to = pause.To ?? DateTimeOffset.UtcNow.AddYears(100);
            plays = plays.Where(item => item.SourceKind != "protocol" || (item.ListenedAt ?? item.StartedAt) < from || (item.ListenedAt ?? item.StartedAt) >= to);
        }
        if (Items.Count == 0) return plays;
        var items = Items.ToArray();
        return plays.Where(item => !items.Contains(item.TrackReference));
    }
}

public sealed partial class TasteService
{
    private const int KeptPauses = 200;
    internal const int MaximumUncountedPlaylists = 50;

    /// <summary>What this listener's mixes, taste and Recap leave out. Read straight from storage so any owner can use it.</summary>
    public static async Task<ListeningExclusions> ExclusionsAsync(AllstarrDbContext db, Guid user, CancellationToken token)
    {
        var json = await db.TasteProfiles.AsNoTracking().Where(item => item.OwnerUserId == user).Select(item => item.PayloadJson).SingleOrDefaultAsync(token);
        if (json == null) return ListeningExclusions.None;
        var document = JsonSerializer.Deserialize<TasteDocument>(json) ?? new();
        return Exclusions(document);
    }

    public async Task<ListeningExclusions> ExclusionsAsync(Guid user, CancellationToken token = default)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        return await ExclusionsAsync(db, user, token);
    }

    private static ListeningExclusions Exclusions(TasteDocument document)
    {
        var pauses = document.Pauses.ToList();
        // Private listening turned on before stretches were kept began when learning last paused. A pause with no known
        // start leaves the history as it was rather than hiding all of it.
        if (document.Paused && document.LearnAfter > DateTimeOffset.MinValue &&
            (pauses.LastOrDefault()?.To != null || pauses.Count == 0)) pauses.Add(new(document.LearnAfter, null));
        return pauses.Count == 0 && document.Uncounted.Count == 0 ? ListeningExclusions.None
            : new(pauses, document.Uncounted.Values.SelectMany(playlist => playlist.Items).ToHashSet(StringComparer.Ordinal));
    }

    /// <summary>
    /// Turns a playlist's counting off or on. Its songs are read now from the media server, as the listener, and again
    /// whenever their mixes refresh, so songs added later are left out too.
    /// </summary>
    public async Task SetPlaylistCountedAsync(Guid user, string playlistId, bool counted, IBackendPlaylistTargetResolver? targets,
        CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(playlistId) || playlistId.Length > 200 || playlistId.Any(char.IsControl))
            throw new ArgumentException("Invalid playlist.");
        playlistId = playlistId.Trim();
        if (counted)
        {
            await ChangeAsync(user, document => document.Uncounted.Remove(playlistId), token);
            return;
        }
        var read = await ReadPlaylistAsync(user, playlistId, targets, token) ?? throw new KeyNotFoundException();
        await ChangeAsync(user, document =>
        {
            if (!document.Uncounted.ContainsKey(playlistId) && document.Uncounted.Count >= MaximumUncountedPlaylists)
                throw new ArgumentException("Too many playlists are left out.");
            document.Uncounted[playlistId] = read;
        }, token);
    }

    /// <summary>Reads the songs of the playlists that don't count again, keeping the last list when one can't be read.</summary>
    internal async Task RefreshUncountedAsync(Guid user, IBackendPlaylistTargetResolver? targets, CancellationToken token)
    {
        var current = (await LoadAsync(user, token)).Uncounted.Values.Where(item => item.ReadAt <= clock.UtcNow.AddHours(-6)).ToArray();
        if (current.Length == 0 || targets == null) return;
        var fresh = new Dictionary<string, TasteUncountedPlaylist>();
        foreach (var playlist in current)
            if (await ReadPlaylistAsync(user, playlist.Id, targets, token) is { } read) fresh[playlist.Id] = read;
        if (fresh.Count == 0) return;
        await ChangeAsync(user, document =>
        {
            foreach (var (id, read) in fresh)
                if (document.Uncounted.ContainsKey(id) && !document.Uncounted[id].Items.SequenceEqual(read.Items)) document.Uncounted[id] = read;
                else if (document.Uncounted.TryGetValue(id, out var same)) document.Uncounted[id] = same with { ReadAt = read.ReadAt };
        }, token);
    }

    private async Task<TasteUncountedPlaylist?> ReadPlaylistAsync(Guid user, string playlistId, IBackendPlaylistTargetResolver? targets, CancellationToken token)
    {
        if (targets == null) return null;
        await using var db = await factory.CreateDbContextAsync(token);
        var listener = await db.Users.AsNoTracking().SingleOrDefaultAsync(item => item.Id == user && item.Enabled && !item.IsSynthetic, token)
            ?? throw new UnauthorizedAccessException();
        var read = await targets.Resolve(listener.BackendType).ReadAsync(new BackendPlaylistTargetContext(listener.BackendInstanceId, listener.BackendPrincipalId), playlistId, token);
        if (read is not { IsSuccess: true, Value: not null }) return null;
        return new(playlistId, read.Value.Name, read.Value.Members.Select(member => member.BackendItemId).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Take(5000).ToArray(), clock.UtcNow);
    }

    /// <summary>
    /// The listener's own word on whether a song is seasonal: true keeps it out of mixes outside the season, false keeps it
    /// in all year even when its title or style reads as seasonal, null forgets the mark.
    /// </summary>
    public Task MarkSeasonalAsync(Guid user, string songKey, bool? seasonal, CancellationToken token = default)
    {
        if (string.IsNullOrWhiteSpace(songKey) || songKey.Length > 300 || songKey.Any(char.IsControl)) throw new ArgumentException("Invalid song.");
        songKey = songKey.Trim();
        return ChangeAsync(user, document =>
        {
            if (seasonal == null) document.Seasonal.Remove(songKey);
            else if (document.Seasonal.Count >= 2000 && !document.Seasonal.ContainsKey(songKey)) throw new ArgumentException("Too many seasonal marks.");
            else document.Seasonal[songKey] = seasonal.Value;
        }, token);
    }

    internal async Task<IReadOnlyDictionary<string, bool>> SeasonalMarksAsync(Guid user, CancellationToken token) =>
        (await LoadAsync(user, token)).Seasonal;

    private void Pause(TasteDocument document, bool paused)
    {
        if (paused) document.Pauses.Add(new(clock.UtcNow, null));
        else if (document.Pauses.Count > 0 && document.Pauses[^1].To == null) document.Pauses[^1] = document.Pauses[^1] with { To = clock.UtcNow };
        if (document.Pauses.Count > KeptPauses) document.Pauses.RemoveRange(0, document.Pauses.Count - KeptPauses);
    }
}
