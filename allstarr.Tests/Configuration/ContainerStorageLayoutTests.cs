using allstarr.Core.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Moq;

namespace allstarr.Tests;

public sealed class ContainerStorageLayoutTests
{
    [Theory]
    [InlineData(null, "/app/cache/allstarr-v3")]
    [InlineData("/app/data", "/app/cache/allstarr-v3")]
    [InlineData("/data/music", "/data/music")]
    public void LegacyLayout_UsesOnlyPersistentStorage(string? configured, string expected)
    {
        var settings = new ConfigurationManager();
        settings["Storage:DataDirectory"] = configured;
        ContainerStorageLayout.Configure(settings, true, ["/app/cache", "/data"]);
        new ServiceCollection().AddDurableStorage(settings, new Mock<IHostEnvironment>().Object);
        Assert.Equal(expected, settings["Storage:DataDirectory"]);
        Assert.Equal(expected + "/kept", settings["Library:KeptPath"]);
    }

    [Fact]
    public void ExplicitDataMount_WinsOverLegacyCache()
    {
        var settings = new ConfigurationManager();
        settings["Storage:DataDirectory"] = "/app/data";
        ContainerStorageLayout.Configure(settings, true, ["/app/data", "/app/cache"]);
        Assert.Equal("/app/data", settings["Storage:DataDirectory"]);
    }

