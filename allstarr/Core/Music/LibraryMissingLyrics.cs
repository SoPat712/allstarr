using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using allstarr.Providers.Contracts;
using allstarr.Core.Matching;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using allstarr.Models.Lyrics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace allstarr.Core.Music;

/// <param name="State">
/// <c>found</c>; <c>none</c> when nothing has lyrics for the song; <c>instrumental</c> when it has no words;
/// <c>pending</c> while sources are still being asked; <c>has-lyrics</c> when the song got some since the last library scan.
/// </param>
/// <param name="Timing"><c>word</c>, <c>line</c> or <c>plain</c>.</param>
/// <param name="Lyrics">The text exactly as it would be written; left out of the list of songs.</param>
/// <param name="SaveProblem">
/// Why what was found can't be saved: <c>unreachable</c> when Allstarr doesn't find the song's file, <c>read-only</c>
/// when it may not write in its folder.
/// </param>
public sealed record LyricsSuggestion(string State, string? SourceId = null, string? Source = null, string? Timing = null,
    string? Lyrics = null, string? Revision = null, string? SaveProblem = null)
{
    public bool CanSave => State == "found" && SaveProblem == null;
}

public sealed record SongWithoutLyrics(Guid Id, string Title, string Artist, string? Album, long? DurationMs, LyricsSuggestion? Suggestion);

/// <param name="Supported">False for a media server that doesn't say which songs have lyrics.</param>
/// <param name="NotRead">Songs no library scan has looked at for lyrics yet.</param>
public sealed record SongsWithoutLyrics(bool Supported, IReadOnlyList<SongWithoutLyrics> Songs, int Total, int NotRead);

public sealed record LyricsApproval(Guid? JobId, string? Refused = null);

