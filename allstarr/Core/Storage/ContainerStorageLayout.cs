using System.Collections;
using System.Text.RegularExpressions;
using allstarr.Core.Configuration;
using allstarr.Core.ManagedFiles;
using System.Globalization;

namespace allstarr.Core.Storage;

public static partial class ContainerStorageLayout
{
    public const string LegacyDataDirectory = "/app/cache/allstarr-v3";

    // The first public compose files mounted only the download folder. A dot folder there is skipped by media-server
    // scans, and by the import of version 2's own files.
    public const string HiddenDataFolder = ".allstarr-v3";

    // Where an installation without a data mount keeps its data, in order of preference.
    private static readonly (string Mount, string Directory)[] LegacyDataDirectories =
    [
        ("/app/cache", LegacyDataDirectory),
        ("/app/downloads", "/app/downloads/" + HiddenDataFolder),
        ("/app/kept", "/app/kept/" + HiddenDataFolder)
    ];

    // hostPath maps a container path to the path to inspect and environment replaces the process environment; tests
    // point them at fixtures.
    public static void Configure(IConfiguration configuration, bool containerized, IReadOnlyList<string> mounts,
        Func<string, string>? hostPath = null, IDictionary? environment = null)
    {
        var configured = configuration["Storage:DataDirectory"];
        if (!containerized) return;
        Func<string, string> local = hostPath ?? (path => path);
        var requested = Path.GetFullPath(string.IsNullOrWhiteSpace(configured) ? "/app/data" : configured);
        var legacy = mounts.Contains("/app/kept") || mounts.Contains("/app/downloads");
        var database = string.IsNullOrWhiteSpace(configuration["Storage:DatabaseFileName"])
            ? "allstarr.db" : configuration["Storage:DatabaseFileName"]!;
        var upgraded = LegacyDataDirectories.Select(item => item.Directory)
            .FirstOrDefault(directory => File.Exists(local(Path.Combine(directory, database))));
        if (!IsPersistent(requested, mounts))
        {
            var fallback = requested != "/app/data" ? null
                : LegacyDataDirectories.Where(item => mounts.Contains(item.Mount)).Select(item => item.Directory)
                    .OrderByDescending(directory => directory == upgraded).FirstOrDefault();
            requested = fallback ??
                throw new InvalidOperationException("Mount a persistent local data folder at /app/data before starting Allstarr.");
            legacy = true;
        }
        for (var directory = new DirectoryInfo(requested); directory != null; directory = directory.Parent)
        {
            if (directory.LinkTarget != null)
                throw new InvalidOperationException("The persistent data folder cannot contain symbolic links.");
        }
        // A data mount added after a version 2 upgrade would otherwise start a new, empty installation whose key ring
        // cannot read the credentials saved in the old database.
        if (upgraded != null && requested != upgraded && !File.Exists(local(Path.Combine(requested, database))))
            throw new InvalidOperationException(
                $"The data folder {requested} has no Allstarr database, but {upgraded} (used since the upgrade " +
                "from version 2) has one. Allstarr stopped instead of " +
                $"starting a new, empty installation. Remove the {requested} mount and start again to keep using your " +
                "installation as it is. Moving an upgraded installation to a new data folder is not supported yet: " +
                "installed extensions, backups and cached songs are recorded with their place in the old folder.");
        configuration["Storage:DataDirectory"] = requested;
        if (!legacy) return;
        configuration["Legacy:AllowedRoots"] = string.Join(',', mounts.Where(path => path is "/app/kept" or "/app/downloads"));
        configuration["Legacy:KeptPath"] = configuration["Library:KeptPath"] ?? "/app/kept";
        configuration["Legacy:DownloadPath"] = configuration["Library:DownloadPath"] ?? "/app/downloads";
        var mediaMounts = mounts.Where(path => path is "/app/kept" or "/app/downloads").ToArray();
        var kept = PlacementRoot(configuration["Legacy:KeptPath"],
            IsPersistent("/app/kept", mediaMounts) ? "/app/kept" : "/app/downloads/kept", "kept");
        // Version 2 wrote kept songs to "kept" under its download path, whatever LIBRARY_KEPT_PATH said. A media
        // server may already watch that folder, so new kept songs follow it when it holds version 2's songs. A kept
        // path set on the container itself still decides.
        var download = configuration["Legacy:DownloadPath"];
        if (!SetByContainer("Library:KeptPath", environment ?? Environment.GetEnvironmentVariables()) &&
            download is { Length: > 0 } && Path.IsPathRooted(download) &&
            Path.Combine(Path.GetFullPath(download), "kept") is var previousKept &&
            IsPersistent(previousKept, mediaMounts) && HoldsAudio(local(previousKept)))
            kept = Path.Combine(previousKept, "Allstarr");
        configuration["Library:KeptPath"] = kept;
        configuration["Library:DownloadPath"] = PlacementRoot(configuration["Legacy:DownloadPath"],
            "/app/downloads", "downloads");
        configuration["Cache:MediaDirectory"] = Path.Combine(requested, "cache", "media");
        configuration["Storage:LegacyLayout"] = "true";

        string PlacementRoot(string? previous, string conventional, string fallback)
        {
            var root = !string.IsNullOrWhiteSpace(previous) && Path.IsPathRooted(previous) &&
                IsPersistent(Path.GetFullPath(previous), mediaMounts) ? Path.GetFullPath(previous) : conventional;
            return IsPersistent(root, mediaMounts)
                ? Path.Combine(root, "Allstarr") : Path.Combine(requested, fallback);
        }
    }

