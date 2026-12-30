using allstarr.Core.Operations;
using allstarr.Core.Providers;
using allstarr.Services.Admin;
using allstarr.Core.Playback;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Acornima.Ast;
using Jint;
using Jint.Native;
using Jint.Runtime;
using allstarr.Core.Extensions;
using allstarr.Core.Capabilities;
using allstarr.Core.Protocols;
using allstarr.Models.Domain;
using allstarr.Models.Search;
using allstarr.Core.Storage;
using Microsoft.AspNetCore.DataProtection;

namespace allstarr.Services.Common;

public class ExtensionManager : IDisposable
{
    /// <summary>Registry and package downloads an administrator chose; these may follow redirects.</summary>
    public const string PackageHttpClientName = "ExtensionPackages";
    private const int MaximumExtensionIdLength = 128;
    private const int MaximumRegistryBytes = 4 * 1024 * 1024;
    private static readonly Regex ExtensionIdPattern = new(
        "^[a-z0-9]+(?:-[a-z0-9]+)*$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<ExtensionManager> _logger;
    private readonly IConfiguration _configuration;
    private readonly string _extensionsDir;
    private readonly ExtensionControlPlaneService? _controlPlane;

    private readonly ConcurrentDictionary<string, ExtensionSandbox> _activeExtensions = new();
    // The last failure per catalog, so a broken one is reported once rather than on every store load.
    private readonly ConcurrentDictionary<string, string> _registryFailures = new(StringComparer.Ordinal);
    private readonly Microsoft.Extensions.Caching.Memory.MemoryCache _packageChecksumCache = new(
        new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions
        {
            SizeLimit = 256
        });

    public ExtensionManager(
        IHttpClientFactory httpClientFactory,
        ILogger<ExtensionManager> logger,
        IConfiguration configuration,
        ExtensionControlPlaneService? controlPlane = null)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
        _configuration = configuration;
        _controlPlane = controlPlane;
        _extensionsDir = Path.GetFullPath(
            _configuration["Extensions:Directory"] ??
            Path.Combine(Directory.GetCurrentDirectory(), "extensions"));

        if (!Directory.Exists(_extensionsDir))
        {
            Directory.CreateDirectory(_extensionsDir);
        }

    }

    public IReadOnlyCollection<ExtensionSandbox> GetActiveExtensions() => _activeExtensions.Values.ToList();

    public bool RemoteInstallEnabled =>
        _configuration.GetValue("Extensions:AllowRemoteInstall", false);

    public bool IsTrustedInstallClient(IPAddress? remoteIp)
    {
        var normalized = remoteIp == null ? null : AdminNetworkBindingPolicy.NormalizeAddress(remoteIp);
        return AdminNetworkBindingPolicy.IsRemoteIpAllowed(
                   remoteIp, AdminNetworkBindingPolicy.ParseTrustedSubnets(_configuration)) ||
               normalized != null && AdminNetworkBindingPolicy.ResolveContainerGateways(_configuration).Contains(normalized);
    }

    public ExtensionSandbox? GetExtension(string id)
    {
        return TryValidateExtensionId(id, out var validId) &&
               _activeExtensions.TryGetValue(validId, out var sandbox)
            ? sandbox
            : null;
    }

    public async Task<ExtensionStoreResponse> FetchStoreCatalogAsync(CancellationToken cancellationToken = default)
    {
        var catalog = new ExtensionStoreResponse();
        var registries = _controlPlane == null
            ? Array.Empty<ExtensionRegistryRecord>()
            : (await _controlPlane.ListRegistriesAsync(cancellationToken)).Where(item => item.Enabled).ToArray();
        var packages = _controlPlane == null
            ? Array.Empty<ExtensionPackageRecord>()
            : (await _controlPlane.ListPackagesAsync(cancellationToken: cancellationToken)).ToArray();
        catalog.Repositories.AddRange(registries.Select(item => item.RegistryUrl));

        using var client = _httpClientFactory.CreateClient(PackageHttpClientName);
        client.Timeout = TimeSpan.FromSeconds(15);

        foreach (var registry in registries)
        {
            var repo = registry.RegistryUrl;
            try
            {
                using var response = await client.GetAsync(repo, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                if (!response.IsSuccessStatusCode)
                    throw new InvalidDataException(
                        $"Extension registry returned HTTP {(int)response.StatusCode} ({response.ReasonPhrase}).");
                var json = await ReadRegistryJsonAsync(response.Content, cancellationToken);
                var parsedItems = ParseStoreRegistry(json, repo);
                foreach (var item in parsedItems)
                {
                    if (item.PackageFormat == SpotiFlacExtensionCompatibility.Marker && string.IsNullOrEmpty(item.Sha256))
                        item.Sha256 = await ResolveRemotePackageSha256Async(client, item.DownloadUrl, cancellationToken);
                    item.RegistryId = registry.Id;
                    item.IsInstalled = packages.Any(package => package.ExtensionId == item.Id &&
                                                               package.State != ExtensionPackageState.Uninstalled &&
                                                               package.State != ExtensionPackageState.RolledBack);
                    item.IsEnabled = packages.Any(package => package.ExtensionId == item.Id &&
                                                             package.State == ExtensionPackageState.Active);
                    catalog.Items.Add(item);
                }
                if (_registryFailures.TryRemove(repo, out _))
                    _logger.LogInformation("Extension store registry {Repo} is reachable again", repo);
            }
            catch (Exception ex)
            {
                var failure = $"{ex.GetType().FullName}: {ex.Message}";
                if (_registryFailures.TryGetValue(repo, out var previous) && previous == failure)
                    _logger.LogDebug(ex, "Extension store registry {Repo} is still failing", repo);
                else
                    _logger.LogError(ex, "Failed to fetch extension store registry from {Repo}", repo);
                _registryFailures[repo] = failure;
                catalog.Errors.Add(new ExtensionStoreError
                {
                    Repository = repo,
                    Message = ex.Message
                });
            }
        }

        catalog.Items = catalog.Items
            .GroupBy(item => item.Id, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .OrderBy(item => item.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return catalog;
    }

    public async Task<int> ValidateStoreRegistryAsync(
        string registryUrl,
        CancellationToken cancellationToken = default)
    {
        if (!OutboundRequestGuard.TryCreateSafeHttpUri(registryUrl, out var registryUri, out var reason) ||
            registryUri!.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(registryUri.Fragment))
        {
            throw new InvalidDataException(
                $"Registry URL must be a public HTTPS JSON document without credentials or a fragment: {reason}.");
        }

        if (registryUri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) &&
            registryUri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries).Length == 2)
        {
            throw new InvalidDataException(
                "That is a GitHub project page, not its extension catalog. Use the project's raw registry.json URL. Allstarr supports both native Allstarr catalogs and SpotiFLAC catalogs.");
        }

        if (registryUri.Host.Equals("raw.githubusercontent.com", StringComparison.OrdinalIgnoreCase) &&
            registryUri.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries).Length < 4)
        {
            throw new InvalidDataException(
                "That raw GitHub URL points to a project folder, and folders return 404. Use the complete registry.json URL, including the branch name—for this store: https://raw.githubusercontent.com/spotiflacapp/SpotiFLAC-Extension/main/registry.json");
        }

        using var client = _httpClientFactory.CreateClient(PackageHttpClientName);
        client.Timeout = TimeSpan.FromSeconds(5);
        using var response = await client.GetAsync(
            registryUri,
            HttpCompletionOption.ResponseHeadersRead,
            cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            throw new InvalidDataException(
                $"Catalog URL returned HTTP {(int)response.StatusCode} ({response.ReasonPhrase}). Check that the complete URL ends with the catalog JSON filename.");
        }

        var json = await ReadRegistryJsonAsync(response.Content, cancellationToken);
        List<StoreExtensionItem> items;
        try
        {
            items = ParseStoreRegistry(json, registryUri.AbsoluteUri);
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException(
                "Registry URL did not return JSON. Enter a direct URL to an Allstarr registry JSON document, not a repository or file-view page.",
                exception);
        }

        if (items.Count == 0)
        {
            throw new InvalidDataException(
                "This catalog does not contain Allstarr or SpotiFLAC extension packages.");
        }

        var compatible = items.FirstOrDefault(item => item.PackageFormat == SpotiFlacExtensionCompatibility.Marker && string.IsNullOrEmpty(item.Sha256));
        if (compatible != null)
            compatible.Sha256 = await ResolveRemotePackageSha256Async(client, compatible.DownloadUrl, cancellationToken);

        return items.Count;
    }

