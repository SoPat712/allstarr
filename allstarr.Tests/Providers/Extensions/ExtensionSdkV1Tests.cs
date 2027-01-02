using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using allstarr.Providers.Extensions;
using allstarr.Providers.Contracts;
using allstarr.Core.Storage;

namespace allstarr.Tests;

public sealed class ExtensionSdkV1Tests : IDisposable
{
    [Fact]
    public void LegacyMatchingDeclarationsDoNotRestrictSourceModes()
    {
        var automatic = ExtensionSdkV1.ParseManifest(Manifest());
        Assert.Equal(ProviderUseMode.Automatic, automatic.DefaultUseMode);
        var manual = ExtensionSdkV1.ParseManifest(Manifest().Replace("\"sdkVersion\":\"1\"",
            "\"sdkVersion\":\"1\",\"matchingMode\":\"manualOnly\""));
        Assert.Equal(ProviderUseMode.Automatic, manual.DefaultUseMode);
        Assert.Equal(ProviderUseMode.ManualOnly, ExtensionSdkV1.ParseManifest(Manifest().Replace(
            "\"sdkVersion\":\"1\"", "\"sdkVersion\":\"1\",\"matchingMode\":\"manualOnly\",\"defaultUseMode\":\"manualOnly\"")).DefaultUseMode);
    }
    [Fact]
    public void ParseManifest_ValidatesSignedSessionConfiguration()
    {
        var manifest = ExtensionSdkV1.ParseManifest("""
            {
              "id":"signed-demo","displayName":"Signed demo","version":"1.0.0","sdkVersion":"1","entryPoint":"index.js",
              "capabilities":[{"kind":"Metadata","hooks":["searchTracks"],"accountScopes":[],"accountRequired":false}],
              "permissions":[{"kind":"Network","value":"https://api.example.test/","required":true}],
              "requiredRuntimeFeatures":["signedSession@1","sessionGrant@1"],
              "signedSession":{"namespace":"demo-v1","baseUrl":"https://api.example.test/v1","appVersion":"demo@1.0.0","headerPrefix":"X-Demo-","endpoints":{"refresh":"/session/refresh"}}
            }
            """);

        Assert.NotNull(manifest.SignedSession);
        Assert.Equal("demo-v1", manifest.SignedSession.Namespace);
        Assert.Equal("X-Demo-", manifest.SignedSession.HeaderPrefix);
        Assert.Equal("/session/refresh", manifest.SignedSession.Endpoints.Refresh);
        Assert.Equal(300, manifest.SignedSession.TimeWindowSeconds);
    }

    private readonly string _root = Path.Combine(Path.GetTempPath(), "allstarr-extension-sdk", Guid.NewGuid().ToString("N"));

    [Fact]
    public void Manifest_RequiresTypedHooksScopesAndReviewablePermissions()
    {
        var manifest = ExtensionSdkV1.ParseManifest(Manifest());

        Assert.Equal("fixture-provider", manifest.Id);
        Assert.Equal("1", manifest.SdkVersion);
        Assert.Single(manifest.Capabilities);
        Assert.Equal("https://api.example.test/", manifest.Permissions.Single(item => item.Kind == ExtensionPermissionKind.Network).Value);
        Assert.Contains(manifest.Permissions, item => item is { Kind: ExtensionPermissionKind.Secret, Value: "accountToken", Required: true });
    }

    [Theory]
    [InlineData("user", ProviderAccountScope.Personal)]
    [InlineData("personal", ProviderAccountScope.Personal)]
    [InlineData("global", ProviderAccountScope.Shared)]
    [InlineData("shared", ProviderAccountScope.Shared)]
    public void Manifest_MapsAccountScopeAtTheCompatibilityBoundary(string scope, ProviderAccountScope expected)
    {
        var manifest = ExtensionSdkV1.ParseManifest(Manifest().Replace(
            "\"accountScopes\":[\"user\"]", $"\"accountScopes\":[\"{scope}\"]"));
        Assert.Equal(expected, Assert.Single(Assert.Single(manifest.Capabilities).AccountScopes));
    }

    [Theory]
    [InlineData("https://*.example.test/", true)]
    [InlineData("https://*.com/", false)]
    [InlineData("https://*./", false)]
    public void Manifest_AWildcardNeedsASiteNotOnlyAnEnding(string origin, bool accepted)
    {
        var manifest = Manifest().Replace("https://api.example.test/", origin);
        if (accepted) Assert.Contains(ExtensionSdkV1.ParseManifest(manifest).Permissions, permission => permission.Value == origin);
        else Assert.Throws<ExtensionSdkValidationException>(() => ExtensionSdkV1.ParseManifest(manifest));
    }

