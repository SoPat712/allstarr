using System.Text;
using System.Text.Json;
using allstarr.Core.ClientEvents;
using allstarr.Core.Configuration;
using allstarr.Core.Enrichment;
using allstarr.Core.Identity;
using allstarr.Core.Jobs;
using allstarr.Core.ManagedFiles;
using allstarr.Core.Protocols;
using allstarr.Core.Settings;
using allstarr.Core.Storage;
using allstarr.Models.Lyrics;
using allstarr.Models.Settings;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace allstarr.Core.Music;

/// <param name="Approved">Approved for a song without lyrics, rather than chosen in place of the ones it had.</param>
public sealed record ChosenLyricsFilePayload(string BackendItemId, string BackendPath, Guid RecordingId, string SourceId, string Lyrics,
    bool Approved = false);

/// <summary>Asks a Jellyfin server whether it holds lyrics for one of its songs, and hands it new ones in their place.</summary>
public sealed class JellyfinItemLyrics
{
    private readonly HttpClient _http;
    private readonly JellyfinSettings _settings;
    public JellyfinItemLyrics(IHttpClientFactory clients, IOptions<JellyfinSettings> settings)
        : this(clients.CreateClient(JellyfinLibraryRefresher.HttpClientName), settings.Value) { }
    public JellyfinItemLyrics(HttpClient http, JellyfinSettings settings) => (_http, _settings) = (http, settings);

    public async Task<bool> HasAsync(string itemId, CancellationToken token)
    {
        using var held = await SendAsync(new(HttpMethod.Get, Address(itemId)), token);
        if (held.StatusCode == System.Net.HttpStatusCode.NotFound) return false;
        held.EnsureSuccessStatusCode();
        return true;
    }

    public async Task ReplaceAsync(string itemId, string lyrics, CancellationToken token)
    {
        var synced = LyricsTiming.HasLineTimes(lyrics);
        var address = Address(itemId);
        // The server keeps one file per format. Timed lines replace the timed file it has; plain text would be kept
        // beside it, so what it has goes first.
        if (!synced)
        {
            using var removed = await SendAsync(new(HttpMethod.Delete, address), token);
            if (removed.StatusCode != System.Net.HttpStatusCode.NotFound) removed.EnsureSuccessStatusCode();
        }
        using var saved = await SendAsync(new(HttpMethod.Post, new Uri(address + (synced ? "?fileName=lyrics.lrc" : "?fileName=lyrics.txt")))
        {
            Content = new StringContent(lyrics, Encoding.UTF8, "text/plain")
        }, token);
        saved.EnsureSuccessStatusCode();
    }

    private Uri Address(string itemId)
    {
        if (string.IsNullOrWhiteSpace(_settings.ApiKey)) throw new BackendAccessMissingException();
        if (string.IsNullOrWhiteSpace(_settings.Url)) throw new HttpRequestException("Jellyfin lyrics are not available.");
        return new(new Uri(_settings.Url.TrimEnd('/') + "/"), $"Audio/{Uri.EscapeDataString(itemId)}/Lyrics");
    }

    private async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken token)
    {
        using (message)
        {
            message.Headers.TryAddWithoutValidation("Authorization",
                AuthHeaderHelper.CreateAuthHeader(_settings.ApiKey!, "Allstarr", "Server", "allstarr-server", AppVersion.Version));
            return await _http.SendAsync(message, token);
        }
    }
}

/// <summary>
/// Hands the media server the word-by-word lyrics an added song's file holds. It reads the line-by-line tag on its own
/// and would give its apps only those.
/// </summary>
public sealed class AddedSongLyrics(LibraryFileLyrics files, JellyfinItemLyrics jellyfin, ILogger<AddedSongLyrics> logger)
{
    public async Task HandOverAsync(string backendItemId, string? backendPath, CancellationToken token)
    {
        var local = await files.LocalPathAsync(backendPath, token);
        // A lyrics file beside the song is the media server's to read.
        if (local == null || LibraryFileLyrics.HasFileBeside(local)) return;
        try
        {
            var words = await Task.Run(() => File.Exists(local) ? TagLibManagedTagFileMutator.ReadWordLyrics(local) : null, token);
            if (string.IsNullOrWhiteSpace(words) || !LyricsTiming.HasWordTimes(words)) return;
            await jellyfin.ReplaceAsync(backendItemId, words, token);
        }
        // The song is added either way; its line-by-line lyrics stay.
        catch (Exception error) when (error is HttpRequestException or InvalidOperationException or IOException or UnauthorizedAccessException
            or TagLib.CorruptFileException or TagLib.UnsupportedFormatException)
        {
            logger.LogWarning("The media server did not take an added song's word-by-word lyrics ({ErrorType})", error.GetType().Name);
        }
    }
}