    private async Task<string> ResolveRemotePackageSha256Async(
        HttpClient client,
        string downloadUrl,
        CancellationToken cancellationToken)
    {
        if (_packageChecksumCache.TryGetValue(downloadUrl, out var cachedValue) &&
            cachedValue is string cached)
        {
            return cached;
        }
        using var response = await client.GetAsync(downloadUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength > ExtensionSdkV1.MaximumArchiveBytes)
            throw new InvalidDataException("SpotiFLAC extension package exceeds the supported size limit.");
        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = new byte[64 * 1024];
        long total = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken)) > 0)
        {
            total += read;
            if (total > ExtensionSdkV1.MaximumArchiveBytes)
                throw new InvalidDataException("SpotiFLAC extension package exceeds the supported size limit.");
            hash.AppendData(buffer, 0, read);
        }
        if (total == 0) throw new InvalidDataException("SpotiFLAC extension package is empty.");
        var checksum = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
        Microsoft.Extensions.Caching.Memory.CacheExtensions.Set(
            _packageChecksumCache,
            downloadUrl,
            checksum,
            new Microsoft.Extensions.Caching.Memory.MemoryCacheEntryOptions
            {
                AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(30),
                Size = 1
            });
        return checksum;
    }

    public void Dispose()
    {
        _packageChecksumCache.Dispose();
        GC.SuppressFinalize(this);
    }

    private static async Task<string> ReadRegistryJsonAsync(
        HttpContent content,
        CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength > MaximumRegistryBytes)
            throw new InvalidDataException("Extension registry exceeds 4 MiB.");
        await using var stream = await content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream);
        var buffer = new char[64 * 1024];
        var jsonBuilder = new StringBuilder();
        int read;
        while ((read = await reader.ReadAsync(buffer.AsMemory(), cancellationToken)) > 0)
        {
            if (jsonBuilder.Length + read > MaximumRegistryBytes)
                throw new InvalidDataException("Extension registry exceeds 4 MiB.");
            jsonBuilder.Append(buffer, 0, read);
        }

        return jsonBuilder.ToString();
    }

    public async Task<ExtensionPackageRecord> StageExtensionAsync(
        string downloadUrl,
        string expectedSha256,
        Guid? registryId = null,
        bool trustedAdminRequest = false,
        CancellationToken cancellationToken = default)
    {
        if (!RemoteInstallEnabled && !trustedAdminRequest)
        {
            throw new UnauthorizedAccessException(
                "Package installation is limited to this server and trusted admin networks unless Extensions:AllowRemoteInstall=true.");
        }
        if (_controlPlane == null) throw new InvalidOperationException("The extension control plane is unavailable.");
        return await DownloadPackageAsync(downloadUrl, expectedSha256,
            verified => _controlPlane.StageAsync(verified, registryId, cancellationToken), cancellationToken);
    }

    public async Task<ExtensionPackageRecord> RetryExtensionAsync(
        Guid packageId,
        long expectedRevision,
        bool trustedAdminRequest = false,
        CancellationToken cancellationToken = default)
    {
        if (_controlPlane == null) throw new InvalidOperationException("The extension control plane is unavailable.");
        var package = (await _controlPlane.ListPackagesAsync(cancellationToken: cancellationToken))
            .SingleOrDefault(item => item.Id == packageId)
            ?? throw new KeyNotFoundException("Extension package not found.");
        if (package.Revision != expectedRevision)
            throw new Microsoft.EntityFrameworkCore.DbUpdateConcurrencyException("The extension package changed before retry.");
        if (package.State != ExtensionPackageState.Failed)
            throw new InvalidOperationException("Only a failed package can be retried.");
        ExtensionRuntimeCoordinator.ValidateRuntimeFeatures(ExtensionSdkV1.ParseManifest(package.ManifestJson));
        if (Directory.Exists(EnsureContainedPath(package.PackagePath)))
            return await _controlPlane.RetryAsync(packageId, expectedRevision, cancellationToken: cancellationToken);
        if (!package.RegistryId.HasValue)
            throw new InvalidOperationException("This local package's files are unavailable. Install the extension again from its registry.");
        if (!RemoteInstallEnabled && !trustedAdminRequest)
            throw new UnauthorizedAccessException("Restoring package files is limited to this server and trusted admin networks.");
        var registry = (await _controlPlane.ListRegistriesAsync(cancellationToken))
            .SingleOrDefault(item => item.Id == package.RegistryId && item.Enabled)
            ?? throw new InvalidOperationException("Enable this package's registry before retrying.");
        var items = await ReadCatalogAsync(registry, cancellationToken);
        var item = items.SingleOrDefault(item => item.Id == package.ExtensionId && item.Version == package.Version)
            ?? throw new InvalidOperationException("The registry no longer offers this package version. Install an available version and review its permissions.");
        if (!string.IsNullOrEmpty(item.Sha256) && !item.Sha256.Equals(package.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new ExtensionSdkValidationException("The registry checksum changed for this version. Retry cannot replace the verified package.");
        return await DownloadPackageAsync(item.DownloadUrl, package.Sha256,
            verified => _controlPlane.RetryAsync(packageId, expectedRevision, verified, cancellationToken), cancellationToken);
    }

    /// <summary>What one catalog offers now. An entry without a checksum of its own keeps it empty.</summary>
    internal async Task<IReadOnlyList<StoreExtensionItem>> ReadCatalogAsync(ExtensionRegistryRecord registry, CancellationToken cancellationToken)
    {
        using var client = _httpClientFactory.CreateClient(PackageHttpClientName);
        client.Timeout = TimeSpan.FromSeconds(15);
        using var response = await client.GetAsync(registry.RegistryUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        var items = ParseStoreRegistry(await ReadRegistryJsonAsync(response.Content, cancellationToken), registry.RegistryUrl);
        foreach (var item in items) item.RegistryId = registry.Id;
        return items;
    }

    /// <summary>
    /// Downloads the version an extension's own catalog offers and stages it with the checks every update takes. Another
    /// catalog that offers the same extension is never used, and the package has to be the version the catalog named.
    /// </summary>
    internal async Task<ExtensionPackageRecord> StageUpdateAsync(
        ExtensionPackageRecord running, StoreExtensionItem offered, CancellationToken cancellationToken)
    {
        if (_controlPlane == null) throw new InvalidOperationException("The extension control plane is unavailable.");
        if (offered.RegistryId == null || offered.RegistryId != running.RegistryId || offered.Id != running.ExtensionId)
            throw new InvalidOperationException("An extension updates itself only from the catalog it was installed from.");
        var sha256 = offered.Sha256;
        if (offered.PackageFormat == SpotiFlacExtensionCompatibility.Marker && string.IsNullOrEmpty(sha256))
        {
            // Some catalogs keep one address for every version, so a checksum remembered from the version before is no use.
            _packageChecksumCache.Remove(offered.DownloadUrl);
            using var client = _httpClientFactory.CreateClient(PackageHttpClientName);
            client.Timeout = TimeSpan.FromSeconds(15);
            sha256 = await ResolveRemotePackageSha256Async(client, offered.DownloadUrl, cancellationToken);
        }
        return await DownloadPackageAsync(offered.DownloadUrl, sha256, verified =>
            verified.Manifest.Id == running.ExtensionId && verified.Manifest.Version == offered.Version
                ? _controlPlane.StageAsync(verified, running.RegistryId, cancellationToken)
                : throw new ExtensionSdkValidationException("The package isn't the version its catalog offers."), cancellationToken);
    }

    private async Task<ExtensionPackageRecord> DownloadPackageAsync(
        string downloadUrl,
        string expectedSha256,
        Func<VerifiedExtensionPackage, Task<ExtensionPackageRecord>> stage,
        CancellationToken cancellationToken)
    {
        if (!OutboundRequestGuard.TryCreateSafeHttpUri(downloadUrl, out var packageUri, out _) ||
            packageUri!.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(packageUri.Fragment))
            throw new ArgumentException("An HTTPS package URL without credentials or a fragment is required.", nameof(downloadUrl));

        string? stagingDirectory = null;
        try
        {
            using var client = _httpClientFactory.CreateClient(PackageHttpClientName);
            client.Timeout = TimeSpan.FromSeconds(15);
            var stagingName = $".install-{Guid.NewGuid():N}";
            stagingDirectory = ResolveContainedPath(stagingName);
            var archivePath = ResolveContainedPath(Path.Combine(stagingName, "package.zip"));
            var extractedDirectory = ResolveContainedPath(Path.Combine(stagingName, "extracted"));
            Directory.CreateDirectory(stagingDirectory);
            using (var response = await client.GetAsync(packageUri, HttpCompletionOption.ResponseHeadersRead, cancellationToken))
            {
                response.EnsureSuccessStatusCode();
                if (response.Content.Headers.ContentLength > ExtensionSdkV1.MaximumArchiveBytes)
                    throw new ExtensionSdkValidationException("Extension archive exceeds the SDK v1 size limit.");
                await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
                await using var target = new FileStream(archivePath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                var buffer = new byte[64 * 1024];
                long total = 0;
                int read;
                while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
                {
                    total += read;
                    if (total > ExtensionSdkV1.MaximumArchiveBytes)
                        throw new ExtensionSdkValidationException("Extension archive exceeds the SDK v1 size limit.");
                    await target.WriteAsync(buffer.AsMemory(0, read), cancellationToken);
                }
            }
            var verified = ExtensionSdkV1.VerifyArchive(archivePath, expectedSha256, extractedDirectory);
            var package = await stage(verified);
            File.Delete(archivePath);
            stagingDirectory = null;
            return package;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to stage verified extension package");
            throw;
        }
        finally
        {
            if (stagingDirectory != null && Directory.Exists(stagingDirectory))
            {
                try
                {
                    Directory.Delete(EnsureContainedPath(stagingDirectory), true);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to clean extension staging directory {Path}", stagingDirectory);
                }
            }
        }
    }

    public static List<StoreExtensionItem> ParseStoreRegistry(string json, string repoUrl = "")
    {
        var items = new List<StoreExtensionItem>();
        using var doc = JsonDocument.Parse(json);

        if (!TryGetRegistryItems(doc.RootElement, out var registryItems))
        {
            return items;
        }

        foreach (var ext in registryItems.EnumerateArray())
        {
            if (ext.ValueKind != JsonValueKind.Object)
            {
                continue;
            }

            if (!TryValidateExtensionId(ReadString(ext, "id", "name", "slug"), out var id))
            {
                continue;
            }

            var name = ReadString(ext, "name", "id", "slug");
            var displayName = ReadString(ext, "displayName", "display_name", "title", "label", "name");
            var downloadUrl = ReadString(ext, "downloadUrl", "download_url", "zipUrl", "zip_url", "archiveUrl", "archive_url", "packageUrl", "package_url", "url");
            var sha256 = ReadString(ext, "sha256", "checksum", "packageSha256", "package_sha256");
            var isSpotiFlacPackage = downloadUrl.EndsWith(".sflx", StringComparison.OrdinalIgnoreCase) ||
                downloadUrl.EndsWith(".spotiflac-ext", StringComparison.OrdinalIgnoreCase);

            if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(downloadUrl) ||
                (!isSpotiFlacPackage && !Regex.IsMatch(sha256, "^[0-9a-fA-F]{64}$", RegexOptions.CultureInvariant)) ||
                !OutboundRequestGuard.TryCreateSafeHttpUri(downloadUrl, out var packageUri, out _) ||
                packageUri!.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(packageUri.Fragment))
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(name))
            {
                name = id;
            }

            if (string.IsNullOrWhiteSpace(displayName))
            {
                displayName = name;
            }

            var version = ReadString(ext, "version");
            var iconUrl = ReadString(ext, "iconUrl", "icon_url", "icon");
            if (!string.IsNullOrWhiteSpace(iconUrl) &&
                (!OutboundRequestGuard.TryCreateSafeHttpUri(iconUrl, out var parsedIcon, out _) ||
                 parsedIcon!.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(parsedIcon.Fragment)))
                iconUrl = string.Empty;
            items.Add(new StoreExtensionItem
            {
                Id = isSpotiFlacPackage && !id.StartsWith("spotiflac-", StringComparison.OrdinalIgnoreCase)
                    ? $"spotiflac-{id}"
                    : id,
                Name = name,
                DisplayName = displayName,
                Description = ReadString(ext, "description", "summary"),
                DownloadUrl = downloadUrl,
                Sha256 = sha256.ToLowerInvariant(),
                PackageFormat = isSpotiFlacPackage ? SpotiFlacExtensionCompatibility.Marker : "allstarr-v1",
                Version = string.IsNullOrWhiteSpace(version) ? "1.0.0" : version,
                RepoUrl = repoUrl,
                HomepageUrl = ReadString(ext, "homepage", "homepageUrl", "homepage_url", "repository", "repoUrl", "repo_url"),
                IconUrl = iconUrl,
                Types = ReadStringList(ext, "types", "type", "capabilities", "capability")
            });
        }

        return items
            .GroupBy(item => item.Id, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .ToList();
    }

    private static bool TryGetRegistryItems(JsonElement root, out JsonElement items)
    {
        if (root.ValueKind == JsonValueKind.Array)
        {
            items = root;
            return true;
        }

        foreach (var key in new[] { "extensions", "items", "plugins", "packages" })
        {
            if (root.TryGetProperty(key, out items) && items.ValueKind == JsonValueKind.Array)
            {
                return true;
            }
        }

        items = default;
        return false;
    }

    private static string ReadString(JsonElement element, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (element.TryGetProperty(key, out var value))
            {
                if (value.ValueKind == JsonValueKind.String)
                {
                    return value.GetString() ?? string.Empty;
                }

                if (value.ValueKind == JsonValueKind.Number ||
                    value.ValueKind == JsonValueKind.True ||
                    value.ValueKind == JsonValueKind.False)
                {
                    return value.ToString();
                }
            }
        }

        return string.Empty;
    }

    private static List<string> ReadStringList(JsonElement element, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (!element.TryGetProperty(key, out var value))
            {
                continue;
            }

            if (value.ValueKind == JsonValueKind.Array)
            {
                return value.EnumerateArray()
                    .Select(item => item.ValueKind == JsonValueKind.String ? item.GetString() : item.ToString())
                    .Where(item => !string.IsNullOrWhiteSpace(item))
                    .Select(item => item!)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }

            if (value.ValueKind == JsonValueKind.String)
            {
                return value.GetString()!
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }
        }

        return [];
    }

    private static bool TryValidateExtensionId(string? raw, out string id)
    {
        id = raw ?? string.Empty;
        if (id.Length == 0 || id.Length > MaximumExtensionIdLength)
        {
            return false;
        }

        return ExtensionIdPattern.IsMatch(id) &&
               !Path.IsPathRooted(id) &&
               id.IndexOf(Path.DirectorySeparatorChar) < 0 &&
               id.IndexOf(Path.AltDirectorySeparatorChar) < 0;
    }

    private string ResolveContainedPath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath))
        {
            throw new InvalidDataException("Extension path must be relative to the extension root.");
        }

        return EnsureContainedPath(Path.Combine(_extensionsDir, relativePath));
    }

    private string EnsureContainedPath(string path)
    {
        var fullPath = Path.GetFullPath(path);
        var relativePath = Path.GetRelativePath(_extensionsDir, fullPath);
        if (relativePath.Equals(".", StringComparison.Ordinal) ||
            Path.IsPathRooted(relativePath) ||
            relativePath.Equals("..", StringComparison.Ordinal) ||
            relativePath.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal) ||
            relativePath.StartsWith($"..{Path.AltDirectorySeparatorChar}", StringComparison.Ordinal))
        {
            throw new InvalidDataException("Extension path escapes the configured extension root.");
        }

        return fullPath;
    }

}

public class ExtensionStoreResponse
{
    public List<string> Repositories { get; set; } = [];
    public List<StoreExtensionItem> Items { get; set; } = [];
    public List<ExtensionStoreError> Errors { get; set; } = [];
}

public class ExtensionStoreError
{
    public string Repository { get; set; } = "";
    public string Message { get; set; } = "";
}

public class StoreExtensionItem
{
    public string Id { get; set; } = "";
    public string Name { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public string Description { get; set; } = "";
    public string DownloadUrl { get; set; } = "";
    public string Sha256 { get; set; } = "";
    public string Version { get; set; } = "";
    public string PackageFormat { get; set; } = "allstarr-v1";
    public Guid? RegistryId { get; set; }
    public bool IsInstalled { get; set; }
    public bool IsEnabled { get; set; }
    public string RepoUrl { get; set; } = "";
    public string HomepageUrl { get; set; } = "";
    public string IconUrl { get; set; } = "";
    public List<string> Types { get; set; } = [];
}

public sealed record ExtensionRuntimePermissionSet(
    IReadOnlySet<string> NetworkOrigins,
    IReadOnlySet<string> CacheKeys,
    IReadOnlySet<string> SecretKeys,
    Func<string, string?>? SecretResolver = null,
    Action<string, string>? LogSink = null,
    IReadOnlySet<string>? SettingKeys = null,
    Action<string, string, string>? SessionLogSink = null)
{
    public static ExtensionRuntimePermissionSet None { get; } = new(
        new HashSet<string>(StringComparer.Ordinal),
        new HashSet<string>(StringComparer.Ordinal),
        new HashSet<string>(StringComparer.Ordinal));
}

internal sealed record ExtensionBoundedHttpPayload(
    byte[] Bytes,
    string? ContentType);

public class ExtensionSandbox
{
    private const int MaximumHookResultCharacters = 4 * 1024 * 1024;
    private static readonly object InvocationLimitLogged = new();
    public string Id { get; }
    public string Name { get; }
    public string DisplayName { get; }
    public string Description { get; }
    public string Version { get; }
    public List<string> Types { get; } = new();

    // Each engine holds its own copy of the script's globals; host state (storage, cookies, sessions, cool-downs)
    // lives in the one shared bridge. The first engine takes every call it can, so a quiet extension behaves as one.
    private EngineSlot[] _slots;
    private readonly int _maximumEngines;
    private readonly object _slotsLock = new();
    private bool _closing;
    private bool _engineSetupFailed;
    // Read once and shared by the engines; a parsed script is several times the size of its text.
    private readonly Prepared<Script> _script;
    private readonly bool _isSpotiFlac;
    private readonly string _settingsJson;
    private readonly string _settingKeysJson;
    private readonly string _qualityOptionsJson;
    private readonly string _spotiFlacManifestJson;
    private EngineSlot Primary => Volatile.Read(ref _slots)[0];
    private readonly ILogger _logger;
    private readonly Action<string, string>? _logSink;
    private readonly Dictionary<(Guid? AccountId, ProviderCapabilityKind Capability),
        (bool Failing, DateTimeOffset LastLoggedAt, int RepeatedFailures)> _probeLogStates = new();
    private bool _cleanupCompleted;
    private readonly ExtensionHostBridge _hostBridge;
    private readonly TimeSpan _hookTimeout;
    private readonly TimeSpan _downloadTimeout;
    private readonly TimeProvider _timeProvider;
    internal TimeProvider Clock => _timeProvider;
    internal TimeSpan StreamResolutionTimeout { get; }
    internal bool AllowsProgressiveDownload { get; }
    internal bool AllowsImmutableFlacDownload { get; }
    /// <summary>The extension's own code treats a service's supporters differently, so signing in as one brings something.</summary>
    internal bool GivesSupportersMore { get; }
    internal ExtensionDeezerSpeculation? DeezerSpeculation { get; }

    public ExtensionSandbox(
        string folderPath,
        string manifestJson,
        string indexJs,
        IHttpClientFactory httpClientFactory,
        ILogger logger,
        ExtensionRuntimePermissionSet? permissions = null,
        string? runtimeStateDirectory = null,
        IDataProtector? sessionProtector = null,
        string? sessionStateDirectory = null,
        TimeSpan? hookTimeout = null,
        TimeSpan? downloadTimeout = null,
        TimeProvider? timeProvider = null,
        ExtensionExecutionOptions? executionOptions = null, MediaConversionGate? conversions = null,
        int engines = 1)
    {
        if (engines is < 1 or > ExtensionExecutionOptions.MaximumEnginesPerExtension)
            throw new ArgumentOutOfRangeException(nameof(engines));
        _maximumEngines = engines;
        _logger = logger;
        _logSink = permissions?.LogSink;
        _hookTimeout = hookTimeout ?? TimeSpan.FromSeconds(12);
        _downloadTimeout = downloadTimeout ?? TimeSpan.FromMinutes(5);
        _timeProvider = timeProvider ?? TimeProvider.System;
        StreamResolutionTimeout = (executionOptions ?? new()).GetStreamResolutionTimeout();
        AllowsProgressiveDownload = ExtensionProgressiveTransfer.IsEligible(indexJs);
        AllowsImmutableFlacDownload = ExtensionProgressiveTransfer.IsImmutableFlacEligible(indexJs);
        GivesSupportersMore = indexJs.Contains("supporter", StringComparison.OrdinalIgnoreCase);

        using var doc = JsonDocument.Parse(manifestJson);
        var root = doc.RootElement;
        Id = ReadManifestString(root, "id", "name");
        Name = Id;
        DisplayName = ReadManifestString(root, "displayName", "display_name", "title", "name");
        if (string.IsNullOrWhiteSpace(DisplayName))
        {
            DisplayName = Id;
        }
        Description = ReadManifestString(root, "description", "summary");
        Version = ReadManifestString(root, "version");
        if (string.IsNullOrWhiteSpace(Version))
        {
            Version = "1.0.0";
        }

        if (TryGetManifestProperty(root, out var typeEl, "types", "type", "capabilities", "capability"))
        {
            if (typeEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var t in typeEl.EnumerateArray())
                {
                    var type = t.ValueKind == JsonValueKind.String ? t.GetString() : t.ToString();
                    if (!string.IsNullOrWhiteSpace(type))
                    {
                        Types.Add(type);
                    }
                }
            }
            else if (typeEl.ValueKind == JsonValueKind.String)
            {
                Types.AddRange(typeEl.GetString()!
                    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
            }
        }

        var isSpotiFlac = SpotiFlacExtensionCompatibility.IsNormalizedManifest(manifestJson);
        var manifest = root.TryGetProperty("sdkVersion", out _) ? ExtensionSdkV1.ParseManifest(manifestJson) : null;
        if (manifest?.Compatibility == SpotiFlacExtensionCompatibility.Marker)
            DeezerSpeculation = ExtensionDeezerSpeculation.ForVersion(Id, Version, indexJs, logger);
        _hostBridge = new ExtensionHostBridge(
            runtimeStateDirectory ?? Path.Combine(Path.GetTempPath(), "allstarr-extension-runtime", Id),
            httpClientFactory,
            logger,
            permissions ?? ExtensionRuntimePermissionSet.None,
            manifest?.SignedSession,
            sessionProtector,
            Id,
            sessionStateDirectory,
            _timeProvider,
            executionOptions,
            isSpotiFlac ? SpotiFlacExtensionCompatibility.NetworkTimeout(root) : null, conversions);

        _script = Prepare(indexJs);
        _isSpotiFlac = isSpotiFlac;
        _settingsJson = isSpotiFlac ? SpotiFlacExtensionCompatibility.SettingsJson(manifestJson) : "{}";
        _settingKeysJson = JsonSerializer.Serialize(
            manifest?.Settings?.Where(item => permissions?.SettingKeys?.Contains(item.Key) == true)
                .Select(item => item.Key) ?? []);
        _qualityOptionsJson = root.TryGetProperty("qualityOptions", out var qualityOptions) ? qualityOptions.GetRawText() : "[]";
        _spotiFlacManifestJson = root.TryGetProperty("spotiflacManifest", out var sourceManifest) ? sourceManifest.GetRawText() : "{}";
        _slots = [CreateEngine()];
    }

