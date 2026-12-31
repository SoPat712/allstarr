using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json.Nodes;
using allstarr.Core.Secrets;
using allstarr.Core.Storage;
using allstarr.Providers.Contracts;
using allstarr.Providers.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;

namespace allstarr.Tests;

public sealed partial class ExtensionControlPlaneServiceTests
{
    [Fact]
    public async Task ABackupRestoredOnANewServerBringsItsExtensionsBackRunning()
    {
        await InstalledVersion("1.0.0");
        var installed = await InstalledVersion("2.0.0");
        var backup = await BackUpAsync();

        await RestoreAsync(backup, MoveToNewServer());

        var package = await RunningPackage();
        Assert.Equal(installed.Id, package.Id);
        Assert.StartsWith(_configuration["Extensions:Directory"]!, package.PackagePath, StringComparison.Ordinal);
        Assert.All(await _service.ListPermissionReviewsAsync(package.Id),
            item => Assert.Equal(ExtensionPermissionDecision.Approved, item.Decision));
        var registry = new ProviderRegistry([]);
        await using var coordinator = Coordinator(new SignedSessionHandler(), registry: registry);
        await coordinator.StartAsync(default);
        await coordinator.Restored.WaitAsync(TimeSpan.FromSeconds(20));
        Assert.True(registry.TryGetCapability<ExtensionMetadataCapabilityAdapter>(
            package.ExtensionId, ProviderCapabilityKind.Metadata, out _));
        // The version it can go back to came along too.
        Assert.Equal("1.0.0", (await _service.StageGoingBackAsync(package.Id, package.Revision)).Version);
    }

    [Theory]
    [InlineData("index.js")]
    [InlineData("../../../outside.js")]
    public async Task ATamperedExtensionInABackupIsNotRestored(string file)
    {
        var installed = await InstalledVersion("1.0.0");
        var backup = await BackUpAsync();
        await ReplacePackedFileAsync(backup, $"{installed.ContentSha256}/{file}");
        var server = MoveToNewServer();

        await RestoreAsync(backup, server);

        Assert.Equal(installed.PackagePath, (await RunningPackage()).PackagePath);
        Assert.Empty(Directory.GetFiles(server.DataDirectory, "*.js", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task RestoringInPlaceLeavesTheInstalledFilesAlone()
    {
        var installed = await InstalledVersion("1.0.0");
        var before = Directory.GetFileSystemEntries(_configuration["Extensions:Directory"]!, "*", SearchOption.AllDirectories);
        var backup = await BackUpAsync();
        _database.CloseIdleConnections();

        await RestoreAsync(backup, _database.StorageOptions);

        Assert.Equal(installed.PackagePath, (await RunningPackage()).PackagePath);
        Assert.Equal(before.Order(), Directory.GetFileSystemEntries(_configuration["Extensions:Directory"]!, "*", SearchOption.AllDirectories).Order());
    }

    [Fact]
    public async Task AnExtensionWithDamagedFilesDoesNotStopTheBackup()
    {
        var installed = await InstalledVersion("1.0.0");
        File.Delete(Path.Combine(installed.PackagePath, "index.js"));

        await using var backup = await ZipFile.OpenReadAsync(await BackUpAsync());

        await using var packed = new ZipArchive(await backup.GetEntry("extensions.zip")!.OpenAsync());
        Assert.Empty(packed.Entries);
    }

    private async Task<string> BackUpAsync()
    {
        var storage = _database.StorageOptions;
        await new FileSecretKeyRingProvider(KeyRing(storage)).CreateIfMissingAsync(false);
        var state = new DurableStorageState(storage);
        state.Set(DurableStorageReadiness.Ready);
        using var backups = new DurableBackupService(_factory, storage, state, KeyRing(storage), configuration: _configuration);
        return Path.Combine(storage.BackupDirectory, (await backups.CreateAsync()).FileName);
    }

    // The old server is gone, and the new one keeps its data somewhere else.
    private StorageOptions MoveToNewServer()
    {
        Directory.Delete(_configuration["Extensions:Directory"]!, recursive: true);
        var storage = new StorageOptions { DataDirectory = Path.Combine(_root, "new-server") };
        _factory = new(new DbContextOptionsBuilder<AllstarrDbContext>().UseSqlite(storage.ConnectionString + ";Pooling=False").Options);
        _configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        { ["Extensions:Directory"] = Path.Combine(storage.DataDirectory, "extensions") }).Build();
        _service = new(_factory, new TestClock(Now), _configuration);
        return storage;
    }

    private async Task RestoreAsync(string backup, StorageOptions storage)
    {
        var state = new DurableStorageState(storage);
        using var backups = new DurableBackupService(_factory, storage, state, KeyRing(storage), configuration: _configuration);
        await using (var upload = File.OpenRead(backup)) await backups.StageRestoreAsync(upload);
        await new DurableStorageInitializer(_factory, storage, state, NullLogger<DurableStorageInitializer>.Instance, backups).StartAsync(default);
        Assert.Equal(DurableStorageReadiness.Ready, state.GetSnapshot().Readiness);
    }

    // Changes a packed file and the checksum in the manifest with it, so only the extension's own hash can tell.
    private static async Task ReplacePackedFileAsync(string backup, string name)
    {
        using var packed = new MemoryStream();
        await using var archive = await ZipFile.OpenAsync(backup, ZipArchiveMode.Update);
        await using (var original = await archive.GetEntry("extensions.zip")!.OpenAsync()) await original.CopyToAsync(packed);
        await using (var extensions = new ZipArchive(packed, ZipArchiveMode.Update, leaveOpen: true))
        {
            extensions.GetEntry(name)?.Delete();
            await using var changed = new StreamWriter(await extensions.CreateEntry(name).OpenAsync());
            await changed.WriteAsync("changed();");
        }
        await ReplaceAsync("extensions.zip", packed.ToArray());
        JsonNode manifest;
        await using (var original = await archive.GetEntry("manifest.json")!.OpenAsync()) manifest = (await JsonNode.ParseAsync(original))!;
        manifest["sha256"]!["extensions.zip"] = Convert.ToHexStringLower(SHA256.HashData(packed.ToArray()));
        await ReplaceAsync("manifest.json", System.Text.Encoding.UTF8.GetBytes(manifest.ToJsonString()));

        async Task ReplaceAsync(string entry, byte[] contents)
        {
            archive.GetEntry(entry)!.Delete();
            await using var output = await archive.CreateEntry(entry).OpenAsync();
            await output.WriteAsync(contents);
        }
    }

    private static SecretStoreOptions KeyRing(StorageOptions storage) =>
        new() { KeyRingPath = Path.Combine(storage.DataDirectory, "keyring.json") };
}
