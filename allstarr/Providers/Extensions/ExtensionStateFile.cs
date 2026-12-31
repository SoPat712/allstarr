using System.Text;

namespace allstarr.Providers.Extensions;

/// <summary>
/// Writes the small files an extension's sign-in lives in. The new text is on the disk before it takes the old file's place,
/// so a power cut leaves one or the other and never an empty file.
/// </summary>
internal static class ExtensionStateFile
{
    public static void Write(string path, string text, bool overwrite = true)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                file.Write(Encoding.UTF8.GetBytes(text));
                file.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }
}