    private sealed class EngineSlot(Engine engine, JsValue extension)
    {
        public readonly object Gate = new();
        public Engine Engine { get; } = engine;
        public JsValue Extension { get; } = extension;
        public CancellationTokenSource? HistoryInvocation;
        public DateTimeOffset LastUsed;
        public int Calls;
    }

    // What every extension's engine runs before its own script.
    private static readonly Prepared<Script>[] HostScripts = [.. HostScriptTexts().Select(Prepare)];
    private static readonly Prepared<Script> CompatibilityAdapter = Prepare(SpotiFlacExtensionCompatibility.RuntimeAdapterScript);

    // Expressions stay interpreted, as they are for a script that is run from its text: compiling each takes longer than
    // most of them ever run.
    private static Prepared<Script> Prepare(string script) => Engine.PrepareScript(script, options: new ScriptPreparationOptions
    { ParsingOptions = ScriptParsingOptions.Default with { CompileRegex = false } });

    private static IEnumerable<string> HostScriptTexts()
    {
        // JSON allows the two Unicode line separators inside a string, and services send them in titles and descriptions.
        // The engine's own reader stops there and gives up the whole answer, so it gets them in their escaped form.
        yield return """
            (function() {
              var read = JSON.parse;
              Object.defineProperty(JSON, 'parse', { configurable: true, writable: true, enumerable: false, value: function parse(text, reviver) {
                var json = String(text);
                if (json.indexOf('\u2028') >= 0) json = json.replaceAll('\u2028', '\\u2028');
                if (json.indexOf('\u2029') >= 0) json = json.replaceAll('\u2029', '\\u2029');
                return read.call(JSON, json, reviver);
              } });
            })();
            """;
        yield return "var _allstarrDefaultSettings = JSON.parse(_allstarrSettingsJson); var _allstarrSettingKeys = JSON.parse(_allstarrSettingKeysJson);";
        yield return "var _registeredExtension = null; function registerExtension(obj) { _registeredExtension = obj; }";
        yield return "const log = { info: function(...args) { host.Log('info', args.join(' ')); }, warn: function(...args) { host.Log('warn', args.join(' ')); }, error: function(...args) { host.Log('error', args.join(' ')); }, debug: function(...args) { host.Log('debug', args.join(' ')); } };";
        yield return "const storage = { get: function(key) { return host.StorageGet(key); }, set: function(key, val) { host.StorageSet(key, String(val)); }, remove: function(key) { return host.StorageRemove(key); } };";
        yield return "const secrets = { get: function(key) { return host.SecretGet(key); } };";
        yield return "const session = { signedFetch: function(method, path, body, headers) { return host.SessionSignedFetch(String(method || 'GET'), String(path || ''), body == null ? null : (typeof body === 'string' ? body : JSON.stringify(body)), headers || {}); }, completeGrant: function(grant) { return host.SessionCompleteGrant(grant == null ? null : String(grant)); }, status: function() { return host.SessionStatus(); }, clear: function() { return host.SessionClear(); } };";
        yield return """
            function _allstarrResponse(raw) {
              raw = raw || {};
              var headerValues = raw.headers || {};
              var headers = {
                get: function(name) { var wanted = String(name || '').toLowerCase(); for (var key in headerValues) if (String(key).toLowerCase() === wanted) return String(headerValues[key]); return null; },
                has: function(name) { return this.get(name) !== null; },
                forEach: function(callback) { for (var key in headerValues) callback(String(headerValues[key]), key, this); }
              };
              return {
                ok: Number(raw.statusCode || 0) >= 200 && Number(raw.statusCode || 0) < 300,
                status: Number(raw.statusCode || 0), statusCode: Number(raw.statusCode || 0),
                statusText: String(raw.statusText || ''), url: String(raw.url || ''),
                headers: headers, body: String(raw.body || ''), error: raw.error || null,
                text: function() { return String(raw.body || ''); },
                json: function() { return JSON.parse(String(raw.body || 'null')); },
                arrayBuffer: function() { return host.Base64Decode(raw.bodyBase64 || ''); }
              };
            }
            const http = {
              get: function(url, headers) { return host.HttpGet(url, headers); },
              post: function(url, body, headers) { return host.HttpPost(url, body, headers); },
              put: function(url, body, headers) { return host.HttpPut(url, body, headers); },
              delete: function(url, headers) { return host.HttpDelete(url, headers); },
              patch: function(url, body, headers) { return host.HttpPatch(url, body, headers); },
              request: function(method, url, body, headers) { return host.HttpRequest(String(method || 'GET'), url, body == null ? null : String(body), headers); }
            };
            function fetch(url, options) {
              options = options || {};
              var raw = host.HttpRequest(String(options.method || 'GET'), String(url), options.body == null ? null : String(options.body), options.headers || {});
              return _allstarrResponse(raw);
            }
            function atob(value) { return host.Base64DecodeString(String(value || '')); }
            function btoa(value) { return host.Base64EncodeString(String(value || '')); }
            class TextEncoder { encode(value) { return host.Utf8Encode(String(value == null ? '' : value)); } }
            class TextDecoder { decode(value) { return host.Utf8Decode(value); } }
            class URLSearchParams {
              constructor(value, owner) { this._owner = owner || null; this._pairs = []; var raw = String(value || '').replace(/^\?/, ''); if (raw) { var parts = raw.split('&'); for (var i = 0; i < parts.length; i++) { var pair = parts[i].split('='); this._pairs.push([decodeURIComponent(pair.shift() || ''), decodeURIComponent(pair.join('=') || '')]); } } }
              _changed() { if (this._owner) this._owner.search = this.toString() ? '?' + this.toString() : ''; }
              append(key, value) { this._pairs.push([String(key), String(value)]); this._changed(); }
              set(key, value) { this.delete(key); this._pairs.push([String(key), String(value)]); this._changed(); }
              get(key) { key = String(key); for (var i = 0; i < this._pairs.length; i++) if (this._pairs[i][0] === key) return this._pairs[i][1]; return null; }
              getAll(key) { key = String(key); return this._pairs.filter(function(x) { return x[0] === key; }).map(function(x) { return x[1]; }); }
              has(key) { return this.get(key) !== null; }
              delete(key) { key = String(key); this._pairs = this._pairs.filter(function(x) { return x[0] !== key; }); this._changed(); }
              toString() { return this._pairs.map(function(x) { return encodeURIComponent(x[0]) + '=' + encodeURIComponent(x[1]); }).join('&'); }
            }
            class URL {
              constructor(value, base) { var parsed = host.ParseUrl(String(value), base == null ? null : String(base)); if (!parsed || !parsed.href) throw new TypeError('Invalid URL'); this.protocol = parsed.protocol; this.hostname = parsed.hostname; this.host = parsed.host; this.port = parsed.port; this.pathname = parsed.pathname; this.search = parsed.search; this.hash = parsed.hash; this.searchParams = new URLSearchParams(this.search, this); }
              toString() { return host.ComposeUrl(this.protocol, this.hostname, this.port, this.pathname, this.search, this.hash); }
              get href() { return this.toString(); }
              set href(value) { var next = new URL(value); this.protocol = next.protocol; this.hostname = next.hostname; this.host = next.host; this.port = next.port; this.pathname = next.pathname; this.search = next.search; this.hash = next.hash; this.searchParams = next.searchParams; this.searchParams._owner = this; }
            }
            """;
        yield return "const artifacts = { download: function(url, artifactId, headers) { return host.ArtifactDownload(url, artifactId, headers); } };";
        yield return "var file = { download: function(url, path, options) { return host.FileDownload(url, path, options); }, exists: function(path) { return host.FileExists(path); }, delete: function(path) { return host.FileDelete(path); }, getSize: function(path) { return host.FileSize(path); }, readBytes: function(path, options) { return host.FileReadBytes(path, options); }, writeBytes: function(path, data, options) { return host.FileWriteBytes(path, data, options); } };";
        yield return "const utils = { randomUserAgent: function() { return host.RandomUserAgent(); }, appUserAgent: function() { return host.AppUserAgent(); }, appVersion: function() { return host.AppVersion(); }, sleep: function(ms) { if (typeof ms !== 'number' || !(ms > 0)) return true; return host.Sleep(Math.min(Math.trunc(ms), 300000)); }, sha256: function(value) { return host.Sha256(value); }, md5: function(value) { return host.Md5(value); }, base64Decode: function(value) { return host.Base64DecodeText(value); }, isDownloadCancelled: function() { return false; }, isRequestCancelled: function() { return false; }, hmacSHA1: function(key, data) { return host.HmacSHA1(key, data); }, hmacSHA1Secret: function(key, data) { return host.HmacSHA1Secret(key, data); } };";
        yield return SpotiFlacExtensionCompatibility.RuntimePreludeScript;
    }

    private EngineSlot CreateEngine()
    {
        var engine = new Engine(options =>
        {
            options.LimitRecursion(150);
            // Jint counts every byte allocated on the thread during an invocation, host work included,
            // not live heap. A download script can allocate far more over its run than it ever holds.
            options.LimitMemory(512L * 1024 * 1024);
            // Bound execution by the invocation deadline; large catalog traversals can exceed a statement quota.
            options.Constraints.Constraints.Add(new ExtensionInvocationBudget.ExecutionConstraint());
        });
        engine.SetValue("host", _hostBridge);
        engine.SetValue("_allstarrSpotiFlacCompatibility", _isSpotiFlac);
        engine.SetValue("_allstarrSettingsJson", _settingsJson);
        engine.SetValue("_allstarrSettingKeysJson", _settingKeysJson);
        foreach (var script in HostScripts) engine.Execute(script);
        engine.Execute(_script);

        if (_isSpotiFlac)
        {
            engine.SetValue("_allstarrQualityOptionsJson", _qualityOptionsJson);
            engine.SetValue("_allstarrSpotiFlacManifestJson", _spotiFlacManifestJson);
            engine.Execute(CompatibilityAdapter);
        }

        var extension = engine.GetValue("_registeredExtension");
        if (extension.IsUndefined() || extension.IsNull())
        {
            throw new InvalidOperationException($"Extension {Id} did not register itself using registerExtension()");
        }

        var initFn = extension.Get("initialize");
        if (initFn.IsCallable())
        {
            var configObj = engine.Invoke(engine.GetValue("JSON").AsObject().Get("parse"), _settingsJson);
            engine.Invoke(initFn, configObj);
        }
        return new EngineSlot(engine, extension) { LastUsed = _timeProvider.GetUtcNow() };
    }

    public SearchResult Search(string query, int limit)
    {
        var (engine, extension) = (Primary.Engine, Primary.Extension);
        var searchFn = extension.Get("customSearch");
        if (!searchFn.IsCallable())
        {
            searchFn = extension.Get("searchTracks");
        }

        if (!searchFn.IsCallable()) return new SearchResult();

        try
        {
            var jsResult = engine.Invoke(searchFn, query, engine.Evaluate($"({{ limit: {limit} }})"));
            return MapJsResultToSearchResult(jsResult);
        }
        catch (Exception ex)
        {
            if (!LogInvocationLimit(ex, "customSearch"))
                _logger.LogError(ex, "JS customSearch invocation failed on extension {Id}", Id);
            return new SearchResult();
        }
    }

    public Song? GetSong(string id)
    {
        var primary = Primary;
        var fn = primary.Extension.Get("getTrack");
        if (!fn.IsCallable()) return null;

        try
        {
            var jsResult = primary.Engine.Invoke(fn, id);
            if (!jsResult.IsObject()) return null;

            var item = jsResult.AsObject();
            var song = new Song
            {
                Id = $"ext-{Id}-song-{item.Get("id").ToString()}",
                Title = item.Get("name").ToString(),
                Artist = ParseJsArtists(item.Get("artists")),
                Album = item.Get("album").ToString(),
                ExternalProvider = Id,
                ExternalId = item.Get("id").ToString(),
                Duration = ParseJsDuration(item.Get("duration_ms")),
                Bitrate = ParseJsPositiveInt(item.Get("bitrate")),
                Isrc = item.Get("isrc")?.ToString() ?? "",
                Genre = item.Get("genre")?.ToString() ?? "",
                IsLocal = false
            };
            song.Artists.Add(song.Artist);
            return song;
        }
        catch (Exception ex)
        {
            if (!LogInvocationLimit(ex, "getTrack"))
                _logger.LogError(ex, "JS getTrack failed on extension {Id}", Id);
            return null;
        }
    }

    /// <summary>Invokes an SDK v1 hook through a JSON-only boundary.</summary>
    public string? InvokeJson(string hook, string requestJson, CancellationToken cancellationToken = default, string? cacheContext = null,
        DateTimeOffset? resolutionDeadline = null, bool requireSuccessfulFetch = false)
    {
        if (string.IsNullOrWhiteSpace(hook)) throw new ArgumentException("A hook name is required.", nameof(hook));
        if (requestJson.Length > 1024 * 1024) throw new InvalidOperationException("Extension request is too large.");
        using var use = BeginUse();
        using var lease = EnterEngine(ExtensionArtifactInvocationScope.Current?.CancellationToken ?? cancellationToken, mayAddEngine: true);
        return InvokeJsonOn(lease.Slot, hook, requestJson, cancellationToken, cacheContext, resolutionDeadline, requireSuccessfulFetch);
    }

    private int _uses;

    /// <summary>Whether a call is running, or a song this extension opened is still being read.</summary>
    internal bool IsInUse => Volatile.Read(ref _uses) > 0;

    private Use BeginUse()
    {
        Interlocked.Increment(ref _uses);
        return new(this);
    }

