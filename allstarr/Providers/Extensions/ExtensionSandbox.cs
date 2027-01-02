using allstarr.Providers.Contracts;
using allstarr.Core.Playback;
using allstarr.Core.Providers;
using Acornima.Ast;
using Jint;
using Jint.Native;
using Jint.Runtime;
using Microsoft.AspNetCore.DataProtection;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace allstarr.Providers.Extensions;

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
    // An engine that has worked for one provider account is never given to another, since the script may remember a token.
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
        public Engine Engine { get; private set; } = engine;
        public JsValue Extension { get; private set; } = extension;
        /// <summary>The provider account whose calls it runs; null until one has used it.</summary>
        public Guid? Account;
        public CancellationTokenSource? HistoryInvocation;
        public DateTimeOffset LastUsed;
        public int Calls;

        public bool IsFreeFor(Guid? account) => Account == null || Account == account;

        /// <summary>Takes over a fresh engine, so nothing its script remembered is left. The caller holds the gate.</summary>
        public void StartOver(EngineSlot fresh) =>
            (Engine, Extension, Account, LastUsed, Calls) = (fresh.Engine, fresh.Extension, fresh.Account, fresh.LastUsed, 0);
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
            // An extension is somebody else's code: recursion inside the engine's own functions, which the limit above does
            // not count, ends in an error the script can catch instead of ending the process.
            options.Constraints.StackOverflowGuard = true;
            // Scripts treat bytes from the host as an ordinary array of their own: they add to it, cut it and keep it.
            options.Interop.ArrayConversion = ArrayConversionMode.Copy;
            // A kept wrapper would hold on to the last answers, each up to 4 MiB, for as long as the engine lives.
            options.Interop.CacheRecentObjectWrappers = false;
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
        return new EngineSlot(engine, extension) { Account = _hostBridge.Account, LastUsed = _timeProvider.GetUtcNow() };
    }

    /// <summary>Invokes an SDK v1 hook through a JSON-only boundary.</summary>
    public string? InvokeJson(string hook, string requestJson, CancellationToken cancellationToken = default, string? cacheContext = null,
        DateTimeOffset? resolutionDeadline = null, bool requireSuccessfulFetch = false)
    {
        if (string.IsNullOrWhiteSpace(hook)) throw new ArgumentException("A hook name is required.", nameof(hook));
        if (requestJson.Length > 1024 * 1024) throw new InvalidOperationException("Extension request is too large.");
        using var use = BeginUse();
        using var lease = EnterEngine(ExtensionArtifactInvocationScope.Current?.CancellationToken ?? cancellationToken, runsHook: true);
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
        var historyScope = allstarr.Core.ListeningHistory.HistoryRequestBudget.Current;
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

    private EngineLease EnterEngine(CancellationToken cancellationToken = default, bool runsHook = false)
    {
        // A thread already inside an engine keeps using it, so a nested call never waits on itself.
        var slots = Volatile.Read(ref _slots);
        foreach (var held in slots)
        {
            if (!Monitor.IsEntered(held.Gate)) continue;
            Monitor.Enter(held.Gate);
            return new(held);
        }
        var history = allstarr.Core.ListeningHistory.HistoryRequestBudget.Current;
        for (var attempt = 0; ; attempt++)
        {
            // The first engine is tried first, so a quiet extension keeps all its script state in one place.
            slots = Volatile.Read(ref _slots);
            foreach (var slot in runsHook ? [.. slots.OrderBy(slot => slot.Account != _hostBridge.Account)] : slots)
            {
                if (!Monitor.TryEnter(slot.Gate)) continue;
                if (!runsHook || slot.IsFreeFor(_hostBridge.Account)) return Lease(slot, runsHook);
                Monitor.Exit(slot.Gate);
            }
            // Background history work never starts another engine; it only takes one that is already free.
            if (runsHook && history == null && TryAddEngine() is { } added) return new(added);
            var waited = slots[attempt % slots.Length];
            if (Monitor.TryEnter(waited.Gate, 10)) return Lease(waited, runsHook);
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

    // Hands out an engine whose gate is held. One that worked for another account starts over first.
    private EngineLease Lease(EngineSlot slot, bool runsHook)
    {
        if (!runsHook) return new(slot);
        try
        {
            if (!slot.IsFreeFor(_hostBridge.Account)) slot.StartOver(CreateEngine());
            slot.Account = _hostBridge.Account;
            return new(slot);
        }
        catch
        {
            Monitor.Exit(slot.Gate);
            throw;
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
    /// Starts the first engine anew and lets the others go once nobody has used them for a while: a script keeps the answers it
    /// was given, up to a hundred megabytes, and drops an old one only when it is asked for it again.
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

    public bool HasCallableHook(string hook)
    {
        if (string.IsNullOrWhiteSpace(hook)) return false;
        using var lease = EnterEngine();
        return lease.Slot.Extension.Get(hook).IsCallable();
    }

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
                    // A script that saves its session on the way out saves it for the account it worked for.
                    using var scope = slot.Account is { } account ? OpenAccount(account) : null;
                    try { InvokeJsonOn(slot, "cleanup", "{}", default); }
                    catch (Exception)
                    {
                        _logger.LogWarning("Extension {ExtensionId} cleanup did not complete", Id);
                    }
                }
            }
            finally { _hostBridge.ClearEveryCookie(); }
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

    /// <summary>Until it is disposed, calls use this provider account's session, cookies and stored values.</summary>
    public IDisposable OpenAccount(Guid accountId) => _hostBridge.OpenAccount(accountId);
    internal IDisposable OpenAccount(ProviderAccountContext account) =>
        _hostBridge.OpenAccount(account.AccountId, account);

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
