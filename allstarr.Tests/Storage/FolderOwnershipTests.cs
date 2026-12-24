using allstarr.Core.Enrichment;
using allstarr.Core.ManagedFiles;

namespace allstarr.Tests;

public sealed class FolderOwnershipTests
{
    private const UnixFileMode Mode755 = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
        UnixFileMode.GroupRead | UnixFileMode.GroupExecute | UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

    [Fact]
    public void FolderOwnedByAnotherUserNamesBothUsersAndTheChownLine()
    {
        var explanation = FolderOwnership.Explain("/music/Rock", 1000, 1000, Mode755, 1001, 1001);
        Assert.Equal((1000u, 1000u, "755", 1001u, 1001u), (explanation.OwnerUid, explanation.OwnerGid, explanation.Mode,
            explanation.ProcessUid, explanation.ProcessGid));
        Assert.Contains("belongs to user 1000 and group 1000 with mode 755", explanation.Problem);
        Assert.Contains("Allstarr runs as user 1001 and group 1001", explanation.Problem);
        Assert.Contains("sudo chown -R 1001:1001 '/music/Rock'", explanation.Fix);
        Assert.Contains("user: \"1000:1000\"", explanation.Fix);
        Assert.Equal("1000:1000", explanation.ComposeUser);
    }

    [Fact]
    public void FolderTheProcessMayWriteIsReportedAsAReadOnlyMount()
    {
        var root = FolderOwnership.Explain("/music", 1000, 1000, Mode755, 0, 0);
        Assert.Contains("mounted read-only", root.Problem);
        Assert.Contains(":ro", root.Fix);
        Assert.Null(root.ComposeUser);
        var groupWritable = FolderOwnership.Explain("/music", 1000, 100, Mode755 | UnixFileMode.GroupWrite, 1001, 100);
        Assert.Contains("mounted read-only", groupWritable.Problem);
    }

    [Fact]
    public void PathWithAQuoteIsQuotedSafelyForTheShell()
    {
        var explanation = FolderOwnership.Explain("/music/Rock 'n' Roll", 1000, 1000, Mode755, 1001, 1001);
        Assert.Contains("'/music/Rock '\\''n'\\'' Roll'", explanation.Fix);
    }

    [Theory]
    [InlineData("Name:\tdotnet\nUid:\t1001\t1001\t1001\t1001\nGid:\t100\t100\t100\t100\n", 1001u, 100u)]
    [InlineData("Uid:\t0\t0\t0\t0\nGid:\t0\t0\t0\t0\n", 0u, 0u)]
    public void ProcessIdsAreReadFromProcStatus(string status, uint uid, uint gid) =>
        Assert.Equal((uid, gid), FolderOwnership.ProcessIds(status));

    [Fact]
    public void ProcStatusWithoutIdsGivesNothing() => Assert.Null(FolderOwnership.ProcessIds("Name:\tdotnet\n"));

    [Fact]
    public void UnwritableFolderOnLinuxIsExplainedFromTheRealFileSystem()
    {
        if (!OperatingSystem.IsLinux()) return;
        var directory = Directory.CreateTempSubdirectory("allstarr-owner-");
        try
        {
            File.SetUnixFileMode(directory.FullName, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            var explanation = FolderOwnership.Describe(directory.FullName);
            Assert.NotNull(explanation);
            Assert.Equal("500", explanation!.Mode);
            Assert.Equal(explanation.ProcessUid, explanation.ProcessUid == 0 ? 0u : explanation.OwnerUid);
        }
        finally
        {
            File.SetUnixFileMode(directory.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            directory.Delete(true);
        }
    }

    [Fact]
    public void WhetherAFolderCanBeWrittenInIsAskedWithoutPuttingAnythingThere()
    {
        if (OperatingSystem.IsWindows()) return;
        var directory = Directory.CreateTempSubdirectory("allstarr-write-");
        try
        {
            var before = directory.LastWriteTimeUtc;
            Assert.True(LibraryFileOwner.CanWriteIn(directory.FullName));
            directory.Refresh();
            Assert.Equal(before, directory.LastWriteTimeUtc);
            Assert.Empty(directory.GetFileSystemInfos());
            File.SetUnixFileMode(directory.FullName, UnixFileMode.UserRead | UnixFileMode.UserExecute);
            // Root may write whatever a folder's mode says.
            Assert.Equal(Environment.IsPrivilegedProcess, LibraryFileOwner.CanWriteIn(directory.FullName));
        }
        finally
        {
            File.SetUnixFileMode(directory.FullName, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            directory.Delete(true);
        }
        // A read-only mount refuses root too. Which ones a machine has differs, so whatever is there is asked.
        if (OperatingSystem.IsLinux() && File.ReadLines("/proc/mounts").Select(line => line.Split(' '))
                .FirstOrDefault(mount => mount[3].Split(',').Contains("ro") && Directory.Exists(mount[1])) is { } readOnly)
            Assert.False(LibraryFileOwner.CanWriteIn(readOnly[1]));
    }
}
