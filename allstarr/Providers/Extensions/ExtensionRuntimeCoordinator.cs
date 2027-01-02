using allstarr.Core.Caching;
using allstarr.Core.Playback;
using allstarr.Providers.Contracts;
using allstarr.Core.Identity;
using allstarr.Providers.Spotify;
using allstarr.Core.Operations;
using allstarr.Core.Storage;
using allstarr.Core.Downloads;
using Microsoft.EntityFrameworkCore;
using Microsoft.AspNetCore.DataProtection;
using System.Collections.Concurrent;
using System.Text.Json;

namespace allstarr.Providers.Extensions;

public sealed partial class ExtensionRuntimeCoordinator : IHostedService, IAsyncDisposable, IQuietMemoryHolder
{
    private const long MaximumStorageBytesPerExtension = 4L * 1024 * 1024;
    private readonly IDbContextFactory<AllstarrDbContext> _factory;
    private readonly ExtensionControlPlaneService _controlPlane;
    private readonly IDynamicProviderRegistry _registry;
    private readonly IProviderRegistry _readRegistry;
    private readonly IHttpClientFactory _clients;
    private readonly IProviderAccountSecretAccessor _secrets;
    private readonly ILogger<ExtensionRuntimeCoordinator> _logger;
    private readonly ProviderDownloadArtifactResolver _downloadArtifacts;
    private readonly ProviderDownloadWorkspaceOptions _downloadOptions;
    private readonly ExtensionExecutionOptions _executionOptions;
    private readonly string _runtimeRoot;
    private readonly TimeProvider _timeProvider;
    private readonly MediaConversionGate _conversions;
    private readonly string _packageRoot;
    private readonly ExtensionSharedSignIns _sharedSignIns;
    private readonly IDataProtector _sessionProtector;
    private readonly ConcurrentDictionary<Guid, ExtensionSandbox> _sandboxes = new();
    private readonly object _runtimeMutationLock = new();
    private readonly SemaphoreSlim _runtimeGate = new(1, 1);
    private readonly SemaphoreSlim _sessionAccountGate = new(1, 1);
    private const string SessionSourceSetting = ExtensionAccountLeftovers.SessionSourceSetting;
    private readonly allstarr.Core.Providers.IProviderCheckRequests? _checkRequests;
    private int _startupRenewalAttempted;
    private readonly ExtensionSessionVerificationClient? _sessionVerification;
    private readonly allstarr.Core.Jobs.DurableJobQueue? _sessionJobs;

    public ExtensionRuntimeCoordinator(
        IDbContextFactory<AllstarrDbContext> factory,
        ExtensionControlPlaneService controlPlane,
        IDynamicProviderRegistry registry,
        IProviderRegistry readRegistry,
        IHttpClientFactory clients,
        IProviderAccountSecretAccessor secrets,
        ProviderDownloadArtifactResolver downloadArtifacts,
        ProviderDownloadWorkspaceOptions downloadOptions,
        IConfiguration configuration,
        ILogger<ExtensionRuntimeCoordinator> logger,
        IDataProtectionProvider? dataProtectionProvider = null,
        allstarr.Core.Providers.IProviderCheckRequests? checkRequests = null,
        TimeProvider? timeProvider = null,
        ExtensionSessionVerificationClient? sessionVerification = null,
        allstarr.Core.Jobs.DurableJobQueue? sessionJobs = null, MediaConversionGate? conversions = null)
    {
        _conversions = conversions ?? new MediaConversionGate(new(configuration));
        _sessionVerification = sessionVerification;
        _sessionJobs = sessionJobs;
        _executionOptions = configuration.GetSection(ExtensionExecutionOptions.SectionName)
            .Get<ExtensionExecutionOptions>() ?? new();
        _executionOptions.GetSignedDownloadRequestTimeout();
        _checkRequests = checkRequests;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _factory = factory;
        _controlPlane = controlPlane;
        _registry = registry;
        _readRegistry = readRegistry;
        _clients = clients;
        _secrets = new ExtensionAccountValues(factory, secrets);
        _downloadArtifacts = downloadArtifacts;
        _downloadOptions = downloadOptions;
        _logger = logger;
        _sessionProtector = (dataProtectionProvider ?? new EphemeralDataProtectionProvider())
            .CreateProtector("allstarr.extensions.signed-session.v1");
        _packageRoot = Path.GetFullPath(configuration["Extensions:Directory"] ??
                                        Path.Combine(Directory.GetCurrentDirectory(), "extensions"));
        _runtimeRoot = Path.Combine(_packageRoot, ".runtime");
        _sharedSignIns = new(Path.Combine(_runtimeRoot, ".shared-sign-ins"), _sessionProtector, _timeProvider);
    }

