using allstarr.Core.Configuration;
using Microsoft.Extensions.Hosting;
using Moq;

namespace allstarr.Tests;

public sealed class MountedLegacyEnvironmentTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "allstarr-mounted-env", Guid.NewGuid().ToString("N"));
    private string PathToFile => Path.Combine(root, ".env");
    private IHostEnvironment Host => Mock.Of<IHostEnvironment>(environment =>
        environment.EnvironmentName == "Development" && environment.ContentRootPath == Path.Combine(root, "app"));
    private MountedLegacyEnvironment Source(IReadOnlyDictionary<string, string>? variables = null) =>
        new(Host, null, () => variables ?? new Dictionary<string, string>());

    public MountedLegacyEnvironmentTests() => Directory.CreateDirectory(Path.Combine(root, "app"));

    [Fact]
    public async Task ServiceAccessReview_ReadsMountedKeyWithoutChangingTheFile()
    {
        const string value = "JELLYFIN_API_KEY=mounted-fixture\nCACHE_LYRICS_DAYS=30";
        await File.WriteAllTextAsync(PathToFile, value);
        var source = new MountedLegacyEnvironment(Mock.Of<IHostEnvironment>(environment =>
            environment.EnvironmentName == "Development" && environment.ContentRootPath == Path.Combine(root, "app")), () => null);
        Assert.True(await source.HasServiceAccessAsync());
        Assert.Equal(value, System.Text.Encoding.UTF8.GetString(await source.ReadServiceAccessAsync()));
        Assert.Equal(value, await File.ReadAllTextAsync(PathToFile));
    }

    [Fact]
    public async Task ServiceAccessReview_ProcessKeyPreservesItsValueWithoutImportingOtherEnvironment()
    {
        const string key = "process+fixture/with=punctuation";
        var source = new MountedLegacyEnvironment(Mock.Of<IHostEnvironment>(), () => key);
        Assert.True(await source.HasServiceAccessAsync());
        var document = LegacyEnvParser.Parse(await source.ReadServiceAccessAsync());
        var entry = Assert.Single(document.Entries);
        Assert.Equal("JELLYFIN_API_KEY", entry.Key);
        Assert.Equal(key, entry.Value);
    }

    [Fact]
    public async Task Read_IsBoundedAndPreservesTheMountedInput()
    {
        const string value = "CACHE_LYRICS_DAYS=30\nDEEZER_ARL=private-fixture";
        await File.WriteAllTextAsync(PathToFile, value);
        var modified = File.GetLastWriteTimeUtc(PathToFile);
        Assert.True(Source().IsAvailable);
        var bytes = await Source().ReadAsync();
        Assert.Equal(value, System.Text.Encoding.UTF8.GetString(bytes));
        Assert.Equal(value, await File.ReadAllTextAsync(PathToFile));
        Assert.Equal(modified, File.GetLastWriteTimeUtc(PathToFile));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(LegacyEnvParser.MaxBytes + 1)]
    public async Task Read_RejectsEmptyAndOversizedInputs(int length)
    {
        await File.WriteAllBytesAsync(PathToFile, new byte[length]);
        Assert.False(Source().IsAvailable);
        var error = await Assert.ThrowsAsync<LegacyEnvMigrationException>(() => Source().ReadAsync());
        Assert.Equal("mounted_env_unavailable", error.Code);
        Assert.Equal(length, new FileInfo(PathToFile).Length);
    }

    [Fact]
    [Trait("Lane", "ReleaseCritical")]
    public async Task Read_NeverFollowsAFileOrAncestorLink()
    {
        if (OperatingSystem.IsWindows()) return;
        await File.WriteAllTextAsync(Path.Combine(root, "original"), "private-fixture");
        File.CreateSymbolicLink(PathToFile, Path.Combine(root, "original"));
        Assert.False(Source().IsAvailable);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Source().ReadAsync());
        File.Delete(PathToFile);
        await File.WriteAllTextAsync(PathToFile, "private-fixture");
        Directory.Move(root, root + ".original");
        Directory.CreateSymbolicLink(root, root + ".original");
        Assert.False(Source().IsAvailable);
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => Source().ReadAsync());
        Assert.Equal("private-fixture", await File.ReadAllTextAsync(Path.Combine(root + ".original", ".env")));
    }

    [Fact]
    public void ComposeTable_MatchesTheVersionTwoComposeFile()
    {
        var fixture = LegacyComposeFixture.Variables().Select(item => $"{item.Variable}={item.LegacyKey}").ToArray();
        Assert.NotEmpty(fixture);
        Assert.Equal(fixture, LegacyComposeEnvironment.ComposeVariables.Select(item => $"{item.Variable}={item.LegacyKey}").ToArray());
        Assert.All(LegacyComposeEnvironment.ComposeVariables, item => Assert.True(LegacyEnvParser.Recognizes(item.LegacyKey), item.LegacyKey));
    }

    [Fact]
    public async Task EnvironmentFallback_ReadsComposeVariablesUnderTheirVersionTwoNames()
    {
        var source = Source(new Dictionary<string, string>
        {
            ["Deezer__Arl"] = "environment-private-arl",
            ["Cache__LyricsDays"] = "30",
            ["SpotifyImport__Playlists"] = """[["Mix","source-id","target-id","first","0 8 * * *"]]""",
            ["Subsonic__ExplicitFilter"] = "",
            ["Jellyfin__ExplicitFilter"] = "All",
            ["Scrobbling__LastFm__ApiKey"] = "",
            ["PATH"] = "/usr/local/bin",
            ["HOSTNAME"] = "allstarr"
        });
        Assert.Equal(MountedLegacyEnvironment.EnvironmentSource, source.AvailableSource);
        var (bytes, kind) = await source.ReadWithSourceAsync();
        Assert.Equal(MountedLegacyEnvironment.EnvironmentSource, kind);
        var document = LegacyEnvParser.Parse(bytes);
        var entries = document.Entries.ToDictionary(item => item.Key, item => item.Value);
        Assert.Equal(new[] { "CACHE_LYRICS_DAYS", "DEEZER_ARL", "EXPLICIT_FILTER", "SCROBBLING_LASTFM_API_KEY", "SPOTIFY_IMPORT_PLAYLISTS" },
            entries.Keys.Order(StringComparer.Ordinal).ToArray());
        Assert.Equal("environment-private-arl", entries["DEEZER_ARL"]);
        Assert.Equal("30", entries["CACHE_LYRICS_DAYS"]);
        Assert.Equal("All", entries["EXPLICIT_FILTER"]);
        Assert.Equal("", entries["SCROBBLING_LASTFM_API_KEY"]);
        Assert.Equal("target-id", Assert.Single(document.Playlists).JellyfinTargetPlaylistId);
    }

    [Fact]
    public async Task EnvironmentFallback_PlainNameWinsOverTheComposeVariable()
    {
        var bytes = await Source(new Dictionary<string, string>
        {
            ["DEEZER_ARL"] = "plain-private-arl",
            ["Deezer__Arl"] = "compose-private-arl",
            ["MULTI_PROVIDER_STREAMING_ORDER"] = "deezer,qobuz"
        }).ReadAsync();
        var entries = LegacyEnvParser.Parse(bytes).Entries;
        Assert.Equal("plain-private-arl", Assert.Single(entries, item => item.Key == "DEEZER_ARL").Value);
        Assert.Equal("deezer,qobuz", Assert.Single(entries, item => item.Key == "MULTI_PROVIDER_STREAMING_ORDER").Value);
    }

    [Fact]
    public async Task EnvironmentFallback_KeepsQuotesNewlinesAndSpacesExactly()
    {
        const string cookie = " it's \"quoted\"\nsecond line ";
        const string playlists = """[["Mix","source-id","target-id","first","0 8 * * *"]]""";
        var bytes = await Source(new Dictionary<string, string>
        {
            ["SpotifyApi__SessionCookie"] = cookie,
            ["SpotifyImport__Playlists"] = playlists,
            ["Cache__LyricsDays"] = " 21 "
        }).ReadAsync();
        var entries = LegacyEnvParser.Parse(bytes).Entries.ToDictionary(item => item.Key, item => item.Value);
        Assert.Equal(cookie, entries["SPOTIFY_API_SESSION_COOKIE"]);
        Assert.Equal(playlists, entries["SPOTIFY_IMPORT_PLAYLISTS"]);
        Assert.Equal(" 21 ", entries["CACHE_LYRICS_DAYS"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MountedFileWinsOverTheEnvironmentUnlessItIsEmpty(bool empty)
    {
        await File.WriteAllTextAsync(PathToFile, empty ? "" : "CACHE_LYRICS_DAYS=30");
        var source = Source(new Dictionary<string, string> { ["Cache__LyricsDays"] = "21" });
        var expected = empty ? MountedLegacyEnvironment.EnvironmentSource : MountedLegacyEnvironment.FileSource;
        Assert.Equal(expected, source.AvailableSource);
        var (bytes, kind) = await source.ReadWithSourceAsync();
        Assert.Equal(expected, kind);
        Assert.Equal(empty ? "21" : "30", Assert.Single(LegacyEnvParser.Parse(bytes).Entries).Value);
    }

    [Fact]
    public async Task EnvironmentFallback_IgnoresANewInstallWithOnlyDeploymentVariables()
    {
        var source = Source(new Dictionary<string, string>
        {
            ["ASPNETCORE_ENVIRONMENT"] = "Production",
            ["Backend__Type"] = "Jellyfin",
            ["Jellyfin__Url"] = "http://jellyfin:8096",
            ["Subsonic__Url"] = "",
            ["Admin__BindAnyIp"] = "false",
            ["Admin__TrustedSubnets"] = "",
            ["Storage__DataDirectory"] = "/app/data"
        });
        Assert.Null(source.AvailableSource);
        Assert.False(source.IsAvailable);
        var error = await Assert.ThrowsAsync<LegacyEnvMigrationException>(() => source.ReadAsync());
        Assert.Equal("mounted_env_unavailable", error.Code);
    }

    [Fact]
    public async Task EnvironmentFallback_RespectsTheImportSizeLimit()
    {
        var source = Source(new Dictionary<string, string> { ["Deezer__Arl"] = new string('a', LegacyEnvParser.MaxBytes) });
        Assert.Null(source.AvailableSource);
        var error = await Assert.ThrowsAsync<LegacyEnvMigrationException>(() => source.ReadAsync());
        Assert.Equal("mounted_env_unavailable", error.Code);
        Assert.DoesNotContain("aaaa", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ServiceAccessReview_FindsTheKeyUnderItsComposeName()
    {
        var compose = new MountedLegacyEnvironment(Host, null, () => new Dictionary<string, string> { ["Jellyfin__ApiKey"] = "compose-private-key" });
        Assert.True(await compose.HasServiceAccessAsync());
        Assert.Equal("compose-private-key", Assert.Single(LegacyEnvParser.Parse(await compose.ReadServiceAccessAsync()).Entries).Value);

        var both = new MountedLegacyEnvironment(Host, null, () => new Dictionary<string, string>
        {
            ["Jellyfin__ApiKey"] = "compose-private-key",
            ["JELLYFIN_API_KEY"] = "plain-private-key"
        });
        Assert.Equal("plain-private-key", Assert.Single(LegacyEnvParser.Parse(await both.ReadServiceAccessAsync()).Entries).Value);
    }

    public void Dispose()
    {
        Directory.Delete(root, true);
        if (Directory.Exists(root + ".original")) Directory.Delete(root + ".original", true);
    }
}
