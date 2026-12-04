using allstarr.Core.Playback;
using System.Text.RegularExpressions;
using allstarr.Core.Capabilities;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Filters;
using allstarr.Services.Admin;
using allstarr.Services.Lyrics;
using allstarr.Core.Downloads;
using allstarr.Core.Jobs;
using allstarr.Models.Settings;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using TagLib;

namespace allstarr.Controllers;

[ApiController]
[Route("api/admin")]
[ServiceFilter(typeof(AdminPortFilter))]
public partial class DownloadsController : ControllerBase
{
    private static readonly string[] AudioExtensions = [".flac", ".mp3", ".m4a", ".aac", ".opus", ".ogg"];
    private static readonly Regex ProviderSuffix = new(
        @"\s+\[(?<reference>[^\]]+)\]$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly ILogger<DownloadsController> _logger;
    private readonly IConfiguration _configuration;
    private readonly IKeptLyricsSidecarService? _keptLyricsSidecarService;
    private readonly IProviderRegistry? _providerRegistry;
    private readonly IDbContextFactory<AllstarrDbContext>? _contextFactory;
    private readonly AdminProtocolExecutionContextFactory? _protocolContexts;
    private readonly Core.ManagedFiles.RecordingKeptFiles? _kept;
    private readonly Core.Downloads.ManagedTrackPlacementOptions? _placement;
    private readonly IOptions<SubsonicSettings>? _playbackSettings;
    private readonly Core.Settings.IEffectiveProviderPolicyResolver? _policies;

    public DownloadsController(
        ILogger<DownloadsController> logger,
        IConfiguration configuration,
        IKeptLyricsSidecarService? keptLyricsSidecarService = null,
        IProviderRegistry? providerRegistry = null,
        IDbContextFactory<AllstarrDbContext>? contextFactory = null,
        AdminProtocolExecutionContextFactory? protocolContexts = null,
        Core.ManagedFiles.RecordingKeptFiles? kept = null,
        Core.Downloads.ManagedTrackPlacementOptions? placement = null,
        IOptions<SubsonicSettings>? playbackSettings = null,
        Core.Settings.IEffectiveProviderPolicyResolver? policies = null)
    {
        _logger = logger;
        _configuration = configuration;
        _keptLyricsSidecarService = keptLyricsSidecarService;
        _providerRegistry = providerRegistry;
        _contextFactory = contextFactory;
        _protocolContexts = protocolContexts;
        _kept = kept;
        _placement = placement;
        _playbackSettings = playbackSettings;
        _policies = policies;
    }

    [HttpPost("downloads/{artifactId:guid}/quality-check")]
    public async Task<IActionResult> RecheckQuality(Guid artifactId, CancellationToken cancellationToken = default)
    {
        if (HttpContext.Items[AdminAuthSessionService.HttpContextSessionItemKey] is not AdminAuthSession
            { IsAdministrator: true, AllstarrUserId: { } administrator })
            return StatusCode(403, new { error = "Administrator permissions required." });
        if (_contextFactory == null) return StatusCode(503);
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        if (!await db.Users.AnyAsync(item => item.Id == administrator && item.Enabled && item.IsAdmin, cancellationToken))
            return StatusCode(403, new { error = "Administrator permissions required." });
        var artifact = await db.Set<ProviderDownloadArtifactEntity>().AsNoTracking().SingleOrDefaultAsync(item =>
            item.Id == artifactId && item.SupersededAt == null, cancellationToken);
        if (artifact?.OwnerUserId is not { } owner) return NotFound();
        var queue = HttpContext.RequestServices.GetRequiredService<DurableJobQueue>();
        var queued = await queue.EnqueueAsync(AudioQualityCheckJobHandler.Request(artifactId, owner, force: true), cancellationToken);
        return Accepted(new { jobId = queued.JobId });
    }

    [HttpGet("downloads")]
    public async Task<IActionResult> GetDownloads(
        [FromQuery] string storage = "kept",
        CancellationToken cancellationToken = default)
    {
        try
        {
            var roots = ResolveListRoots(storage);
            var qualifyPath = NormalizeStorage(storage) == "cache";
            var paths = roots.SelectMany(root => EnumerateFiles(root.Path).Select(path => (root, path))).ToArray();
            var ownership = await LoadOwnershipAsync(paths.Select(item => item.path), cancellationToken);
            var cleanOnly = await RequiresCleanAsync(cancellationToken);
            var files = paths.Where(item => !cleanOnly || VerifiedClean(ownership.GetValueOrDefault(Path.GetFullPath(item.path))))
                .Select(item => Describe(
                    item.path,
                    item.root,
                    qualifyPath,
                    ownership.GetValueOrDefault(Path.GetFullPath(item.path))))
                .Concat(await LoadImportedDownloadsAsync(storage, cancellationToken))
                .OrderBy(item => item.Artist)
                .ThenBy(item => item.Album)
                .ThenBy(item => item.Title)
                .ToArray();
            files = await AddListenerFactsAsync(files, storage, cancellationToken);
            var totalSize = files.Sum(item => item.Size);
            return Ok(new
            {
                storage = NormalizeStorage(storage),
                files,
                totalSize,
                totalSizeFormatted = AdminHelperService.FormatFileSize(totalSize),
                count = files.Length,
                managedCount = files.Count(item => item.PublicationState != "Diagnostic"),
                diagnosticCount = files.Count(item => item.PublicationState == "Diagnostic")
            });
        }
        catch (ArgumentException exception)
        {
            return BadRequest(new { error = exception.Message });
        }
        // A browser that left the page is not a failure to list.
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Failed to list {Storage} downloads", storage);
            return StatusCode(500, new { error = "Failed to list downloads" });
        }
    }

