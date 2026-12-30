using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using allstarr.Core.Storage;

namespace allstarr.Core.Providers.ArtistGrid;

/// <summary>A song as it is stored: links are kept as addresses and checked again when they are read back.</summary>
internal sealed record ArtistGridStoredTrack(
    string Title,
    IReadOnlyList<string> Links,
    IReadOnlyList<string>? Credits,
    IReadOnlyList<string>? AlternateTitles,
    IReadOnlyList<string>? Contributors,
    TimeSpan? Duration,
    string? AlbumTitle,
    string? Quality,
    string? AvailableLength,
    bool BestVersion,
    string? FileDate,
    string? Notes,
    string? ArtworkUrl);

/// <summary>One artist's list on disk.</summary>
/// <param name="BuildId">The build that last checked it, so a refresh that was interrupted goes on where it stopped.</param>
/// <param name="HasCovers">Whether its albums' covers were read. A copy from before that is fetched again, changed or not.</param>
internal sealed record ArtistGridStoredList(
    int Version,
    Guid BuildId,
    ArtistGridArtist Artist,
    string Gid,
    string Name,
    string? ETag,
    IReadOnlyList<ArtistGridStoredTrack> Tracks,
    bool HasCovers = false)
{
    // A song without a link can't be played, so it is never an answer and isn't stored.
    public static ArtistGridStoredList From(Guid buildId, ArtistGridArtist artist, ArtistGridTracker tracker) => new(
        ArtistGridStoredLists.Version, buildId, artist, tracker.Gid, tracker.Name, tracker.ETag,
        tracker.Tracks.Where(track => track.Sources.Count > 0).Select(track => new ArtistGridStoredTrack(
            track.Title, track.Sources.Select(source => source.CanonicalUrl).ToArray(), Some(track.Credits),
            Some(track.AlternateTitles), Some(track.Contributors), track.Duration, track.AlbumTitle, track.Quality,
            track.AvailableLength, track.BestVersion, track.FileDate, track.Notes, track.ArtworkUrl)).ToArray(), HasCovers: true);

    public ArtistGridTracker ToTracker() => new(Artist.Tracker, Gid, Name, Tracks.Select(track =>
        new ArtistGridRawTrack(ArtistGridCatalog.WithoutRatingMarks(track.Title), track.Credits ?? [], ArtistGridCatalog.ParseSources(track.Links),
            track.Duration, track.AlbumTitle, track.Quality, track.AvailableLength)
        {
            AlternateTitles = track.AlternateTitles ?? [],
            Contributors = track.Contributors ?? [],
            BestVersion = track.BestVersion,
            FileDate = track.FileDate,
            Notes = track.Notes,
            ArtworkUrl = track.ArtworkUrl
        }).ToArray(), ETag, 0);

    private static IReadOnlyList<string>? Some(IReadOnlyList<string> values) => values.Count == 0 ? null : values;
}

/// <summary>
/// The copy of ArtistGrid's lists an administrator asked for, in a folder of its own that can be rebuilt at any time.
/// Only the build job writes to it. The index file is written last, so searches use a copy only once it is complete.
/// </summary>
public sealed partial class ArtistGridStoredLists(StorageOptions storage)
{
    /// <summary>Raised when the stored form changes; files of another version count as missing.</summary>
    internal const int Version = 1;

