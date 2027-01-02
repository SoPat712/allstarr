using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using allstarr.Providers.Contracts;
using allstarr.Core.Jobs;
using allstarr.Core.Operations;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Playlists;

public sealed record PlaylistImportResult(PlaylistLinkRecord Link, Guid? JobId)
{
    /// <summary>The id the media server's playlist routes take for this playlist.</summary>
    public string PlaylistLibraryId => PlaylistVirtualizationService.CreateProtocolId(Link.Id);
}

/// <summary>
/// Brings a playlist in from a source, the way the dashboard's import does: a playlist link shown in the listener's apps,
/// filled by the playlist matcher. Used where an app or a file asks for it without the dashboard's choices.
/// </summary>
public sealed class PlaylistImports(IPlaylistPersistenceService playlists, DurableJobQueue jobs)
{
    public async Task<PlaylistImportResult> ImportAsync(ProtocolExecutionContext context, string providerId, string playlistId,
        Guid? providerAccountId, string? name, PlaylistImportMode importMode, CancellationToken cancellationToken)
    {
        var record = await playlists.CreateLinkAsync(context, new PlaylistLinkInput(providerAccountId, providerId, playlistId,
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(playlistId))).ToLowerInvariant(),
            context.Protocol.ToString().ToLowerInvariant(), context.BackendInstanceId, PlaylistLinkMode.Virtual,
            PlaylistMaterializationMode.Reconcile, "playlist-rules-v1", "playlist-policy-v1", ImportMode: importMode, Name: name),
            cancellationToken);
        var initial = await jobs.EnqueueAsync(new DurableJobEnqueueRequest<PlaylistMaterializationJobPayload>(
            "playlist.materialize", $"initial-import:{record.Id:N}",
            new PlaylistMaterializationJobPayload(record.Id, Math.Max(1, record.CreatedAt.UtcTicks)),
            // A job names a capability only with the account it runs as; a public link or a file has none.
            record.OwnerUserId, ProviderAccountId: record.ProviderAccountId, Capability: record.ProviderAccountId.HasValue ? "playlist" : null,
            CorrelationId: context.CorrelationId), cancellationToken);
        return new(record, initial.JobId);
    }
}

public sealed record PlaylistFilePreview(
    [property: JsonPropertyName("uploadId")] Guid UploadId,
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("format")] string Format,
    [property: JsonPropertyName("columns")] IReadOnlyList<string> Columns,
    [property: JsonPropertyName("mapping")] PlaylistFileMapping? Mapping,
    [property: JsonPropertyName("songCount")] int SongCount,
    [property: JsonPropertyName("songs")] IReadOnlyList<PlaylistFileRow> Songs,
    [property: JsonPropertyName("unreadable")] IReadOnlyList<string> Unreadable);

public sealed class PlaylistFileException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>
/// Playlist files: read on the server, previewed with the columns it guessed, then imported as a one-time playlist whose
/// source is the file. Songs the matcher can't place stay in the playlist as unmatched, like any other source's.
/// </summary>
public sealed class PlaylistFiles(IDbContextFactory<AllstarrDbContext> factory, IPlatformClock clock, PlaylistImports imports)
{
    public const string ProviderId = "file";
    public const int MaximumBytes = 2 * 1024 * 1024;
    private const int PreviewSongs = 50;
    private const int WaitingPreviews = 10;
    private static readonly TimeSpan PreviewLifetime = TimeSpan.FromDays(1);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task<PlaylistFilePreview> PreviewAsync(Guid owner, string? fileName, Stream content, CancellationToken cancellationToken)
    {
        var text = await ReadTextAsync(content, cancellationToken);
        var read = PlaylistFileReader.Read(text, fileName);
        if (read.Rows.Count == 0 && read.Columns.Count == 0)
            throw new PlaylistFileException("playlist_file_empty", "No songs could be read from this file.");
        var now = clock.UtcNow;
        var record = new PlaylistFileUploadRecord
        {
            Id = Guid.CreateVersion7(),
            OwnerUserId = owner,
            Name = Name(read.Name),
            Format = read.Format,
            SourceText = text,
            CreatedAt = now,
            ExpiresAt = now + PreviewLifetime
        };
        Store(record, read);
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        // Previews nobody imported are dropped as new ones arrive.
        var waiting = await db.PlaylistFileUploads.Where(item => item.OwnerUserId == owner && item.ImportedAt == null)
            .OrderByDescending(item => item.Id).Select(item => item.Id).Skip(WaitingPreviews - 1).ToArrayAsync(cancellationToken);
        await db.PlaylistFileUploads.Where(item => item.ImportedAt == null && (item.ExpiresAt < now || waiting.Contains(item.Id)))
            .ExecuteDeleteAsync(cancellationToken);
        db.PlaylistFileUploads.Add(record);
        await db.SaveChangesAsync(cancellationToken);
        return Preview(record, read);
    }

