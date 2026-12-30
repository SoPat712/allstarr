using System.Runtime.InteropServices;
using System.Text;

namespace allstarr.Core.Operations;

/// <summary>
/// Starts Allstarr again inside its container after it stopped on purpose, such as after the first start's import. A
/// container made without a restart policy would otherwise stay stopped.
/// </summary>
internal static class ContainerRestart
{
    public const string Notice = "Allstarr starts again inside the same container.";

    /// <summary>
    /// Replaces this process with a new one that has the same command, variables and process id, so it only returns when
    /// that failed. Docker's restart policy then decides.
    /// </summary>
    public static void StartAgain()
    {
        if (!OperatingSystem.IsLinux() || Environment.GetEnvironmentVariable("DOTNET_RUNNING_IN_CONTAINER") != "true" ||
            System.Reflection.Assembly.GetEntryAssembly() != typeof(ContainerRestart).Assembly) return;
        try
        {
            var program = File.ResolveLinkTarget("/proc/self/exe", returnFinalTarget: false)?.FullName;
            var arguments = Arguments(File.ReadAllBytes("/proc/self/cmdline"));
            if (program == null || arguments.Length == 0) return;
            Console.WriteLine(Notice);
            Console.Out.Flush();
            _ = Execute(program, [.. arguments, null]);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or DllNotFoundException or EntryPointNotFoundException) { }
        Console.WriteLine("Allstarr could not start again by itself; the container's restart policy decides.");
    }

    internal static string[] Arguments(byte[] commandLine) =>
        commandLine.Length == 0 ? [] : Encoding.UTF8.GetString(commandLine).TrimEnd('\0').Split('\0');

    [DllImport("libc", EntryPoint = "execv", SetLastError = true, CharSet = CharSet.Ansi, BestFitMapping = false, ThrowOnUnmappableChar = true)]
    private static extern int Execute(string path, [MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPStr)] string?[] arguments);
}