    [Fact]
    public void Manifest_RejectsLibraryAccountScope()
    {
        var error = Assert.Throws<ExtensionSdkValidationException>(() => ExtensionSdkV1.ParseManifest(
            Manifest().Replace("\"accountScopes\":[\"user\"]", "\"accountScopes\":[\"library\"]")));
        Assert.Contains("account scope", error.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Manifest_AllowsPublicCapabilityToOptOutOfAccountRequirement()
    {
        var manifest = ExtensionSdkV1.ParseManifest(Manifest().Replace(
            "\"accountScopes\":[\"user\"]", "\"accountScopes\":[],\"accountRequired\":false"));

        Assert.False(manifest.Capabilities.Single().AccountRequired);
        Assert.Empty(manifest.Capabilities.Single().AccountScopes);
    }

    [Theory]
    [InlineData("../index.js")]
    [InlineData("https://api.example.test/v1")]
    [InlineData("http://api.example.test/")]
    public void Manifest_RejectsUnsafeEntryPointOrNetworkPermission(string value)
    {
        var json = value.EndsWith("index.js", StringComparison.Ordinal)
            ? Manifest().Replace("\"entryPoint\":\"index.js\"", $"\"entryPoint\":\"{value}\"")
            : Manifest().Replace("https://api.example.test/", value);

        Assert.Throws<ExtensionSdkValidationException>(() => ExtensionSdkV1.ParseManifest(json));
    }

    [Fact]
    public void Manifest_RejectsUnboundedDisplayNamesAndPermissionSets()
    {
        Assert.Throws<ExtensionSdkValidationException>(() => ExtensionSdkV1.ParseManifest(
            Manifest().Replace("Fixture", new string('x', 101), StringComparison.Ordinal)));
        var permissions = string.Join(',', Enumerable.Range(0, 65)
            .Select(index => $$"""{"kind":"cache","value":"cacheKey{{index}}","required":false}"""));
        var json = Manifest().Replace(
            "[{\"kind\":\"network\",\"value\":\"https://api.example.test/\",\"required\":true},{\"kind\":\"secret\",\"value\":\"accountToken\",\"required\":true},{\"kind\":\"cache\",\"value\":\"metadataCache\",\"required\":false}]",
            $"[{permissions}]", StringComparison.Ordinal);
        Assert.Throws<ExtensionSdkValidationException>(() => ExtensionSdkV1.ParseManifest(json));
    }

    [Fact]
    public void VerifyArchive_RequiresExactChecksumAndSafeBoundedLayout()
    {
        Directory.CreateDirectory(_root);
        var archivePath = Path.Combine(_root, "package.zip");
        using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
        {
            Write(archive, "manifest.json", Manifest());
            Write(archive, "index.js", "registerExtension({});");
            Write(archive, "assets/icon.svg", "<svg/>");
        }
        var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(archivePath))).ToLowerInvariant();

        var verified = ExtensionSdkV1.VerifyArchive(archivePath, hash, Path.Combine(_root, "staged"));

        Assert.Equal(hash, verified.Sha256);
        Assert.Equal(64, verified.ContentSha256.Length);
        File.AppendAllText(Path.Combine(verified.PackageRoot, "index.js"), "// tampered");
        Assert.NotEqual(verified.ContentSha256,
            ExtensionSdkV1.ComputePackageContentSha256(verified.PackageRoot));
        Assert.Equal(3, Directory.GetFiles(verified.PackageRoot, "*", SearchOption.AllDirectories).Length);
        Assert.Throws<ExtensionSdkValidationException>(() =>
            ExtensionSdkV1.VerifyArchive(archivePath, new string('0', 64), Path.Combine(_root, "bad")));
    }