    /// <summary>Reads the file again with the listener's column choice, without importing it.</summary>
    public async Task<PlaylistFilePreview?> RemapAsync(Guid owner, Guid uploadId, PlaylistFileMapping mapping, CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var record = await Pending(db, owner, uploadId).SingleOrDefaultAsync(cancellationToken);
        if (record == null) return null;
        var read = PlaylistFileReader.Read(record.SourceText, null, mapping);
        Store(record, read);
        await db.SaveChangesAsync(cancellationToken);
        return Preview(record, read);
    }

    public async Task<PlaylistImportResult?> ImportAsync(ProtocolExecutionContext context, Guid uploadId, string? name,
        CancellationToken cancellationToken)
    {
        var owner = context.RequireActor().EffectiveUserId ?? throw new UnauthorizedAccessException();
        await using (var db = await factory.CreateDbContextAsync(cancellationToken))
        {
            var record = await Pending(db, owner, uploadId).SingleOrDefaultAsync(cancellationToken);
            if (record == null) return null;
            if (record.RowCount == 0) throw new PlaylistFileException("playlist_file_empty", "No songs could be read from this file.");
            if (!string.IsNullOrWhiteSpace(name)) record.Name = Name(name);
            record.ImportedAt = clock.UtcNow;
            record.ExpiresAt = null;
            await db.SaveChangesAsync(cancellationToken);
            name = record.Name;
        }
        return await imports.ImportAsync(context, ProviderId, uploadId.ToString("N"), null, name, PlaylistImportMode.OneTime, cancellationToken);
    }

    /// <summary>The name and songs of a file this listener imported, for the playlist source; null for anything else.</summary>
    public static async Task<(string Name, IReadOnlyList<PlaylistFileRow> Rows, string Revision)?> ReadImportedAsync(
        IDbContextFactory<AllstarrDbContext> factory, Guid? owner, string playlistId, CancellationToken cancellationToken)
    {
        if (!Guid.TryParseExact(playlistId, "N", out var id)) return null;
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var record = await db.PlaylistFileUploads.AsNoTracking().SingleOrDefaultAsync(item =>
            item.Id == id && item.OwnerUserId == owner && item.ImportedAt != null, cancellationToken);
        if (record == null) return null;
        return (record.Name, JsonSerializer.Deserialize<PlaylistFileRow[]>(record.RowsJson, Json) ?? [],
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(record.RowsJson))).ToLowerInvariant()[..32]);
    }

    private static IQueryable<PlaylistFileUploadRecord> Pending(AllstarrDbContext db, Guid owner, Guid uploadId) =>
        db.PlaylistFileUploads.Where(item => item.Id == uploadId && item.OwnerUserId == owner && item.ImportedAt == null);

    private static void Store(PlaylistFileUploadRecord record, PlaylistFileRead read)
    {
        record.Format = read.Format;
        record.RowsJson = JsonSerializer.Serialize(read.Rows, Json);
        record.RowCount = read.Rows.Count;
    }

    private static PlaylistFilePreview Preview(PlaylistFileUploadRecord record, PlaylistFileRead read) =>
        new(record.Id, record.Name, read.Format, read.Columns, read.Mapping, read.Rows.Count, read.Rows.Take(PreviewSongs).ToArray(), read.Unreadable);

    private static string Name(string? name)
    {
        var text = new string((name ?? "").Where(character => !char.IsControl(character)).ToArray()).Trim();
        return text.Length == 0 ? "Imported playlist" : text.Length > 200 ? text[..200] : text;
    }

    private static async Task<string> ReadTextAsync(Stream content, CancellationToken cancellationToken)
    {
        using var buffer = new MemoryStream();
        var chunk = new byte[81920];
        int read;
        while ((read = await content.ReadAsync(chunk, cancellationToken)) > 0)
        {
            if (buffer.Length + read > MaximumBytes)
                throw new PlaylistFileException("playlist_file_too_large", "Playlist files can be up to 2 MB.");
            buffer.Write(chunk, 0, read);
        }
        var bytes = buffer.ToArray();
        // A file that is not text (an archive, a picture) is refused rather than read as noise.
        if (bytes.Take(4096).Any(value => value == 0))
            throw new PlaylistFileException("playlist_file_unsupported", "This file is not a playlist Allstarr can read.");
        try { return new UTF8Encoding(false, true).GetString(bytes); }
        catch (DecoderFallbackException) { return Encoding.Latin1.GetString(bytes); }
    }
}

