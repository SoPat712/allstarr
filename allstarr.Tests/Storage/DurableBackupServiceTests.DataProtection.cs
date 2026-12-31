using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using allstarr.Core.Storage;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection;

namespace allstarr.Tests;

public sealed partial class DurableBackupServiceTests
{
    [Fact]
    public async Task Restore_BringsBackTheProtectionKeysSoSessionsStayReadable()
    {
        // A session protected with this server's keys, as an extension sign-in is.
        var protectedSession = Protector().Protect("fixture-session");
        var originalKeys = Directory.GetFiles(_options.DataProtectionKeysDirectory, "key-*.xml").Select(file => Path.GetFileName(file)).ToArray();
        Assert.Single(originalKeys);
        var service = Service();
        var backup = await service.CreateAsync();
        using (var archive = ZipFile.OpenRead(Path.Combine(_options.BackupDirectory, backup.FileName)))
            Assert.Equal(new[] { "allstarr.db", "data-protection.json", "extensions.zip", "keyring.json", "manifest.json" },
                archive.Entries.Select(entry => entry.FullName).Order(StringComparer.Ordinal));

        // The restore target lost its keys and made a new one, as a new server does.
        Directory.Delete(_options.DataProtectionKeysDirectory, recursive: true);
        var newerSession = Protector().Protect("newer-session");
        Assert.Throws<CryptographicException>(() => Protector().Unprotect(protectedSession));
        await StageAsync(service, backup);
        await RestartAsync();

        Assert.Equal(DurableStorageReadiness.Ready, _state.GetSnapshot().Readiness);
        var keys = Directory.GetFiles(_options.DataProtectionKeysDirectory, "key-*.xml").Select(file => Path.GetFileName(file)).ToArray();
        Assert.Equal(2, keys.Length);
        Assert.Contains(originalKeys[0], keys);
        Assert.Equal("fixture-session", Protector().Unprotect(protectedSession));
        // Keys are only added: what the server protected after the backup stays readable too.
        Assert.Equal("newer-session", Protector().Unprotect(newerSession));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite,
                File.GetUnixFileMode(Path.Combine(_options.DataProtectionKeysDirectory, originalKeys[0])));
        Assert.Empty(Directory.GetFiles(_options.DataProtectionKeysDirectory, ".*"));
    }

    [Theory]
    [InlineData(1, "data-protection.json", "extensions.zip")]
    [InlineData(2, "extensions.zip")]
    public async Task Restore_AcceptsABackupInAnOlderFormat(int format, params string[] missing)
    {
        _ = Protector().Protect("fixture-session");
        var service = Service();
        var backup = await service.CreateAsync();
        var path = Path.Combine(_options.BackupDirectory, backup.FileName);
        using (var archive = ZipFile.Open(path, ZipArchiveMode.Update))
        {
            foreach (var name in missing) archive.GetEntry(name)!.Delete();
            var entry = archive.GetEntry("manifest.json")!;
            JsonNode manifest;
            using (var reader = new StreamReader(entry.Open())) manifest = JsonNode.Parse(await reader.ReadToEndAsync())!;
            entry.Delete();
            manifest["formatVersion"] = format;
            foreach (var name in missing) manifest["sha256"]!.AsObject().Remove(name);
            await using var output = archive.CreateEntry("manifest.json").Open();
            await output.WriteAsync(Encoding.UTF8.GetBytes(manifest.ToJsonString()));
        }
        var keys = ProtectionFiles();

        await service.VerifyArchiveAsync(path, default);
        await StageAsync(service, backup);
        await RestartAsync();

        Assert.Equal(DurableStorageReadiness.Ready, _state.GetSnapshot().Readiness);
        Assert.Equal(keys, ProtectionFiles());
    }

    [Theory]
    [InlineData("""{"keys":[{"name":"../outside.xml","xml":"<key id=\"00000000-0000-0000-0000-000000000000\"/>"}]}""")]
    [InlineData("""{"keys":[{"name":"key-00000000-0000-0000-0000-000000000000.xml","xml":"<key id=\"11111111-1111-1111-1111-111111111111\"/>"}]}""")]
    [InlineData("""{"keys":[{"name":"key-00000000-0000-0000-0000-000000000000.xml","xml":"<!DOCTYPE key [<!ENTITY x \"y\">]><key id=\"00000000-0000-0000-0000-000000000000\">&x;</key>"}]}""")]
    [InlineData("""{"keys":[],"unexpected":true}""")]
    public async Task Restore_RejectsInvalidProtectionKeysWithoutChangingAnything(string contents)
    {
        _ = Protector().Protect("fixture-session");
        var backup = await Service().CreateAsync();
        var bytes = Encoding.UTF8.GetBytes(contents);
        await RewriteEntryAsync(backup, "data-protection.json", bytes);
        var path = Path.Combine(_options.BackupDirectory, backup.FileName);
        string json;
        using (var archive = ZipFile.OpenRead(path))
        using (var reader = new StreamReader(archive.GetEntry("manifest.json")!.Open())) json = await reader.ReadToEndAsync();
        var manifest = JsonNode.Parse(json)!;
        manifest["sha256"]!["data-protection.json"] = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
        await RewriteEntryAsync(backup, "manifest.json", Encoding.UTF8.GetBytes(manifest.ToJsonString()));
        var keys = ProtectionFiles();

        await Assert.ThrowsAsync<BackupVerificationException>(() => StageAsync(Service(), backup));

        Assert.False(Service().HasPendingRestore);
        Assert.Equal(keys, ProtectionFiles());
        Assert.False(File.Exists(Path.Combine(_options.DataDirectory, "outside.xml")));
    }

    private string[] ProtectionFiles() =>
        Directory.GetFiles(_options.DataProtectionKeysDirectory).Order(StringComparer.Ordinal).ToArray();

    // Configured as Program.cs configures the server's own protection.
    private IDataProtector Protector() => new ServiceCollection()
        .AddDataProtection().PersistKeysToFileSystem(new DirectoryInfo(_options.DataProtectionKeysDirectory))
        .SetApplicationName("allstarr-admin").Services.BuildServiceProvider()
        .GetRequiredService<IDataProtectionProvider>().CreateProtector("fixture");
}
