using System.Diagnostics;
using System.Globalization;
using allstarr.Core.Matching;
using allstarr.Core.Playback;
using allstarr.Core.Protocols;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Music;

/// <summary>
/// Half a minute of a library song for the dashboard, so somebody can hear which file they are looking at. It is made in
/// memory from the listener's own library and isn't a play: nothing is recorded, scrobbled or stored.
/// </summary>
public sealed class LibrarySongClips(IDbContextFactory<AllstarrDbContext> factory, IBackendLibraryAccessResolver libraryAccess,
    LibraryFileSource files, MediaConversionGate conversions)
{
    public const string ContentType = "audio/mpeg";
    internal const int Seconds = 30;
    private static readonly TimeSpan Limit = TimeSpan.FromSeconds(30);

    /// <returns>The clip, or null when the listener can't open the song or its file can't be read right now.</returns>
    public async Task<byte[]?> OpenAsync(Guid listener, string itemId, CancellationToken token)
    {
        await using var db = await factory.CreateDbContextAsync(token);
        var access = await libraryAccess.ResolveUserAsync(listener, token);
        // Jellyfin writes one id with or without dashes.
        string[] ids = Guid.TryParse(itemId, out var parsed) ? [itemId, parsed.ToString("N"), parsed.ToString("D")] : [itemId];
        var track = await LibraryTrackAccess.Query(db, access).Where(item => ids.Contains(item.BackendItemId))
            .OrderByDescending(item => item.OwnerUserId == listener).ThenBy(item => item.Id).FirstOrDefaultAsync(token);
        if (track == null) return null;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(Limit);
        try
        {
            var (file, _) = await files.OpenAsync(track, access.Context!, limit.Token);
            using (file)
            {
                if (file == null) return null;
                using var place = await conversions.EnterWithinAsync(MediaConversionGate.PlaybackWait, limit.Token);
                return await CutAsync(file.Path, StartSeconds(track.DurationMilliseconds), limit.Token);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return null; }
        catch (IOException) { return null; }
    }

    /// <summary>A third into the song, where it is usually in full swing, and early enough to leave half a minute.</summary>
    internal static int StartSeconds(long? durationMilliseconds) =>
        durationMilliseconds is > Seconds * 1000L ? (int)Math.Min(durationMilliseconds.Value / 3000, durationMilliseconds.Value / 1000 - Seconds) : 0;

    private static async Task<byte[]?> CutAsync(string path, int start, CancellationToken token)
    {
        var command = new ProcessStartInfo("ffmpeg") { UseShellExecute = false, RedirectStandardError = true, RedirectStandardOutput = true, CreateNoWindow = true };
        foreach (var argument in new[] { "-v", "error", "-nostdin", "-nostats", "-threads", "1", "-protocol_whitelist", "file",
                     "-ss", start.ToString(CultureInfo.InvariantCulture), "-t", Seconds.ToString(CultureInfo.InvariantCulture), "-i", Path.GetFullPath(path),
                     "-map", "0:a:0", "-vn", "-sn", "-dn", "-map_metadata", "-1", "-map_chapters", "-1", "-threads", "1",
                     "-af", $"afade=t=in:d=0.2,afade=t=out:st={Seconds - 1}:d=1", "-ac", "2", "-ar", "44100", "-c:a", "libmp3lame", "-b:a", "192000",
                     "-f", "mp3", "pipe:1" })
            command.ArgumentList.Add(argument);
        using var process = Process.Start(command) ?? throw new IOException("The clip could not be made.");
        using var clip = new MemoryStream();
        var drained = process.StandardError.BaseStream.CopyToAsync(Stream.Null, CancellationToken.None);
        try
        {
            await process.StandardOutput.BaseStream.CopyToAsync(clip, token);
            await process.WaitForExitAsync(token);
        }
        catch (OperationCanceledException)
        {
            try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            await process.WaitForExitAsync(CancellationToken.None);
            throw;
        }
        finally { await drained; }
        return process.ExitCode == 0 && clip.Length > 0 ? clip.ToArray() : null;
    }
}
