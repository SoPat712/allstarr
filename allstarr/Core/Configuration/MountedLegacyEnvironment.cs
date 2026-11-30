using System.Security.Cryptography;

namespace allstarr.Core.Configuration;

public sealed class MountedLegacyEnvironment(IHostEnvironment environment, Func<string?>? serviceKeySource = null,
    Func<IReadOnlyDictionary<string, string>>? processEnvironment = null)
{
    public const string FileSource = "file";
    public const string EnvironmentSource = "environment";
    public const string EnvironmentNotice =
        "No .env file is mounted, so these settings were read from the container environment. " +
        "Settings that version 2 did not pass to the container cannot be imported this way. " +
        "Upload your old .env file to import everything.";

    public bool IsAvailable => AvailableSource != null;

    /// <summary>
    /// "file" when a bounded .env file is mounted; "environment" when no file is mounted but the container
    /// environment carries version 2 settings; otherwise null. A mounted, non-empty file always wins.
    /// </summary>
    public string? AvailableSource
    {
        get
        {
            try
            {
                var info = Inspect();
                if (info.Exists && info.Length > 0) return info.Length <= LegacyEnvParser.MaxBytes ? FileSource : null;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { return null; }

            byte[]? bytes = null;
            try
            {
                bytes = LegacyComposeEnvironment.BuildDocument(ProcessEnvironment());
                return bytes != null && LegacyComposeEnvironment.HasImportableValues(bytes) ? EnvironmentSource : null;
            }
            catch (LegacyEnvMigrationException) { return null; }
            finally { if (bytes != null) CryptographicOperations.ZeroMemory(bytes); }
        }
    }

    public async Task<byte[]> ReadAsync(CancellationToken token = default) => (await ReadWithSourceAsync(token)).Bytes;

    public async Task<(byte[] Bytes, string Source)> ReadWithSourceAsync(CancellationToken token = default)
    {
        var info = Inspect();
        if (info.Exists && info.Length > 0) return (await ReadFileAsync(info, token), FileSource);

        var bytes = LegacyComposeEnvironment.BuildDocument(ProcessEnvironment());
        if (bytes != null && LegacyComposeEnvironment.HasImportableValues(bytes)) return (bytes, EnvironmentSource);
        if (bytes != null) CryptographicOperations.ZeroMemory(bytes);
        throw new LegacyEnvMigrationException("mounted_env_unavailable",
            "No .env file is mounted and the container environment has no version 2 settings. Upload your saved .env file instead.");
    }

    private async Task<byte[]> ReadFileAsync(FileInfo info, CancellationToken token)
    {
        if (info.Length > LegacyEnvParser.MaxBytes)
            throw new LegacyEnvMigrationException("mounted_env_unavailable", "No bounded legacy environment file is mounted. Upload your saved .env file instead.");
        var bytes = new byte[LegacyEnvParser.MaxBytes + 1];
        try
        {
            await using var input = new FileStream(info.FullName, FileMode.Open, FileAccess.Read, FileShare.Read,
                4096, FileOptions.Asynchronous | FileOptions.SequentialScan);
            var count = 0;
            while (count < bytes.Length)
            {
                var read = await input.ReadAsync(bytes.AsMemory(count), token);
                if (read == 0) break;
                count += read;
            }
            _ = Inspect();
            if (count is <= 0 or > LegacyEnvParser.MaxBytes)
                throw new LegacyEnvMigrationException("mounted_env_unavailable", "The mounted environment changed or exceeds the import limit. Upload a saved .env file instead.");
            return bytes.AsSpan(0, count).ToArray();
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    public async Task<byte[]> ReadServiceAccessAsync(CancellationToken token = default)
    {
        var key = serviceKeySource != null ? serviceKeySource() : ServiceKeyFromEnvironment();
        if (!string.IsNullOrWhiteSpace(key))
            return LegacyComposeEnvironment.Write([("JELLYFIN_API_KEY", key!)]);
        return await ReadAsync(token);
    }

    public async Task<bool> HasServiceAccessAsync(CancellationToken token = default)
    {
        byte[]? bytes = null;
        try
        {
            bytes = await ReadServiceAccessAsync(token);
            return LegacyEnvParser.Parse(bytes).Entries.Any(item => item.Key.Equals("JELLYFIN_API_KEY", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(item.Value));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or LegacyEnvMigrationException or LegacyEnvParseException) { return false; }
        finally { if (bytes != null) CryptographicOperations.ZeroMemory(bytes); }
    }

    private static readonly string[] ServiceKeyNames = ["JELLYFIN_API_KEY", "Jellyfin__ApiKey"];

    // Version 2 compose passed the media-server key only as Jellyfin__ApiKey; the plain name still wins when set.
    private string? ServiceKeyFromEnvironment()
    {
        var values = ProcessEnvironment();
        foreach (var name in ServiceKeyNames)
        {
            var match = values.Where(item => item.Key.Equals(name, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(item.Value))
                .OrderBy(item => item.Key, StringComparer.Ordinal).Select(item => item.Value).FirstOrDefault();
            if (match != null) return match;
        }
        return null;
    }

    private IReadOnlyDictionary<string, string> ProcessEnvironment() =>
        processEnvironment?.Invoke() ?? LegacyComposeEnvironment.ReadProcessEnvironment();

    private FileInfo Inspect()
    {
        var path = RuntimeEnvConfiguration.ResolveEnvFilePath(environment);
        var info = new FileInfo(path);
        if (info.LinkTarget != null) throw new UnauthorizedAccessException("The mounted environment must be a regular file.");
        for (var directory = info.Directory; directory != null; directory = directory.Parent)
            if (directory.LinkTarget != null) throw new UnauthorizedAccessException("The mounted environment cannot traverse symbolic links.");
        return info;
    }
}