/// <summary>
/// The "file" playlist source: a listener's imported playlist file, read from storage. It needs no account. It reads
/// storage itself: the provider registry is built from sources like this one, and importing depends on that registry.
/// </summary>
public sealed class FilePlaylistCapability(IDbContextFactory<AllstarrDbContext> factory) : IProviderPlaylistCapability
{
    public string ProviderId => PlaylistFiles.ProviderId;
    public ProviderCapabilityKind Capability => ProviderCapabilityKind.Playlist;

    public static ProviderRegistration Registration(FilePlaylistCapability capability) => new(
        new ProviderDescriptor(PlaylistFiles.ProviderId, "Playlist file", "Playlists imported from a file.",
            ProviderOrigin.BuiltIn, "1", "playlist-files-v1",
            [new(ProviderCapabilityKind.Playlist, ProviderCapabilitySupportState.Supported, ProviderAccountRequirement.None,
                "1", ["getPlaylistTracks"], [], supportsPublicRead: true, supportsPlaylistDiscovery: false)],
            new ProviderPermissionDescriptor([], false)),
        [capability]);

    public Task<ProviderOutcome<ProviderPage<ProviderPlaylistSummary>>> GetUserPlaylistsAsync(ProviderExecutionContext context,
        ProviderUserPlaylistsRequest request) =>
        Task.FromResult(ProviderOutcome<ProviderPage<ProviderPlaylistSummary>>.Failure(new(ProviderErrorKind.NotSupported)));

    public Task<ProviderOutcome<ProviderPage<ProviderPlaylistSummary>>> SearchPlaylistsAsync(ProviderExecutionContext context,
        ProviderPlaylistSearchRequest request) =>
        Task.FromResult(ProviderOutcome<ProviderPage<ProviderPlaylistSummary>>.Failure(new(ProviderErrorKind.NotSupported)));

    public async Task<ProviderOutcome<ProviderPlaylistTrackPage>> GetPlaylistTracksAsync(ProviderExecutionContext context,
        ProviderPlaylistTracksRequest request)
    {
        context.RequireResourceOwner(request.PlaylistId, ProviderResourceKind.Playlist);
        var file = await PlaylistFiles.ReadImportedAsync(factory, context.Actor.EffectiveUserId, request.PlaylistId.Value,
            context.CancellationToken);
        if (file is not { } found) return ProviderOutcome<ProviderPlaylistTrackPage>.Failure(new(ProviderErrorKind.NotFound));
        if (request.ExpectedRevision != null && request.ExpectedRevision != found.Revision)
            return ProviderOutcome<ProviderPlaylistTrackPage>.Failure(new(ProviderErrorKind.TransientFailure));
        var offset = request.Page.Cursor is { } cursor && int.TryParse(cursor, NumberStyles.None, CultureInfo.InvariantCulture, out var start) ? start : 0;
        var summary = new ProviderPlaylistSummary(request.PlaylistId, found.Name, new ProviderPlaylistOwner("file", "Playlist file"),
            found.Revision, trackCount: found.Rows.Count);
        var items = found.Rows.Skip(offset).Take(request.Page.Limit).Select((row, index) =>
        {
            var id = new ProviderExternalResourceId(ProviderId, ProviderResourceKind.Track, $"{request.PlaylistId.Value}-{row.Position}");
            var artists = row.Artists.Count == 0 ? [new ProviderArtistCredit("Unknown artist")] : row.Artists.Select(artist => new ProviderArtistCredit(artist));
            return new ProviderPlaylistTrack(offset + index, id, metadata: new ProviderTrackMetadata(id, row.Title, artists,
                albumTitle: row.Album, duration: row.DurationMs is { } ms ? TimeSpan.FromMilliseconds(ms) : null, isrc: row.Isrc));
        }).ToArray();
        var next = offset + items.Length < found.Rows.Count ? (offset + items.Length).ToString(CultureInfo.InvariantCulture) : null;
        return ProviderOutcome<ProviderPlaylistTrackPage>.Success(new(summary,
            new ProviderPage<ProviderPlaylistTrack>(ProviderId, items, next, next != null, found.Revision)));
    }
}