    private sealed class Use(ExtensionSandbox sandbox) : IDisposable
    {
        private int _ended;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _ended, 1) == 0) Interlocked.Decrement(ref sandbox._uses);
        }
    }

    private string? InvokeJsonOn(EngineSlot slot, string hook, string requestJson, CancellationToken cancellationToken,
        string? cacheContext = null, DateTimeOffset? resolutionDeadline = null, bool requireSuccessfulFetch = false)
    {
        var engine = slot.Engine;
        var callerToken = ExtensionArtifactInvocationScope.Current?.CancellationToken ?? cancellationToken;
        var historyScope = allstarr.Core.Intelligence.HistoryRequestBudget.Current;
        using var history = historyScope == null ? null : CancellationTokenSource.CreateLinkedTokenSource(callerToken, historyScope.Token);
        if (history != null) callerToken = history.Token;
        using var budget = new ExtensionInvocationBudget(hook == "download" ? _downloadTimeout : _hookTimeout, callerToken, _timeProvider,
            hook == "download", resolutionDeadline,
            isHealthProbe: hook is "probeMetadata" or "probePlaylist" or "probeStreaming" or "probeDownload" or "probeIntelligence");
        var previous = slot.HistoryInvocation;
        if (history != null) Volatile.Write(ref slot.HistoryInvocation, history);
        // The regular checks come round all day; only what somebody asked for keeps an engine from resting.
        if (!budget.IsHealthProbe)
        {
            slot.LastUsed = _timeProvider.GetUtcNow();
            slot.Calls++;
        }
        try
        {
            budget.Check();
            var function = slot.Extension.Get(hook);
            if (!function.IsCallable()) return null;

            var prepare = engine.GetValue("_allstarrPrepareInvocation");
            if (hook != "cleanup" && prepare.IsCallable()) engine.Invoke(prepare, cacheContext);

            var request = engine.Invoke(engine.GetValue("JSON").AsObject().Get("parse"), requestJson);
            var result = engine.Invoke(function, request);
            budget.Check();
            if (requireSuccessfulFetch && budget.FetchFailed)
                throw new InvalidOperationException("Extension search could not complete its fetch requests.");
            if (result.IsUndefined()) return null;
            var serialized = engine.Invoke(engine.GetValue("JSON").AsObject().Get("stringify"), result).ToString();
            if (serialized.Length > MaximumHookResultCharacters)
                throw new InvalidOperationException("Extension response is too large.");
            return serialized;
        }
        // A call the service refused didn't fail for a reason of its own. A download's own error can say more, so it stays.
        catch (Exception exception) when (budget.Refusal != null && !callerToken.IsCancellationRequested && !LocalCapacityException.IsLocal(exception) &&
            exception is not ExtensionRateLimitedException && (hook != "download" || exception is OperationCanceledException or TimeoutException))
        {
            throw new ExtensionRateLimitedException(budget.Refusal.Value, exception);
        }
        catch (OperationCanceledException) when (budget.Token.IsCancellationRequested && !callerToken.IsCancellationRequested)
        {
            var exception = new TimeoutException("Extension hook exceeded its time budget.");
            LogInvocationLimit(exception, hook);
            throw exception;
        }
        catch (Exception exception)
        {
            LogInvocationLimit(exception, hook);
            throw;
        }
        finally
        {
            if (history != null) Volatile.Write(ref slot.HistoryInvocation, previous);
            if (!budget.IsHealthProbe) slot.LastUsed = _timeProvider.GetUtcNow();
        }
    }

    private EngineLease EnterEngine(CancellationToken cancellationToken = default, bool mayAddEngine = false)
    {
        // A thread already inside an engine keeps using it, so a nested call never waits on itself.
        var slots = Volatile.Read(ref _slots);
        foreach (var held in slots)
        {
            if (!Monitor.IsEntered(held.Gate)) continue;
            Monitor.Enter(held.Gate);
            return new(held);
        }
        var history = allstarr.Core.Intelligence.HistoryRequestBudget.Current;
        for (var attempt = 0; ; attempt++)
        {
            // The first engine is tried first, so a quiet extension keeps all its script state in one place.
            slots = Volatile.Read(ref _slots);
            foreach (var slot in slots)
                if (Monitor.TryEnter(slot.Gate)) return new(slot);
            // Background history work never starts another engine; it only takes one that is already free.
            if (mayAddEngine && history == null && TryAddEngine() is { } added) return new(added);
            var waited = slots[attempt % slots.Length];
            if (Monitor.TryEnter(waited.Gate, 10)) return new(waited);
            // A caller that gave up stops queueing, so a long download can't pile abandoned searches up behind it.
            cancellationToken.ThrowIfCancellationRequested();
            if (history != null)
            {
                history.Token.ThrowIfCancellationRequested();
                continue;
            }
            foreach (var slot in slots) CancelHistory(slot);
        }
    }

    private static void CancelHistory(EngineSlot slot)
    {
        try { Volatile.Read(ref slot.HistoryInvocation)?.Cancel(); }
        catch (ObjectDisposedException) { }
    }

    // Starts one more engine when every engine is busy, up to the configured count. It is returned already held.
    private EngineSlot? TryAddEngine()
    {
        if (Volatile.Read(ref _slots).Length >= _maximumEngines || Volatile.Read(ref _engineSetupFailed)) return null;
        if (!Monitor.TryEnter(_slotsLock)) return null;
        try
        {
            if (_closing || _engineSetupFailed || _slots.Length >= _maximumEngines) return null;
            EngineSlot slot;
            try { slot = CreateEngine(); }
            catch (Exception exception)
            {
                // A script that cannot start twice keeps working on the one engine it has.
                Volatile.Write(ref _engineSetupFailed, true);
                if (!LogInvocationLimit(exception, "initialize"))
                    _logger.LogWarning("Extension {ExtensionId} could not start another engine; its calls keep sharing one", Id);
                return null;
            }
            Monitor.Enter(slot.Gate);
            EngineSlot[] next = [.. _slots, slot];
            Volatile.Write(ref _slots, next);
            return slot;
        }
        finally { Monitor.Exit(_slotsLock); }
    }

    internal int EngineCount => Volatile.Read(ref _slots).Length;

    internal int MaximumEngines => _maximumEngines;

    // Longer than anything a script keeps for the call after this one, such as what it prepared for a play.
    internal static readonly TimeSpan RestAfter = TimeSpan.FromMinutes(20);
    internal const int RestAfterCalls = 25;

    /// <summary>
    /// Starts the first engine anew and lets the others go once nobody has used them for a while. A script keeps the
    /// answers it was given, hundreds of them and up to a hundred megabytes for one extension, and drops an old one only
    /// when it is asked for it again.
    /// </summary>
    internal int RestIdleEngines()
    {
        if (!Monitor.TryEnter(_slotsLock)) return 0;
        try
        {
            if (_closing) return 0;
            var slots = _slots;
            var before = _timeProvider.GetUtcNow() - RestAfter;
            bool Idle(EngineSlot slot)
            {
                if (slot.LastUsed > before || !Monitor.TryEnter(slot.Gate)) return false;
                Monitor.Exit(slot.Gate);
                return true;
            }
            var kept = slots.Where((slot, index) => index == 0 || !Idle(slot)).ToArray();
            var rested = slots.Length - kept.Length;
            if (kept[0].Calls >= RestAfterCalls && Idle(kept[0]))
                try
                {
                    kept[0] = CreateEngine();
                    rested++;
                }
                catch (Exception exception)
                {
                    _logger.LogDebug(exception, "Extension {ExtensionId} keeps its engine; a new one could not start", Id);
                }
            // A call that took its engine just before keeps it until it is done.
            if (rested > 0) Volatile.Write(ref _slots, kept);
            return rested;
        }
        finally { Monitor.Exit(_slotsLock); }
    }

    private sealed class EngineLease(EngineSlot slot) : IDisposable
    {
        public EngineSlot Slot => slot;
        public void Dispose() => Monitor.Exit(slot.Gate);
    }

    private bool LogInvocationLimit(Exception exception, string operation)
    {
        var limit = exception switch
        {
            StatementsCountOverflowException => "statements",
            MemoryLimitExceededException => "memory",
            RecursionDepthOverflowException => "recursion",
            TimeoutException => "time",
            _ => null
        };
        if (limit == null) return false;
        exception.Data[InvocationLimitLogged] = true;
        if (ExtensionInvocationBudget.Current?.IsHealthProbe != true)
            _logger.LogWarning("Extension {ExtensionId} operation {Operation} stopped by {Limit} limit", Id, operation, limit);
        _logSink?.Invoke("warn", $"Extension {Id} operation {operation} stopped by {limit} limit");
        return true;
    }

    internal void LogDownloadFailure(Exception exception)
    {
        if (exception.Message.Contains(ExtensionDownloadPostProcessor.FailureMessage, StringComparison.Ordinal)) return;
        if (exception.Data.Contains(InvocationLimitLogged)) return;
        _logger.LogWarning(exception, "Extension download failed for {ProviderId}: {Reason}", Id, SafeFailureReason(exception.Message));
    }

    internal void LogHealthProbeResult(Guid? accountId, ProviderCapabilityKind capability,
        ProviderOutcome<ProviderHealthProbeResult> outcome)
    {
        if (outcome.Error?.Kind is ProviderErrorKind.Canceled or ProviderErrorKind.NotSupported) return;
        if (ProviderRuntimeStatus.IsNeutralReason(outcome.IsSuccess ? outcome.RequireValue().SafeCode : outcome.Error?.Code)) return;
        var failing = !outcome.IsSuccess || outcome.RequireValue().Status != ProviderProbeStatus.Healthy;
        var reason = SafeFailureReason(outcome.IsSuccess ? outcome.RequireValue().SafeCode : outcome.Error?.Code);
        var now = _timeProvider.GetUtcNow();
        lock (_probeLogStates)
        {
            var key = (accountId, capability);
            var known = _probeLogStates.TryGetValue(key, out var previous);
            var repeated = known && previous.Failing && failing ? previous.RepeatedFailures + 1 : 0;
            if (failing && (!known || !previous.Failing || now - previous.LastLoggedAt >= TimeSpan.FromHours(1)))
            {
                _logger.LogWarning("Extension {ExtensionId} {Capability} health probe failing for account {AccountId}: {Reason}; {RepeatedFailures} repeated failures since the last report",
                    Id, capability, accountId, reason, repeated);
                _probeLogStates[key] = (true, now, 0);
            }
            else if (!failing && known && previous.Failing)
            {
                _logger.LogInformation("Extension {ExtensionId} {Capability} health probe recovered for account {AccountId}",
                    Id, capability, accountId);
                _probeLogStates[key] = (false, now, 0);
            }
            else _probeLogStates[key] = (failing, previous.LastLoggedAt, repeated);
        }
    }

    // Extension errors are provider text: keep the reason readable but drop links (which can carry tokens) and bound it.
    internal static string SafeFailureReason(string? message)
    {
        var text = Regex.Replace(message ?? "", @"\b(?:https?|wss?)://\S+", "<link>", RegexOptions.IgnoreCase);
        text = Regex.Replace(text, @"\s+", " ").Trim();
        return text.Length <= 200 ? text : text[..200] + "…";
    }

    public bool HasCallableHook(string hook) =>
        !string.IsNullOrWhiteSpace(hook) && IsCallable(hook);

    internal void Cleanup()
    {
        EngineSlot[] slots;
        lock (_slotsLock)
        {
            _closing = true;
            slots = _slots;
        }
        var held = new List<EngineSlot>(slots.Length);
        try
        {
            foreach (var slot in slots)
            {
                while (!Monitor.TryEnter(slot.Gate, 10)) CancelHistory(slot);
                held.Add(slot);
            }
            if (_cleanupCompleted) return;
            _cleanupCompleted = true;
            try
            {
                // Every engine signed in or opened resources on its own, so each one is told to let go.
                foreach (var slot in slots)
                {
                    try { InvokeJsonOn(slot, "cleanup", "{}", default); }
                    catch (Exception)
                    {
                        _logger.LogWarning("Extension {ExtensionId} cleanup did not complete", Id);
                    }
                }
            }
            finally { _hostBridge.ClearCookies(); }
        }
        finally
        {
            foreach (var slot in held) Monitor.Exit(slot.Gate);
        }
    }

    internal bool HasSpotiFlacHook(string hook)
    {
        using var lease = EnterEngine();
        var exported = lease.Slot.Engine.GetValue("_spotiflacExtension");
        return exported.IsObject() && exported.AsObject().Get(hook).IsCallable();
    }

    internal bool IsNetworkAllowed(Uri uri) => _hostBridge.IsNetworkAllowed(uri);

    internal ExtensionDownloadPostProcessor DownloadPostProcessor
    {
        set => _hostBridge.DownloadPostProcessor = value;
    }

    public bool HasSignedSession => _hostBridge.HasSignedSession;
    internal ExtensionSignedSessionClient SignedSessionClient => _hostBridge.SignedSessionClient;

    /// <summary>Asks the sign-in helper to verify a connection whose sign-in a signed request found refused.</summary>
    internal Action<Guid>? SignedSessionVerificationNeeded { set => _hostBridge.VerificationNeeded = value; }

    /// <summary>
    /// Waits, until the given time at most, for the sign-in helper's verification of a connection to finish; true when
    /// it signed the connection in, so a refused download is worth one more try.
    /// </summary>
    internal Func<Guid, DateTimeOffset, CancellationToken, Task<bool>>? SignedSessionVerificationWait { get; set; }

    private Func<ProviderAccountContext, CancellationToken, Task<bool>>? _signedAccountValidator;

    /// <summary>The connection that uses the service's shared sign-in, and that sign-in; null when it signs in on its own.</summary>
    internal (Guid AccountId, ExtensionSharedSignIn SignIn)? SharedSignIn { get; private set; }

    public void BindSignedSessionAccounts(Guid defaultAccountId,
        Func<ProviderAccountContext, CancellationToken, Task<bool>> validator) => BindSignedSessionAccounts(defaultAccountId, validator, null);

    internal void BindSignedSessionAccounts(Guid defaultAccountId,
        Func<ProviderAccountContext, CancellationToken, Task<bool>> validator, ExtensionSharedSignInUse? shared)
    {
        _signedAccountValidator = validator;
        _hostBridge.BindSessionAccounts(defaultAccountId, account =>
            validator(account, ExtensionInvocationBudget.Current?.Token ?? CancellationToken.None).GetAwaiter().GetResult(), shared);
        SharedSignIn = shared == null ? null : (defaultAccountId, shared.SignIn);
    }

    public IDisposable OpenSignedSessionAccount(Guid accountId) => _hostBridge.OpenSessionAccount(accountId);
    internal IDisposable OpenSignedSessionAccount(ProviderAccountContext account) =>
        _hostBridge.OpenSessionAccount(account.AccountId, account);

    internal async Task<bool> ValidateSignedSessionAccountAsync(ProviderAccountContext? account, CancellationToken token) =>
        !HasSignedSession || account != null && account.Enabled && account.ProviderId == Id &&
        (_signedAccountValidator == null || await _signedAccountValidator(account, token));

    public Task<ExtensionSessionView?> RefreshSignedSessionIfDueAsync(CancellationToken cancellationToken = default) =>
        _hostBridge.RefreshSessionIfDueAsync(cancellationToken);
    internal Task<ExtensionBoundedHttpPayload> FetchBytesAsync(
        Uri uri,
        int maximumBytes,
        CancellationToken cancellationToken) =>
        _hostBridge.FetchBytesAsync(uri, maximumBytes, cancellationToken);
    internal async Task<HttpResponseMessage> OpenStreamAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var use = BeginUse();
        try
        {
            var response = await _hostBridge.OpenStreamAsync(request, cancellationToken);
            response.Content = new ExtensionDownloadStreamingCapabilityAdapter.ListenerContent(response.Content, use);
            return response;
        }
        catch
        {
            use.Dispose();
            throw;
        }
    }

    public (int EntryCount, long PayloadBytes) StorageUsage() => _hostBridge.StorageUsage();
    public Task<ExtensionSessionView> SignedSessionStatusAsync(CancellationToken cancellationToken = default) =>
        _hostBridge.SessionViewAsync(cancellationToken);
    public Task<ExtensionSessionView> StartSignedSessionVerificationAsync(CancellationToken cancellationToken = default) =>
        _hostBridge.SessionBeginViewAsync(cancellationToken);
    internal async Task<ExtensionSessionView> StartSupporterVerificationAsync(Guid accountId, CancellationToken cancellationToken) =>
        (await SignedSessionClient.StartSupporterVerificationViewAsync(cancellationToken)) with { AccountId = accountId };
    internal async Task<ExtensionSessionView> SupporterStepAsync(Guid accountId, Func<ExtensionSignedSessionClient, Task<ExtensionSessionView>> step) =>
        (await step(SignedSessionClient)) with { AccountId = accountId };
    public Task<ExtensionSessionView> CompleteSignedSessionGrantAsync(string grant, CancellationToken cancellationToken = default) =>
        _hostBridge.SessionCompleteViewAsync(grant, cancellationToken);
    public Task<ExtensionSessionView> ClearSignedSessionAsync(CancellationToken cancellationToken = default) =>
        _hostBridge.SessionClearViewAsync(cancellationToken);

    private bool IsCallable(string hook)
    {
        using var lease = EnterEngine();
        return lease.Slot.Extension.Get(hook).IsCallable();
    }

    public Album? GetAlbum(string id)
    {
        var primary = Primary;
        var fn = primary.Extension.Get("getAlbum");
        if (!fn.IsCallable()) return null;

        try
        {
            var jsResult = primary.Engine.Invoke(fn, id);
            if (!jsResult.IsObject()) return null;

            var item = jsResult.AsObject();
            var album = new Album
            {
                Id = $"ext-{Id}-album-{item.Get("id").ToString()}",
                Title = item.Get("name").ToString(),
                Artist = ParseJsArtists(item.Get("artists")),
                Year = ParseJsYear(item.Get("release_date")),
                ReleaseDate = item.Get("release_date").IsString() ? item.Get("release_date").AsString() : null,
                ExternalProvider = Id,
                ExternalId = item.Get("id").ToString()
            };

            var tracksVal = item.Get("tracks");
            if (tracksVal.IsArray())
            {
                var arr = tracksVal.AsArray();
                foreach (var index in arr.GetOwnPropertyKeys())
                {
                    var idxStr = index.ToString();
                    if (idxStr == "length" || !int.TryParse(idxStr, out _)) continue;

                    var trackVal = arr.Get(index);
                    if (trackVal.IsObject())
                    {
                        var track = trackVal.AsObject();
                        var song = new Song
                        {
                            Id = $"ext-{Id}-song-{track.Get("id").ToString()}",
                            Title = track.Get("name").ToString(),
                            Artist = ParseJsArtists(track.Get("artists") ?? item.Get("artists")),
                            Album = album.Title,
                            ExternalProvider = Id,
                            ExternalId = track.Get("id").ToString(),
                            Duration = ParseJsDuration(track.Get("duration_ms")),
                            Bitrate = ParseJsPositiveInt(track.Get("bitrate")),
                            Track = track.Get("track_number")?.IsNumber() == true ? (int)track.Get("track_number").AsNumber() : 1,
                            IsLocal = false
                        };
                        song.Artists.Add(song.Artist);
                        album.Songs.Add(song);
                    }
                }
            }

            return album;
        }
        catch (Exception ex)
        {
            if (!LogInvocationLimit(ex, "getAlbum"))
                _logger.LogError(ex, "JS getAlbum failed on extension {Id}", Id);
            return null;
        }
    }

    public Artist? GetArtist(string id)
    {
        var primary = Primary;
        var fn = primary.Extension.Get("getArtist");
        if (!fn.IsCallable()) return null;

        try
        {
            var jsResult = primary.Engine.Invoke(fn, id);
            if (!jsResult.IsObject()) return null;

            var item = jsResult.AsObject();
            return new Artist
            {
                Id = $"ext-{Id}-artist-{item.Get("id").ToString()}",
                Name = item.Get("name").ToString(),
                ExternalProvider = Id,
                ExternalId = item.Get("id").ToString()
            };
        }
        catch (Exception ex)
        {
            if (!LogInvocationLimit(ex, "getArtist"))
                _logger.LogError(ex, "JS getArtist failed on extension {Id}", Id);
            return null;
        }
    }

    private SearchResult MapJsResultToSearchResult(JsValue jsVal)
    {
        var result = new SearchResult();
        if (jsVal.IsArray())
        {
            var arr = jsVal.AsArray();
            foreach (var index in arr.GetOwnPropertyKeys())
            {
                var idxStr = index.ToString();
                if (idxStr == "length" || !int.TryParse(idxStr, out _)) continue;

                var itemVal = arr.Get(index);
                if (!itemVal.IsObject()) continue;

                var item = itemVal.AsObject();
                var itemType = item.Get("item_type").ToString();

                if (itemType == "track" || itemType == "song")
                {
                    var song = new Song
                    {
                        Id = $"ext-{Id}-song-{item.Get("id").ToString()}",
                        Title = item.Get("name").ToString(),
                        Artist = ParseJsArtists(item.Get("artists")),
                        Album = item.Get("album").ToString(),
                        ExternalProvider = Id,
                        ExternalId = item.Get("id").ToString(),
                        Duration = ParseJsDuration(item.Get("duration_ms")),
                        Bitrate = ParseJsPositiveInt(item.Get("bitrate")),
                        Isrc = item.Get("isrc")?.ToString() ?? "",
                        Genre = item.Get("genre")?.ToString() ?? "",
                        IsLocal = false
                    };
                    song.Artists.Add(song.Artist);
                    result.Songs.Add(song);
                }
                else if (itemType == "album")
                {
                    var album = new Album
                    {
                        Id = $"ext-{Id}-album-{item.Get("id").ToString()}",
                        Title = item.Get("name").ToString(),
                        Artist = ParseJsArtists(item.Get("artists")),
                        Year = ParseJsYear(item.Get("release_date")),
                        ReleaseDate = item.Get("release_date").IsString() ? item.Get("release_date").AsString() : null,
                        ExternalProvider = Id,
                        ExternalId = item.Get("id").ToString()
                    };
                    result.Albums.Add(album);
                }
                else if (itemType == "artist")
                {
                    var artist = new Artist
                    {
                        Id = $"ext-{Id}-artist-{item.Get("id").ToString()}",
                        Name = item.Get("name").ToString(),
                        ExternalProvider = Id,
                        ExternalId = item.Get("id").ToString()
                    };
                    result.Artists.Add(artist);
                }
            }
        }
        return result;
    }

    private string ParseJsArtists(JsValue val)
    {
        if (val.IsArray())
        {
            var arr = val.AsArray();
            var artistsList = new List<string>();
            foreach (var key in arr.GetOwnPropertyKeys())
            {
                var idxStr = key.ToString();
                if (idxStr == "length" || !int.TryParse(idxStr, out _)) continue;

                var artistVal = arr.Get(key);
                if (artistVal.IsString()) artistsList.Add(artistVal.AsString());
            }
            if (artistsList.Count > 0) return string.Join(", ", artistsList);
        }
        return val.ToString();
    }

    private int? ParseJsDuration(JsValue val)
    {
        if (val.IsNumber()) return (int)(val.AsNumber() / 1000);
        if (double.TryParse(val.ToString(), out var ms)) return (int)(ms / 1000);
        return null;
    }

    private static int? ParseJsPositiveInt(JsValue value)
    {
        if (value.IsNumber())
        {
            var number = value.AsNumber();
            return number is > 0 and <= int.MaxValue ? (int)number : null;
        }

        return int.TryParse(value.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) &&
               parsed > 0
            ? parsed
            : null;
    }

    private int? ParseJsYear(JsValue val)
    {
        var str = val.ToString();
        if (string.IsNullOrEmpty(str)) return null;
        if (str.Length >= 4 && int.TryParse(str.Substring(0, 4), out var yr)) return yr;
        return null;
    }

    private static string ReadManifestString(JsonElement element, params string[] keys)
    {
        if (!TryGetManifestProperty(element, out var value, keys))
        {
            return string.Empty;
        }

        return value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : value.ToString();
    }

    private static bool TryGetManifestProperty(JsonElement element, out JsonElement value, params string[] keys)
    {
        foreach (var key in keys)
        {
            if (element.TryGetProperty(key, out value))
            {
                return true;
            }
        }

        value = default;
        return false;
    }
}