    /// <summary>
    /// The folder for temporary files, emptied, or null to leave the system's own. A container's /tmp is usually a small
    /// disk in memory, and what waits there can be large: a backup being uploaded, or a high-resolution song that is
    /// decrypted, checked, converted or played from a later position.
    /// </summary>
    public static string? PrepareTemporaryDirectory(IConfiguration configuration, bool containerized)
    {
        if (!containerized || configuration["Storage:DataDirectory"] is not { Length: > 0 } data) return null;
        var directory = Path.Combine(Path.GetFullPath(data), "cache", "temporary");
        try
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
            // An uploaded backup holds the key ring, so nobody else on the host may read along.
            if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
            else Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            return directory;
        }
        // A data folder that can't be written has its own message once storage opens.
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }
    }

    // Played songs are temporary. An upgraded version 2 installation's media server may watch the download mount, so
    // there the song cache lives in the data folder; elsewhere it stays beside downloads.
    public static string AudioCacheRoot(IConfiguration configuration) => Path.GetFullPath(
        configuration["Storage:LegacyLayout"] == "true" && !string.IsNullOrWhiteSpace(configuration["Storage:DataDirectory"])
            ? Path.Combine(configuration["Storage:DataDirectory"]!, "cache", "audio")
            : Path.Combine(configuration["Library:DownloadPath"] ?? "./downloads", "cache"));

    public static IReadOnlyList<string> PersistentMounts(string mountInfo) => mountInfo.Split('\n')
        .Select(line => line.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        .Where(fields => fields.Length >= 8 && fields[5].Split(',').Contains("rw") && Array.IndexOf(fields, "-") is var separator &&
                         separator >= 6 && separator + 1 < fields.Length &&
                         fields[separator + 1] is not ("overlay" or "tmpfs" or "ramfs" or "proc" or "sysfs"))
        .Select(fields => MountEscape().Replace(fields[4], match =>
            ((char)Convert.ToInt32(match.Groups[1].Value, 8)).ToString()))
        .Where(path => path != "/")
        .Distinct(StringComparer.Ordinal).ToArray();

    private static bool IsPersistent(string path, IReadOnlyList<string> mounts) => mounts.Any(mount =>
        mount != "/" && (path == mount || path.StartsWith(Path.TrimEndingDirectorySeparator(mount) + "/", StringComparison.Ordinal)));

    private static bool SetByContainer(string key, IDictionary environment) => environment.Cast<DictionaryEntry>()
        .SelectMany(variable => RuntimeEnvConfiguration.MapEnvVarToConfiguration(
            Convert.ToString(variable.Key, CultureInfo.InvariantCulture) ?? "", Convert.ToString(variable.Value, CultureInfo.InvariantCulture)))
        .Any(mapping => mapping.Key.Equals(key, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(mapping.Value));

    // Bounded so a large folder cannot delay startup; links are not followed.
    private static bool HoldsAudio(string directory)
    {
        if (!Directory.Exists(directory) || new DirectoryInfo(directory).LinkTarget != null) return false;
        try
        {
            return Directory.EnumerateFiles(directory, "*", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                MaxRecursionDepth = 8,
                IgnoreInaccessible = true,
                AttributesToSkip = FileAttributes.ReparsePoint
            }).Take(20000).Any(path => LegacyMediaInventory.AudioExtensions.Contains(Path.GetExtension(path)) &&
                new FileInfo(path).Length > 0);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return false; }
    }

    [GeneratedRegex(@"\\([0-7]{3})")]
    private static partial Regex MountEscape();
}