/// <summary>
/// Puts the lyrics version an administrator chose for a library song into the song's own file, in the tags an added
/// song gets, and hands the media server the same lines, so every listener and every other app gets that version.
/// Only when the household turned this on. Lyrics an administrator approves for a song without any take the same way,
/// whether it is on or not.
/// </summary>
public sealed class ChosenLyricsFiles(IDurableRuntimeSettings settings, IDbContextFactory<AllstarrDbContext> factory, DurableJobQueue queue,
    LibraryFileLyrics library, IManagedTagFileMutator mutator, IManagedFileOperations files, JellyfinItemLyrics jellyfin,
    StorageOptions storage, TimeProvider time, ILogger<ChosenLyricsFiles> logger, IClientEventChanges? events = null) : IDurableJobHandler
{
    public const string JobType = "lyrics.write-file";
    public const string SettingKey = "Lyrics:WriteChosenToFile";
    /// <summary>What a finished approval says when the song had lyrics of its own by then and nothing was written.</summary>
    public const string HasOwnLyrics = "lyrics_file_has_lyrics";
    string IDurableJobHandler.JobType => JobType;

    /// <summary>Whether a version this listener chooses for the song at this path would also go into its file.</summary>
    public async Task<bool> WritesAsync(ProtocolExecutionContext execution, string? backendPath) =>
        execution.Principal is { IsAdministrator: true } && !string.IsNullOrWhiteSpace(backendPath) &&
        (bool)(await settings.GetAsync(SettingKey, execution.CancellationToken)).Value &&
        await library.LocalPathAsync(backendPath, execution.CancellationToken) != null;

    public async Task RequestAsync(ProtocolExecutionContext execution, string backendItemId, string? backendPath, Guid recordingId,
        string sourceId, LyricsInfo lyrics, long? durationMs)
    {
        var token = execution.CancellationToken;
        // The library's own version is what the file holds already.
        if (execution.Principal is not { IsAdministrator: true } principal || string.IsNullOrWhiteSpace(backendPath) ||
            LyricsVersions.ProviderId(sourceId) == "backend" || !(bool)(await settings.GetAsync(SettingKey, token)).Value) return;
        var text = LyricsTiming.SidecarContent(lyrics, durationMs);
        // The choice stands without the file.
        if (!string.IsNullOrWhiteSpace(text)) await EnqueueAsync(execution, principal, new(backendItemId, backendPath, recordingId, sourceId, text));
    }

    /// <summary>
    /// Queues the lyrics an administrator approved for a library song without any. The approval is for this one song,
    /// so <see cref="SettingKey"/> doesn't come into it, and a song that has lyrics by the time they are written keeps
    /// its own. Null when these lyrics can't be queued.
    /// </summary>
    public Task<Guid?> ApproveAsync(ProtocolExecutionContext execution, LibraryTrackRecord song, string sourceId, string lyrics) =>
        execution.Principal is { IsAdministrator: true } principal && !string.IsNullOrWhiteSpace(lyrics)
            ? EnqueueAsync(execution, principal, new(song.BackendItemId, song.FilePath, song.CanonicalRecordingId ?? Guid.Empty, sourceId, lyrics, Approved: true))
            : throw new UnauthorizedAccessException("Only an administrator approves lyrics for a song file.");

    private async Task<Guid?> EnqueueAsync(ProtocolExecutionContext execution, AllstarrPrincipal principal, ChosenLyricsFilePayload payload)
    {
        try
        {
            return (await queue.EnqueueAsync(new DurableJobEnqueueRequest<ChosenLyricsFilePayload>(JobType, $"lyrics-file:{Guid.CreateVersion7():N}",
                payload, principal.UserId, CorrelationId: execution.CorrelationId), execution.CancellationToken)).JobId;
        }
        // Work that is queued may not look like it carries a password, and a lyric can.
        catch (Exception error) when (error is InvalidOperationException or ArgumentOutOfRangeException)
        {
            logger.LogWarning("Lyrics could not be queued for a song file ({ErrorType})", error.GetType().Name);
            return null;
        }
    }

    public async Task<DurableJobCompletion> ExecuteAsync(DurableJobExecutionContext context, CancellationToken cancellationToken)
    {
        ChosenLyricsFilePayload? payload;
        try { payload = context.Claim.Payload.Deserialize<ChosenLyricsFilePayload>(); } catch (JsonException) { payload = null; }
        if (payload == null || string.IsNullOrWhiteSpace(payload.BackendItemId) || string.IsNullOrWhiteSpace(payload.BackendPath) ||
            string.IsNullOrWhiteSpace(payload.Lyrics) || context.Claim.OwnerUserId is not { } owner)
            return DurableJobCompletion.Failure("lyrics_file_payload_invalid", "The lyrics file request is invalid.");
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(item => item.Id == owner && item.Enabled && item.IsAdmin, cancellationToken);
        if (user == null || !payload.Approved && !(bool)(await settings.GetAsync(SettingKey, cancellationToken)).Value)
            return DurableJobCompletion.Failure("lyrics_file_not_allowed", "Saving chosen lyrics to song files is off, or the listener is not an administrator.");
        var path = await library.LocalPathAsync(payload.BackendPath, cancellationToken);
        if (path == null)
            return DurableJobCompletion.Failure("lyrics_file_unreachable", "No music folder Allstarr knows holds this song's file.");

        bool hasOwn;
        string? kept;
        var serverHasLyrics = false;
        try
        {
            if (payload.Approved && user.BackendType == "jellyfin")
                try { serverHasLyrics = await jellyfin.HasAsync(payload.BackendItemId, cancellationToken); }
                catch (Exception error) when (error is HttpRequestException or InvalidOperationException)
                {
                    logger.LogWarning("The media server did not say whether a song has lyrics ({ErrorType})", error.GetType().Name);
                    // An earlier try may have written the file before the media server went away.
                    return Holds(path, payload) ? NotHandedOver()
                        : DurableJobCompletion.Retry("lyrics_file_server_away", "The media server could not be reached, so the song's file was left as it is.");
                }
            (hasOwn, kept) = await WriteAsync(path, payload, serverHasLyrics, cancellationToken);
        }
        catch (Exception error) when (error is UnauthorizedAccessException ||
            error is IOException && library.WriteProblem(path) == LibraryFileLyrics.ReadOnly)
        {
            logger.LogWarning("Allstarr may not write in the folder of a song ({ErrorType})", error.GetType().Name);
            return DurableJobCompletion.Failure("lyrics_file_read_only", "Allstarr is not allowed to write in the song's folder.");
        }
        catch (Exception error) when (error is TagLib.CorruptFileException or TagLib.UnsupportedFormatException or InvalidDataException)
        {
            logger.LogWarning("Chosen lyrics could not be written to a song file ({ErrorType})", error.GetType().Name);
            return DurableJobCompletion.Failure("lyrics_file_write_failed", "The song's file could not take the chosen lyrics.");
        }
        catch (IOException error)
        {
            logger.LogWarning("Chosen lyrics could not be written to a song file ({ErrorType})", error.GetType().Name);
            return DurableJobCompletion.Retry("lyrics_file_busy", "The song's file could not be rewritten just now.");
        }
        if (serverHasLyrics) await MarkAsync(db, user, payload.BackendItemId, cancellationToken);
        if (hasOwn)
            return new(DurableJobCompletionKind.Succeeded, HasOwnLyrics, "The song has its own lyrics by now, so nothing was written.");
        // An earlier try wrote the file, and the media server has read it since.
        if (serverHasLyrics) return DurableJobCompletion.Success();
        if (kept != null)
        {
            db.AuditEvents.Add(new AuditEventRecord
            {
                Id = Guid.CreateVersion7(),
                ActorUserId = user.Id,
                Category = "lyrics",
                Action = "file.written",
                Outcome = "succeeded",
                SubjectType = "library-item",
                SubjectId = payload.BackendItemId,
                CorrelationId = context.Claim.CorrelationId,
                DetailsJson = JsonSerializer.Serialize(new { canonicalRecordingId = payload.RecordingId, sourceId = payload.SourceId, previous = kept }),
                CreatedAt = time.GetUtcNow()
            });
            await db.SaveChangesAsync(cancellationToken);
        }
        if (user.BackendType == "jellyfin")
        {
            // Word times where the version has them: the media server passes them on to its own apps.
            try { await jellyfin.ReplaceAsync(payload.BackendItemId, Tags(payload.Lyrics) is var tags && tags["wordlyrics"].Length > 0 ? tags["wordlyrics"] : tags["lyrics"], cancellationToken); }
            catch (Exception error) when (error is HttpRequestException or InvalidOperationException)
            {
                logger.LogWarning("The media server did not take the chosen lyrics ({ErrorType})", error.GetType().Name);
                return NotHandedOver();
            }
            await MarkAsync(db, user, payload.BackendItemId, cancellationToken);
        }
        if (events != null && payload.RecordingId != Guid.Empty) await events.LyricsAsync(payload.RecordingId, null);
        return DurableJobCompletion.Success();
    }

    private static DurableJobCompletion NotHandedOver() =>
        DurableJobCompletion.Retry("lyrics_file_server_unavailable", "The file holds the chosen lyrics; the media server has not taken them yet.");

    // The index knows the song has lyrics now, without waiting for the next library scan to say so.
    private static Task MarkAsync(AllstarrDbContext db, UserRecord user, string itemId, CancellationToken token) =>
        db.LibraryTracks.Where(track => track.Protocol == user.BackendType && track.BackendInstanceId == user.BackendInstanceId &&
            track.BackendItemId == itemId).ExecuteUpdateAsync(update => update.SetProperty(track => track.HasLyrics, true), token);

    internal static Dictionary<string, string> Tags(string lyrics) => new()
    {
        // As an added song has them: line times in the tag everything reads, word times in a tag of their own.
        ["lyrics"] = LyricsTiming.TagContent(lyrics),
        ["wordlyrics"] = LyricsTiming.HasWordTimes(lyrics) ? lyrics : ""
    };

    // Lyrics approved from the song's own file are in it as they are, which may be without the tag added songs also get.
    private bool Holds(string path, ChosenLyricsFilePayload payload) => File.Exists(path) && (mutator.Matches(path, Tags(payload.Lyrics)) ||
        payload.Approved && TagLibManagedTagFileMutator.ReadLyrics(path) == payload.Lyrics);

    // Whether the song has lyrics of its own that an approval must not replace, and otherwise where the ones the file
    // held before were kept: "" when it held none, null when it already holds these.
    private async Task<(bool HasOwn, string? Kept)> WriteAsync(string path, ChosenLyricsFilePayload payload, bool serverHasLyrics, CancellationToken token)
    {
        var file = new FileInfo(path);
        if (!file.Exists) throw new FileNotFoundException("The song's file is gone.");
        if (Holds(path, payload)) return (false, null);
        // Approved for a song without lyrics: one that got some since keeps them, wherever they are.
        bool HasOwn() => payload.Approved && (serverHasLyrics || LibraryFileLyrics.HasFileBeside(path) ||
            TagLibManagedTagFileMutator.ReadLyrics(path) != null);
        if (HasOwn()) return (true, null);
        var tags = Tags(payload.Lyrics);
        var (length, modified) = (file.Length, file.LastWriteTimeUtc);
        var kept = await KeepPreviousAsync(path, payload, token);
        // The changed copy takes the file's place in one step, so a reader never meets a half-written song. Its name
        // is not a song's, so a library scan passing by leaves it alone.
        var type = "taglib/" + file.Extension.TrimStart('.').ToLowerInvariant();
        var staging = WorkingCopyNames.For(path, $".{Guid.NewGuid():N}.partial", prefix: ".");
        try
        {
            await files.CopyAsync(path, staging, token);
            using (var audio = TagLib.File.Create(staging, type, TagLib.ReadStyle.Average))
            {
                TagLibManagedTagFileMutator.ApplyTags(audio.Tag, tags);
                audio.Save();
            }
            using (var written = new FileStream(staging, FileMode.Open, FileAccess.ReadWrite)) written.Flush(flushToDisk: true);
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(staging, File.GetUnixFileMode(path));
                if (LibraryFileOwner.TryOwner(path, out var owner)) _ = LibraryFileOwner.LChown(staging, owner.User, owner.Group);
            }
            token.ThrowIfCancellationRequested();
            // Asked once more now that the copy is ready: some tag editors leave a file's size and time as they were.
            if (HasOwn()) return (true, null);
            file.Refresh();
            if (!file.Exists || file.Length != length || file.LastWriteTimeUtc != modified)
                throw new IOException("The song's file changed while its lyrics were being written.");
            File.Move(staging, path, overwrite: true);
            return (false, kept);
        }
        finally
        {
            if (File.Exists(staging)) File.Delete(staging);
        }
    }

    private async Task<string> KeepPreviousAsync(string path, ChosenLyricsFilePayload payload, CancellationToken token)
    {
        string? lines;
        using (var audio = TagLib.File.Create(path, TagLib.ReadStyle.PictureLazy)) lines = audio.Tag.Lyrics;
        var words = TagLibManagedTagFileMutator.ReadWordLyrics(path);
        if (string.IsNullOrEmpty(lines) && string.IsNullOrEmpty(words)) return "";
        var directory = Path.Combine(Path.GetFullPath(storage.DataDirectory), "replaced-lyrics");
        Directory.CreateDirectory(directory);
        var name = $"{time.GetUtcNow():yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.json";
        await File.WriteAllTextAsync(Path.Combine(directory, name), JsonSerializer.Serialize(new
        {
            path,
            backendItemId = payload.BackendItemId,
            replacedBy = payload.SourceId,
            lyrics = lines,
            wordLyrics = words
        }), token);
        return name;
    }
}