public partial class ExtensionHostBridge
{
    private const int MaximumCacheBytes = 4 * 1024 * 1024;
    private const int MaximumCacheKeys = 256;
    private const int MaximumLogEvents = 1_000;
    private const int MaximumRuntimeLogFingerprints = 4_096;
    private const int HttpFailureThreshold = 2;
    private static readonly TimeSpan HttpFailureWindow = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan HttpInitialCooldown = TimeSpan.FromMinutes(5);
    private static readonly TimeSpan HttpMaximumCooldown = TimeSpan.FromHours(1);
    // A route that fails again this soon after a pause ended has not recovered, so its next pause is longer.
    private static readonly TimeSpan HttpPauseMemory = TimeSpan.FromMinutes(5);
    // Used when a 429 names no wait of its own.
    private static readonly TimeSpan HttpRateLimitFallback = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan RuntimeLogDeduplicationWindow = TimeSpan.FromMinutes(5);
    private static readonly Dictionary<string, ExtensionRuntimeLogState> RuntimeLogStates =
        new(StringComparer.Ordinal);
    private static readonly object RuntimeLogLock = new();
    private readonly string _folderPath;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly TimeSpan? _networkRequestTimeout;
    private readonly TimeProvider _clock;
    private readonly ILogger _logger;
    private readonly Dictionary<string, string> _storage = new();
    private readonly string _storageFile;
    private readonly ExtensionRuntimePermissionSet _permissions;
    private readonly ExtensionSignedSessionClient? _signedSession;
    private readonly Func<Guid, bool, ExtensionSignedSessionClient>? _accountSessionFactory;
    private readonly Dictionary<Guid, ExtensionSignedSessionClient> _accountSessions = new();
    private readonly AsyncLocal<Guid?> _sessionAccount = new();
    private readonly AsyncLocal<ProviderAccountContext?> _sessionAccountContext = new();
    private Func<ProviderAccountContext, bool>? _sessionAccountValidator;
    private bool _sessionsRequireAccount;
    private readonly string _extensionId;
    private readonly Dictionary<string, ExtensionHttpFailureState> _httpFailureStates =
        new(StringComparer.Ordinal);
    private readonly object _httpFailureLock = new();
    private DateTimeOffset _lastSyntheticCooldownResponseAt;
    private DateTimeOffset _lastSyntheticRateLimitResponseAt;
    private CookieContainer _cookies = new(300, 50, 4096);
    private int _logEvents;
    private readonly MediaConversionGate _conversions;

    public ExtensionHostBridge(
        string runtimeStateDirectory,
        IHttpClientFactory httpClientFactory,
        ILogger logger,
        ExtensionRuntimePermissionSet permissions,
        ExtensionSignedSessionConfig? signedSession = null,
        IDataProtector? sessionProtector = null,
        string? extensionId = null,
        string? sessionStateDirectory = null,
        TimeProvider? timeProvider = null,
        ExtensionExecutionOptions? executionOptions = null,
        TimeSpan? networkRequestTimeout = null, MediaConversionGate? conversions = null)
    {
        _conversions = conversions ?? new MediaConversionGate();
        DownloadPostProcessor = new(TimeSpan.FromMinutes(2), conversions: _conversions);
        _folderPath = Path.GetFullPath(runtimeStateDirectory);
        Directory.CreateDirectory(_folderPath);
        _httpClientFactory = httpClientFactory;
        _networkRequestTimeout = networkRequestTimeout;
        _clock = timeProvider ?? TimeProvider.System;
        _logger = logger;
        _permissions = permissions;
        _extensionId = string.IsNullOrWhiteSpace(extensionId) ? "unknown" : extensionId;
        _storageFile = Path.Combine(_folderPath, "storage.json");
        if (signedSession != null)
        {
            if (sessionProtector == null)
                throw new InvalidOperationException("Signed-session extensions require protected runtime storage.");
            _signedSession = new ExtensionSignedSessionClient(
                signedSession, httpClientFactory, sessionProtector, permissions.NetworkOrigins,
                sessionStateDirectory == null ? _folderPath : Path.GetFullPath(sessionStateDirectory),
                extensionId ?? signedSession.Namespace,
                sessionStateDirectory == null ? null : _folderPath, timeProvider, executionOptions, permissions.SessionLogSink, networkRequestTimeout);
            var sourceDirectory = sessionStateDirectory == null ? _folderPath : Path.GetFullPath(sessionStateDirectory);
            _accountSessionFactory = (accountId, adopt) => new ExtensionSignedSessionClient(
                signedSession, httpClientFactory, sessionProtector, permissions.NetworkOrigins,
                Path.Combine(sourceDirectory, "accounts", accountId.ToString("N")),
                extensionId ?? signedSession.Namespace, adopt ? sourceDirectory : null, timeProvider, executionOptions, permissions.SessionLogSink, networkRequestTimeout)
            {
                VerificationNeeded = () => _verificationNeeded?.Invoke(accountId)
            };
        }
        LoadStorage();
    }

    public bool HasSignedSession => _signedSession != null;
    internal ExtensionSignedSessionClient SignedSessionClient => RequireSignedSession();
    private Action<Guid>? _verificationNeeded;
    /// <summary>Told which connection's sign-in a signed request found needing verification again.</summary>
    internal Action<Guid>? VerificationNeeded { set => _verificationNeeded = value; }
    internal Task<ExtensionSessionView?> RefreshSessionIfDueAsync(CancellationToken cancellationToken) =>
        RequireSignedSession().RefreshDueAsync(cancellationToken);
    public object SessionStatus() => RequireSignedSession().Status();
    public object SessionStartVerification() => RequireSignedSession().StartVerification();
    public object SessionCompleteGrant(string? grant) => RequireSignedSession().CompleteGrant(grant);
    public object SessionClear() => RequireSignedSession().Clear();
    internal async Task<ExtensionSessionView> SessionViewAsync(CancellationToken cancellationToken) =>
        (await RequireSignedSession().ViewAsync(cancellationToken)) with { AccountId = _sessionAccount.Value };
    internal async Task<ExtensionSessionView> SessionBeginViewAsync(CancellationToken cancellationToken) =>
        (await RequireSignedSession().StartVerificationViewAsync(cancellationToken)) with { AccountId = _sessionAccount.Value };
    internal async Task<ExtensionSessionView> SessionCompleteViewAsync(string? grant, CancellationToken cancellationToken) =>
        (await RequireSignedSession().CompleteGrantViewAsync(grant, cancellationToken)) with { AccountId = _sessionAccount.Value };
    internal async Task<ExtensionSessionView> SessionClearViewAsync(CancellationToken cancellationToken) =>
        (await RequireSignedSession().ClearViewAsync(cancellationToken)) with { AccountId = _sessionAccount.Value };
    public object SessionSignedFetch(string method, string path, string? body, object? headers)
    {
        var request = $"{method.Trim().ToUpperInvariant()} {path}";
        try
        {
            var response = RequireSignedSession().SignedFetch(method, path, body, headers);
            if (response is IDictionary<string, object> values && values.TryGetValue("ok", out var ok) && ok is true)
                ExtensionInvocationBudget.Current?.RecordFetch(request);
            else ExtensionInvocationBudget.Current?.RecordFetchFailure(request);
            return response;
        }
        catch
        {
            ExtensionInvocationBudget.Current?.RecordFetchFailure(request);
            throw;
        }
    }

    internal void BindSessionAccounts(Guid defaultAccountId, Func<ProviderAccountContext, bool> validator, ExtensionSharedSignInUse? shared = null)
    {
        if (_accountSessionFactory == null) throw new InvalidOperationException("This extension does not declare a signed session.");
        lock (_accountSessions)
        {
            if (!_accountSessions.TryGetValue(defaultAccountId, out var client))
                _accountSessions.Add(defaultAccountId, client = _accountSessionFactory(defaultAccountId, true));
            client.Shared = shared;
            _sessionAccountValidator = validator;
            _sessionsRequireAccount = true;
        }
    }

    internal IDisposable OpenSessionAccount(Guid accountId, ProviderAccountContext? context = null)
    {
        if (accountId == Guid.Empty) throw new ArgumentException("A provider account is required.", nameof(accountId));
        var previous = _sessionAccount.Value;
        var previousContext = _sessionAccountContext.Value;
        _sessionAccount.Value = accountId;
        _sessionAccountContext.Value = context;
        return new SessionAccountScope(() =>
        {
            _sessionAccount.Value = previous;
            _sessionAccountContext.Value = previousContext;
        });
    }

    private sealed class SessionAccountScope(Action close) : IDisposable
    {
        private Action? _close = close;
        public void Dispose() => Interlocked.Exchange(ref _close, null)?.Invoke();
    }

    private ExtensionSignedSessionClient RequireSignedSession()
    {
        if (_sessionAccount.Value is { } accountId && _accountSessionFactory != null)
        {
            if (_sessionAccountContext.Value is { } account &&
                _sessionAccountValidator != null && !_sessionAccountValidator(account))
                throw new UnauthorizedAccessException("The provider account authorization is no longer current.");
            lock (_accountSessions)
            {
                if (!_accountSessions.TryGetValue(accountId, out var client))
                    _accountSessions.Add(accountId, client = _accountSessionFactory(accountId, false));
                return client;
            }
        }
        if (_sessionsRequireAccount) throw new InvalidOperationException("A provider account is required for this session.");
        return _signedSession ?? throw new InvalidOperationException("This extension does not declare a signed session.");
    }