    [Fact]
    public void TemporaryFilesOfAContainerAreInTheDataFolderAndAStartRemovesThem()
    {
        var root = Path.Combine(Path.GetTempPath(), "allstarr-temporary-test-" + Guid.NewGuid().ToString("N"));
        var settings = new ConfigurationManager();
        settings["Storage:DataDirectory"] = root;
        try
        {
            Assert.Null(ContainerStorageLayout.PrepareTemporaryDirectory(settings, containerized: false));
            Assert.False(Directory.Exists(root));
            var directory = ContainerStorageLayout.PrepareTemporaryDirectory(settings, containerized: true)!;
            Assert.StartsWith(root, directory, StringComparison.Ordinal);
            if (!OperatingSystem.IsWindows())
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(directory));
            var song = Path.Combine(root, "cache", "song.flac");
            File.WriteAllText(song, "kept");
            Directory.CreateDirectory(Path.Combine(directory, "half-a-song"));
            File.WriteAllText(Path.Combine(directory, "half-a-song", "input"), "left by a crash");

            Assert.Equal(directory, ContainerStorageLayout.PrepareTemporaryDirectory(settings, containerized: true));

            Assert.Empty(Directory.EnumerateFileSystemEntries(directory));
            Assert.True(File.Exists(song));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    [Theory]
    [InlineData("/app/cache-other")]
    [InlineData("/")]
    public void EphemeralContainerData_IsRejectedBeforeCreatingAnything(string mount)
    {
        var settings = new ConfigurationManager();
        var error = Assert.Throws<InvalidOperationException>(() => ContainerStorageLayout.Configure(settings, true, [mount]));
        Assert.Contains("persistent", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void LegacyRoots_KeepManagedPlacementInsideExistingMediaMounts()
    {
        var settings = new ConfigurationManager();
        settings["Library:DownloadPath"] = "/app/downloads/cache";
        settings["Library:KeptPath"] = "/app/downloads/kept";
        ContainerStorageLayout.Configure(settings, true, ["/app/cache", "/app/downloads"]);
        Assert.Equal("/app/downloads/cache", settings["Legacy:DownloadPath"]);
        Assert.Equal("/app/downloads/kept", settings["Legacy:KeptPath"]);
        Assert.Equal("/app/downloads/cache/Allstarr", settings["Library:DownloadPath"]);
        Assert.Equal("/app/downloads/kept/Allstarr", settings["Library:KeptPath"]);
    }

    [Theory]
    [InlineData(null, null, "/app/kept/Allstarr", "/app/downloads/Allstarr")]
    [InlineData("/outside/kept", "/outside/downloads", "/app/kept/Allstarr", "/app/downloads/Allstarr")]
    [InlineData("/app/kept/music", "/app/downloads/music", "/app/kept/music/Allstarr", "/app/downloads/music/Allstarr")]
    public void LegacyMediaMounts_RemainTheWriteTargetsAfterUpgrade(string? kept, string? downloads,
        string expectedKept, string expectedDownloads)
    {
        var settings = new ConfigurationManager();
        settings["Library:KeptPath"] = kept;
        settings["Library:DownloadPath"] = downloads;
        ContainerStorageLayout.Configure(settings, true, ["/app/cache", "/app/kept", "/app/downloads"]);
        new ServiceCollection().AddDurableStorage(settings, new Mock<IHostEnvironment>().Object);
        Assert.Equal(expectedKept, settings["Library:KeptPath"]);
        Assert.Equal(expectedDownloads, settings["Library:DownloadPath"]);
        Assert.Equal("/app/cache/allstarr-v3", settings["Storage:DataDirectory"]);
        Assert.Equal("/app/cache/allstarr-v3/cache/media", settings["Cache:MediaDirectory"]);
    }

    [Theory]
    [InlineData(new[] { "/app/data", "/app/cache" }, "/app/data")]
    [InlineData(new[] { "/app/cache", "/app/downloads", "/app/kept" }, "/app/cache/allstarr-v3")]
    [InlineData(new[] { "/app/data", "/app/cache", "/app/downloads", "/app/kept" }, "/app/data")]
    public void FreshInstall_WithNoDatabaseAnywhere_StartsWhereItAlwaysHas(string[] mounts, string expected)
    {
        var fixture = Fixture();
        try
        {
            var settings = new ConfigurationManager();
            ContainerStorageLayout.Configure(settings, true, mounts, Under(fixture));
            Assert.Equal(expected, settings["Storage:DataDirectory"]);
        }
        finally { Directory.Delete(fixture, true); }
    }

    [Fact]
    public void UpgradedInstall_WithoutDataMount_KeepsUsingTheCacheFolder()
    {
        var fixture = Fixture();
        try
        {
            Write(fixture, "/app/cache/allstarr-v3/allstarr.db");
            var settings = new ConfigurationManager();
            ContainerStorageLayout.Configure(settings, true, ["/app/cache", "/app/downloads", "/app/kept"], Under(fixture));
            Assert.Equal("/app/cache/allstarr-v3", settings["Storage:DataDirectory"]);
        }
        finally { Directory.Delete(fixture, true); }
    }

    [Theory]
    [InlineData(null, "allstarr.db")]
    [InlineData("music.db", "music.db")]
    public void UpgradedInstall_WithNewEmptyDataMount_RefusesToStartEmpty(string? configuredName, string database)
    {
        var fixture = Fixture();
        try
        {
            Write(fixture, "/app/cache/allstarr-v3/" + database);
            Directory.CreateDirectory(Under(fixture)("/app/data"));
            var settings = new ConfigurationManager();
            settings["Storage:DatabaseFileName"] = configuredName;
            var error = Assert.Throws<InvalidOperationException>(() => ContainerStorageLayout.Configure(settings, true,
                ["/app/data", "/app/cache", "/app/downloads", "/app/kept"], Under(fixture)));
            Assert.Contains("/app/data", error.Message, StringComparison.Ordinal);
            Assert.Contains("/app/cache/allstarr-v3", error.Message, StringComparison.Ordinal);
            Assert.Contains("Remove the /app/data mount", error.Message, StringComparison.Ordinal);
            Assert.Contains("not supported yet", error.Message, StringComparison.Ordinal);
            Assert.Null(settings["Storage:DataDirectory"]);
            Assert.Empty(Directory.EnumerateFileSystemEntries(Under(fixture)("/app/data")));
        }
        finally { Directory.Delete(fixture, true); }
    }

    [Theory]
    [InlineData(new[] { "/app/downloads" }, "/app/downloads/.allstarr-v3")]
    [InlineData(new[] { "/app/downloads", "/app/kept" }, "/app/downloads/.allstarr-v3")]
    [InlineData(new[] { "/app/kept" }, "/app/kept/.allstarr-v3")]
    public void EarlyVersionTwoLayout_WithoutACacheMount_KeepsItsDataInAHiddenFolderOfTheMusicMount(string[] mounts, string expected)
    {
        var settings = new ConfigurationManager();
        ContainerStorageLayout.Configure(settings, true, mounts);
        Assert.Equal(expected, settings["Storage:DataDirectory"]);
        Assert.Equal("true", settings["Storage:LegacyLayout"]);
        Assert.Equal(expected + "/cache/audio", ContainerStorageLayout.AudioCacheRoot(settings));
        Assert.Equal(string.Join(',', mounts), settings["Legacy:AllowedRoots"]);
    }

    [Fact]
    public void EarlyVersionTwoLayout_ACacheMountAddedLaterKeepsUsingTheFolderWithTheDatabase()
    {
        var fixture = Fixture();
        try
        {
            Write(fixture, "/app/downloads/.allstarr-v3/allstarr.db");
            var settings = new ConfigurationManager();
            ContainerStorageLayout.Configure(settings, true, ["/app/cache", "/app/downloads"], Under(fixture));
            Assert.Equal("/app/downloads/.allstarr-v3", settings["Storage:DataDirectory"]);

            var error = Assert.Throws<InvalidOperationException>(() => ContainerStorageLayout.Configure(new ConfigurationManager(), true,
                ["/app/data", "/app/downloads"], Under(fixture)));
            Assert.Contains("/app/downloads/.allstarr-v3", error.Message, StringComparison.Ordinal);
        }
        finally { Directory.Delete(fixture, true); }
    }

    [Fact]
    public void UpgradedInstall_CopiedToDataMount_StartsFromTheDataMount()
    {
        var fixture = Fixture();
        try
        {
            Write(fixture, "/app/cache/allstarr-v3/allstarr.db");
            Write(fixture, "/app/data/allstarr.db");
            var settings = new ConfigurationManager();
            ContainerStorageLayout.Configure(settings, true, ["/app/data", "/app/cache", "/app/downloads", "/app/kept"], Under(fixture));
            Assert.Equal("/app/data", settings["Storage:DataDirectory"]);
            Assert.Equal("/app/data/cache/media", settings["Cache:MediaDirectory"]);
        }
        finally { Directory.Delete(fixture, true); }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("/app/kept")]
    [InlineData("/app/downloads/kept")]
    public void UpgradedInstall_KeepsNewSongsBesideVersionTwoKeptSongs(string? keptSetting)
    {
        var fixture = Fixture();
        try
        {
            // Version 2 wrote kept songs under its download path, whatever LIBRARY_KEPT_PATH said.
            Write(fixture, "/app/downloads/kept/Artist/Album/Song.flac");
            var settings = new ConfigurationManager();
            settings["Library:DownloadPath"] = "/app/downloads";
            settings["Library:KeptPath"] = keptSetting;
            ContainerStorageLayout.Configure(settings, true, ["/app/cache", "/app/downloads", "/app/kept"], Under(fixture),
                new System.Collections.Hashtable());
            Assert.Equal("/app/downloads/kept/Allstarr", settings["Library:KeptPath"]);
            Assert.Equal("/app/downloads/Allstarr", settings["Library:DownloadPath"]);
        }
        finally { Directory.Delete(fixture, true); }
    }

    [Theory]
    [InlineData(null, null, "/app/kept/Allstarr")]
    [InlineData(null, "cover.jpg", "/app/kept/Allstarr")]
    [InlineData(null, "Empty.flac", "/app/kept/Allstarr")]
    [InlineData("/app/downloads/kept", null, "/app/downloads/kept/Allstarr")]
    public void UpgradedInstall_WithoutVersionTwoKeptSongs_KeepsTodaysChoice(string? keptSetting, string? file, string expected)
    {
        var fixture = Fixture();
        try
        {
            if (file != null) Write(fixture, "/app/downloads/kept/Artist/" + file, file == "Empty.flac" ? "" : "x");
            var settings = new ConfigurationManager();
            settings["Library:DownloadPath"] = "/app/downloads";
            settings["Library:KeptPath"] = keptSetting;
            ContainerStorageLayout.Configure(settings, true, ["/app/cache", "/app/downloads", "/app/kept"], Under(fixture),
                new System.Collections.Hashtable());
            Assert.Equal(expected, settings["Library:KeptPath"]);
        }
        finally { Directory.Delete(fixture, true); }
    }

    [Fact]
    public void UpgradedInstall_FollowsVersionTwoKeptSongsUnderACustomDownloadPath()
    {
        var fixture = Fixture();
        try
        {
            Write(fixture, "/app/downloads/music/kept/Artist/Album/Song.mp3");
            var settings = new ConfigurationManager();
            settings["Library:DownloadPath"] = "/app/downloads/music";
            ContainerStorageLayout.Configure(settings, true, ["/app/cache", "/app/downloads", "/app/kept"], Under(fixture),
                new System.Collections.Hashtable());
            Assert.Equal("/app/downloads/music/kept/Allstarr", settings["Library:KeptPath"]);
        }
        finally { Directory.Delete(fixture, true); }
    }

    [Fact]
    public void UpgradedInstall_KeptPathSetOnTheContainerStillDecides()
    {
        var fixture = Fixture();
        try
        {
            Write(fixture, "/app/downloads/kept/Artist/Album/Song.flac");
            var settings = new ConfigurationManager();
            settings["Library:DownloadPath"] = "/app/downloads";
            settings["Library:KeptPath"] = "/app/kept/music";
            ContainerStorageLayout.Configure(settings, true, ["/app/cache", "/app/downloads", "/app/kept"], Under(fixture),
                new System.Collections.Hashtable { ["Library__KeptPath"] = "/app/kept/music" });
            Assert.Equal("/app/kept/music/Allstarr", settings["Library:KeptPath"]);
        }
        finally { Directory.Delete(fixture, true); }
    }

    [Theory]
    [InlineData(new[] { "/app/cache", "/app/downloads", "/app/kept" }, "/app/cache/allstarr-v3/cache/audio")]
    [InlineData(new[] { "/app/cache" }, "/app/cache/allstarr-v3/cache/audio")]
    [InlineData(new[] { "/app/data", "/app/downloads" }, "/app/data/cache/audio")]
    [InlineData(new[] { "/app/data" }, "/app/data/downloads/cache")]
    public void SongCache_StaysOutOfVersionTwoMediaMounts(string[] mounts, string expected)
    {
        var settings = new ConfigurationManager();
        ContainerStorageLayout.Configure(settings, true, mounts);
        new ServiceCollection().AddDurableStorage(settings, new Mock<IHostEnvironment>().Object);
        var cache = ContainerStorageLayout.AudioCacheRoot(settings);
        Assert.Equal(expected, cache);
        Assert.False(cache.StartsWith("/app/downloads/", StringComparison.Ordinal));
        Assert.False(cache.StartsWith("/app/kept/", StringComparison.Ordinal));
    }

    [Fact]
    public void MountInventory_RejectsRootOverlayAndTemporaryFilesystems()
    {
        var mounts = ContainerStorageLayout.PersistentMounts("""
            31 20 0:30 / / rw - overlay overlay rw
            32 31 8:1 /cache /app/cache rw - ext4 /dev/sda1 rw
            33 31 0:31 / /app/data rw - tmpfs tmpfs rw
            34 31 8:1 /a /some\040folder rw - ext4 /dev/sda1 rw
            35 31 8:1 /a /read-only ro - ext4 /dev/sda1 ro
            """);
        Assert.Equal(["/app/cache", "/some folder"], mounts);
    }

    private static string Fixture()
    {
        var root = Path.Combine(Path.GetTempPath(), "allstarr-layout-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        return root;
    }

    // Maps container paths into the fixture folder.
    private static Func<string, string> Under(string root) => path => Path.Combine(root, path.TrimStart('/'));

    private static void Write(string root, string containerPath, string content = "x")
    {
        var path = Under(root)(containerPath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }
}
