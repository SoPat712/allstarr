using allstarr.Core.Operations;
using allstarr.Core.Storage;
using allstarr.Services.Admin;
using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace allstarr.Providers.Extensions;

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

    public bool RemoteInstallEnabled =>
        _configuration.GetValue("Extensions:AllowRemoteInstall", false);

    public bool IsTrustedInstallClient(IPAddress? remoteIp)
    {
        var normalized = remoteIp == null ? null : AdminNetworkBindingPolicy.NormalizeAddress(remoteIp);
        return AdminNetworkBindingPolicy.IsRemoteIpAllowed(
                   remoteIp, AdminNetworkBindingPolicy.ParseTrustedSubnets(_configuration)) ||
               normalized != null && AdminNetworkBindingPolicy.ResolveContainerGateways(_configuration).Contains(normalized);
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
                "Enter the public HTTPS address of a JSON file, without a sign-in or a # in it" + (string.IsNullOrEmpty(reason) ? "." : $": {reason}."));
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
                "Extensions can only be installed from your home network unless Install extensions from outside your home network is on in Settings → Advanced.");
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
            throw new InvalidOperationException("This extension's files are gone, and it didn't come from a catalog. Install it again from its file or link.");
        if (!RemoteInstallEnabled && !trustedAdminRequest)
            throw new UnauthorizedAccessException("Restoring package files is limited to this server and trusted admin networks.");
        var registry = (await _controlPlane.ListRegistriesAsync(cancellationToken))
            .SingleOrDefault(item => item.Id == package.RegistryId && item.Enabled)
            ?? throw new InvalidOperationException("Enable its catalog under Manage catalogs before retrying.");
        var items = await ReadCatalogAsync(registry, cancellationToken);
        var item = items.SingleOrDefault(item => item.Id == package.ExtensionId && item.Version == package.Version)
            ?? throw new InvalidOperationException("The catalog no longer offers this version. Install the one it has and review its permissions.");
        if (!string.IsNullOrEmpty(item.Sha256) && !item.Sha256.Equals(package.Sha256, StringComparison.OrdinalIgnoreCase))
            throw new ExtensionSdkValidationException("The catalog's checksum for this version changed, so a retry can't replace the verified package.");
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
            throw new ArgumentException("Enter a public HTTPS address without a sign-in or a # in it.");

        string? stagingDirectory = null;
        try
        {
            using var client = _httpClientFactory.CreateClient(PackageHttpClientName);
            client.Timeout = TimeSpan.FromSeconds(15);
            var stagingName = $"{ExtensionControlPlaneService.InstallFolderPrefix}{Guid.NewGuid():N}";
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