    public void Log(string level, string message)
    {
        message = ExtensionControlPlaneService.SanitizeExtensionDiagnostic(message);
        if (level.Equals("error", StringComparison.OrdinalIgnoreCase) &&
            DateTimeOffset.UtcNow - _lastSyntheticCooldownResponseAt < TimeSpan.FromSeconds(5) &&
            message.Contains("503", StringComparison.Ordinal))
            return;
        // An extension retrying into a rate-limit pause reports each answered-locally attempt; the pause is logged once.
        if ((level.Equals("error", StringComparison.OrdinalIgnoreCase) || level.Equals("warn", StringComparison.OrdinalIgnoreCase)) &&
            DateTimeOffset.UtcNow - _lastSyntheticRateLimitResponseAt < TimeSpan.FromSeconds(5) &&
            message.Contains("429", StringComparison.Ordinal))
            return;
        if (Interlocked.Increment(ref _logEvents) > MaximumLogEvents) return;
        if (message.Length > 2_000) message = message[..2_000];
        if ((message.Length <= 128 &&
             message.Contains("redacted", StringComparison.OrdinalIgnoreCase)) ||
            string.IsNullOrWhiteSpace(message))
            message = "Provider operation failed without a safe diagnostic.";
        if (!ShouldEmitRuntimeLog(level, message, out var suppressedCount)) return;
        if (suppressedCount > 0)
            message = $"{message} ({suppressedCount} equivalent events suppressed.)";
        _permissions.LogSink?.Invoke(level, message);
        // Probe results are reported once after all sample attempts; retain the UI diagnostics.
        if (ExtensionInvocationBudget.Current?.IsHealthProbe == true) return;
        switch (level.ToLowerInvariant())
        {
            case "error":
                _logger.LogError(
                    "Extension runtime event {EventCode} from {ExtensionId}: {Diagnostic}",
                    "extension.runtime.error",
                    _extensionId,
                    message);
                break;
            case "warn":
                _logger.LogWarning(
                    "Extension runtime event {EventCode} from {ExtensionId}: {Diagnostic}",
                    "extension.runtime.warning",
                    _extensionId,
                    message);
                break;
            case "debug":
                _logger.LogDebug(
                    "Extension runtime event {EventCode} from {ExtensionId}: {Diagnostic}",
                    "extension.runtime.debug",
                    _extensionId,
                    message);
                break;
            default:
                _logger.LogDebug(
                    "Extension runtime event {EventCode} from {ExtensionId}: {Diagnostic}",
                    "extension.runtime.info",
                    _extensionId,
                    message);
                break;
        }
    }

    private bool ShouldEmitRuntimeLog(
        string level,
        string message,
        out int suppressedCount)
    {
        var key = $"{_extensionId}:{level.Trim().ToLowerInvariant()}:{message}";
        var now = DateTimeOffset.UtcNow;
        lock (RuntimeLogLock)
        {
            if (RuntimeLogStates.TryGetValue(key, out var state) &&
                now - state.LastEmittedAt < RuntimeLogDeduplicationWindow)
            {
                RuntimeLogStates[key] = state with { SuppressedCount = state.SuppressedCount + 1 };
                suppressedCount = 0;
                return false;
            }

            suppressedCount = state?.SuppressedCount ?? 0;
            if (state == null && RuntimeLogStates.Count >= MaximumRuntimeLogFingerprints)
            {
                foreach (var expired in RuntimeLogStates
                             .Where(item => now - item.Value.LastEmittedAt >= RuntimeLogDeduplicationWindow)
                             .Select(item => item.Key)
                             .ToArray())
                    RuntimeLogStates.Remove(expired);
                if (RuntimeLogStates.Count >= MaximumRuntimeLogFingerprints)
                    RuntimeLogStates.Remove(RuntimeLogStates.MinBy(item => item.Value.LastEmittedAt).Key);
            }
            RuntimeLogStates[key] = new ExtensionRuntimeLogState(now, 0);
            return true;
        }
    }

    public string? StorageGet(string key)
    {
        EnsureCachePermission(key);
        // Several engines of one extension share this store, so every read and write takes its lock.
        lock (_storage) return _storage.TryGetValue(key, out var val) ? val : null;
    }

    public (int EntryCount, long PayloadBytes) StorageUsage()
    {
        lock (_storage)
            return (_storage.Count, _storage.Sum(item =>
                (long)Encoding.UTF8.GetByteCount(item.Key) +
                Encoding.UTF8.GetByteCount(item.Value)));
    }

    public void StorageSet(string key, string value)
    {
        EnsureCachePermission(key);
        if (value.Length > 256 * 1024) throw new InvalidOperationException("Extension cache values are limited to 256 KiB.");
        lock (_storage)
        {
            if (!_storage.ContainsKey(key) && _storage.Count >= MaximumCacheKeys)
                throw new InvalidOperationException("Extension cache key limit reached.");
            var projectedBytes = _storage.Where(item => item.Key != key)
                .Sum(item => Encoding.UTF8.GetByteCount(item.Key) + Encoding.UTF8.GetByteCount(item.Value)) +
                Encoding.UTF8.GetByteCount(key) + Encoding.UTF8.GetByteCount(value);
            if (projectedBytes > MaximumCacheBytes)
                throw new InvalidOperationException("Extension cache is limited to 4 MiB.");
            _storage[key] = value;
            SaveStorage();
        }
    }

    public bool StorageRemove(string key)
    {
        EnsureCachePermission(key);
        lock (_storage)
        {
            var removed = _storage.Remove(key);
            if (removed) SaveStorage();
            return removed;
        }
    }

    public string? SecretGet(string key)
    {
        if (!_permissions.SecretKeys.Contains(key) || _permissions.SecretResolver == null)
            throw new UnauthorizedAccessException("Extension secret permission is not approved.");
        return $"{{{{allstarr-secret:{key}}}}}";
    }

    public string? SettingGet(string key)
    {
        if (_permissions.SettingKeys?.Contains(key) != true)
            throw new UnauthorizedAccessException("Extension setting is not declared by the package.");
        return ExtensionInvocationSecretScope.Resolve(key);
    }

    public object HttpGet(string url, object? headers) => HttpCall("GET", url, null, headers);

    public object HttpPost(string url, string? body, object? headers) => HttpCall("POST", url, body, headers);

    public object HttpPut(string url, string? body, object? headers) => HttpCall("PUT", url, body, headers);

    public object HttpPatch(string url, string? body, object? headers) => HttpCall("PATCH", url, body, headers);

    public object HttpDelete(string url, object? headers) => HttpCall("DELETE", url, null, headers);

    public object HttpRequest(string method, string url, string? body, object? headers) =>
        HttpCall(method, url, body, headers);

    public bool ClearCookies()
    {
        _cookies = new CookieContainer(300, 50, 4096);
        return true;
    }

    private void AddCookies(HttpRequestMessage request)
    {
        var cookies = _cookies.GetCookieHeader(request.RequestUri!);
        if (cookies.Length > 0) request.Headers.TryAddWithoutValidation("Cookie", cookies);
    }

    private void StoreCookies(Uri uri, HttpResponseMessage response)
    {
        if (!response.Headers.TryGetValues("Set-Cookie", out var cookies)) return;
        foreach (var cookie in cookies.Take(300))
        {
            try { _cookies.SetCookies(uri, cookie); }
            catch (CookieException) { }
        }
    }

    /// <summary>
    /// Opens an extension's stream link for playback. Like every other request an extension makes, each hop must stay
    /// on an approved public HTTPS origin, so a link can't lead the server to another host or into the local network.
    /// </summary>
    internal async Task<HttpResponseMessage> OpenStreamAsync(HttpRequestMessage original, CancellationToken cancellationToken)
    {
        var client = _httpClientFactory.CreateClient("ExtensionSdkV1");
        var method = original.Method;
        var current = original.RequestUri!;
        for (var hop = 0; ; hop++)
        {
            if (current.Scheme != Uri.UriSchemeHttps || !IsNetworkAllowed(current) ||
                !OutboundRequestGuard.TryCreateSafeHttpUri(current.AbsoluteUri, out _, out _))
                throw new HttpRequestException("Extension stream redirect left its approved origin.");
            using var request = new HttpRequestMessage(method, current);
            if (original.Headers.Range != null) request.Headers.Range = original.Headers.Range;
            if (original.Headers.IfRange != null) request.Headers.IfRange = original.Headers.IfRange;
            var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if ((int)response.StatusCode is not (301 or 302 or 303 or 307 or 308) || response.Headers.Location is not { } location)
                return response;
            response.Dispose();
            if (hop >= 5) throw new HttpRequestException("Too many extension stream redirects.");
            if ((int)response.StatusCode == 303 && method != HttpMethod.Head) method = HttpMethod.Get;
            current = new Uri(current, location);
        }
    }

    internal async Task<ExtensionBoundedHttpPayload> FetchBytesAsync(
        Uri uri,
        int maximumBytes,
        CancellationToken cancellationToken)
    {
        if (maximumBytes is < 1 or > 16 * 1024 * 1024)
            throw new ArgumentOutOfRangeException(nameof(maximumBytes));
        if (uri.Scheme != Uri.UriSchemeHttps || !IsNetworkAllowed(uri))
            throw new UnauthorizedAccessException("Extension artwork origin is not approved.");

        using var client = _httpClientFactory.CreateClient("ExtensionSdkV1");
        client.Timeout = TimeSpan.FromSeconds(15);
        // Each hop is checked before it is requested: an approved origin must not lead the request anywhere else.
        var current = uri;
        HttpResponseMessage? redirected = null;
        for (var hop = 0; ; hop++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, current);
            redirected = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if ((int)redirected.StatusCode is not (301 or 302 or 303 or 307 or 308) || redirected.Headers.Location is not { } location)
                break;
            redirected.Dispose();
            var next = new Uri(current, location);
            if (hop >= 5 || next.Scheme != Uri.UriSchemeHttps || !IsNetworkAllowed(next) ||
                !OutboundRequestGuard.TryCreateSafeHttpUri(next.AbsoluteUri, out _, out _))
                throw new UnauthorizedAccessException("Extension artwork redirect left its approved origin.");
            current = next;
        }
        using var response = redirected;
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException("Extension artwork request failed.", null, response.StatusCode);
        if (response.Content.Headers.ContentLength > maximumBytes)
            throw new InvalidDataException("Extension artwork exceeds the size limit.");

