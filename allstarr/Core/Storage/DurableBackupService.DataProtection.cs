using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace allstarr.Core.Storage;

// ASP.NET data-protection keys protect extension sign-in sessions on disk (and dashboard sign-in and playback links).
// A backup carries them beside the key ring, which already unlocks every saved credential, so the archive is no more
// sensitive than before. A restore adds the backup's keys to the ones the server has and never removes a key: anything
// protected before or after the backup stays readable.
public sealed partial class DurableBackupService
{
    private const int MaximumDataProtectionKeys = 500;
    private static readonly Regex DataProtectionKeyName = new(
        "^key-([0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12})\\.xml$", RegexOptions.CultureInvariant);

    internal sealed record DataProtectionKeyFile(string Name, string Xml);
    internal sealed record DataProtectionKeySet(DataProtectionKeyFile[] Keys);

    private async Task WriteDataProtectionKeysAsync(string path, CancellationToken token)
    {
        var keys = new List<DataProtectionKeyFile>();
        var directory = options.DataProtectionKeysDirectory;
        if (Directory.Exists(directory))
        {
            RejectLinkedPath(directory);
            foreach (var file in Directory.EnumerateFiles(directory, "key-*.xml").Order(StringComparer.Ordinal))
            {
                var name = Path.GetFileName(file);
                if (!DataProtectionKeyName.IsMatch(name) || File.GetAttributes(file).HasFlag(FileAttributes.ReparsePoint)) continue;
                var xml = await File.ReadAllTextAsync(file, token);
                // A damaged key file can't protect anything; the server's own key manager skips it too.
                if (IsKeyDocument(name, xml)) keys.Add(new(name, xml));
            }
        }
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new DataProtectionKeySet([.. keys]), JsonOptions);
        if (keys.Count > MaximumDataProtectionKeys || bytes.Length > EntryLimit(DataProtectionFile))
            throw new BackupVerificationException("The data-protection key folder holds more than a backup can carry.");
        await using var output = CreatePrivateFile(path);
        await output.WriteAsync(bytes, token);
        await FlushAsync(output, token);
    }

    internal static async Task<DataProtectionKeySet> ReadDataProtectionKeysAsync(string path, CancellationToken token)
    {
        if (new FileInfo(path).Length > EntryLimit(DataProtectionFile))
            throw new BackupVerificationException("The backup protection keys exceed their size limit.");
        DataProtectionKeySet? set;
        try
        {
            await using var input = File.OpenRead(path);
            set = await JsonSerializer.DeserializeAsync<DataProtectionKeySet>(input, JsonOptions, token);
        }
        catch (JsonException) { set = null; }
        if (set?.Keys is null || set.Keys.Length > MaximumDataProtectionKeys ||
            set.Keys.Any(key => key is null || key.Name is null || key.Xml is null || !IsKeyDocument(key.Name, key.Xml)) ||
            set.Keys.Select(key => key.Name).Distinct(StringComparer.Ordinal).Count() != set.Keys.Length)
            throw new BackupVerificationException("The backup protection keys are invalid.");
        return set;
    }

    // Adds each key the server doesn't have yet. Safe to repeat: an interrupted restore runs this again on restart.
    private async Task RestoreDataProtectionKeysAsync(string path, CancellationToken token)
    {
        var set = await ReadDataProtectionKeysAsync(path, token);
        if (set.Keys.Length == 0) return;
        var directory = options.DataProtectionKeysDirectory;
        RejectLinkedPath(directory);
        Directory.CreateDirectory(directory);
        foreach (var key in set.Keys)
        {
            var target = Path.Combine(directory, key.Name);
            if (Path.Exists(target)) continue;
            var temporary = Path.Combine(directory, $".{key.Name}.restore-{Guid.NewGuid():N}");
            try
            {
                await using (var output = CreatePrivateFile(temporary))
                {
                    await output.WriteAsync(System.Text.Encoding.UTF8.GetBytes(key.Xml), token);
                    await FlushAsync(output, token);
                }
                try { File.Move(temporary, target, overwrite: false); }
                catch (IOException) when (Path.Exists(target)) { }
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
    }

    private static bool IsKeyDocument(string name, string xml)
    {
        var match = DataProtectionKeyName.Match(name);
        if (!match.Success || xml.Length == 0) return false;
        try
        {
            using var reader = XmlReader.Create(new StringReader(xml), new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit });
            var root = XDocument.Load(reader).Root;
            return root?.Name.LocalName == "key" &&
                string.Equals((string?)root.Attribute("id"), match.Groups[1].Value, StringComparison.OrdinalIgnoreCase);
        }
        catch (XmlException) { return false; }
    }
}
