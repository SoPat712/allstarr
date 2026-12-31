using allstarr.Providers.Contracts;
using allstarr.Core.Matching;
using allstarr.Core.Protocols;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Enrichment;

/// <summary>What a service would send for one version: its sound, length and size, as far as they can be read from the start of it.</summary>
public sealed record SongVersionSound(string? Codec, int? BitDepth, int? SampleRate, int? Bitrate, double? DurationSeconds, long? Size);

// What the page shows about the library's file and the versions on offer before anything is fetched. Both are only read.
public sealed partial class SongReplacements
{
    private static readonly TimeSpan SoundWait = TimeSpan.FromSeconds(20);

    /// <summary>The file a library song has now.</summary>
    public async Task<SongReplacementFile> FileAsync(ProtocolExecutionContext context, Guid libraryTrackId, CancellationToken token)
    {
        Administrator(context);
        await using var db = await factory.CreateDbContextAsync(token);
        var stored = await LibraryTrackAccess.Query(db, context, await libraryAccess.ResolveAsync(context, token))
            .Where(item => item.Id == libraryTrackId).Select(item => new { item.FilePath }).SingleOrDefaultAsync(token)
            ?? throw new SongReplacementException("This song isn't in your library any more.", 404);
        var path = await fileLyrics.LocalPathAsync(stored.FilePath, token);
        return path != null && File.Exists(path) ? await DescribeAsync(path, null, token)
            : throw new SongReplacementException("Allstarr can't reach this song's file. Set up its music folder under Settings → Library first.");
    }

    /// <summary>
    /// The sound of one version, read from its first bytes. Null when its service doesn't say before it sent the whole
    /// song, takes too long, or when another copy would play in its place, which says nothing about this one.
    /// </summary>
    public async Task<SongVersionSound?> SoundAsync(ProtocolExecutionContext context, string providerId, string externalId, CancellationToken token)
    {
        Administrator(context);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token);
        limit.CancelAfter(SoundWait);
        try
        {
            var stream = await providers.OpenStreamAsync(context.Within(limit.Token) with { IsReadOnly = true, IsOriginalDownload = true },
                providerId, externalId, ProviderAudioQuality.HighResolution, null);
            if (stream == null) return null;
            using var response = stream.Response;
            if (!string.Equals(stream.ServingProviderId, providerId, StringComparison.OrdinalIgnoreCase) ||
                stream.ServingExternalId is { } serving && serving != externalId) return null;
            var media = stream.Lease.Media;
            var facts = stream.FileFacts;
            // A source that sends whole files answers without one when it is only asked, so there is nothing to tell yet.
            if (media.Codec == "unknown") return null;
            var size = facts.Measured?.Size ?? facts.Size ?? response.Content.Headers.ContentLength;
            return new(media.Codec, media.BitDepth, media.SampleRate, media.Bitrate, facts.Measured?.DurationSeconds, size is > 0 ? size : null);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return null; }
        catch (UnauthorizedAccessException) { return null; }
        catch (Exception error) when (error is ProtocolProviderUnavailableException or HttpRequestException or IOException or
            NotSupportedException or InvalidOperationException)
        {
            return null;
        }
    }
}