        await using var source = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var destination = new MemoryStream(Math.Min(maximumBytes, 256 * 1024));
        var buffer = new byte[64 * 1024];
        int read;
        while ((read = await source.ReadAsync(buffer, cancellationToken)) > 0)
        {
            if (destination.Length + read > maximumBytes)
                throw new InvalidDataException("Extension artwork exceeds the size limit.");
            destination.Write(buffer, 0, read);
        }
        return new(
            destination.ToArray(),
            response.Content.Headers.ContentType?.MediaType?.ToLowerInvariant());
    }

    public object ArtifactDownload(string url, string artifactId, object? headersObj)
    {
        var scope = ExtensionArtifactInvocationScope.Current ??
                    throw new UnauthorizedAccessException("The artifact broker is available only during a download invocation.");
        var target = scope.ResolveTemporaryPath(artifactId);
        if (!OutboundRequestGuard.TryCreateSafeHttpUri(url, out var safeUri, out _) ||
            safeUri!.Scheme != Uri.UriSchemeHttps ||
            !IsNetworkAllowed(safeUri))
            throw new UnauthorizedAccessException("Extension artifact origin is not approved.");

        using var client = _httpClientFactory.CreateClient("ExtensionSdkV1");
        using var response = SendHttpRequest(client, "GET", safeUri, null, headersObj,
            HttpCompletionOption.ResponseHeadersRead, scope.CancellationToken);
        if (response.RequestMessage?.RequestUri is not { } finalUri ||
            !IsNetworkAllowed(finalUri))
            throw new UnauthorizedAccessException("Extension artifact redirect left its approved origin.");
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException("Extension artifact request failed.", null, response.StatusCode);
        if (response.Content.Headers.ContentLength > scope.MaximumBytes)
            throw new InvalidDataException("Extension download exceeds the managed artifact size limit.");
        ExtensionInvocationBudget.Current?.AcceptMediaResponse(response, target);
        AttachDownloadResumeAsync(response, client, safeUri, headersObj, scope.CancellationToken).GetAwaiter().GetResult();
        using var content = response.Content.ReadAsStream();
        var written = scope.Write(artifactId, content, response.Content.Headers.ContentLength);
        return new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["artifactId"] = written.ArtifactId,
            ["sha256"] = written.Sha256,
            ["sizeBytes"] = written.SizeBytes,
            ["verified"] = true
        };
    }

    public object FileDownload(string url, string outputPath, object? options)
    {
        var scope = ExtensionArtifactInvocationScope.Current ??
                    throw new UnauthorizedAccessException("File access is available only during a download invocation.");
        if (!OutboundRequestGuard.TryCreateSafeHttpUri(url, out var safeUri, out _) ||
            safeUri!.Scheme != Uri.UriSchemeHttps || !IsNetworkAllowed(safeUri))
            return new { success = false, path = "", error = "permission_denied" };
        var target = scope.ResolveTemporaryPath(outputPath);
        try
        {
            using var client = _httpClientFactory.CreateClient("ExtensionSdkV1");
            using var response = SendHttpRequest(client, "GET", safeUri, null, HeaderObject(options),
                HttpCompletionOption.ResponseHeadersRead, scope.CancellationToken);
            if (response.RequestMessage?.RequestUri is not { } finalUri || !IsNetworkAllowed(finalUri))
                throw new UnauthorizedAccessException("Extension download redirect left its approved origin.");
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > scope.MaximumBytes)
                throw new InvalidDataException("Extension download exceeds the managed artifact size limit.");
            ExtensionInvocationBudget.Current?.AcceptMediaResponse(response, target);
            AttachDownloadResumeAsync(response, client, safeUri, HeaderObject(options), scope.CancellationToken).GetAwaiter().GetResult();
            using var source = response.Content.ReadAsStream(scope.CancellationToken);
            using var decrypted = scope.Progressive?.StartDeezerDownload(safeUri, finalUri, target, response.Content.Headers.ContentLength);
            var mimeType = response.Content.Headers.ContentType?.MediaType;
            using var capture = decrypted == null && scope.Progressive?.CanCaptureImmutableFlac == true &&
                Path.GetExtension(target).Equals(".flac", StringComparison.OrdinalIgnoreCase) &&
                (mimeType?.ToLowerInvariant() is null or "audio/flac" or "audio/x-flac" or "application/octet-stream")
                ? new FileStream(scope.CreateProgressiveCapturePath(), FileMode.CreateNew, FileAccess.Write, FileShare.Read)
                : null;
            if (decrypted == null)
            {
                if (capture != null) scope.Progressive!.BeginImmutableFlac(capture, target, response.Content.Headers.ContentLength);
                else scope.Progressive?.Begin(target, target, response.Content.Headers.ContentLength, mimeType);
            }
            using var destination = new FileStream(target, FileMode.Create, FileAccess.Write, FileShare.Read);
            var buffer = new byte[128 * 1024];
            long written = 0;
            int read;
            while ((read = source.ReadAsync(buffer, scope.CancellationToken).AsTask().GetAwaiter().GetResult()) > 0)
            {
                written += read;
                if (written > scope.MaximumBytes)
                    throw new InvalidDataException("Extension download exceeds the managed artifact size limit.");
                destination.Write(buffer, 0, read);
                destination.Flush();
                if (decrypted != null) decrypted.Append(buffer.AsSpan(0, read));
                else scope.Progressive?.Append(buffer.AsSpan(0, read));
            }
            scope.CancellationToken.ThrowIfCancellationRequested();
            if (response.Content.Headers.ContentLength is { } expected && written != expected)
                throw new InvalidDataException("The download length does not match its response contract.");
            decrypted?.Complete();
            return new { success = true, path = outputPath, size = written };
        }
        catch (Exception exception)
        {
            scope.Progressive?.Fail();
            if (File.Exists(target)) File.Delete(target);
            return new
            {
                success = false,
                path = "",
                error = exception is UnauthorizedAccessException ? "permission_denied" :
                exception is HttpRequestException { StatusCode: HttpStatusCode.TooManyRequests } ? "rate_limited" :
                exception is HttpRequestException { StatusCode: >= HttpStatusCode.InternalServerError } ? "service_unavailable" : "download_failed"
            };
        }
    }

    private Task AttachDownloadResumeAsync(HttpResponseMessage response, HttpClient client, Uri uri,
        object? headers, CancellationToken token) => ProviderPlaybackStream.AttachAsync(response,
        supportsByteRanges: true, (offset, end, tag, cancellation) =>
        {
            var reopened = SendHttpRequest(client, "GET", uri, null, headers,
                HttpCompletionOption.ResponseHeadersRead, cancellation, new(offset, end), tag);
            if (reopened.RequestMessage?.RequestUri != response.RequestMessage?.RequestUri)
            {
                reopened.Dispose();
                throw new IOException("The download source changed while resuming.");
            }
            return Task.FromResult(reopened);
        }, () => { }, TimeProvider.System, token);

    public bool FileExists(string path) => File.Exists(RequireFileScope().ResolveTemporaryPath(path));

    public bool FileDelete(string path)
    {
        var scope = RequireFileScope();
        var resolved = scope.ResolveTemporaryPath(path);
        scope.Progressive?.BeforeDelete(resolved);
        if (File.Exists(resolved)) File.Delete(resolved);
        return true;
    }

    public long FileSize(string path)
    {
        var resolved = RequireFileScope().ResolveTemporaryPath(path);
        return File.Exists(resolved) ? new FileInfo(resolved).Length : 0;
    }

    public object FileReadBytes(string path, object? options)
    {
        var scope = RequireFileScope();
        var resolved = scope.ResolveTemporaryPath(path);
        if (!File.Exists(resolved)) return new { success = false, data = "", size = 0L, error = "not_found" };
        var bytes = File.ReadAllBytes(resolved);
        if (bytes.LongLength > scope.MaximumBytes)
            throw new InvalidDataException("Extension file exceeds the managed artifact size limit.");
        return new { success = true, data = Convert.ToBase64String(bytes), size = bytes.LongLength };
    }

    public object FileWriteBytes(string path, string base64Data, object? options)
    {
        var scope = RequireFileScope();
        var resolved = scope.ResolveTemporaryPath(path);
        var bytes = Convert.FromBase64String(base64Data ?? string.Empty);
        if (bytes.LongLength > scope.MaximumBytes)
            throw new InvalidDataException("Extension file exceeds the managed artifact size limit.");
        Directory.CreateDirectory(Path.GetDirectoryName(resolved)!);
        File.WriteAllBytes(resolved, bytes);
        return new { success = true, path, size = bytes.LongLength };
    }

    public void PreparePatternedDownload(string trackId) =>
        ExtensionArtifactInvocationScope.Current?.Progressive?.PrepareDeezer(trackId);

    internal ExtensionDownloadPostProcessor DownloadPostProcessor { get; set; }

    public object ProcessDownloadResult(string path, string resultJson)
    {
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
        var outcome = "failed";
        long bytes = 0;
        var step = "invocation-scope";
        try
        {
            var scope = RequireFileScope();
            step = "processing-state";
            if (scope.Progressive?.Published == true) throw new InvalidDataException();
            step = "resolve-input-path";
            var resolved = scope.ResolveTemporaryPath(path);
            step = "post-processing";
            var media = DownloadPostProcessor
                .ProcessAsync(resolved, resultJson, scope.MaximumBytes, scope.CancellationToken).GetAwaiter().GetResult();
            bytes = new FileInfo(resolved).Length;
            outcome = "success";
            return new { codec = media.Codec, container = media.Container };
        }
        catch (LocalCapacityException) { outcome = "busy"; throw; }
        catch (OperationCanceledException exception)
        {
            outcome = "canceled";
            if (exception.Data[ExtensionDownloadPostProcessor.DiagnosticKey] is ExtensionMediaProcessingDiagnostic diagnostic)
                _logger.LogInformation("Extension {ExtensionId} audio processing canceled at {Step}, elapsed {ElapsedMs} ms, stderr: {Stderr}",
                    _extensionId, diagnostic.Step, diagnostic.ElapsedMs, diagnostic.Stderr);
            throw;
        }
        catch (Exception exception)
        {
            if (exception.Data[ExtensionDownloadPostProcessor.DiagnosticKey] is ExtensionMediaProcessingDiagnostic diagnostic)
                _logger.LogWarning("Extension {ExtensionId} audio {Operation} failed at {Step}: {Failure}, exit code {ExitCode}, " +
                    "input {InputBytes} bytes, output {OutputBytes} bytes, duration declared/input/output {DeclaredDuration}/{InputDuration}/{OutputDuration}, " +
                    "elapsed {ElapsedMs} ms, stderr: {Stderr}", _extensionId, diagnostic.Operation, diagnostic.Step, diagnostic.Failure,
                    diagnostic.ExitCode, diagnostic.InputBytes, diagnostic.OutputBytes, diagnostic.DeclaredDuration,
                    diagnostic.InputDuration, diagnostic.OutputDuration, diagnostic.ElapsedMs, diagnostic.Stderr);
            else
                _logger.LogWarning("Extension {ExtensionId} audio processing failed at {Step}: {Failure}",
                    _extensionId, step, exception.GetType().Name);
            if (exception is InvalidDataException && exception.Message is ExtensionDownloadPostProcessor.ConversionFailureMessage or
                ExtensionDownloadPostProcessor.ToolsUnavailableMessage or ExtensionDownloadPostProcessor.FailureMessage) throw;
            throw new InvalidDataException(ExtensionDownloadPostProcessor.FailureMessage);
        }
        finally
        {
            _logger.LogInformation("Extension {ExtensionId} audio processing {Outcome} in {ElapsedMs} ms, {Bytes} bytes",
                _extensionId, outcome, (long)System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds, bytes);
        }
    }

    public object CommitFile(string path, string artifactId)
    {
        var scope = RequireFileScope();
        var resolved = scope.ResolveTemporaryPath(path);
        using var stream = new FileStream(resolved, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (scope.Progressive?.Published == true)
        {
            var digest = Convert.ToHexString(SHA256.HashDataAsync(stream, scope.CancellationToken).AsTask().GetAwaiter().GetResult());
            scope.Progressive.Verify(resolved, digest, stream.Length);
            stream.Position = 0;
        }
        var result = scope.Write(artifactId, stream, stream.Length);
        return new { artifactId = result.ArtifactId, sha256 = result.Sha256, sizeBytes = result.SizeBytes, verified = true };
    }

    // Adapted from SpotiFLAC-Mobile (MIT), rust_backend/crates/network/src/lib.rs.
    public string RandomUserAgent() =>
        $"Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/{RandomNumberGenerator.GetInt32(127, 153)}.0.{RandomNumberGenerator.GetInt32(6000, 7500)}.{RandomNumberGenerator.GetInt32(100, 300)} Safari/537.36";

    public string AppVersion() => SpotiFlacExtensionCompatibility.AppVersion;

    public string AppUserAgent() => $"SpotiFLAC-Mobile/{AppVersion()}";

    public bool Sleep(int milliseconds)
    {
        using var timing = PlaybackStartTimings.Current?.Measure(PlaybackStartPhase.Retry, _extensionId);
        ExtensionInvocationBudget.Current?.ThrowIfRefusedForTheRest();
        if (milliseconds is < 0 or > 300_000) throw new ArgumentOutOfRangeException(nameof(milliseconds));
        (ExtensionInvocationBudget.Current is { } budget
            ? budget.DelayAsync(milliseconds)
            : Task.Delay(milliseconds)).GetAwaiter().GetResult();
        return true;
    }

    public string Sha256(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value ?? ""))).ToLowerInvariant();

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA5351:Do Not Use Broken Cryptographic Algorithms", Justification = "Part of the extension SDK host API; providers need MD5 for their own request signing.")]
    public string Md5(string value) =>
        Convert.ToHexString(MD5.HashData(Encoding.UTF8.GetBytes(value ?? ""))).ToLowerInvariant();

    public string Base64DecodeText(string value)
    {
        try { return Encoding.UTF8.GetString(Convert.FromBase64String(value ?? "")); }
        catch (FormatException) { return ""; }
    }

    public byte[] Base64Decode(string value) => Convert.FromBase64String(value ?? "");

    public string Base64DecodeString(string value) =>
        Encoding.Latin1.GetString(Convert.FromBase64String(value ?? string.Empty));

    public string Base64EncodeString(string value) =>
        Convert.ToBase64String(Encoding.Latin1.GetBytes(value ?? string.Empty));

    public byte[] Utf8Encode(string value) => Encoding.UTF8.GetBytes(value ?? string.Empty);

    public string Utf8Decode(JsValue value) => Encoding.UTF8.GetString(ConvertToByteArray(value));

    public object ParseUrl(string value, string? baseValue)
    {
        Uri? uri;
        if (baseValue != null && Uri.TryCreate(baseValue, UriKind.Absolute, out var baseUri))
            Uri.TryCreate(baseUri, value, out uri);
        else
            Uri.TryCreate(value, UriKind.Absolute, out uri);
        if (uri == null) return new { };
        return new
        {
            href = uri.AbsoluteUri,
            protocol = uri.Scheme + ":",
            hostname = uri.Host,
            host = uri.IsDefaultPort ? uri.Host : $"{uri.Host}:{uri.Port}",
            port = uri.IsDefaultPort ? "" : uri.Port.ToString(System.Globalization.CultureInfo.InvariantCulture),
            pathname = uri.AbsolutePath,
            search = uri.Query,
            hash = uri.Fragment
        };
    }

    public string ComposeUrl(string protocol, string hostname, string port, string pathname, string search, string hash)
    {
        var builder = new UriBuilder(protocol.TrimEnd(':'), hostname)
        {
            Path = string.IsNullOrEmpty(pathname) ? "/" : pathname,
            Query = (search ?? string.Empty).TrimStart('?'),
            Fragment = (hash ?? string.Empty).TrimStart('#')
        };
        if (int.TryParse(port, out var parsedPort)) builder.Port = parsedPort;
        return builder.Uri.AbsoluteUri;
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA5350:Do Not Use Weak Cryptographic Algorithms", Justification = "Part of the extension SDK host API; providers need HMAC-SHA1 for their own request signing.")]
    public byte[] HmacSHA1(JsValue keyVal, JsValue dataVal)
    {
        byte[] key = ConvertToByteArray(keyVal);
        byte[] data = ConvertToByteArray(dataVal);
        using var hmac = new HMACSHA1(key);
        return hmac.ComputeHash(data);
    }

    [System.Diagnostics.CodeAnalysis.SuppressMessage("Security", "CA5350:Do Not Use Weak Cryptographic Algorithms", Justification = "Part of the extension SDK host API; providers need HMAC-SHA1 for their own request signing.")]
    public byte[] HmacSHA1Secret(string key, JsValue dataVal)
    {
        if (!_permissions.SecretKeys.Contains(key) || _permissions.SecretResolver?.Invoke(key) is not { } secret)
            throw new UnauthorizedAccessException("Extension secret permission is not approved.");
        using var hmac = new HMACSHA1(Encoding.UTF8.GetBytes(secret));
        return hmac.ComputeHash(ConvertToByteArray(dataVal));
    }

    private byte[] ConvertToByteArray(JsValue val)
    {
        if (val.IsArray())
        {
            var arr = val.AsArray();
            var bytes = new List<byte>();
            foreach (var key in arr.GetOwnPropertyKeys())
            {
                var idxStr = key.ToString();
                if (idxStr == "length" || !int.TryParse(idxStr, out _)) continue;

                var bVal = arr.Get(key);
                if (bVal.IsNumber()) bytes.Add((byte)bVal.AsNumber());
            }
            return bytes.ToArray();
        }
        if (val.IsString())
        {
            return Encoding.UTF8.GetBytes(val.AsString());
        }
        return Array.Empty<byte>();
    }

    /// <summary>
    /// What a script gets back from a request, under the names scripts read. Few of them read the body as base64, so that
    /// copy of a response of up to 4 MiB is only made for a script that asks for it.
    /// </summary>
    private sealed class HttpAnswer(byte[] bytes)
    {
        private string? _base64;
#pragma warning disable IDE1006 // Scripts read these names.
        public bool ok { get; init; }
        public int status { get; init; }
        public int statusCode => status;
        public string statusText { get; init; } = "";
        public string url { get; init; } = "";
        public string body { get; init; } = "";
        public string bodyBase64 => _base64 ??= Convert.ToBase64String(bytes);
        public Dictionary<string, object> headers { get; init; } = [];
#pragma warning restore IDE1006
    }

    private object HttpCall(string method, string url, string? body, object? headersObj)
    {
        var request = $"{method.Trim().ToUpperInvariant()} {url}";
        try
        {
            if (!OutboundRequestGuard.TryCreateSafeHttpUri(url, out var safeUri, out _) ||
                safeUri!.Scheme != Uri.UriSchemeHttps ||
                !IsNetworkAllowed(safeUri))
                throw new UnauthorizedAccessException("Extension network origin is not approved.");
            var normalizedMethod = method.Trim().ToUpperInvariant();
            var routeKey = $"{normalizedMethod} {safeUri.GetLeftPart(UriPartial.Authority)}{safeUri.AbsolutePath}";
            // A rate limit covers the whole service, so every path on the host waits for it.
            var rateLimitKey = $"429 {safeUri.GetLeftPart(UriPartial.Authority)}";
            if (TryGetHttpCooldown(rateLimitKey, out var rateLimitSeconds, out _))
            {
                ExtensionInvocationBudget.Current?.RecordFetchFailure(request);
                ExtensionInvocationBudget.Current?.RecordRefusal(TimeSpan.FromSeconds(rateLimitSeconds));
                _lastSyntheticRateLimitResponseAt = DateTimeOffset.UtcNow;
                var seconds = rateLimitSeconds.ToString(CultureInfo.InvariantCulture);
                return new
                {
                    ok = false,
                    status = 429,
                    statusCode = 429,
                    statusText = "Too Many Requests",
                    url = safeUri.AbsoluteUri,
                    body = "",
                    bodyBase64 = "",
                    headers = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase) { ["retry-after"] = seconds },
                    error = "provider_rate_limited",
                    retryAfterSeconds = rateLimitSeconds,
                    upstreamStatusCode = 429
                };
            }
            if (TryGetHttpCooldown(routeKey, out var retryAfterSeconds, out var lastStatusCode))
            {
                ExtensionInvocationBudget.Current?.RecordFetchFailure(request);
                _lastSyntheticCooldownResponseAt = DateTimeOffset.UtcNow;
                return new
                {
                    ok = false,
                    status = 503,
                    statusCode = 503,
                    statusText = "Temporarily unavailable",
                    url = safeUri.AbsoluteUri,
                    body = "",
                    bodyBase64 = "",
                    headers = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase),
                    error = "provider_temporarily_unavailable",
                    retryAfterSeconds,
                    upstreamStatusCode = lastStatusCode
                };
            }

            using var client = _httpClientFactory.CreateClient("ExtensionSdkV1");
            client.Timeout = _networkRequestTimeout ?? TimeSpan.FromSeconds(15);

            using var response = SendHttpRequest(client, normalizedMethod, safeUri, body, headersObj);
            if (response.RequestMessage?.RequestUri is { } finalUri &&
                !IsNetworkAllowed(finalUri))
                throw new UnauthorizedAccessException("Extension redirect left its approved origin.");
            if (response.StatusCode != HttpStatusCode.TooManyRequests) ExtensionInvocationBudget.Current?.RecordAnswer();
            if (response.IsSuccessStatusCode)
            {
                RecordHttpSuccess(routeKey);
                ExtensionInvocationBudget.Current?.RecordFetch(request);
            }
            else
            {
                ExtensionInvocationBudget.Current?.RecordFetchFailure(request);
                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    var wait = HttpRetryAfter(response) ?? HttpRateLimitFallback;
                    RecordHttpRateLimit(rateLimitKey, normalizedMethod, safeUri, wait);
                    ExtensionInvocationBudget.Current?.RecordRefusal(wait);
                }
                else if (ShouldCoolDown(response.StatusCode))
                    RecordHttpFailure(routeKey, normalizedMethod, safeUri, (int)response.StatusCode,
                        response.StatusCode == HttpStatusCode.ServiceUnavailable ? HttpRetryAfter(response) : null);
            }
            if (response.Content.Headers.ContentLength > 4 * 1024 * 1024)
                throw new InvalidOperationException("Extension response exceeds 4 MiB.");
            using var responseStream = response.Content.ReadAsStream();
            using var output = new MemoryStream((int)(response.Content.Headers.ContentLength ?? 0));
            var buffer = new byte[64 * 1024];
            int bytesRead;
            while ((bytesRead = responseStream.Read(buffer, 0, buffer.Length)) > 0)
            {
                if (output.Length + bytesRead > 4 * 1024 * 1024)
                    throw new InvalidOperationException("Extension response exceeds 4 MiB.");
                output.Write(buffer, 0, bytesRead);
            }
            var bytes = output.Length == output.Capacity ? output.GetBuffer() : output.ToArray();
            var charset = response.Content.Headers.ContentType?.CharSet;
            Encoding bodyEncoding;
            try { bodyEncoding = string.IsNullOrWhiteSpace(charset) ? Encoding.UTF8 : Encoding.GetEncoding(charset); }
            catch { bodyEncoding = Encoding.UTF8; }
            var bodyText = bodyEncoding.GetString(bytes);

            var respHeaders = response.Headers.Concat(response.Content.Headers)
                .GroupBy(header => header.Key, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(group => group.Key.ToLowerInvariant(), group =>
                {
                    var values = group.SelectMany(item => item.Value).ToArray();
                    return values.Length == 1 ? (object)values[0] : values;
                }, StringComparer.OrdinalIgnoreCase);

            return new HttpAnswer(bytes)
            {
                ok = response.IsSuccessStatusCode,
                status = (int)response.StatusCode,
                statusText = response.ReasonPhrase ?? string.Empty,
                url = response.RequestMessage?.RequestUri?.AbsoluteUri ?? safeUri.AbsoluteUri,
                body = bodyText,
                headers = respHeaders
            };
        }
        catch (Exception ex)
        {
            ExtensionInvocationBudget.Current?.RecordFetchFailure(request);
            LogHttpFailure(method, url, ex);
            return new
            {
                ok = false,
                status = 0,
                statusCode = 0,
                body = "",
                error = ex is UnauthorizedAccessException ? "permission_denied" : "extension_request_failed"
            };
        }
    }

    private void LogHttpFailure(string method, string url, Exception exception)
    {
        // A listener who moved on, or another source that was quicker, says nothing about this service.
        if (exception is OperationCanceledException && ExtensionInvocationBudget.Current?.StoppedByCaller == true) return;
        var host = Uri.TryCreate(url, UriKind.Absolute, out var uri) ? uri.IdnHost : "unknown";
        var reason = exception switch
        {
            UnauthorizedAccessException => "Network permission refused.",
            FormatException => "Invalid request format.",
            ArgumentException => "Invalid request argument.",
            OperationCanceledException => "Request timed out.",
            HttpRequestException => "HTTP transport failed.",
            _ => "Request preparation or response processing failed."
        };
        var normalizedMethod = method.Trim().ToUpperInvariant();
        if (ExtensionInvocationBudget.Current?.IsHealthProbe != true)
            _logger.LogWarning(
                "Extension fetch failed for {ExtensionId}: {Method} {Host}: {Reason}",
                _extensionId, normalizedMethod, host, reason);
        _permissions.LogSink?.Invoke("warn", $"Extension fetch failed for {_extensionId}: {normalizedMethod} {host}: {reason}");
    }

    // Behaviour matches SpotiFLAC-Module-Version (MIT).
    private HttpResponseMessage SendHttpRequest(HttpClient client, string method, Uri uri, string? body, object? headers,
        HttpCompletionOption completion = HttpCompletionOption.ResponseContentRead, CancellationToken? cancellationToken = null,
        System.Net.Http.Headers.RangeHeaderValue? range = null, System.Net.Http.Headers.EntityTagHeaderValue? entityTag = null)
    {
        for (var redirects = 0; ; redirects++)
        {
            if (!OutboundRequestGuard.TryCreateSafeHttpUri(uri.AbsoluteUri, out _, out _) ||
                uri.Scheme != Uri.UriSchemeHttps || !IsNetworkAllowed(uri))
                throw new UnauthorizedAccessException("Extension redirect origin is not approved.");
            using var request = new HttpRequestMessage(new HttpMethod(method), uri);
            if (body != null)
                request.Content = new StringContent(ResolveSecretMarkers(body), Encoding.UTF8, "application/json");
            AddHeaders(request, headers);
            if (range != null) request.Headers.Range = range;
            if (entityTag != null) request.Headers.IfRange = new System.Net.Http.Headers.RangeConditionHeaderValue(entityTag);
            AddCookies(request);
            if (!request.Headers.Contains("User-Agent"))
                request.Headers.TryAddWithoutValidation("User-Agent", "Spotiflac-Extension/1.0");
            var response = client.SendAsync(request, completion,
                cancellationToken ?? ExtensionInvocationBudget.Current?.Token ?? CancellationToken.None).GetAwaiter().GetResult();
            StoreCookies(uri, response);
            if (response.Headers.Location is not { } location ||
                (int)response.StatusCode is not (301 or 302 or 303 or 307 or 308)) return response;
            using (response)
            {
                if (redirects >= 5) throw new HttpRequestException("Too many redirects.");
                var next = new Uri(uri, location);
                if (!next.GetLeftPart(UriPartial.Authority).Equals(uri.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase))
                {
                    headers = null;
                    if (body != null) throw new UnauthorizedAccessException("Extension request body cannot be redirected to another origin.");
                }
                if ((int)response.StatusCode is not (307 or 308) && method != "HEAD")
                {
                    method = "GET";
                    body = null;
                }
                uri = next;
            }
        }
    }

    private bool TryGetHttpCooldown(
        string routeKey,
        out int retryAfterSeconds,
        out int lastStatusCode)
    {
        lock (_httpFailureLock)
        {
            if (_httpFailureStates.TryGetValue(routeKey, out var state) &&
                state.BlockedUntil > _clock.GetUtcNow())
            {
                retryAfterSeconds = Math.Max(
                    1,
                    (int)Math.Ceiling((state.BlockedUntil - _clock.GetUtcNow()).TotalSeconds));
                lastStatusCode = state.LastStatusCode;
                return true;
            }
        }

        retryAfterSeconds = 0;
        lastStatusCode = 0;
        return false;
    }

    private void RecordHttpSuccess(string routeKey)
    {
        ExtensionHttpFailureState? recovered = null;
        lock (_httpFailureLock)
        {
            if (_httpFailureStates.Remove(routeKey, out var state) &&
                state.ConsecutiveFailures >= HttpFailureThreshold)
                recovered = state;
        }

        if (recovered != null && ExtensionInvocationBudget.Current?.IsHealthProbe != true)
        {
            _logger.LogInformation(
                "Extension provider route recovered {EventCode} for {ExtensionId} after HTTP {StatusCode}",
                "extension.http.recovered",
                _extensionId,
                recovered.LastStatusCode);
        }
    }

    private void RecordHttpFailure(
        string routeKey,
        string method,
        Uri uri,
        int statusCode,
        TimeSpan? statedWait)
    {
        var now = _clock.GetUtcNow();
        TimeSpan? openedCooldown = null;
        lock (_httpFailureLock)
        {
            _httpFailureStates.TryGetValue(routeKey, out var previous);
            // Requests that were already on their way when the pause began say nothing new about the service.
            if (previous?.BlockedUntil > now) return;
            var sameOutage = previous != null && (now - previous.LastFailureAt <= HttpFailureWindow ||
                now - previous.BlockedUntil <= HttpPauseMemory);
            var failures = sameOutage ? previous!.ConsecutiveFailures + 1 : 1;
            var blockedUntil = DateTimeOffset.MinValue;
            if (failures >= HttpFailureThreshold)
            {
                var multiplier = 1 << Math.Min(failures - HttpFailureThreshold, 4);
                var cooldown = TimeSpan.FromTicks(Math.Min(
                    HttpMaximumCooldown.Ticks,
                    HttpInitialCooldown.Ticks * multiplier));
                openedCooldown = cooldown;
            }
            // A service that says when it will be back is not asked before then, from its first refusal on.
            if (statedWait is { } wait && (openedCooldown is not { } own || wait > own)) openedCooldown = wait;
            if (openedCooldown is { } pause) blockedUntil = now + pause;

            _httpFailureStates[routeKey] = new ExtensionHttpFailureState(
                failures,
                now,
                blockedUntil,
                statusCode);
        }

        if (openedCooldown is { } duration && ExtensionInvocationBudget.Current?.IsHealthProbe != true)
        {
            _logger.LogWarning(
                "Extension provider route paused {EventCode} for {ExtensionId}: {Method} {Host}{Path} returned HTTP {StatusCode}; retrying after {RetryAfterSeconds}s",
                "extension.http.cooldown",
                _extensionId,
                method,
                uri.Host,
                uri.AbsolutePath,
                statusCode,
                (int)duration.TotalSeconds);
        }
    }

    // A 429 is the service asking for a pause of its stated length. Honouring it straight away keeps an extension's own
    // retries from reaching the service again, and it never grows into the long failure cooldown.
    private void RecordHttpRateLimit(string rateLimitKey, string method, Uri uri, TimeSpan wait)
    {
        var now = _clock.GetUtcNow();
        bool opened;
        lock (_httpFailureLock)
        {
            _httpFailureStates.TryGetValue(rateLimitKey, out var previous);
            var blockedUntil = now + wait;
            if (previous != null && previous.BlockedUntil > blockedUntil) blockedUntil = previous.BlockedUntil;
            opened = previous == null || previous.BlockedUntil <= now;
            _httpFailureStates[rateLimitKey] = new ExtensionHttpFailureState(1, now, blockedUntil,
                (int)HttpStatusCode.TooManyRequests);
        }

        if (opened && ExtensionInvocationBudget.Current?.IsHealthProbe != true)
        {
            _logger.LogWarning(
                "Extension provider route paused {EventCode} for {ExtensionId}: {Method} {Host}{Path} returned HTTP {StatusCode}; retrying after {RetryAfterSeconds}s",
                "extension.http.rate_limited",
                _extensionId,
                method,
                uri.Host,
                uri.AbsolutePath,
                (int)HttpStatusCode.TooManyRequests,
                (int)Math.Ceiling(wait.TotalSeconds));
        }
    }

    private TimeSpan? HttpRetryAfter(HttpResponseMessage response)
    {
        var wait = response.Headers.RetryAfter?.Delta ?? response.Headers.RetryAfter?.Date - _clock.GetUtcNow();
        return wait is not { } value || value <= TimeSpan.Zero ? null
            : value > HttpMaximumCooldown ? HttpMaximumCooldown : value;
    }

    // A 400 is about the one request that was sent, so it must not take the route away from the next song.
    private static bool ShouldCoolDown(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.Unauthorized
            or HttpStatusCode.Forbidden ||
        (int)statusCode >= 500;

    private sealed record ExtensionHttpFailureState(
        int ConsecutiveFailures,
        DateTimeOffset LastFailureAt,
        DateTimeOffset BlockedUntil,
        int LastStatusCode);

    private sealed record ExtensionRuntimeLogState(
        DateTimeOffset LastEmittedAt,
        int SuppressedCount);

    private void AddHeaders(HttpRequestMessage request, object? headersObj)
    {
        var headers = headersObj switch
        {
            Jint.Native.Object.ObjectInstance obj => obj.GetOwnProperties()
                .Select(prop => new KeyValuePair<string, string>(
                    prop.Key.ToString(), obj.Get(prop.Key).ToString())),
            IDictionary<string, object?> values => values.Select(item =>
                new KeyValuePair<string, string>(item.Key, item.Value?.ToString() ?? string.Empty)),
            IDictionary<string, string> values => values,
            _ => []
        };
        foreach (var header in headers)
        {
            var headerKey = header.Key;
            var headerVal = ResolveSecretMarkers(header.Value);
            if (string.IsNullOrEmpty(headerVal) || headerKey.Contains('\r') || headerKey.Contains('\n') ||
                headerVal.Contains('\r') || headerVal.Contains('\n') ||
                headerKey.Equals("Host", StringComparison.OrdinalIgnoreCase) ||
                headerKey.Equals("Content-Length", StringComparison.OrdinalIgnoreCase))
                continue;
            if (headerKey.Equals("Content-Type", StringComparison.OrdinalIgnoreCase) && request.Content != null)
                request.Content.Headers.ContentType = System.Net.Http.Headers.MediaTypeHeaderValue.Parse(headerVal);
            else
                request.Headers.TryAddWithoutValidation(headerKey, headerVal);
        }
    }

    private static object? HeaderObject(object? options)
    {
        if (options is not Jint.Native.Object.ObjectInstance value) return options;
        var headers = value.Get("headers");
        return headers.IsObject() ? headers.AsObject() : options;
    }

    private static ExtensionArtifactInvocationScope RequireFileScope() =>
        ExtensionArtifactInvocationScope.Current ??
        throw new UnauthorizedAccessException("File access is available only during a download invocation.");

    private void EnsureCachePermission(string key)
    {
        if (string.IsNullOrWhiteSpace(key) || (!_permissions.CacheKeys.Contains(key) && !_permissions.CacheKeys.Contains("*")))
            throw new UnauthorizedAccessException("Extension cache permission is not approved.");
    }

    internal bool IsNetworkAllowed(Uri uri)
    {
        var origin = uri.GetLeftPart(UriPartial.Authority) + "/";
        if (_permissions.NetworkOrigins.Contains(origin)) return true;
        foreach (var permission in _permissions.NetworkOrigins)
        {
            if (!permission.StartsWith("https://*.", StringComparison.OrdinalIgnoreCase)) continue;
            var suffix = permission["https://*".Length..].TrimEnd('/');
            if (uri.Scheme == Uri.UriSchemeHttps &&
                uri.Host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) &&
                uri.Host.Length > suffix.Length) return true;
        }
        return false;
    }

    private string ResolveSecretMarkers(string value)
    {
        foreach (var key in _permissions.SecretKeys)
        {
            var marker = $"{{{{allstarr-secret:{key}}}}}";
            if (!value.Contains(marker, StringComparison.Ordinal)) continue;
            var secret = _permissions.SecretResolver?.Invoke(key) ??
                         throw new UnauthorizedAccessException("Extension account secret is unavailable.");
            value = value.Replace(marker, secret, StringComparison.Ordinal);
        }
        return value;
    }

    private void LoadStorage()
    {
        if (File.Exists(_storageFile))
        {
            try
            {
                var txt = File.ReadAllText(_storageFile);
                var data = JsonSerializer.Deserialize<Dictionary<string, string>>(txt);
                if (data != null)
                {
                    var approved = data.Where(item => (_permissions.CacheKeys.Contains(item.Key) || _permissions.CacheKeys.Contains("*")) &&
                                                       item.Value.Length <= 256 * 1024)
                        .Take(MaximumCacheKeys).ToArray();
                    var bytes = approved.Sum(item => Encoding.UTF8.GetByteCount(item.Key) +
                                                     Encoding.UTF8.GetByteCount(item.Value));
                    if (bytes <= MaximumCacheBytes)
                        foreach (var item in approved) _storage[item.Key] = item.Value;
                }
            }
            catch { }
        }
    }

    private void SaveStorage()
    {
        try
        {
            var txt = JsonSerializer.Serialize(_storage);
            var temporary = _storageFile + ".tmp";
            File.WriteAllText(temporary, txt);
            File.Move(temporary, _storageFile, true);
        }
        catch
        {
            try { File.Delete(_storageFile + ".tmp"); } catch { }
            throw;
        }
    }
}