    /// <summary>Reads an MP4 file's ALAC setup, which media tag readers don't expose.</summary>
    private static (int BitDepth, int SampleRate)? ReadAlacConfiguration(string filePath)
    {
        if (!filePath.EndsWith(".m4a", StringComparison.OrdinalIgnoreCase)) return null;
        try
        {
            const int window = 1024 * 1024;
            using var stream = System.IO.File.OpenRead(filePath);
            foreach (var start in new[] { 0L, Math.Max(0, stream.Length - window) })
            {
                var bytes = new byte[(int)Math.Min(window, stream.Length - start)];
                stream.Position = start;
                stream.ReadExactly(bytes);
                // The sample entry and its configuration box are both named "alac"; values live in the second.
                var first = bytes.AsSpan().IndexOf("alac"u8);
                if (first < 0) continue;
                var offset = bytes.AsSpan(first + 4).IndexOf("alac"u8);
                if (offset < 0 || first + 4 + offset + 32 > bytes.Length) continue;
                var box = first + 4 + offset;
                return (bytes[box + 13], (int)System.Buffers.Binary.BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(box + 28)));
            }
        }
        catch (IOException) { }
        return null;
    }

    [HttpDelete("downloads")]
    public async Task<IActionResult> DeleteDownload(
        [FromQuery] string path,
        [FromQuery] string storage = "kept",
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (path?.StartsWith("imported/", StringComparison.Ordinal) == true)
                return Conflict(new { error = "Imported originals are read-only. Copy the data and original media folders for backup or relocation." });
            if (string.IsNullOrWhiteSpace(path) || !IsSafeRequestedPath(storage, path))
                return BadRequest(new { error = string.IsNullOrWhiteSpace(path) ? "Path is required" : "Invalid path" });
            if (!TryResolveExistingFile(storage, path, out var root, out var fullPath))
                return NotFound(new { error = "File not found" });
            var ownership = await FindOwnershipAsync(fullPath, cancellationToken);
            if (ownership is { ExplicitlyKept: true, ManagedFileId: { } fileId })
            {
                var execution = await RequireKeepContextAsync(cancellationToken);
                var released = await _kept!.ReleaseKeepForFileAsync(execution, fileId, cancellationToken);
                return Accepted(new
                {
                    success = true,
                    released = released > 0,
                    message = "Your Keep was released. The file stays while hearts or playlists need it; otherwise it is removed after 24 hours."
                });
            }
            if (ownership?.Mapping == null)
                return Conflict(new { error = "Only indexed Allstarr files can be removed here" });
            if (ownership.ReferenceCount.GetValueOrDefault() > 0)
                return Conflict(new { error = "This file is still referenced by durable library state" });

            System.IO.File.Delete(fullPath);
            DeleteSidecar(fullPath);
            CleanEmptyDirectories(Path.GetDirectoryName(fullPath), root.Path);
            if (_contextFactory != null)
            {
                await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
                await db.DownloadedSongMappings
                    .Where(item => item.Id == ownership.Mapping.Id && item.Revision == ownership.Mapping.Revision)
                    .ExecuteDeleteAsync(cancellationToken);
            }
            return Ok(new { success = true, message = "File deleted successfully" });
        }
        catch (ArgumentException exception)
        {
            return BadRequest(new { error = exception.Message });
        }
        catch (UnauthorizedAccessException)
        {
            return Unauthorized(new { error = "Your media-server administrator access changed. Sign in again and retry." });
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Failed to delete {Storage} file: {Path}", storage, path);
            return StatusCode(500, new { error = "Failed to delete file" });
        }
    }

    [HttpDelete("downloads/all")]
    public async Task<IActionResult> DeleteAllDownloads(
        [FromQuery] string storage = "kept",
        CancellationToken cancellationToken = default)
    {
        try
        {
            var roots = ResolveListRoots(storage);
            var paths = roots.SelectMany(root => EnumerateFiles(root.Path).Select(path => (root, path))).ToArray();
            var ownership = await LoadOwnershipAsync(paths.Select(item => item.path), cancellationToken);
            var deleted = 0;
            var released = 0;
            var skipped = 0;
            var skippedReferenced = 0;
            var removedMappings = new List<(Guid Id, long Revision)>();
            foreach (var (root, file) in paths)
            {
                var owned = ownership.GetValueOrDefault(Path.GetFullPath(file));
                if (owned is { ExplicitlyKept: true, ManagedFileId: { } fileId })
                {
                    var execution = await RequireKeepContextAsync(cancellationToken);
                    released += await _kept!.ReleaseKeepForFileAsync(execution, fileId, cancellationToken) > 0 ? 1 : 0;
                    continue;
                }
                if (owned?.Mapping == null)
                {
                    if (owned?.ReferenceCount > 0) { skippedReferenced++; continue; }
                    skipped++;
                    continue;
                }
                if (owned.ReferenceCount.GetValueOrDefault() > 0)
                {
                    skippedReferenced++;
                    continue;
                }
                System.IO.File.Delete(file);
                DeleteSidecar(file);
                deleted++;
                removedMappings.Add((owned.Mapping.Id, owned.Mapping.Revision));
                CleanEmptyDirectories(Path.GetDirectoryName(file), root.Path);
            }
            if (_contextFactory != null && removedMappings.Count > 0)
            {
                await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
                foreach (var (id, revision) in removedMappings)
                    await db.DownloadedSongMappings
                        .Where(item => item.Id == id && item.Revision == revision)
                        .ExecuteDeleteAsync(cancellationToken);
            }
            return Ok(new
            {
                success = true,
                deletedCount = deleted,
                releasedCount = released,
                skippedUnknown = skipped,
                skippedReferenced,
                message = $"Deleted {deleted} indexed download(s) and released {released} Keep(s); skipped {skipped} diagnostic and {skippedReferenced} referenced file(s)"
            });
        }
        catch (ArgumentException exception)
        {
            return BadRequest(new { error = exception.Message });
        }
        catch (UnauthorizedAccessException)
        {
            return Unauthorized(new { error = "Your media-server administrator access changed. Sign in again and retry." });
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Failed to delete all {Storage} downloads", storage);
            return StatusCode(500, new { error = "Failed to delete downloads" });
        }
    }

    [HttpPost("downloads/promote")]
    public async Task<IActionResult> PromoteCachedDownload(
        [FromQuery] string path,
        CancellationToken cancellationToken = default)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(path) || !IsSafeRequestedPath("cache", path))
                return BadRequest(new { error = string.IsNullOrWhiteSpace(path) ? "Path is required" : "Invalid path" });
            if (HttpContext.Items[AdminAuthSessionService.HttpContextSessionItemKey] is not AdminAuthSession { IsAdministrator: true } session)
                return Unauthorized(new { error = "Sign in with a linked media-server administrator to keep a track." });
            if (_protocolContexts == null || _contextFactory == null || _kept == null)
                return StatusCode(503, new { error = "Keeping tracks is unavailable right now. Try again." });
            var context = await _protocolContexts.CreateAsync(session, HttpContext.TraceIdentifier, cancellationToken);
            var requestId = Guid.CreateVersion7();
            if (Request.Headers.TryGetValue("Idempotency-Key", out var savedId) &&
                (!Guid.TryParse(savedId.ToString(), out requestId) || requestId == Guid.Empty))
                return BadRequest(new { error = "The keep request ID is invalid. Refresh the list and try again." });
            await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
            var found = TryResolveExistingFile("cache", path, out _, out var sourcePath);
            var ownership = found ? await FindOwnershipAsync(sourcePath, cancellationToken) : null;
            if (ownership?.Mapping == null)
            {
                foreach (var root in ResolveListRoots("cache"))
                {
                    if (!TryGetRelativeRequestPath("cache", root, path, out var relative) ||
                        !TryResolvePathUnderRoot(root.Path, relative, out var previous) || !IsSupportedAudioFile(previous)) continue;
                    if ((await FindOwnershipAsync(previous, cancellationToken))?.Mapping != null)
                    {
                        sourcePath = previous;
                        break;
                    }
                    var encoded = System.Text.Json.JsonSerializer.Serialize(previous);
                    var moved = await db.DownloadedSongMappings.AsNoTracking().Where(item => item.CacheIdentityJson != null &&
                        item.CacheIdentityJson.Contains(encoded)).ToArrayAsync(cancellationToken);
                    sourcePath = moved.FirstOrDefault(item => Core.ManagedFiles.RecordingKeptFiles.CachedMoveSource(item) == previous)?.LocalPath ?? sourcePath;
                    if (sourcePath.Length > 0) break;
                }
                if (sourcePath.Length == 0 && !found) return NotFound(new { error = "Cached file not found" });
                ownership = await FindOwnershipAsync(sourcePath, cancellationToken);
            }
            if (ownership?.Mapping is not { } mapping)
                return Conflict(new { error = "Only indexed Allstarr cache files can be kept" });
            if (!Core.Downloads.DownloadedSongMappingScope.TryResolve(mapping, out var mappingScope))
                return Conflict(new { error = "The cached track's account scope changed. Refresh the list and try again." });
            if (mapping.ProviderAccountId is { } accountId)
            {
                var account = await db.ProviderAccounts.AsNoTracking().SingleOrDefaultAsync(item => item.Id == accountId &&
                    item.ProviderId == mapping.ProviderId, cancellationToken);
                if (account == null || account.OwnerUserId != null && account.OwnerUserId != context.Principal!.UserId ||
                    mappingScope.Representation == Core.Downloads.DownloadedSongRepresentation.Original &&
                    mappingScope.SourceAccountRevision != account.Revision)
                    return StatusCode(403, new { error = "This cached track belongs to another account. Choose a track available to your account." });
            }
            if (ownership.ExplicitlyKept && Core.ManagedFiles.RecordingKeptFiles.CachedMoveSource(mapping) is { } original &&
                !System.IO.File.Exists(original) &&
                await _kept.FindBySourceAsync(context.RequireActor(), new(mapping.ProviderId, ProviderResourceKind.Track, mapping.ExternalId), cancellationToken) != null)
                return Ok(new { success = true, queued = false, message = "Moved to Kept." });
            var result = await _kept.RequestKeepAsync(context, new(mapping.ProviderId, ProviderResourceKind.Track, mapping.ExternalId),
                new(string.IsNullOrWhiteSpace(mapping.Title) ? "Unknown track" : mapping.Title,
                    [string.IsNullOrWhiteSpace(mapping.Artist) ? "Unknown artist" : mapping.Artist], mapping.Album),
                requestId, cancellationToken, new(mapping.Id, mapping.Revision));
            return Accepted(new
            {
                success = true,
                queued = true,
                jobId = result.JobId,
                message = "Moving to Kept…"
            });
        }
        catch (UnauthorizedAccessException)
        {
            return Unauthorized(new { error = "Your media-server administrator access changed. Sign in again and retry." });
        }
        catch (ArgumentException)
        {
            return BadRequest(new { error = "The track information is invalid. Refresh the list and try again." });
        }
        catch (InvalidOperationException)
        {
            return Conflict(new { error = "The track changed or its recording identity is not ready. Refresh the list and try again." });
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            _logger.LogWarning("Failed to queue a kept track");
            return StatusCode(503, new { error = "Keeping tracks is unavailable right now. Try again." });
        }
    }

    [HttpGet("downloads/file")]
    public async Task<IActionResult> DownloadFile([FromQuery] string path, [FromQuery] string storage = "kept")
    {
        try
        {
            if (path?.StartsWith("imported/", StringComparison.Ordinal) == true)
                return await DownloadImportedFileAsync(path, storage, HttpContext.RequestAborted);
            if (string.IsNullOrWhiteSpace(path) || !IsSafeRequestedPath(storage, path))
                return BadRequest(new { error = string.IsNullOrWhiteSpace(path) ? "Path is required" : "Invalid path" });
            if (!TryResolveExistingFile(storage, path, out _, out var fullPath))
                return NotFound(new { error = "File not found" });
            if (await RequiresCleanAsync(HttpContext.RequestAborted) &&
                !VerifiedClean(await FindOwnershipAsync(fullPath, HttpContext.RequestAborted)))
                return NotFound(new { error = CleanOnlyProtocolContent.UnavailableMessage });

            var fileName = Path.GetFileName(fullPath);
            if (IsSupportedAudioFile(fullPath))
            {
                var sidecarPath = await EnsureLyricsSidecarIfPossibleAsync(fullPath, HttpContext.RequestAborted);
                if (System.IO.File.Exists(sidecarPath))
                    return await CreateSingleTrackArchiveAsync(fullPath, sidecarPath, fileName);
            }
            return File(System.IO.File.OpenRead(fullPath), "application/octet-stream", fileName);
        }
        catch (ArgumentException exception)
        {
            return BadRequest(new { error = exception.Message });
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Failed to download {Storage} file: {Path}", storage, path);
            return StatusCode(500, new { error = "Failed to download file" });
        }
    }

    [HttpGet("downloads/all")]
    public async Task<IActionResult> DownloadAllFiles([FromQuery] string storage = "kept")
    {
        try
        {
            var roots = ResolveListRoots(storage);
            var allFiles = roots.SelectMany(root => EnumerateFiles(root.Path).Select(path => (root, path))).ToArray();
            if (await RequiresCleanAsync(HttpContext.RequestAborted))
            {
                var ownership = await LoadOwnershipAsync(allFiles.Select(item => item.path), HttpContext.RequestAborted);
                allFiles = allFiles.Where(item => VerifiedClean(ownership.GetValueOrDefault(Path.GetFullPath(item.path)))).ToArray();
            }
            var imported = await LoadImportedRecordsAsync(storage, HttpContext.RequestAborted);
            if (allFiles.Length == 0 && imported.Length == 0) return NotFound(new { error = "No audio files found" });

            var memoryStream = new MemoryStream();
            using (var archive = new System.IO.Compression.ZipArchive(memoryStream, System.IO.Compression.ZipArchiveMode.Create, true))
            {
                var addedEntries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var includeRootPrefix = allFiles.Select(item => item.root.Key).Distinct().Count() > 1;
                foreach (var (root, filePath) in allFiles)
                {
                    var prefix = includeRootPrefix ? $"{root.Key}/" : string.Empty;
                    var relativePath = prefix + Path.GetRelativePath(root.Path, filePath).Replace('\\', '/');
                    await AddFileToArchiveAsync(archive, filePath, relativePath, addedEntries);
                    var sidecarPath = await EnsureLyricsSidecarIfPossibleAsync(filePath, HttpContext.RequestAborted);
                    if (System.IO.File.Exists(sidecarPath))
                    {
                        var sidecarRelativePath = prefix + Path.GetRelativePath(root.Path, sidecarPath).Replace('\\', '/');
                        await AddFileToArchiveAsync(archive, sidecarPath, sidecarRelativePath, addedEntries);
                    }
                }
                var placement = imported.Length == 0 ? null :
                    HttpContext.RequestServices.GetRequiredService<Core.ManagedFiles.FilePlacementService>();
                foreach (var item in imported)
                {
                    var record = Core.ManagedFiles.EfManagedFileOwnershipStore.Map(item.File)!;
                    await using var input = placement!.OpenOwnedPlaybackRead(record, HttpContext.RequestAborted);
                    var leaf = Path.GetFileName(record.CanonicalPath).Replace('\\', '_');
                    var entry = archive.CreateEntry($"imported/{record.Id:N}/{leaf}");
                    await using var output = entry.Open();
                    await input.CopyToAsync(output, HttpContext.RequestAborted);
                }
            }
            memoryStream.Position = 0;
            var timestamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            return File(memoryStream, "application/zip", $"allstarr_{NormalizeStorage(storage)}_{timestamp}.zip");
        }
        catch (ArgumentException exception)
        {
            return BadRequest(new { error = exception.Message });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return Conflict(new { error = "A file is missing or changed. Restore its mounted folder and retry the download." });
        }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Failed to create {Storage} download archive", storage);
            return StatusCode(500, new { error = "Failed to create download archive" });
        }
    }

    private IReadOnlyList<StorageRoot> ResolveListRoots(string storage) => NormalizeStorage(storage) switch
    {
        "cache" => [Root("cache"), Root("transcoded")],
        "kept" => [Root("permanent"), Root("legacy")],
        "permanent" => [Root("permanent")],
        "legacy" => [Root("legacy")],
        _ => throw new ArgumentException("Storage must be cache, kept, permanent, or legacy")
    };

    private StorageRoot Root(string key)
    {
        var basePath = _configuration["Library:DownloadPath"] ?? "./downloads";
        var directory = key switch
        {
            "cache" => "cache",
            "transcoded" => "transcoded",
            "permanent" => "permanent",
            "legacy" => "kept",
            _ => throw new ArgumentException("Unsupported storage root")
        };
        return new(key, Path.GetFullPath(key switch
        {
            "legacy" => _placement?.RootPath ?? _configuration["Library:KeptPath"] ?? Path.Combine(basePath, directory),
            "cache" => ContainerStorageLayout.AudioCacheRoot(_configuration),
            _ => Path.Combine(basePath, directory)
        }));
    }

    private static string NormalizeStorage(string? storage) =>
        string.IsNullOrWhiteSpace(storage) ? "kept" : storage.Trim().ToLowerInvariant();

    private static IEnumerable<string> EnumerateFiles(string root) =>
        Directory.Exists(root)
            ? Directory.GetFiles(root, "*.*", SearchOption.AllDirectories).Where(IsSupportedAudioFile)
            : [];

    private ManagedDownloadFile Describe(
        string filePath,
        StorageRoot root,
        bool qualifyPath = false,
        DownloadOwnership? ownership = null)
    {
        var info = new FileInfo(filePath);
        var relativePath = Path.GetRelativePath(root.Path, filePath);
        var requestedPath = qualifyPath
            ? $"{root.Key}/{relativePath.Replace('\\', '/')}"
            : relativePath;
        var parts = relativePath.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var fallbackArtist = parts.Length > 0 ? parts[0] : string.Empty;
        var fallbackAlbum = parts.Length > 1 ? parts[1] : string.Empty;
        var fileName = Path.GetFileName(filePath);
        var stem = Path.GetFileNameWithoutExtension(fileName);
        var identity = ParseProviderIdentity(stem);
        var cleanStem = ProviderSuffix.Replace(stem, string.Empty);
        cleanStem = Regex.Replace(cleanStem, @"^\d+\s*-\s*", string.Empty);

        var title = cleanStem;
        var artist = fallbackArtist;
        var album = fallbackAlbum;
        int? bitrate = null;
        int? sampleRate = null;
        int? bitDepth = null;
        int? channels = null;
        long? durationMilliseconds = null;
        try
        {
            using var tagFile = TagLib.File.Create(filePath);
            title = string.IsNullOrWhiteSpace(tagFile.Tag.Title) ? title : tagFile.Tag.Title;
            artist = tagFile.Tag.Performers.FirstOrDefault() ?? artist;
            album = string.IsNullOrWhiteSpace(tagFile.Tag.Album) ? album : tagFile.Tag.Album;
            bitrate = Positive(tagFile.Properties.AudioBitrate);
            sampleRate = Positive(tagFile.Properties.AudioSampleRate);
            bitDepth = Positive(tagFile.Properties.BitsPerSample);
            channels = Positive(tagFile.Properties.AudioChannels);
            durationMilliseconds = tagFile.Properties.Duration > TimeSpan.Zero
                ? checked((long)Math.Round(tagFile.Properties.Duration.TotalMilliseconds))
                : null;
        }
        catch (Exception)
        {
            // Partially written or legacy files remain manageable with path-derived metadata.
        }

        var kept = ownership?.Kept;
        var mapping = ownership?.Mapping;
        title = DisplayValue(kept?.Metadata?.Title, DisplayValue(mapping?.Title, title));
        artist = DisplayValue(kept?.Metadata?.Artists?.FirstOrDefault(item => !string.IsNullOrWhiteSpace(item)),
            DisplayValue(mapping?.Artist, artist));
        album = DisplayValue(kept?.Metadata?.Album, DisplayValue(mapping?.Album, album));
        if (kept?.Metadata?.DurationMilliseconds is >= 0 and <= 922337203685)
            durationMilliseconds = kept.Metadata.DurationMilliseconds;
        if (kept != null)
            identity = (kept.Provider, kept.ExternalId);
        else if (!string.IsNullOrWhiteSpace(mapping?.ProviderId) && !string.IsNullOrWhiteSpace(mapping.ExternalId))
            identity = (mapping.ProviderId, mapping.ExternalId);

        var alac = bitDepth == null || sampleRate == null ? ReadAlacConfiguration(filePath) : null;
        bitDepth ??= alac?.BitDepth;
        sampleRate ??= alac?.SampleRate;
        var codec = Path.GetExtension(filePath).TrimStart('.').ToUpperInvariant() switch
        {
            "M4A" when alac != null => "ALAC",
            "M4A" or "AAC" => "AAC",
            "OGG" => "Vorbis",
            var value => value
        };
        var quality = bitDepth.HasValue && sampleRate.HasValue
            ? $"{bitDepth}-bit / {FormatSampleRate(sampleRate.Value)}"
            : bitrate.HasValue
                ? $"{bitrate} kbps"
                : codec;

        var cacheLastUsed = root.Key == "cache"
            ? ManagedTrackCacheService.CacheLastUsed(ownership?.Mapping?.CacheIdentityJson)?.UtcDateTime
            : null;
        return new(
            requestedPath,
            root.Key,
            artist,
            album,
            title,
            fileName,
            info.Length,
            AdminHelperService.FormatFileSize(info.Length),
            info.LastWriteTimeUtc,
            codec,
            bitrate,
            sampleRate,
            bitDepth,
            channels,
            durationMilliseconds,
            quality,
            identity.Provider,
            identity.ExternalId,
            identity.Provider == null || identity.ExternalId == null
                ? null
                : $"/api/admin/downloads/artwork/{Uri.EscapeDataString(
                    $"ext-{identity.Provider}-song-{identity.ExternalId}")}",
            cacheLastUsed ?? info.LastAccessTimeUtc,
            Expiry(root.Key, info.LastWriteTimeUtc, cacheLastUsed),
            ownership?.ReferenceCount > 0 ? "Referenced" : ownership?.Mapping != null || ownership?.ManagedFileId != null ? "Indexed" : "Diagnostic",
            ownership?.ReferenceCount,
            ownership?.ExplicitlyKept == true || ownership?.Mapping != null && ownership.ReferenceCount.GetValueOrDefault() == 0,
            ownership?.ExplicitlyKept == true, ownership?.QualityCheck, ownership?.QualityCheckArtifactId,
            root.Key is "legacy" or "permanent" && ownership?.CanDeleteKeptCopy == true);
    }

    private DateTime? Expiry(string root, DateTime lastModified, DateTime? cacheLastUsed) => root switch
    {
        "cache" => cacheLastUsed?.AddHours(Math.Max(1, _playbackSettings?.Value.CacheDurationHours ??
            _configuration.GetValue("Library:CacheDurationHours", 72))),
        "transcoded" => lastModified.AddMinutes(Math.Max(1, _configuration.GetValue("Cache:TranscodeCacheMinutes", 60))),
        _ => null
    };

    private async Task<Dictionary<string, DownloadOwnership>> LoadOwnershipAsync(
        IEnumerable<string> files,
        CancellationToken cancellationToken)
    {
        var paths = files.Select(Path.GetFullPath).ToHashSet(PathComparer);
        if (_contextFactory == null || paths.Count == 0) return [];
        await using var db = await _contextFactory.CreateDbContextAsync(cancellationToken);
        var mappings = await db.DownloadedSongMappings.AsNoTracking()
            .Where(item => paths.Contains(item.LocalPath))
            .ToListAsync(cancellationToken);
        var managed = await db.ManagedFiles.AsNoTracking()
            .Where(item => item.RemovedAt == null && paths.Contains(item.CanonicalPath))
            .ToListAsync(cancellationToken);
        var fileIds = managed.Select(item => item.Id).ToArray();
        var qualityRows = await (from route in db.Set<Core.ManagedFiles.RecordingKeptRouteEntity>().AsNoTracking()
                                 join artifact in db.Set<ProviderDownloadArtifactEntity>().AsNoTracking() on route.SourceArtifactId equals artifact.Id
                                 where fileIds.Contains(route.ManagedFileId)
                                 orderby route.CreatedAt, route.CanonicalRecordingId
                                 select new
                                 {
                                     route.ManagedFileId,
                                     route.DisplayMetadataJson,
                                     artifact.Id,
                                     artifact.QualityCheckJson,
                                     artifact.ProviderId,
                                     artifact.SourceExternalTrackId,
                                     artifact.State
                                 }).ToArrayAsync(cancellationToken);
        var owner = (HttpContext.Items[AdminAuthSessionService.HttpContextSessionItemKey] as AdminAuthSession)?.AllstarrUserId;
        var session = HttpContext.Items[AdminAuthSessionService.HttpContextSessionItemKey] as AdminAuthSession;
        var backendType = session?.BackendType.Trim().ToLowerInvariant();
        var administrator = session is { IsAdministrator: true } && owner != null && await db.Users.AsNoTracking().AnyAsync(item =>
            item.Id == owner && item.Enabled && item.IsAdmin && item.BackendType == backendType &&
            item.BackendInstanceId == session.BackendInstanceId && item.BackendPrincipalId == session.UserId, cancellationToken);
        var importedFiles = await db.Set<Core.ManagedFiles.LegacyMediaAdoptionRecord>().AsNoTracking()
            .Where(item => fileIds.Contains(item.ManagedFileId)).Select(item => item.ManagedFileId).ToArrayAsync(cancellationToken);
        var prefix = $"keep:user:{owner:N}:";
        var keptFiles = owner == null ? [] : await db.ManagedFileReferences.AsNoTracking()
            .Where(item => item.ReleasedAt == null && item.ReferenceKey.StartsWith(prefix))
            .Select(item => item.ManagedFileId).ToArrayAsync(cancellationToken);
        return paths.ToDictionary(path => path, path =>
        {
            var file = managed.FirstOrDefault(item => PathComparer.Equals(Path.GetFullPath(item.CanonicalPath), path));
            var route = file?.IsManaged == true ? qualityRows.FirstOrDefault(item => item.ManagedFileId == file.Id) : null;
            var sourceKnown = route is { State: ProviderDownloadArtifactState.Verified or ProviderDownloadArtifactState.Placed } &&
                !string.IsNullOrWhiteSpace(route.ProviderId) && !string.IsNullOrWhiteSpace(route.SourceExternalTrackId);
            return new DownloadOwnership(
                mappings.FirstOrDefault(item => PathComparer.Equals(Path.GetFullPath(item.LocalPath), path)),
                file?.ReferenceCount, file?.Id, file != null && keptFiles.Contains(file.Id),
                AudioQualityCheckJobHandler.ReadCheck(qualityRows.FirstOrDefault(item => item.ManagedFileId == file?.Id)?.QualityCheckJson),
                qualityRows.FirstOrDefault(item => item.ManagedFileId == file?.Id)?.Id,
                route == null ? null : new(ReadKeptMetadata(route.DisplayMetadataJson),
                    sourceKnown ? route.ProviderId : null, sourceKnown ? route.SourceExternalTrackId : null),
                administrator && _placement != null && route != null && file is { IsManaged: true, OwnerUserId: null, SourceJobId: null } &&
                    file.RootId == _placement.RootId && file.ScopeKey == Core.ManagedFiles.ManagedFileScopeKey.Create(null, _placement.RootId) &&
                    file.TargetRootPath == Path.GetFullPath(_placement.RootPath) && !importedFiles.Contains(file.Id));
        }, PathComparer);
    }

    private static Core.ManagedFiles.KeptRecordingMetadata? ReadKeptMetadata(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return System.Text.Json.JsonSerializer.Deserialize<Core.ManagedFiles.KeptRecordingMetadata>(json); }
        catch (System.Text.Json.JsonException) { return null; }
    }

    private async Task<bool> RequiresCleanAsync(CancellationToken token)
    {
        if (_policies != null)
            return (HttpContext.Items[AdminAuthSessionService.HttpContextSessionItemKey] is AdminAuthSession { AllstarrUserId: { } owner }
                ? await _policies.ResolveForUserAsync(owner, token) : await _policies.ResolveAsync(token)).Preferences.ExplicitFilter == "CleanOnly";
        return HttpContext.GetProtocolExecutionContext()?.Policy?.Preferences.ExplicitFilter == "CleanOnly";
    }

    private static bool VerifiedClean(DownloadOwnership? ownership) => ownership?.Kept?.Metadata?.ExplicitContentLyrics is 0 or 3;

    private static string DisplayValue(string? preferred, string fallback) =>
        string.IsNullOrWhiteSpace(preferred) ? fallback : preferred;

    private async Task<DownloadOwnership?> FindOwnershipAsync(
        string path,
        CancellationToken cancellationToken)
    {
        var canonical = Path.GetFullPath(path);
        return (await LoadOwnershipAsync([canonical], cancellationToken)).GetValueOrDefault(canonical);
    }

    private static StringComparer PathComparer => OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;

    private (string? Provider, string? ExternalId) ParseProviderIdentity(string stem)
    {
        var match = ProviderSuffix.Match(stem);
        if (!match.Success) return (null, null);
        var reference = match.Groups["reference"].Value;
        var provider = _providerRegistry?.Providers
            .Select(item => item.Id)
            .OrderByDescending(item => item.Length)
            .FirstOrDefault(item => reference.StartsWith($"{item}-", StringComparison.OrdinalIgnoreCase));
        var separator = provider?.Length ?? reference.IndexOf('-');
        return separator > 0 && separator < reference.Length - 1
            ? (provider ?? reference[..separator].ToLowerInvariant(), reference[(separator + 1)..])
            : (null, null);
    }

    private static int? Positive(int value) => value > 0 ? value : null;

    private static string FormatSampleRate(int sampleRate) =>
        sampleRate % 1000 == 0 ? $"{sampleRate / 1000} kHz" : $"{sampleRate / 1000d:0.0} kHz";

    private bool TryResolveExistingFile(string storage, string requestedPath, out StorageRoot root, out string resolvedPath)
    {
        root = default!;
        resolvedPath = string.Empty;
        if (string.IsNullOrWhiteSpace(requestedPath)) return false;
        foreach (var candidateRoot in ResolveListRoots(storage))
        {
            if (!TryGetRelativeRequestPath(storage, candidateRoot, requestedPath, out var relativePath) ||
                !TryResolvePathUnderRoot(candidateRoot.Path, relativePath, out var candidatePath) ||
                !System.IO.File.Exists(candidatePath) ||
                !IsSupportedAudioFile(candidatePath)) continue;
            root = candidateRoot;
            resolvedPath = candidatePath;
            return true;
        }
        return false;
    }

    private bool IsSafeRequestedPath(string storage, string requestedPath) =>
        ResolveListRoots(storage).Any(root =>
            TryGetRelativeRequestPath(storage, root, requestedPath, out var relativePath) &&
            TryResolvePathUnderRoot(root.Path, relativePath, out _));

    private static bool TryGetRelativeRequestPath(
        string storage,
        StorageRoot root,
        string requestedPath,
        out string relativePath)
    {
        relativePath = requestedPath;
        if (!NormalizeStorage(storage).Equals("cache", StringComparison.Ordinal)) return true;

        var normalized = requestedPath.Replace('\\', '/');
        foreach (var prefix in new[] { "cache", "transcoded" })
        {
            if (!normalized.StartsWith($"{prefix}/", StringComparison.OrdinalIgnoreCase)) continue;
            if (!root.Key.Equals(prefix, StringComparison.OrdinalIgnoreCase)) return false;
            relativePath = normalized[(prefix.Length + 1)..];
            return relativePath.Length > 0;
        }
        return true;
    }

    private static bool TryResolvePathUnderRoot(string rootPath, string requestedPath, out string resolvedPath)
    {
        resolvedPath = string.Empty;
        try
        {
            var normalizedRoot = Path.GetFullPath(rootPath);
            var candidatePath = Path.GetFullPath(Path.Combine(normalizedRoot, requestedPath));
            if (!IsPathUnderRoot(candidatePath, normalizedRoot)) return false;
            resolvedPath = candidatePath;
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static bool IsPathUnderRoot(string candidatePath, string rootPath)
    {
        var normalizedRoot = Path.GetFullPath(rootPath);
        var normalizedRootWithSeparator = normalizedRoot.EndsWith(Path.DirectorySeparatorChar)
            ? normalizedRoot
            : normalizedRoot + Path.DirectorySeparatorChar;
        return Path.GetFullPath(candidatePath).StartsWith(normalizedRootWithSeparator, GetPathComparison());
    }

    private async Task<ProtocolExecutionContext> RequireKeepContextAsync(CancellationToken cancellationToken)
    {
        if (_kept == null || _protocolContexts == null ||
            HttpContext.Items[AdminAuthSessionService.HttpContextSessionItemKey] is not AdminAuthSession { IsAdministrator: true } session)
            throw new UnauthorizedAccessException();
        return await _protocolContexts.CreateAsync(session, HttpContext.TraceIdentifier, cancellationToken);
    }

    private void DeleteSidecar(string audioPath)
    {
        var sidecarPath = _keptLyricsSidecarService?.GetSidecarPath(audioPath) ?? Path.ChangeExtension(audioPath, ".lrc");
        if (System.IO.File.Exists(sidecarPath)) System.IO.File.Delete(sidecarPath);
    }

    private static void CleanEmptyDirectories(string? directory, string root)
    {
        while (directory != null &&
               !string.Equals(directory, root, GetPathComparison()) &&
               IsPathUnderRoot(directory, root))
        {
            if (!Directory.Exists(directory) || Directory.EnumerateFileSystemEntries(directory).Any()) break;
            Directory.Delete(directory);
            directory = Path.GetDirectoryName(directory);
        }
    }

    private static void CleanAllEmptyDirectories(string root)
    {
        if (!Directory.Exists(root)) return;
        foreach (var directory in Directory.GetDirectories(root, "*", SearchOption.AllDirectories).OrderByDescending(item => item.Length))
            if (!Directory.EnumerateFileSystemEntries(directory).Any()) Directory.Delete(directory);
    }

    private static StringComparison GetPathComparison() =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    private async Task<string> EnsureLyricsSidecarIfPossibleAsync(string audioFilePath, CancellationToken cancellationToken)
    {
        var sidecarPath = _keptLyricsSidecarService?.GetSidecarPath(audioFilePath) ?? Path.ChangeExtension(audioFilePath, ".lrc");
        if (System.IO.File.Exists(sidecarPath) || _keptLyricsSidecarService == null) return sidecarPath;
        var protocol = HttpContext.Items[ProtocolExecutionContextFactory.HttpContextItemKey] as ProtocolExecutionContext;
        if (protocol == null && _protocolContexts != null &&
            HttpContext.Items[AdminAuthSessionService.HttpContextSessionItemKey] is AdminAuthSession session)
            protocol = await _protocolContexts.CreateAsync(session, HttpContext.TraceIdentifier, cancellationToken);
        var generatedSidecar = await _keptLyricsSidecarService.EnsureSidecarAsync(audioFilePath,
            cancellationToken: cancellationToken, protocol: protocol);
        return generatedSidecar ?? sidecarPath;
    }

    private async Task<IActionResult> CreateSingleTrackArchiveAsync(string audioFilePath, string sidecarPath, string fileName)
    {
        var archiveStream = new MemoryStream();
        using (var archive = new System.IO.Compression.ZipArchive(archiveStream, System.IO.Compression.ZipArchiveMode.Create, true))
        {
            await AddFileToArchiveAsync(archive, audioFilePath, Path.GetFileName(audioFilePath), null);
            await AddFileToArchiveAsync(archive, sidecarPath, Path.GetFileName(sidecarPath), null);
        }
        archiveStream.Position = 0;
        return File(archiveStream, "application/zip", $"{Path.GetFileNameWithoutExtension(fileName)}.zip");
    }

    private static async Task AddFileToArchiveAsync(
        System.IO.Compression.ZipArchive archive,
        string filePath,
        string entryPath,
        HashSet<string>? addedEntries)
    {
        if (addedEntries != null && !addedEntries.Add(entryPath)) return;
        var entry = archive.CreateEntry(entryPath, System.IO.Compression.CompressionLevel.NoCompression);
        await using var entryStream = entry.Open();
        await using var fileStream = System.IO.File.OpenRead(filePath);
        await fileStream.CopyToAsync(entryStream);
    }

    private static bool IsSupportedAudioFile(string path) =>
        AudioExtensions.Contains(Path.GetExtension(path).ToLowerInvariant());

    private sealed record StorageRoot(string Key, string Path);

    private sealed record DownloadOwnership(
        Core.Downloads.DownloadedSongMappingEntity? Mapping,
        int? ReferenceCount,
        Guid? ManagedFileId,
        bool ExplicitlyKept,
        AudioQualityCheck? QualityCheck = null,
        Guid? QualityCheckArtifactId = null,
        KeptDownloadMetadata? Kept = null,
        bool CanDeleteKeptCopy = false);

    private sealed record KeptDownloadMetadata(Core.ManagedFiles.KeptRecordingMetadata? Metadata,
        string? Provider, string? ExternalId);

    private sealed record ManagedDownloadFile(
        string Path,
        string Storage,
        string Artist,
        string Album,
        string Title,
        string FileName,
        long Size,
        string SizeFormatted,
        DateTime LastModified,
        string Codec,
        int? BitrateKbps,
        int? SampleRateHz,
        int? BitDepth,
        int? Channels,
        long? DurationMilliseconds,
        string Quality,
        string? Provider,
        string? ExternalId,
        string? ArtworkUrl,
        DateTime LastAccessedAt,
        DateTime? ExpiresAt,
        string PublicationState,
        int? ReferenceCount,
        bool Removable,
        bool ExplicitlyKept,
        AudioQualityCheck? QualityCheck = null,
        Guid? QualityCheckArtifactId = null,
        bool CanDeleteKeptCopy = false)
    {
        public IReadOnlyList<DownloadKeeper> KeptBy { get; init; } = [];
        public DateTimeOffset? LastPlayedAt { get; init; }
    }

    private sealed record DownloadKeeper(string DisplayName, bool IsViewer, IReadOnlyList<string> Reasons);
}
