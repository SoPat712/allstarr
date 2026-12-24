using allstarr.Core.Music;
using allstarr.Core.Operations;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Matching;

/// <summary>
/// Fills in the recording codes (ISRC) of library songs from their own files. Jellyfin reads the tag but passes it on in
/// none of its answers, so without this nothing proves that a library song and a service's song are one recording. Only
/// files in a music folder Allstarr has are read, each once and again when it changed, and they are never written to.
/// </summary>
public sealed class LibraryFileCodes(IDbContextFactory<AllstarrDbContext> factory, LibraryFileLyrics folders,
    ITrackIdentityService identities, IPlatformClock clock, ILogger<LibraryFileCodes>? logger = null)
{
    private const int BatchSize = 100;
    // A changed file can keep the date the media server lists, so each one is looked at again now and then.
    internal static readonly TimeSpan LookAgainAfter = TimeSpan.FromDays(1);
    private readonly SemaphoreSlim _gate = new(1, 1);

    // The rest of a large library waits for the next scan, so one listener's scan doesn't hold up the others.
    internal TimeSpan PassLimit { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>Reads what is new or changed in the libraries this listener can open; the number of songs whose code changed.</summary>
    public async Task<int> RunAsync(ProtocolExecutionContext context, IReadOnlyCollection<string> libraries, CancellationToken token)
    {
        // Listeners share a library and their scans end close together; one pass at a time is enough.
        if (!await _gate.WaitAsync(0, token)) return 0;
        try
        {
            var ends = clock.UtcNow + PassLimit;
            var protocol = context.Protocol.ToString().ToLowerInvariant();
            var instance = context.BackendInstanceId;
            int read = 0, changed = 0;
            foreach (var batch in (await WaitingAsync(protocol, instance, libraries, token)).Chunk(BatchSize))
            {
                if (clock.UtcNow >= ends) break;
                var (some, songs) = await ReadAsync(protocol, instance, batch, token);
                read += some;
                changed += songs.Count;
                if (songs.Count > 0) await LinkAsync(context, songs, token);
            }
            if (read > 0)
                logger?.LogInformation("Read the tags of {Files} library files; {Songs} library songs have a new recording code", read, changed);
            return changed;
        }
        finally { _gate.Release(); }
    }

    /// <summary>The code in the last reading of this item's file, for a scan that saves the song again.</summary>
    internal static Task<string?> KnownAsync(AllstarrDbContext db, string protocol, string instance, string itemId, CancellationToken token) =>
        db.LibraryFileCodes.AsNoTracking().Where(item => item.Protocol == protocol && item.BackendInstanceId == instance && item.BackendItemId == itemId)
            .Select(item => item.Isrc).SingleOrDefaultAsync(token);

    private async Task<(string ItemId, string FilePath)[]> WaitingAsync(string protocol, string instance, IReadOnlyCollection<string> libraries,
        CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var stale = clock.UtcNow - LookAgainAfter;
        var songs = await db.LibraryTracks.AsNoTracking().Where(track => track.Protocol == protocol && track.BackendInstanceId == instance &&
                libraries.Contains(track.BackendLibraryId) && track.FilePath != "" && track.IndexedAt != LibraryTrackRecord.Gone &&
                !db.LibraryFileCodes.Any(code => code.Protocol == protocol && code.BackendInstanceId == instance &&
                    code.BackendItemId == track.BackendItemId && code.ReadAt > stale))
            .OrderByDescending(track => track.AddedAt).Select(track => new { track.BackendItemId, track.FilePath }).ToArrayAsync(token);
        return songs.DistinctBy(track => track.BackendItemId, StringComparer.Ordinal).Select(track => (track.BackendItemId, track.FilePath)).ToArray();
    }

    private async Task<(int Read, IReadOnlyList<Guid> Changed)> ReadAsync(string protocol, string instance,
        (string ItemId, string FilePath)[] batch, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var ids = batch.Select(item => item.ItemId).ToArray();
        var known = await db.LibraryFileCodes.Where(item => item.Protocol == protocol && item.BackendInstanceId == instance &&
                ids.Contains(item.BackendItemId)).ToDictionaryAsync(item => item.BackendItemId, StringComparer.Ordinal, token);
        var tracks = (await db.LibraryTracks.Where(item => item.Protocol == protocol && item.BackendInstanceId == instance &&
                ids.Contains(item.BackendItemId)).ToArrayAsync(token)).ToLookup(item => item.BackendItemId, StringComparer.Ordinal);
        var now = clock.UtcNow;
        var read = 0;
        var changed = new List<Guid>();
        foreach (var (itemId, filePath) in batch)
        {
            token.ThrowIfCancellationRequested();
            if (await folders.LocalPathAsync(filePath, token) is not { } path || Version(path) is not { } version) continue;
            if (!known.TryGetValue(itemId, out var code))
                db.LibraryFileCodes.Add(known[itemId] = code = new()
                {
                    Id = Guid.CreateVersion7(),
                    Protocol = protocol,
                    BackendInstanceId = instance,
                    BackendItemId = itemId
                });
            code.ReadAt = now;
            if (code.FileVersion == version) continue;
            code.Isrc = await Task.Run(() => Read(path), token);
            code.FileVersion = version;
            read++;
            foreach (var track in tracks[itemId])
            {
                if (track.FileIsrc == code.Isrc) continue;
                track.FileIsrc = code.Isrc;
                track.UpdatedAt = now;
                changed.Add(track.Id);
            }
        }
        await db.SaveChangesAsync(token);
        return (read, changed);
    }

    // Only the code is new, since a song's title was compared when it was indexed, so only recordings with that code count.
    private async Task LinkAsync(ProtocolExecutionContext context, IReadOnlyList<Guid> songs, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var ids = songs.ToArray();
        var codes = await db.LibraryTracks.AsNoTracking().Where(item => EF.Parameter(ids).Contains(item.Id) && item.FileIsrc != null)
            .Select(item => item.FileIsrc!).Distinct().ToArrayAsync(token);
        var recordings = await db.RecordingIdentifiers.AsNoTracking()
            .Where(item => item.Kind == RecordingIdentifierKinds.Isrc && EF.Parameter(codes).Contains(item.Value))
            .Select(item => item.RecordingId).Distinct().ToArrayAsync(token);
        if (recordings.Length > 0)
            await identities.LinkLibraryRecordingsAsync(context.RequireActor(), context.CorrelationId, recordings, token);
    }

    private static string? Version(string path)
    {
        try
        {
            var file = new FileInfo(path);
            return file is { Exists: true, Length: > 0 } ? $"{file.Length}:m:{new DateTimeOffset(file.LastWriteTimeUtc).ToUnixTimeSeconds()}" : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>The one recording code in this file. A file tagged with several different ones doesn't say which it is.</summary>
    internal static string? Read(string path)
    {
        try
        {
            using var file = TagLib.File.Create(path, TagLib.ReadStyle.None | TagLib.ReadStyle.PictureLazy);
            var codes = (file.Tag.ISRC ?? "").Split([';', ',', '/', ' ', '\0'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(TrackIdentityService.NormalizeLibraryIsrc).OfType<string>().Distinct(StringComparer.Ordinal).ToArray();
            return codes.Length == 1 ? codes[0] : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or TagLib.CorruptFileException or
            TagLib.UnsupportedFormatException or ArgumentException or OverflowException or IndexOutOfRangeException)
        {
            return null;
        }
    }
}
