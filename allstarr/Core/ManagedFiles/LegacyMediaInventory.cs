using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using allstarr.Providers.Contracts;
using allstarr.Core.Configuration;
using allstarr.Core.Storage;
using Microsoft.EntityFrameworkCore;

namespace allstarr.Core.ManagedFiles;

internal enum LegacyMediaEntryKind { Folder, Audio, Other, Skipped, Problem }

/// <summary>One step of a walk. Position is the path below the root, used to resume a walk after its last step.</summary>
internal sealed record LegacyMediaEntry(LegacyMediaEntryKind Kind, string FullPath, string[] Position, bool IsFile,
    FileInfo? File = null, string? Reason = null);

public sealed partial class LegacyMediaInventory(IConfiguration configuration, IServiceScopeFactory scopes,
    IDbContextFactory<AllstarrDbContext>? factory = null)
{
    internal const int ProblemListLimit = 50;
    private const int MaximumDepth = 32;
    private const string LinkNotice = "Symbolic links were skipped; original files were not followed or modified.";
    private const string EmptyNotice = "Empty audio files were skipped.";
    private const string DeepNotice = "Deeply nested media folders need review and were skipped.";

    // The preview runs inside a web request. A thousand audio files (each opened once to read its identity) and five
    // thousand files and folders in all take a few seconds at most, even on a network share or a cold disk. The import
    // job walks everything past that bound.
    internal int FileLimit { get; init; } = 1000;
    internal int EntryLimit { get; init; } = 5000;

    public LegacyMediaPlan Preview(LegacyEnvDocument document, CancellationToken token = default)
    {
        var notices = new HashSet<string>(StringComparer.Ordinal);
        var roots = Roots(document, notices);
        if (roots == null) return LegacyMediaPlan.Empty;
        var found = new List<LegacyMediaFileSnapshot>();
        var problems = new List<LegacyMediaProblem>();
        var problemCount = 0;
        var entries = 0;
        var more = false;
        using var scope = scopes.CreateScope();
        var files = scope.ServiceProvider.GetRequiredService<FilePlacementService>();
        var rootPaths = roots.Select(item => item.RootPath).ToArray();
        foreach (var root in roots)
        {
            foreach (var entry in Walk(root, rootPaths, null, token))
            {
                if (++entries > EntryLimit || (entry.Kind == LegacyMediaEntryKind.Audio && found.Count >= FileLimit))
                {
                    more = true;
                    break;
                }
                if (entry.Kind == LegacyMediaEntryKind.Skipped) notices.Add(entry.Reason!);
                else if (entry.Kind == LegacyMediaEntryKind.Problem) Problem(entry.FullPath, entry.Reason!);
                else if (entry.Kind == LegacyMediaEntryKind.Audio)
                {
                    try { found.Add(Snapshot(files, root, entry.File!)); }
                    catch (Exception error) when (IsFileProblem(error)) { Problem(entry.FullPath, Describe(error, entry.FullPath)); }
                }
            }
            if (more) break;
        }
        if (problemCount > 0) notices.Add("Some files or folders could not be read and were skipped.");
        if (more)
            notices.Add($"There are more files than one preview checks ({FileLimit.ToString("N0", CultureInfo.InvariantCulture)} audio files or " +
                $"{EntryLimit.ToString("N0", CultureInfo.InvariantCulture)} files and folders), so these counts cover only the first part. " +
                "The import job works through every folder.");
        var alreadyRecorded = 0;
        if (factory != null && found.Count > 0)
        {
            using var db = factory.CreateDbContext();
            var paths = found.Select(item => item.Path).ToArray();
            var owned = db.ManagedFiles.AsNoTracking().Where(item => paths.Contains(item.CanonicalPath) &&
                    item.PlacementMethod != ManagedFilePlacementMethod.Adopted).Select(item => item.CanonicalPath)
                .ToHashSet(StringComparer.Ordinal);
            token.ThrowIfCancellationRequested();
            found.RemoveAll(item => owned.Contains(item.Path));
            alreadyRecorded = (from adoption in db.Set<LegacyMediaAdoptionRecord>().AsNoTracking()
                               join file in db.ManagedFiles.AsNoTracking() on adoption.ManagedFileId equals file.Id
                               where paths.Contains(file.CanonicalPath)
                               select file.CanonicalPath).Distinct().Count();
        }
        return new(found.OrderBy(item => item.Path, StringComparer.Ordinal).ToArray(), notices.Order(StringComparer.Ordinal).ToArray())
        {
            Roots = roots,
            MoreThanOnePass = more,
            AlreadyRecorded = alreadyRecorded,
            ProblemCount = problemCount,
            Problems = problems
        };

        void Problem(string path, string reason)
        {
            if (problemCount++ < ProblemListLimit) problems.Add(DescribeProblem(path, reason));
        }
    }

    internal IReadOnlyList<LegacyMediaRoot>? Roots(LegacyEnvDocument document, ISet<string> notices)
    {
        var allowed = AllowedRoots();
        if (allowed.Length == 0) return null;
        string? Value(string key) => document.Entries.FirstOrDefault(item => item.Key.Equals(key, StringComparison.OrdinalIgnoreCase))?.Value;
        var download = configuration["Legacy:DownloadPath"];
        var kept = configuration["Legacy:KeptPath"];
        var candidates = new List<(string? Path, bool Kept)>
        {
            (Value("LIBRARY_KEPT_PATH"), true), (kept, true),
            (download == null ? null : Path.Combine(download, "kept"), true),
            (Value("LIBRARY_DOWNLOAD_PATH"), false), (download, false)
        };
        var roots = new List<LegacyMediaRoot>();
        foreach (var (candidate, isKept) in candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate)) continue;
            if (!Path.IsPathRooted(candidate)) { notices.Add("An old kept or download path is not a full path inside the container, so it was not checked."); continue; }
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate));
            if (!allowed.Any(mount => root == mount || root.StartsWith(mount.TrimEnd('/') + "/", StringComparison.Ordinal)))
            { notices.Add("An old kept or download path points outside the mounted folders, so it was left alone."); continue; }
            if (!Directory.Exists(root)) continue; // A folder version 2 never created is nothing to act on.
            if (!isKept && !string.Equals(Value("STORAGE_MODE"), "Permanent", StringComparison.OrdinalIgnoreCase) &&
                Path.GetFileName(root).Equals("cache", StringComparison.OrdinalIgnoreCase))
            { notices.Add("Temporary download cache files are left behind; kept songs are still included."); continue; }
            // Kept folders come first, so a folder named twice keeps its kept flag.
            if (roots.All(item => item.RootPath != root)) roots.Add(new(RootId(root), root, isKept));
        }
        return roots;
    }

    // Walk order: in each folder its files by name, then each subfolder with everything in it, by name. A resumed walk
    // passes the last file position it finished and skips everything up to it. Links are reported, never entered.
    internal IEnumerable<LegacyMediaEntry> Walk(LegacyMediaRoot root, string[] roots, string[]? after, CancellationToken token)
    {
        var pending = new Stack<(string Path, string[] Position, string? Skip)>();
        pending.Push((root.RootPath, Array.Empty<string>(), null));
        while (pending.TryPop(out var folder))
        {
            token.ThrowIfCancellationRequested();
            if (folder.Skip != null)
            {
                yield return new(LegacyMediaEntryKind.Skipped, folder.Path, folder.Position, false, Reason: folder.Skip);
                continue;
            }
            yield return new(LegacyMediaEntryKind.Folder, folder.Path, folder.Position, false);
            FileSystemInfo[] entries;
            string? problem = null;
            try
            {
                for (var ancestor = new DirectoryInfo(folder.Path); ancestor != null; ancestor = ancestor.Parent)
                    if (ancestor.LinkTarget != null) throw new UnauthorizedAccessException("The folder is reached through a symbolic link.");
                entries = new DirectoryInfo(folder.Path).EnumerateFileSystemInfos().ToArray();
                Array.Sort(entries, (left, right) => string.CompareOrdinal(left.Name, right.Name));
            }
            catch (Exception error) when (IsFileProblem(error))
            {
                entries = [];
                problem = Describe(error, folder.Path);
            }
            if (problem != null)
            {
                yield return new(LegacyMediaEntryKind.Problem, folder.Path, folder.Position, false, Reason: problem);
                continue;
            }
            var folders = new List<(string Path, string[] Position, string? Skip)>();
            foreach (var entry in entries)
            {
                token.ThrowIfCancellationRequested();
                string[] position = [.. folder.Position, entry.Name];
                LegacyMediaEntry? item = null;
                try
                {
                    var attributes = entry.Attributes;
                    // An entry removed after its folder was listed reports every attribute bit.
                    if ((int)attributes == -1) throw new FileNotFoundException();
                    if ((attributes & FileAttributes.Directory) != 0)
                    {
                        if (after != null && Compare(position, false, after) < 0) continue;
                        if ((attributes & FileAttributes.ReparsePoint) != 0) folders.Add((entry.FullName, position, LinkNotice));
                        else if ((!root.Kept && entry.Name is "cache" or "transcoded") || roots.Contains(entry.FullName) ||
                                 entry.Name == ContainerStorageLayout.HiddenDataFolder) continue;
                        else folders.Add((entry.FullName, position, position.Length > MaximumDepth ? DeepNotice : null));
                        continue;
                    }
                    if (after != null && Compare(position, true, after) <= 0) continue;
                    if ((attributes & FileAttributes.ReparsePoint) != 0)
                        item = new(LegacyMediaEntryKind.Skipped, entry.FullName, position, true, Reason: LinkNotice);
                    else if (!AudioExtensions.Contains(Path.GetExtension(entry.Name)))
                        item = new(LegacyMediaEntryKind.Other, entry.FullName, position, true);
                    // Pipes, sockets and devices report no size either, so they are never opened.
                    else if (((FileInfo)entry).Length <= 0)
                        item = new(LegacyMediaEntryKind.Skipped, entry.FullName, position, true, Reason: EmptyNotice);
                    else item = new(LegacyMediaEntryKind.Audio, entry.FullName, position, true, (FileInfo)entry);
                }
                catch (Exception error) when (IsFileProblem(error))
                {
                    item = new(LegacyMediaEntryKind.Problem, entry.FullName, position, true, Reason: Describe(error, entry.FullName));
                }
                if (item != null) yield return item;
            }
            for (var index = folders.Count - 1; index >= 0; index--) pending.Push(folders[index]);
        }
    }

    /// <summary>
    /// Orders a walk position against the last finished file position: below zero is already done, zero for a
    /// folder means the walk stopped inside it, and zero for a file means it is that file.
    /// </summary>
    internal static int Compare(IReadOnlyList<string> position, bool isFile, IReadOnlyList<string> after)
    {
        for (var index = 0; ; index++)
        {
            if (index == position.Count) return 0;
            var positionFile = isFile && index == position.Count - 1;
            var afterFile = index == after.Count - 1;
            if (positionFile != afterFile) return positionFile ? -1 : 1;
            var order = string.CompareOrdinal(position[index], after[index]);
            if (order != 0) return order < 0 ? -1 : 1;
            if (positionFile) return 0;
        }
    }

    internal LegacyMediaFileSnapshot Snapshot(FilePlacementService files, LegacyMediaRoot root, FileInfo info)
    {
        var identity = files.InspectLegacyFile(root.RootPath, info.FullName);
        var stem = Path.GetFileNameWithoutExtension(info.Name);
        var match = SourceSuffix().Match(stem);
        string? provider = match.Success ? match.Groups["provider"].Value.ToLowerInvariant() : null;
        var external = match.Success ? match.Groups["id"].Value : null;
        provider = ProviderIds.IsLegacyAppleFileSpelling(provider) ? ProviderIds.AppleMusicKit : provider;
        var title = TrackPrefix().Replace(match.Success ? stem[..match.Index].Trim() : stem, "");
        var parts = Path.GetRelativePath(root.RootPath, info.FullName).Split(Path.DirectorySeparatorChar);
        var metadata = new KeptRecordingMetadata(title.Length == 0 ? "Saved track" : title,
            [parts.Length >= 3 ? parts[^3] : "Unknown artist"], parts.Length >= 2 ? parts[^2] : null);
        return new(root.RootId, root.RootPath, info.FullName, info.Length, identity.DeviceId,
            identity.FileId, info.LastWriteTimeUtc.Ticks, root.Kept, provider, external, metadata);
    }

    internal static Guid RootId(string root) => new(SHA256.HashData(Encoding.UTF8.GetBytes("legacy-media:" + root)).AsSpan(0, 16));

    internal static bool IsFileProblem(Exception error) => error is IOException or UnauthorizedAccessException or ArgumentException;

    /// <summary>Says in plain words why an entry could not be read, without naming its full path.</summary>
    internal static string Describe(Exception error, string path) => error switch
    {
        _ when !Path.Exists(path) => "It is no longer there.",
        UnauthorizedAccessException when error.Message.Contains("symbolic link", StringComparison.Ordinal) =>
            "It is reached through a symbolic link, which the import never follows.",
        UnauthorizedAccessException => "Allstarr is not allowed to read it. Check its permissions.",
        IOException when error.Message.Contains("stable filesystem identity", StringComparison.Ordinal) =>
            "Allstarr could not open it. Check its permissions.",
        IOException when error.Message.Contains(" record", StringComparison.Ordinal) =>
            "Allstarr already has a different record for this path.",
        IOException when error.Message.Contains("no longer mounted", StringComparison.Ordinal) =>
            "Its folder is no longer mounted or approved.",
        IOException when error.Message.Contains("changed", StringComparison.Ordinal) =>
            "It changed after it was listed. Run the import again to include its current version.",
        _ => "It could not be read."
    };

    internal LegacyMediaProblem DescribeProblem(string path, string reason)
    {
        var mount = AllowedRoots().Select(item => Path.TrimEndingDirectorySeparator(item))
            .Where(item => path == item || path.StartsWith(item + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            .MaxBy(item => item.Length) ?? Path.GetDirectoryName(path) ?? path;
        return new(mount, Path.GetRelativePath(mount, path), reason);
    }

    internal bool IsAllowed(string root)
    {
        var allowed = (configuration["Legacy:AllowedRoots"] ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return allowed.Any(mount => root == Path.GetFullPath(mount) || root.StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(mount)) + Path.DirectorySeparatorChar, StringComparison.Ordinal));
    }

    private string[] AllowedRoots() => (configuration["Legacy:AllowedRoots"] ?? "")
        .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(Path.GetFullPath).ToArray();

    internal static readonly HashSet<string> AudioExtensions = new([".flac", ".mp3", ".m4a", ".mp4", ".aac", ".ogg", ".opus", ".wav", ".aiff"], StringComparer.OrdinalIgnoreCase);
    [GeneratedRegex(@"\s+\[(?<provider>deezer|qobuz|spotify|applemusic|apple-musickit|apple-download|squidwtf)-(?<id>[a-zA-Z0-9.\-]{1,100})\](?: \(\d+\))?$", RegexOptions.IgnoreCase)]
    private static partial Regex SourceSuffix();
    [GeneratedRegex(@"^\d+\s*-\s*")]
    private static partial Regex TrackPrefix();
}