    [Theory]
    [InlineData("COPYING")]
    [InlineData("NOTICE")]
    public void VerifyArchive_PreservesRootLegalFilesAndTheirInstalledContentHash(string changedFile)
    {
        Directory.CreateDirectory(_root);
        var archivePath = Path.Combine(_root, "package.zip");
        var legalFiles = new Dictionary<string, byte[]>
        {
            ["COPYING"] = Encoding.UTF8.GetBytes("GNU GENERAL PUBLIC LICENSE\r\nVersion 3, 29 June 2007\r\nCopyright © 2007 Free Software Foundation, Inc.\r\n"),
            ["NOTICE"] = Encoding.UTF8.GetBytes("Fixture Extension\nCopyright 2026 Example\n\nSPDX-License-Identifier: LGPL-3.0-only\nSee LICENSE and COPYING for the complete terms.\n\n")
        };
        using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
        {
            Write(archive, "manifest.json", Manifest());
            Write(archive, "index.js", "registerExtension({});");
            Write(archive, "icon.png", "image");
            Write(archive, "LICENSE", "SPDX-License-Identifier: LGPL-3.0-only\nSee COPYING for the license text.\n");
            foreach (var (name, bytes) in legalFiles)
            {
                using var stream = archive.CreateEntry(name).Open();
                stream.Write(bytes);
            }
        }
        var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(archivePath))).ToLowerInvariant();
        var verified = ExtensionSdkV1.VerifyArchive(archivePath, hash, Path.Combine(_root, "staged"));
        var installed = Path.Combine(_root, "installed");
        Directory.Move(verified.PackageRoot, installed);

        Assert.Equal(hash, verified.Sha256);
        Assert.Equal(6, Directory.GetFiles(installed, "*", SearchOption.AllDirectories).Length);
        foreach (var (name, bytes) in legalFiles)
            Assert.Equal(bytes, File.ReadAllBytes(Path.Combine(installed, name)));
        Assert.Equal(verified.ContentSha256, ExtensionSdkV1.ComputePackageContentSha256(installed));
        File.AppendAllText(Path.Combine(installed, changedFile), "Changed license notice.\n");
        Assert.NotEqual(verified.ContentSha256, ExtensionSdkV1.ComputePackageContentSha256(installed));
    }

    [Fact]
    public void VerifyArchive_RejectsTraversalAndUndeclaredExecutableLayout()
    {
        Directory.CreateDirectory(_root);
        foreach (var name in new[] { "../escape.js", "scripts/install.sh", "COPYING.js", "NOTICE.js", "legal/COPYING", "legal/NOTICE", "legal/COPYING.js", "legal/NOTICE.js" })
        {
            var archivePath = Path.Combine(_root, $"{Guid.NewGuid():N}.zip");
            using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
            {
                Write(archive, "manifest.json", Manifest());
                Write(archive, "index.js", "registerExtension({});");
                Write(archive, name, "bad");
            }
            var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(archivePath))).ToLowerInvariant();
            Assert.Throws<ExtensionSdkValidationException>(() =>
                ExtensionSdkV1.VerifyArchive(archivePath, hash, Path.Combine(_root, Guid.NewGuid().ToString("N"))));
        }
    }

    [Theory]
    [InlineData("COPYING.js")]
    [InlineData("NOTICE.js")]
    [InlineData("legal/COPYING")]
    [InlineData("legal/NOTICE")]
    [InlineData("legal/COPYING.js")]
    [InlineData("legal/NOTICE.js")]
    public void InstalledContents_RejectLegalNamesOutsideTheRootAllowlist(string name)
    {
        var installed = Path.Combine(_root, "installed");
        Directory.CreateDirectory(installed);
        File.WriteAllText(Path.Combine(installed, "manifest.json"), Manifest());
        File.WriteAllText(Path.Combine(installed, "index.js"), "registerExtension({});");
        var path = Path.Combine(installed, name);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "registerExtension({});");

        var error = Assert.Throws<ExtensionSdkValidationException>(() => ExtensionSdkV1.ComputePackageContentSha256(installed));
        Assert.Equal("Extension package contents no longer match the SDK v1 layout.", error.Message);
    }

    [Fact]
    public void VerifyArchive_AdaptsSpotiFlacManifestAndIconLayout()
    {
        Directory.CreateDirectory(_root);
        var archivePath = Path.Combine(_root, "spotiflac.sflx");
        using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
        {
            Write(archive, "manifest.json", """
                {"name":"demo","displayName":"Demo","version":"1.2.3","description":"Fixture",
                 "author":"Example","icon":"icon.jpg","type":["metadata_provider"],
                 "settings":[{"key":"mediaUserToken","label":"Media user token","type":"password","required":true},
                             {"key":"storefront","label":"Storefront","description":"Apple Music storefront code (e.g. us, gb, jp, id).","type":"select","options":["us","ca"],"default":"us"}],
                 "qualityOptions":[{"id":"lossless","label":"Lossless","kind":"lossless"}],
                 "permissions":{"network":["api.example.test","*.example.test"],"storage":true}}
                """);
            Write(archive, "index.js", "registerExtension({customSearch:function(){return [];},getTrack:function(id){return {id:id,name:'Demo',artists:['Artist']};}});");
            Write(archive, "icon.jpg", "image");
        }
        var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(archivePath))).ToLowerInvariant();

        var verified = ExtensionSdkV1.VerifyArchive(archivePath, hash, Path.Combine(_root, "spotiflac-staged"));

        Assert.Equal("spotiflac-demo", verified.Manifest.Id);
        Assert.All(verified.Manifest.Capabilities.Where(capability => capability.Kind != ProviderCapabilityKind.Health), capability =>
        {
            Assert.True(capability.AccountRequired);
            Assert.Contains(ProviderAccountScope.Personal, capability.AccountScopes);
        });
        Assert.Equal("icon.jpg", verified.Manifest.IconPath);
        Assert.Equal("Example", verified.Manifest.Author);
        Assert.Equal(2, verified.Manifest.Settings!.Count);
        Assert.True(verified.Manifest.Settings.Single(item => item.Key == "mediaUserToken").Sensitive);
        Assert.Equal(["us", "ca"], verified.Manifest.Settings.Single(item => item.Key == "storefront").Choices);
        Assert.Equal("Apple Music storefront code (e.g. us, gb, jp, id).",
            verified.Manifest.Settings.Single(item => item.Key == "storefront").Description);
        Assert.Equal("lossless", Assert.Single(verified.Manifest.QualityOptions!).Id);
        Assert.Equal("lossless", Assert.Single(verified.Manifest.QualityOptions!).Kind);
        Assert.Contains(verified.Manifest.Permissions, item => item is
        { Kind: ExtensionPermissionKind.Secret, Value: "mediaUserToken", Required: true });
        Assert.Contains(verified.Manifest.Permissions, item => item is { Kind: ExtensionPermissionKind.Cache, Value: "*" });
        Assert.Contains(verified.Manifest.Permissions, item => item.Value == "https://*.example.test/");
        Assert.True(SpotiFlacExtensionCompatibility.IsNormalizedManifest(
            File.ReadAllText(Path.Combine(verified.PackageRoot, "manifest.json"))));
    }

    [Fact]
    public void VerifyArchive_JioSaavnKeepsConfigurationAndExcludesActionButtons()
    {
        Directory.CreateDirectory(_root);
        var archivePath = Path.Combine(_root, "jiosaavn.sflx");
        using (var archive = ZipFile.Open(archivePath, ZipArchiveMode.Create))
        {
            Write(archive, "manifest.json", File.ReadAllText(Path.Combine(AppContext.BaseDirectory,
                "Fixtures", "Extensions", "Registry", "jiosaavn.json")));
            Write(archive, "index.js", "registerExtension({download:function(){}});");
            Write(archive, "icon.png", "image");
        }
        var hash = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(archivePath))).ToLowerInvariant();

        var verified = ExtensionSdkV1.VerifyArchive(archivePath, hash, Path.Combine(_root, "jiosaavn-staged"));

        Assert.Equal("1.0.6", verified.Manifest.Version);
        var language = Assert.Single(verified.Manifest.Settings!);
        Assert.Equal("lang", language.Key);
        Assert.Equal("\"english\"", language.DefaultJson);
        Assert.All(verified.Manifest.Capabilities, capability => Assert.False(capability.AccountRequired));
        Assert.DoesNotContain(verified.Manifest.Permissions, permission => permission.Value == "clear_cache");
        var normalized = File.ReadAllText(Path.Combine(verified.PackageRoot, "manifest.json"));
        Assert.Equal("{\"lang\":\"english\"}", SpotiFlacExtensionCompatibility.SettingsJson(normalized));
    }

    [Fact]
    public void SpotiFlacActionButtons_DoNotRequireAnAccountOrSecretPermission()
    {
        const string original = """
            {"name":"buttons","version":"1.0.0","type":["metadata_provider"],"permissions":{},
             "settings":[{"key":"clear_token","type":"button","secret":true,"required":true,"default":"action","action":"clear"}]}
            """;
        var normalized = SpotiFlacExtensionCompatibility.NormalizeManifest(original, "registerExtension({getTrack:function(){}});");
        var manifest = ExtensionSdkV1.ParseManifest(normalized);

        Assert.Empty(manifest.Settings!);
        Assert.Empty(manifest.Permissions);
        var capability = Assert.Single(manifest.Capabilities);
        Assert.False(capability.AccountRequired);
        Assert.Empty(capability.AccountScopes);
        Assert.Equal("{}", SpotiFlacExtensionCompatibility.SettingsJson(normalized));
    }

    [Fact]
    public void SpotiFlacConfigurationKeys_StillRequireLowerCamelCase()
    {
        const string original = """
            {"name":"settings","version":"1.0.0","type":["metadata_provider"],"permissions":{},
             "settings":[{"key":"invalid_key","type":"string"}]}
            """;
        var normalized = SpotiFlacExtensionCompatibility.NormalizeManifest(original, "registerExtension({getTrack:function(){}});");
        Assert.Throws<ExtensionSdkValidationException>(() => ExtensionSdkV1.ParseManifest(normalized));
    }

    private static string Manifest() => """
        {"id":"fixture-provider","displayName":"Fixture","version":"1.2.3","sdkVersion":"1","entryPoint":"index.js",
         "capabilities":[{"kind":"metadata","hooks":["searchTracks","getTrack"],"accountScopes":["user"]}],
         "permissions":[{"kind":"network","value":"https://api.example.test/","required":true},{"kind":"secret","value":"accountToken","required":true},{"kind":"cache","value":"metadataCache","required":false}]}
        """;

    private static void Write(ZipArchive archive, string name, string content)
    {
        var entry = archive.CreateEntry(name);
        using var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false));
        writer.Write(content);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }
}
