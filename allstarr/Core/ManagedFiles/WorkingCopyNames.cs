using System.Security.Cryptography;
using System.Text;
using allstarr.Core.Enrichment;

namespace allstarr.Core.ManagedFiles;

/// <summary>
/// Names for the copies Allstarr makes beside a file before one takes its place: the file's own name and what the copy
/// adds to it.
/// </summary>
internal static class WorkingCopyNames
{
    // What common file systems allow a name, in bytes: a Japanese letter takes three of them.
    private const int MaxNameBytes = 255;

    /// <summary>
    /// A path in the file's own folder. A name that leaves no room for the additions is cut, and ends in a mark made
    /// from the whole name, so the copies of two long names never share one.
    /// </summary>
    public static string For(string path, string suffix, string prefix = "")
    {
        var name = Path.GetFileName(path);
        var room = MaxNameBytes - Encoding.UTF8.GetByteCount(prefix + suffix);
        if (Encoding.UTF8.GetByteCount(name) > room)
        {
            var mark = "~" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(name)))[..8];
            name = PromotionNaming.TruncateUtf8(name, room - mark.Length) + mark;
        }
        return Path.Combine(Path.GetDirectoryName(path)!, prefix + name + suffix);
    }
}
