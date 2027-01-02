using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using allstarr.Core.Identity;
using allstarr.Core.Playlists.Targets;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using allstarr.Models.Settings;
using Microsoft.Extensions.Options;

namespace allstarr.Core.Music;

/// <summary>Where a library song's file can be read. Disposing removes a copy that was fetched for it.</summary>
public sealed record LibraryFileCopy(string Path, bool Temporary) : IDisposable
{
    public void Dispose()
    {
        if (!Temporary) return;
        try { File.Delete(Path); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
    }
}

/// <summary>
/// Reads a library song's own file and never writes to it: from the music folder where Allstarr has it mounted, else the
/// original bytes from the media server. Callers have already checked that the listener may open the song. A Subsonic
/// server is asked with that listener's own stored sign-in, Jellyfin with the server's access as other background reads are.
/// </summary>
public sealed class LibraryFileSource(LibraryFileLyrics folders, IHttpClientFactory clients, IOptions<JellyfinSettings> jellyfin,
    IOptions<SubsonicSettings> subsonic, IBackendPlaylistAuthenticationResolver authentication, StorageOptions storage,
    ILogger<LibraryFileSource>? logger = null)
{
    public const string HttpClientName = "LibraryFileSource";
    internal const long MaximumFetched = 1024L * 1024 * 1024;
    private const long KeepFree = 512L * 1024 * 1024;
    private static readonly TimeSpan AnswerLimit = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan FetchLimit = TimeSpan.FromMinutes(15);

    // Beside the other large temporary files: the system's temporary folder is often a small one in memory.
    private readonly string workspace = Path.Combine(Path.GetFullPath(storage.DataDirectory), "cache", "file-checks");

    /// <summary>The largest file that is fetched from the media server; a mounted one is read in place, whatever its size.</summary>
    internal long MaximumBytes { get; init; } = MaximumFetched;
    internal Func<string, long> FreeBytes { get; init; } = folder => new DriveInfo(folder).AvailableFreeSpace;

    /// <summary>
    /// Names the file's bytes, so a changed file reads as another one: its size with its modification time, which a
    /// mounted file and a media server that sends one agree on, else with the server's own version or the date the
    /// library lists. The size is left empty when the server doesn't say. Null when Allstarr can't reach the file either way.
    /// </summary>
    public async Task<string?> VersionAsync(LibraryTrackRecord track, ProtocolExecutionContext context, CancellationToken token)
    {
        if (await MountedAsync(track, token) is { } file) return Named(file.Length, "m", Seconds(file.LastWriteTimeUtc));
        try
        {
            using var answer = CancellationTokenSource.CreateLinkedTokenSource(token);
            answer.CancelAfter(AnswerLimit);
            // One byte is enough to be told the size and the version.
            using var response = await RequestAsync(track, context, new RangeHeaderValue(0, 0), answer.Token);
            if (response == null) return null;
            var length = response.Content.Headers.ContentRange?.Length ?? WholeLength(response);
            if (length <= 0) return null;
            return response.Content.Headers.LastModified is { } modified ? Named(length, "m", Seconds(modified.UtcDateTime))
                : response.Headers.ETag is { } tag ? Named(length, "e", Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(tag.Tag)))[..32])
                : Named(length, "l", Seconds(track.SourceModifiedAt.UtcDateTime));
        }
        catch (Exception error) when (Unreachable(error, token)) { return null; }
    }

    /// <summary>
    /// The whole file, or none: it can't be had right now, or it is too large to fetch. A fetched copy is complete or it
    /// is not returned.
    /// </summary>
    public async Task<(LibraryFileCopy? File, bool TooLarge)> OpenAsync(LibraryTrackRecord track, ProtocolExecutionContext context, CancellationToken token)
    {
        if (await MountedAsync(track, token) is { } mounted) return (new(mounted.FullName, false), false);
        var copy = new LibraryFileCopy(Path.Combine(workspace, Guid.NewGuid().ToString("N") + ".audio"), true);
        var complete = false;
        using var fetch = CancellationTokenSource.CreateLinkedTokenSource(token);
        fetch.CancelAfter(FetchLimit);
        try
        {
            Prepare();
            using var response = await RequestAsync(track, context, null, fetch.Token);
            if (response == null || response.StatusCode != System.Net.HttpStatusCode.OK) return default;
            var length = WholeLength(response);
            // A copy that stopped part-way would look like a damaged song. Without a size only a body sent in chunks
            // marks its own end; one that just closes the connection could have been cut anywhere.
            if (length <= 0 || length == null && response.Headers.TransferEncodingChunked != true) return default;
            if (length > MaximumBytes) return (null, true);
            if (AlmostFull(length ?? 0)) return default;
            long fetched = 0;
            await using (var source = await response.Content.ReadAsStreamAsync(fetch.Token))
            await using (var file = new FileStream(copy.Path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 0, FileOptions.Asynchronous))
            {
                var block = new byte[128 * 1024];
                int read;
                while ((read = await source.ReadAsync(block, fetch.Token)) > 0)
                {
                    // The stated size can be missing or wrong, and the database shares this disk with whatever else fills it.
                    if ((fetched += read) > MaximumBytes) return (null, true);
                    if (AlmostFull(read)) return default;
                    await file.WriteAsync(block.AsMemory(0, read), fetch.Token);
                }
            }
            complete = fetched > 0 && (length == null || fetched == length);
            return complete ? (copy, false) : default;
        }
        catch (Exception error) when (Unreachable(error, token)) { return default; }
        finally
        {
            if (!complete) copy.Dispose();
        }
    }

    /// <summary>
    /// Whether the media server can open the song's file, which Allstarr may read from its folder even when the server can't.
    /// Null when the server doesn't say, because it can't be reached or doesn't have the song any more.
    /// </summary>
    public async Task<bool?> ServerOpensAsync(LibraryTrackRecord track, CancellationToken token)
    {
        try
        {
            using var request = Jellyfin(track);
            if (request == null) return null;
            request.Headers.Range = new RangeHeaderValue(0, 0);
            using var answer = CancellationTokenSource.CreateLinkedTokenSource(token);
            answer.CancelAfter(AnswerLimit);
            using var response = await clients.CreateClient(HttpClientName).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, answer.Token);
            return response.IsSuccessStatusCode ? true : response.StatusCode == System.Net.HttpStatusCode.InternalServerError ? false : null;
        }
        catch (Exception error) when (Unreachable(error, token)) { return null; }
    }

    private async Task<FileInfo?> MountedAsync(LibraryTrackRecord track, CancellationToken token)
    {
        try
        {
            return await folders.LocalPathAsync(track.FilePath, token) is { } path && new FileInfo(path) is { Exists: true, Length: > 0 } file ? file : null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    private async Task<HttpResponseMessage?> RequestAsync(LibraryTrackRecord track, ProtocolExecutionContext context, RangeHeaderValue? range,
        CancellationToken token)
    {
        using var request = context.Protocol == ProtocolKind.Jellyfin ? Jellyfin(track) : await SubsonicAsync(track, context, token);
        if (request == null) return null;
        request.Headers.Range = range;
        var response = await clients.CreateClient(HttpClientName).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token);
        // Both servers can answer 200 with a message instead of the file.
        if (response.IsSuccessStatusCode && response.Content.Headers.ContentType?.MediaType is { } type &&
            (type.StartsWith("audio/", StringComparison.OrdinalIgnoreCase) || type.StartsWith("video/", StringComparison.OrdinalIgnoreCase) ||
             type.Equals("application/octet-stream", StringComparison.OrdinalIgnoreCase) || type.Equals("application/ogg", StringComparison.OrdinalIgnoreCase)))
            return response;
        response.Dispose();
        return null;
    }

    private HttpRequestMessage? Jellyfin(LibraryTrackRecord track)
    {
        var settings = jellyfin.Value;
        if (string.IsNullOrWhiteSpace(settings.Url) || string.IsNullOrWhiteSpace(settings.ApiKey)) return null;
        var request = new HttpRequestMessage(HttpMethod.Get, Address(settings.Url, $"Items/{Uri.EscapeDataString(track.BackendItemId)}/File"));
        request.Headers.TryAddWithoutValidation("Authorization",
            AuthHeaderHelper.CreateAuthHeader(settings.ApiKey, "Allstarr", "Server", "allstarr-server", AppVersion.Version));
        return request;
    }

    private async Task<HttpRequestMessage?> SubsonicAsync(LibraryTrackRecord track, ProtocolExecutionContext context, CancellationToken token)
    {
        if (context.Protocol != ProtocolKind.Subsonic || string.IsNullOrWhiteSpace(subsonic.Value.Url)) return null;
        var access = await authentication.ResolveAsync(new(context.BackendInstanceId, context.VerifiedBackendPrincipalId), token);
        // "download" is the one call that promises the original bytes.
        var request = new HttpRequestMessage(HttpMethod.Post, Address(subsonic.Value.Url, "rest/download.view"))
        { Content = new FormUrlEncodedContent([.. access.FormParameters, new("id", track.BackendItemId)]) };
        foreach (var header in access.Headers) request.Headers.TryAddWithoutValidation(header.Key, header.Value);
        return request;
    }

    private bool AlmostFull(long next)
    {
        if (FreeBytes(workspace) - next >= KeepFree) return false;
        logger?.LogInformation("A library file was not checked: a copy would leave the data folder's disk under {KeepFreeMb} MB free", KeepFree / 1024 / 1024);
        return true;
    }

    // One file is checked at a time, so a copy already here was left by a stop in the middle of a check.
    private void Prepare()
    {
        Directory.CreateDirectory(workspace);
        foreach (var left in Directory.EnumerateFiles(workspace, "*.audio")) new LibraryFileCopy(left, true).Dispose();
    }

    private static bool Unreachable(Exception error, CancellationToken token) => !token.IsCancellationRequested &&
        error is HttpRequestException or IOException or OperationCanceledException or UnauthorizedAccessException or KeyNotFoundException
            or InvalidOperationException or CryptographicException or System.Text.Json.JsonException;

    private static long? WholeLength(HttpResponseMessage response) =>
        response.StatusCode == System.Net.HttpStatusCode.OK ? response.Content.Headers.ContentLength : null;

    private static Uri Address(string server, string path) => new(new Uri(server.TrimEnd('/') + "/"), path);
    private static string Named(long? length, string kind, object version) => $"{length}:{kind}:{version}";
    private static long Seconds(DateTime moment) => new DateTimeOffset(DateTime.SpecifyKind(moment, DateTimeKind.Utc)).ToUnixTimeSeconds();
}
