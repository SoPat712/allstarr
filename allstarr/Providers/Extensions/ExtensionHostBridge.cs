using allstarr.Providers.Contracts;
using allstarr.Core.Operations;
using allstarr.Core.Playback;
using allstarr.Core.Protocols;
using Jint;
using Jint.Native;
using Microsoft.AspNetCore.DataProtection;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace allstarr.Providers.Extensions;

public partial class ExtensionHostBridge
{
    private const int MaximumCacheBytes = 4 * 1024 * 1024;
    private const int MaximumCacheKeys = 256;
    private const int MaximumLogEvents = 1_000;
    private const int MaximumFailuresPerMinute = 20;
    // With its base64 text a larger file is over what one call may take in memory anyway.
    private const long MaximumFileReadBytes = 128 * 1024 * 1024;
    private const int MaximumRuntimeLogFingerprints = 4_096;
    private static readonly TimeSpan RuntimeLogDeduplicationWindow = TimeSpan.FromMinutes(5);
    private static readonly Dictionary<string, ExtensionRuntimeLogState> RuntimeLogStates =
        new(StringComparer.Ordinal);
    private static readonly object RuntimeLogLock = new();
    private readonly string _folderPath;
    private readonly IHttpClientFactory _httpClientFactory;
    private readonly TimeSpan? _networkRequestTimeout;
    private readonly TimeProvider _clock;
    private readonly ILogger _logger;
    private readonly ScriptState _packageState;
    private readonly Dictionary<Guid, ScriptState> _accountStates = new();
    private readonly ExtensionRuntimePermissionSet _permissions;
    private readonly ExtensionSignedSessionClient? _signedSession;
    private readonly Func<Guid, bool, ExtensionSignedSessionClient>? _accountSessionFactory;
    private readonly Dictionary<Guid, ExtensionSignedSessionClient> _accountSessions = new();
    private readonly AsyncLocal<Guid?> _sessionAccount = new();
    private readonly AsyncLocal<ProviderAccountContext?> _sessionAccountContext = new();
    private Func<ProviderAccountContext, bool>? _sessionAccountValidator;
    private bool _sessionsRequireAccount;
    private readonly string _extensionId;
    private DateTimeOffset _lastSyntheticCooldownResponseAt;
    private DateTimeOffset _lastSyntheticRateLimitResponseAt;
    private int _logEvents;
    private DateTimeOffset _failuresSince;
    private int _failuresLogged;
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
        _packageState = LoadState(_folderPath);
    }

    /// <summary>The provider account the running call belongs to.</summary>
    internal Guid? Account => _sessionAccount.Value;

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

    internal IDisposable OpenAccount(Guid accountId, ProviderAccountContext? context = null)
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
        var storage = State.Storage;
        // Several engines of one extension share this store, so every read and write takes its lock.
        lock (storage) return storage.TryGetValue(key, out var val) ? val : null;
    }

    public (int EntryCount, long PayloadBytes) StorageUsage()
    {
        ScriptState[] states;
        lock (_accountStates) states = [_packageState, .. _accountStates.Values];
        var (entries, bytes) = (0, 0L);
        foreach (var state in states)
            lock (state.Storage)
            {
                entries += state.Storage.Count;
                bytes += state.Storage.Sum(item => (long)Encoding.UTF8.GetByteCount(item.Key) + Encoding.UTF8.GetByteCount(item.Value));
            }
        return (entries, bytes);
    }

    public void StorageSet(string key, string value)
    {
        EnsureCachePermission(key);
        if (value.Length > 256 * 1024) throw new InvalidOperationException("Extension cache values are limited to 256 KiB.");
        var state = State;
        lock (state.Storage)
        {
            if (!state.Storage.ContainsKey(key) && state.Storage.Count >= MaximumCacheKeys)
                throw new InvalidOperationException("Extension cache key limit reached.");
            var projectedBytes = state.Storage.Where(item => item.Key != key)
                .Sum(item => Encoding.UTF8.GetByteCount(item.Key) + Encoding.UTF8.GetByteCount(item.Value)) +
                Encoding.UTF8.GetByteCount(key) + Encoding.UTF8.GetByteCount(value);
            if (projectedBytes > MaximumCacheBytes)
                throw new InvalidOperationException("Extension cache is limited to 4 MiB.");
            state.Storage[key] = value;
            state.Save();
        }
    }

    public bool StorageRemove(string key)
    {
        EnsureCachePermission(key);
        var state = State;
        lock (state.Storage)
        {
            var removed = state.Storage.Remove(key);
            if (removed) state.Save();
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
            var headers = Option(options, "headers");
            HttpResponseMessage Get(RangeHeaderValue? range, EntityTagHeaderValue? entityTag) => SendHttpRequest(client, "GET",
                safeUri, null, headers, HttpCompletionOption.ResponseHeadersRead, scope.CancellationToken, range, entityTag);
            var rangeSize = RangeSize(options);
            using var response = Get(rangeSize is { } size ? new(0, size - 1) : null, null);
            if (response.RequestMessage?.RequestUri is not { } finalUri || !IsNetworkAllowed(finalUri))
                throw new UnauthorizedAccessException("Extension download redirect left its approved origin.");
            response.EnsureSuccessStatusCode();
            var ranged = rangeSize is { } each && response.StatusCode == HttpStatusCode.PartialContent
                ? new ExtensionRangedDownload(response, each, Get)
                : null;
            var length = ranged?.TotalLength ?? response.Content.Headers.ContentLength;
            if (length > scope.MaximumBytes)
                throw new InvalidDataException("Extension download exceeds the managed artifact size limit.");
            ExtensionInvocationBudget.Current?.AcceptMediaResponse(response, target);
            if (ranged == null)
                AttachDownloadResumeAsync(response, client, safeUri, headers, scope.CancellationToken).GetAwaiter().GetResult();
            using var source = ranged ?? response.Content.ReadAsStream(scope.CancellationToken);
            using var decrypted = scope.Progressive?.StartDeezerDownload(safeUri, finalUri, target, length);
            var mimeType = response.Content.Headers.ContentType?.MediaType;
            using var capture = decrypted == null && scope.Progressive?.CanCaptureImmutableFlac == true &&
                Path.GetExtension(target).Equals(".flac", StringComparison.OrdinalIgnoreCase) &&
                (mimeType?.ToLowerInvariant() is null or "audio/flac" or "audio/x-flac" or "application/octet-stream")
                ? new FileStream(scope.CreateProgressiveCapturePath(), FileMode.CreateNew, FileAccess.Write, FileShare.Read)
                : null;
            if (decrypted == null)
            {
                if (capture != null) scope.Progressive!.BeginImmutableFlac(capture, target, length);
                else scope.Progressive?.Begin(target, target, length, mimeType);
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
                scope.CountWritten(read);
                destination.Write(buffer, 0, read);
                destination.Flush();
                if (decrypted != null) decrypted.Append(buffer.AsSpan(0, read));
                else scope.Progressive?.Append(buffer.AsSpan(0, read));
            }
            scope.CancellationToken.ThrowIfCancellationRequested();
            if (length is { } expected && written != expected)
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
                exception is HttpRequestException { StatusCode: >= HttpStatusCode.InternalServerError } ? "service_unavailable" :
                // Scripts read the number: a refused link is one they can get anew.
                exception is HttpRequestException { StatusCode: { } status } ? $"HTTP error: {(int)status}" : "download_failed"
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
        if (new FileInfo(resolved).Length > Math.Min(scope.MaximumBytes, MaximumFileReadBytes))
            throw new InvalidDataException("Extension file exceeds the managed artifact size limit.");
        var bytes = File.ReadAllBytes(resolved);
        return new { success = true, data = Convert.ToBase64String(bytes), size = bytes.LongLength };
    }

    public object FileWriteBytes(string path, string base64Data, object? options)
    {
        var scope = RequireFileScope();
        var resolved = scope.ResolveTemporaryPath(path);
        var bytes = Convert.FromBase64String(base64Data ?? string.Empty);
        if (bytes.LongLength > scope.MaximumBytes)
            throw new InvalidDataException("Extension file exceeds the managed artifact size limit.");
        scope.CountWritten(bytes.LongLength);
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

    /// <summary>Puts a WebM download into an Ogg file and returns its codec; null for a download that isn't WebM.</summary>
    public string? WebmToOgg(string path)
    {
        var scope = RequireFileScope();
        return DownloadPostProcessor.WebmToOggAsync(scope.ResolveTemporaryPath(path), scope.MaximumBytes, scope.CancellationToken)
            .GetAwaiter().GetResult();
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

    private sealed record ExtensionRuntimeLogState(
        DateTimeOffset LastEmittedAt,
        int SuppressedCount);

    private static ExtensionArtifactInvocationScope RequireFileScope() =>
        ExtensionArtifactInvocationScope.Current ??
        throw new UnauthorizedAccessException("File access is available only during a download invocation.");

    private void EnsureCachePermission(string key)
    {
        if (string.IsNullOrWhiteSpace(key) || (!_permissions.CacheKeys.Contains(key) && !_permissions.CacheKeys.Contains("*")))
            throw new UnauthorizedAccessException("Extension cache permission is not approved.");
    }

    // What a script keeps between its calls. Each provider account has its own, so a service never sees one person's session in
    // another person's request; calls without an account share the package's.
    private sealed class ScriptState(string directory)
    {
        public Dictionary<string, string> Storage { get; } = new();
        public CookieContainer Cookies { get; private set; } = NewCookies();
        public string File { get; } = Path.Combine(directory, "storage.json");

        public void ClearCookies() => Cookies = NewCookies();

        public void Save()
        {
            Directory.CreateDirectory(directory);
            ExtensionStateFile.Write(File, JsonSerializer.Serialize(Storage));
        }

        private static CookieContainer NewCookies() => new(300, 50, 4096);
    }

    private ScriptState State
    {
        get
        {
            if (Account is not { } account) return _packageState;
            lock (_accountStates)
            {
                if (!_accountStates.TryGetValue(account, out var state))
                    _accountStates.Add(account, state = LoadState(AccountStateDirectory(_folderPath, account)));
                return state;
            }
        }
    }

    internal static string AccountStateDirectory(string runtimeStateDirectory, Guid account) =>
        Path.Combine(runtimeStateDirectory, "accounts", account.ToString("N"));

    private ScriptState LoadState(string directory)
    {
        var state = new ScriptState(directory);
        if (!File.Exists(state.File)) return state;
        try
        {
            var saved = JsonSerializer.Deserialize<Dictionary<string, string>>(File.ReadAllText(state.File)) ?? [];
            var approved = saved.Where(item => (_permissions.CacheKeys.Contains(item.Key) || _permissions.CacheKeys.Contains("*")) &&
                item.Value.Length <= 256 * 1024).Take(MaximumCacheKeys).ToArray();
            if (approved.Sum(item => Encoding.UTF8.GetByteCount(item.Key) + Encoding.UTF8.GetByteCount(item.Value)) <= MaximumCacheBytes)
                foreach (var item in approved) state.Storage[item.Key] = item.Value;
        }
        catch { }
        return state;
    }
}
