using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using System.Globalization;

namespace allstarr.Core.ManagedFiles;

public sealed class PhysicalManagedFileOperations : IManagedFileOperations
{
    public bool TryCreateHardLink(string linkPath, string existingPath)
    {
        try
        {
            if (OperatingSystem.IsWindows())
                return CreateHardLinkWindows(linkPath, existingPath, IntPtr.Zero);
            return LinkUnix(existingPath, linkPath) == 0;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return false;
        }
    }

    public bool TryCreateReflink(string destinationPath, string sourcePath)
    {
        var succeeded = false;
        try
        {
            if (OperatingSystem.IsMacOS())
            {
                succeeded = CloneFileMac(sourcePath, destinationPath, 0) == 0;
                return succeeded;
            }
            if (!OperatingSystem.IsLinux()) return false;

            using var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var destination = new FileStream(destinationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            succeeded = IoctlClone(
                destination.SafeFileHandle.DangerousGetHandle().ToInt32(),
                LinuxFiClone,
                source.SafeFileHandle.DangerousGetHandle().ToInt32()) == 0;
            return succeeded;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                                          PlatformNotSupportedException or DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
        finally
        {
            // Failed clone syscalls can leave a newly-created empty destination.
            // Placement must be able to continue through the verified copy fallback.
            if (!succeeded && File.Exists(destinationPath))
            {
                try { File.Delete(destinationPath); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    public bool TryOpenDirectory(string path, out SafeFileHandle handle, out ManagedFileSystemIdentity identity)
    {
        handle = new SafeFileHandle(new IntPtr(-1), true);
        identity = null!;
        try
        {
            if (OperatingSystem.IsWindows())
            {
                handle.Dispose();
                handle = CreateFileWindows(path, 0x80000000, 7, IntPtr.Zero, 3, 0x02200000, IntPtr.Zero);
                if (handle.IsInvalid || !GetFileInformationByHandle(handle, out var info) ||
                    (info.FileAttributes & 0x410) != 0x10 || !TryGetWindowsIdentity(handle, out identity))
                { handle.Dispose(); return false; }
                return true;
            }
            if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return false;
            var flags = OperatingSystem.IsLinux() ? 0x10000 | 0x20000 | 0x80000 : 0x100000 | 0x100 | 0x1000000;
            var descriptor = OpenDirectoryUnix(path, flags);
            if (descriptor < 0) return false;
            handle.Dispose();
            handle = new SafeFileHandle(new IntPtr(descriptor), true);
            if (!TryGetFileIdentity(handle, out identity)) { handle.Dispose(); return false; }
            // The open directory handle prevents inode reuse; child changes must not change its identity.
            identity = identity with { FileId = identity.FileId.Split(':')[0] };
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or PlatformNotSupportedException or
            DllNotFoundException or EntryPointNotFoundException)
        { handle.Dispose(); return false; }
    }

    public bool TryGetFileIdentity(string path, out ManagedFileSystemIdentity identity)
    {
        identity = null!;
        try
        {
            using var handle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return TryGetFileIdentity(handle, out identity);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return false;
        }
    }

    public bool TryGetFileIdentity(Stream stream, out ManagedFileSystemIdentity identity)
    {
        identity = null!;
        return stream is FileStream file && TryGetFileIdentity(file.SafeFileHandle, out identity);
    }

    private static bool TryGetFileIdentity(SafeFileHandle handle, out ManagedFileSystemIdentity identity)
    {
        identity = null!;
        try
        {
            if (OperatingSystem.IsWindows()) return TryGetWindowsIdentity(handle, out identity);
            if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS()) return false;

            var buffer = Marshal.AllocHGlobal(512);
            try
            {
                for (var index = 0; index < 512; index++) Marshal.WriteByte(buffer, index, 0);
                if (FStatUnix(handle.DangerousGetHandle().ToInt32(), buffer) != 0) return false;
                var device = OperatingSystem.IsMacOS()
                    ? unchecked((uint)Marshal.ReadInt32(buffer, 0)).ToString("x", CultureInfo.InvariantCulture)
                    : unchecked((ulong)Marshal.ReadInt64(buffer, 0)).ToString("x", CultureInfo.InvariantCulture);
                var inode = unchecked((ulong)Marshal.ReadInt64(buffer, 8)).ToString("x", CultureInfo.InvariantCulture);
                // Device + inode alone is not a durable identity. Unix filesystems may
                // immediately reuse an inode after unlinking a file, which could make a
                // replacement look like the managed output we originally recorded. The
                // status-change timestamp acts as the inode generation available through
                // portable stat(2) layouts on our supported Unix platforms.
                var changeTimeOffset = OperatingSystem.IsMacOS() ? 64 : 104;
                var changeSeconds = unchecked((ulong)Marshal.ReadInt64(buffer, changeTimeOffset)).ToString("x", CultureInfo.InvariantCulture);
                var changeNanoseconds = unchecked((ulong)Marshal.ReadInt64(buffer, changeTimeOffset + 8)).ToString("x", CultureInfo.InvariantCulture);
                var file = $"{inode}:{changeSeconds}:{changeNanoseconds}";
                var links = OperatingSystem.IsMacOS()
                    ? unchecked((ushort)Marshal.ReadInt16(buffer, 6))
                    : (uint)Math.Min(uint.MaxValue, unchecked((ulong)Marshal.ReadInt64(buffer, 16)));
                identity = new ManagedFileSystemIdentity(device, file, links);
                return true;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or
                                          PlatformNotSupportedException or DllNotFoundException or EntryPointNotFoundException)
        {
            return false;
        }
    }

    public async Task CopyAsync(string sourcePath, string destinationPath, CancellationToken cancellationToken)
    {
        await using var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
        await using var destination = new FileStream(destinationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 128 * 1024, FileOptions.Asynchronous);
        await source.CopyToAsync(destination, cancellationToken);
        await destination.FlushAsync(cancellationToken);
        // The copy waits for the disk once, at the end. Waiting after every block made one song take minutes to reach a
        // spinning library disk.
        destination.Flush(flushToDisk: true);
    }

    public void MoveNoReplace(string sourcePath, string destinationPath) => File.Move(sourcePath, destinationPath, overwrite: false);

    [DllImport("libc", EntryPoint = "open", SetLastError = true, CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern int OpenDirectoryUnix(string path, int flags);

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileWindows(string path, uint access, uint share, IntPtr security,
        uint disposition, uint flags, IntPtr template);

    [DllImport("libc", EntryPoint = "link", SetLastError = true, CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern int LinkUnix(string existingPath, string newPath);

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLinkWindows(string fileName, string existingFileName, IntPtr securityAttributes);

    private const nuint LinuxFiClone = 0x40049409;

    [DllImport("libc", EntryPoint = "ioctl", SetLastError = true)]
    private static extern int IoctlClone(int descriptor, nuint request, int sourceDescriptor);

    [DllImport("libc", EntryPoint = "clonefile", SetLastError = true, CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern int CloneFileMac(string source, string destination, int flags);

    [DllImport("libc", EntryPoint = "fstat", SetLastError = true)]
    private static extern int FStatUnix(int descriptor, IntPtr buffer);

    private static bool TryGetWindowsIdentity(SafeFileHandle handle, out ManagedFileSystemIdentity identity)
    {
        identity = null!;
        if (!GetFileInformationByHandle(handle, out var info)) return false;
        identity = new ManagedFileSystemIdentity(
            info.VolumeSerialNumber.ToString("x", CultureInfo.InvariantCulture),
            $"{info.FileIndexHigh:x8}{info.FileIndexLow:x8}:" +
            $"{info.CreationTime.dwHighDateTime:x8}{info.CreationTime.dwLowDateTime:x8}",
            info.NumberOfLinks);
        return true;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ByHandleFileInformation
    {
        public uint FileAttributes;
        public System.Runtime.InteropServices.ComTypes.FILETIME CreationTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastAccessTime;
        public System.Runtime.InteropServices.ComTypes.FILETIME LastWriteTime;
        public uint VolumeSerialNumber;
        public uint FileSizeHigh;
        public uint FileSizeLow;
        public uint NumberOfLinks;
        public uint FileIndexHigh;
        public uint FileIndexLow;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformationByHandle(
        SafeFileHandle fileHandle,
        out ByHandleFileInformation fileInformation);
}
