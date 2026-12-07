using System.Globalization;
using allstarr.Core.ManagedFiles;

namespace allstarr.Core.Enrichment;

/// <summary>Who owns a folder Allstarr cannot write, who Allstarr runs as, and the one change that fixes it.</summary>
public sealed record FolderAccessExplanation(uint OwnerUid, uint OwnerGid, string Mode, uint ProcessUid, uint ProcessGid,
    string Problem, string Fix, string? ComposeUser);

public static class FolderOwnership
{
    /// <summary>Explains a folder that failed the write check, or null where ownership cannot be read (not Linux, or gone).</summary>
    public static FolderAccessExplanation? Describe(string path)
    {
        if (!OperatingSystem.IsLinux()) return null;
        try
        {
            if (!LibraryFileOwner.TryOwner(path, out var owner)) return null;
            var process = ProcessIds(File.ReadAllText("/proc/self/status"));
            return process == null ? null : Explain(path, owner.User, owner.Group, File.GetUnixFileMode(path), process.Value.Uid, process.Value.Gid);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static FolderAccessExplanation Explain(string path, uint ownerUid, uint ownerGid, UnixFileMode mode, uint processUid, uint processGid)
    {
        var octal = Convert.ToString((int)mode & 0x1FF, 8).PadLeft(3, '0');
        var permitted = processUid == 0 ||
            processUid == ownerUid && mode.HasFlag(UnixFileMode.UserWrite | UnixFileMode.UserExecute) ||
            processGid == ownerGid && mode.HasFlag(UnixFileMode.GroupWrite | UnixFileMode.GroupExecute) ||
            mode.HasFlag(UnixFileMode.OtherWrite | UnixFileMode.OtherExecute);
        if (permitted)
            // The permissions allow the write, so the mount itself must be read-only.
            return new(ownerUid, ownerGid, octal, processUid, processGid,
                $"The folder's permissions allow Allstarr (user {processUid}) to write, so it is mounted read-only.",
                "Remove \":ro\" from this folder's volume line in the Compose file, then recreate the container.", null);
        var quoted = "'" + path.Replace("'", "'\\''", StringComparison.Ordinal) + "'";
        return new(ownerUid, ownerGid, octal, processUid, processGid,
            $"The folder belongs to user {ownerUid} and group {ownerGid} with mode {octal}, but Allstarr runs as user {processUid} and group {processGid}.",
            $"On the host, give the folder mounted here to Allstarr's user: sudo chown -R {processUid}:{processGid} {quoted}. " +
            $"Or run Allstarr as the folder's owner by adding user: \"{ownerUid}:{ownerGid}\" to its Compose service.",
            $"{ownerUid}:{ownerGid}");
    }

    /// <summary>The effective user and group from <c>/proc/self/status</c> (the second number on each line).</summary>
    public static (uint Uid, uint Gid)? ProcessIds(string status)
    {
        uint? uid = null, gid = null;
        foreach (var line in status.Split('\n'))
        {
            var fields = line.Split(['\t', ' '], StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 3 || !uint.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out var value)) continue;
            if (fields[0] == "Uid:") uid = value;
            else if (fields[0] == "Gid:") gid = value;
        }
        return uid.HasValue && gid.HasValue ? (uid.Value, gid.Value) : null;
    }
}