    private const string IndexName = "index.json.gz";
    private const string PartialSuffix = ".partial";
    private static readonly JsonSerializerOptions Json = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingDefault };

    private readonly SemaphoreSlim _gate = new(1, 1);
    private volatile LoadedIndex? _loaded;

    internal string Folder { get; } = Path.Combine(Path.GetFullPath(storage.DataDirectory), "cache", "artistgrid");

    /// <summary>The most the stored lists may take on disk together.</summary>
    internal long MaximumBytes { get; init; } = ArtistGridConstants.MaximumStoredBytes;

    /// <summary>The title index, read from disk the first time it is asked for, or null when none was built.</summary>
    internal async Task<ArtistGridTitleIndex?> GetIndexAsync()
    {
        if (_loaded is { } loaded) return loaded.Index;
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_loaded is { } current) return current.Index;
            // Off the caller's thread, since a search starts several sources one after another.
            _loaded = current = await Task.Run(async () => new LoadedIndex(
                await ReadAsync<ArtistGridIndexFile>(IndexName, CancellationToken.None).ConfigureAwait(false) is { Version: Version } file
                    ? new ArtistGridTitleIndex(file) : null)).ConfigureAwait(false);
            return current.Index;
        }
        finally { _gate.Release(); }
    }

    internal async Task<ArtistGridStoredList?> ReadListAsync(string tracker, CancellationToken cancellationToken)
    {
        var list = await ReadAsync<ArtistGridStoredList>(ListName(tracker), cancellationToken).ConfigureAwait(false);
        return list is { Version: Version } && list.Artist.Tracker.Equals(tracker, StringComparison.Ordinal) ? list : null;
    }

    /// <summary>Makes the folder ready for a build and removes what an earlier one left half-written.</summary>
    internal void Prepare()
    {
        RequireOwnFolder();
        Directory.CreateDirectory(Folder);
        foreach (var file in OwnFiles().Where(file => file.Name.EndsWith(PartialSuffix, StringComparison.Ordinal))) file.Delete();
    }

    /// <summary>Stores a list, or answers false when it doesn't fit in <see cref="MaximumBytes"/> any more.</summary>
    internal async Task<bool> SaveListAsync(ArtistGridStoredList list, CancellationToken cancellationToken)
    {
        var name = ListName(list.Artist.Tracker);
        var room = MaximumBytes - OwnFiles().Where(file => file.Name != name && file.Name != IndexName).Sum(file => file.Length);
        return await WriteAsync(name, list, room, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Makes a finished build the one searches use and removes the lists it no longer has.</summary>
    internal async Task PublishAsync(ArtistGridIndexFile file, CancellationToken cancellationToken)
    {
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await WriteAsync(IndexName, file, long.MaxValue, cancellationToken).ConfigureAwait(false);
            _loaded = new(new ArtistGridTitleIndex(file));
            var kept = file.Lists.Select(list => ListName(list.Tracker)).Append(IndexName).ToHashSet(StringComparer.Ordinal);
            foreach (var old in OwnFiles().Where(item => !kept.Contains(item.Name))) old.Delete();
        }
        finally { _gate.Release(); }
    }

    /// <summary>
    /// Forgets the index and deletes the files it is made of. Nothing else is touched: a file somebody else put in the
    /// folder stays, and so does the folder then.
    /// </summary>
    internal async Task DeleteAsync(CancellationToken cancellationToken)
    {
        RequireOwnFolder();
        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _loaded = new(null);
            // The index goes first: without it the rest counts as not built, even if the deletion stops part-way.
            foreach (var file in OwnFiles().OrderByDescending(file => file.Name == IndexName)) file.Delete();
            if (Directory.Exists(Folder) && !Directory.EnumerateFileSystemEntries(Folder).Any()) Directory.Delete(Folder);
        }
        finally { _gate.Release(); }
    }

    /// <summary>How many lists are on disk, those of an unfinished build included, and the bytes everything takes.</summary>
    internal (int Lists, long Bytes) Measure()
    {
        var files = OwnFiles();
        return (files.Count(file => file.Name != IndexName && !file.Name.EndsWith(PartialSuffix, StringComparison.Ordinal)),
            files.Sum(file => file.Length));
    }

    // A link in its place would lead to somebody else's files.
    private void RequireOwnFolder()
    {
        if (new DirectoryInfo(Folder).LinkTarget != null || File.Exists(Folder))
            throw new UnauthorizedAccessException("The ArtistGrid index folder is a link or a file, so Allstarr leaves it alone.");
    }

    private FileInfo[] OwnFiles()
    {
        try
        {
            return new DirectoryInfo(Folder).EnumerateFiles().Where(file => file.LinkTarget == null && OwnName().IsMatch(file.Name)).ToArray();
        }
        catch (DirectoryNotFoundException) { return []; }
    }

    private async Task<T?> ReadAsync<T>(string name, CancellationToken cancellationToken) where T : class
    {
        try
        {
            await using var file = new FileStream(Path.Combine(Folder, name), FileMode.Open, FileAccess.Read,
                FileShare.Read | FileShare.Delete, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            await using var content = new GZipStream(file, CompressionMode.Decompress);
            return await JsonSerializer.DeserializeAsync<T>(content, Json, cancellationToken).ConfigureAwait(false);
        }
        // A missing or damaged file is one the next build writes again.
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidDataException or JsonException)
        {
            return null;
        }
    }

    private async Task<bool> WriteAsync<T>(string name, T value, long maximumBytes, CancellationToken cancellationToken)
    {
        var path = Path.Combine(Folder, name);
        var partial = path + PartialSuffix;
        try
        {
            await using (var file = new FileStream(partial, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, FileOptions.Asynchronous))
            await using (var content = new GZipStream(file, CompressionLevel.Optimal))
                await JsonSerializer.SerializeAsync(content, value, Json, cancellationToken).ConfigureAwait(false);
            if (new FileInfo(partial).Length > maximumBytes) return false;
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(partial, path, overwrite: true);
            return true;
        }
        finally { File.Delete(partial); }
    }

    // A list's own id may hold characters a file name can't, or differ from another only in upper and lower case.
    private static string ListName(string tracker) => ArtistGridTrackId.HashSource(tracker) + ".json.gz";

    [GeneratedRegex(@"\A(?:index|[0-9a-f]{64})\.json\.gz(?:\.partial)?\z", RegexOptions.CultureInvariant)]
    private static partial Regex OwnName();

    private sealed record LoadedIndex(ArtistGridTitleIndex? Index);
}
