using allstarr.Core.Configuration;
using allstarr.Core.Extensions;
using Microsoft.Extensions.Configuration;
using Moq;

namespace allstarr.Tests;

[Collection(nameof(EnvironmentVariableCollection))]
public sealed class BootstrapConfigurationTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "allstarr-bootstrap", Guid.NewGuid().ToString("N"));

    [Fact]
    public void Bootstrap_ReadsLegacyReachabilityAndBackendButLeavesProductValuesForExplicitImport()
    {
        Directory.CreateDirectory(root);
        var path = Path.Combine(root, ".env");
        const string source = """
            BACKEND_TYPE=Subsonic
            SUBSONIC_URL=http://backend-fixture:4533
            Admin__BindAnyIp=true
            Admin__TrustedSubnets=192.0.2.0/24
            Admin__ContainerGateway=auto
            Admin__Containerized=true
            Storage__DataDirectory=/isolated/data
            CACHE_LYRICS_DAYS=80
            AUDIO_QUALITY=lossy
            JELLYFIN_API_KEY=private-bootstrap-fixture
            DEEZER_ARL=private-source-fixture
            """;
        File.WriteAllText(path, source);
        var settings = new ConfigurationManager();
        settings.AddInMemoryCollection(new Dictionary<string, string?> { ["Cache:LyricsDays"] = "14", ["Audio:Quality"] = "lossless" });
        RuntimeEnvConfiguration.AddBootstrapOverrides(settings, path);
        Assert.Equal("Subsonic", settings["Backend:Type"]);
        Assert.Equal("http://backend-fixture:4533", settings["Subsonic:Url"]);
        Assert.Equal("true", settings["Admin:BindAnyIp"]);
        Assert.Equal("192.0.2.0/24", settings["Admin:TrustedSubnets"]);
        Assert.Equal("/isolated/data", settings["Storage:DataDirectory"]);
        Assert.Equal("auto", settings["Admin:ContainerGateway"]);
        Assert.Equal("true", settings["Admin:Containerized"]);
        Assert.Equal("14", settings["Cache:LyricsDays"]);
        Assert.Equal("lossless", settings["Audio:Quality"]);
        Assert.Null(settings["Jellyfin:ApiKey"]);
        Assert.Null(settings["Deezer:Arl"]);
        Assert.Equal(source, File.ReadAllText(path));
    }

    [Theory]
    [InlineData(null, "Cache__LyricsDays")]
    [InlineData("ASPNETCORE_", "ASPNETCORE_Cache__LyricsDays")]
    public void Bootstrap_RemovesTheFrameworkProductEnvironmentProviderWhilePreservingDefaults(string? prefix, string variable)
    {
        var prior = Environment.GetEnvironmentVariable(variable);
        try
        {
            Environment.SetEnvironmentVariable(variable, "99");
            var settings = new ConfigurationManager();
            settings.AddInMemoryCollection(new Dictionary<string, string?> { ["Cache:LyricsDays"] = "14" });
            settings.AddEnvironmentVariables(prefix);
            RuntimeEnvConfiguration.AddBootstrapOverrides(settings, Path.Combine(root, "missing.env"));
            Assert.Equal("14", settings["Cache:LyricsDays"]);
        }
        finally { Environment.SetEnvironmentVariable(variable, prior); }
    }

    [Fact]
    public void Bootstrap_ReadsTheContainersLimitOnWhereAddedSongsGo()
    {
        const string variable = "Promotion__AllowedBase";
        var prior = Environment.GetEnvironmentVariable(variable);
        try
        {
            Environment.SetEnvironmentVariable(variable, "/music");
            var settings = new ConfigurationManager();
            RuntimeEnvConfiguration.AddBootstrapOverrides(settings, Path.Combine(root, "missing.env"));
            Assert.Equal("/music", settings["Promotion:AllowedBase"]);
        }
        finally { Environment.SetEnvironmentVariable(variable, prior); }
    }

    [Theory]
    [InlineData(null, null, null)]
    [InlineData("http://mounted-verifier:8000", null, "http://mounted-verifier:8000")]
    [InlineData("http://mounted-verifier:8000", "http://process-verifier:8000", "http://process-verifier:8000")]
    public void Bootstrap_PreservesOptionalSessionVerifierTopology(string? mounted, string? process, string? expected)
    {
        const string variable = "Extensions__SessionVerification__BaseUrl";
        var prior = Environment.GetEnvironmentVariable(variable);
        try
        {
            Environment.SetEnvironmentVariable(variable, process);
            Directory.CreateDirectory(root);
            var path = Path.Combine(root, ".env");
            File.WriteAllText(path, mounted == null ? "" : $"{variable}={mounted}\n");
            var settings = new ConfigurationManager();
            settings.AddEnvironmentVariables();

            RuntimeEnvConfiguration.AddBootstrapOverrides(settings, path);

            Assert.Equal(expected, settings["Extensions:SessionVerification:BaseUrl"]);
            var verifier = new ExtensionSessionVerificationClient(Mock.Of<IHttpClientFactory>(), settings);
            Assert.Equal(expected != null, verifier.Enabled);
        }
        finally { Environment.SetEnvironmentVariable(variable, prior); }
    }

    [Theory]
    [InlineData("valkey:6379", "Jellyfin", "http://chosen-later:8096")]
    [InlineData(null, "Subsonic", "http://from-the-container:8096")]
    public void Bootstrap_AContainerCopiedFromVersionTwoTakesItsMediaServerFromTheFile(string? redis, string backend, string url)
    {
        var variables = new Dictionary<string, string?>
        {
            ["Redis__ConnectionString"] = redis,
            ["Redis__Enabled"] = null,
            ["Backend__Type"] = "Subsonic",
            ["BACKEND_TYPE"] = null,
            ["Jellyfin__Url"] = "http://from-the-container:8096",
            ["Subsonic__Url"] = "http://from-the-container:4533"
        };
        var prior = variables.Keys.ToDictionary(key => key, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var (key, value) in variables) Environment.SetEnvironmentVariable(key, value);
            var app = Path.Combine(root, "app");
            Directory.CreateDirectory(app);
            var path = Path.Combine(root, ".env");
            // A blank line in the file never clears what the container was given.
            File.WriteAllText(path, "BACKEND_TYPE=Jellyfin\nJELLYFIN_URL=http://chosen-later:8096\nSUBSONIC_URL=\n");
            var settings = new ConfigurationManager();

            RuntimeEnvConfiguration.AddBootstrapOverrides(settings, path);

            Assert.Equal(backend, settings["Backend:Type"]);
            Assert.Equal(url, settings["Jellyfin:Url"]);
            Assert.Equal("http://from-the-container:4533", settings["Subsonic:Url"]);
            var selection = RuntimeEnvConfiguration.ResolveBackendSelection(settings, Mock.Of<Microsoft.Extensions.Hosting.IHostEnvironment>(
                environment => environment.EnvironmentName == "Development" && environment.ContentRootPath == app));
            Assert.Equal(backend, selection.EffectiveValue);
            Assert.Equal(redis == null, selection.HasConflictingDotEnvValue);
        }
        finally { foreach (var (key, value) in prior) Environment.SetEnvironmentVariable(key, value); }
    }

    [Fact]
    public void Bootstrap_AVersionTwoFileNeverOpensADashboardTheContainerKeepsClosed()
    {
        var variables = new Dictionary<string, string?>
        {
            ["Redis__ConnectionString"] = "valkey:6379",
            ["Admin__BindAnyIp"] = "false",
            ["Admin__TrustedSubnets"] = "192.0.2.0/24"
        };
        var prior = variables.Keys.ToDictionary(key => key, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var (key, value) in variables) Environment.SetEnvironmentVariable(key, value);
            Directory.CreateDirectory(root);
            var path = Path.Combine(root, ".env");
            File.WriteAllText(path, "ADMIN_BIND_ANY_IP=true\nADMIN_TRUSTED_SUBNETS=0.0.0.0/0\n");
            var settings = new ConfigurationManager();

            RuntimeEnvConfiguration.AddBootstrapOverrides(settings, path);

            Assert.Equal("false", settings["Admin:BindAnyIp"]);
            Assert.Equal("192.0.2.0/24", settings["Admin:TrustedSubnets"]);
        }
        finally { foreach (var (key, value) in prior) Environment.SetEnvironmentVariable(key, value); }
    }

    [Theory]
    [InlineData("false")]
    [InlineData(null)]
    public void Bootstrap_ReadsWhetherTheImportOnTheFirstStartIsTurnedOff(string? value)
    {
        const string variable = "Setup__AutomaticLegacyImport";
        var prior = Environment.GetEnvironmentVariable(variable);
        try
        {
            Environment.SetEnvironmentVariable(variable, value);
            var settings = new ConfigurationManager();
            settings.AddEnvironmentVariables();
            RuntimeEnvConfiguration.AddBootstrapOverrides(settings, Path.Combine(root, "missing.env"));
            Assert.Equal(value, settings[AutomaticLegacyImport.SettingKey]);
        }
        finally { Environment.SetEnvironmentVariable(variable, prior); }
    }

    // Only listed variables are read from the container. One that is named to people but missing there does nothing.
    [Fact]
    public void Bootstrap_ReadsEveryContainerVariableTheDocsAndComposeFileName()
    {
        var repository = RepositoryRoot();
        var files = Directory.EnumerateFiles(Path.Combine(repository, "docs", "operations"), "*.md").Concat(
        [
            Path.Combine(repository, "README.md"), Path.Combine(repository, "CONTRIBUTING.md"),
            Path.Combine(repository, "docs", "user-guide.md"), Path.Combine(repository, ".env.example"),
            Path.Combine(repository, "docker-compose.yml"), Path.Combine(repository, "sidecars", "session-verifier", "README.md")
        ]);
        var variables = files.SelectMany(file => System.Text.RegularExpressions.Regex.Matches(File.ReadAllText(file), @"\b[A-Z][A-Za-z0-9]*(?:__[A-Za-z0-9]+)+\b"))
            .Select(match => match.Value).Distinct().ToArray();
        Assert.Contains("Setup__AutomaticLegacyImport", variables);
        Assert.Contains("Storage__DataDirectory", variables);
        var prior = variables.ToDictionary(variable => variable, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var variable in variables) Environment.SetEnvironmentVariable(variable, "set-" + variable);
            var settings = new ConfigurationManager();
            settings.AddEnvironmentVariables();
            RuntimeEnvConfiguration.AddBootstrapOverrides(settings, Path.Combine(root, "missing.env"));
            var read = variables.Where(variable => settings[variable.Replace("__", ":", StringComparison.Ordinal)] == "set-" + variable);
            Assert.Equal(variables, read);
        }
        finally { foreach (var (variable, value) in prior) Environment.SetEnvironmentVariable(variable, value); }
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory != null && !File.Exists(Path.Combine(directory.FullName, "allstarr.sln"))) directory = directory.Parent;
        return directory?.FullName ?? throw new DirectoryNotFoundException("The repository root was not found.");
    }

    public void Dispose() { if (Directory.Exists(root)) Directory.Delete(root, true); }
}