/// <summary>
/// The library songs the media server holds no lyrics for, as the last library scan read them, and lyrics suggested for
/// one of them when an administrator asks. Nothing is written until a suggestion is approved; the text approved is the
/// text that was shown, and <see cref="ChosenLyricsFiles"/> writes it.
/// </summary>
public sealed class LibraryMissingLyrics(IDbContextFactory<AllstarrDbContext> factory, IBackendLibraryAccessResolver libraryAccess,
    IProtocolLyricsResolver lyrics, LibraryFileLyrics files, ChosenLyricsFiles chosen, JellyfinItemLyrics jellyfin,
    LyricsLookupOptions? options = null, IProviderRegistry? registry = null, TimeProvider? time = null) : IDisposable
{
    public const string FileSourceId = "file";
    internal const int MaximumPage = 100;
    // Sources that answer slowly are waited for this long; asking again later goes on from there.
    internal static readonly TimeSpan LongestLookup = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan KeptFor = TimeSpan.FromHours(1);
    // What the list says about a song nothing was found for. Asking again always asks the sources.
    private static readonly TimeSpan NothingKeptFor = TimeSpan.FromMinutes(10);
    private static readonly string[] InstrumentalTitles = ["%(Instrumental%", "%[Instrumental%", "%- Instrumental%"];
    private readonly LyricsLookupOptions options = options ?? new();
    private readonly TimeProvider time = time ?? TimeProvider.System;
    private readonly MemoryCache suggestions = new(new MemoryCacheOptions { SizeLimit = 2000 });
    // The lookups listeners are waiting for share the same few places.
    private readonly SemaphoreSlim lookups = new(2);

    public void Dispose()
    {
        suggestions.Dispose();
        lookups.Dispose();
    }

    public async Task<SongsWithoutLyrics> ListAsync(ProtocolExecutionContext execution, string? search, int offset, int limit)
    {
        var token = execution.CancellationToken;
        var access = await AccessAsync(execution);
        if (execution.Protocol != ProtocolKind.Jellyfin) return new(false, [], 0, 0);
        await using var db = await factory.CreateDbContextAsync(token);
        var all = LibraryTrackAccess.Query(db, execution, access);
        var notRead = await all.CountAsync(track => track.HasLyrics == null, token);
        var missing = all.Where(track => track.HasLyrics == false);
        // Instrumentals have no words to find. A search still shows them, for a song a source is wrong about.
        if (string.IsNullOrWhiteSpace(search))
        {
            missing = missing.Where(track => !track.IsInstrumental);
            foreach (var title in InstrumentalTitles) missing = missing.Where(track => !EF.Functions.Like(track.Title, title));
        }
        else
        {
            var pattern = "%" + search.Trim().Replace("\\", "\\\\", StringComparison.Ordinal).Replace("%", "\\%", StringComparison.Ordinal)
                .Replace("_", "\\_", StringComparison.Ordinal) + "%";
            missing = missing.Where(track => EF.Functions.Like(track.Title, pattern, "\\") || EF.Functions.Like(track.Artist, pattern, "\\") ||
                track.Album != null && EF.Functions.Like(track.Album, pattern, "\\"));
        }
        var total = await missing.CountAsync(token);
        // An album's songs stay together, in the order its files have.
        var page = await missing.OrderBy(track => EF.Functions.Collate(track.AlbumArtist ?? track.Artist, "NOCASE"))
            .ThenBy(track => EF.Functions.Collate(track.Album ?? "", "NOCASE")).ThenBy(track => track.FilePath).ThenBy(track => track.Id)
            .Skip(Math.Max(0, offset)).Take(Math.Clamp(limit, 1, MaximumPage))
            .Select(track => new { track.Id, track.Title, track.Artist, track.Album, track.DurationMilliseconds, track.FilePath }).ToArrayAsync(token);
        var songs = new List<SongWithoutLyrics>(page.Length);
        foreach (var track in page)
        {
            var kept = Kept(execution, track.Id);
            // A folder Allstarr was given since counts when the list is read again.
            if (kept is { State: "found" }) kept = Checked(kept, await files.LocalPathAsync(track.FilePath, token)) with { Lyrics = null };
            songs.Add(new(track.Id, track.Title, track.Artist, track.Album, track.DurationMilliseconds, kept));
        }
        return new(true, songs, total, notRead);
    }

    /// <summary>Lyrics for one library song that has none; null when the song isn't in the administrator's libraries.</summary>
    public async Task<LyricsSuggestion?> SuggestAsync(ProtocolExecutionContext execution, Guid songId)
    {
        var token = execution.CancellationToken;
        if (await SongAsync(execution, songId) is not { } track) return null;
        var local = await files.LocalPathAsync(track.FilePath, token);
        // One question to the media server about one song: its lyrics may be newer than the last scan. A lyrics file
        // beside the song is the song's own too; the media server reads it at its next scan.
        if (track.HasLyrics == true || await jellyfin.HasAsync(track.BackendItemId, token) || local != null && LibraryFileLyrics.HasFileBeside(local))
        {
            if (track.HasLyrics != true) await MarkAsync(track, token);
            suggestions.Remove(Key(execution, songId));
            return new("has-lyrics");
        }
        // A file can hold lyrics its media server never took in; those need no service, and they come before any that
        // were suggested while it held none.
        if (local != null && await Task.Run(() => LibraryFileLyrics.Own(local), token) is { } own)
            return Keep(execution, songId, Checked(Found(FileSourceId, "The song's own file", own), local));
        var kept = Kept(execution, songId);
        // Asked for again soon, the same lyrics answer; only the folder may have changed since.
        if (kept is { State: "found" } && kept.SourceId != FileSourceId) return Keep(execution, songId, Checked(kept, local));

        // Nothing found may only mean a source was busy, so asking again asks them all, whatever was remembered.
        var (found, pending) = await LookUpAsync(execution, track, again: kept is { State: "none" or "instrumental" });
        if (pending) return new("pending");
        var lines = found == null ? [] : RichLyricsMapper.Map(found)?.Lines ?? [];
        var instrumental = found != null && IsInstrumental(found, lines);
        if (found != null && track.IsInstrumental != instrumental) await MarkInstrumentalAsync(track, instrumental, token);
        if (instrumental) return Keep(execution, songId, new("instrumental"));
        var text = found == null || lines.Count == 0 ? null : LyricsTiming.SidecarContent(found, track.DurationMilliseconds);
        if (string.IsNullOrWhiteSpace(text)) return Keep(execution, songId, new("none"));
        var sourceId = found!.Source ?? "unknown";
        return Keep(execution, songId, Checked(Found(sourceId, RichLyricsMapper.SourceName(sourceId, registry), text), local));
    }

    /// <summary>Queues exactly the lyrics that were suggested; null when the song isn't in the administrator's libraries.</summary>
    public async Task<LyricsApproval?> ApproveAsync(ProtocolExecutionContext execution, Guid songId, string? revision)
    {
        if (await SongAsync(execution, songId) is not { } track) return null;
        if (Kept(execution, songId) is not { State: "found", Lyrics: { } text, SourceId: { } source } kept || kept.Revision != revision)
            return new(null, "changed");
        if (track.HasLyrics == true) return new(null, "has-lyrics");
        if (Checked(kept, await files.LocalPathAsync(track.FilePath, execution.CancellationToken)).SaveProblem is { } problem) return new(null, problem);
        return await chosen.ApproveAsync(execution, track, source, text) is { } job ? new(job) : new(null, "not-accepted");
    }

    // The same automatic choice every listener's app gets. An answer that took the whole reading time means sources are
    // still being asked in the background, and asking again joins them.
    private async Task<(LyricsInfo? Found, bool Pending)> LookUpAsync(ProtocolExecutionContext execution, LibraryTrackRecord track, bool again)
    {
        var song = MusicLyrics.ForLookup(Song(track));
        await lookups.WaitAsync(execution.CancellationToken);
        try
        {
            var started = time.GetTimestamp();
            while (true)
            {
                var asked = time.GetTimestamp();
                var found = await lyrics.FindAsync(execution with { RequestedItemId = track.BackendItemId, IsReadOnly = true, RefreshLyrics = again },
                    song, track.BackendItemId, new ProtocolLyricsSources());
                if (found != null) return (found, false);
                if (time.GetElapsedTime(asked) < options.ResponseBudget * 0.9) return (null, false);
                if (time.GetElapsedTime(started) >= LongestLookup) return (null, true);
            }
        }
        finally { lookups.Release(); }
    }

    private static Song Song(LibraryTrackRecord track)
    {
        // The album's artist when the song credits them, so a guest doesn't hide the song from a search; a compilation's
        // "Various Artists" credits no song.
        var artist = !string.IsNullOrWhiteSpace(track.AlbumArtist) && track.Artist.Contains(track.AlbumArtist, StringComparison.OrdinalIgnoreCase)
            ? track.AlbumArtist : track.Artist;
        var ids = JsonSerializer.Deserialize<Dictionary<string, string>>(track.ProviderIdsJson) ?? [];
        return new()
        {
            Id = track.BackendItemId,
            IsLocal = true,
            CanonicalRecordingId = track.CanonicalRecordingId,
            Title = track.Title,
            Artist = artist,
            Artists = string.IsNullOrWhiteSpace(artist) ? [] : [artist],
            Album = track.Album ?? "",
            Isrc = track.Isrc ?? track.FileIsrc,
            Duration = track.DurationMilliseconds is > 0 and { } length ? (int)(length / 1000) : null,
            SpotifyId = ids.GetValueOrDefault("spotify")
        };
    }

    // Sources send a lone note sign or "Instrumental" for a song without words, which is nothing to put in a file.
    private static bool IsInstrumental(LyricsInfo found, IReadOnlyList<RichLyricsLine> lines)
    {
        if (lines.Count > 0) return lines.All(line => LyricsCleanup.IsInstrumental(line.Text));
        var sent = found.SyncedLyrics + found.PlainLyrics;
        return found.Instrumental || sent.Length > 0 && !sent.Any(char.IsLetter);
    }

    private static LyricsSuggestion Found(string sourceId, string source, string text) => new("found", sourceId, source,
        LyricsTiming.HasWordTimes(text) ? "word" : LyricsTiming.HasLineTimes(text) ? "line" : "plain", text,
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sourceId + "\n" + text))));

    // Lyrics the file holds already only go to the media server, so a folder that can't be written to is no problem.
    private LyricsSuggestion Checked(LyricsSuggestion found, string? local) => files.WriteProblem(local) is var problem &&
        found.SourceId == FileSourceId && problem == LibraryFileLyrics.ReadOnly ? found with { SaveProblem = null } : found with { SaveProblem = problem };

    private static (Guid, Guid) Key(ProtocolExecutionContext execution, Guid songId) => (execution.Principal!.UserId, songId);
    private LyricsSuggestion? Kept(ProtocolExecutionContext execution, Guid songId) => suggestions.Get<LyricsSuggestion>(Key(execution, songId));
    private LyricsSuggestion Keep(ProtocolExecutionContext execution, Guid songId, LyricsSuggestion suggestion) =>
        suggestions.Set(Key(execution, songId), suggestion, new MemoryCacheEntryOptions
        {
            Size = 1,
            AbsoluteExpirationRelativeToNow = suggestion.State == "none" ? NothingKeptFor : KeptFor
        });

    private async Task<LibraryTrackRecord?> SongAsync(ProtocolExecutionContext execution, Guid songId)
    {
        var access = await AccessAsync(execution);
        if (execution.Protocol != ProtocolKind.Jellyfin) return null;
        await using var db = await factory.CreateDbContextAsync(execution.CancellationToken);
        return await LibraryTrackAccess.Query(db, execution, access).SingleOrDefaultAsync(track => track.Id == songId, execution.CancellationToken);
    }

    private async Task MarkAsync(LibraryTrackRecord track, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        await db.LibraryTracks.Where(item => item.Id == track.Id).ExecuteUpdateAsync(update => update.SetProperty(item => item.HasLyrics, true), token);
    }

    private async Task MarkInstrumentalAsync(LibraryTrackRecord track, bool instrumental, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        await db.LibraryTracks.Where(item => item.Id == track.Id)
            .ExecuteUpdateAsync(update => update.SetProperty(item => item.IsInstrumental, instrumental), token);
    }

    private async Task<BackendLibraryAccess> AccessAsync(ProtocolExecutionContext execution)
    {
        if (execution.Principal is not { IsAdministrator: true }) throw new UnauthorizedAccessException("Administrator access required.");
        var access = await libraryAccess.ResolveAsync(execution, execution.CancellationToken);
        return access.Succeeded ? access : throw new BackendLibraryAccessException(access);
    }
}