    // Restoring every extension can take minutes when a source is slow or the database is busy at boot, so it runs beside
    // startup and the server answers meanwhile. An extension that fails is tried again a few times before it is left off.
    private static readonly TimeSpan[] RestoreRetries = [TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2), TimeSpan.FromMinutes(5)];
    private readonly CancellationTokenSource _stopping = new();

    internal Task Restored { get; private set; } = Task.CompletedTask;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        Restored = Task.Run(() => RestoreAsync(_stopping.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    private async Task RestoreAsync(CancellationToken cancellationToken)
    {
        try
        {
            await WithRuntimeGateAsync(async () =>
            {
                await _controlPlane.ReconcileSupersededPackagesAsync(cancellationToken);
                return true;
            }, cancellationToken);
            HashSet<Guid>? retrying = null;
            for (var attempt = 0; ; attempt++)
            {
                await using var db = await _factory.CreateDbContextAsync(cancellationToken);
                var active = (await db.ExtensionPackages.AsNoTracking()
                    .Where(item => item.State == ExtensionPackageState.Active)
                    .OrderBy(item => item.ExtensionId)
                    .ToListAsync(cancellationToken))
                    .Where(item => retrying == null || retrying.Contains(item.Id) && !_sandboxes.ContainsKey(item.Id)).ToList();
                var failed = new HashSet<Guid>();
                foreach (var package in active)
                {
                    try
                    {
                        var build = await BuildRegistrationAsync(package, cancellationToken);
                        await WithRuntimeGateAsync(async () =>
                        {
                            // An update may have replaced this version while it was being built.
                            if ((await GetPackageAsync(package.Id, cancellationToken)).State != ExtensionPackageState.Active)
                            {
                                build.Sandbox.Cleanup();
                                return false;
                            }
                            await RegisterRuntimeAsync(package, build, cancellationToken);
                            return true;
                        }, cancellationToken);
                    }
                    catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
                    {
                        if (attempt < RestoreRetries.Length)
                        {
                            _logger.LogWarning("Active extension {ExtensionId} could not be restored yet ({ExceptionType}); trying again in {Delay}",
                                package.ExtensionId, exception.GetType().Name, RestoreRetries[attempt]);
                            failed.Add(package.Id);
                            continue;
                        }
                        _logger.LogError(exception, "Active extension {ExtensionId} could not be restored", package.ExtensionId);
                        await _controlPlane.WriteLogAsync(package.Id, "error", "runtime.restore-failed",
                            "The active package could not be restored into the provider runtime.", "extension-startup", cancellationToken);
                    }
                }
                if (failed.Count == 0 || attempt >= RestoreRetries.Length) return;
                await Task.Delay(RestoreRetries[attempt], _timeProvider, cancellationToken);
                retrying = failed;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception exception)
        {
            _logger.LogError(exception, "Extension restore stopped before every active extension was back");
        }
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _stopping.CancelAsync();
        await Restored.WaitAsync(cancellationToken).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        // A runtime still busy when the host's stop time runs out must not turn a clean exit into a crash (which also
        // writes a memory dump the size of the process); its sandbox files are left for the next start to clear.
        try { await StopRuntimesAsync(cancellationToken); }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogWarning("Extension runtimes were still busy when Allstarr stopped; their cleanup was skipped");
        }
    }

    private Task StopRuntimesAsync(CancellationToken cancellationToken) => WithRuntimeGateAsync(async () =>
    {
        foreach (var sandbox in _sandboxes.Values)
        {
            if (_readRegistry.TryGetCapability<ExtensionDownloadStreamingCapabilityAdapter>(sandbox.Id,
                    ProviderCapabilityKind.Streaming, out var streaming))
                await streaming!.DisposeAsync();
            sandbox.Cleanup();
        }
        return true;
    }, cancellationToken);

    public ValueTask DisposeAsync() => new(StopAsync(CancellationToken.None));

    public Task RefreshSignedSessionsAsync(CancellationToken cancellationToken = default)
    {
        var firstInvocation = Interlocked.Exchange(ref _startupRenewalAttempted, 1) == 0;
        return firstInvocation
            ? ExtensionSessionStartupRetry.RunAsync(RefreshSignedSessionsOnceAsync, _timeProvider, cancellationToken)
            : RefreshSignedSessionsOnceAsync(cancellationToken);
    }

    private async Task<bool> RefreshSignedSessionsOnceAsync(CancellationToken cancellationToken)
    {
        var networkNotReady = false;
        foreach (var packageId in _sandboxes.Keys)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                networkNotReady |= await WithRuntimeGateAsync(() =>
                    RefreshSignedSessionsForPackageAsync(packageId, cancellationToken), cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (Exception)
            {
                // Do not include transport details or session material in diagnostics.
                _logger.LogWarning("An extension session renewal check could not complete; it will be retried next tick");
            }
        }
        return networkNotReady;
    }

    private async Task<bool> RefreshSignedSessionsForPackageAsync(Guid packageId, CancellationToken cancellationToken,
        IReadOnlyList<ExtensionSignedSessionConfig>? previousVersions = null)
    {
        var package = await GetPackageAsync(packageId, cancellationToken);
        if (package.State != ExtensionPackageState.Active ||
            !_sandboxes.TryGetValue(packageId, out var sandbox) || !sandbox.HasSignedSession) return false;
        var networkNotReady = false;
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        var accounts = await db.ProviderAccounts.AsNoTracking()
            .Where(item => item.ProviderId == package.ExtensionId && item.Enabled &&
                (item.OwnerUserId == null || db.Users.Any(user => user.Id == item.OwnerUserId && user.Enabled)))
            .ToListAsync(cancellationToken);
        // Connections left from another catalog, or beside this extension's own, are neither renewed nor signed in by the
        // helper: nothing uses them, and an administrator removes them.
        var leftovers = await ExtensionAccountLeftovers.FindAsync(db, accounts, cancellationToken);
        foreach (var account in accounts.Where(item => !ProviderAccountSettings.IsRemoved(item) && !leftovers.ContainsKey(item.Id)))
        {
            using var scope = sandbox.OpenAccount(account.Id);
            var client = sandbox.SignedSessionClient;
            var view = previousVersions == null ? null : await client.AdoptPreviousVersionAsync(previousVersions, cancellationToken);
            view ??= await sandbox.RefreshSignedSessionIfDueAsync(cancellationToken);
            if (_sessionVerification?.Enabled == true && _sessionJobs != null)
                await EnqueueSessionVerificationAsync(package, account, client, cancellationToken);
            if (view == null) continue;
            networkNotReady |= view.LastRenewalFailure == "network_not_ready";
            // A restored or renewed sign-in is checked now, so checks that said "sign in" before it are replaced.
            if (view.Restored || view.State == ExtensionSessionStates.SignedIn && view.LastRenewalFailure == null)
                _checkRequests?.Request(package.ExtensionId, account.Id);
            var (level, code, text) = RenewalLog(view);
            await _controlPlane.WriteLogAsync(packageId, level, code, text, "extension-session", cancellationToken);
        }
        return networkNotReady;
    }

    /// <summary>Whether a search, a download or a song is running through this extension right now.</summary>
    internal bool IsInUse(string extensionId) =>
        _sandboxes.Values.Any(item => item.Id == extensionId && item.IsInUse) ||
        _readRegistry.TryGetCapability<ExtensionDownloadStreamingCapabilityAdapter>(extensionId,
            ProviderCapabilityKind.Streaming, out var streaming) && streaming!.HasOpenSessions;

    public Task<ExtensionPackageRecord> ActivateAsync(
        Guid packageId, long expectedRevision, CancellationToken cancellationToken = default) =>
        ActivateAsync(packageId, expectedRevision, null, null, cancellationToken);

    /// <summary>
    /// Turns a staged version on. For an extension that updates itself, <paramref name="replaces"/> is the running version
    /// it takes the place of and <paramref name="busy"/> the last look before the swap: in use, nothing changes.
    /// </summary>
    internal async Task<ExtensionPackageRecord> ActivateAsync(Guid packageId, long expectedRevision,
        ExtensionPackageRecord? replaces, Func<bool>? busy, CancellationToken cancellationToken)
    {
        var package = await GetPackageAsync(packageId, cancellationToken);
        RuntimeBuild build;
        try
        {
            build = await BuildRegistrationAsync(package, cancellationToken);
            RejectBuiltInCollision(build.Registration.Descriptor.Id);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            await _controlPlane.AbandonStagingAsync(packageId, expectedRevision, CancellationToken.None);
            throw;
        }
        catch (Exception exception)
        {
            await _controlPlane.FailStagingAsync(
                packageId, expectedRevision, "runtime_validation_failed", CancellationToken.None);
            if (ExtensionControlPlaneService.IsGoingBack(package))
                throw await _controlPlane.CannotGoBackAsync(package, exception);
            throw;
        }
        return await WithRuntimeGateAsync(async () =>
        {
            if (busy?.Invoke() == true) throw new ExtensionInUseException();
            ExtensionPackageRecord active;
            try { active = await _controlPlane.ActivateAsync(packageId, expectedRevision, cancellationToken, replaces); }
            catch (ExtensionSdkValidationException exception) when (ExtensionControlPlaneService.IsGoingBack(package))
            {
                throw await _controlPlane.CannotGoBackAsync(package, exception);
            }
            await RegisterRuntimeAsync(package, build, cancellationToken);
            return active;
        }, cancellationToken);
    }

    public Task DisableAsync(Guid packageId, long expectedRevision, CancellationToken cancellationToken = default) =>
        WithRuntimeGateAsync(async () =>
        {
            var package = await GetPackageAsync(packageId, cancellationToken);
            await _controlPlane.DisableAsync(packageId, expectedRevision, cancellationToken);
            await RemoveRuntimeAsync(package);
            return true;
        }, cancellationToken);

    public Task<ExtensionPackageRecord> ResetPermissionsForReviewAsync(
        Guid packageId,
        long expectedRevision,
        CancellationToken cancellationToken = default) => WithRuntimeGateAsync(async () =>
        {
            var package = await GetPackageAsync(packageId, cancellationToken);
            var reset = await _controlPlane.ResetPermissionsForReviewAsync(
                packageId, expectedRevision, cancellationToken);
            await RemoveRuntimeAsync(package);
            return reset;
        }, cancellationToken);

    public Task<ExtensionPackageRecord> UninstallAsync(
        Guid packageId, long expectedRevision,
        CancellationToken cancellationToken = default) => WithRuntimeGateAsync(async () =>
        {
            var package = await GetPackageAsync(packageId, cancellationToken);
            // Uninstalling a running extension turns it off first, so it takes one step instead of a refusal that says
            // to disable it. The revision the caller saw still has to be the current one.
            if (package.State == ExtensionPackageState.Active)
            {
                await _controlPlane.DisableAsync(packageId, expectedRevision, cancellationToken);
                await RemoveRuntimeAsync(package);
                expectedRevision++;
            }
            var uninstalled = await _controlPlane.UninstallAsync(packageId, expectedRevision, cancellationToken);
            await RemoveRuntimeAsync(package);
            try
            {
                _controlPlane.DeletePackageContents(package.PackagePath);
                if (await RetiredRuntimeStateAsync(package, cancellationToken) is { } runtimeState &&
                    Directory.Exists(runtimeState))
                    Directory.Delete(runtimeState, recursive: true);
            }
            catch (Exception exception)
            {
                _logger.LogWarning(exception, "Uninstalled extension content requires filesystem cleanup for {ExtensionId}", package.ExtensionId);
                await _controlPlane.WriteLogAsync(package.Id, "warning", "package.cleanup-pending",
                    "Package state is uninstalled but its staged directory still requires cleanup.",
                    "extension-uninstall", cancellationToken);
            }
            return uninstalled;
        }, cancellationToken);

    // What a script stored for a provider account goes once the account is removed.
    private async Task ForgetRemovedAccountsAsync(string runtimeState, CancellationToken cancellationToken)
    {
        var folder = new DirectoryInfo(Path.Combine(runtimeState, "accounts"));
        if (!folder.Exists) return;
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        var accounts = (await db.ProviderAccounts.AsNoTracking().ToListAsync(cancellationToken))
            .Where(item => !ProviderAccountSettings.IsRemoved(item)).Select(item => item.Id).ToHashSet();
        foreach (var stored in folder.EnumerateDirectories())
            if (Guid.TryParseExact(stored.Name, "N", out var account) && !accounts.Contains(account))
                try { stored.Delete(recursive: true); }
                catch (IOException exception) { _logger.LogWarning(exception, "Stored values of a removed account could not be deleted"); }
    }

    private async Task<string?> RetiredRuntimeStateAsync(ExtensionPackageRecord package, CancellationToken cancellationToken)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        var remainingSources = await db.ExtensionPackages.AsNoTracking()
            .Where(item => item.Id != package.Id && item.ExtensionId == package.ExtensionId &&
                           (item.State != ExtensionPackageState.Uninstalled && item.State != ExtensionPackageState.RolledBack ||
                            item.KeptAt != null))
            .Select(item => item.RegistryId)
            .ToListAsync(cancellationToken);
        if (remainingSources.Count == 0) return ContainedPath(_runtimeRoot, Path.Combine(_runtimeRoot, package.ExtensionId));
        return remainingSources.Contains(package.RegistryId)
            ? null
            : SessionStateDirectory(package.ExtensionId, package.RegistryId);
    }

    private string SessionStateDirectory(string extensionId, Guid? registryId) => ContainedPath(_runtimeRoot,
        Path.Combine(_runtimeRoot, extensionId, "sessions", registryId?.ToString("N") ?? "local"));

    private static string ContainedPath(string root, string path)
    {
        var fullPath = Path.GetFullPath(path);
        var relative = Path.GetRelativePath(root, fullPath);
        if (Path.IsPathRooted(relative) || relative is "" or "." or ".." ||
            relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new UnauthorizedAccessException("Extension cleanup path is outside its root.");
        return fullPath;
    }

    private async Task<T> WithRuntimeGateAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken)
    {
        await _runtimeGate.WaitAsync(cancellationToken);
        try { return await operation(); }
        finally { _runtimeGate.Release(); }
    }

    internal static void ValidateRuntimeFeatures(ExtensionSdkManifest manifest)
    {
        var unsupported = (manifest.RequiredRuntimeFeatures ?? [])
            .Where(feature => !SupportedRuntimeFeatures.Contains(feature)).ToArray();
        if (unsupported.Length != 0)
            throw new ExtensionSdkValidationException(
                $"This extension requires runtime features that Allstarr does not support yet: {string.Join(", ", unsupported)}.");
    }

    private async Task<RuntimeBuild> BuildRegistrationAsync(
        ExtensionPackageRecord package, CancellationToken cancellationToken)
    {
        var storedManifest = ExtensionSdkV1.ParseManifest(package.ManifestJson);
        var downloadBackedStreaming = SpotiFlacExtensionCompatibility.UsesDownloadBackedStreaming(storedManifest);
        var script = await File.ReadAllTextAsync(Path.Combine(package.PackagePath, storedManifest.EntryPoint), cancellationToken);
        var manifestJson = SpotiFlacExtensionCompatibility.ReconcileMetadataHooks(
            SpotiFlacExtensionCompatibility.EnsureDownloadStreamingCapability(package.ManifestJson), script);
        var manifest = ExtensionSdkV1.ParseManifest(manifestJson);
        if (!manifest.Id.Equals(package.ExtensionId, StringComparison.Ordinal) ||
            !manifest.Version.Equals(package.Version, StringComparison.Ordinal))
            throw new ExtensionSdkValidationException("Stored extension identity does not match its manifest.");
        var actualHash = ExtensionSdkV1.ComputePackageContentSha256(package.PackagePath);
        if (!actualHash.Equals(package.ContentSha256, StringComparison.OrdinalIgnoreCase))
            throw new ExtensionSdkValidationException("Extension package contents changed after staging.");
        ValidateRuntimeFeatures(manifest);
        var approved = await ApprovedPermissionsAsync(package.Id, cancellationToken);
        var approvedKeys = approved.Select(item => (item.PermissionKind, item.PermissionValue)).ToHashSet();
        var runtimeManifest = manifest with
        {
            Permissions = manifest.Permissions.Where(item =>
                approvedKeys.Contains((item.Kind.ToString().ToLowerInvariant(), item.Value))).ToArray()
        };
        var networkPermissions = approved.Where(item => item.PermissionKind == "network")
            .Select(item => item.PermissionValue).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var origins = networkPermissions.Where(item => !item.Contains('*'))
            .Select(item => new Uri(item)).ToArray();
        var cacheKeys = approved.Where(item => item.PermissionKind == "cache")
            .Select(item => item.PermissionValue).ToHashSet(StringComparer.Ordinal);
        var secretKeys = approved.Where(item => item.PermissionKind == "secret")
            .Select(item => item.PermissionValue).ToHashSet(StringComparer.Ordinal);
        var permissions = new ExtensionRuntimePermissionSet(
            networkPermissions,
            cacheKeys, secretKeys, ExtensionInvocationSecretScope.Resolve,
            (level, message) => _controlPlane.WriteLogAsync(package.Id, level, "runtime.log", message,
                "extension-runtime", CancellationToken.None).GetAwaiter().GetResult(),
            ReadableSettings(manifest, SpotiFlacExtensionCompatibility.IsNormalizedManifest(manifestJson), secretKeys),
            (level, code, message) => _controlPlane.WriteLogAsync(package.Id, level, code, message,
                "extension-session", CancellationToken.None).GetAwaiter().GetResult());
        var runtimeState = Path.Combine(_runtimeRoot, manifest.Id);
        await ForgetRemovedAccountsAsync(runtimeState, cancellationToken);
        var sandbox = new ExtensionSandbox(package.PackagePath, manifestJson,
            script,
            _clients, _logger, permissions, runtimeState,
            _sessionProtector, SessionStateDirectory(manifest.Id, package.RegistryId),
            timeProvider: _timeProvider, executionOptions: _executionOptions, conversions: _conversions,
            engines: _executionOptions.GetEnginesPerExtension());
        if (manifest.SignedSession != null)
        {
            var account = await EnsureDefaultSessionAccountAsync(package, manifest.DisplayName, cancellationToken);
            sandbox.BindSignedSessionAccounts(account.Id, SessionAccountIsCurrentAsync,
                _sharedSignIns.For(manifest.SignedSession, account.OwnerUserId, package.Sha256, package.Version));
            var packageId = package.Id;
            sandbox.SignedSessionVerificationNeeded = accountId => RequestSessionVerificationSoon(packageId, accountId);
            sandbox.SignedSessionVerificationWait = (accountId, until, token) =>
                WaitForSessionVerificationAsync(packageId, accountId, until, token);
        }
        if (manifest.Capabilities.SelectMany(item => item.Hooks).Any(hook =>
                !(downloadBackedStreaming && hook is "getStreamLease" or "probeStream") &&
                !sandbox.HasCallableHook(hook)))
            throw new ExtensionSdkValidationException("The extension does not implement every declared SDK hook.");
        if (manifest.UrlPatterns?.Count > 0 && !sandbox.HasCallableHook("handleUrl"))
            throw new ExtensionSdkValidationException("URL patterns require a callable URL hook.");
        var implementations = manifest.Capabilities.Select(capability => (IProviderCapability)(capability.Kind switch
        {
            ProviderCapabilityKind.Metadata => new ExtensionMetadataCapabilityAdapter(sandbox, runtimeManifest, _secrets),
            ProviderCapabilityKind.Streaming when downloadBackedStreaming =>
                new ExtensionDownloadStreamingCapabilityAdapter(
                    sandbox, runtimeManifest, _secrets, _downloadArtifacts, _downloadOptions),
            ProviderCapabilityKind.Streaming => new ExtensionStreamingCapabilityAdapter(sandbox, runtimeManifest, _secrets),
            ProviderCapabilityKind.Download => new ExtensionDownloadCapabilityAdapter(
                sandbox, runtimeManifest, _secrets, _downloadArtifacts, _downloadOptions),
            ProviderCapabilityKind.Playlist => new ExtensionPlaylistCapabilityAdapter(sandbox, runtimeManifest, _secrets),
            ProviderCapabilityKind.Lyrics => new ExtensionLyricsCapabilityAdapter(sandbox, runtimeManifest, _secrets),
            ProviderCapabilityKind.Intelligence => new ExtensionIntelligenceCapabilityAdapter(sandbox, runtimeManifest, _secrets),
            ProviderCapabilityKind.Health => new ExtensionHealthCapabilityAdapter(sandbox, runtimeManifest, _secrets),
            _ => throw new ExtensionSdkValidationException("Unsupported extension capability.")
        })).ToArray();
        return new RuntimeBuild(
            new ProviderRegistration(Describe(manifest, approved, origins, cacheKeys, secretKeys), implementations),
            sandbox);
    }

    // A converted SpotiFLAC package is handed its settings, approved secrets included. Any other script only gets the
    // placeholder that secrets.get returns.
    internal static HashSet<string> ReadableSettings(ExtensionSdkManifest manifest, bool converted, IReadOnlySet<string> approvedSecrets) =>
        (manifest.Settings ?? []).Where(setting => !setting.Sensitive || converted && !manifest.Permissions.Any(permission =>
                permission.Kind == ExtensionPermissionKind.Secret && permission.Value == setting.Key && !approvedSecrets.Contains(setting.Key)))
            .Select(setting => setting.Key).ToHashSet(StringComparer.Ordinal);

    private async Task<ExtensionPermissionReviewRecord[]> ApprovedPermissionsAsync(Guid packageId, CancellationToken cancellationToken)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        var reviews = await db.ExtensionPermissionReviews.AsNoTracking()
            .Where(item => item.ExtensionPackageId == packageId)
            .ToListAsync(cancellationToken);
        if (reviews.Any(item => item.Decision == ExtensionPermissionDecision.Pending) ||
            reviews.Any(item => item.Required && item.Decision != ExtensionPermissionDecision.Approved))
            throw new InvalidOperationException("Extension permissions have not been approved for activation.");
        return reviews.Where(item => item.Decision == ExtensionPermissionDecision.Approved).ToArray();
    }

    private static ProviderDescriptor Describe(ExtensionSdkManifest manifest, ExtensionPermissionReviewRecord[] approved,
        IReadOnlyList<Uri> origins, IReadOnlySet<string> cacheKeys, IReadOnlySet<string> secretKeys)
    {
        var branding = manifest.IconPath == null ? null : new ProviderBrandingDescriptor(manifest.IconPath, manifest.Author);
        return new ProviderDescriptor(manifest.Id, manifest.DisplayName,
            manifest.Description ?? $"{manifest.DisplayName} extension provider", ProviderOrigin.Extension, manifest.SdkVersion, "1.0",
            manifest.Capabilities.Select(item => new ProviderCapabilityDescriptor(item.Kind,
                ProviderCapabilitySupportState.Supported,
                item.AccountRequired || manifest.SignedSession != null
                    ? ProviderAccountRequirement.Required
                    : item.AccountScopes.Count > 0
                        ? ProviderAccountRequirement.Optional
                        : ProviderAccountRequirement.None,
                "1.0", item.Hooks, item.AccountScopes.Count > 0 || manifest.SignedSession != null
                    ? [ProviderAccountScope.Shared, ProviderAccountScope.Personal] : [],
                supportsPublicRead: !item.AccountRequired && manifest.SignedSession == null &&
                    item.Kind is ProviderCapabilityKind.Metadata or ProviderCapabilityKind.Playlist,
                supportsPlaylistDiscovery: item.SupportsPlaylistDiscovery)),
            new ProviderPermissionDescriptor(origins, cacheKeys.Count != 0, secretKeys),
            Settings(manifest, approved, secretKeys),
            branding,
            entryPoint: manifest.EntryPoint,
            healthProbe: manifest.Capabilities.Any(item => item.Kind == ProviderCapabilityKind.Health && item.Hooks.Count > 0))
        {
            UsesSignedSession = manifest.SignedSession != null,
            DefaultUseMode = manifest.DefaultUseMode
        };
    }

    // The settings it declares, and a field for each approved secret it declares none for.
    private static ProviderSettingDescriptor[] Settings(ExtensionSdkManifest manifest, ExtensionPermissionReviewRecord[] approved,
        IReadOnlySet<string> secretKeys)
    {
        var declaredSettings = manifest.Settings ?? [];
        return declaredSettings.Select(setting => new ProviderSettingDescriptor(
            setting.Key,
            SettingKind(setting),
            ProviderSettingScope.ProviderAccount,
            setting.Label,
            setting.Required,
            SettingKind(setting) == ProviderSettingValueKind.Choice ? setting.Choices : null,
            setting.Description,
            setting.DefaultJson))
            .Concat(secretKeys
                .Where(key => declaredSettings.All(setting => !setting.Key.Equals(key, StringComparison.Ordinal)))
                .Select(key => new ProviderSettingDescriptor(
                    key,
                    ProviderSettingValueKind.Secret,
                    ProviderSettingScope.ProviderAccount,
                    key,
                    approved.Any(item => item.PermissionKind == "secret" &&
                                         item.PermissionValue == key && item.Required))))
            .ToArray();
    }

    internal static readonly IReadOnlySet<string> SupportedRuntimeFeatures = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "fetch@1",
        "file@1",
        "storage@1",
        "signedSession@1",
        "signedSession@2",
        "signedSession@3",
        "patternedFileTransform@1",
        "downloadSegments@1",
        "sessionGrant@1",
        "preparedContext@1",
        // Search results carry placeholder preview links that the extension resolves only when a preview plays. Allstarr
        // never plays previews or reads those links, so nothing more is needed.
        "deferredPreview@1"
    };

    public async Task<ExtensionSessionView> SignedSessionStatusAsync(Guid packageId,
        CancellationToken cancellationToken = default, Guid? accountId = null)
    {
        var sandbox = RequireSandbox(packageId);
        var sessionAccountId = await ResolveSessionAccountIdAsync(packageId, accountId, cancellationToken);
        using var scope = sandbox.OpenAccount(sessionAccountId);
        return await WithHelperAsync(packageId, sessionAccountId, sandbox, await sandbox.SignedSessionStatusAsync(cancellationToken), cancellationToken);
    }

    /// <summary>
    /// Signs a connection in through the helper; with <paramref name="manual"/>, after the helper could not, through the
    /// verification page, opened for the administrator.
    /// </summary>
    /// <param name="supporter">Opens the service's page for a supporter's email, also while the connection is signed in.</param>
    public async Task<ExtensionSessionView> StartSignedSessionVerificationAsync(
        Guid packageId, long expectedRevision, CancellationToken cancellationToken = default, Guid? accountId = null, bool manual = false,
        bool supporter = false)
    {
        var sandbox = await RequireCurrentSandboxAsync(packageId, expectedRevision, cancellationToken);
        var sessionAccountId = await ResolveSessionAccountIdAsync(packageId, accountId, cancellationToken);
        using var scope = sandbox.OpenAccount(sessionAccountId);
        if (supporter)
        {
            var page = await sandbox.StartSupporterVerificationAsync(sessionAccountId, cancellationToken);
            await LogSessionAsync(packageId, page, "Supporter sign-in started.", "session.supporter-started");
            return await WithHelperAsync(packageId, sessionAccountId, sandbox, page, cancellationToken);
        }
        if (!manual && HelperAvailable(sandbox))
        {
            var current = await sandbox.SignedSessionClient.HandOverToHelperAsync(cancellationToken);
            if (current.State != ExtensionSessionStates.SignedIn)
            {
                var package = await GetPackageAsync(packageId, cancellationToken);
                ProviderAccountRecord account;
                await using (var db = await _factory.CreateDbContextAsync(cancellationToken))
                    account = await db.ProviderAccounts.AsNoTracking().SingleAsync(item => item.Id == sessionAccountId, cancellationToken);
                await EnqueueSessionVerificationAsync(package, account, sandbox.SignedSessionClient, cancellationToken, now: true);
                await LogSessionAsync(packageId, current, "Sign-in handed to the sign-in helper.", "session.helper");
            }
            return await WithHelperAsync(packageId, sessionAccountId, sandbox, current, cancellationToken);
        }
        var view = await sandbox.StartSignedSessionVerificationAsync(cancellationToken);
        await RequestChecksIfSignedInAsync(packageId, sessionAccountId, view, cancellationToken);
        await LogSessionAsync(packageId, view, view.State == ExtensionSessionStates.SignedIn
            ? "Sign-in restored without verification."
            : "Sign-in verification started.", "session.started");
        return await WithHelperAsync(packageId, sessionAccountId, sandbox, view, cancellationToken);
    }

    public async Task<ExtensionSessionView> CompleteSignedSessionGrantAsync(
        Guid packageId, long expectedRevision, string grant, CancellationToken cancellationToken = default, Guid? accountId = null)
    {
        var sandbox = await RequireCurrentSandboxAsync(packageId, expectedRevision, cancellationToken);
        var sessionAccountId = await ResolveSessionAccountIdAsync(packageId, accountId, cancellationToken);
        using var scope = sandbox.OpenAccount(sessionAccountId);
        var view = await sandbox.CompleteSignedSessionGrantAsync(grant, cancellationToken);
        await RequestChecksIfSignedInAsync(packageId, sessionAccountId, view, cancellationToken);
        await LogSessionAsync(packageId, view, "Sign-in completed.", "session.granted");
        if (view.State == ExtensionSessionStates.SignedIn && view.ReasonCode == null)
            await ShareSignInAsync(packageId, sandbox, sessionAccountId, cancellationToken);
        return await WithHelperAsync(packageId, sessionAccountId, sandbox, view, cancellationToken);
    }

    // A fresh sign-in is checked straight away instead of waiting for the next scheduled sweep. Only the connection that
    // signed in is checked: the extension's other connections did not change.
    private async Task RequestChecksIfSignedInAsync(Guid packageId, Guid accountId, ExtensionSessionView view, CancellationToken cancellationToken)
    {
        if (_checkRequests == null || view.State != ExtensionSessionStates.SignedIn) return;
        _checkRequests.Request((await GetPackageAsync(packageId, cancellationToken)).ExtensionId, accountId);
    }

    public async Task<ExtensionSessionView> ClearSignedSessionAsync(
        Guid packageId, long expectedRevision, CancellationToken cancellationToken = default, Guid? accountId = null)
    {
        var sandbox = await RequireCurrentSandboxAsync(packageId, expectedRevision, cancellationToken);
        var sessionAccountId = await ResolveSessionAccountIdAsync(packageId, accountId, cancellationToken);
        using var scope = sandbox.OpenAccount(sessionAccountId);
        var view = await sandbox.ClearSignedSessionAsync(cancellationToken);
        await LogSessionAsync(packageId, view, "Sign-in cleared.", "session.cleared");
        return await WithHelperAsync(packageId, sessionAccountId, sandbox, view, cancellationToken);
    }

    internal static (string Level, string Code, string Message) RenewalLog(ExtensionSessionView view) => view switch
    {
        { Restored: true } => ("information", "session.restored", "Sign-in expired and was restored automatically."),
        { LastRenewalFailure: "renewal_capped" } => ("warning", "session.renewal-capped",
            $"The service will not extend this sign-in past {view.ExpiresAt}. Sign in again before then to avoid an interruption."),
        { LastRenewalFailure: "verification_required" } => ("warning", "session.verification-required",
            "The service requires sign-in verification. Open the extension's sign-in to verify again."),
        { LastRenewalFailure: { } failure } => ("warning", "session.renewal-failed",
            $"Automatic renewal failed ({failure}); the existing sign-in was retained."),
        _ => ("information", "session.renewed", $"Sign-in renewed automatically until {view.ExpiresAt}.")
    };

    private static bool IsSessionSource(ProviderAccountRecord account, string source)
    {
        try
        {
            using var settings = JsonDocument.Parse(account.SettingsJson);
            return settings.RootElement.ValueKind == JsonValueKind.Object &&
                settings.RootElement.TryGetProperty(SessionSourceSetting, out var value) &&
                value.ValueKind == JsonValueKind.String && value.GetString() == source;
        }
        catch (JsonException) { return false; }
    }

    private static bool HasSessionSource(ProviderAccountRecord account)
    {
        try
        {
            using var settings = JsonDocument.Parse(account.SettingsJson);
            return settings.RootElement.ValueKind != JsonValueKind.Object ||
                settings.RootElement.TryGetProperty(SessionSourceSetting, out _);
        }
        catch (JsonException) { return true; }
    }

    private async Task<ProviderAccountRecord> EnsureDefaultSessionAccountAsync(
        ExtensionPackageRecord package, string displayName, CancellationToken cancellationToken)
    {
        await _sessionAccountGate.WaitAsync(cancellationToken);
        try
        {
            await using var db = await _factory.CreateDbContextAsync(cancellationToken);
            var source = package.RegistryId?.ToString("N") ?? "local";
            var accounts = await db.ProviderAccounts.AsNoTracking()
                .Where(item => item.ProviderId == package.ExtensionId).ToListAsync(cancellationToken);
            var available = accounts.Where(item => !ProviderAccountSettings.IsRemoved(item)).ToArray();
            var existing = available.FirstOrDefault(item => IsSessionSource(item, source));
            if (existing != null) return existing;
            var legacyAccount = available
                .Where(item => !HasSessionSource(item))
                .OrderBy(item => item.CreatedAt).ThenBy(item => item.Id).FirstOrDefault();
            if (legacyAccount != null)
            {
                db.ProviderAccounts.Attach(legacyAccount);
                var settings = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(legacyAccount.SettingsJson) ?? [];
                settings[SessionSourceSetting] = JsonSerializer.SerializeToElement(source);
                legacyAccount.SettingsJson = JsonSerializer.Serialize(settings);
                legacyAccount.Revision++;
                legacyAccount.UpdatedAt = DateTimeOffset.UtcNow;
                db.Entry(legacyAccount).State = EntityState.Modified;
                await db.SaveChangesAsync(cancellationToken);
                return legacyAccount;
            }
            var now = DateTimeOffset.UtcNow;
            var account = new ProviderAccountRecord
            {
                Id = Guid.CreateVersion7(),
                ProviderId = package.ExtensionId,
                DisplayName = displayName,
                Enabled = true,
                Revision = 1,
                CreatedAt = now,
                UpdatedAt = now,
                SettingsJson = JsonSerializer.Serialize(new Dictionary<string, string> { [SessionSourceSetting] = source })
            };
            db.ProviderAccounts.Add(account);
            await db.SaveChangesAsync(cancellationToken);
            return account;
        }
        finally { _sessionAccountGate.Release(); }
    }

    private async Task<Guid> ResolveSessionAccountIdAsync(Guid packageId, Guid? accountId, CancellationToken cancellationToken)
    {
        var package = await GetPackageAsync(packageId, cancellationToken);
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        var accounts = await db.ProviderAccounts.AsNoTracking()
            .Where(item => item.ProviderId == package.ExtensionId).ToListAsync(cancellationToken);
        var available = accounts.Where(item => !ProviderAccountSettings.IsRemoved(item)).ToArray();
        var account = accountId.HasValue ? available.SingleOrDefault(item => item.Id == accountId)
            : available.FirstOrDefault(item => IsSessionSource(item, package.RegistryId?.ToString("N") ?? "local"));
        if (account == null) throw new KeyNotFoundException("The extension account was not found.");
        return account.Id;
    }

    private async Task<bool> SessionAccountIsCurrentAsync(ProviderAccountContext account, CancellationToken cancellationToken)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        var current = await db.ProviderAccounts.AsNoTracking().SingleOrDefaultAsync(item => item.Id == account.AccountId &&
            item.ProviderId == account.ProviderId && item.Enabled && item.Revision == account.Revision &&
            item.OwnerUserId == account.OwnerUserId && item.SecretReferenceId == account.SecretReferenceId &&
            (item.OwnerUserId == null || db.Users.Any(user => user.Id == item.OwnerUserId && user.Enabled)), cancellationToken);
        return current != null && !ProviderAccountSettings.IsRemoved(current);
    }

    private sealed class ExtensionAccountValues(
        IDbContextFactory<AllstarrDbContext> factory,
        IProviderAccountSecretAccessor secrets) : IProviderAccountSecretAccessor
    {
        public async Task<T> UseAsync<T>(ProviderAccountContext account, Func<ReadOnlyMemory<byte>, Task<T>> operation,
            CancellationToken cancellationToken)
        {
            await using var db = await factory.CreateDbContextAsync(cancellationToken);
            var row = await db.ProviderAccounts.AsNoTracking().SingleOrDefaultAsync(item =>
                item.Id == account.AccountId && item.ProviderId == account.ProviderId && item.Enabled &&
                item.Revision == account.Revision && item.OwnerUserId == account.OwnerUserId &&
                item.SecretReferenceId == account.SecretReferenceId, cancellationToken)
                ?? throw new UnauthorizedAccessException("The extension account is no longer current.");
            // Keys starting with "__" are Allstarr's own bookkeeping, not extension settings.
            var values = (JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(row.SettingsJson) ?? [])
                .Where(item => !item.Key.StartsWith("__", StringComparison.Ordinal))
                .ToDictionary(item => item.Key, item => item.Value);
            if (account.SecretReferenceId == null)
                return await operation(JsonSerializer.SerializeToUtf8Bytes(values));
            return await secrets.UseAsync(account, async secret =>
            {
                using var document = JsonDocument.Parse(secret);
                foreach (var property in document.RootElement.EnumerateObject())
                    values[property.Name] = property.Value.Clone();
                return await operation(JsonSerializer.SerializeToUtf8Bytes(values));
            }, cancellationToken);
        }
    }

    private Task<ExtensionSandbox> RequireCurrentSandboxAsync(
        Guid packageId, long expectedRevision, CancellationToken cancellationToken) =>
        WithRuntimeGateAsync(async () =>
        {
            var package = await GetPackageAsync(packageId, cancellationToken);
            if (package.Revision != expectedRevision || package.State != ExtensionPackageState.Active)
                throw new DbUpdateConcurrencyException("The extension package changed before this session update.");
            return RequireSandbox(packageId);
        }, cancellationToken);

    private Task LogSessionAsync(Guid packageId, ExtensionSessionView view, string success, string eventCode) =>
        view.ReasonCode == null
            ? _controlPlane.WriteLogAsync(packageId, "information", eventCode, success, "extension-session")
            : _controlPlane.WriteLogAsync(packageId, "warning", "session.failed",
                $"Sign-in did not complete ({view.ReasonCode}).", "extension-session");

    bool IQuietMemoryHolder.LetGo()
    {
        var rested = _sandboxes.Values.Sum(sandbox => sandbox.RestIdleEngines());
        if (rested > 0) _logger.LogInformation("{Engines} extension engines nobody has used for a while start afresh", rested);
        return rested > 0;
    }

    public ExtensionStorageUsageSnapshot GetStorageUsage()
    {
        var usage = _sandboxes.Values.Select(item => item.StorageUsage()).ToArray();
        return new(
            usage.Length,
            usage.Sum(item => item.EntryCount),
            usage.Sum(item => item.PayloadBytes),
            usage.Length * MaximumStorageBytesPerExtension);
    }

    private ExtensionSandbox RequireSandbox(Guid packageId)
    {
        if (!_sandboxes.TryGetValue(packageId, out var sandbox))
            throw new KeyNotFoundException("The extension is not active in the runtime.");
        if (!sandbox.HasSignedSession)
            throw new InvalidOperationException("This extension does not use session authorization.");
        return sandbox;
    }

    private static ProviderSettingValueKind SettingKind(ExtensionSdkSetting setting)
    {
        if (setting.Sensitive) return ProviderSettingValueKind.Secret;
        if ((setting.Choices?.Count ?? 0) > 0 || setting.InputType is "select" or "choice")
            return ProviderSettingValueKind.Choice;
        return setting.InputType switch
        {
            "boolean" or "bool" or "toggle" or "checkbox" => ProviderSettingValueKind.Boolean,
            "integer" or "int" or "number" => ProviderSettingValueKind.Integer,
            _ => ProviderSettingValueKind.Text
        };
    }

    private async Task<ExtensionPackageRecord> GetPackageAsync(Guid packageId, CancellationToken cancellationToken)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken);
        return await db.ExtensionPackages.AsNoTracking().SingleOrDefaultAsync(item => item.Id == packageId, cancellationToken)
               ?? throw new KeyNotFoundException("Extension package not found.");
    }

    private void RejectBuiltInCollision(string extensionId)
    {
        if (_readRegistry.TryGet(extensionId, out var current) && current!.Origin != ProviderOrigin.Extension)
            throw new ExtensionSdkValidationException("An extension cannot replace a built-in provider.");
    }

    private async Task RegisterRuntimeAsync(ExtensionPackageRecord package, RuntimeBuild build, CancellationToken cancellationToken)
    {
        ExtensionDownloadStreamingCapabilityAdapter? previous;
        IReadOnlyList<ExtensionSandbox> replaced;
        lock (_runtimeMutationLock)
        {
            RejectBuiltInCollision(build.Registration.Descriptor.Id);
            _readRegistry.TryGetCapability(package.ExtensionId, ProviderCapabilityKind.Streaming, out previous);
            _registry.RegisterOrReplaceExtension(build.Registration);
            replaced = StoreSandbox(package.Id, package.ExtensionId, build.Sandbox);
        }
        if (previous != null) await previous.DisposeAsync();
        foreach (var sandbox in replaced) sandbox.Cleanup();
        if (!build.Sandbox.HasSignedSession) return;
        await RemoveOlderConnectionsAsync(package, cancellationToken);
        var session = ExtensionSdkV1.ParseManifest(package.ManifestJson).SignedSession;
        if (session == null || !ExtensionSessionVerificationClient.Supports(session.BaseUrl.AbsoluteUri)) return;
        try
        {
            await using var db = await _factory.CreateDbContextAsync(cancellationToken);
            var manifests = await db.ExtensionPackages.AsNoTracking()
                .Where(item => item.Id != package.Id && item.ExtensionId == package.ExtensionId &&
                    item.RegistryId == package.RegistryId && item.ActivatedAt != null)
                .OrderByDescending(item => item.ActivatedAt).Select(item => item.ManifestJson).ToListAsync(cancellationToken);
            var previousVersions = manifests.Select(item => ExtensionSdkV1.ParseManifest(item).SignedSession)
                .OfType<ExtensionSignedSessionConfig>().ToArray();
            await RefreshSignedSessionsForPackageAsync(package.Id, cancellationToken, previousVersions);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception)
        {
            _logger.LogWarning("An extension session activation check could not complete; it will be retried next tick");
        }
    }

    // Moving an extension to another catalog gives it a new connection, and the one Allstarr made for the old catalog is
    // never read again. Nobody added it, so nobody has to remove it; a connection somebody made or set up stays theirs.
    private async Task RemoveOlderConnectionsAsync(ExtensionPackageRecord package, CancellationToken cancellationToken)
    {
        try
        {
            await using var db = await _factory.CreateDbContextAsync(cancellationToken);
            var made = (await db.ProviderAccounts.Where(item => item.ProviderId == package.ExtensionId).ToListAsync(cancellationToken))
                .Where(ExtensionAccountLeftovers.IsAutomatic).ToArray();
            var leftovers = await ExtensionAccountLeftovers.FindAsync(db, made, cancellationToken);
            foreach (var account in made.Where(item => leftovers.GetValueOrDefault(item.Id) == ExtensionAccountLeftovers.OlderCatalog))
            {
                ProviderAccountRemoval.MarkRemoved(account, usesSignedSession: true, _timeProvider.GetUtcNow());
                await db.SaveChangesAsync(cancellationToken);
                await ProviderAccountRemoval.DeleteIfUnreferencedAsync(db, account, cancellationToken);
                await _controlPlane.WriteLogAsync(package.Id, "information", "session.older-connection-removed",
                    "Removed the connection left over from an older catalog.", "extension-session", cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception exception)
        {
            _logger.LogWarning("A connection left over from an older catalog could not be removed ({Error}); it is tried again at the next start",
                exception.GetType().Name);
        }
    }

    private async Task RemoveRuntimeAsync(ExtensionPackageRecord package)
    {
        ExtensionDownloadStreamingCapabilityAdapter? previous = null;
        ExtensionSandbox? removed;
        lock (_runtimeMutationLock)
        {
            if (_sandboxes.TryRemove(package.Id, out removed))
            {
                _readRegistry.TryGetCapability(package.ExtensionId, ProviderCapabilityKind.Streaming, out previous);
                _registry.RemoveExtension(package.ExtensionId);
            }
        }
        if (previous != null) await previous.DisposeAsync();
        removed?.Cleanup();
    }

    private IReadOnlyList<ExtensionSandbox> StoreSandbox(
        Guid packageId,
        string extensionId,
        ExtensionSandbox sandbox)
    {
        var replaced = _sandboxes.Values.Where(item => item.Id.Equals(extensionId, StringComparison.Ordinal)).ToArray();
        foreach (var item in _sandboxes
                     .Where(item =>
                         item.Key != packageId &&
                         item.Value.Id.Equals(extensionId, StringComparison.Ordinal))
                     .ToArray())
        {
            _sandboxes.TryRemove(item.Key, out _);
        }

        _sandboxes[packageId] = sandbox;
        return replaced;
    }

    private sealed record RuntimeBuild(
        ProviderRegistration Registration,
        ExtensionSandbox Sandbox);
}
