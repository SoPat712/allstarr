using System.Text;
using allstarr.Providers.Contracts;
using allstarr.Core.ManagedFiles;
using allstarr.Core.Protocols;
using allstarr.Core.Music;
using allstarr.Core.Storage;
using allstarr.Models.Domain;
using allstarr.Models.Lyrics;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.Downloads;

public sealed record KeptLyricsIdentity(string ProviderId, string ExternalId);

public interface IKeptLyricsReader
{
    Task<LyricsInfo?> ReadHouseholdAsync(ProtocolExecutionContext context, Song song,
        IReadOnlyList<KeptLyricsIdentity> identities);

    Task<LyricsInfo?> ReadAsync(
        ProtocolExecutionContext context,
        Song song,
        IReadOnlyList<KeptLyricsIdentity> identities);
}

public sealed class KeptLyricsReader(
    IDbContextFactory<AllstarrDbContext> factory,
    IConfiguration configuration,
    RecordingKeptFiles? keptFiles = null) : IKeptLyricsReader
{
    private const int MaximumLyricsBytes = 2 * 1024 * 1024;

    internal static async Task<LyricsInfo?> ReadStoredSidecarAsync(Song song, string audioPath, CancellationToken token)
    {
        var text = await ReadKeptSidecarAsync(audioPath, token);
        return text == null ? null : ParseCandidate(song, text, token, out _);
    }

    public Task<LyricsInfo?> ReadHouseholdAsync(ProtocolExecutionContext context, Song song,
        IReadOnlyList<KeptLyricsIdentity> identities) => ReadCoreAsync(context, song, identities, householdOnly: true);

    public Task<LyricsInfo?> ReadAsync(
        ProtocolExecutionContext context,
        Song song,
        IReadOnlyList<KeptLyricsIdentity> identities) => ReadCoreAsync(context, song, identities, householdOnly: false);

    private async Task<LyricsInfo?> ReadCoreAsync(ProtocolExecutionContext context, Song song,
        IReadOnlyList<KeptLyricsIdentity> identities, bool householdOnly)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(song);
        ArgumentNullException.ThrowIfNull(identities);

        var cancellationToken = context.CancellationToken;
        cancellationToken.ThrowIfCancellationRequested();

        var principal = context.Principal;
        var actor = context.Actor;
        if (principal == null || actor?.UserId is not { } listenerId || listenerId == Guid.Empty)
            return null;

        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var user = await db.Users.AsNoTracking().SingleOrDefaultAsync(item =>
            item.Id == listenerId &&
            item.Enabled &&
            item.BackendType == principal.BackendType &&
            item.BackendInstanceId == principal.BackendInstanceId &&
            item.BackendPrincipalId == principal.BackendPrincipalId,
            cancellationToken);
        if (user == null)
            return null;

        var roots = GetAllowedRoots(configuration);
        LyricsInfo? plainFallback = null;

        // The song's own recording comes first: its kept file is known even when no source id is given any more. All ids are
        // looked up together, since a library song has six or more and few of them lead anywhere.
        var recordingItem = song.CanonicalRecordingId is { } canonical && canonical != Guid.Empty ? canonical.ToString("D") : null;
        var sources = identities.Where(identity => identity != null && !string.IsNullOrWhiteSpace(identity.ProviderId) &&
            !string.IsNullOrWhiteSpace(identity.ExternalId)).Select(identity => (Identity: identity, ItemId: ItemId(identity))).ToArray();
        IReadOnlyDictionary<string, Guid> recordings = keptFiles == null ? new Dictionary<string, Guid>() : await keptFiles.ResolveForLyricsAsync(actor,
            sources.Select(source => source.ItemId).Prepend(recordingItem).OfType<string>().ToArray(), cancellationToken);
        var read = new HashSet<Guid>();

        async Task<(LyricsInfo? Lyrics, bool Timed)> ReadKeptAsync(string? itemId)
        {
            // Two ids of one recording lead to the same file.
            if (itemId == null || !recordings.TryGetValue(itemId, out var recording) || !read.Add(recording) ||
                await keptFiles!.FindForLyricsAsync(recording, cancellationToken) is not { } kept ||
                await ReadKeptSidecarAsync(kept, cancellationToken) is not { } text) return default;
            return (ParseCandidate(song, text, cancellationToken, out var timed), timed);
        }

        var (lyrics, isTimed) = await ReadKeptAsync(recordingItem);
        if (isTimed) return lyrics;
        plainFallback = lyrics;

        var providers = sources.Select(source => source.Identity.ProviderId).Distinct(StringComparer.Ordinal).ToArray();
        var externalIds = sources.Select(source => source.Identity.ExternalId).Distinct(StringComparer.Ordinal).ToArray();
        var downloads = sources.Length == 0 ? null : (await db.DownloadedSongMappings.AsNoTracking()
            .Where(item => providers.Contains(item.ProviderId) && externalIds.Contains(item.ExternalId))
            .OrderBy(item => item.AudioQuality).ThenBy(item => item.Id).ToListAsync(cancellationToken))
            .ToLookup(item => (item.ProviderId, item.ExternalId));

        foreach (var (identity, itemId) in sources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            (lyrics, isTimed) = await ReadKeptAsync(itemId);
            if (isTimed) return lyrics;
            plainFallback ??= lyrics;

            foreach (var mapping in downloads![(identity.ProviderId, identity.ExternalId)])
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!await IsMappingAllowedAsync(db, mapping, identity.ProviderId, listenerId, householdOnly, cancellationToken) ||
                    !TryGetSafePath(mapping.LocalPath, roots, out var audioPath))
                    continue;

                var sidecarPath = SidecarPath(audioPath);
                if (!TryGetSafePath(sidecarPath, roots, out _) ||
                    !File.Exists(audioPath) ||
                    !File.Exists(sidecarPath))
                    continue;

                var managedFiles = await db.ManagedFiles
                    .AsNoTracking()
                    .Where(item => item.CanonicalPath == audioPath)
                    .ToListAsync(cancellationToken);
                if (managedFiles.Any(item =>
                        item.RemovedAt != null ||
                        !item.IsManaged ||
                        item.OwnerUserId != null && (householdOnly || item.OwnerUserId != listenerId)))
                    continue;

                var text = await ReadSidecarAsync(sidecarPath, cancellationToken);
                if (text == null)
                    continue;

                cancellationToken.ThrowIfCancellationRequested();
                var candidate = ParseCandidate(song, text, cancellationToken, out var timed);
                if (timed) return candidate;
                if (candidate != null) plainFallback ??= candidate;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        return plainFallback;
    }

    private static string? ItemId(KeptLyricsIdentity identity)
    {
        try
        {
            var source = new ProviderExternalResourceId(identity.ProviderId, ProviderResourceKind.Track, identity.ExternalId);
            return $"ext-{source.ProviderId}-song-{source.Value}";
        }
        catch (ArgumentException) { return null; }
    }

    private static LyricsInfo? ParseCandidate(Song song, string text, CancellationToken cancellationToken, out bool timed)
    {
        if (LyricsTiming.IsTimedText(text))
        {
            var lyrics = CreateLyrics(song, text, synced: true);
            lyrics.TimedLines = LyricsTiming.ReadLines(lyrics);
            cancellationToken.ThrowIfCancellationRequested();
            timed = lyrics.TimedLines is { Count: > 0 };
            if (timed) lyrics.SyncedLyrics = LyricsTiming.SidecarContent(lyrics);
            return timed ? lyrics : null;
        }
        var parsed = MusicLyrics.ParseSyncedLines(text);
        cancellationToken.ThrowIfCancellationRequested();
        if (parsed.Any(item => !string.IsNullOrWhiteSpace(item.Text)))
        {
            timed = true;
            return CreateLyrics(song, text, synced: true);
        }

        var plain = PlainText(text);
        if (parsed.Count != 0 || string.IsNullOrWhiteSpace(plain))
        {
            timed = false;
            return null;
        }

        timed = false;
        return CreateLyrics(song, plain, synced: false);
    }

    private static Task<string?> ReadKeptSidecarAsync(KeptRecordingFile kept, CancellationToken cancellationToken) =>
        ReadKeptSidecarAsync(kept.Path, cancellationToken);

    private static async Task<string?> ReadKeptSidecarAsync(string path, CancellationToken cancellationToken)
    {
        if (!TryGetTrustedKeptPath(path, out var audioPath) || !File.Exists(audioPath))
            return null;

        var sidecarCandidate = SidecarPath(audioPath);
        if (!TryGetTrustedKeptPath(sidecarCandidate, out var sidecarPath) || !File.Exists(sidecarPath))
            return null;

        return await ReadSidecarAsync(sidecarPath, cancellationToken);
    }

    private static string SidecarPath(string audioPath)
    {
        var lrc = Path.ChangeExtension(audioPath, ".lrc");
        return File.Exists(lrc) ? lrc : Path.ChangeExtension(audioPath, ".ttml");
    }

    private static bool TryGetTrustedKeptPath(string? path, out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(path) || ContainsTraversal(path))
            return false;

        try
        {
            fullPath = Path.GetFullPath(path);
            if (string.IsNullOrEmpty(Path.GetFileName(fullPath)) || HasLinkInPath(fullPath))
            {
                fullPath = string.Empty;
                return false;
            }

            return true;
        }
        catch (Exception exception) when (
            exception is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            fullPath = string.Empty;
            return false;
        }
    }

    private static IReadOnlyList<string> GetAllowedRoots(IConfiguration configuration)
    {
        var downloadRoot = Path.GetFullPath(configuration["Library:DownloadPath"] ?? "./downloads");
        return
        [
            Path.GetFullPath(Path.Combine(downloadRoot, "permanent")),
            Path.GetFullPath(Path.Combine(downloadRoot, "kept"))
        ];
    }

    private static async Task<bool> IsMappingAllowedAsync(
        AllstarrDbContext db,
        DownloadedSongMappingEntity mapping,
        string providerId,
        Guid listenerId,
        bool householdOnly,
        CancellationToken cancellationToken)
    {
        if (!DownloadedSongMappingScope.TryResolve(mapping, out var scope)) return false;
        if (mapping.ProviderAccountId is not { } accountId) return true;
        if (accountId == Guid.Empty) return false;

        var account = await db.ProviderAccounts.AsNoTracking().SingleOrDefaultAsync(item =>
            item.Id == accountId && item.ProviderId == providerId,
            cancellationToken);
        return account is { Enabled: true } &&
               (scope.Representation != DownloadedSongRepresentation.Original || scope.SourceAccountRevision == account.Revision) &&
               (account.OwnerUserId == null || !householdOnly && account.OwnerUserId == listenerId);
    }

    private static bool TryGetSafePath(
        string? path,
        IReadOnlyList<string> roots,
        out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(path) || ContainsTraversal(path))
            return false;

        try
        {
            fullPath = Path.GetFullPath(path);
            var candidate = fullPath;
            var comparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;
            if (!roots.Any(root => IsPathUnderRoot(candidate, root, comparison)) ||
                HasLinkInPath(fullPath))
            {
                fullPath = string.Empty;
                return false;
            }

            return true;
        }
        catch (Exception exception) when (
            exception is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            fullPath = string.Empty;
            return false;
        }
    }

    private static bool ContainsTraversal(string path) =>
        path.Split(
                [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                StringSplitOptions.RemoveEmptyEntries)
            .Any(segment => segment is "." or "..");

    private static bool IsPathUnderRoot(
        string candidate,
        string root,
        StringComparison comparison)
    {
        var normalizedRoot = Path.GetFullPath(root);
        if (string.Equals(candidate, normalizedRoot, comparison))
            return false;
        var separator = normalizedRoot.EndsWith(Path.DirectorySeparatorChar)
            ? normalizedRoot
            : normalizedRoot + Path.DirectorySeparatorChar;
        return candidate.StartsWith(separator, comparison);
    }

    private static bool HasLinkInPath(string path)
    {
        try
        {
            var fullPath = Path.GetFullPath(path);
            var root = Path.GetPathRoot(fullPath);
            if (string.IsNullOrEmpty(root))
                return true;

            var current = root;
            var remainder = fullPath[root.Length..];
            foreach (var segment in remainder.Split(
                         [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                         StringSplitOptions.RemoveEmptyEntries))
            {
                current = Path.Combine(current, segment);
                var info = Directory.Exists(current)
                    ? (FileSystemInfo)new DirectoryInfo(current)
                    : new FileInfo(current);
                if (info.LinkTarget != null ||
                    info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    return true;
            }

            return false;
        }
        catch (Exception exception) when (
            exception is ArgumentException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return true;
        }
    }

    private static async Task<string?> ReadSidecarAsync(
        string path,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > MaximumLyricsBytes)
                return null;

            // Size the buffer from the file (already capped above); one extra byte detects growth.
            var bytes = new byte[checked((int)info.Length + 1)];
            var length = 0;
            await using (var stream = new FileStream(
                             path,
                             new FileStreamOptions
                             {
                                 Mode = FileMode.Open,
                                 Access = FileAccess.Read,
                                 Share = FileShare.Read,
                                 BufferSize = 81920,
                                 Options = FileOptions.Asynchronous | FileOptions.SequentialScan
                             }))
            {
                while (length < bytes.Length)
                {
                    var read = await stream.ReadAsync(bytes.AsMemory(length), cancellationToken);
                    if (read == 0)
                        break;
                    length += read;
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (length > MaximumLyricsBytes || length > info.Length)
                return null;

            var text = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true)
                .GetString(bytes, 0, length);
            return text.Length > 0 && text[0] == '\uFEFF' ? text[1..] : text;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
        catch (Exception exception) when (
            exception is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null;
        }
    }

    private static string PlainText(string text) => string.Join('\n', text
        .Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n')
        .Where(line => !IsMetadataTag(line.Trim()))).Trim();

    private static bool IsMetadataTag(string value)
    {
        if (!value.StartsWith("[", StringComparison.Ordinal) ||
            !value.EndsWith("]", StringComparison.Ordinal))
            return false;
        var separator = value.IndexOf(':');
        if (separator <= 1)
            return false;
        var key = value[1..separator].Trim().ToLowerInvariant();
        return key is "ar" or "al" or "ti" or "by" or "offset" or "re" or "ve" or
            "length" or "id" or "la" or "au" or "tool";
    }

    private static LyricsInfo CreateLyrics(Song song, string text, bool synced)
    {
        var duration = song.Duration.GetValueOrDefault();
        if (!song.Duration.HasValue && song.PreciseDuration is { } precise && precise > TimeSpan.Zero)
            duration = (int)Math.Min(int.MaxValue, Math.Round(precise.TotalSeconds, MidpointRounding.AwayFromZero));

        var result = new LyricsInfo
        {
            TrackName = song.Title,
            ArtistName = song.Artist,
            AlbumName = song.Album,
            Duration = Math.Max(0, duration),
            Source = "kept"
        };
        if (synced)
            result.SyncedLyrics = text;
        else
            result.PlainLyrics = text;
        return result;
    }
}
